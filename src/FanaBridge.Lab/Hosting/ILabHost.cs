using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Rig;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.Lab.Hosting
{
    /// <summary>
    /// What the runner needs from the program it runs in. The runner owns the
    /// scenario, the steps and the session folder; the host owns everything
    /// that differs between programs: which scenarios there are, where sessions
    /// go, the trace, the connection to the base, and the steps only it can run.
    /// </summary>
    public interface ILabHost
    {
        /// <summary>What this host can run. A scenario that needs more is listed but cannot be started.</summary>
        LabCapabilities Capabilities { get; }

        /// <summary>The folder session folders are created in.</summary>
        string SessionRoot { get; }

        /// <summary>The scenarios to offer, in order. Called again each time the list is shown.</summary>
        IReadOnlyList<ScenarioEntry> Scenarios();

        /// <summary>One line under the scenario list: what the person should know before starting.</summary>
        string StartNotice { get; }

        /// <summary>Shown in place of <see cref="StartNotice"/> when the list comes back empty.</summary>
        string NoScenariosNotice { get; }

        /// <summary>
        /// Asked when the person presses Start. Returns null to go ahead, or
        /// what to tell them instead (something to close or connect first).
        /// </summary>
        LabNotice? BeforeStart(Scenario scenario);

        /// <summary>
        /// Opens the host's side of a session. The session folder exists and
        /// holds the scenario. The host starts (or joins) the trace here, and
        /// connects to the base or lends the connection it already has.
        /// </summary>
        ILabHostSession Open(LabSessionInfo session, Action<string> log);

        /// <summary>What the session measured, as text for the end of the run.</summary>
        string Summarize(string sessionDirectory);
    }

    /// <summary>
    /// The host's side of one session. Disposing it closes what the host
    /// opened for the session: the trace it started, a connection it owns.
    /// The runner ends the rig first, so the base is left tidy while the
    /// connection is still open.
    /// </summary>
    public interface ILabHostSession : IDisposable
    {
        /// <summary>Where step events go: the session's trace.</summary>
        ISessionLog Log { get; }

        /// <summary>
        /// The rig that drives the base, or null when this session does not
        /// (a SimHub-mode session, where FanaBridge owns the outputs). The host
        /// attaches the connection and calls <see cref="LabRig.Tick"/>.
        /// </summary>
        LabRig? Rig { get; }

        /// <summary>One line about the connection, for the runner's header.</summary>
        LabStatus Status { get; }

        /// <summary>
        /// Runs a software step. Only called with an action named in the
        /// host's <see cref="LabCapabilities.SoftwareActions"/>.
        /// </summary>
        Task<StepResult> RunActionAsync(string action, CancellationToken ct);

        /// <summary>Set by Dispose when something was left for the person to put right.</summary>
        LabNotice? Problem { get; }
    }

    /// <summary>What the runner hands the host when a session opens.</summary>
    public sealed class LabSessionInfo
    {
        public LabSessionInfo(Scenario scenario, string directory, string label,
            IReadOnlyList<KeyValuePair<string, object?>> header)
        {
            Scenario = scenario;
            Directory = directory;
            Label = label;
            Header = header;
        }

        public Scenario Scenario { get; }

        /// <summary>The session folder. It exists, with the scenario in it as scenario.json.</summary>
        public string Directory { get; }

        /// <summary>The name the person gave this run, as typed.</summary>
        public string Label { get; }

        /// <summary>
        /// What identifies the session in its trace: scenario, title, hash,
        /// mode and label. The host puts these in the trace it starts and may
        /// add its own.
        /// </summary>
        public IReadOnlyList<KeyValuePair<string, object?>> Header { get; }
    }

    /// <summary>Something to tell the person in a dialog: its caption and its text.</summary>
    public sealed class LabNotice
    {
        public LabNotice(string title, string message)
        {
            Title = title;
            Message = message;
        }

        public string Title { get; }
        public string Message { get; }
    }

    /// <summary>The connection line in the runner's header.</summary>
    public sealed class LabStatus
    {
        public LabStatus(string text, bool? ok)
        {
            Text = text;
            Ok = ok;
        }

        public string Text { get; }

        /// <summary>True when the base is ready, false when it needs attention, null when the lab does not drive it.</summary>
        public bool? Ok { get; }
    }
}
