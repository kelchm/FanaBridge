using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Scenarios;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanaBridge.Tests.Lab.Engine
{
    public class ScenarioRunnerTests
    {
        private sealed class RecordingLog : ISessionLog
        {
            public readonly List<(string Name, Dictionary<string, object?> Fields)> Marks = new List<(string, Dictionary<string, object?>)>();

            public void Mark(string name, params (string Key, object? Value)[] fields) =>
                Marks.Add((name, fields.ToDictionary(f => f.Key, f => f.Value)));

            public IEnumerable<string> Names => Marks.Select(m => m.Name);
            public IEnumerable<string?> StartedIds => Marks.Where(m => m.Name == "step.start").Select(m => (string?)m.Fields["id"]);
        }

        /// <summary>Runs each automated step by the script; a step can also be held open.</summary>
        private sealed class ScriptedExecutor : IStepExecutor
        {
            public readonly Queue<StepResult> Results = new Queue<StepResult>();
            public readonly List<string> Ran = new List<string>();
            public TaskCompletionSource<StepResult>? Hold;

            public Task<StepResult> ExecuteAsync(Step step, CancellationToken ct)
            {
                Ran.Add(step.Id);
                if (Hold != null)
                {
                    var hold = Hold;
                    ct.Register(() => hold.TrySetCanceled());
                    return hold.Task;
                }
                return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : StepResult.Success());
            }
        }

        private static Scenario Load(string steps) =>
            Scenario.Parse("{\"id\":\"t\",\"title\":\"T\",\"mode\":\"standalone\",\"steps\":" + steps + "}");

        private const string Basic = @"[
            {""type"":""instruct"",""id"":""a"",""text"":""Do A""},
            {""type"":""wait"",""id"":""w1"",""ms"":1},
            {""type"":""wait"",""id"":""w2"",""ms"":1},
            {""type"":""observe"",""id"":""o"",""questions"":[{""id"":""q"",""prompt"":""?"",""answers"":[""Dark"",""Lit""]}]},
            {""type"":""instruct"",""id"":""z"",""text"":""End""}
        ]";

        private readonly RecordingLog _log = new RecordingLog();
        private readonly ScriptedExecutor _exec = new ScriptedExecutor();

        private ScenarioRunner Runner(string steps = Basic) => new ScenarioRunner(Load(steps), _exec, _log);

        [Fact]
        public async Task Human_steps_wait_and_automated_steps_run_through()
        {
            var r = Runner();
            await r.StartAsync();
            Assert.Equal(RunnerState.AwaitingHuman, r.State);
            Assert.Equal("a", r.Current!.Id);

            await r.DoneAsync();
            Assert.Equal(new[] { "w1", "w2" }, _exec.Ran);
            Assert.Equal("o", r.Current!.Id);
            Assert.Equal(RunnerState.AwaitingHuman, r.State);

            await r.AnswerAsync(new Dictionary<string, Answer> { ["q"] = new Answer("Lit", "  faint  ") });
            Assert.Equal("z", r.Current!.Id);
            await r.DoneAsync();
            Assert.Equal(RunnerState.Finished, r.State);

            Assert.Equal(new[] { "a", "w1", "w2", "o", "z" }, _log.StartedIds.ToArray());
            Assert.Equal("session.start", _log.Names.First());
            Assert.Equal("session.finish", _log.Names.Last());
            var answered = _log.Marks.Single(m => m.Name == "step.end" && (string?)m.Fields["id"] == "o");
            var answers = (JObject)answered.Fields["answers"]!;
            Assert.Equal("Lit", (string)answers["q"]!["answer"]!);
            Assert.Equal("faint", (string)answers["q"]!["note"]!);
            Assert.Equal("Lit", r.Answers["o"]["q"].Value);
        }

        // The counter counts the steps the person acts on. The automatic ones
        // before a step share its number, and are shown with a working bar.
        [Fact]
        public async Task The_counter_counts_only_the_steps_the_person_acts_on()
        {
            const string AutomaticFirst = @"[
                {""type"":""wait"",""id"":""w0"",""ms"":1},
                {""type"":""instruct"",""id"":""a"",""text"":""Do A""},
                {""type"":""wait"",""id"":""w1"",""ms"":1},
                {""type"":""wait"",""id"":""w2"",""ms"":1},
                {""type"":""observe"",""id"":""o"",""questions"":[{""id"":""q"",""prompt"":""?"",""answers"":[""Dark"",""Lit""]}]},
                {""type"":""wait"",""id"":""w3"",""ms"":1}
            ]";
            var r = Runner(AutomaticFirst);
            Assert.Equal(6, r.Count);
            Assert.Equal(2, r.HumanCount);
            Assert.Equal(new[] { 0, 0, 1, 1, 1, 2 }, Enumerable.Range(0, 6).Select(r.HumanStepsBefore).ToArray());

            // Before anything has run, the first step for the person is the one shown.
            Assert.Equal("Step 1 of 2", FanaBridge.Lab.UI.RunnerWindow.CounterText(r));
            Assert.Equal(0, FanaBridge.Lab.UI.RunnerWindow.ProgressOf(r));

            await r.StartAsync();
            Assert.Equal("a", r.Current!.Id);
            Assert.Equal("Step 1 of 2", FanaBridge.Lab.UI.RunnerWindow.CounterText(r));

            // Held in an automatic step between the two: the next one's number, half way.
            _exec.Hold = new TaskCompletionSource<StepResult>();
            var done = r.DoneAsync();
            Assert.Equal(RunnerState.Working, r.State);
            Assert.Equal("w1", r.Current!.Id);
            Assert.Equal("Step 2 of 2", FanaBridge.Lab.UI.RunnerWindow.CounterText(r));
            Assert.Equal(0.5, FanaBridge.Lab.UI.RunnerWindow.ProgressOf(r));
            _exec.Hold.SetResult(StepResult.Success());
            _exec.Hold = null;
            await done;

            Assert.Equal("o", r.Current!.Id);
            Assert.Equal("Step 2 of 2", FanaBridge.Lab.UI.RunnerWindow.CounterText(r));
            Assert.Equal(0.5, FanaBridge.Lab.UI.RunnerWindow.ProgressOf(r));
        }

        // A scenario with no step for the person counts all its steps.
        [Fact]
        public void A_scenario_that_runs_by_itself_counts_every_step()
        {
            var r = Runner(@"[{""type"":""wait"",""id"":""w0"",""ms"":1},{""type"":""wait"",""id"":""w1"",""ms"":1}]");
            Assert.Equal(0, r.HumanCount);
            Assert.Equal("Step 1 of 2", FanaBridge.Lab.UI.RunnerWindow.CounterText(r));
        }

        [Fact]
        public async Task An_observe_step_needs_every_question_answered()
        {
            var r = Runner();
            await r.StartAsync();
            await r.DoneAsync();
            await Assert.ThrowsAsync<ArgumentException>(() => r.AnswerAsync(new Dictionary<string, Answer>()));
            Assert.Equal("o", r.Current!.Id);
        }

        [Fact]
        public async Task A_failed_step_waits_for_retry_or_skip()
        {
            _exec.Results.Enqueue(StepResult.Failure("base not connected"));
            var r = Runner();
            await r.StartAsync();
            await r.DoneAsync();

            Assert.Equal(RunnerState.Failed, r.State);
            Assert.Equal("w1", r.Current!.Id);
            Assert.Equal("base not connected", r.LastError);

            await r.RetryAsync();
            Assert.Equal("o", r.Current!.Id);
            Assert.Equal(new[] { "w1", "w1", "w2" }, _exec.Ran);
            var attempts = _log.Marks.Where(m => m.Name == "step.start" && (string?)m.Fields["id"] == "w1").Select(m => (int)m.Fields["attempt"]!);
            Assert.Equal(new[] { 1, 2 }, attempts);

            _exec.Results.Enqueue(StepResult.Failure("again"));
            var r2 = new ScenarioRunner(Load(Basic), _exec, _log);
            await r2.StartAsync();
            await r2.DoneAsync();
            await r2.SkipAsync();
            Assert.Equal("o", r2.Current!.Id);
            Assert.Contains("step.skip", _log.Names);
        }

        [Fact]
        public async Task Redo_goes_back_to_the_previous_human_step_past_automated_ones()
        {
            var r = Runner();
            await r.StartAsync();
            await r.DoneAsync();            // a → w1 → w2 → o
            await r.RedoPreviousAsync();    // not w2, which would run and land on o again, but a
            Assert.Equal("a", r.Current!.Id);
            Assert.Equal(RunnerState.AwaitingHuman, r.State);
            Assert.Contains("step.redo", _log.Names);

            await r.DoneAsync();            // the automated steps run again on the way forward
            Assert.Equal("o", r.Current!.Id);
            Assert.Equal(new[] { "w1", "w2", "w1", "w2" }, _exec.Ran);
        }

        [Fact]
        public async Task Redo_passes_over_a_human_step_whose_condition_did_not_hold()
        {
            var r = Runner(@"[
                {""type"":""observe"",""id"":""ask"",""questions"":[{""id"":""q"",""prompt"":""?"",""answers"":[""Yes"",""No""],""allowOther"":false}]},
                {""type"":""instruct"",""id"":""only-yes"",""text"":""Y"",""when"":{""answer"":""ask.q"",""is"":""Yes""}},
                {""type"":""wait"",""id"":""w"",""ms"":1},
                {""type"":""instruct"",""id"":""end"",""text"":""E""}
            ]");
            await r.StartAsync();
            await r.AnswerAsync(new Dictionary<string, Answer> { ["q"] = new Answer("No") });
            Assert.Equal("end", r.Current!.Id);
            await r.RedoPreviousAsync();
            Assert.Equal("ask", r.Current!.Id);
        }

        [Fact]
        public async Task Done_does_not_leave_a_step_the_scenario_stops_at()
        {
            var r = Runner(@"[
                {""type"":""instruct"",""id"":""a"",""text"":""Do A""},
                {""type"":""instruct"",""id"":""end"",""text"":""Not for this wheel"",""stop"":true},
                {""type"":""wait"",""id"":""w"",""ms"":1}
            ]");
            await r.StartAsync();
            await r.DoneAsync();
            Assert.Equal("end", r.Current!.Id);

            await r.DoneAsync();
            Assert.Equal("end", r.Current!.Id);
            Assert.Equal(RunnerState.AwaitingHuman, r.State);
            Assert.Empty(_exec.Ran);
            Assert.Single(_log.Names, n => n == "step.end");   // step a's

            await r.RedoPreviousAsync();
            Assert.Equal("a", r.Current!.Id);
            await r.DoneAsync();
            r.Abort();
            Assert.Equal(RunnerState.Aborted, r.State);
        }

        [Fact]
        public async Task Redo_does_nothing_before_any_human_step()
        {
            var r = Runner(@"[{""type"":""wait"",""id"":""w"",""ms"":1},{""type"":""instruct"",""id"":""a"",""text"":""A""}]");
            await r.StartAsync();
            await r.RedoPreviousAsync();
            Assert.Equal("a", r.Current!.Id);
            Assert.DoesNotContain("step.redo", _log.Names);
        }

        [Fact]
        public async Task Pause_on_a_human_step_resumes_on_the_same_step()
        {
            var r = Runner();
            await r.StartAsync();
            r.Pause();
            Assert.Equal(RunnerState.Paused, r.State);
            await r.DoneAsync();   // ignored while paused
            Assert.Equal("a", r.Current!.Id);
            await r.ResumeAsync();
            Assert.Equal(RunnerState.AwaitingHuman, r.State);
            Assert.Equal(1, _log.StartedIds.Count(id => id == "a"));
            Assert.Contains("session.pause", _log.Names);
            Assert.Contains("session.resume", _log.Names);
        }

        [Fact]
        public async Task Pause_during_an_automated_step_holds_before_the_next()
        {
            var r = Runner();
            await r.StartAsync();
            _exec.Hold = new TaskCompletionSource<StepResult>();
            var running = r.DoneAsync();
            Assert.Equal(RunnerState.Working, r.State);

            r.Pause();
            var hold = _exec.Hold;
            _exec.Hold = null;
            hold.SetResult(StepResult.Success());
            await running;

            Assert.Equal(RunnerState.Paused, r.State);
            Assert.Equal(new[] { "w1" }, _exec.Ran);
            await r.ResumeAsync();
            Assert.Equal("o", r.Current!.Id);
            Assert.Equal(new[] { "w1", "w2" }, _exec.Ran);
        }

        [Fact]
        public async Task Abort_cancels_a_running_step_and_stops()
        {
            var r = Runner();
            await r.StartAsync();
            _exec.Hold = new TaskCompletionSource<StepResult>();
            var running = r.DoneAsync();
            r.Abort();
            await running;
            Assert.Equal(RunnerState.Aborted, r.State);
            Assert.Equal("session.abort", _log.Names.Last());
        }

        [Fact]
        public async Task Conditions_skip_steps_and_questions()
        {
            var r = Runner(@"[
                {""type"":""observe"",""id"":""base"",""questions"":[{""id"":""leds"",""prompt"":""?"",""answers"":[""Yes"",""No""]}]},
                {""type"":""wait"",""id"":""only-yes"",""ms"":1,""when"":{""answer"":""base.leds"",""is"":""Yes""}},
                {""type"":""observe"",""id"":""look"",""questions"":[
                    {""id"":""wheel"",""prompt"":""?"",""answers"":[""Dark"",""Lit""]},
                    {""id"":""base"",""prompt"":""?"",""answers"":[""Dark"",""Lit""],""when"":{""answer"":""base.leds"",""not"":""No""}}
                ]},
                {""type"":""observe"",""id"":""base-only"",""questions"":[{""id"":""b"",""prompt"":""?"",""answers"":[""A"",""B""],""when"":{""answer"":""base.leds"",""is"":""Yes""}}]},
                {""type"":""instruct"",""id"":""end"",""text"":""End""}
            ]");
            await r.StartAsync();
            await r.AnswerAsync(new Dictionary<string, Answer> { ["leds"] = new Answer("No") });

            Assert.Empty(_exec.Ran);
            Assert.Equal("look", r.Current!.Id);
            Assert.Equal(new[] { "wheel" }, r.VisibleQuestions(r.Current).Select(q => q.Id).ToArray());

            await r.AnswerAsync(new Dictionary<string, Answer> { ["wheel"] = new Answer("Dark") });
            Assert.Equal("end", r.Current!.Id);   // base-only had no question left
            Assert.Equal(2, _log.Marks.Count(m => m.Name == "step.skip" && (string?)m.Fields["reason"] == "condition"));
        }
    }
}
