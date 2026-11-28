using System;
using System.IO;
using System.Linq;
using FanaBridge.Core.Tracing;
using FanaBridge.HardwareLab.Traces;
using FanaBridge.Tests.Core.Tracing;
using Xunit;

namespace FanaBridge.Tests.Tools.HardwareLab.Traces
{
    public class TraceDiffTests
    {
        private const string Rev = "FF0100F800F800";
        private const string RevBlank = "FF0100";
        private const string Seg222 = "01F80901025B5B5B";
        private const string SegBlank = "01F8090102000000";
        private const string ItmValue = "FF050103000100341C";

        private static TraceFixture Session(Action<TraceFixture> body)
        {
            var f = new TraceFixture();
            body(f);
            return f;
        }

        // A two-step session: a human pull, then an automated wait.
        private static TraceFixture Baseline(double pullMs = 4000, double segBlankAt = 50, bool blankRev = true) => Session(f =>
        {
            f.Step(0, "pull", "instruct", human: true)
             .Identity(pullMs - 500, 0x00)
             .Out(pullMs - 500 + segBlankAt, "col01", SegBlank);
            if (blankRev) f.Out(pullMs - 500 + segBlankAt + 1, "col03", RevBlank);
            f.Step(pullMs, "settle")
             .Out(pullMs + 100, "col03", Rev)
             .Out(pullMs + 120, "col01", Seg222)
             .Finish(pullMs + 3000);
        });

        [Fact]
        public void Identical_traffic_is_the_same_even_when_the_human_took_longer()
        {
            var diff = TraceDiff.Compare(Baseline(4000).Set("a"), Baseline(9000).Set("b"));
            Assert.True(diff.Identical, diff.ToText());
            Assert.Contains("Verdict: SAME", diff.ToText());
            Assert.Equal("same", (string)diff.ToJson()["verdict"]!);
        }

        [Fact]
        public void A_missing_blank_is_a_difference_on_its_channel()
        {
            var diff = TraceDiff.Compare(Baseline().Set("a"), Baseline(blankRev: false).Set("b"));
            Assert.False(diff.Identical);
            var step = diff.Steps.Single(s => s.Id == "pull");
            Assert.Equal(StepVerdict.Different, step.Verdict);
            var rev = step.Channels.Single(c => c.Channel == "led.rev");
            var edit = Assert.Single(rev.Edits);
            Assert.Equal(EditOp.OnlyA, edit.Op);
            Assert.Equal("blank", edit.A!.Label);
            Assert.Equal(StepVerdict.Same, diff.Steps.Single(s => s.Id == "settle").Verdict);
            Assert.Contains("- only in A: FF01… [blank]", diff.ToText());
        }

        [Fact]
        public void Timing_counts_only_in_steps_nobody_touches()
        {
            var a = Session(f => f.Step(0, "auto").Out(100, "col03", Rev).Step(5000, "human", "instruct", true).Out(5100, "col01", Seg222).Finish(9000));
            var b = Session(f => f.Step(0, "auto").Out(400, "col03", Rev).Step(5000, "human", "instruct", true).Out(7900, "col01", Seg222).Finish(9000));
            var diff = TraceDiff.Compare(a.Set(), b.Set());
            Assert.Equal(StepVerdict.Timing, diff.Steps.Single(s => s.Id == "auto").Verdict);
            Assert.Equal(StepVerdict.Same, diff.Steps.Single(s => s.Id == "human").Verdict);

            var loose = TraceDiff.Compare(a.Set(), b.Set(), new DiffOptions { ToleranceMs = 500 });
            Assert.True(loose.Identical);
        }

        [Fact]
        public void Repeats_fold_together_but_a_much_higher_rate_counts()
        {
            var a = Session(f =>
            {
                f.Step(0, "idle");
                for (int i = 0; i < 3; i++) f.Out(100 + i * 500, "col03", ItmValue);
                f.Finish(2000);
            });
            var b = Session(f =>
            {
                f.Step(0, "idle");
                for (int i = 0; i < 4; i++) f.Out(100 + i * 400, "col03", ItmValue);
                f.Finish(2000);
            });
            Assert.True(TraceDiff.Compare(a.Set(), b.Set()).Identical);

            var flood = Session(f =>
            {
                f.Step(0, "idle");
                for (int i = 0; i < 100; i++) f.Out(100 + i * 16, "col03", ItmValue);
                f.Finish(2000);
            });
            var diff = TraceDiff.Compare(a.Set(), flood.Set());
            var edit = diff.Steps.Single().Channels.Single().Edits.Single();
            Assert.True(edit.RateChanged);
            Assert.Equal(StepVerdict.Different, diff.Steps.Single().Verdict);
        }

        [Fact]
        public void The_same_reports_in_a_different_order_across_channels_count_in_automated_steps()
        {
            var a = Session(f => f.Step(0, "auto").Out(10, "col01", SegBlank).Out(20, "col03", Rev).Finish(1000));
            var b = Session(f => f.Step(0, "auto").Out(10, "col03", Rev).Out(20, "col01", SegBlank).Finish(1000));
            var diff = TraceDiff.Compare(a.Set(), b.Set(), new DiffOptions { ToleranceMs = 1000 });
            var step = diff.Steps.Single();
            Assert.Equal(StepVerdict.Order, step.Verdict);
            Assert.Contains("display.7seg", step.OrderNote);
        }

        [Fact]
        public void Received_reports_are_listed_but_count_only_when_strict()
        {
            var a = Session(f => f.Step(0, "s").Identity(10, 0x0C, 1).Finish(1000));
            var b = Session(f => f.Step(0, "s").Identity(10, 0x0C, 1).Identity(20, 0x00).Identity(900, 0x0C, 1).Finish(1000));
            Assert.True(TraceDiff.Compare(a.Set(), b.Set()).Identical);
            Assert.False(TraceDiff.Compare(a.Set(), b.Set(), new DiffOptions { StrictInput = true }).Identical);
        }

        [Fact]
        public void Unpaired_steps_redone_steps_and_dropped_events_are_reported()
        {
            var a = Session(f => f.Step(0, "x").Out(10, "col03", Rev).Step(100, "only-a").Finish(200));
            var b = Session(f => f.Step(0, "x").Out(10, "col03", RevBlank).Redo(50, "x", 0).Out(60, "col03", Rev).Dropped(70, 12).Finish(200));
            var diff = TraceDiff.Compare(a.Set(), b.Set(), new DiffOptions { ToleranceMs = 1000 });

            var x = diff.Steps.Single(s => s.Id == "x");
            Assert.Equal(StepVerdict.Same, x.Verdict);   // the last attempt is compared
            Assert.Equal(2, x.AttemptsB);
            Assert.Equal(StepVerdict.OnlyInA, diff.Steps.Single(s => s.Id == "only-a").Verdict);
            Assert.Contains(diff.Warnings, w => w.Contains("12 events were dropped"));
        }

        [Fact]
        public void A_SimHub_session_merges_the_lab_steps_with_the_plugin_trace_by_time()
        {
            var steps = new TraceFixture("lab-steps").Step(0, "pull", "instruct", true).Step(1000, "settle").Finish(3000);
            var plugin = new TraceFixture("plugin").Out(500, "col01", SegBlank).Out(1500, "col03", Rev).Finish(3000);
            var set = TraceFixture.Merge(("lab.jsonl", steps), ("plugin.jsonl", plugin));

            var segs = StepSegments.Split(set);
            Assert.Equal("display.7seg", ReportClassifier.Channel(segs.Single(s => s.Id == "pull").Events.Single()));
            Assert.Equal("led.rev", ReportClassifier.Channel(segs.Single(s => s.Id == "settle").Events.Single()));
            Assert.True(TraceDiff.Compare(set, set).Identical);
        }

        [Fact]
        public void Files_on_one_QPC_timeline_merge_by_QPC_even_when_their_UTC_anchors_disagree()
        {
            // The lab's anchor is 20 ms early, so by "t" the second step starts
            // before the plugin's blank; by QPC the blank came first.
            var steps = new TraceFixture("lab-steps", utcSkewMs: -20).Step(0, "pull", "instruct", true).Step(1000, "settle").Finish(3000);
            var plugin = new TraceFixture("plugin").Out(990, "col01", SegBlank).Finish(3000);
            var set = TraceFixture.Merge(("lab.jsonl", steps), ("plugin.jsonl", plugin));

            Assert.True(set.MergedByQpc);
            Assert.Empty(set.Warnings);
            var segs = StepSegments.Split(set);
            Assert.Single(segs.Single(s => s.Id == "pull").Events);
            Assert.Empty(segs.Single(s => s.Id == "settle").Events);
        }

        [Fact]
        public void Files_without_QPC_merge_by_UTC_time_and_say_so()
        {
            var steps = new TraceFixture("lab-steps", legacy: true).Step(0, "pull", "instruct", true).Step(1000, "settle").Finish(3000);
            var plugin = new TraceFixture("plugin", legacy: true).Out(1500, "col03", Rev).Finish(3000);
            var set = TraceFixture.Merge(("lab.jsonl", steps), ("plugin.jsonl", plugin));

            Assert.False(set.MergedByQpc);
            Assert.Contains(set.Warnings, w => w.Contains("do not share one QPC timeline"));
            Assert.Single(StepSegments.Split(set).Single(s => s.Id == "settle").Events);
        }

        [Fact]
        public void A_short_write_is_a_difference_from_a_full_one()
        {
            TraceFixture With(int written) => new TraceFixture()
                .Step(0, "paint", "set")
                .Out(10, "col01", SegBlank, "failed")
                .Out(11, "col01", SegBlank, via: "writefile", written: written)
                .Finish(100);

            Assert.True(TraceDiff.Compare(With(8).Set("a"), With(8).Set("b")).Identical);
            var diff = TraceDiff.Compare(With(8).Set("a"), With(5).Set("b"));
            Assert.False(diff.Identical);
            Assert.Contains("(short)", diff.ToText(verbose: true));
        }

        [Fact]
        public void A_trace_written_by_Core_reads_back_with_its_markers_and_reports()
        {
            var writer = new TraceSessionTests.GatedWriter(open: true);
            var session = new TraceSession("lab", () => writer, null);
            session.Mark("step.start", ("index", 0), ("id", "set-rev"), ("type", "set"), ("human", false));
            session.Sent(TraceChannel.Col03, new byte[] { 0xFF, 0x01, 0x00, 0xF8, 0x00 }, 5, TraceOutcome.Delivered);
            session.Received(TraceChannel.Col03, new byte[] { 0xFF, 0x05, 0x01, 0x03, 0x00 }, 5);
            Assert.True(session.Close(TimeSpan.FromSeconds(10)));

            var set = new TraceSet();
            set.Add("core.jsonl", writer.Text);
            set.Sort();
            Assert.Empty(set.Warnings);
            Assert.True(set.MergedByQpc);
            Assert.All(set.Records, r => Assert.NotNull(r.Qpc));
            var seg = StepSegments.Split(set).Single();
            Assert.Equal("set-rev", seg.Id);
            Assert.Equal(new[] { "led.rev", "in.itm" }, seg.Events.Select(ReportClassifier.Channel).ToArray());
        }

        [Fact]
        public void Loads_a_session_folder_and_warns_about_a_file_cut_short()
        {
            string dir = Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "lab.jsonl"), new TraceFixture("lab-steps").Step(0, "a").Finish(10).ToString());
                File.WriteAllText(Path.Combine(dir, "plugin.jsonl"), new TraceFixture("plugin").Out(5, "col03", Rev).ToString() + "{\"t\":\"2026");
                var set = TraceSet.Load(dir);
                Assert.Equal(2, set.Files.Count);
                Assert.Contains(set.Warnings, w => w.Contains("no footer"));
                Assert.Contains(set.Warnings, w => w.Contains("is not JSON"));
                Assert.Single(set.Records, r => r.IsHid);
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
