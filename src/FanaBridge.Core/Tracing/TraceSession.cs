#nullable enable
using System;
using System.Collections.Concurrent;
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
    /// One trace session: a bounded queue that any thread may add to without
    /// blocking, and a background thread that writes the queue to a JSON Lines
    /// file. See docs/hardware-testing.md for the format.
    ///
    /// Callers can be under the transport write lock, an encoder lock or the
    /// state lock, so the calling side does no I/O, takes no lock and never
    /// waits: it copies the report, takes a sequence number and enqueues on a
    /// lock-free queue. When the queue is full the event is dropped and counted,
    /// and the writer records the count where the gap is.
    /// </summary>
    public sealed class TraceSession
    {
        /// <summary>Format name written in every header.</summary>
        public const string FormatName = "fanabridge-trace";

        /// <summary>Format version written in every header.</summary>
        public const int FormatVersion = 1;

        /// <summary>Default queue bound, in events.</summary>
        public const int DefaultCapacity = 65536;

        private const int WriterPollMs = 50;

        private readonly ConcurrentQueue<TraceEvent> _queue = new ConcurrentQueue<TraceEvent>();
        private readonly int _capacity;
        private readonly string _source;
        private readonly IReadOnlyList<KeyValuePair<string, object?>> _headerFields;
        private readonly Func<TextWriter> _openWriter;
        private readonly ManualResetEventSlim _wake = new ManualResetEventSlim(false);
        private readonly Thread _thread;
        private readonly DateTime _started;

        private int _pending;
        private long _seq;
        private long _dropped;
        private long _written;
        private volatile bool _stopping;
        private volatile bool _faulted;

        internal TraceSession(string source, Func<TextWriter> openWriter, string? path,
            IReadOnlyList<KeyValuePair<string, object?>>? headerFields = null, int capacity = DefaultCapacity)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _openWriter = openWriter ?? throw new ArgumentNullException(nameof(openWriter));
            _headerFields = headerFields ?? Array.Empty<KeyValuePair<string, object?>>();
            _capacity = capacity;
            _started = PreciseClock.UtcNow();
            Path = path;
            _thread = new Thread(WriterLoop) { IsBackground = true, Name = "FanaBridge trace writer" };
            _thread.Start();
        }

        /// <summary>The file this session writes, or null when it writes elsewhere (tests).</summary>
        public string? Path { get; }

        /// <summary>Events dropped because the queue was full.</summary>
        public long Dropped => Interlocked.Read(ref _dropped);

        /// <summary>Events written so far, not counting the header and gap records.</summary>
        public long Written => Interlocked.Read(ref _written);

        /// <summary>True once the writer could not open or write its file; the session then records nothing.</summary>
        public bool Faulted => _faulted;

        // ── Producer side: any thread, any lock, never blocks ────────────

        /// <summary>Records a report sent to the device and how the send ended.</summary>
        public void Sent(TraceChannel channel, byte[] data, int length, TraceOutcome outcome, string? error = null)
        {
            Enqueue(new TraceEvent
            {
                Kind = TraceEventKind.Out,
                Channel = channel,
                Data = Copy(data, length),
                Outcome = outcome,
                Error = error,
            });
        }

        /// <summary>Records a report received from the device.</summary>
        public void Received(TraceChannel channel, byte[] data, int length)
        {
            Enqueue(new TraceEvent
            {
                Kind = TraceEventKind.In,
                Channel = channel,
                Data = Copy(data, length),
            });
        }

        /// <summary>
        /// Records a named marker. Field values may be strings, numbers, booleans,
        /// null or <see cref="JToken"/>s; anything else is written as its string form.
        /// </summary>
        public void Mark(string name, params (string Key, object? Value)[] fields)
        {
            KeyValuePair<string, object?>[]? list = null;
            if (fields != null && fields.Length > 0)
            {
                list = new KeyValuePair<string, object?>[fields.Length];
                for (int i = 0; i < fields.Length; i++)
                    list[i] = new KeyValuePair<string, object?>(fields[i].Key, fields[i].Value);
            }
            Mark(name, list);
        }

        /// <summary>Records a named marker with a prepared field list.</summary>
        public void Mark(string name, IReadOnlyList<KeyValuePair<string, object?>>? fields)
        {
            Enqueue(new TraceEvent { Kind = TraceEventKind.Mark, Name = name, Fields = fields });
        }

        /// <summary>
        /// Asks the writer to write out everything queued so far. Returns at
        /// once; the writer also writes out at least every 50 ms on its own.
        /// </summary>
        public void Flush() => _wake.Set();

        /// <summary>
        /// Stops accepting events, writes out the queue and a footer, and closes
        /// the file. Waits at most <paramref name="timeout"/> for the writer and
        /// returns whether it finished. Call it only from a thread that holds no
        /// FanaBridge lock (teardown, process exit, a test).
        /// </summary>
        public bool Close(TimeSpan timeout)
        {
            _stopping = true;
            _wake.Set();
            if (Thread.CurrentThread == _thread) return false;
            return _thread.Join(timeout);
        }

        private void Enqueue(TraceEvent e)
        {
            if (_stopping || _faulted) return;
            if (Interlocked.Increment(ref _pending) > _capacity)
            {
                Interlocked.Decrement(ref _pending);
                Interlocked.Increment(ref _dropped);
                return;
            }
            e.UtcTicks = PreciseClock.UtcTicks();
            e.Seq = Interlocked.Increment(ref _seq);
            e.Thread = Environment.CurrentManagedThreadId;
            _queue.Enqueue(e);
        }

        private static byte[] Copy(byte[] data, int length)
        {
            if (data == null) return Array.Empty<byte>();
            if (length < 0 || length > data.Length) length = data.Length;
            var copy = new byte[length];
            Buffer.BlockCopy(data, 0, copy, 0, length);
            return copy;
        }

        // ── Writer side: its own thread ──────────────────────────────────

        private void WriterLoop()
        {
            TextWriter? writer = null;
            try
            {
                writer = _openWriter();
                var json = new JsonTextWriter(writer) { Formatting = Formatting.None, CloseOutput = false };
                WriteHeader(json, writer);
                writer.Flush();
                if (Path != null)
                    Log.Info("FanaBridge: HID trace started, writing " + Path);

                long reportedDropped = 0;
                while (true)
                {
                    _wake.Wait(WriterPollMs);
                    _wake.Reset();

                    bool any = false;
                    while (_queue.TryDequeue(out var e))
                    {
                        Interlocked.Decrement(ref _pending);
                        reportedDropped = WriteGapIfAny(json, writer, reportedDropped);
                        WriteEvent(json, e);
                        writer.Write('\n');
                        Interlocked.Increment(ref _written);
                        any = true;
                    }
                    reportedDropped = WriteGapIfAny(json, writer, reportedDropped);
                    if (any) writer.Flush();

                    if (_stopping && _queue.IsEmpty)
                        break;
                }

                WriteFooter(json, writer);
                writer.Flush();
            }
            catch (Exception ex)
            {
                _faulted = true;
                Log.Warn("FanaBridge: HID trace stopped: " + ex.Message);
            }
            finally
            {
                try { writer?.Dispose(); } catch { }
            }
        }

        private long WriteGapIfAny(JsonTextWriter json, TextWriter writer, long reported)
        {
            long dropped = Interlocked.Read(ref _dropped);
            if (dropped == reported) return reported;
            json.WriteStartObject();
            json.WritePropertyName("kind"); json.WriteValue("dropped");
            json.WritePropertyName("t"); json.WriteValue(FormatTime(PreciseClock.UtcTicks()));
            json.WritePropertyName("count"); json.WriteValue(dropped - reported);
            json.WritePropertyName("total"); json.WriteValue(dropped);
            json.WriteEndObject();
            writer.Write('\n');
            return dropped;
        }

        private void WriteHeader(JsonTextWriter json, TextWriter writer)
        {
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
            json.WritePropertyName("t"); json.WriteValue(FormatTime(_started.Ticks));
            json.WritePropertyName("fanabridge");
            json.WriteValue(core.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                            ?? core.GetName().Version?.ToString());
            json.WritePropertyName("commit"); json.WriteValue(Metadata(core, "CommitHash"));
            json.WritePropertyName("build"); json.WriteValue(Metadata(core, "BuildConfiguration"));
            json.WritePropertyName("host"); json.WriteValue(host);
            json.WritePropertyName("hostVersion"); json.WriteValue(hostVersion);
            json.WritePropertyName("pid"); json.WriteValue(SafePid());
            json.WritePropertyName("capacity"); json.WriteValue(_capacity);
            WriteFields(json, _headerFields);
            json.WriteEndObject();
            writer.Write('\n');
        }

        private void WriteFooter(JsonTextWriter json, TextWriter writer)
        {
            json.WriteStartObject();
            json.WritePropertyName("kind"); json.WriteValue("footer");
            json.WritePropertyName("t"); json.WriteValue(FormatTime(PreciseClock.UtcTicks()));
            json.WritePropertyName("events"); json.WriteValue(Written);
            json.WritePropertyName("dropped"); json.WriteValue(Dropped);
            json.WriteEndObject();
            writer.Write('\n');
        }

        private static void WriteEvent(JsonTextWriter json, TraceEvent e)
        {
            json.WriteStartObject();
            json.WritePropertyName("t"); json.WriteValue(FormatTime(e.UtcTicks));
            json.WritePropertyName("seq"); json.WriteValue(e.Seq);
            json.WritePropertyName("thread"); json.WriteValue(e.Thread);
            switch (e.Kind)
            {
                case TraceEventKind.Out:
                    json.WritePropertyName("kind"); json.WriteValue("out");
                    json.WritePropertyName("ch"); json.WriteValue(ChannelName(e.Channel));
                    json.WritePropertyName("hex"); json.WriteValue(Hex(e.Data));
                    json.WritePropertyName("result"); json.WriteValue(OutcomeName(e.Outcome));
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

        internal static string FormatTime(long utcTicks) =>
            new DateTime(utcTicks, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

        internal static string ChannelName(TraceChannel channel) => channel == TraceChannel.Col01 ? "col01" : "col03";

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

        /// <summary>Opens a session file for appending, shared for reading so it can be tailed live.</summary>
        internal static TextWriter OpenFile(string path)
        {
            string? dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
            return new StreamWriter(stream, new UTF8Encoding(false), 1 << 16);
        }
    }
}
