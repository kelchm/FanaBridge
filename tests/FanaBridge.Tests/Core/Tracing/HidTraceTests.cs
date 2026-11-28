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
            _session = new TraceSession("test", () => _writer, null);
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
            Assert.Equal("col03", (string)outs[0]["ch"]!);
            Assert.Equal("FF010012", (string)outs[0]["hex"]!);
            Assert.Equal("not connected", (string)outs[1]["error"]!);
            Assert.Equal("length 2", (string)outs[2]["error"]!);

            var marks = lines.Where(l => (string)l["kind"]! == "mark").Select(l => (string)l["name"]!).ToList();
            Assert.Equal(new[] { "transport.created", "transport.disposed" }, marks);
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
