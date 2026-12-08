using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Core.Tracing;
using FanaBridge.HardwareLab.Rig;
using FanaBridge.HardwareLab.Traces;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Rig;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.HardwareLab.Host
{
    /// <summary>
    /// The developer EXE as a host of the lab's runner. It is the host that
    /// can do everything: it runs with SimHub closed, so it opens the base
    /// itself, and it can restart the base's USB device and start and stop
    /// SimHub. Scenarios are the JSON files next to the exe, or the one named
    /// on the command line.
    /// </summary>
    internal sealed class ExeHost : ILabHost
    {
        /// <summary>Every software action: the USB and SimHub ones, and closing and reopening the lab's own connection.</summary>
        internal static readonly string[] SoftwareActionNames =
        {
            "usbRestart", "usbDisable", "usbEnable", "stopSimHub", "startSimHub", "restartSimHub", "labDisconnect", "labReconnect",
        };

        /// <summary>
        /// How long a new session waits for the one before it to finish with
        /// the base. Short, because this runs on the window's thread: if the
        /// last session is still in a step, the start is refused at once and
        /// the person tries again.
        /// </summary>
        internal const int LastSessionWaitMs = 250;

        private readonly LabOptions _options;

        // The connection of the session before, which can still be leaving
        // the base tidy if that session ended in the middle of a step.
        private StandaloneConnection? _last;

        public ExeHost(LabOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        public LabCapabilities Capabilities { get; } =
            new LabCapabilities(new[] { ScenarioMode.Standalone, ScenarioMode.SimHub }, SoftwareActionNames);

        public string SessionRoot => _options.Output;

        public IReadOnlyList<ScenarioEntry> Scenarios()
        {
            var files = _options.ScenarioPath != null
                ? new[] { _options.ScenarioPath }
                : Directory.Exists(Program.ScenarioDirectory)
                    ? Directory.GetFiles(Program.ScenarioDirectory, "*.json").OrderBy(f => f).ToArray()
                    : new string[0];
            return files.Select(ScenarioEntry.FromFile).ToList();
        }

        public string StartNotice =>
            (SoftwareActions.IsElevated ? "Running as administrator." : "Not elevated: a USB restart will ask Windows for permission.") +
            "  Sessions go to " + _options.Output + ".";

        public string NoScenariosNotice => "No scenarios found in " + Program.ScenarioDirectory + ".";

        /// <summary>The runner's own words: they were written for this program.</summary>
        public LabWording Wording { get; } = new LabWording();

        /// <summary>
        /// Never: a developer may run a scenario on a base it was not written
        /// for, to see what happens. The list shows which bases it is for.
        /// </summary>
        public string? WhyNotNow(Scenario scenario) => null;

        public LabNotice? BeforeStart(Scenario scenario)
        {
            if (scenario.Mode == ScenarioMode.Standalone && Process.GetProcessesByName("SimHubWPF").Length > 0)
                return new LabNotice("Close SimHub first",
                    "SimHub is running. Standalone scenarios open the base themselves, and two programs writing to it would spoil the measurement.\n\nClose SimHub, then press Start again.");
            return null;
        }

        /// <summary>
        /// In standalone mode the lab's trace holds the HID traffic and the
        /// step events together; in SimHub mode it holds only step events, and
        /// SimHub writes its own trace into the same folder.
        /// </summary>
        public ILabHostSession Open(LabSessionInfo session, Action<string> log)
        {
            var header = new List<KeyValuePair<string, object?>>(session.Header)
            {
                new KeyValuePair<string, object?>("elevated", SoftwareActions.IsElevated),
            };
            bool standalone = session.Scenario.Mode == ScenarioMode.Standalone;

            // Two sessions never have the base at once, and what the last one
            // sends on its way out stays out of this one's trace.
            WaitForLastSession(_last, LastSessionWaitMs);
            _last = null;

            // The lab's own session must exist before Core builds a transport,
            // so FANABRIDGE_TRACE in the lab's environment cannot start another.
            var trace = HidTrace.Start(session.Directory, standalone ? "lab" : "lab-steps", header);
            StandaloneConnection? connection = null;
            if (standalone)
            {
                connection = new StandaloneConnection(log);
                connection.Start();
                _last = connection;
            }
            var software = new SoftwareActions(_options.SimHubExe, session.Directory, () => connection?.ProductId ?? 0, log);
            return new ExeHostSession(connection, software, trace);
        }

        public string Summarize(string sessionDirectory) => SessionSummary.ToText(TraceSet.Load(sessionDirectory));

        /// <summary>
        /// Waits for the session before to finish with the base: a session
        /// that ended in the middle of a step leaves the base tidy only when
        /// that step ends. Refuses to start another over it.
        /// </summary>
        internal static void WaitForLastSession(StandaloneConnection? last, int timeoutMs)
        {
            if (last != null && !last.WaitUntilStopped(timeoutMs))
                throw new InvalidOperationException("The last session is still finishing a step on the base. Wait a few seconds, then start again.");
        }
    }

    /// <summary>
    /// The EXE's side of one session: the trace it started, its own connection
    /// to the base (standalone mode only), and the software actions.
    /// </summary>
    internal sealed class ExeHostSession : ILabHostSession
    {
        private static readonly LabStatus SimHubMode = new LabStatus("SimHub mode: the lab does not open the base", ok: null);

        private readonly StandaloneConnection? _connection;
        private readonly SoftwareActions _software;

        public ExeHostSession(StandaloneConnection? connection, SoftwareActions software, TraceSession trace)
        {
            _connection = connection;
            _software = software ?? throw new ArgumentNullException(nameof(software));
            Log = new TraceSessionLog(trace);
        }

        public ISessionLog Log { get; }
        public LabRig? Rig => _connection?.LabRig;
        public LabStatus Status => _connection?.Status ?? SimHubMode;

        public Task<StepResult> RunActionAsync(string action, CancellationToken ct)
        {
            switch (action)
            {
                case "labDisconnect": return Standalone.DisconnectAsync(ct);
                case "labReconnect": return Standalone.ReconnectAsync(ct);
                default: return _software.RunAsync(action, ct);
            }
        }

        private StandaloneConnection Standalone =>
            _connection ?? throw new InvalidOperationException("This step needs standalone mode.");

        /// <summary>
        /// Set by <see cref="Dispose"/> when a disabled base could not be
        /// re-enabled, or when the rig thread was still in a step and has yet
        /// to leave the base tidy.
        /// </summary>
        public LabNotice? Problem { get; private set; }

        /// <summary>Ready as soon as it is opened: the connection is made by the rig thread, and steps wait for it.</summary>
        public Task Ready => Task.CompletedTask;

        /// <summary>The trace is stopped by <see cref="Dispose"/>, which waits for it.</summary>
        public bool FilesClosed { get; private set; }

        /// <summary>
        /// Closes the EXE's side. Disposing the connection is what meets the
        /// host's obligation: its rig thread runs the exit rules after its
        /// last tick and then closes the base.
        /// </summary>
        public void Dispose()
        {
            try { _connection?.Dispose(); }
            finally
            {
                bool stillStopping = _connection?.StillStopping == true;
                // While the rig thread is still stopping, the gate-on may yet be sent.
                Problem = ProblemFor(_software.RestoreDevices(), stillStopping,
                    gateLeftOff: !stillStopping && _connection?.LabRig.GateLeftOff == true);
                HidTrace.Stop(TimeSpan.FromSeconds(5));
                FilesClosed = true;
            }
        }

        /// <summary>
        /// What to tell the person after a session. A base that could not be
        /// re-enabled comes first, and a rig thread that is still stopping is
        /// said as well: the two can be about different things.
        /// </summary>
        internal static LabNotice? ProblemFor(string? restoreProblem, bool stillStopping, bool gateLeftOff = false)
        {
            var said = new List<(string Title, string Text)>();
            if (restoreProblem != null) said.Add(("The base is still disabled", restoreProblem));
            if (stillStopping) said.Add(("The lab is still finishing a step", StillStoppingText));
            if (gateLeftOff) said.Add(("ITM was left switched off", GateLeftOffText));
            return said.Count == 0 ? null : new LabNotice(said[0].Title, string.Join("\n\n", said.Select(s => s.Text)));
        }

        private const string GateLeftOffText =
            "The lab switched ITM off on the base and did not get it switched back on before the session ended: the base could not be reached, or did not take the command.\n\n" +
            "ITM stays off, even after the base is switched off and on, until something switches it on again: FanaBridge does when it next drives an ITM display, and so does the ITM switch in the Fanatec app.";

        private const string StillStoppingText =
            "A step was still running on the base when the session ended. When it finishes, the lab blanks what it lit, hands the display back and turns ITM back on if it had turned it off. If the base cannot be reached by then, ITM stays off until FanaBridge or the ITM switch in the Fanatec app turns it on.\n\n" +
            "The lab keeps running until that is done, for up to half a minute, even if this window is closed. Wait a few seconds before starting another session.";
    }
}
