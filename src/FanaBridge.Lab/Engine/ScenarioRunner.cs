using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Lab.Scenarios;
using Newtonsoft.Json.Linq;

namespace FanaBridge.Lab.Engine
{
    /// <summary>
    /// Why an automated step failed, for a host that words failures for its
    /// own reader. <see cref="StepResult.Error"/> is the runner's own wording,
    /// written for a developer, and is what the trace records either way.
    /// </summary>
    public enum StepFailureKind
    {
        /// <summary>None of the kinds below: the message is all there is.</summary>
        Other,

        /// <summary>The base was not connected.</summary>
        BaseNotConnected,

        /// <summary>A base was connected, and it was not the one the session is for.</summary>
        AnotherBase,

        /// <summary>
        /// A base was connected and had not yet said which it is, so it
        /// could not be told whether it was the one the session is for.
        /// </summary>
        BaseNotIdentified,

        /// <summary>The base was connected and a report was not delivered to it.</summary>
        NotDelivered,

        /// <summary>The step did not finish in its time, with the base connected.</summary>
        TimedOut,

        /// <summary>
        /// The step ran out of time with the base not connected: it never
        /// had the base, or lost it part-way, which can be after it had sent.
        /// </summary>
        TimedOutWaitingForBase,

        /// <summary>An ITM step was cut short: the wheel changed or the base went away.</summary>
        ItmInterrupted,

        /// <summary>The display did not confirm the ITM page in time.</summary>
        ItmNotConfirmed,

        /// <summary>The base reports a different wheel or module from the one the step expects.</summary>
        WrongAttachment,
    }

    /// <summary>The outcome of one automated step.</summary>
    public sealed class StepResult
    {
        public bool Ok { get; private set; }
        public string? Error { get; private set; }

        /// <summary>What kind of failure <see cref="Error"/> describes.</summary>
        public StepFailureKind Kind { get; private set; }

        /// <summary>Says what kind of failure this is. Returns this result.</summary>
        public StepResult As(StepFailureKind kind)
        {
            Kind = kind;
            return this;
        }

        /// <summary>What happened, for the person and the log ("found PSWBMW", "pnputil exit 0").</summary>
        public string? Detail { get; private set; }

        /// <summary>Extra fields written to the step's end marker.</summary>
        public IReadOnlyList<(string Key, object? Value)> Fields { get; private set; } = Array.Empty<(string, object?)>();

        public static StepResult Success(string? detail = null, params (string Key, object? Value)[] fields) =>
            new StepResult { Ok = true, Detail = detail, Fields = fields };

        public static StepResult Failure(string error, string? detail = null, params (string Key, object? Value)[] fields) =>
            new StepResult { Ok = false, Error = error, Detail = detail, Fields = fields };
    }

    /// <summary>Runs the steps nobody has to touch: set, blank, wait, readIdentity, software.</summary>
    internal interface IStepExecutor
    {
        Task<StepResult> ExecuteAsync(Step step, CancellationToken ct);
    }

    /// <summary>Where step events go: the session's trace file.</summary>
    public interface ISessionLog
    {
        void Mark(string name, params (string Key, object? Value)[] fields);
    }

    /// <summary>One answer on an observe step.</summary>
    internal sealed class Answer
    {
        public Answer(string value, string? note = null)
        {
            Value = value;
            Note = string.IsNullOrWhiteSpace(note) ? null : note!.Trim();
        }

        public string Value { get; }
        public string? Note { get; }
    }

    internal enum RunnerState
    {
        NotStarted,

        /// <summary>The current step waits for Done or for answers.</summary>
        AwaitingHuman,

        /// <summary>An automated step is running.</summary>
        Working,

        /// <summary>An automated step failed; Retry, Skip, Back or Abort.</summary>
        Failed,

        Paused,
        Finished,
        Aborted,
    }

    /// <summary>
    /// Walks a scenario one step at a time. Human steps wait for
    /// <see cref="DoneAsync"/> or <see cref="AnswerAsync"/>; automated steps run
    /// through the executor and advance on success. Every step start, end,
    /// answer, redo, pause and abort is a marker in the session log with the
    /// same clock as the HID trace, so the diff can split traffic by step.
    /// Not thread-safe: drive it from one thread (the UI's).
    /// </summary>
    internal sealed class ScenarioRunner
    {
        private readonly Scenario _scenario;
        private readonly IStepExecutor _executor;
        private readonly ISessionLog _log;
        private readonly Dictionary<string, int> _attempts = new Dictionary<string, int>();
        private readonly Dictionary<string, IReadOnlyDictionary<string, Answer>> _answers = new Dictionary<string, IReadOnlyDictionary<string, Answer>>();
        private readonly Stopwatch _stepClock = new Stopwatch();
        private CancellationTokenSource _cts = new CancellationTokenSource();
        private bool _pauseRequested;
        private int _resumeIndex;
        private RunnerState _pausedFrom;

        public ScenarioRunner(Scenario scenario, IStepExecutor executor, ISessionLog log)
        {
            _scenario = scenario ?? throw new ArgumentNullException(nameof(scenario));
            _executor = executor ?? throw new ArgumentNullException(nameof(executor));
            _log = log ?? throw new ArgumentNullException(nameof(log));
        }

        public Scenario Scenario => _scenario;
        public RunnerState State { get; private set; } = RunnerState.NotStarted;
        public int Index { get; private set; }
        public int Count => _scenario.Steps.Count;

        /// <summary>How many of the scenario's steps the person acts on: its instructions and questions.</summary>
        public int HumanCount => _scenario.Steps.Count(s => s.IsHuman);

        /// <summary>How many steps the person acts on come before <paramref name="index"/>.</summary>
        public int HumanStepsBefore(int index)
        {
            int count = 0;
            for (int i = 0; i < Math.Min(index, Count); i++)
                if (_scenario.Steps[i].IsHuman) count++;
            return count;
        }

        /// <summary>
        /// Which of the steps the person acts on this is, counting from 1: the
        /// current step when it is one, else the next one, so the automatic
        /// steps before it share its number. 0 when there are none.
        /// </summary>
        public int HumanNumber => Math.Min(HumanCount, HumanStepsBefore(Index) + 1);

        public Step? Current => Index >= 0 && Index < Count ? _scenario.Steps[Index] : null;
        public string? LastError { get; private set; }

        /// <summary>What kind of failure <see cref="LastError"/> is.</summary>
        public StepFailureKind LastFailure { get; private set; }

        /// <summary>A pause asked for while an automated step runs; it takes effect when the step ends.</summary>
        public bool PauseRequested => _pauseRequested;
        public string? LastDetail { get; private set; }

        /// <summary>Answers given so far, by step id (the latest attempt wins).</summary>
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, Answer>> Answers => _answers;

        /// <summary>Whether a condition holds for the answers given so far. No condition always holds.</summary>
        public bool Holds(Condition? c)
        {
            if (c == null) return true;
            string? value = _answers.TryGetValue(c.StepId, out var step) && step.TryGetValue(c.QuestionId, out var a) ? a.Value : null;
            return c.Is != null ? value == c.Is : value != c.Not;
        }

        /// <summary>The questions of an observe step that apply, given earlier answers.</summary>
        public IReadOnlyList<Question> VisibleQuestions(Step step) => step.Questions.Where(q => Holds(q.When)).ToList();

        /// <summary>Raised after every state or step change.</summary>
        public event Action? Changed;

        public Task StartAsync()
        {
            if (State != RunnerState.NotStarted) return Task.CompletedTask;
            _log.Mark("session.start", ("scenario", _scenario.Id), ("title", _scenario.Title),
                ("mode", _scenario.Mode.ToString()), ("steps", Count));
            return EnterAsync(0);
        }

        /// <summary>Completes the current instruct step. Does nothing on one the scenario stops at.</summary>
        public Task DoneAsync()
        {
            if (State != RunnerState.AwaitingHuman || Current?.Type != StepType.Instruct || Current.Stop) return Task.CompletedTask;
            EndStep("done");
            return EnterAsync(Index + 1);
        }

        /// <summary>Completes the current observe step. Every question needs an answer.</summary>
        public Task AnswerAsync(IReadOnlyDictionary<string, Answer> answers)
        {
            var step = Current;
            if (State != RunnerState.AwaitingHuman || step?.Type != StepType.Observe) return Task.CompletedTask;
            var visible = VisibleQuestions(step);
            var missing = visible.Where(q => !answers.ContainsKey(q.Id)).Select(q => q.Id).ToList();
            if (missing.Count > 0)
                throw new ArgumentException("Unanswered: " + string.Join(", ", missing));

            var json = new JObject();
            foreach (var q in visible)
            {
                var a = answers[q.Id];
                var entry = new JObject { ["answer"] = a.Value };
                if (a.Note != null) entry["note"] = a.Note;
                json[q.Id] = entry;
            }
            _answers[step.Id] = new Dictionary<string, Answer>(answers.ToDictionary(kv => kv.Key, kv => kv.Value));
            EndStep("answered", ("answers", json));
            return EnterAsync(Index + 1);
        }

        /// <summary>Runs the failed step again.</summary>
        public Task RetryAsync() =>
            State == RunnerState.Failed ? EnterAsync(Index) : Task.CompletedTask;

        /// <summary>Leaves the failed step and moves on.</summary>
        public Task SkipAsync()
        {
            if (State != RunnerState.Failed) return Task.CompletedTask;
            _log.Mark("step.skip", ("index", Index), ("id", Current!.Id));
            return EnterAsync(Index + 1);
        }

        /// <summary>
        /// Goes back to the previous step the person did, and runs from there
        /// again. Automated steps in between run again on the way forward; a
        /// step that was skipped (its condition did not hold) is passed over.
        /// Does nothing when no human step ran before this one.
        /// </summary>
        public Task RedoPreviousAsync()
        {
            if (State != RunnerState.AwaitingHuman && State != RunnerState.Failed && State != RunnerState.Paused)
                return Task.CompletedTask;
            int from = State == RunnerState.Paused ? _resumeIndex : Index;
            int to = PreviousHumanStep(from);
            if (to < 0) return Task.CompletedTask;
            _log.Mark("step.redo", ("from", Current?.Id), ("to", _scenario.Steps[to].Id));
            _pauseRequested = false;
            return EnterAsync(to);
        }

        /// <summary>The nearest human step before <paramref name="from"/> that would run, or -1.</summary>
        internal int PreviousHumanStep(int from)
        {
            for (int i = Math.Min(from, Count) - 1; i >= 0; i--)
            {
                var step = _scenario.Steps[i];
                if (!step.IsHuman || !Holds(step.When)) continue;
                if (step.Type == StepType.Observe && VisibleQuestions(step).Count == 0) continue;
                return i;
            }
            return -1;
        }

        /// <summary>Pauses now, or after the running automated step finishes.</summary>
        public void Pause()
        {
            switch (State)
            {
                case RunnerState.Working:
                    _pauseRequested = !_pauseRequested;   // pressing P again takes it back
                    Changed?.Invoke();
                    break;
                case RunnerState.AwaitingHuman:
                case RunnerState.Failed:
                    _pausedFrom = State;
                    _resumeIndex = Index;
                    State = RunnerState.Paused;
                    _stepClock.Stop();
                    _log.Mark("session.pause", ("index", Index), ("id", Current?.Id));
                    Changed?.Invoke();
                    break;
            }
        }

        public Task ResumeAsync()
        {
            if (State != RunnerState.Paused) return Task.CompletedTask;
            _log.Mark("session.resume", ("index", _resumeIndex));
            if (_resumeIndex == Index && (_pausedFrom == RunnerState.AwaitingHuman || _pausedFrom == RunnerState.Failed))
            {
                // A paused human step carries on where it was; its step.start stands.
                State = _pausedFrom;
                _stepClock.Start();
                Changed?.Invoke();
                return Task.CompletedTask;
            }
            return EnterAsync(_resumeIndex);
        }

        public void Abort()
        {
            if (State == RunnerState.Finished || State == RunnerState.Aborted) return;
            _cts.Cancel();
            _log.Mark("session.abort", ("index", Index), ("id", Current?.Id));
            State = RunnerState.Aborted;
            Changed?.Invoke();
        }

        private async Task EnterAsync(int index)
        {
            while (true)
            {
                if (State == RunnerState.Aborted) return;
                if (index >= Count)
                {
                    Index = Count;
                    State = RunnerState.Finished;
                    _log.Mark("session.finish", ("steps", Count));
                    Changed?.Invoke();
                    return;
                }

                Index = index;
                var step = _scenario.Steps[index];
                if (!Holds(step.When) || (step.Type == StepType.Observe && VisibleQuestions(step).Count == 0))
                {
                    _log.Mark("step.skip", ("index", index), ("id", step.Id), ("reason", "condition"));
                    index++;
                    continue;
                }
                int attempt = _attempts.TryGetValue(step.Id, out int a) ? a + 1 : 1;
                _attempts[step.Id] = attempt;
                LastError = null;
                LastFailure = StepFailureKind.Other;
                LastDetail = null;
                _log.Mark("step.start", ("index", index), ("id", step.Id), ("type", TypeName(step.Type)),
                    ("title", step.Label), ("attempt", attempt), ("human", step.IsHuman),
                    ("timed", step.Timed == true), ("compare", step.Compare ?? "exact"), ("group", step.Group));
                _stepClock.Restart();

                if (step.IsHuman)
                {
                    State = RunnerState.AwaitingHuman;
                    Changed?.Invoke();
                    return;
                }

                State = RunnerState.Working;
                Changed?.Invoke();

                StepResult result;
                try
                {
                    result = await _executor.ExecuteAsync(step, _cts.Token);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    result = StepResult.Failure(ex.Message);
                }
                if (State == RunnerState.Aborted) return;

                LastDetail = result.Detail;
                if (!result.Ok)
                {
                    LastError = result.Error;
                    LastFailure = result.Kind;
                    EndStep("failed", Concat(result, ("error", result.Error)));
                    _pauseRequested = false;
                    State = RunnerState.Failed;
                    Changed?.Invoke();
                    return;
                }

                EndStep("ok", Concat(result));
                if (_pauseRequested)
                {
                    _pauseRequested = false;
                    _pausedFrom = RunnerState.Working;
                    _resumeIndex = index + 1;
                    State = RunnerState.Paused;
                    _log.Mark("session.pause", ("index", index + 1));
                    Changed?.Invoke();
                    return;
                }
                index++;
            }
        }

        private static (string, object?)[] Concat(StepResult r, params (string, object?)[] more)
        {
            var list = new List<(string, object?)>();
            if (r.Detail != null) list.Add(("detail", r.Detail));
            list.AddRange(r.Fields);
            list.AddRange(more);
            return list.ToArray();
        }

        private void EndStep(string outcome, params (string Key, object? Value)[] fields)
        {
            var step = Current!;
            var all = new List<(string, object?)>
            {
                ("index", Index), ("id", step.Id), ("outcome", outcome), ("ms", (long)_stepClock.Elapsed.TotalMilliseconds),
            };
            all.AddRange(fields);
            _log.Mark("step.end", all.ToArray());
        }

        internal static string TypeName(StepType t)
        {
            string s = t.ToString();
            return char.ToLowerInvariant(s[0]) + s.Substring(1);
        }
    }
}
