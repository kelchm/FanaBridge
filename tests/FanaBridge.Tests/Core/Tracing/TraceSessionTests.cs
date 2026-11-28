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
    /// The trace writer's contract: producers never wait for the writer or for
    /// each other, every admitted event is written or counted before the
    /// footer, sequence numbers are file order, timestamps are QPC readings at
    /// the I/O boundary, and teardown closes the file without waiting.
    /// Producer threads are bounded and released in finally blocks, so a
    /// regression fails the test instead of hanging the run.
    /// </summary>
    public class TraceSessionTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private const int LongPollMs = 600_000;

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

        /// <summary>Background threads that a test joins with a bound, and that never outlive it unobserved.</summary>
        internal sealed class BoundedThreads
        {
            private readonly List<Thread> _threads = new List<Thread>();
            private readonly List<Exception> _errors = new List<Exception>();

            public Thread Start(Action body)
            {
                var t = new Thread(() =>
                {
                    try { body(); }
                    catch (Exception ex) { lock (_errors) _errors.Add(ex); }
                }) { IsBackground = true };
                lock (_threads) _threads.Add(t);
                t.Start();
                return t;
            }

            /// <summary>True when every thread finished within <paramref name="timeout"/>; rethrows a thread's failure.</summary>
            public bool JoinAll(TimeSpan timeout)
            {
                var sw = Stopwatch.StartNew();
                foreach (var t in _threads)
                {
                    var left = timeout - sw.Elapsed;
                    if (left < TimeSpan.Zero || !t.Join(left)) return false;
                }
                lock (_errors)
                    if (_errors.Count > 0) throw new AggregateException(_errors);
                return true;
            }
        }

        internal static List<JObject> Lines(string text) =>
            text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(Parse).ToList();

        // Timestamps stay strings: the format's "t" is text, not a JSON date.
        private static JObject Parse(string line)
        {
            using (var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(line)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None })
                return JObject.Load(reader);
        }

        private static TraceSession NewSession(TextWriter writer, int capacity = TraceSession.DefaultCapacity,
            int pollMs = TraceSession.DefaultPollMs) =>
            new TraceSession("test", () => writer, null, null, capacity, false, pollMs);

        internal static string ReadShared(string path)
        {
            if (!File.Exists(path)) return "";
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(fs))
                return reader.ReadToEnd();
        }

        /// <summary>True when nobody holds the file open, including for writing.</summary>
        internal static bool IsClosed(string path)
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true;
            }
            catch (IOException) { return false; }
        }

        internal static bool Eventually(Func<bool> condition)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < Wait)
            {
                if (condition()) return true;
                Thread.Sleep(5);
            }
            return condition();
        }

        private static string NewTempDir() =>
            Path.Combine(Path.GetTempPath(), "fanabridge-trace-test-" + Guid.NewGuid().ToString("N"));

        [Fact]
        public void Writes_header_events_and_footer_in_order()
        {
            var writer = new GatedWriter(open: true);
            var session = NewSession(writer);

            long started = TraceSession.Timestamp();
            session.Sent(TraceChannel.Col03, new byte[] { 0xFF, 0x01, 0x00, 0xF8 }, 4, TraceOutcome.Delivered,
                started: started, instance: 7, via: TraceWritePath.Stream);
            session.Sent(TraceChannel.Col01, new byte[] { 0x01, 0xF8 }, 2, TraceOutcome.Failed, "broken pipe",
                started: TraceSession.Timestamp(), instance: 7, via: TraceWritePath.Stream);
            session.Received(TraceChannel.Col03, new byte[] { 0xFF, 0x08, 0x0C, 0x00 }.Concat(new byte[40]).ToArray(), 44, instance: 7);
            session.Mark("step.start", ("step", "paint"), ("index", 3));
            Assert.True(session.Close(Wait));

            var lines = Lines(writer.Text);
            var header = lines[0];
            Assert.Equal("header", (string)header["kind"]!);
            Assert.Equal(TraceSession.FormatName, (string)header["format"]!);
            Assert.Equal(2, (int)header["formatVersion"]!);
            Assert.Equal("test", (string)header["source"]!);
            Assert.NotNull(header["fanabridge"]);
            Assert.Equal(Stopwatch.Frequency, (long)header["clock"]!["frequency"]!);

            Assert.Equal("out", (string)lines[1]["kind"]!);
            Assert.Equal("col03", (string)lines[1]["ch"]!);
            Assert.Equal("stream", (string)lines[1]["via"]!);
            Assert.Equal("FF0100F8", (string)lines[1]["hex"]!);
            Assert.Equal("delivered", (string)lines[1]["result"]!);
            Assert.Equal(7, (int)lines[1]["instance"]!);
            Assert.Equal(started, (long)lines[1]["qpc"]!);
            Assert.True((long)lines[1]["qpcEnd"]! >= started);
            Assert.Null(lines[1]["error"]);
            Assert.Null(lines[1]["written"]);

            Assert.Equal("failed", (string)lines[2]["result"]!);
            Assert.Equal("broken pipe", (string)lines[2]["error"]!);
            Assert.Equal("col01", (string)lines[2]["ch"]!);

            Assert.Equal("in", (string)lines[3]["kind"]!);
            Assert.Equal("identity", (string)lines[3]["family"]!);
            Assert.Null(lines[3]["qpcEnd"]);

            Assert.Equal("mark", (string)lines[4]["kind"]!);
            Assert.Equal("step.start", (string)lines[4]["name"]!);
            Assert.Equal("paint", (string)lines[4]["fields"]!["step"]!);
            Assert.Equal(3, (int)lines[4]["fields"]!["index"]!);
            Assert.Null(lines[4]["instance"]);

            Assert.Equal("footer", (string)lines[5]["kind"]!);
            Assert.Equal(4, (int)lines[5]["events"]!);
            Assert.Equal(0, (int)lines[5]["dropped"]!);

            // seq is file order. Every "t" is the header's anchor plus the
            // event's QPC offset, so it never disagrees with qpc.
            var events = lines.Skip(1).Take(4).ToList();
            Assert.Equal(new long[] { 1, 2, 3, 4 }, events.Select(l => (long)l["seq"]!).ToArray());
            long anchorQpc = (long)header["clock"]!["qpc"]!;
            long anchorUtc = TraceTime((string)header["clock"]!["utc"]!);
            foreach (var e in events)
            {
                long expected = TraceSession.UtcTicksAt((long)e["qpc"]!, anchorQpc, anchorUtc, Stopwatch.Frequency);
                Assert.Equal(TraceSession.FormatTime(expected), (string)e["t"]!);
            }
            Assert.EndsWith("Z", (string)events[0]["t"]!);
        }

        private static long TraceTime(string t) =>
            DateTime.Parse(t, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime().Ticks;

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
            var threads = new BoundedThreads();
            try
            {
                Assert.True(writer.Entered.Wait(Wait), "writer thread never started writing");

                // The writer is parked inside its first write. A producer that
                // waited for it would never finish, and the join would time out.
                var report = new byte[64];
                threads.Start(() =>
                {
                    for (int i = 0; i < 10000; i++)
                        session.Sent(TraceChannel.Col03, report, report.Length, TraceOutcome.Delivered);
                });
                Assert.True(threads.JoinAll(Wait), "a producer waited for the blocked writer");
                Assert.Equal(0, session.Written);
            }
            finally
            {
                writer.Gate.Set();
                Assert.True(session.Close(Wait));
            }
            Assert.Equal(10000, session.Written);
        }

        [Fact]
        public void A_producer_paused_while_publishing_does_not_hold_up_the_others()
        {
            var writer = new GatedWriter(open: true);
            var session = NewSession(writer, capacity: 64);
            var paused = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            int pausedThread = -1;
            session.TestHook = stage =>
            {
                if (stage == TraceStage.Claimed && Environment.CurrentManagedThreadId == Volatile.Read(ref pausedThread))
                {
                    paused.Set();
                    release.Wait();
                }
            };

            var stuck = new BoundedThreads();
            var others = new BoundedThreads();
            const int producers = 4, each = 500;
            try
            {
                // One producer claims a slot and stops before publishing it.
                stuck.Start(() =>
                {
                    Volatile.Write(ref pausedThread, Environment.CurrentManagedThreadId);
                    session.Mark("paused");
                });
                Assert.True(paused.Wait(Wait), "the paused producer never claimed its slot");

                // The writer cannot read past that slot, so the ring fills
                // behind it. The other producers must still all return.
                for (int p = 0; p < producers; p++)
                    others.Start(() =>
                    {
                        for (int i = 0; i < each; i++) session.Mark("other", ("i", i));
                    });
                Assert.True(others.JoinAll(Wait), "a producer waited for the paused one");
                Assert.True(session.Dropped > 0, "the ring should have filled behind the paused slot");
            }
            finally
            {
                release.Set();
                Assert.True(stuck.JoinAll(Wait));
                Assert.True(session.Close(Wait));
            }

            var lines = Lines(writer.Text);
            var footer = lines.Last();
            Assert.Equal("footer", (string)footer["kind"]!);
            Assert.Equal(1 + producers * each, (long)footer["events"]! + (long)footer["dropped"]!);
            Assert.Contains(lines, l => (string?)l["name"] == "paused");
        }

        [Theory]
        [InlineData((int)TraceStage.Admitted)]
        [InlineData((int)TraceStage.Claimed)]
        public void Close_writes_an_event_admitted_before_it_before_the_footer(int stageValue)
        {
            var stage = (TraceStage)stageValue;
            var writer = new GatedWriter(open: true);
            var session = NewSession(writer);
            var paused = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            int pausedThread = -1;
            session.TestHook = s =>
            {
                if (s == stage && Environment.CurrentManagedThreadId == Volatile.Read(ref pausedThread))
                {
                    paused.Set();
                    release.Wait();
                }
            };

            var producer = new BoundedThreads();
            var closer = new BoundedThreads();
            bool closed = false;
            try
            {
                producer.Start(() =>
                {
                    Volatile.Write(ref pausedThread, Environment.CurrentManagedThreadId);
                    session.Mark("accepted");
                });
                Assert.True(paused.Wait(Wait));

                // Close while the producer is admitted but not yet published.
                // The writer must wait for it rather than see an empty ring and
                // write a clean footer.
                closer.Start(() => closed = session.Close(Wait));
                Assert.False(closer.JoinAll(TimeSpan.FromMilliseconds(300)), "Close finished while a producer was in flight");
                Assert.DoesNotContain("footer", writer.Text);

                // Admission is closed now: a new event is refused, not counted.
                session.Mark("too late");
            }
            finally
            {
                release.Set();
                Assert.True(producer.JoinAll(Wait));
                Assert.True(closer.JoinAll(Wait));
            }
            Assert.True(closed);

            var lines = Lines(writer.Text);
            Assert.Equal("accepted", (string)lines[1]["name"]!);
            Assert.Equal("footer", (string)lines[2]["kind"]!);
            Assert.Equal(1, (int)lines[2]["events"]!);
            Assert.Equal(0, (int)lines[2]["dropped"]!);
            Assert.Equal(3, lines.Count);
        }

        [Fact]
        public void Seq_is_file_order_and_each_thread_keeps_its_order_and_time()
        {
            var writer = new GatedWriter(open: true);
            var session = NewSession(writer);
            var threads = new BoundedThreads();
            const int producers = 8, each = 6000;
            var start = new ManualResetEventSlim(false);
            try
            {
                for (int p = 0; p < producers; p++)
                {
                    int id = p;
                    threads.Start(() =>
                    {
                        start.Wait();
                        for (int i = 0; i < each; i++) session.Mark("m", ("p", id), ("i", i));
                    });
                }
                start.Set();
                Assert.True(threads.JoinAll(Wait));
            }
            finally
            {
                start.Set();
                Assert.True(session.Close(Wait));
            }

            var marks = Lines(writer.Text).Where(l => (string)l["kind"]! == "mark").ToList();
            Assert.Equal(producers * each, marks.Count);
            Assert.Equal(0, session.Dropped);
            for (int k = 0; k < marks.Count; k++)
                Assert.Equal(k + 1, (long)marks[k]["seq"]!);

            foreach (var group in marks.GroupBy(m => (int)m["fields"]!["p"]!))
            {
                var mine = group.ToList();
                Assert.Equal(each, mine.Count);
                for (int k = 1; k < mine.Count; k++)
                {
                    Assert.Equal(k, (int)mine[k]["fields"]!["i"]!);
                    Assert.True((long)mine[k]["qpc"]! >= (long)mine[k - 1]["qpc"]!);
                    Assert.True(string.CompareOrdinal((string)mine[k]["t"]!, (string)mine[k - 1]["t"]!) >= 0);
                }
            }
        }

        [Fact]
        public void A_reply_recorded_before_its_request_returns_still_sorts_after_the_request()
        {
            var writer = new GatedWriter(open: true);
            var session = NewSession(writer);

            // The sender stamps the request just before its write call. The
            // device answers so fast that the reader records the reply before
            // the write call returns and the request is recorded.
            long submitted = TraceSession.Timestamp();
            var reply = new byte[64]; reply[0] = 0xFF; reply[1] = 0x08;
            session.Received(TraceChannel.Col03, reply, reply.Length);
            session.Sent(TraceChannel.Col03, new byte[] { 0xFF, 0x08 }, 2, TraceOutcome.Delivered,
                started: submitted, via: TraceWritePath.Stream);
            Assert.True(session.Close(Wait));

            var events = Lines(writer.Text).Where(l => l["seq"] != null).ToList();
            Assert.Equal(new[] { "in", "out" }, events.Select(e => (string)e["kind"]!).ToArray());
            var byTime = events.OrderBy(e => (long)e["qpc"]!).ThenBy(e => (long)e["seq"]!).ToList();
            Assert.Equal(new[] { "out", "in" }, byTime.Select(e => (string)e["kind"]!).ToArray());
        }

        [Fact]
        public void A_full_ring_drops_and_counts_and_the_file_notes_the_loss()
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
        public void A_recording_failure_is_contained_and_counted_as_a_drop()
        {
            var writer = new GatedWriter(open: true);
            var session = NewSession(writer);
            session.TestHook = s => { if (s == TraceStage.Admitted) throw new InvalidOperationException("boom"); };

            session.Sent(TraceChannel.Col01, new byte[8], 8, TraceOutcome.Delivered);
            session.Received(TraceChannel.Col03, new byte[64], 64);
            session.Mark("m");
            Assert.Equal(3, session.Dropped);

            session.TestHook = null;
            Assert.True(session.Close(Wait));
            Assert.Equal(3, (int)Lines(writer.Text).Last()["dropped"]!);
        }

        [Fact]
        public void Close_writes_out_everything_already_recorded()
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
        public void Flush_wakes_the_writer_without_waiting_for_its_poll()
        {
            string dir = NewTempDir();
            string path = Path.Combine(dir, "session.jsonl");
            // The writer would not look again for ten minutes on its own, so
            // only Flush can make the event appear within the test's bound.
            var session = new TraceSession("test", () => TraceSession.OpenFile(path), path, pollMs: LongPollMs);
            try
            {
                Assert.True(Eventually(() => ReadShared(path).Contains("\"header\"")));
                session.Mark("visible");
                Thread.Sleep(200);
                Assert.DoesNotContain("visible", ReadShared(path));

                session.Flush();
                Assert.True(Eventually(() => ReadShared(path).Contains("\"visible\"")), "Flush did not wake the writer");
                Assert.DoesNotContain("footer", ReadShared(path));
            }
            finally
            {
                Assert.True(session.Close(Wait));
                Assert.Contains("footer", File.ReadAllText(path));
                Directory.Delete(dir, recursive: true);
            }
        }

        [Fact]
        public void Teardown_closes_the_file_and_a_later_transport_appends_to_it()
        {
            string dir = NewTempDir();
            var session = TraceSession.ForDirectory("plugin", dir, null, openOnlyWhileTransportsLive: true, pollMs: LongPollMs);
            try
            {
                session.TransportCreated(1);
                session.Mark("first");
                session.Flush();
                Assert.True(Eventually(() => session.Path != null && ReadShared(session.Path).Contains("\"first\"")));
                string path = session.Path!;
                Assert.False(IsClosed(path));

                // The last transport goes: the writer drains and closes on its
                // own, with nothing waiting for it.
                session.TransportDisposed(1);
                Assert.True(Eventually(() => IsClosed(path)), "teardown left the trace file open");
                Assert.Contains("transport.disposed", File.ReadAllText(path));
                Assert.DoesNotContain("footer", File.ReadAllText(path));

                // A late event with no transport waits; it does not reopen the file.
                session.Mark("straggler");
                session.Flush();
                Thread.Sleep(200);
                Assert.True(IsClosed(path));

                // The next transport generation reopens the same file and appends.
                session.TransportCreated(2);
                session.Mark("second");
                session.Flush();
                Assert.True(Eventually(() => ReadShared(path).Contains("\"second\"")));
                Assert.Single(Directory.GetFiles(dir));

                session.TransportDisposed(2);
                Assert.True(Eventually(() => IsClosed(path)));

                // Process exit reopens once more for the footer.
                Assert.True(session.Close(Wait));
                Assert.True(IsClosed(path));

                var lines = Lines(File.ReadAllText(path));
                Assert.Single(lines, l => (string)l["kind"]! == "header");
                Assert.Equal("footer", (string)lines.Last()["kind"]!);
                var names = lines.Where(l => (string)l["kind"]! == "mark").Select(l => (string)l["name"]!).ToList();
                Assert.Equal(new[] { "transport.created", "first", "transport.disposed", "straggler",
                    "transport.created", "second", "transport.disposed" }, names);
                var seqs = lines.Where(l => l["seq"] != null).Select(l => (long)l["seq"]!).ToList();
                Assert.Equal(Enumerable.Range(1, seqs.Count).Select(i => (long)i), seqs);
            }
            finally
            {
                session.Close(Wait);
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
        }

        /// <summary>Opens a plugin session, records one generation and lets teardown close the file.</summary>
        private static (TraceSession Session, string Path) FirstGenerationClosed(string dir)
        {
            var session = TraceSession.ForDirectory("plugin", dir, null, openOnlyWhileTransportsLive: true, pollMs: LongPollMs);
            session.TransportCreated(1);
            session.Mark("first");
            session.Flush();
            Assert.True(Eventually(() => session.Path != null && ReadShared(session.Path).Contains("\"first\"")));
            session.TransportDisposed(1);
            Assert.True(Eventually(() => IsClosed(session.Path!)));
            return (session, session.Path!);
        }

        private static void NextGeneration(TraceSession session)
        {
            session.TransportCreated(2);
            session.Mark("second");
            session.Flush();
        }

        [Fact]
        public void A_session_file_moved_while_closed_faults_instead_of_starting_a_new_file()
        {
            string dir = NewTempDir();
            var (session, path) = FirstGenerationClosed(dir);
            try
            {
                string moved = path + ".moved";
                File.Move(path, moved);
                NextGeneration(session);

                Assert.True(Eventually(() => session.Faulted), "the session kept recording after its file was moved");
                Assert.Contains("moved or deleted", session.FaultReason);
                Assert.True(session.Close(Wait));
                Assert.False(File.Exists(path), "a replacement file was created");
                string text = File.ReadAllText(moved);
                Assert.DoesNotContain("second", text);
                Assert.DoesNotContain("footer", text);
            }
            finally
            {
                session.Close(Wait);
                Directory.Delete(dir, recursive: true);
            }
        }

        [Fact]
        public void A_session_file_truncated_while_closed_faults_and_says_so_in_the_file()
        {
            string dir = NewTempDir();
            var (session, path) = FirstGenerationClosed(dir);
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write))
                    fs.SetLength(fs.Length / 2);
                NextGeneration(session);

                Assert.True(Eventually(() => session.Faulted));
                Assert.True(session.Close(Wait));
                string text = File.ReadAllText(path);
                Assert.DoesNotContain("second", text);
                Assert.DoesNotContain("footer", text);
                var last = Lines(text.Substring(text.LastIndexOf("{\"kind\":\"fault\"", StringComparison.Ordinal))).Single();
                Assert.Contains("changed size", (string)last["reason"]!);
            }
            finally
            {
                session.Close(Wait);
                Directory.Delete(dir, recursive: true);
            }
        }

        [Fact]
        public void A_session_file_replaced_while_closed_faults_and_is_left_alone()
        {
            string dir = NewTempDir();
            var (session, path) = FirstGenerationClosed(dir);
            try
            {
                File.Move(path, path + ".moved");
                File.WriteAllText(path, "someone else's file\n");
                NextGeneration(session);

                Assert.True(Eventually(() => session.Faulted));
                Assert.Contains("replaced", session.FaultReason);
                Assert.True(session.Close(Wait));
                Assert.Equal("someone else's file\n", File.ReadAllText(path));
            }
            finally
            {
                session.Close(Wait);
                Directory.Delete(dir, recursive: true);
            }
        }

        [Fact]
        public void A_completion_time_taken_at_the_I_O_boundary_is_the_one_recorded()
        {
            var writer = new GatedWriter(open: true);
            var session = NewSession(writer);
            long started = TraceSession.Timestamp();
            long completed = started + 5;
            session.Sent(TraceChannel.Col03, new byte[] { 0xFF, 0x01 }, 2, TraceOutcome.Failed, "late text",
                started, via: TraceWritePath.Stream, completed: completed);
            session.Received(TraceChannel.Col03, new byte[] { 0xFF, 0x08 }, 2, completed: completed + 1);
            Assert.True(session.Close(Wait));

            var events = Lines(writer.Text).Where(l => l["seq"] != null).ToList();
            Assert.Equal(completed, (long)events[0]["qpcEnd"]!);
            Assert.Equal(completed + 1, (long)events[1]["qpc"]!);
        }

        [Fact]
        public void A_path_the_writer_cannot_build_faults_the_trace_and_nothing_else()
        {
            var session = TraceSession.ForDirectory("plugin", "C:\\bad\"dir", null, openOnlyWhileTransportsLive: false);
            Assert.True(Eventually(() => session.Faulted));
            session.Mark("ignored");
            Assert.Equal(0, session.Dropped);
            Assert.True(session.Close(Wait));
        }

        [Fact]
        public void A_writer_that_cannot_open_faults_quietly_and_records_nothing()
        {
            var session = new TraceSession("test", () => throw new IOException("disk gone"));
            Assert.True(Eventually(() => session.Faulted));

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
