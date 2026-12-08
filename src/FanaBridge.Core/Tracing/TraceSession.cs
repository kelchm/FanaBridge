#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using FanaBridge.Core.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FanaBridge.Core.Tracing
{
    /// <summary>
    /// One trace session: a bounded ring any thread may record into, and one
    /// background thread that writes it to a JSON Lines file. See
    /// docs/hardware-testing.md for the format.
    ///
    /// Callers can hold the transport write lock, an encoder lock, the state
    /// lock or the ITM staging lock, so recording takes no lock, does no I/O,
    /// never waits and never throws: it copies the report, reads the QPC
    /// counter and publishes to the ring. Whenever it cannot publish without
    /// waiting, it counts a drop instead.
    /// </summary>
    public sealed class TraceSession
    {
        /// <summary>Format name written in every header.</summary>
        public const string FormatName = "fanabridge-trace";

        /// <summary>Format version written in every header.</summary>
        public const int FormatVersion = 2;

        /// <summary>Default ring size, in events.</summary>
        public const int DefaultCapacity = 65536;

        internal const int DefaultPollMs = 50;

        // _admission holds the number of producers between admission and
        // publication, plus this bit once the session stops admitting. Setting
        // the bit and admitting a producer are both one atomic operation on the
        // same word, so the writer knows that once the count reaches zero with
        // the bit set, nothing more can be published.
        private const int ClosedBit = 1 << 30;
        private const int InFlightMask = ClosedBit - 1;

        private readonly TraceRing _ring;
        private readonly string _source;
        private readonly IReadOnlyList<KeyValuePair<string, object?>> _headerFields;
        private readonly string? _directory;
        private readonly Func<TextWriter>? _openWriter;
        private readonly bool _openOnlyWhileTransportsLive;
        private readonly int _pollMs;
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly Thread _thread;
        private readonly long _anchorQpc;
        private readonly long _anchorUtcTicks;

        private int _admission;
        private int _liveTransports;
        private int _closeRequests;
        private long _dropped;
        private long _written;
        private volatile string? _path;
        private volatile bool _faulted;
        private volatile bool _opened;

        /// <summary>Test hook: runs on the producer at each <see cref="TraceStage"/>.</summary>
        internal volatile Action<TraceStage>? TestHook;

        private TraceSession(string source, string? directory, Func<TextWriter>? openWriter,
            IReadOnlyList<KeyValuePair<string, object?>>? headerFields, int capacity,
            bool openOnlyWhileTransportsLive, int pollMs)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _directory = directory;
            _openWriter = openWriter;
            _headerFields = headerFields ?? Array.Empty<KeyValuePair<string, object?>>();
            _ring = new TraceRing(capacity);
            _openOnlyWhileTransportsLive = openOnlyWhileTransportsLive;
            _pollMs = pollMs;
            ReadAnchor(out _anchorQpc, out _anchorUtcTicks);
            _thread = new Thread(WriterLoop) { IsBackground = true, Name = "FanaBridge trace writer" };
            _thread.Start();
        }

        /// <summary>A session that writes to whatever <paramref name="openWriter"/> returns (tests).</summary>
        internal TraceSession(string source, Func<TextWriter> openWriter, string? path = null,
            IReadOnlyList<KeyValuePair<string, object?>>? headerFields = null, int capacity = DefaultCapacity,
            bool openOnlyWhileTransportsLive = false, int pollMs = DefaultPollMs)
            : this(source, null, openWriter ?? throw new ArgumentNullException(nameof(openWriter)),
                headerFields, capacity, openOnlyWhileTransportsLive, pollMs)
        {
            _path = path;
        }

        /// <summary>
        /// A session that writes one new file in <paramref name="directory"/>.
        /// The writer thread builds the path and opens the file; a bad path
        /// faults the session rather than throwing here.
        /// </summary>
        internal static TraceSession ForDirectory(string source, string directory,
            IReadOnlyList<KeyValuePair<string, object?>>? headerFields, bool openOnlyWhileTransportsLive,
            int capacity = DefaultCapacity, int pollMs = DefaultPollMs) =>
            new TraceSession(source, directory, null, headerFields, capacity, openOnlyWhileTransportsLive, pollMs);

        /// <summary>The file this session writes, once the writer has opened it; null before then or when it writes elsewhere.</summary>
        public string? Path => _path;

        /// <summary>Events lost: the ring was full, a claim kept losing, or recording failed.</summary>
        public long Dropped => Interlocked.Read(ref _dropped);

        /// <summary>Events written so far, not counting the header, footer and loss notices.</summary>
        public long Written => Interlocked.Read(ref _written);

        /// <summary>True once the writer could not open, resume or write its file; the session then records nothing.</summary>
        public bool Faulted => _faulted;

        /// <summary>Why the session faulted, once it has.</summary>
        public string? FaultReason { get; private set; }

        /// <summary>
        /// Waits for the writer to open the session's file and write its
        /// header. True once it has; false when it could not
        /// (<see cref="Faulted"/>, with <see cref="FaultReason"/>) or the wait
        /// ran out. A session that opens its file only while a transport is
        /// live is not open until one is. Call it from a thread that can wait.
        /// </summary>
        public bool WaitUntilOpen(TimeSpan timeout)
        {
            var waited = Stopwatch.StartNew();
            while (!_opened && !_faulted && waited.Elapsed < timeout)
                Thread.Sleep(5);
            return _opened && !_faulted;
        }

        /// <summary>Reads the counter every event is stamped with (QPC; see <see cref="Stopwatch.GetTimestamp"/>).</summary>
        public static long Timestamp() => Stopwatch.GetTimestamp();

        // ── Producer side: any thread, any lock, never waits, never throws ──

        /// <summary>
        /// Records one write attempt. <paramref name="started"/> is
        /// <see cref="Timestamp"/> read just before the write call, or 0 for a
        /// refused send that made none. <paramref name="completed"/> is
        /// <see cref="Timestamp"/> read as soon as the call returned or threw;
        /// 0 means now. <paramref name="written"/> is the byte count the call
        /// reported, or -1.
        /// </summary>
        public void Sent(TraceChannel channel, byte[] data, int length, TraceOutcome outcome, string? error = null,
            long started = 0, int instance = 0, TraceWritePath via = TraceWritePath.None, int written = -1,
            long completed = 0)
        {
            long now = completed != 0 ? completed : Timestamp();
            if (!TryAdmit()) return;
            try
            {
                try
                {
                    Publish(new TraceEvent
                    {
                        Kind = TraceEventKind.Out,
                        Qpc = started != 0 ? started : now,
                        QpcEnd = started != 0 ? now : 0,
                        Instance = instance,
                        Channel = channel,
                        Data = Copy(data, length),
                        Outcome = outcome,
                        Via = via,
                        Written = written,
                        Error = error,
                    });
                }
                catch { CountDrop(); }
            }
            finally { Release(); }
        }

        /// <summary>
        /// Records a report read from the device. <paramref name="completed"/>
        /// is <see cref="Timestamp"/> read as soon as the read returned; 0 means now.
        /// </summary>
        public void Received(TraceChannel channel, byte[] data, int length, int instance = 0, long completed = 0)
        {
            long now = completed != 0 ? completed : Timestamp();
            if (!TryAdmit()) return;
            try
            {
                try
                {
                    Publish(new TraceEvent
                    {
                        Kind = TraceEventKind.In,
                        Qpc = now,
                        Instance = instance,
                        Channel = channel,
                        Data = Copy(data, length),
                    });
                }
                catch { CountDrop(); }
            }
            finally { Release(); }
        }

        /// <summary>
        /// Records a named marker. Field values may be strings, numbers, booleans,
        /// null or <see cref="JToken"/>s; anything else is written as its string form.
        /// </summary>
        public void Mark(string name, params (string Key, object? Value)[] fields)
        {
            long now = Timestamp();
            if (!TryAdmit()) return;
            try
            {
                try
                {
                    KeyValuePair<string, object?>[]? list = null;
                    if (fields != null && fields.Length > 0)
                    {
                        list = new KeyValuePair<string, object?>[fields.Length];
                        for (int i = 0; i < fields.Length; i++)
                            list[i] = new KeyValuePair<string, object?>(fields[i].Key, fields[i].Value);
                    }
                    Publish(new TraceEvent { Kind = TraceEventKind.Mark, Qpc = now, Name = name, Fields = list });
                }
                catch { CountDrop(); }
            }
            finally { Release(); }
        }

        /// <summary>Records a named marker with a prepared field list.</summary>
        public void Mark(string name, IReadOnlyList<KeyValuePair<string, object?>>? fields)
        {
            long now = Timestamp();
            if (!TryAdmit()) return;
            try
            {
                try { Publish(new TraceEvent { Kind = TraceEventKind.Mark, Qpc = now, Name = name, Fields = fields }); }
                catch { CountDrop(); }
            }
            finally { Release(); }
        }

        /// <summary>
        /// Wakes the writer to write out everything recorded so far. Returns at
        /// once: it sets a kernel event and takes no lock the writer holds.
        /// </summary>
        public void Flush() => Signal();

        /// <summary>
        /// A transport now records into this session. The first live transport
        /// lets a plugin session open (or reopen) its file.
        /// </summary>
        internal void TransportCreated(int instance)
        {
            Mark("transport.created", ("instance", instance));
            Interlocked.Increment(ref _liveTransports);
            Signal();
        }

        /// <summary>
        /// A transport was disposed. When it was the last, asks the writer to
        /// write out what is recorded and close the file. Returns at once.
        /// </summary>
        internal void TransportDisposed(int instance)
        {
            Mark("transport.disposed", ("instance", instance));
            if (Interlocked.Decrement(ref _liveTransports) <= 0)
                Interlocked.Increment(ref _closeRequests);
            Signal();
        }

        /// <summary>
        /// Stops admitting events, waits for producers already admitted, writes
        /// out the ring and a footer, and closes the file. Waits at most
        /// <paramref name="timeout"/> for the writer and returns whether it
        /// finished. Call it only from a thread that holds no FanaBridge lock
        /// (process exit, a tool, a test).
        /// </summary>
        public bool Close(TimeSpan timeout)
        {
            while (true)
            {
                int s = Volatile.Read(ref _admission);
                if ((s & ClosedBit) != 0) break;
                if (Interlocked.CompareExchange(ref _admission, s | ClosedBit, s) == s) break;
            }
            Signal();
            if (Thread.CurrentThread == _thread) return false;
            return _thread.Join(timeout);
        }

        private bool TryAdmit()
        {
            if (_faulted || (Volatile.Read(ref _admission) & ClosedBit) != 0) return false;
            if ((Interlocked.Increment(ref _admission) & ClosedBit) != 0)
            {
                Interlocked.Decrement(ref _admission);
                return false;
            }
            return true;
        }

        private void Release() => Interlocked.Decrement(ref _admission);

        private void CountDrop() => Interlocked.Increment(ref _dropped);

        private void Publish(TraceEvent e)
        {
            var hook = TestHook;
            hook?.Invoke(TraceStage.Admitted);
            e.Thread = Environment.CurrentManagedThreadId;
            Action? claimed = hook == null ? null : (Action)(() => hook(TraceStage.Claimed));
            if (!_ring.TryEnqueue(e, claimed)) CountDrop();
        }

        private void Signal()
        {
            try { _signal.Set(); } catch { }
        }

        private static byte[] Copy(byte[]? data, int length)
        {
            if (data == null) return Array.Empty<byte>();
            if (length < 0 || length > data.Length) length = data.Length;
            var copy = new byte[length];
            Buffer.BlockCopy(data, 0, copy, 0, length);
            return copy;
        }

        // ── Writer side: its own thread ──────────────────────────────────

        private TextWriter? _out;
        private JsonTextWriter? _json;
        private bool _headerWritten;
        private FileIdentity? _fileIdentity;   // the session file, as it was when last closed
        private long _seq;
        private long _reportedDropped;

        private bool Stopping => (Volatile.Read(ref _admission) & ClosedBit) != 0;

        private void WriterLoop()
        {
            try
            {
                int handledCloses = 0;
                bool first = true;
                while (true)
                {
                    if (!first) _signal.WaitOne(_pollMs);
                    first = false;

                    bool stopping = Stopping;
                    if (stopping)
                    {
                        // Admission is closed; wait for every admitted producer
                        // to publish or count its drop before the final drain.
                        while ((Volatile.Read(ref _admission) & InFlightMask) != 0)
                            Thread.Sleep(1);
                    }

                    int closes = Volatile.Read(ref _closeRequests);
                    bool closePending = closes != handledCloses;
                    if (stopping || closePending || !_openOnlyWhileTransportsLive
                        || Volatile.Read(ref _liveTransports) > 0)
                    {
                        EnsureOpen();
                        Drain();
                    }

                    if (stopping)
                    {
                        WriteFooter();
                        CloseFile();
                        break;
                    }

                    if (closePending)
                    {
                        // A transport created since the request keeps the file open.
                        if (Volatile.Read(ref _liveTransports) <= 0) CloseFile();
                        handledCloses = closes;
                    }
                }
            }
            catch (Exception ex)
            {
                FaultReason = ex.Message;
                _faulted = true;
                try { Log.Warn("FanaBridge: HID trace stopped: " + ex.Message); } catch { }
            }
            finally
            {
                CloseFile();
                try { _signal.Dispose(); } catch { }
            }
        }

        private void EnsureOpen()
        {
            if (_out != null) return;
            bool reopen = _headerWritten;
            if (_directory != null)
            {
                if (_path == null)
                    _path = System.IO.Path.Combine(_directory,
                        HidTrace.FileName(_source, new DateTime(_anchorUtcTicks, DateTimeKind.Utc), SafePid()));
                _out = reopen ? Resume(_path) : OpenFile(_path);
            }
            else
            {
                _out = _openWriter!();
            }
            _json = new JsonTextWriter(_out) { Formatting = Formatting.None, CloseOutput = false };
            if (!_headerWritten)
            {
                WriteHeader();
                _out.Flush();
                _headerWritten = true;
            }
            _opened = true;
            if (_path != null && _directory != null)
            {
                try { Log.Info("FanaBridge: HID trace " + (reopen ? "reopened, appending to " : "started, writing ") + _path); }
                catch { }
            }
        }

        private void CloseFile()
        {
            var w = _out;
            _out = null;
            _json = null;
            if (w == null) return;
            try { w.Flush(); } catch { }
            if (w is StreamWriter sw && sw.BaseStream is FileStream fs)
            {
                try { _fileIdentity = FileIdentity.Of(fs); } catch { _fileIdentity = null; }
            }
            try { w.Dispose(); } catch { }
        }

        /// <summary>
        /// Reopens the session file a later transport generation appends to. It
        /// must be the same file, exactly as it was left: a file moved, replaced
        /// or truncated while closed would leave a file whose seq, events and
        /// footer describe a trace it does not hold. Then the session faults
        /// instead, and records why in what is left of the original file.
        /// </summary>
        private StreamWriter Resume(string path)
        {
            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read, 1 << 16);
            }
            catch (FileNotFoundException)
            {
                throw new TraceResumeException("the session file " + path + " was moved or deleted while it was closed; nothing after that was recorded");
            }

            string? problem = null;
            FileIdentity? now = null;
            try { now = FileIdentity.Of(stream); } catch { }
            var then = _fileIdentity;
            if (then != null && now != null && !then.SameFile(now))
                problem = "the session file " + path + " was replaced while it was closed; nothing after that was recorded";
            else if (then != null && stream.Length != then.Length)
            {
                problem = "the session file " + path + " changed size while it was closed (" + then.Length + " bytes, now " + stream.Length +
                          "); nothing after that was recorded";
                // Still the session's own file: say so in it, after what is left.
                try
                {
                    stream.Seek(0, SeekOrigin.End);
                    using (var w = new StreamWriter(stream, new UTF8Encoding(false), 1 << 10, leaveOpen: true))
                    {
                        var json = new JsonTextWriter(w) { Formatting = Formatting.None, CloseOutput = false };
                        long t = Timestamp();
                        json.WriteStartObject();
                        json.WritePropertyName("kind"); json.WriteValue("fault");
                        json.WritePropertyName("t"); json.WriteValue(FormatTime(UtcTicksAt(t)));
                        json.WritePropertyName("qpc"); json.WriteValue(t);
                        json.WritePropertyName("reason"); json.WriteValue(problem);
                        json.WriteEndObject();
                        w.Write('\n');
                    }
                }
                catch { }
            }
            if (problem != null)
            {
                stream.Dispose();
                throw new TraceResumeException(problem);
            }
            stream.Seek(0, SeekOrigin.End);
            return new StreamWriter(stream, new UTF8Encoding(false), 1 << 16);
        }

        private void Drain()
        {
            var w = _out!;
            var json = _json!;
            bool any = false;
            while (_ring.TryDequeue(out var e))
            {
                any |= WriteLossNoticeIfAny();
                WriteEvent(json, e!, ++_seq);
                w.Write('\n');
                Interlocked.Increment(ref _written);
                any = true;
            }
            any |= WriteLossNoticeIfAny();
            if (any) w.Flush();
        }

        private bool WriteLossNoticeIfAny()
        {
            long dropped = Interlocked.Read(ref _dropped);
            if (dropped == _reportedDropped) return false;
            long now = Timestamp();
            var json = _json!;
            json.WriteStartObject();
            json.WritePropertyName("kind"); json.WriteValue("dropped");
            json.WritePropertyName("t"); json.WriteValue(FormatTime(UtcTicksAt(now)));
            json.WritePropertyName("qpc"); json.WriteValue(now);
            json.WritePropertyName("count"); json.WriteValue(dropped - _reportedDropped);
            json.WritePropertyName("total"); json.WriteValue(dropped);
            json.WriteEndObject();
            _out!.Write('\n');
            _reportedDropped = dropped;
            return true;
        }

        private void WriteHeader()
        {
            var json = _json!;
            var core = typeof(TraceSession).Assembly;
            string? host = null, hostVersion = null;
            try
            {
                using (var p = Process.GetCurrentProcess())
                {
                    host = p.ProcessName;
                    hostVersion = p.MainModule?.FileVersionInfo.FileVersion;
                }
            }
            catch { }

            json.WriteStartObject();
            json.WritePropertyName("kind"); json.WriteValue("header");
            json.WritePropertyName("format"); json.WriteValue(FormatName);
            json.WritePropertyName("formatVersion"); json.WriteValue(FormatVersion);
            json.WritePropertyName("source"); json.WriteValue(_source);
            json.WritePropertyName("t"); json.WriteValue(FormatTime(_anchorUtcTicks));
            json.WritePropertyName("clock");
            json.WriteStartObject();
            json.WritePropertyName("qpc"); json.WriteValue(_anchorQpc);
            json.WritePropertyName("utc"); json.WriteValue(FormatTime(_anchorUtcTicks));
            json.WritePropertyName("frequency"); json.WriteValue(Stopwatch.Frequency);
            json.WriteEndObject();
            json.WritePropertyName("fanabridge");
            json.WriteValue(core.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                            ?? core.GetName().Version?.ToString());
            json.WritePropertyName("commit"); json.WriteValue(Metadata(core, "CommitHash"));
            json.WritePropertyName("build"); json.WriteValue(Metadata(core, "BuildConfiguration"));
            json.WritePropertyName("host"); json.WriteValue(host);
            json.WritePropertyName("hostVersion"); json.WriteValue(hostVersion);
            json.WritePropertyName("pid"); json.WriteValue(SafePid());
            json.WritePropertyName("capacity"); json.WriteValue(_ring.Capacity);
            WriteFields(json, _headerFields);
            json.WriteEndObject();
            _out!.Write('\n');
        }

        private void WriteFooter()
        {
            var json = _json!;
            long now = Timestamp();
            json.WriteStartObject();
            json.WritePropertyName("kind"); json.WriteValue("footer");
            json.WritePropertyName("t"); json.WriteValue(FormatTime(UtcTicksAt(now)));
            json.WritePropertyName("qpc"); json.WriteValue(now);
            json.WritePropertyName("events"); json.WriteValue(Written);
            json.WritePropertyName("dropped"); json.WriteValue(Dropped);
            json.WriteEndObject();
            _out!.Write('\n');
            _out.Flush();
        }

        private void WriteEvent(JsonTextWriter json, TraceEvent e, long seq)
        {
            json.WriteStartObject();
            json.WritePropertyName("t"); json.WriteValue(FormatTime(UtcTicksAt(e.Qpc)));
            json.WritePropertyName("seq"); json.WriteValue(seq);
            json.WritePropertyName("qpc"); json.WriteValue(e.Qpc);
            if (e.QpcEnd != 0) { json.WritePropertyName("qpcEnd"); json.WriteValue(e.QpcEnd); }
            json.WritePropertyName("thread"); json.WriteValue(e.Thread);
            if (e.Instance != 0) { json.WritePropertyName("instance"); json.WriteValue(e.Instance); }
            switch (e.Kind)
            {
                case TraceEventKind.Out:
                    json.WritePropertyName("kind"); json.WriteValue("out");
                    json.WritePropertyName("ch"); json.WriteValue(ChannelName(e.Channel));
                    if (e.Via != TraceWritePath.None) { json.WritePropertyName("via"); json.WriteValue(PathName(e.Via)); }
                    json.WritePropertyName("hex"); json.WriteValue(Hex(e.Data));
                    json.WritePropertyName("result"); json.WriteValue(OutcomeName(e.Outcome));
                    if (e.Written >= 0)
                    {
                        json.WritePropertyName("written"); json.WriteValue(e.Written);
                        if (e.Written < (e.Data?.Length ?? 0)) { json.WritePropertyName("short"); json.WriteValue(true); }
                    }
                    if (e.Error != null) { json.WritePropertyName("error"); json.WriteValue(e.Error); }
                    break;

                case TraceEventKind.In:
                    json.WritePropertyName("kind"); json.WriteValue("in");
                    json.WritePropertyName("ch"); json.WriteValue(ChannelName(e.Channel));
                    if (e.Channel == TraceChannel.Col03)
                    {
                        json.WritePropertyName("family"); json.WriteValue(FamilyName(e.Data));
                    }
                    json.WritePropertyName("hex"); json.WriteValue(Hex(e.Data));
                    break;

                default:
                    json.WritePropertyName("kind"); json.WriteValue("mark");
                    json.WritePropertyName("name"); json.WriteValue(e.Name);
                    if (e.Fields != null && e.Fields.Count > 0)
                    {
                        json.WritePropertyName("fields");
                        json.WriteStartObject();
                        WriteFields(json, e.Fields);
                        json.WriteEndObject();
                    }
                    break;
            }
            json.WriteEndObject();
        }

        private static void WriteFields(JsonTextWriter json, IReadOnlyList<KeyValuePair<string, object?>> fields)
        {
            foreach (var kv in fields)
            {
                json.WritePropertyName(kv.Key);
                switch (kv.Value)
                {
                    case null: json.WriteNull(); break;
                    case JToken token: token.WriteTo(json); break;
                    case string s: json.WriteValue(s); break;
                    case bool b: json.WriteValue(b); break;
                    case int i: json.WriteValue(i); break;
                    case long l: json.WriteValue(l); break;
                    case double d: json.WriteValue(d); break;
                    case byte[] bytes: json.WriteValue(Hex(bytes)); break;
                    default: json.WriteValue(Convert.ToString(kv.Value, CultureInfo.InvariantCulture)); break;
                }
            }
        }

        // ── Clock ────────────────────────────────────────────────────────

        /// <summary>
        /// Pairs a QPC reading with the precise UTC clock. Takes the tightest of
        /// a few brackets so the pair is within a microsecond or so.
        /// </summary>
        private static void ReadAnchor(out long qpc, out long utcTicks)
        {
            qpc = Timestamp();
            utcTicks = PreciseClock.UtcTicks();
            long best = long.MaxValue;
            for (int i = 0; i < 5; i++)
            {
                long before = Timestamp();
                long utc = PreciseClock.UtcTicks();
                long after = Timestamp();
                if (after - before < best)
                {
                    best = after - before;
                    qpc = before + (after - before) / 2;
                    utcTicks = utc;
                }
            }
        }

        /// <summary>The UTC time of a QPC reading, from the header's anchor pair.</summary>
        internal long UtcTicksAt(long qpc) => UtcTicksAt(qpc, _anchorQpc, _anchorUtcTicks, Stopwatch.Frequency);

        internal static long UtcTicksAt(long qpc, long anchorQpc, long anchorUtcTicks, long frequency)
        {
            long delta = qpc - anchorQpc;
            long seconds = delta / frequency;
            long remainder = delta % frequency;
            return anchorUtcTicks + seconds * TimeSpan.TicksPerSecond + remainder * TimeSpan.TicksPerSecond / frequency;
        }

        // ── Formatting ───────────────────────────────────────────────────

        internal static string FormatTime(long utcTicks) =>
            new DateTime(utcTicks, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

        internal static string ChannelName(TraceChannel channel) => channel == TraceChannel.Col01 ? "col01" : "col03";

        internal static string PathName(TraceWritePath via) => via == TraceWritePath.WriteFile ? "writefile" : "stream";

        internal static string OutcomeName(TraceOutcome outcome)
        {
            switch (outcome)
            {
                case TraceOutcome.Delivered: return "delivered";
                case TraceOutcome.Failed: return "failed";
                default: return "refused";
            }
        }

        private static string FamilyName(byte[]? data)
        {
            if (data == null || !Col03FrameClassifier.TryClassify(data, data.Length, out var family))
                return "other";
            switch (family)
            {
                case Col03Family.Identity: return "identity";
                case Col03Family.Itm: return "itm";
                case Col03Family.Srm: return "srm";
                default: return "tuning";
            }
        }

        private static readonly char[] HexDigits = "0123456789ABCDEF".ToCharArray();

        internal static string Hex(byte[]? data)
        {
            if (data == null || data.Length == 0) return "";
            var chars = new char[data.Length * 2];
            for (int i = 0; i < data.Length; i++)
            {
                chars[i * 2] = HexDigits[data[i] >> 4];
                chars[i * 2 + 1] = HexDigits[data[i] & 0xF];
            }
            return new string(chars);
        }

        private static string? Metadata(Assembly asm, string key)
        {
            foreach (var meta in asm.GetCustomAttributes<AssemblyMetadataAttribute>())
                if (string.Equals(meta.Key, key, StringComparison.OrdinalIgnoreCase))
                    return meta.Value;
            return null;
        }

        private static int SafePid()
        {
            try { using (var p = Process.GetCurrentProcess()) return p.Id; }
            catch { return 0; }
        }

        /// <summary>Creates a session file, shared for reading so it can be tailed live.</summary>
        internal static StreamWriter OpenFile(string path)
        {
            string? dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
            return new StreamWriter(stream, new UTF8Encoding(false), 1 << 16);
        }

        private sealed class TraceResumeException : IOException
        {
            public TraceResumeException(string message) : base(message) { }
        }

        /// <summary>Which file a handle is (volume and file index), and its length.</summary>
        private sealed class FileIdentity
        {
            public uint Volume;
            public ulong Index;
            public long Length;

            public bool SameFile(FileIdentity other) => Volume == other.Volume && Index == other.Index;

            public static FileIdentity? Of(FileStream stream)
            {
                var id = new FileIdentity { Length = stream.Length };
                if (GetFileInformationByHandle(stream.SafeFileHandle, out var info))
                {
                    id.Volume = info.VolumeSerialNumber;
                    id.Index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                }
                return id;
            }
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out ByHandleFileInformation info);
    }

    /// <summary>Points on the recording path where tests can pause a producer.</summary>
    internal enum TraceStage
    {
        /// <summary>Admitted, before claiming a slot.</summary>
        Admitted,

        /// <summary>Holding a claimed slot, before publishing it.</summary>
        Claimed,
    }
}
