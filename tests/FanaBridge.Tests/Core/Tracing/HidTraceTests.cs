using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Tracing;
using FanaBridge.Core.Transport;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanaBridge.Tests.Core.Tracing
{
    /// <summary>
    /// How the trace is switched on, and what the transport and connection
    /// monitor record into it. These install the process-wide session, so the
    /// suite's no-parallel setting (xunit.runner.json) matters here.
    /// </summary>
    public class HidTraceTests : IDisposable
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private readonly TraceSessionTests.GatedWriter _writer = new TraceSessionTests.GatedWriter(open: true);
        private readonly TraceSession _session;

        public HidTraceTests()
        {
            HidTrace.ResetForTest();
            _session = new TraceSession("test", () => _writer);
        }

        public void Dispose()
        {
            HidTrace.Install(null);
            _session.Close(Wait);
            HidTrace.ResetForTest();
        }

        private List<JObject> CloseAndRead()
        {
            HidTrace.Install(null);
            Assert.True(_session.Close(Wait));
            return TraceSessionTests.Lines(_writer.Text);
        }

        // The plugin starts a trace for a hardware test long after it built its
        // transport. The transport looks the session up at every send and read,
        // so it is recorded from then on, with its instance number, although
        // the trace never saw it being created.
        [Fact]
        public void A_session_started_after_a_transport_exists_still_records_that_transport()
        {
            using (var transport = new FanatecTransport())
            {
                Assert.Null(HidTrace.Session);
                HidTrace.Install(_session);

                var report = new byte[64];
                report[0] = 0xFF; report[1] = 0x01; report[2] = 0x02;
                Assert.False(((IDeviceTransport)transport).SendCol03(report));   // nothing is connected: refused, and recorded
            }

            var lines = CloseAndRead();
            var sent = Assert.Single(lines.Where(l => (string?)l["kind"] == "out"));
            Assert.Equal("col03", (string?)sent["ch"]);
            Assert.StartsWith("FF0102", (string?)sent["hex"]);
            Assert.Equal("refused", (string?)sent["result"]);
            Assert.True((int?)sent["instance"] > 0, "the report does not say which transport sent it");
            // It never registered with this session, so its disposal neither
            // marks the session nor asks it to close its file.
            Assert.DoesNotContain(lines, l => (string?)l["kind"] == "mark" && ((string?)l["name"] ?? "").StartsWith("transport.", StringComparison.Ordinal));
        }

        private static byte[] Report(byte sub)
        {
            var report = new byte[64];
            report[0] = 0xFF; report[1] = 0x01; report[2] = sub;
            return report;
        }

        // A hardware test has to know its trace can be written before it takes
        // the base, and must not record what the plugin sends before then.
        [Fact]
        public void A_prepared_session_opens_its_file_and_takes_markers_but_no_transport_records_into_it_until_it_is_attached()
        {
            string directory = Path.Combine(Path.GetTempPath(), "fanabridge-trace-test-" + Guid.NewGuid().ToString("N"));
            var prepared = HidTrace.Prepare(directory, "lab");
            try
            {
                Assert.True(prepared.WaitUntilOpen(Wait));
                Assert.True(File.Exists(prepared.Path));
                Assert.Null(HidTrace.Session);

                using (var transport = new FanatecTransport())
                {
                    ((IDeviceTransport)transport).SendCol03(Report(1));   // before: not this session's to record
                    prepared.Mark("before");

                    HidTrace.Attach(prepared);
                    Assert.Same(prepared, HidTrace.Session);
                    ((IDeviceTransport)transport).SendCol03(Report(2));
                    Assert.Throws<InvalidOperationException>(() => HidTrace.Attach(prepared));
                }
                Assert.True(HidTrace.Stop(Wait));

                var lines = TraceSessionTests.Lines(File.ReadAllText(prepared.Path!));
                Assert.Contains(lines, l => (string?)l["name"] == "before");
                var sent = Assert.Single(lines.Where(l => (string?)l["kind"] == "out"));
                Assert.StartsWith("FF0102", (string?)sent["hex"]);
                Assert.Equal("footer", (string?)lines.Last()["kind"]);
            }
            finally
            {
                HidTrace.Stop(Wait);
                prepared.Close(Wait);
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
            }
        }

        [Fact]
        public void A_prepared_session_whose_file_cannot_be_made_says_so_instead_of_opening()
        {
            // A folder cannot be made inside a file.
            string file = Path.GetTempFileName();
            try
            {
                var prepared = HidTrace.Prepare(Path.Combine(file, "session"), "lab");

                Assert.False(prepared.WaitUntilOpen(Wait));
                Assert.True(prepared.Faulted);
                Assert.False(string.IsNullOrEmpty(prepared.FaultReason));
                Assert.Null(HidTrace.Session);
                prepared.Close(Wait);
            }
            finally
            {
                File.Delete(file);
            }
        }

        [Fact]
        public void Tracing_is_off_without_the_environment_variable()
        {
            HidTrace.StartFromEnvironment(null);
            Assert.Null(HidTrace.Session);
            HidTrace.StartFromEnvironment("  ");
            Assert.Null(HidTrace.Session);
        }

        [Fact]
        public void The_environment_variable_starts_one_session_file_in_that_directory()
        {
            string dir = Path.Combine(Path.GetTempPath(), "fanabridge-trace-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                HidTrace.StartFromEnvironment(dir);
                var session = HidTrace.Session;
                Assert.NotNull(session);
                HidTrace.StartFromEnvironment(dir);   // read once per process
                Assert.Same(session, HidTrace.Session);

                session!.Mark("hello");
                Assert.True(HidTrace.Stop(Wait));
                Assert.Null(HidTrace.Session);

                string file = Assert.Single(Directory.GetFiles(dir, "fanabridge-plugin-*.jsonl"));
                var lines = TraceSessionTests.Lines(File.ReadAllText(file));
                Assert.Equal("plugin", (string)lines[0]["source"]!);
                Assert.Equal("hello", (string)lines[1]["name"]!);
                Assert.Equal("footer", (string)lines.Last()["kind"]!);
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
        }

        [Fact]
        public void A_bad_trace_directory_cannot_stop_a_transport_from_being_built()
        {
            // Path.Combine throws on a quote in .NET Framework. The writer
            // thread builds the path, so the failure stays inside the trace.
            HidTrace.StartFromEnvironment("C:\\traces\\\"quoted\"");
            var session = HidTrace.Session;
            Assert.NotNull(session);

            var transport = new FanatecTransport();
            Assert.False(((IDeviceTransport)transport).SendCol03(new byte[] { 0xFF, 0x01 }));
            transport.Dispose();
            Assert.True(TraceSessionTests.Eventually(() => session!.Faulted));
            Assert.True(HidTrace.Stop(Wait));
        }

        [Fact]
        public void Start_refuses_a_second_session()
        {
            string dir = Path.Combine(Path.GetTempPath(), "fanabridge-trace-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                HidTrace.Start(dir, "lab");
                Assert.Throws<InvalidOperationException>(() => HidTrace.Start(dir, "lab"));
                Assert.True(HidTrace.Stop(Wait));
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
        }

        [Fact]
        public void A_closed_transport_records_refused_sends_on_both_collections()
        {
            HidTrace.Install(_session);
            var transport = new FanatecTransport();
            IDeviceTransport io = transport;

            Assert.False(io.SendCol03(new byte[] { 0xFF, 0x01, 0x00, 0x12 }));
            Assert.False(io.SendCol01(new byte[] { 0x01, 0xF8, 0x09, 0x01, 0x02, 0x00, 0x00, 0x00 }));
            Assert.False(io.SendCol01(new byte[] { 0x01, 0xF8 }));
            transport.Dispose();

            var lines = CloseAndRead();
            var outs = lines.Where(l => (string)l["kind"]! == "out").ToList();
            Assert.Equal(3, outs.Count);
            Assert.All(outs, o => Assert.Equal("refused", (string)o["result"]!));
            Assert.All(outs, o => Assert.Null(o["via"]));
            Assert.All(outs, o => Assert.Null(o["qpcEnd"]));
            Assert.Equal("col03", (string)outs[0]["ch"]!);
            Assert.Equal("FF010012", (string)outs[0]["hex"]!);
            Assert.Equal("not connected", (string)outs[1]["error"]!);
            Assert.Equal("length 2", (string)outs[2]["error"]!);

            int instance = (int)lines.First(l => (string?)l["name"] == "transport.created")["fields"]!["instance"]!;
            Assert.All(outs, o => Assert.Equal(instance, (int)o["instance"]!));

            var marks = lines.Where(l => (string)l["kind"]! == "mark").Select(l => (string)l["name"]!).ToList();
            Assert.Equal(new[] { "transport.created", "transport.disposed" }, marks);
        }

        [Fact]
        public void Disposing_a_transport_twice_releases_the_trace_once()
        {
            HidTrace.Install(_session);
            var transport = new FanatecTransport();
            transport.Dispose();
            transport.Dispose();
            var names = CloseAndRead().Where(l => (string)l["kind"]! == "mark").Select(l => (string)l["name"]!).ToList();
            Assert.Equal(new[] { "transport.created", "transport.disposed" }, names);
        }

        [Fact]
        public void A_col01_fallback_records_each_write_attempt_with_its_own_outcome()
        {
            HidTrace.Install(_session);
            var transport = new FanatecTransport();
            var report = new byte[] { 0x01, 0xF8, 0x09, 0x01, 0x02, 0x00, 0x00, 0x00 };

            // The return values are what the transport returned before tracing.
            Assert.True(transport.SendDisplayReport(report, new FakeCol01 { StreamError = new IOException("stream broke") }));
            Assert.True(transport.SendDisplayReport(report, new FakeCol01 { StreamError = new IOException("stream broke"), HandleWritten = 5 }));
            Assert.False(transport.SendDisplayReport(report, new FakeCol01 { HasStream = false, HandleOk = false, HandleError = 31 }));
            Assert.False(transport.SendDisplayReport(report, new FakeCol01 { HasStream = false, HasHandle = false }));
            transport.Dispose();

            var outs = CloseAndRead().Where(l => (string)l["kind"]! == "out").ToList();
            Assert.Equal(6, outs.Count);

            // A failed stream write followed by a WriteFile is two attempts.
            Assert.Equal("stream", (string)outs[0]["via"]!);
            Assert.Equal("failed", (string)outs[0]["result"]!);
            Assert.Equal("stream broke", (string)outs[0]["error"]!);
            Assert.Equal("writefile", (string)outs[1]["via"]!);
            Assert.Equal("delivered", (string)outs[1]["result"]!);
            Assert.Equal(8, (int)outs[1]["written"]!);
            Assert.Null(outs[1]["short"]);
            Assert.Null(outs[1]["error"]);
            Assert.True((long)outs[1]["qpc"]! >= (long)outs[0]["qpcEnd"]!);

            // A WriteFile that wrote less than the report is marked short.
            Assert.Equal("failed", (string)outs[2]["result"]!);
            Assert.Equal("delivered", (string)outs[3]["result"]!);
            Assert.Equal(5, (int)outs[3]["written"]!);
            Assert.True((bool)outs[3]["short"]!);

            Assert.Equal("writefile", (string)outs[4]["via"]!);
            Assert.Equal("failed", (string)outs[4]["result"]!);
            Assert.Equal("WriteFile error 31", (string)outs[4]["error"]!);

            Assert.Equal("refused", (string)outs[5]["result"]!);
            Assert.Equal("not connected", (string)outs[5]["error"]!);
        }

        [Fact]
        public void A_failed_write_is_stamped_when_it_threw_not_when_its_error_text_was_built()
        {
            HidTrace.Install(_session);
            var transport = new FanatecTransport();
            var error = new SlowMessageException();
            Assert.False(transport.SendDisplayReport(new byte[8], new FakeCol01 { StreamError = error, HasHandle = false }));
            transport.Dispose();

            var failed = CloseAndRead().Single(l => (string)l["kind"]! == "out");
            Assert.True(error.ReadAt > 0);
            Assert.True((long)failed["qpcEnd"]! < error.ReadAt, "qpcEnd was sampled after the error text was evaluated");
        }

        [Fact]
        public void A_col01_read_is_stamped_before_its_timeout_is_restored()
        {
            HidTrace.Install(_session);
            var transport = new FanatecTransport();
            var source = new Col01Source(_session);
            Assert.Equal(8, transport.ReadCol01(new byte[8], 100, source));
            transport.Dispose();

            var lines = CloseAndRead();
            var read = lines.Single(l => (string)l["kind"]! == "in");
            var restored = lines.Single(l => (string?)l["name"] == "test.timeout-restored");
            Assert.True((long)read["qpc"]! < (long)restored["qpc"]!, "the read sorts after something that happened once it had returned");
            Assert.Equal(new[] { 100, 7 }, source.TimeoutsSet);
        }

        [Fact]
        public void A_failure_to_record_a_delivered_col01_write_does_not_trigger_the_fallback()
        {
            HidTrace.Install(_session);
            var transport = new FanatecTransport();
            _session.TestHook = s => { if (s == TraceStage.Admitted) throw new InvalidOperationException("trace broke"); };
            var sink = new FakeCol01();

            Assert.True(transport.SendDisplayReport(new byte[8], sink));
            Assert.Equal(1, sink.StreamWrites);
            Assert.Equal(0, sink.HandleWrites);
            Assert.Equal(1, _session.Dropped);

            _session.TestHook = null;
            transport.Dispose();
        }

        [Fact]
        public void The_reader_records_every_inbound_report_with_its_family()
        {
            HidTrace.Install(_session);
            var transport = new FanatecTransport();
            var queues = new Col03QueueSet();
            transport.BeginReaderSessionForTest(queues);

            var identity = new byte[64]; identity[0] = 0xFF; identity[1] = 0x08;
            var itm = new byte[64]; itm[0] = 0xFF; itm[1] = 0x05; itm[2] = 0x01;
            var axis = new byte[64]; axis[0] = 0x01; axis[1] = 0x7F;
            var frames = new Queue<byte[]>(new[] { identity, itm, axis });
            transport.Col03ReadLoop(new FrameSource(frames, () => transport.SignalStoppingForTest()), queues, 64);

            var ins = CloseAndRead().Where(l => (string)l["kind"]! == "in").ToList();
            Assert.Equal(new[] { "identity", "itm", "other" }, ins.Select(l => (string)l["family"]!).ToArray());
            Assert.All(ins, l => Assert.Equal(128, ((string)l["hex"]!).Length));
            Assert.Single(ins.Select(l => (int)l["instance"]!).Distinct());
        }

        [Fact]
        public void The_connection_monitor_marks_attempts_disconnects_and_reconnect_requests()
        {
            HidTrace.Install(_session);
            var wheelbase = new FakeConnection();
            bool connectResult = false;
            var monitor = new ConnectionMonitor(wheelbase, () => connectResult);

            monitor.TryInitialConnect();
            connectResult = true;
            for (int i = 0; i < 400 && !monitor.IsConnected; i++) monitor.Update();
            Assert.True(monitor.IsConnected);
            monitor.ForceReconnect();
            monitor.Update();
            wheelbase.Fail = true;
            monitor.Update();

            var marks = CloseAndRead().Where(l => (string)l["kind"]! == "mark").ToList();
            var names = marks.Select(l => (string)l["name"]!).ToList();
            Assert.Equal("monitor.connect-attempt", names[0]);
            Assert.True((bool)marks[0]["fields"]!["initial"]!);
            Assert.False((bool)marks[0]["fields"]!["ok"]!);
            Assert.Contains("monitor.reconnect-requested", names);
            var disconnects = marks.Where(m => (string)m["name"]! == "monitor.disconnect").ToList();
            Assert.Equal("reconnect requested", (string)disconnects[0]["fields"]!["reason"]!);
            Assert.StartsWith("Identity update failed", (string)disconnects[1]["fields"]!["reason"]!);
        }

        private sealed class FrameSource : FanatecTransport.ICol03Source
        {
            private readonly Queue<byte[]> _frames;
            private readonly Action _onEnd;
            public FrameSource(Queue<byte[]> frames, Action onEnd) { _frames = frames; _onEnd = onEnd; }
            public int ReadTimeout { set { } }

            public int Read(byte[] buffer, int offset, int count)
            {
                if (_frames.Count == 0)
                {
                    _onEnd();
                    throw new IOException("closed");
                }
                var f = _frames.Dequeue();
                Array.Copy(f, buffer, f.Length);
                return f.Length;
            }
        }

        /// <summary>An exception whose message takes a while to build, and notes when it was read.</summary>
        private sealed class SlowMessageException : IOException
        {
            public long ReadAt;

            public override string Message
            {
                get
                {
                    System.Threading.Thread.Sleep(5);
                    if (ReadAt == 0) ReadAt = TraceSession.Timestamp();
                    return "slow";
                }
            }
        }

        /// <summary>A col01 stream whose timeout restore records a marker, as other work after the read would.</summary>
        private sealed class Col01Source : FanatecTransport.ICol01Source
        {
            private readonly TraceSession _session;
            private int _timeout = 7;
            public readonly List<int> TimeoutsSet = new List<int>();
            public Col01Source(TraceSession session) { _session = session; }

            public int Read(byte[] buffer, int offset, int count)
            {
                buffer[0] = 0x01;
                return 8;
            }

            public int ReadTimeout
            {
                get => _timeout;
                set
                {
                    TimeoutsSet.Add(value);
                    if (TimeoutsSet.Count == 2)
                    {
                        System.Threading.Thread.Sleep(2);
                        _session.Mark("test.timeout-restored");
                    }
                    _timeout = value;
                }
            }
        }

        private sealed class FakeCol01 : FanatecTransport.ICol01Sink
        {
            public bool HasStream { get; set; } = true;
            public bool HasHandle { get; set; } = true;
            public Exception? StreamError;
            public bool HandleOk = true;
            public uint HandleWritten = 8;
            public int HandleError;
            public int StreamWrites, HandleWrites;

            public void WriteStream(byte[] data)
            {
                StreamWrites++;
                if (StreamError != null) throw StreamError;
            }

            public bool WriteHandle(byte[] data, out uint written, out int win32Error)
            {
                HandleWrites++;
                written = HandleOk ? HandleWritten : 0;
                win32Error = HandleOk ? 0 : HandleError;
                return HandleOk;
            }
        }

        private sealed class FakeConnection : IWheelbaseConnection
        {
            public bool Fail;
            public bool IsConnected => true;
            public bool IsDevicePresent => true;
            public void Disconnect() { }
            public bool UpdateIdentity()
            {
                if (Fail) throw new InvalidOperationException("boom");
                return false;
            }
        }
    }
}
