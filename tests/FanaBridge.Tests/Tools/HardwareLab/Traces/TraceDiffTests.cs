using System;
using System.IO;
using System.Linq;
using FanaBridge.Core.Tracing;
using FanaBridge.HardwareLab.Traces;
using FanaBridge.Tests.Core.Tracing;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanaBridge.Tests.Tools.HardwareLab.Traces
{
    public class TraceDiffTests
    {
        private const string Rev = "FF0100F800F800";
        private const string RevRed = "FF0100F800F800F800";
        private const string RevBlank = "FF0100";
        private const string Seg222 = "01F80901025B5B5B";
        private const string SegBlank = "01F8090102000000";
        private const string ItmValue = "FF050103000100341C";
        private const string ItmValue2 = "FF050103000100351C";
        private const string ButtonColorA = "FF0102F800F800";
        private const string ButtonColorB = "FF01021F001F00";
        private const string ButtonIntensity7 = "FF0103070707070707";
        private const string ItmReset = "FF050501";
        private const string ItmGateOn = "FF050201";
        private const string ItmEnable = "FF0202";
        private const string ItmPage1 = "FF05040301";
        private const string ItmParamDefs = "FF0503030102";
        private const string KeepAlive = "FF0801FF";
        private const string SrmQuery = "0000DEFAAD";

        private static TraceFixture Session(Action<TraceFixture> body)
        {
            var f = new TraceFixture();
            body(f);
            return f;
        }

        private static TraceDiff Diff(TraceFixture a, TraceFixture b, DiffOptions? options = null) =>
            TraceDiff.Compare(a.Set("a"), b.Set("b"), options);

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
            var diff = Diff(Baseline(4000), Baseline(9000));
            Assert.True(diff.Identical, diff.ToText());
            Assert.Contains("Verdict: SAME", diff.ToText());
            Assert.Equal("same", (string)diff.ToJson()["verdict"]!);
        }

        [Fact]
        public void A_missing_blank_is_a_difference()
        {
            var diff = Diff(Baseline(), Baseline(blankRev: false));
            Assert.False(diff.Identical);
            var step = diff.Steps.Single(s => s.Id == "pull");
            Assert.Equal(StepVerdict.Different, step.Verdict);
            var edit = Assert.Single(step.Sent, e => e.Differs);
            Assert.Equal(EditOp.OnlyA, edit.Op);
            Assert.Equal("led.rev", edit.A!.Channel);
            Assert.Equal("blank", edit.A.Label);
            Assert.Equal(StepVerdict.Same, diff.Steps.Single(s => s.Id == "settle").Verdict);
            Assert.Contains("- only in A: led.rev FF01… [blank]", diff.ToText());
        }

        // ── The review's fixtures: none of these may come out SAME ───────

        [Fact]
        public void A_staged_button_colour_reordered_across_a_repeated_commit_is_not_the_same()
        {
            var a = Session(f => f.Step(0, "swap", "instruct", true)
                .Out(10, "col03", ButtonColorA).Out(11, "col03", ButtonIntensity7)
                .Out(20, "col03", ButtonColorB).Out(21, "col03", ButtonIntensity7).Finish(100));
            var b = Session(f => f.Step(0, "swap", "instruct", true)
                .Out(10, "col03", ButtonColorA).Out(11, "col03", ButtonIntensity7)
                .Out(20, "col03", ButtonIntensity7).Out(21, "col03", ButtonColorB).Finish(100));
            var diff = Diff(a, b);
            Assert.False(diff.Identical);
            Assert.Equal(StepVerdict.Order, diff.Steps.Single().Verdict);
        }

        [Fact]
        public void A_repeated_blank_moved_past_another_channel_is_not_the_same()
        {
            var a = Session(f => f.Step(0, "s", "instruct", true)
                .Out(1, "col01", SegBlank).Out(2, "col03", RevRed).Out(3, "col01", Seg222).Out(4, "col01", SegBlank).Out(5, "col03", RevBlank).Finish(100));
            var b = Session(f => f.Step(0, "s", "instruct", true)
                .Out(1, "col01", SegBlank).Out(2, "col03", RevRed).Out(3, "col01", Seg222).Out(4, "col03", RevBlank).Out(5, "col01", SegBlank).Finish(100));
            var diff = Diff(a, b);
            Assert.False(diff.Identical);
            Assert.Equal(StepVerdict.Order, diff.Steps.Single().Verdict);
            Assert.Contains("different order", diff.ToText());
        }

        [Fact]
        public void An_ITM_bring_up_reordered_inside_a_human_step_is_not_the_same()
        {
            TraceFixture BringUp(params string[] order) => Session(f =>
            {
                f.Step(0, "reseat", "instruct", true);
                for (int i = 0; i < order.Length; i++) f.Out(100 + i, "col03", order[i]);
                f.Finish(5000);
            });
            var diff = Diff(BringUp(ItmReset, ItmGateOn, ItmEnable, ItmPage1), BringUp(ItmGateOn, ItmReset, ItmEnable, ItmPage1));
            Assert.False(diff.Identical);
            Assert.Equal(StepVerdict.Order, diff.Steps.Single().Verdict);
        }

        [Theory]
        [InlineData(ItmParamDefs, 2, 1)]
        [InlineData(ItmPage1, 1, 3)]
        public void A_control_report_sent_a_different_number_of_times_is_not_the_same(string hex, int timesA, int timesB)
        {
            TraceFixture Times(int n) => Session(f =>
            {
                f.Step(0, "auto");
                for (int i = 0; i < n; i++) f.Out(10 + i * 50, "col03", hex);
                f.Finish(1000);
            });
            var diff = Diff(Times(timesA), Times(timesB));
            Assert.False(diff.Identical);
            var edit = Assert.Single(diff.Steps.Single().Sent);
            Assert.True(edit.CountChanged);
            Assert.Contains("repeats A ×" + timesA + ", B ×" + timesB, diff.ToText());
        }

        [Fact]
        public void Two_sessions_without_HID_traffic_are_invalid_not_the_same()
        {
            var empty = Session(f => f.Step(0, "s").Finish(100));
            var diff = Diff(empty, empty);
            Assert.True(diff.Invalid);
            Assert.False(diff.Identical);
            Assert.Contains("Verdict: INVALID", diff.ToText());
            Assert.Equal("invalid", (string)diff.ToJson()["verdict"]!);
        }

        [Fact]
        public void A_dropped_record_makes_otherwise_matching_sessions_invalid()
        {
            var a = Session(f => f.Step(0, "s").Out(10, "col03", Rev).Finish(100));
            var b = Session(f => f.Step(0, "s").Out(10, "col03", Rev).Dropped(50, 3).Finish(100));
            var diff = Diff(a, b);
            Assert.True(diff.Invalid);
            Assert.False(diff.Identical);
            Assert.Contains(diff.Problems, p => p.Contains("3 events were dropped"));
        }

        [Fact]
        public void A_report_sharing_a_tick_with_two_step_starts_stays_in_the_first_step()
        {
            var a = Session(f => f.Step(100, "a", timed: true).Out(100, "col03", Rev).Step(100, "b", timed: true).Finish(1000));
            var b = Session(f => f.Step(100, "a", timed: true).Step(100, "b", timed: true).Finish(1000));
            var diff = Diff(a, b);
            Assert.False(diff.Identical);
            Assert.Equal(StepVerdict.Different, diff.Steps.Single(s => s.Id == "a").Verdict);
            Assert.Equal(StepVerdict.Same, diff.Steps.Single(s => s.Id == "b").Verdict);
        }

        // ── Other rules ──────────────────────────────────────────────────

        [Fact]
        public void Reports_are_compared_in_event_time_order_not_file_order()
        {
            // Two threads: the writer published the later send first, so seq
            // (file order) and qpc disagree. The diff follows qpc.
            var published = Session(f => f.Step(0, "s", "instruct", true).Out(200, "col03", Rev).Out(100, "col01", SegBlank).Finish(1000));
            var inOrder = Session(f => f.Step(0, "s", "instruct", true).Out(100, "col01", SegBlank).Out(200, "col03", Rev).Finish(1000));
            Assert.True(Diff(published, inOrder).Identical, Diff(published, inOrder).ToText());

            var swapped = Session(f => f.Step(0, "s", "instruct", true).Out(100, "col03", Rev).Out(200, "col01", SegBlank).Finish(1000));
            Assert.Equal(StepVerdict.Order, Diff(published, swapped).Steps.Single().Verdict);
        }


        [Fact]
        public void Different_scenarios_are_invalid()
        {
            var a = new TraceFixture(scenario: "one").Step(0, "s").Out(1, "col03", Rev).Finish(10);
            var b = new TraceFixture(scenario: "two").Step(0, "s").Out(1, "col03", Rev).Finish(10);
            Assert.True(Diff(a, b).Invalid);
        }

        [Fact]
        public void Timing_counts_only_in_steps_marked_timed()
        {
            TraceFixture Make(double at, bool timed) => Session(f => f.Step(0, "auto", timed: timed).Out(at, "col03", Rev).Finish(9000));
            Assert.Equal(StepVerdict.Timing, Diff(Make(100, true), Make(400, true)).Steps.Single().Verdict);
            Assert.True(Diff(Make(100, false), Make(400, false)).Identical);
            Assert.True(Diff(Make(100, true), Make(400, true), new DiffOptions { ToleranceMs = 500 }).Identical);
        }

        [Fact]
        public void A_human_step_is_never_timed_even_when_marked()
        {
            var a = Session(f => f.Step(0, "human", "instruct", true, timed: true).Out(100, "col03", Rev).Finish(9000));
            var b = Session(f => f.Step(0, "human", "instruct", true, timed: true).Out(4000, "col03", Rev).Finish(9000));
            Assert.True(Diff(a, b).Identical);
        }

        [Fact]
        public void ITM_value_re_sends_count_only_by_rate_but_a_changed_value_counts_in_order()
        {
            TraceFixture Refreshes(int n, int every, string? then = null) => Session(f =>
            {
                f.Step(0, "idle", "instruct", true);
                for (int i = 0; i < n; i++) f.Out(100 + i * every, "col03", ItmValue);
                if (then != null) f.Out(1900, "col03", then);
                f.Finish(2000);
            });
            Assert.True(Diff(Refreshes(3, 500), Refreshes(4, 400)).Identical);

            var flood = Diff(Refreshes(3, 500), Refreshes(100, 16));
            Assert.False(flood.Identical);
            Assert.True(flood.Steps.Single().Channels.Single(c => c.Channel == "itm.value").RateChanged);

            var changed = Diff(Refreshes(3, 500, ItmValue2), Refreshes(3, 500));
            Assert.Equal(StepVerdict.Different, changed.Steps.Single().Verdict);
        }

        [Fact]
        public void Refresh_timing_does_not_split_the_sent_stream()
        {
            // An ITM refresh that lands between two LED writes on one side only
            // does not make the stream differ: only value changes join it.
            var a = Session(f => f.Step(0, "s", "instruct", true).Out(10, "col03", ItmValue).Out(20, "col03", Rev).Out(30, "col03", ItmValue).Out(40, "col03", RevBlank).Finish(100));
            var b = Session(f => f.Step(0, "s", "instruct", true).Out(10, "col03", ItmValue).Out(20, "col03", Rev).Out(40, "col03", RevBlank).Out(50, "col03", ItmValue).Finish(100));
            Assert.True(Diff(a, b).Identical);
        }

        [Fact]
        public void Failed_retries_count_by_which_failed_and_their_rate()
        {
            TraceFixture Fails(int n) => Session(f =>
            {
                f.Step(0, "pulled", "instruct", true);
                for (int i = 0; i < n; i++) f.Out(100 + i * 1000, "col03", Rev, "failed");
                f.Finish(10000);
            });
            Assert.True(Diff(Fails(3), Fails(5)).Identical);
            var diff = Diff(Fails(0), Fails(5));
            Assert.False(diff.Identical);
            Assert.Contains(diff.Steps.Single().Channels, c => c.Kind == ChannelKind.Failed && c.ContentDiffers);
        }

        [Fact]
        public void Received_reports_are_listed_but_count_only_when_strict()
        {
            var a = Session(f => f.Step(0, "s").Out(1, "col03", Rev).Identity(10, 0x0C, 1).Finish(1000));
            var b = Session(f => f.Step(0, "s").Out(1, "col03", Rev).Identity(10, 0x0C, 1).Identity(20, 0x00).Identity(900, 0x0C, 1).Finish(1000));
            Assert.True(Diff(a, b).Identical);
            Assert.False(Diff(a, b, new DiffOptions { StrictInput = true }).Identical);
        }

        [Fact]
        public void Received_reports_before_the_first_step_do_not_make_a_step_of_their_own()
        {
            var a = Session(f => f.Identity(5, 0x0C, 1).Step(10, "s").Out(20, "col03", Rev).Finish(100));
            var b = Session(f => f.Step(10, "s").Out(20, "col03", Rev).Finish(100));
            var diff = Diff(a, b);
            Assert.True(diff.Identical, diff.ToText());
            Assert.DoesNotContain(diff.Steps, s => s.Id == StepSegment.BeforeId);
        }

        [Fact]
        public void Timer_driven_traffic_is_compared_per_session_not_per_step()
        {
            // The keep-alive lands in different steps on each side: no difference.
            var a = Session(f => f.Step(0, "one").Out(1, "col03", Rev).Out(5000, "col03", KeepAlive).Step(10000, "two").Out(10001, "col03", RevBlank).Out(15000, "col03", KeepAlive).Finish(20000));
            var b = Session(f => f.Step(0, "one").Out(1, "col03", Rev).Step(10000, "two").Out(10001, "col03", RevBlank).Out(11000, "col03", KeepAlive).Out(19000, "col03", KeepAlive).Finish(20000));
            Assert.True(Diff(a, b).Identical, Diff(a, b).ToText());

            // A keep-alive that stopped altogether is a difference.
            var none = Session(f => f.Step(0, "one").Out(1, "col03", Rev).Step(10000, "two").Out(10001, "col03", RevBlank).Finish(20000));
            var diff = Diff(a, none);
            Assert.False(diff.Identical);
            Assert.True(diff.Periodic.Single(p => p.Channel == "identity.enable").ContentDiffers);
        }

        [Fact]
        public void A_keep_alive_that_fails_is_not_the_same_as_one_that_is_delivered()
        {
            TraceFixture KeepAlives(string result) => Session(f =>
            {
                f.Step(0, "idle").Out(1, "col03", Rev);
                for (int i = 0; i < 10; i++) f.Out(100 + i * 10000, "col03", KeepAlive, result);
                f.Finish(100000);
            });
            Assert.True(Diff(KeepAlives("delivered"), KeepAlives("delivered")).Identical);
            var diff = Diff(KeepAlives("delivered"), KeepAlives("failed"));
            Assert.False(diff.Identical);
            Assert.Contains(diff.Periodic, p => p.Channel == "identity.enable" && p.ContentDiffers);
            Assert.Contains(diff.Periodic, p => p.Channel == "identity.enable (not delivered)" && p.ContentDiffers);
        }

        [Fact]
        public void One_SRM_query_against_none_is_noise_but_runaway_polling_is_not()
        {
            TraceFixture Queries(int n, int every) => Session(f =>
            {
                f.Step(0, "idle").Out(1, "col03", Rev);
                for (int i = 0; i < n; i++) f.Out(10 + i * every, "col03", SrmQuery);
                f.Finish(60000);
            });
            Assert.True(Diff(Queries(0, 1000), Queries(1, 1000)).Identical, Diff(Queries(0, 1000), Queries(1, 1000)).ToText());
            Assert.False(Diff(Queries(1, 1000), Queries(500, 100)).Identical);
        }

        [Fact]
        public void An_ITM_value_repainted_after_a_reset_is_not_a_re_send()
        {
            // A repaints the value after the reset; B forgets to.
            var a = Session(f => f.Step(0, "s", "instruct", true).Out(10, "col03", ItmValue).Out(20, "col03", ItmReset).Out(30, "col03", ItmValue).Finish(100));
            var b = Session(f => f.Step(0, "s", "instruct", true).Out(10, "col03", ItmValue).Out(20, "col03", ItmReset).Finish(100));
            var diff = Diff(a, b);
            Assert.False(diff.Identical);
            Assert.Equal(StepVerdict.Different, diff.Steps.Single().Verdict);
        }

        [Fact]
        public void A_short_ITM_value_after_a_delivered_one_is_not_dropped()
        {
            var a = Session(f => f.Step(0, "s", "instruct", true).Out(10, "col03", ItmValue).Out(20, "col03", ItmValue, via: "stream", written: 10).Finish(100));
            var b = Session(f => f.Step(0, "s", "instruct", true).Out(10, "col03", ItmValue).Finish(100));
            Assert.False(Diff(a, b).Identical);
        }

        [Fact]
        public void A_keep_alive_just_before_the_first_step_does_not_make_a_step_of_its_own()
        {
            var a = Session(f => f.Out(5, "col03", KeepAlive).Step(10, "s").Out(20, "col03", Rev).Out(5000, "col03", KeepAlive).Finish(10000));
            var b = Session(f => f.Step(10, "s").Out(20, "col03", Rev).Out(900, "col03", KeepAlive).Out(5000, "col03", KeepAlive).Finish(10000));
            var diff = Diff(a, b);
            Assert.True(diff.Identical, diff.ToText());
            Assert.DoesNotContain(diff.Steps, s => s.Id == StepSegment.BeforeId);
        }

        [Fact]
        public void A_redo_drops_a_step_it_did_not_reach_again()
        {
            // A answered so that "cond" ran, then went back, answered again,
            // and "cond" was skipped. B never ran it. Only the last pass counts.
            var a = Session(f => f.Step(0, "ask", "observe", true).Step(10, "cond").Out(20, "col03", Rev)
                .Redo(30, "ask", 0, "observe", true).Step(40, "next", index: 2).Out(50, "col03", RevBlank).Finish(100));
            var b = Session(f => f.Step(0, "ask", "observe", true).Step(40, "next", index: 2).Out(50, "col03", RevBlank).Finish(100));
            var diff = Diff(a, b);
            Assert.DoesNotContain(diff.Steps, s => s.Id == "cond");
            Assert.True(diff.Identical, diff.ToText());
        }

        [Fact]
        public void A_redone_step_compares_its_last_attempt()
        {
            var a = Session(f => f.Step(0, "x").Out(10, "col03", Rev).Step(100, "only-a").Out(110, "col03", RevBlank).Finish(200));
            var b = Session(f => f.Step(0, "x").Out(10, "col03", RevBlank).Redo(50, "x", 0).Out(60, "col03", Rev).Finish(200));
            var diff = Diff(a, b);
            var x = diff.Steps.Single(s => s.Id == "x");
            Assert.Equal(StepVerdict.Same, x.Verdict);
            Assert.Equal(2, x.AttemptsB);
            Assert.Equal(StepVerdict.OnlyInA, diff.Steps.Single(s => s.Id == "only-a").Verdict);
        }

        [Fact]
        public void A_group_compares_an_instruct_and_its_wait_as_one()
        {
            // The person pressed Done at a different moment: the reports fall
            // on different sides of the step boundary, but the group matches.
            TraceFixture Run(double doneAt) => Session(f => f
                .Step(0, "reseat", "instruct", true, group: "reseat").Out(500, "col03", RevBlank)
                .Step(doneAt, "after-reseat", group: "reseat").Out(1500, "col03", Rev)
                .Step(5000, "next").Out(5001, "col01", Seg222).Finish(6000));
            var diff = Diff(Run(1000), Run(2000));
            Assert.True(diff.Identical, diff.ToText());
            Assert.Equal("reseat", diff.Steps.First().Id);
        }

        [Fact]
        public void Presence_steps_compare_distinct_reports_only()
        {
            TraceFixture Game(params string[] reports) => Session(f =>
            {
                f.Step(0, "game", "instruct", true, compare: "presence");
                for (int i = 0; i < reports.Length; i++) f.Out(10 + i, "col03", reports[i]);
                f.Finish(1000);
            });
            Assert.True(Diff(Game(Rev, RevBlank, Rev, Rev), Game(RevBlank, Rev)).Identical);
            Assert.False(Diff(Game(Rev, RevBlank), Game(Rev)).Identical);
        }

        [Fact]
        public void Ignored_steps_are_listed_but_never_count()
        {
            var a = Session(f => f.Step(0, "free", compare: "ignore").Out(10, "col03", Rev).Step(100, "s").Out(110, "col03", RevBlank).Finish(200));
            var b = Session(f => f.Step(0, "free", compare: "ignore").Step(100, "s").Out(110, "col03", RevBlank).Finish(200));
            var diff = Diff(a, b);
            Assert.True(diff.Identical);
            Assert.Equal(StepVerdict.NotCompared, diff.Steps.Single(s => s.Id == "free").Verdict);
        }

        [Fact]
        public void A_long_stream_that_differs_is_bounded_and_still_different()
        {
            TraceFixture Long(string middle) => Session(f =>
            {
                f.Step(0, "game", "instruct", true);
                f.Out(1, "col03", RevBlank);
                for (int i = 0; i < 300; i++) f.Out(2 + i, "col03", i % 2 == 0 ? Rev : middle);
                f.Out(400, "col01", Seg222);
                f.Finish(1000);
            });
            var diff = Diff(Long(RevRed), Long(RevBlank), new DiffOptions { MaxAlignCells = 1000 });
            var step = diff.Steps.Single();
            Assert.Equal(StepVerdict.Different, step.Verdict);
            Assert.Contains("too many differing reports", step.Note);
            Assert.Equal(EditOp.Same, step.Sent.First().Op);   // the common prefix
            Assert.Equal(EditOp.Same, step.Sent.Last().Op);    // and suffix are still matched
        }

        [Fact]
        public void The_JSON_reports_timing_and_count_changes_together()
        {
            var a = Session(f => f.Step(0, "auto", timed: true).Out(100, "col03", Rev).Out(101, "col03", Rev).Finish(1000));
            var b = Session(f => f.Step(0, "auto", timed: true).Out(400, "col03", Rev).Finish(1000));
            var json = Diff(a, b).ToJson();
            var edit = (JObject)json["steps"]![0]!["sent"]![0]!;
            Assert.Equal("changed", (string)edit["op"]!);
            Assert.True((bool)edit["timing"]!);
            Assert.True((bool)edit["count"]!);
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
