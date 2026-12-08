#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Tracing;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Rig;
using FanaBridge.Lab.Scenarios;
using FanaBridge.Lab.UI;

namespace FanaBridge.HardwareTest
{
    /// <summary>
    /// The plugin as a host of the hardware lab's runner (docs/hardware-testing.md),
    /// so someone who has only FanaBridge installed can run a scenario on
    /// hardware the project does not own and send back what it recorded.
    ///
    /// It differs from the developer EXE in what it may do. It runs only the
    /// scenarios built into the plugin, in the one mode where the lab drives
    /// the base, and none of the steps that restart SimHub or the USB device.
    /// It never opens, closes or disposes the connection: it borrows the one
    /// the plugin holds, and FanaBridge's own output is paused for as long as
    /// it has it.
    /// </summary>
    internal sealed class PluginLabHost : ILabHost
    {
        /// <summary>The steps and answers of a session, as text, in its folder.</summary>
        internal const string AnswersFile = "answers.txt";

        /// <summary>Written in place of a trace file when the session was recorded into a trace that was already running.</summary>
        internal const string TraceNoteFile = "trace-location.txt";

        /// <summary>
        /// Set to 1 before SimHub starts to let a test run on a wheel base it
        /// is not for (see <see cref="Scenario.Wheelbases"/>). For the
        /// maintainer, to try a scenario's flow on other hardware; it is not
        /// in anything a tester reads. Docs: docs/hardware-testing.md.
        /// </summary>
        internal const string AnyBaseVariable = "FANABRIDGE_HARDWARE_TEST_ANY_BASE";

        private readonly FanatecPlugin _plugin;
        private readonly Func<IReadOnlyList<ScenarioEntry>> _scenarios;
        private readonly bool _anyBase;
        private readonly object _sync = new object();
        private PluginLabSession? _session;   // the last one opened; it may be over
        private RunnerWindow? _window;
        private bool _retired;

        /// <param name="plugin">The plugin whose connection sessions borrow.</param>
        /// <param name="sessionRoot">Tests: where session folders go.</param>
        /// <param name="scenarios">Tests: the scenarios to offer in place of the bundled ones.</param>
        /// <param name="anyBase">Tests: whether a test may run on a base it is not for, in place of what <see cref="AnyBaseVariable"/> says.</param>
        public PluginLabHost(FanatecPlugin plugin, string? sessionRoot = null,
            Func<IReadOnlyList<ScenarioEntry>>? scenarios = null, bool? anyBase = null)
        {
            _plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
            SessionRoot = sessionRoot ?? DefaultSessionRoot;
            _scenarios = scenarios ?? BundledScenarios.Load;
            _anyBase = anyBase ?? AnyBaseFromEnvironment();
        }

        // Read once, when the host is built: the variable is the process's
        // own, set before SimHub started.
        private static bool AnyBaseFromEnvironment()
        {
            try
            {
                string? value = Environment.GetEnvironmentVariable(AnyBaseVariable);
                return value != null && (value.Trim() == "1" || value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
            }
            catch (System.Security.SecurityException)
            {
                return false;
            }
        }

        /// <summary>
        /// A test is refused on a wheel base it is not for. It can switch off
        /// something the base keeps, and its questions are about hardware
        /// another base does not have, so on anything else its answers are
        /// noise and its risk is for nothing.
        /// </summary>
        public string? WhyNotNow(Scenario scenario)
        {
            if (scenario.Wheelbases == null || _anyBase) return null;
            string forWhich = "This test is for " + scenario.DescribeWheelbases() + ".";

            var wheelbase = _plugin.Wheelbase;
            var snap = wheelbase?.Snapshot;
            if (snap == null || !snap.Connected || !_plugin.BaseReachable)
                return forWhich + " No wheel base is connected: switch yours on and check its USB cable.";
            if (snap.BaseCode == null)
                return forWhich + (snap.HasIdentity
                    ? " FanaBridge does not recognise the wheel base that is connected."
                    : " FanaBridge has not yet been told by the wheel base which model it is.");
            if (scenario.IsFor(snap.BaseCode)) return null;
            return forWhich + " The wheel base connected is a " +
                   (FanaBridge.Core.Devices.Identity.FanatecIdentity.FriendlyBase(snap.BaseCode) ?? snap.BaseCode) + ".";
        }

        /// <summary>True when this session runs on a base the scenario is not for, because <see cref="AnyBaseVariable"/> allows it.</summary>
        internal bool RunsOnAnotherBase(Scenario scenario)
        {
            if (!_anyBase || scenario.Wheelbases == null) return false;
            var snap = _plugin.Wheelbase?.Snapshot;
            return snap == null || !scenario.IsFor(snap.BaseCode);
        }

        /// <summary>
        /// Documents\FanaBridge\Hardware tests. A tester has to find the
        /// result again to attach it, so it goes where a file dialog opens,
        /// not under SimHub's program folder. When Documents cannot be found
        /// or written to (no such folder for this account, a redirected one
        /// that is offline, or Windows refusing SimHub the right to write
        /// there), it is the same folder under the local application data
        /// folder, and failing that the temporary folder. The window says
        /// which. Looking makes the folder.
        /// </summary>
        internal static string DefaultSessionRoot => ResolveSessionRoot(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            CanKeepFilesIn);

        internal const string SessionFolder = "Hardware tests";

        /// <summary>
        /// The first of Documents and local application data that is a real
        /// place and can be written to. Never a relative path: an empty
        /// Documents path would otherwise put results under whatever folder
        /// SimHub happened to be started from.
        /// </summary>
        internal static string ResolveSessionRoot(string? documents, string? localApplicationData, Func<string, bool> usable)
        {
            foreach (string? parent in new[] { documents, localApplicationData })
            {
                if (!IsRealPlace(parent)) continue;
                string root = Path.Combine(parent!, "FanaBridge", SessionFolder);
                if (usable(root)) return root;
            }
            return Path.Combine(Path.GetTempPath(), "FanaBridge", SessionFolder);
        }

        // An absolute path with a drive or a share in front of it.
        private static bool IsRealPlace(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                string? root = Path.GetPathRoot(path);
                return !string.IsNullOrEmpty(root) && (root!.EndsWith("\\", StringComparison.Ordinal) || root.EndsWith("/", StringComparison.Ordinal));
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        /// <summary>Whether folders and files can be kept there, found out by making the folder and a file in it.</summary>
        internal static bool CanKeepFilesIn(string root)
        {
            try
            {
                Directory.CreateDirectory(root);
                string probe = Path.Combine(root, "write-test-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.Security.SecurityException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (ArgumentException) { return false; }
        }

        /// <summary>
        /// The mode in which the lab drives the base, and no software step:
        /// SimHub and the USB device cannot be restarted from in here, and
        /// the connection is the plugin's, not this host's, to close and reopen.
        /// </summary>
        public LabCapabilities Capabilities { get; } =
            new LabCapabilities(new[] { ScenarioMode.Standalone }, new string[0]);

        public string SessionRoot { get; }

        public IReadOnlyList<ScenarioEntry> Scenarios() => _scenarios();

        /// <summary>
        /// How a session gets the file it is recorded in: a trace prepared in
        /// its folder, not yet recording anything. Tests replace it with one
        /// that cannot be opened.
        /// </summary>
        internal Func<string, IReadOnlyList<KeyValuePair<string, object?>>, TraceSession> PrepareTrace { get; set; } =
            (directory, header) => HidTrace.Prepare(directory, "lab", header);

        // What is said about the wheel is what the code does and no more:
        // FanaBridge stops driving it for the test and takes it back after.
        // Not that its lights go out (buttons keep the colours the wheel
        // powers on with) or come back (there may be no device switched on
        // to drive them).
        public string StartNotice =>
            "While a test runs, FanaBridge stops driving your wheel, and takes it back when the test ends. " +
            "Don't run one during a race. Results are saved in " + SessionRoot + ".";

        public string NoScenariosNotice => "This version of FanaBridge has no hardware tests to run.";

        /// <summary>The runner's words for someone who is not a developer and is inside SimHub.</summary>
        public LabWording Wording => _wording ?? (_wording = BuildWording());
        private LabWording? _wording;

        private LabWording BuildWording() => new LabWording
        {
            WindowTitle = "FanaBridge hardware test",
            Heading = "Run a hardware test",
            Intro = "A test sends a fixed set of commands to your wheel base and asks you what you see. " +
                    "What it records helps FanaBridge support hardware its developers don't have. " +
                    "FanaBridge stops driving your wheel while a test runs, so don't start one during a race.",
            LabelPrompt = null,
            // A scenario's mode says who drives the base, in the developer
            // lab's terms ("standalone: SimHub is closed"). Here there is one
            // way to run, and the notice by the Start button describes it.
            ModeName = _ => null,
            DialogCaption = "Hardware test",
            CouldNotStart = "The test could not start. ",
            StopButton = "Stop the test",
            StopQuestion = "Stop this test? Your answers so far are kept, and FanaBridge takes your wheel back.",
            StopCaption = "Stop the test",
            PausedHint = "Press P to carry on. No steps run while the test is paused.",
            CompleteTitle = "Test finished",
            StoppedTitle = "Test stopped",
            OpenFolderButton = "Open the results folder",
            AnotherButton = "Run another test",
            ZipButton = "Save as a zip",
            ZipNotYet = "The test is still finishing a step. The zip can be saved when it has.",
            ZipFailed = "The zip could not be saved: ",
            SummaryIsProse = true,
            StepKind = StepKindFor,
            StepProgress = StepProgressFor,
            FailureText = FailureFor,
            // "found PHUB + PBME" and the display's internal state are for
            // whoever reads the trace, which has them.
            ShowStepResults = false,
        };

        internal static string StepKindFor(StepType type)
        {
            switch (type)
            {
                case StepType.Instruct: return "DO THIS";
                case StepType.Observe: return "LOOK, THEN ANSWER";
                case StepType.Set: return "SENDING A COMMAND";
                case StepType.Blank: return "SWITCHING OFF";
                case StepType.Wait: return "WAITING";
                case StepType.ReadIdentity: return "CHECKING THE WHEEL BASE";
                default: return "";
            }
        }

        // For a step the scenario gave no words of its own. Its output names
        // ("raw", "itm") are the developer's.
        internal static string StepProgressFor(Step step)
        {
            switch (step.Type)
            {
                case StepType.Set: return "Sending a command to the wheel base…";
                case StepType.Blank: return "Switching off what the test lit…";
                case StepType.Wait: return "Waiting…";
                case StepType.ReadIdentity: return "Checking which steering wheel is fitted…";
                default: return "";
            }
        }

        internal const string RetryOrSkip = "Press R to try this step again, or S to skip it.";

        /// <summary>
        /// A failed step, for the tester: what happened, and what to do next.
        /// The runner's own message goes to the trace and to answers.txt; it
        /// is shown here only when nothing better can be said.
        /// </summary>
        internal string FailureFor(StepFailureKind kind, string error)
        {
            switch (kind)
            {
                case StepFailureKind.BaseNotConnected:
                case StepFailureKind.TimedOutWaitingForBase:
                    var session = LastSession;
                    if (session != null && !session.Ended && _plugin.BaseReachable && !session.OnTheBaseItStartedOn())
                        return "A different wheel base is connected from the one this test started on, and the test will not send to it. " +
                               "Connect the first one again, wait for its name at the top right, then press R to try this step again. " +
                               "Or stop the test with Esc.";
                    return "The wheel base is not connected. Check that it is switched on and its USB cable is in, " +
                           "wait for its name at the top right, then press R to try this step again.";

                case StepFailureKind.NotDelivered:
                    return "The wheel base did not take a command. " + RetryOrSkip +
                           " If it keeps failing, skip it and say so in the issue.";

                case StepFailureKind.TimedOut:
                    return "This step took too long and was given up. " + RetryOrSkip;

                case StepFailureKind.ItmInterrupted:
                    return "The step was interrupted: the steering wheel was changed or the wheel base went away while it ran. " +
                           "Put things as the last instruction left them, then press R to try this step again.";

                case StepFailureKind.ItmNotConfirmed:
                    return "The display did not answer in time. " + RetryOrSkip +
                           " If it keeps failing, skip it and say so in the issue.";

                case StepFailureKind.WrongAttachment:
                    return "The wheel base reports a different steering wheel from the one this step needs. " +
                           "Fit what the last instruction asked for, then press R to try this step again. (" + error + ")";

                default:
                    return "This step failed. " + RetryOrSkip + " (" + error + ")";
            }
        }

        public LabNotice? BeforeStart(Scenario scenario)
        {
            lock (_sync)
            {
                if (_retired)
                    return new LabNotice("FanaBridge is not running",
                        "FanaBridge has been switched off or is shutting down, so the test cannot start.\n\nClose this window, and open it again once FanaBridge is running.");
                if (_session != null && !_session.Ended)
                    return new LabNotice("The last test is still finishing", StillFinishingBeforeStart);
            }
            if (_plugin.WizardActive)
                return new LabNotice("Close the profile wizard first",
                    "The wheel profile wizard is open, and it sends to the wheel too.\n\nClose it, then press Start again.");
            return null;
        }

        internal const string GateLeftOff =
            "The test switched ITM (the telemetry mode of a Fanatec display) off on your wheel base, and could not switch it back on before it ended: " +
            "the wheel base could not be reached, was not the one the test started on, or did not take the command.\n\n" +
            "ITM stays off, even after the wheel base is switched off and on, until something switches it on again. " +
            "The ITM switch in the Fanatec app does. So does FanaBridge, the next time it drives a telemetry display on a steering wheel fitted to that wheel base, if you use it for one.\n\n" +
            "Please say in the issue that this happened.";

        // How long a step takes to end is not known here, so no time is promised.
        internal const string StillFinishing =
            "A step was still running on the wheel base when the test ended. When that step ends, the test switches off what it lit and FanaBridge takes your wheel back.\n\n" +
            "Until then you can't start another test, and the results can't be saved as a zip: the \"Save as a zip\" button becomes available when they can. " +
            "If that does not happen, switch the wheel base off and on.";

        internal const string StillFinishingBeforeStart =
            "The last test is still finishing a step on the wheel base, and FanaBridge does not have your wheel back yet.\n\n" +
            "Try again when it has. If this message keeps coming, switch the wheel base off and on.";

        public ILabHostSession Open(LabSessionInfo session, Action<string> log)
        {
            lock (_sync)
            {
                if (_retired)
                    throw new InvalidOperationException("FanaBridge has been switched off or is shutting down.");
                // Two tests never have the base at once, and FanaBridge's
                // output is not paused twice over.
                if (_session != null && !_session.Ended)
                    throw new InvalidOperationException("The last test is still finishing a step on the wheel base. Try again when it has.");
                var opened = new PluginLabSession(_plugin, session, log, RunsOnAnotherBase(session.Scenario), PrepareTrace);
                _session = opened;
                opened.Start();
                return opened;
            }
        }

        // Every part of this has to be true of every folder a test can leave.
        // The record starts only once FanaBridge's own output is stopped, so
        // no frame drawn from a game is in it; a send FanaBridge was refused
        // during the test is recorded without its content; and the note left
        // when a trace was already running names a file, not a path.
        internal const string WhatTheFolderHolds =
            "The folder holds the test's steps, your answers and notes, every report sent to and received from the wheel base " +
            "from the moment FanaBridge stopped driving your wheel until the test ended, which wheel base and steering wheel were connected, " +
            "and which versions of FanaBridge and SimHub ran it. It holds nothing else from your PC: " +
            "none of your file or folder names, no account or computer name, and nothing from a game.";

        /// <summary>What the finished screen says: what to do with the result, then the answers that were saved.</summary>
        public string Summarize(string sessionDirectory)
        {
            string answers = "";
            try
            {
                string file = Path.Combine(sessionDirectory, AnswersFile);
                if (File.Exists(file)) answers = File.ReadAllText(file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            // The session this folder is of, when it is the last one: what it
            // knows of its own record.
            PluginLabSession? session = LastSession;
            if (session != null && !string.Equals(session.Directory, sessionDirectory, StringComparison.OrdinalIgnoreCase))
                session = null;
            string incomplete = session?.TraceProblem == null ? "" :
                "The record of this test is incomplete: " + session.TraceProblem + ". " +
                "Send the results all the same and say so in the issue; you may be asked to run the test again.\n\n";

            // Said in a dialog when the test ended, unless a step was still
            // running then: this is where it is said once that step has ended.
            string gate = session != null && session.Ended && session.Rig.GateLeftOff
                ? "ITM was left switched off. " + GateLeftOff + "\n\n"
                : "";

            return
                gate +
                incomplete +
                (_plugin.HardwareTestActive
                    ? "FanaBridge takes your wheel back as soon as the test has finished with the wheel base.\n\n"
                    : "FanaBridge has taken your wheel back.\n\n") +
                "To send the results:\n" +
                "1. Press \"" + Wording.ZipButton + "\" below. It puts one zip file next to the results folder and shows it to you.\n" +
                "2. Attach that zip to the GitHub issue you were asked to run this test for. " +
                "If nobody asked, open a new issue from FanaBridge's settings page and attach it there.\n\n" +
                WhatTheFolderHolds + "\n\n" +
                (answers.Length > 0 ? "What was saved:\n\n" + answers : "");
        }

        /// <summary>
        /// Opens the runner over <paramref name="owner"/> and returns when it
        /// is closed. It is modal on purpose: while it is open nothing else in
        /// SimHub can be clicked, so nothing on FanaBridge's own pages (a
        /// profile save, Reconnect, the display test) can interrupt a test.
        /// Call it on the UI thread.
        /// </summary>
        public void Show(Window? owner) => Show(owner, window => window.ShowDialog());

        /// <summary>
        /// As <see cref="Show(Window)"/>, with the call that shows the window
        /// given, so a test can stand in for the dialog.
        ///
        /// However that call comes back (the window closed, it threw, or the
        /// dialog went away without the window ever being told it was
        /// closing), a session still alive is ended before this returns. A
        /// test must not outlive the window that is its only way to be
        /// stopped.
        /// </summary>
        internal void Show(Window? owner, Func<RunnerWindow, bool?> showDialog)
        {
            var window = new RunnerWindow(this);
            if (owner != null)
            {
                window.Owner = owner;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            lock (_sync)
            {
                if (_retired) return;
                _window = window;
            }
            try
            {
                showDialog(window);
            }
            finally
            {
                try
                {
                    window.EndWithoutAsking();
                }
                catch (Exception ex)
                {
                    SimHub.Logging.Current.Warn("FanaBridge: closing the hardware test window: " + ex.Message);
                }

                PluginLabSession? session;
                lock (_sync)
                {
                    _window = null;
                    session = _session;
                }
                // The window ends its session. If it somehow did not, the
                // host ends its own side of it here; ending twice is harmless.
                try
                {
                    session?.Dispose();
                }
                catch (Exception ex)
                {
                    SimHub.Logging.Current.Warn("FanaBridge: ending the hardware test: " + ex.Message);
                }
            }
        }

        /// <summary>Tests: the session opened last, which may be over.</summary>
        internal PluginLabSession? LastSession
        {
            get { lock (_sync) return _session; }
        }

        /// <summary>
        /// The plugin is being switched off, or SimHub is closing. Ends a
        /// running session before the plugin's own teardown: the rig is closed
        /// to work, its thread runs the exit rules on the connection while it
        /// is still open, and this waits for that, for a bounded time. Asks
        /// nobody anything. FanaBridge's output stays paused afterwards, since
        /// teardown follows and the devices must not start up in between. The
        /// window is told to close, and closes when the UI thread gets to it.
        /// Safe from any thread; this host starts nothing afterwards.
        /// </summary>
        /// <returns>False when the session's thread was still in a step when the wait ended.</returns>
        public bool EndForTeardown()
        {
            PluginLabSession? session;
            RunnerWindow? window;
            lock (_sync)
            {
                _retired = true;
                session = _session;
                window = _window;
            }

            bool ended = session == null || session.EndForTeardown();
            if (window != null)
            {
                try { window.Dispatcher.BeginInvoke(new Action(window.EndWithoutAsking)); }
                catch (InvalidOperationException) { /* the dispatcher has shut down: the window went with it */ }
            }
            return ended;
        }
    }

    /// <summary>
    /// The plugin's side of one session: the trace it started or joined, the
    /// rig, and the thread that ticks the rig against the plugin's wheelbase.
    ///
    /// That thread is the session's hardware thread and does everything in
    /// order, by itself: it has the plugin lend the base, attaches the rig,
    /// ticks it until the session ends, runs the rig's exit rules, closes the
    /// session's files and has the plugin take the base back. It depends on no
    /// callback from SimHub, which can stop arriving. The plugin keeps
    /// servicing the connection (connect, heartbeat, identity, reconnect) on
    /// its update thread throughout.
    /// </summary>
    internal sealed class PluginLabSession : ILabHostSession
    {
        /// <summary>
        /// The rig's tick period, the developer EXE's: the button animation
        /// step sends one frame per tick.
        /// </summary>
        internal const int TickMs = 15;

        private readonly FanatecPlugin _plugin;
        private readonly FanatecWheelbase _wheelbase;
        private readonly LabSessionInfo _info;
        private readonly Action<string> _log;
        /// <summary>How long a session waits to learn whether its trace file opened.</summary>
        internal static readonly TimeSpan TraceOpenTimeout = TimeSpan.FromSeconds(5);

        private readonly TraceSession _trace;
        private readonly TraceSession? _ownTrace;   // null when the session joined a trace already running
        private readonly long _droppedBefore;       // what a joined trace had already lost
        private readonly TaskCompletionSource<bool> _ready =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _filesClosed;
        private volatile string? _traceProblem;
        private readonly SessionRecord _record;
        private readonly Thread _thread;
        private readonly string _startedOn;
        private readonly BaseIdentity _base;
        private volatile bool _stopping;
        private volatile bool _forTeardown;
        private volatile bool _ended;
        private volatile bool _startFailed;
        private volatile LabStatus _status = new LabStatus("Getting the wheel base ready…", ok: null);
        private int _disposed;

        /// <param name="plugin">The plugin whose connection the session borrows.</param>
        /// <param name="info">What the runner hands over: the scenario and its folder.</param>
        /// <param name="log">Where the session's own remarks go.</param>
        /// <param name="onAnotherBase">The scenario is not for the connected base and was let run all the same; the trace says so.</param>
        /// <param name="prepareTrace">Tests: how the session's own trace is prepared.</param>
        public PluginLabSession(FanatecPlugin plugin, LabSessionInfo info, Action<string> log, bool onAnotherBase = false,
            Func<string, IReadOnlyList<KeyValuePair<string, object?>>, TraceSession>? prepareTrace = null)
        {
            _plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
            _info = info ?? throw new ArgumentNullException(nameof(info));
            // The rig's and the display lifecycle's own remarks are a
            // developer's ("sending gate-on (FF 05 02 01)"). The window's log
            // line is left empty for a tester; they go to SimHub's log.
            _log = message => SimHub.Logging.Current.Info("FanaBridge hardware test: " + message);
            _wheelbase = plugin.Wheelbase ?? throw new InvalidOperationException("FanaBridge has not started its connection to the wheel base yet. Try again when Device Status shows your wheel base.");

            var header = new List<KeyValuePair<string, object?>>(info.Header)
            {
                new KeyValuePair<string, object?>("labHost", "plugin"),
                new KeyValuePair<string, object?>("plugin", BuildIdentity.Full),
            };
            // Whoever reads the result has to know its answers are not about
            // the hardware the scenario was written for.
            if (onAnotherBase)
                header.Add(new KeyValuePair<string, object?>("onAnotherBase", true));

            // A tester has no trace running, so the session gets one of its
            // own, in its folder. It is only prepared here: its file is
            // opened, so a session that could not be recorded is refused now,
            // before anything is lent, but nothing the plugin sends is
            // recorded into it until the hand-over has stopped FanaBridge's
            // own output (BeginRecording). A developer may have
            // FANABRIDGE_TRACE set: there is one trace per process, so the
            // session is recorded into that one, and the folder says so.
            TraceSession? running = HidTrace.Session;
            if (running == null)
            {
                var own = (prepareTrace ?? ((directory, fields) => HidTrace.Prepare(directory, "lab", fields)))(info.Directory, header);
                if (!own.WaitUntilOpen(TraceOpenTimeout))
                {
                    string why = own.FaultReason ?? "it did not open in time";
                    own.Close(TimeSpan.FromSeconds(1));
                    throw new InvalidOperationException(
                        "The file that records the test could not be created in the results folder (" + why + "). Nothing was sent to your wheel base.");
                }
                _trace = _ownTrace = own;
            }
            else
            {
                if (!running.WaitUntilOpen(TraceOpenTimeout))
                    throw new InvalidOperationException(
                        "A HID trace is already switched on (FANABRIDGE_TRACE) and its file is not open" +
                        (running.FaultReason != null ? " (" + running.FaultReason + ")" : "") + ". Nothing was sent to your wheel base.");
                _trace = running;
                _droppedBefore = running.Dropped;
                _trace.Mark("lab.session", header);
                try
                {
                    // The file's name and no more: where it is on this PC is
                    // nobody else's business, and can hold an account name.
                    string? file = _trace.Path == null ? null : Path.GetFileName(_trace.Path);
                    File.WriteAllText(Path.Combine(info.Directory, PluginLabHost.TraceNoteFile),
                        "A HID trace was already being recorded when this test started (FANABRIDGE_TRACE is set), " +
                        "so the test was recorded into that trace and no trace file was written to this folder.\r\n\r\n" +
                        "The trace is the file " + (file ?? "that FANABRIDGE_TRACE's folder holds") +
                        ", in the folder FANABRIDGE_TRACE names.\r\n");
                }
                catch (IOException ex) { _log("The note about the trace could not be written: " + ex.Message); }
                catch (UnauthorizedAccessException ex) { _log("The note about the trace could not be written: " + ex.Message); }
            }

            // The transport was built before this trace existed, so the trace
            // has neither its creation marker nor the identity it read at
            // connect. This says what the session started with.
            var snap = _wheelbase.Snapshot;
            _startedOn = snap.Connected
                ? (snap.ProductName ?? "Fanatec base") + " · " +
                  (snap.WheelDetected ? (snap.WheelCode ?? "unrecognized wheel") + (snap.ModuleCode != null ? " + " + snap.ModuleCode : "") : "no wheel")
                : "not connected";
            _trace.Mark("lab.connection",
                ("connected", snap.Connected), ("productId", snap.ProductId), ("product", snap.ProductName),
                ("base", snap.BaseCode), ("wheel", snap.WheelCode), ("module", snap.ModuleCode),
                ("identity", _wheelbase.LastRawReport));

            // The session is for this base and no other, whatever the plugin's
            // connection finds itself on later.
            _base = BaseIdentity.Of(_wheelbase);

            _record = new SessionRecord(new TraceSessionLog(_trace), info.Scenario);
            Rig = new LabRig(_log);
            _thread = new Thread(Loop) { IsBackground = true, Name = "FanaBridge hardware test" };
        }

        /// <summary>How long <see cref="Dispose"/> waits for the rig thread to stop.</summary>
        internal int StopTimeoutMs { get; set; } = 3000;

        /// <summary>How long plugin teardown waits for the rig thread to stop.</summary>
        internal int TeardownTimeoutMs { get; set; } = 3000;

        public ISessionLog Log => _record;
        public LabRig Rig { get; }
        LabRig? ILabHostSession.Rig => Rig;
        public LabStatus Status => _status;
        public LabNotice? Problem { get; private set; }

        /// <summary>
        /// Completes once the base is the session's: FanaBridge's own output
        /// is stopped and blanked, and the rig has the connection. Fails when
        /// the hand-over did; the loan has then been undone, and nothing of
        /// the session's was sent.
        /// </summary>
        public Task Ready => _ready.Task;

        /// <summary>True once the session's trace is closed and its answers are written: the folder is complete.</summary>
        public bool FilesClosed => _filesClosed;

        /// <summary>
        /// Why the record of this session is not whole, in words for the
        /// person, or null when it is: the trace lost events, stopped being
        /// written, or could not be finished. Known once <see cref="FilesClosed"/>.
        /// </summary>
        public string? TraceProblem => _traceProblem;

        /// <summary>The session's folder.</summary>
        internal string Directory => _info.Directory;

        /// <summary>True once the rig thread has finished: the base is back with the plugin, or the plugin has gone.</summary>
        public bool Ended => _ended;

        /// <summary>Tests: the rig thread's managed id.</summary>
        internal int RigThreadId => _thread.ManagedThreadId;

        /// <summary>No software step is offered (see <see cref="PluginLabHost.Capabilities"/>), so none is run.</summary>
        public Task<StepResult> RunActionAsync(string action, CancellationToken ct) =>
            Task.FromResult(StepResult.Failure("This kind of step (" + action + ") cannot be run from inside SimHub."));

        public void Start() => _thread.Start();

        // ── Rig thread ───────────────────────────────────────────────────

        private void Loop()
        {
            bool lent = false;
            try
            {
                try
                {
                    // Hand-over: FanaBridge's own output is stopped, the
                    // session starts being recorded, the devices are blanked,
                    // and the rig's first report is the next thing on the
                    // wire. If it fails, the plugin has undone it.
                    _plugin.LendToHardwareTest(BeginRecording, StopRecording);
                    lent = true;
                    _trace.Mark("lab.lent");
                    Rig.Attach(_wheelbase, OnTheBaseItStartedOn);
                }
                catch (Exception ex)
                {
                    _startFailed = true;
                    _status = new LabStatus("The test could not start", ok: false);
                    _log("The test could not take the wheel base: " + ex);
                    _trace.Mark("lab.start-failed", ("error", ex.Message));
                    if (lent)
                    {
                        // Lent, and then the rig could not be given the
                        // connection: nothing of the test's was sent, so the
                        // base goes straight back.
                        lent = false;
                        StopRecording();
                        try { _plugin.TakeBackFromHardwareTest(); }
                        catch (Exception undo) { _log("Handing the wheel base back failed: " + undo.Message); }
                    }
                    _ready.TrySetException(new InvalidOperationException(
                        "FanaBridge could not hand the wheel base over to the test (" + ex.Message + "). Nothing has changed: FanaBridge still has your wheel.", ex));
                    return;
                }
                _ready.TrySetResult(true);

                bool wasConnected = false;
                while (!_stopping)
                {
                    try
                    {
                        wasConnected = TickOnce(wasConnected);
                    }
                    catch (Exception ex)
                    {
                        _log("Rig tick failed: " + ex.Message);
                        Rig.FailCurrent(ex.Message);
                    }
                    Thread.Sleep(TickMs);
                }
            }
            finally
            {
                // Every way out of this thread ends here. The exit rules run
                // on this thread, straight after the last tick and while the
                // connection is still the plugin's to keep open, with nothing
                // of FanaBridge's sent in between: its output is still paused.
                try
                {
                    Rig.RunExitRules();
                }
                catch (Exception ex)
                {
                    _log("Leaving the wheel base tidy failed: " + ex.Message);
                }
                finally
                {
                    _trace.Mark("lab.done", ("teardown", _forTeardown));
                    CloseFiles();

                    // Hand-back, after the session's last report and after its
                    // trace has closed. Not when the plugin is being torn
                    // down: its own teardown is next, and the devices must not
                    // start up only to be stopped again.
                    if (lent && !_forTeardown)
                    {
                        try { _plugin.TakeBackFromHardwareTest(); }
                        catch (Exception ex) { _log("Handing the wheel base back failed: " + ex.Message); }
                    }
                    _ready.TrySetCanceled();   // never reached the hand-over at all
                    _ended = true;
                }
            }
        }

        private bool TickOnce(bool wasConnected)
        {
            // The plugin's update thread owns the connection; this only asks
            // whether the base can be reached right now, and whether it is
            // still the one the session started on. A different base is, to
            // the rig, no base: its steps fail for Retry and it sends nothing.
            bool reachable = _plugin.BaseReachable;
            bool connected = reachable && OnTheBaseItStartedOn();
            if (wasConnected && !connected)
                Rig.ConnectionLost();
            _status = Describe(reachable, connected);
            Rig.Tick(connected);
            return connected;
        }

        // The line at the top right of the window, in a tester's words: no
        // connection errors written for a log, and names in place of codes.
        private LabStatus Describe(bool reachable, bool connected)
        {
            var snap = _wheelbase.Snapshot;
            if (!reachable || !snap.Connected)
                return new LabStatus("Wheel base not connected", ok: false);
            if (!connected)
                return new LabStatus(
                    snap.HasIdentity
                        ? "A different wheel base is connected. Connect the one this test started on"
                        : "Wheel base connected, waiting for it to say which it is…",
                    ok: false);

            string wheel = !snap.IdentityStable ? "checking the steering wheel…"
                : !snap.WheelDetected ? "no steering wheel"
                : (snap.AttachmentFriendlyName ?? snap.WheelCode ?? "a steering wheel FanaBridge does not recognise") +
                  (snap.ModuleCode != null ? " + " + (snap.ModuleFriendlyName ?? snap.ModuleCode) : "");
            return new LabStatus((snap.BaseFriendlyName ?? snap.ProductName ?? "Wheel base") + " · " + wheel, ok: true);
        }

        /// <summary>Whether the plugin's connection is on the base this session started on.</summary>
        internal bool OnTheBaseItStartedOn() => _base.IsStill(_wheelbase);

        // Called by the hand-over once nothing of FanaBridge's own can reach
        // the base: from here the session's trace records what the
        // connection carries. Not earlier, or the last frame FanaBridge drew
        // from a game could be in a file the person sends on.
        private void BeginRecording()
        {
            if (_ownTrace != null)
                HidTrace.Attach(_ownTrace);
        }

        // Stops the session's own trace recording what the connection
        // carries, at once and without waiting for its file. For a hand-over
        // that failed: FanaBridge's output is about to be let go again, and
        // none of it belongs in the session's file. CloseFiles finishes the file.
        private void StopRecording()
        {
            if (_ownTrace != null && ReferenceEquals(HidTrace.Session, _ownTrace))
                HidTrace.Stop(TimeSpan.Zero);
        }

        /// <summary>
        /// Makes the folder complete: stops the trace this session started, so
        /// its file has its footer, and saves the answers as text. Says in
        /// <see cref="TraceProblem"/> when the trace is not all there.
        /// </summary>
        private void CloseFiles()
        {
            try
            {
                if (_ownTrace != null)
                {
                    var wait = TimeSpan.FromSeconds(_forTeardown ? 1 : 5);
                    bool closed = ReferenceEquals(HidTrace.Session, _ownTrace) ? HidTrace.Stop(wait) : _ownTrace.Close(wait);
                    if (!closed)
                        _traceProblem = "its file was still being written when the test ended";
                    else if (_ownTrace.Faulted)
                        _traceProblem = "its file could not be written to the end";
                    else if (_ownTrace.Dropped > 0)
                        _traceProblem = _ownTrace.Dropped + " of its entries were lost because they came faster than they could be written";
                }
                else if (_trace.Faulted)
                    _traceProblem = "the trace that was already running stopped being written";
                else if (_trace.Dropped > _droppedBefore)
                    _traceProblem = (_trace.Dropped - _droppedBefore) + " of its entries were lost because they came faster than they could be written";

                if (_traceProblem != null) _log("The record of the test is incomplete: " + _traceProblem + ".");
            }
            catch (Exception ex)
            {
                _traceProblem = "closing it failed";
                _log("Closing the trace failed: " + ex.Message);
            }

            try
            {
                // A test that never started has no steps or answers to save.
                if (!_startFailed)
                {
                    var about = new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>("FanaBridge", BuildIdentity.Full),
                        new KeyValuePair<string, string>("Wheel base", _startedOn),
                    };
                    if (_traceProblem != null)
                        about.Add(new KeyValuePair<string, string>("Record", "incomplete: " + _traceProblem));
                    File.WriteAllText(Path.Combine(_info.Directory, PluginLabHost.AnswersFile), _record.ToText(about));
                }
            }
            catch (Exception ex)
            {
                _log("Saving the answers failed: " + ex.Message);
            }
            _filesClosed = true;
        }

        // ── Ending, from another thread ──────────────────────────────────

        /// <summary>
        /// Ends the session from the thread that closes it (the UI's). The rig
        /// thread finishes the tick it is in, runs the exit rules, closes the
        /// files and hands the base back. This waits for that, but not for
        /// ever: a step that takes longer leaves <see cref="Problem"/> set,
        /// and FanaBridge's output stays paused until the rig thread is done.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Rig.CloseToWork();
            _stopping = true;
            if (!Join(StopTimeoutMs))
            {
                if (_forTeardown) return;
                Problem = new LabNotice("The test is still finishing", PluginLabHost.StillFinishing);
                _log("The test is still in the middle of a step; it leaves the wheel base tidy when the step ends.");
            }
            else if (Rig.GateLeftOff && !_forTeardown)
            {
                Problem = new LabNotice("ITM was left switched off", PluginLabHost.GateLeftOff);
            }
        }

        /// <summary>
        /// Ends the session because the plugin is going away. As
        /// <see cref="Dispose"/>, except that the base is not handed back:
        /// the plugin's teardown follows, and closes the connection.
        ///
        /// Whatever the wait for the rig thread comes to, the rig is then
        /// sealed, so nothing more is sent through it from any thread, and
        /// the one thing that would outlive the connection is settled here,
        /// on the calling thread: if the test had left ITM switched off, the
        /// gate-on is sent now, once, while the connection is still open.
        /// </summary>
        /// <returns>False when the rig thread was still in a step when the wait ended.</returns>
        public bool EndForTeardown()
        {
            // A session that was already over has said what it had to say,
            // to the person, and FanaBridge has had the base back since. What
            // ITM is set to now is no longer this session's to change.
            if (_ended) return true;

            _forTeardown = true;
            Rig.CloseToWork();
            _stopping = true;
            bool stopped = Join(TeardownTimeoutMs);
            if (!stopped)
                SimHub.Logging.Current.Warn(
                    "FanaBridge: a hardware test was still in a step when FanaBridge shut down. What the test lit may be left on.");

            switch (Rig.SealAndSettleGate())
            {
                case GateSettlement.TurnedBackOn:
                    SimHub.Logging.Current.Info(
                        "FanaBridge: the hardware test had left ITM switched off; it was switched back on before the connection was closed.");
                    break;
                case GateSettlement.LeftOff:
                    SimHub.Logging.Current.Warn(
                        "FanaBridge: the hardware test had left ITM switched off, and the wheel base it was switched off on could not be reached to switch it back on. " +
                        "It stays off until FanaBridge next drives an ITM display on that base, or the ITM switch in the Fanatec app is used.");
                    break;
            }
            return stopped;
        }

        private bool Join(int timeoutMs) =>
            (_thread.ThreadState & ThreadState.Unstarted) != 0 || _thread.Join(timeoutMs);
    }
}
