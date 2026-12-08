using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Rig;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.Tests.Lab.Hosting
{
    /// <summary>A host that records what the runner asks of it and runs nothing.</summary>
    internal sealed class FakeLabHost : ILabHost, ILabHostSession, ISessionLog
    {
        public readonly List<string> Events = new List<string>();
        public readonly List<string> Actions = new List<string>();
        public LabSessionInfo? Opened;

        /// <summary>A host that offers both modes and runs the given software actions.</summary>
        public FakeLabHost(string sessionRoot, params string[] softwareActions)
            : this(sessionRoot, new[] { ScenarioMode.Standalone, ScenarioMode.SimHub }, softwareActions)
        {
        }

        public FakeLabHost(string sessionRoot, ScenarioMode[] modes, params string[] softwareActions)
        {
            SessionRoot = sessionRoot;
            Capabilities = new LabCapabilities(modes, softwareActions);
        }

        // ── ILabHost ─────────────────────────────────────────────────────
        public LabCapabilities Capabilities { get; }
        public string SessionRoot { get; }
        public List<ScenarioEntry> Listed { get; } = new List<ScenarioEntry>();
        /// <summary>Runs each time the runner asks for the scenarios.</summary>
        public Action? OnScenarios { get; set; }

        public IReadOnlyList<ScenarioEntry> Scenarios()
        {
            OnScenarios?.Invoke();
            return Listed;
        }
        public string StartNotice => "start notice";
        public string NoScenariosNotice => "no scenarios";
        public LabWording Wording { get; set; } = new LabWording();
        public LabNotice? BeforeStart(Scenario scenario) => null;

        /// <summary>What <see cref="WhyNotNow"/> answers; nothing by default.</summary>
        public Func<Scenario, string?> NotNow { get; set; } = _ => null;
        public string? WhyNotNow(Scenario scenario) => NotNow(scenario);
        public string Summarize(string sessionDirectory) => "";

        public ILabHostSession Open(LabSessionInfo session, Action<string> log)
        {
            Opened = session;
            Events.Add("open");
            return this;
        }

        // ── ILabHostSession ──────────────────────────────────────────────
        public ISessionLog Log => this;
        public LabRig? Rig { get; set; }
        public LabStatus Status { get; } = new LabStatus("fake", ok: null);
        public LabNotice? Problem { get; private set; }

        /// <summary>When the host's side is ready; at once unless a test says otherwise.</summary>
        public Task Ready { get; set; } = Task.CompletedTask;

        /// <summary>Whether the folder is complete; a test can hold it back.</summary>
        public bool FilesClosed { get; set; } = true;

        /// <summary>What <see cref="Dispose"/> leaves in <see cref="Problem"/>.</summary>
        public LabNotice? ProblemOnDispose { get; set; }

        /// <summary>The host closing its side: run by <see cref="Dispose"/>.</summary>
        public Action? OnDispose { get; set; }

        /// <summary>What a software step comes to; success unless a test says otherwise.</summary>
        public Func<string, StepResult> Action { get; set; } = _ => StepResult.Success();

        public Task<StepResult> RunActionAsync(string action, CancellationToken ct)
        {
            Actions.Add(action);
            return Task.FromResult(Action(action));
        }

        public void Dispose()
        {
            Events.Add("dispose");
            OnDispose?.Invoke();
            Problem = ProblemOnDispose;
        }

        // ── ISessionLog ──────────────────────────────────────────────────
        public void Mark(string name, params (string Key, object? Value)[] fields) => Events.Add(name);
    }
}
