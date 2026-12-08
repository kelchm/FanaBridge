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

        /// <summary>What the runner window says that depends on the program it runs in.</summary>
        LabWording Wording { get; }

        /// <summary>
        /// Why a scenario this host is able to run cannot be started as
        /// things stand, in words for the person, or null when it can: the
        /// base that is connected is not one the scenario is for, say (see
        /// <see cref="Scenario.Wheelbases"/>). Such a scenario is listed with
        /// the reason and cannot be started. Asked whenever the list is shown
        /// or refreshed, and again at Start. A host that leaves the choice to
        /// the person returns null.
        /// </summary>
        string? WhyNotNow(Scenario scenario);

        /// <summary>
        /// Asked when the person presses Start. Returns null to go ahead, or
        /// what to tell them instead (something to close or connect first).
        /// </summary>
        LabNotice? BeforeStart(Scenario scenario);

        /// <summary>
        /// Opens the host's side of a session. The session folder exists and
        /// holds the scenario. The host starts (or joins) the trace here, and
        /// connects to the base or lends the connection it already has. What
        /// it owes when the session ends is on <see cref="ILabHostSession"/>.
        /// </summary>
        ILabHostSession Open(LabSessionInfo session, Action<string> log);

        /// <summary>What the session measured, as text for the end of the run.</summary>
        string Summarize(string sessionDirectory);
    }

    /// <summary>
    /// The host's side of one session. Disposing it closes what the host
    /// opened for the session: the trace it started, a connection it owns.
    ///
    /// A host whose session has a <see cref="Rig"/> owes the base one thing
    /// when it is disposed, however the session ended. On the thread that
    /// calls <see cref="LabRig.Tick"/>, after the last tick and before the
    /// connection is closed or taken back for the host's own use, it calls
    /// <see cref="LabRig.RunExitRules"/>, and sends nothing of its own in
    /// between. That blanks what the lab lit, hands the 7-segment back to the
    /// firmware and turns ITM back on if the lab left it gated off. A step
    /// still running on that thread is allowed to finish first: the rules run
    /// when it does, not instead of it. The runner has closed the rig to work
    /// (<see cref="LabRig.CloseToWork"/>) before it disposes this, so no new
    /// step starts while the host gets there.
    ///
    /// Dispose is called from the thread that ends the session, which is not
    /// the hardware thread. It may wait for the rules to run, within reason;
    /// when it stops waiting, it says so in <see cref="Problem"/>.
    /// </summary>
    public interface ILabHostSession : IDisposable
    {
        /// <summary>Where step events go: the session's trace.</summary>
        ISessionLog Log { get; }

        /// <summary>
        /// The rig that drives the base, or null when this session does not
        /// (a SimHub-mode session, where FanaBridge owns the outputs). The host
        /// attaches the connection, calls <see cref="LabRig.Tick"/>, and at
        /// the end calls <see cref="LabRig.RunExitRules"/>.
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

        /// <summary>
        /// Completes when the host's side is ready for the first step. A
        /// host that is ready as soon as <see cref="ILabHost.Open"/> returns
        /// gives a completed task. One that finishes getting ready afterwards,
        /// on a thread of its own, completes it then, and fails it when it
        /// could not: the runner waits for it before it shows the first step,
        /// and treats a failure as a start that did not happen. It tells the
        /// person why, with the exception's message, and disposes the session.
        /// </summary>
        Task Ready { get; }

        /// <summary>
        /// True once everything the host writes into the session folder is
        /// written and closed, which can be some time after Dispose when a
        /// step was still running. Until then the folder is not packed into a
        /// zip.
        /// </summary>
        bool FilesClosed { get; }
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
