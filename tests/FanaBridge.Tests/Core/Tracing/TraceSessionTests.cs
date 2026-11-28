using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using FanaBridge.Core.Tracing;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanaBridge.Tests.Core.Tracing
{
    /// <summary>
    /// The trace writer's contract: producers never wait or do I/O, overflow
    /// drops and counts instead of blocking, and closing writes out everything
    /// that was queued.
    /// </summary>
    public class TraceSessionTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

        /// <summary>A text writer whose writes block until the gate opens.</summary>
        internal sealed class GatedWriter : TextWriter
        {
            private readonly StringBuilder _sb = new StringBuilder();
            public readonly ManualResetEventSlim Gate;
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);

            public GatedWriter(bool open) { Gate = new ManualResetEventSlim(open); }

            public override Encoding Encoding => Encoding.UTF8;

            private void Pass()
            {
                Entered.Set();
                Gate.Wait();
            }

            public override void Write(char value) { Pass(); lock (_sb) _sb.Append(value); }
            public override void Write(string value) { Pass(); lock (_sb) _sb.Append(value); }
            public override void Write(char[] buffer, int index, int count) { Pass(); lock (_sb) _sb.Append(buffer, index, count); }

            public string Text { get { lock (_sb) return _sb.ToString(); } }
        }

        internal static List<JObject> Lines(string text) =>
            text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(Parse).ToList();

        // Timestamps stay strings: the format's "t" is text, not a JSON date.
        private static JObject Parse(string line)
        {
            using (var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(line)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None })
                return JObject.Load(reader);
        }

        private static TraceSession NewSession(TextWriter writer, int capacity = TraceSession.DefaultCapacity) =>
            new TraceSession("test", () => writer, null, null, capacity);

        [Fact]
        public void Writes_header_events_and_footer_in_order()
        {
            var writer = new GatedWriter(open: true);
            var session = NewSession(writer);

            session.Sent(TraceChannel.Col03, new byte[] { 0xFF, 0x01, 0x00, 0xF8 }, 4, TraceOutcome.Delivered);
            session.Sent(TraceChannel.Col01, new byte[] { 0x01, 0xF8 }, 2, TraceOutcome.Failed, "broken pipe");
            session.Received(TraceChannel.Col03, new byte[] { 0xFF, 0x08, 0x0C, 0x00 }.Concat(new byte[40]).ToArray(), 44);
            session.Mark("step.start", ("step", "paint"), ("index", 3));
            Assert.True(session.Close(Wait));

            var lines = Lines(writer.Text);
            Assert.Equal("header", (string)lines[0]["kind"]!);
            Assert.Equal(TraceSession.FormatName, (string)lines[0]["format"]!);
            Assert.Equal("test", (string)lines[0]["source"]!);
            Assert.NotNull(lines[0]["fanabridge"]);

            Assert.Equal("out", (string)lines[1]["kind"]!);
            Assert.Equal("col03", (string)lines[1]["ch"]!);
            Assert.Equal("FF0100F8", (string)lines[1]["hex"]!);
            Assert.Equal("delivered", (string)lines[1]["result"]!);
            Assert.Null(lines[1]["error"]);

            Assert.Equal("failed", (string)lines[2]["result"]!);
            Assert.Equal("broken pipe", (string)lines[2]["error"]!);
            Assert.Equal("col01", (string)lines[2]["ch"]!);

            Assert.Equal("in", (string)lines[3]["kind"]!);
            Assert.Equal("identity", (string)lines[3]["family"]!);

            Assert.Equal("mark", (string)lines[4]["kind"]!);
            Assert.Equal("step.start", (string)lines[4]["name"]!);
            Assert.Equal("paint", (string)lines[4]["fields"]!["step"]!);
            Assert.Equal(3, (int)lines[4]["fields"]!["index"]!);

            Assert.Equal("footer", (string)lines[5]["kind"]!);
            Assert.Equal(4, (int)lines[5]["events"]!);
            Assert.Equal(0, (int)lines[5]["dropped"]!);

            // Sequence numbers are strictly increasing; timestamps never go back.
            var events = lines.Skip(1).Take(4).ToList();
            Assert.Equal(new long[] { 1, 2, 3, 4 }, events.Select(l => (long)l["seq"]!).ToArray());
            var times = events.Select(l => DateTime.Parse((string)l["t"]!, null, System.Globalization.DateTimeStyles.RoundtripKind)).ToList();
            for (int i = 1; i < times.Count; i++) Assert.True(times[i] >= times[i - 1]);
            Assert.EndsWith("Z", (string)events[0]["t"]!);
        }

        [Fact]
        public void A_send_records_a_private_copy_of_the_report()
        {
            var writer = new GatedWriter(open: false);
            var session = NewSession(writer);
            var buf = new byte[] { 0xFF, 0x01, 0x00, 0x11 };
            session.Sent(TraceChannel.Col03, buf, buf.Length, TraceOutcome.Delivered);
            buf[3] = 0x22;   // an encoder reuses its pooled buffer straight away
            writer.Gate.Set();
            Assert.True(session.Close(Wait));
            Assert.Equal("FF010011", (string)Lines(writer.Text)[1]["hex"]!);
        }

        [Fact]
        public void Producers_never_wait_for_a_blocked_writer()
        {
            var writer = new GatedWriter(open: false);
            var session = NewSession(writer);
            Assert.True(writer.Entered.Wait(Wait), "writer thread never started writing");

            var report = new byte[64];
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 10000; i++)
                session.Sent(TraceChannel.Col03, report, report.Length, TraceOutcome.Delivered);
            sw.Stop();

            // The writer is parked inside its first write. If any producer call
            // waited for it, this loop would never finish; the bound is generous
            // and only guards against a regression to a blocking hand-off.
            Assert.True(sw.ElapsedMilliseconds < 2000, "10k enqueues took " + sw.ElapsedMilliseconds + " ms");
            Assert.Equal(0, session.Written);

            writer.Gate.Set();
            Assert.True(session.Close(Wait));
            Assert.Equal(10000, session.Written);
        }

        [Fact]
        public void A_full_queue_drops_and_counts_and_the_file_says_where()
        {
            var writer = new GatedWriter(open: false);
            var session = NewSession(writer, capacity: 10);
            Assert.True(writer.Entered.Wait(Wait));

            var report = new byte[] { 0xFF, 0x01 };
            for (int i = 0; i < 100; i++)
                session.Sent(TraceChannel.Col03, report, report.Length, TraceOutcome.Delivered);

            Assert.Equal(90, session.Dropped);

            writer.Gate.Set();
            Assert.True(session.Close(Wait));

            var lines = Lines(writer.Text);
            Assert.Equal(10, lines.Count(l => (string)l["kind"]! == "out"));
            var gap = lines.Single(l => (string)l["kind"]! == "dropped");
            Assert.Equal(90, (int)gap["count"]!);
            Assert.Equal(90, (int)lines.Last()["dropped"]!);
        }

        [Fact]
        public void Close_writes_out_everything_already_queued()
        {
            var writer = new GatedWriter(open: true);
            var session = NewSession(writer);
            for (int i = 0; i < 5000; i++)
                session.Mark("m", ("i", i));
            Assert.True(session.Close(Wait));

            var marks = Lines(writer.Text).Where(l => (string)l["kind"]! == "mark").ToList();
            Assert.Equal(5000, marks.Count);
            Assert.Equal(4999, (int)marks.Last()["fields"]!["i"]!);
        }

        [Fact]
        public void Events_after_close_are_ignored()
        {
            var writer = new GatedWriter(open: true);
            var session = NewSession(writer);
            Assert.True(session.Close(Wait));
            session.Mark("late");
            Assert.DoesNotContain("late", writer.Text);
            Assert.Equal(0, session.Dropped);
        }

        [Fact]
        public void Flush_makes_queued_events_visible_in_the_file_while_open()
        {
            string dir = Path.Combine(Path.GetTempPath(), "fanabridge-trace-test-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(dir, "session.jsonl");
            var session = new TraceSession("test", () => TraceSession.OpenFile(path), path);
            try
            {
                session.Mark("visible");
                session.Flush();

                var sw = Stopwatch.StartNew();
                string text = "";
                while (sw.Elapsed < Wait)
                {
                    if (File.Exists(path))
                    {
                        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        using (var reader = new StreamReader(fs))
                            text = reader.ReadToEnd();
                        if (text.Contains("visible")) break;
                    }
                    Thread.Sleep(10);
                }
                Assert.Contains("\"visible\"", text);
                Assert.DoesNotContain("footer", text);
            }
            finally
            {
                Assert.True(session.Close(Wait));
                Assert.Contains("footer", File.ReadAllText(path));
                Directory.Delete(dir, recursive: true);
            }
        }

        [Fact]
        public void A_writer_that_cannot_open_faults_quietly_and_records_nothing()
        {
            var session = new TraceSession("test", () => throw new IOException("disk gone"), null);
            var sw = Stopwatch.StartNew();
            while (!session.Faulted && sw.Elapsed < Wait) Thread.Sleep(5);
            Assert.True(session.Faulted);

            session.Mark("ignored");
            Assert.Equal(0, session.Dropped);
            Assert.True(session.Close(Wait));
        }

        [Fact]
        public void Mark_fields_accept_json_tokens_and_bytes()
        {
            var writer = new GatedWriter(open: true);
            var session = NewSession(writer);
            session.Mark("answer", ("answers", new JObject { ["rev"] = "dark" }), ("raw", new byte[] { 0xAB }), ("none", null));
            Assert.True(session.Close(Wait));
            var f = Lines(writer.Text)[1]["fields"]!;
            Assert.Equal("dark", (string)f["answers"]!["rev"]!);
            Assert.Equal("AB", (string)f["raw"]!);
            Assert.Equal(JTokenType.Null, f["none"]!.Type);
        }
    }
}
