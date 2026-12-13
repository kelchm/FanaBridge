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
        /// Set to 1 before SimHub starts to let a test run on a wheelbase it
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
        /// A test is refused on a wheelbase it is not for. It can switch off
        /// something the base keeps, and its questions are about hardware
        /// another base does not have, so on anything else its answers are
        /// noise and its risk is for nothing.
        /// </summary>
        public string? WhyNotNow(Scenario scenario)
        {
            var wheelbase = _plugin.Wheelbase;
            return WhyNot(scenario, wheelbase?.Snapshot, _plugin.BaseReachable);
        }

        // The same question, of one look at the connection: the list asks it
        // of the connection as it is now, and a session of the look its
        // identity was taken from.
        private string? WhyNot(Scenario scenario, WheelbaseSnapshot? snap, bool reachable)
        {
            if (scenario.Wheelbases == null || _anyBase) return null;
            string forWhich = "This test requires " + scenario.DescribeWheelbases() + ".";

            if (snap == null || !snap.Connected || !reachable)
                return forWhich + " No wheelbase detected — power it on and check the USB cable.";
            if (snap.BaseCode == null)
                return forWhich + (snap.HasIdentity
                    ? " FanaBridge doesn't recognize the connected wheelbase."
                    : " Waiting for the connected wheelbase to report its model.");
            if (scenario.IsFor(snap.BaseCode)) return null;
            return forWhich + " Connected: " +
                   (FanaBridge.Core.Devices.Identity.FanatecIdentity.FriendlyBase(snap.BaseCode) ?? snap.BaseCode) + ".";
        }

        /// <summary>True when a session on this base runs on one the scenario is not for, because <see cref="AnyBaseVariable"/> allows it.</summary>
        private bool RunsOnAnotherBase(Scenario scenario, WheelbaseSnapshot snap)
        {
            if (!_anyBase || scenario.Wheelbases == null) return false;
            return !scenario.IsFor(snap.BaseCode);
        }

        /// <summary>
        /// PluginsData\FanaBridge\Hardware tests in SimHub's own folder, beside
        /// the data SimHub keeps for its plugins. The tester picks where the
        /// zip they send goes; this is only where the raw folders are kept.
        /// When SimHub's folder cannot be written to, it is
        /// %LOCALAPPDATA%\FanaBridge\Hardware tests, and failing that the
        /// same under the temporary folder. Looking makes the folder.
        /// </summary>
        internal static string DefaultSessionRoot => ResolveSessionRoot(
            SimHubFolder(),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            CanKeepFilesIn);

        internal const string SessionFolder = "Hardware tests";

        /// <summary>
        /// SimHub's install folder: where SimHub's own plugin assembly was
        /// loaded from. Not the working directory, which is SimHub's folder
        /// only as long as nothing has changed it.
        /// </summary>
        internal static string? SimHubFolder()
        {
            try
            {
                return Path.GetDirectoryName(typeof(SimHub.Plugins.PluginManager).Assembly.Location);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return null;
            }
        }

        /// <summary>
        /// The first of SimHub's PluginsData folder and local application data
        /// that is a real place and can be written to, else the temporary
        /// folder. Never a relative path, which would put results under
        /// whatever folder SimHub happened to be started from.
        /// </summary>
        internal static string ResolveSessionRoot(string? simHubFolder, string? localApplicationData, Func<string, bool> usable)
        {
            var candidates = new[]
            {
                IsRealPlace(simHubFolder) ? Path.Combine(simHubFolder!, "PluginsData", "FanaBridge", SessionFolder) : null,
                IsRealPlace(localApplicationData) ? Path.Combine(localApplicationData!, "FanaBridge", SessionFolder) : null,
            };
            foreach (string? root in candidates)
                if (root != null && usable(root)) return root;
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
        // FanaBridge pauses what it sends for the test and resumes once the
        // test has finished with the wheelbase, which can be some time after
        // the test's last step. Not that its lights go out (buttons keep the
        // colours the wheel powers on with) or come back (there may be no
        // device switched on to drive them).
        public string StartNotice =>
            "FanaBridge pauses its wheel LED and display output while the test runs, then resumes automatically. " +
            "Don't run while driving.";

        public string NoScenariosNotice => "No hardware tests are included in this build of FanaBridge.";

        /// <summary>The runner's words for someone who is not a developer and is inside SimHub.</summary>
        public LabWording Wording => _wording ?? (_wording = BuildWording());
        private LabWording? _wording;

        private LabWording BuildWording() => new LabWording
        {
            WindowTitle = "FanaBridge Hardware Test",
            Heading = "Hardware Test",
            Intro = "Run a guided test on your wheelbase and capture a USB trace alongside your observations.",
            LabelPrompt = null,
            // A scenario's mode says who drives the base, in the developer
            // lab's terms ("standalone: SimHub is closed"). Here there is one
            // way to run, and the notice by the Start button describes it.
            ModeName = _ => null,
            DialogCaption = "Hardware Test",
            StartFailure = StartFailureFor,
            GettingReady = "Preparing your wheelbase — waiting for FanaBridge to pause output…",
            CancelStartButton = "Cancel",
            StopButton = "Stop",
            StopQuestion = "Stop this test? Your completed steps so far will be saved. " + ResumesOnceFinished,
            StopCaption = "Stop test",
            PausedHint = "Press P to resume.",
            CompleteTitle = "Test complete",
            StoppedTitle = "Test stopped",
            OpenFolderButton = "Open results folder",
            AnotherButton = "Run another test",
            ZipButton = "Save as zip",
            ZipNotYet = "Still finishing up — you can save the zip once it's ready.",
            ZipFailed = ZipFailureFor,
            ZipNotShown = "Couldn't open the folder in Explorer.",
            SummaryIsProse = true,
            StepKind = StepKindFor,
            StepProgress = StepProgressFor,
            FailureText = FailureFor,
            CanSkip = CanSkip,
            // "found PHUB + PBME" and the display's internal state are for
            // whoever reads the trace, which has them.
            ShowStepResults = false,
        };

        /// <summary>What becomes of the wheel once a test is over or stopped: no time is promised, because none is known.</summary>
        internal const string ResumesOnceFinished =
            "FanaBridge resumes its wheel output once the test finishes with the wheelbase.";

        internal const string CouldNotStart = "The test couldn't start. ";

        /// <summary>
        /// A start that did not happen, for the tester. A refusal carries
        /// words written for them. Anything else is an error whose own text
        /// is a developer's, and can hold a path on this PC: it goes to
        /// SimHub's log, and the tester is told where to look.
        /// </summary>
        internal static string StartFailureFor(Exception ex)
        {
            if (ex is LabRefusal) return CouldNotStart + ex.Message;
            SimHub.Logging.Current.Warn("FanaBridge: the hardware test could not start: " + ex);
            return CouldNotStart + "Something went wrong during setup. Nothing was sent to your wheelbase. " +
                   "Details are in SimHub's log.";
        }

        internal static string ZipFailureFor(Exception ex)
        {
            SimHub.Logging.Current.Warn("FanaBridge: the hardware test's zip could not be saved: " + ex);
            return "Couldn't save the zip. If that file, or one in the results folder, is open in another program, close it and try again, or save somewhere else. " +
                   "Details are in SimHub's log.";
        }

        internal static string StepKindFor(StepType type)
        {
            switch (type)
            {
                case StepType.Instruct: return "INSTRUCTIONS";
                case StepType.Observe: return "OBSERVE";
                case StepType.Set: return "SENDING COMMAND";
                case StepType.Blank: return "CLEANING UP";
                case StepType.Wait: return "WAITING";
                case StepType.ReadIdentity: return "CHECKING HARDWARE";
                default: return "";
            }
        }

        // For a step the scenario gave no words of its own. Its output names
        // ("raw", "itm") are the developer's.
        internal static string StepProgressFor(Step step)
        {
            switch (step.Type)
            {
                case StepType.Set: return "Sending command to your wheelbase…";
                case StepType.Blank: return "Clearing test lights and displays…";
                case StepType.Wait: return "Waiting…";
                case StepType.ReadIdentity: return "Checking connected hardware…";
                default: return "";
            }
        }

        /// <summary>
        /// Whether a failed step may be skipped. Not one that sends to the
        /// wheelbase: the step after it asks what the command did, and a
        /// tester who skipped it would be answering about something that
        /// never happened. A step that only waits may be.
        /// </summary>
        internal static bool CanSkip(Step step)
        {
            switch (step.Type)
            {
                case StepType.Set:
                case StepType.Blank:
                case StepType.ReadIdentity:
                    return false;
                default:
                    return true;
            }
        }

        /// <summary>What a tester does about a failed step that sends to the wheelbase: the bundled test's own first instruction.</summary>
        internal const string RetryThenStop =
            "Press R to retry. If it fails again, press Esc to stop and send what you have — this step can't be skipped because the next screen asks what it did.";

        internal const string RetryOrSkip = "Press R to retry, or S to skip it.";

        private static string WhatNext(Step step) => CanSkip(step) ? RetryOrSkip : RetryThenStop;

        /// <summary>
        /// A failed step, for the tester: what is known to have happened, and
        /// what to do next. It is chosen from why the step failed, as the
        /// step itself reported it, not from how things stand when it is
        /// shown. The runner's own message is a developer's: it is in the
        /// trace and in answers.txt, and is not shown here.
        /// </summary>
        internal static string FailureFor(Step step, StepFailureKind kind, string error)
        {
            const string retryOrStop = "press R to retry, or Esc to stop the test.";
            const string waitForName = "wait for its name at the top right, then " + retryOrStop;
            switch (kind)
            {
                case StepFailureKind.BaseNotConnected:
                    return "The wheelbase wasn't connected when this step ran. Check power and the USB cable, " + waitForName;

                // The step ran out of time with the base away. It may never
                // have had the base, or have sent its command and lost the
                // base before the answer: which is not known here, so
                // nothing is said of when the base went.
                case StepFailureKind.TimedOutWaitingForBase:
                    return "The wheelbase wasn't connected when this step timed out. Check power and the USB cable, " + waitForName;

                case StepFailureKind.AnotherBase:
                    return "A different wheelbase was detected — this test only sends commands to the one it started on. Reconnect the original wheelbase, " + waitForName;

                case StepFailureKind.BaseNotIdentified:
                    return "The wheelbase just reconnected and hasn't reported its model yet, so nothing was sent. " +
                           "Wait for its name at the top right, then " + retryOrStop;

                case StepFailureKind.NotDelivered:
                    return "Part of this command didn't reach the wheelbase. " + WhatNext(step);

                case StepFailureKind.TimedOut:
                    return "This step timed out. " + WhatNext(step);

                case StepFailureKind.ItmInterrupted:
                    return "This step was interrupted because the wheel changed or the wheelbase disconnected. " +
                           "Restore the setup from the last instruction, then " + retryOrStop;

                case StepFailureKind.ItmNotConfirmed:
                    return "Couldn't confirm that the display updated as requested. " + WhatNext(step);

                case StepFailureKind.WrongAttachment:
                    return "The wheelbase reports a different steering wheel than this step expects. " +
                           "Attach the wheel from the last instruction, then " + retryOrStop;

                default:
                    return "This step failed. " + WhatNext(step);
            }
        }

        public LabNotice? BeforeStart(Scenario scenario)
        {
            lock (_sync)
            {
                if (_retired)
                    return new LabNotice("FanaBridge isn't running",
                        "FanaBridge is turned off or shutting down, so the test can't start.\n\nClose this window and reopen it once FanaBridge is running.");
                if (_session != null && !_session.Ended)
                    return new LabNotice("The last test is still finishing", StillFinishingBeforeStart);
            }
            if (_plugin.WizardActive)
                return new LabNotice("Close the profile wizard first",
                    "The wheel profile wizard also sends to your wheel.\n\nClose it, then press Start again.");
            return null;
        }

        internal const string GateLeftOffTitle = "ITM was left off";

        // What stays true of the wheelbase until somebody acts, and who can.
        private const string TurnItmBackOn =
            "ITM stays off, even if you power-cycle the wheelbase, until something turns it back on. " +
            "Use the ITM switch in the Fanatec App. FanaBridge also turns it on the next time it drives a telemetry display on a steering wheel attached to that wheelbase.\n\n";

        internal const string GateLeftOff =
            "The test turned off ITM (telemetry mode for Fanatec displays) and couldn't turn it back on before it ended: " +
            "the wheelbase couldn't be reached, wasn't the one the test started on, or didn't take the command.\n\n" +
            TurnItmBackOn +
            "Please mention this in the GitHub issue.";

        /// <summary>
        /// The same, for a test that finished with the wheelbase some time
        /// after the person was told it was still finishing. Another test
        /// can have been started by the time this is read, so it begins by
        /// saying which test it is about.
        /// </summary>
        internal static string GateLeftOffLateFor(DateTime started) =>
            "This is about the hardware test you started at " + started.ToString("t") + ".\n\n" + GateLeftOff;

        /// <summary>The same, for a test that FanaBridge had to end because it was being switched off or SimHub was closing.</summary>
        internal const string GateLeftOffAtShutdown =
            "FanaBridge was turned off, or SimHub closed, during a hardware test. The test had turned off ITM (telemetry mode for Fanatec displays), or was doing so, " +
            "and FanaBridge couldn't turn it back on before disconnecting: the wheelbase couldn't be reached, wasn't the one the test started on, didn't take the command, " +
            "or one of the test's commands was still being sent.\n\n" +
            TurnItmBackOn +
            "If you ran the test for a GitHub issue, please mention this there.";

        // What is still going on is not known here (the hand-over, a step,
        // the tidying up afterwards or the files), nor how long it takes, so
        // neither is named and no time is promised.
        internal const string StillFinishing =
            "The test is still finishing. " + ResumesOnceFinished + "\n\n" +
            "Until then you can't start another test or save the results. The \"Save as zip\" button turns on when they're ready. " +
            "If it never does, turn the wheelbase off and on.";

        internal const string StillFinishingBeforeStart =
            "FanaBridge hasn't resumed its wheel output yet.\n\n" +
            "Try again shortly. If this message keeps appearing, turn the wheelbase off and on.";

        public ILabHostSession Open(LabSessionInfo session, Action<string> log)
        {
            lock (_sync)
            {
                if (_retired)
                    throw new LabRefusal("FanaBridge is turned off or shutting down.");
                // Two tests never have the base at once, and FanaBridge's
                // output is not paused twice over.
                if (_session != null && !_session.Ended)
                    throw new LabRefusal("The last test is still finishing. Try again shortly.");

                var wheelbase = _plugin.Wheelbase ?? throw new LabRefusal(
                    "FanaBridge hasn't connected to your wheelbase yet. Try again once Device Status shows it.");

                // One look at the connection decides which base this session
                // is for and whether the test may run on it. The session
                // sends to that base and no other from here on: a base
                // swapped in after this look is never the one the
                // requirement was checked against.
                var identity = BaseIdentity.Of(wheelbase);
                string? notOnThis = WhyNot(session.Scenario, identity.StartedOn, identity.Reachable && _plugin.BaseReachable);
                if (notOnThis != null)
                    throw new LabRefusal(notOnThis);

                var opened = new PluginLabSession(this, _plugin, wheelbase, session, identity,
                    RunsOnAnotherBase(session.Scenario, identity.StartedOn), PrepareTrace);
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
            "What's included: the test steps, USB traffic for this test, your answers and notes, connected Fanatec hardware, and your FanaBridge and SimHub versions. " +
            "No account names, file paths, or game data are included.";

        /// <summary>
        /// What the folder holds when the session was recorded into a trace
        /// that was already running: the reports are not in it, and the zip
        /// alone does not show what the wheelbase was sent.
        /// </summary>
        internal const string WhatTheFolderHoldsWithoutItsTrace =
            "What's included: the test steps, your answers and notes, connected Fanatec hardware, and your FanaBridge and SimHub versions — but not the USB traffic. " +
            "FANABRIDGE_TRACE was already recording a HID trace, so the traffic was written there; " + TraceNoteFile + " inside the zip names that file. " +
            "Note that this trace covers everything FanaBridge sent and received while recording, not just this test.";

        /// <summary>What the finished screen says: what to do with the result, then the answers that were saved.</summary>
        public string Summarize(string sessionDirectory)
        {
            string answers = "";
            bool traceIsElsewhere = false;
            try
            {
                string file = Path.Combine(sessionDirectory, AnswersFile);
                if (File.Exists(file)) answers = File.ReadAllText(file);
                traceIsElsewhere = File.Exists(Path.Combine(sessionDirectory, TraceNoteFile));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            // The session this folder is of, when it is the last one: what it
            // knows of its own record.
            PluginLabSession? session = LastSession;
            if (session != null && !string.Equals(session.Directory, sessionDirectory, StringComparison.OrdinalIgnoreCase))
                session = null;
            string incomplete = session?.RecordProblem == null ? "" :
                "The record of this test is incomplete: " + session.RecordProblem + ". " +
                "Please send it anyway and mention this in the issue. You may be asked to run the test again.\n\n";

            // Known only once the test has finished with the wheelbase,
            // which can be after this screen was first filled: it is filled
            // again then (GateLeftOffLate).
            string gate = session != null && session.Ended && session.Rig.GateLeftOff
                ? GateLeftOffTitle + ". " + GateLeftOff + "\n\n"
                : "";

            bool retired;
            lock (_sync) retired = _retired;
            // Nothing about the wheel when FanaBridge is going away: it is
            // not taking anything back.
            string wheel = retired ? ""
                : _plugin.HardwareTestActive
                    ? ResumesOnceFinished + "\n\n"
                    : "FanaBridge has resumed its wheel output.\n\n";

            return
                gate +
                incomplete +
                "Next steps:\n" +
                "1. Click \"" + Wording.ZipButton + "\" below to save your results.\n" +
                "2. Attach the zip file to the GitHub issue that requested this test (or open a new issue from FanaBridge's Settings page).\n" +
                (traceIsElsewhere ? "3. Also attach the trace file named in " + TraceNoteFile + " — the USB traffic is in that file rather than the zip.\n" : "") +
                "\n" +
                (traceIsElsewhere ? WhatTheFolderHoldsWithoutItsTrace : WhatTheFolderHolds) + "\n\n" +
                wheel +
                (answers.Length > 0 ? "Saved in " + AnswersFile + ":\n\n" + answers : "");
        }

        /// <summary>
        /// Opens the runner over <paramref name="owner"/> and returns when it
        /// is closed. It is modal on purpose: while it is open nothing else in
        /// SimHub can be clicked, so nothing on FanaBridge's own pages (a
        /// profile save, Reconnect, the display test) can interrupt a test.
        /// Call it on the UI thread.
        /// </summary>
        public void Show(Window? owner) => Show(owner, ShowDialogForTest ?? (window => window.ShowDialog()));

        /// <summary>Tests: stands in for the dialog when the window is opened through <see cref="Show(Window)"/>.</summary>
        internal Func<RunnerWindow, bool?>? ShowDialogForTest { get; set; }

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
            // What a session left to say when the window ended it without a
            // dialog is not lost: it is kept for the settings page.
            window.ProblemNotTold = NotTold;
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

        // A notice the window had and showed nobody, because it was ended
        // without asking. The one about ITM is about the person's hardware
        // and has to reach them; the rest say only that a test was still
        // finishing, which the log records.
        private void NotTold(LabNotice notice)
        {
            if (notice.Title == GateLeftOffTitle)
                HardwareTestNotices.Add(notice);
            else
                SimHub.Logging.Current.Info("FanaBridge hardware test: " + notice.Title + ".");
        }

        /// <summary>
        /// A session has finished with the wheelbase after the person was
        /// told only that it was still finishing, and it left ITM switched
        /// off. They are told now: on the finished screen if that is what
        /// the window shows, in a dialog over the window if it has moved on,
        /// and by the settings page if the window has gone. Any thread.
        /// </summary>
        internal void GateLeftOffLate(PluginLabSession session)
        {
            var notice = new LabNotice(GateLeftOffTitle, GateLeftOffLateFor(session.StartedAt));
            // Kept for the settings page, once, by whichever of the ways
            // below finds that the window will not say it.
            int kept = 0;
            void Keep()
            {
                if (Interlocked.Exchange(ref kept, 1) == 0) HardwareTestNotices.Add(notice);
            }

            RunnerWindow? window;
            lock (_sync) window = _window;
            if (window != null && !window.Dispatcher.HasShutdownStarted)
            {
                try
                {
                    var posted = window.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        // The summary is built from the session, which now knows.
                        if (window.RefreshFinished(session.Directory)) return;
                        if (!window.TellNotice(notice)) Keep();
                    }));
                    // Taken by the dispatcher is not yet told: a dispatcher
                    // that shuts down before it gets to this drops it.
                    posted.Aborted += (s, e) => Keep();
                    if (posted.Status != System.Windows.Threading.DispatcherOperationStatus.Aborted)
                    {
                        SimHub.Logging.Current.Warn("FanaBridge: a hardware test ended with ITM left switched off on the wheelbase.");
                        return;
                    }
                }
                catch (InvalidOperationException) { /* the dispatcher has shut down: the window went with it */ }
            }
            Keep();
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

            // Before the window is told, so that whichever of the two gets to
            // the session first, the base is not handed back to devices that
            // are about to be torn down.
            session?.MarkForTeardown();

            // Before the wait, so that it is ahead of anything the session's
            // ending queues for the window: the window ends without a word
            // about a start that was cut short.
            if (window != null)
            {
                try { window.Dispatcher.BeginInvoke(new Action(window.EndWithoutAsking)); }
                catch (InvalidOperationException) { /* the dispatcher has shut down: the window went with it */ }
            }
            return session == null || session.EndForTeardown();
        }
    }

    /// <summary>
    /// What a hardware test left for the person to hear when there was no
    /// window to say it in: the test's window had closed, or was closed by
    /// FanaBridge itself. They are kept for the life of the process, across a
    /// plugin that is switched off and on again, and FanaBridge's settings
    /// page shows them when it is next able to. Each is also in SimHub's log.
    /// </summary>
    internal static class HardwareTestNotices
    {
        private static readonly object Sync = new object();
        private static readonly List<LabNotice> Pending = new List<LabNotice>();

        /// <summary>Raised, on whatever thread added it, when a notice is waiting.</summary>
        public static event Action? Added;

        public static void Add(LabNotice notice)
        {
            if (notice == null) throw new ArgumentNullException(nameof(notice));
            SimHub.Logging.Current.Warn("FanaBridge hardware test: " + notice.Title + ". " + notice.Message.Replace("\n\n", " "));
            lock (Sync) Pending.Add(notice);
            try { Added?.Invoke(); }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("FanaBridge: showing a hardware test notice: " + ex.Message);
            }
        }

        /// <summary>The notices waiting, which are then no longer waiting.</summary>
        public static LabNotice[] Take()
        {
            lock (Sync)
            {
                var taken = Pending.ToArray();
                Pending.Clear();
                return taken;
            }
        }

        /// <summary>How many are waiting.</summary>
        public static int Count
        {
            get { lock (Sync) return Pending.Count; }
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

        private readonly PluginLabHost? _host;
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
        private volatile string? _recordProblem;
        private volatile bool _traceCloseThrew;
        private readonly SessionRecord _record;
        private readonly Thread _thread;
        private readonly string _startedOn;
        private readonly BaseIdentity _base;
        private volatile bool _stopping;
        private volatile bool _forTeardown;
        private volatile bool _neverBegan;
        private volatile bool _quiet;
        private volatile string? _startNote;
        private volatile LabStatus _status = new LabStatus("Preparing wheelbase…", ok: null);
        private int _disposed;

        // Guards _ended and _waitedOut together: whether the person was told
        // the test was still finishing, and so has to be told later what it
        // came to, is decided once, by whichever of the two threads is second.
        private readonly object _endLock = new object();
        private bool _ended;
        private bool _waitedOut;
        private readonly ManualResetEventSlim _done = new ManualResetEventSlim();

        /// <param name="host">The host the session belongs to, told what the session could not tell the person itself. Null in tests of the session alone.</param>
        /// <param name="plugin">The plugin whose connection the session borrows.</param>
        /// <param name="wheelbase">That connection.</param>
        /// <param name="info">What the runner hands over: the scenario and its folder.</param>
        /// <param name="identity">The base the session is for, taken once, before anything else was decided about it.</param>
        /// <param name="onAnotherBase">The scenario is not for that base and was let run all the same; the trace says so.</param>
        /// <param name="prepareTrace">Tests: how the session's own trace is prepared.</param>
        public PluginLabSession(PluginLabHost? host, FanatecPlugin plugin, FanatecWheelbase wheelbase, LabSessionInfo info,
            BaseIdentity identity, bool onAnotherBase = false,
            Func<string, IReadOnlyList<KeyValuePair<string, object?>>, TraceSession>? prepareTrace = null)
        {
            _host = host;
            _plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
            _wheelbase = wheelbase ?? throw new ArgumentNullException(nameof(wheelbase));
            _info = info ?? throw new ArgumentNullException(nameof(info));
            // The session is for this base and no other, whatever the plugin's
            // connection finds itself on later.
            _base = identity ?? throw new ArgumentNullException(nameof(identity));
            // The rig's and the display lifecycle's own remarks are a
            // developer's ("sending gate-on (FF 05 02 01)"). The window's log
            // line is left empty for a tester; they go to SimHub's log.
            _log = message => SimHub.Logging.Current.Info("FanaBridge hardware test: " + message);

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
            // own output (OnceQuiet). A developer may have
            // FANABRIDGE_TRACE set: there is one trace per process, so the
            // session is recorded into that one, and the folder says so.
            TraceSession? running = HidTrace.Session;
            if (running == null)
            {
                var own = (prepareTrace ?? ((directory, fields) => HidTrace.Prepare(directory, "lab", fields)))(info.Directory, header);
                if (!own.WaitUntilOpen(TraceOpenTimeout))
                {
                    // Why is the system's own wording, and can hold a path: it is for the log.
                    _log("The file that records the test could not be created: " + (own.FaultReason ?? "it did not open in time"));
                    own.Close(TimeSpan.FromSeconds(1));
                    throw new LabRefusal(
                        "The test's trace file couldn't be created in the results folder. Nothing was sent to your wheelbase. " +
                        "Check your free disk space. Details are in SimHub's log.");
                }
                _trace = _ownTrace = own;
            }
            else
            {
                if (!running.WaitUntilOpen(TraceOpenTimeout))
                {
                    _log("The HID trace that is switched on has no open file: " + (running.FaultReason ?? "it did not open in time"));
                    throw new LabRefusal(
                        "A HID trace is already on (FANABRIDGE_TRACE), but its file isn't open. Nothing was sent to your wheelbase. " +
                        "Details are in SimHub's log.");
                }
                _trace = running;
                _droppedBefore = running.Dropped;
                _trace.Mark("lab.session", header);
                try
                {
                    // The file's name and no more: where it is on this PC is
                    // nobody else's business, and can hold an account name.
                    string? file = _trace.Path == null ? null : Path.GetFileName(_trace.Path);
                    File.WriteAllText(Path.Combine(info.Directory, PluginLabHost.TraceNoteFile),
                        "A HID trace was already recording when this test started (FANABRIDGE_TRACE is set), " +
                        "so this test was written to that trace instead of a separate file in this folder.\r\n\r\n" +
                        "Trace file: " + (file ?? "(in your FANABRIDGE_TRACE folder)") +
                        " (inside the folder set by FANABRIDGE_TRACE).\r\n\r\n" +
                        "This folder alone does not contain the USB traffic — please attach that trace file alongside this zip.\r\n");
                }
                catch (IOException ex) { _log("The note about the trace could not be written: " + ex.Message); }
                catch (UnauthorizedAccessException ex) { _log("The note about the trace could not be written: " + ex.Message); }
            }

            // The transport was built before this trace existed, so the trace
            // has neither its creation marker nor the identity it read at
            // connect. This says what the session started with: the same look
            // at the connection its identity was taken from.
            var snap = identity.StartedOn;
            bool connected = identity.Reachable;
            _startedOn = connected
                ? (snap.ProductName ?? "Fanatec base") + " · " +
                  (snap.WheelDetected ? (snap.WheelCode ?? "unrecognized wheel") + (snap.ModuleCode != null ? " + " + snap.ModuleCode : "") : "no wheel")
                : "not connected";
            _trace.Mark("lab.connection",
                ("connected", connected), ("productId", snap.ProductId), ("product", snap.ProductName),
                ("base", snap.BaseCode), ("wheel", snap.WheelCode), ("module", snap.ModuleCode),
                ("identity", _wheelbase.LastRawReport));

            _record = new SessionRecord(new TraceSessionLog(_trace), info.Scenario);
            Rig = new LabRig(_log);
            _thread = new Thread(Loop) { IsBackground = true, Name = "FanaBridge hardware test" };
        }

        /// <summary>How long <see cref="Dispose"/> waits for the session to finish with the wheelbase.</summary>
        internal int StopTimeoutMs { get; set; } = 3000;

        /// <summary>How long plugin teardown waits for the session to finish with the wheelbase.</summary>
        internal int TeardownTimeoutMs { get; set; } = 3000;

        /// <summary>
        /// How long the session's thread waits for its trace file to close
        /// before it hands the base back and goes on waiting afterwards.
        /// </summary>
        internal int TraceCloseWaitMs { get; set; } = 5000;

        /// <summary>
        /// How long, after that, the folder is held back for a trace file
        /// that is still being written. When it runs out the folder is made
        /// available as it is, and the record is said to be incomplete.
        /// </summary>
        internal int TraceCloseBoundMs { get; set; } = 30000;

        /// <summary>Tests: writes the answers in place of the file system.</summary>
        internal Action<string, string> WriteAnswers { get; set; } = File.WriteAllText;

        public ISessionLog Log => _record;
        public LabRig Rig { get; }
        LabRig? ILabHostSession.Rig => Rig;
        public LabStatus Status => _status;
        public LabNotice? Problem { get; private set; }

        /// <summary>
        /// Completes once the base is the session's: FanaBridge's own output
        /// is stopped and blanked, and the rig has the connection. Fails when
        /// the hand-over did, or the session was ended before it was done;
        /// the loan has then been undone, and nothing of the session's was
        /// sent. The failure is a <see cref="LabRefusal"/>, worded for the
        /// person.
        /// </summary>
        public Task Ready => _ready.Task;

        /// <summary>
        /// True once the session's trace is closed and its answers are
        /// written: the folder is complete, or will not get any more so
        /// (<see cref="RecordProblem"/>).
        /// </summary>
        public bool FilesClosed => _filesClosed;

        /// <summary>
        /// Why the record of this session is not whole, in words for the
        /// person, or null when it is: the trace lost events, stopped being
        /// written or could not be closed, or the answers could not be saved.
        /// Known once <see cref="FilesClosed"/>.
        /// </summary>
        public string? RecordProblem => _recordProblem;

        /// <summary>The session's folder.</summary>
        internal string Directory => _info.Directory;

        /// <summary>When the session was opened, by this PC's clock: what a notice that comes late names the test by.</summary>
        internal DateTime StartedAt { get; } = DateTime.Now;

        /// <summary>
        /// True once the session has finished with the wheelbase: it is back
        /// with the plugin, or the plugin has gone. The session's files can
        /// take a little longer (<see cref="FilesClosed"/>).
        /// </summary>
        public bool Ended
        {
            get { lock (_endLock) return _ended; }
        }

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
            bool attached = false;
            try
            {
                try
                {
                    // Hand-over: FanaBridge's own output is stopped, the
                    // session starts being recorded, the devices are blanked,
                    // and the rig's first report is the next thing on the
                    // wire. If it fails, the plugin has undone it.
                    var handOver = _plugin.LendToHardwareTest(OnceQuiet, StopRecording);
                    lent = true;
                    if (!_stopping)
                    {
                        NoteHandOver(handOver);
                        Rig.Attach(_wheelbase, BaseProblem);
                        attached = true;
                    }
                }
                catch (Exception ex)
                {
                    _neverBegan = true;
                    _status = new LabStatus("The test couldn't start", ok: false);
                    _log("The test could not take the wheelbase: " + ex);
                    _trace.Mark("lab.start-failed", ("error", ex.Message), ("fanabridgeStopped", _quiet));
                    if (lent)
                    {
                        // Lent, and then the rig could not be given the
                        // connection: nothing of the test's was sent, so the
                        // base goes straight back.
                        lent = false;
                        StopRecording();
                        try { _plugin.TakeBackFromHardwareTest(); }
                        catch (Exception undo) { _log("Handing the wheelbase back failed: " + undo.Message); }
                    }
                    _ready.TrySetException(new LabRefusal(StartFailure(ex, _quiet), ex));
                    return;
                }

                if (!attached)
                {
                    // Ended while the base was being handed over: given up
                    // by the person, or the plugin is going away. Nothing of
                    // the test's is sent; the base goes back below.
                    _neverBegan = true;
                    _status = new LabStatus("The test was stopped before it began", ok: false);
                    _trace.Mark("lab.start-cancelled", ("teardown", _forTeardown));
                    _ready.TrySetException(new LabRefusal("The test was stopped before it began. None of its commands were sent to your wheelbase."));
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
                    _log("Leaving the wheelbase tidy failed: " + ex.Message);
                }
                finally
                {
                    _trace.Mark("lab.done", ("teardown", _forTeardown));

                    // The folder is made whole before the base goes back,
                    // when its trace closes in good time. A file that is slow
                    // to close does not keep the wheel from FanaBridge: the
                    // base goes back first, and the folder is finished after.
                    bool traceClosed = StopTrace(_forTeardown ? Math.Min(1000, TraceCloseWaitMs) : TraceCloseWaitMs);
                    if (traceClosed) FinishRecord(traceClosed: true);

                    // Hand-back, after the session's last report. Not when
                    // the plugin is being torn down: its own teardown is
                    // next, and the devices must not start up only to be
                    // stopped again.
                    if (lent && !_forTeardown)
                    {
                        try { _plugin.TakeBackFromHardwareTest(); }
                        catch (Exception ex) { _log("Handing the wheelbase back failed: " + ex.Message); }
                    }
                    _ready.TrySetCanceled();   // never reached the hand-over at all

                    bool toldOnlyThatItWasFinishing;
                    lock (_endLock)
                    {
                        _ended = true;
                        toldOnlyThatItWasFinishing = _waitedOut && !_forTeardown;
                    }
                    _done.Set();

                    // What became of ITM is known only now. Whoever ended the
                    // session in good time has read it off the rig; whoever
                    // gave up waiting was told the test was still finishing,
                    // and is told the rest here.
                    if (toldOnlyThatItWasFinishing && Rig.GateLeftOff)
                    {
                        try
                        {
                            if (_host != null) _host.GateLeftOffLate(this);
                            else HardwareTestNotices.Add(new LabNotice(PluginLabHost.GateLeftOffTitle, PluginLabHost.GateLeftOffLateFor(StartedAt)));
                        }
                        catch (Exception ex) { _log("Saying that ITM was left off failed: " + ex.Message); }
                    }

                    if (!traceClosed)
                    {
                        bool closedLater = false;
                        try { closedLater = _ownTrace!.Close(TimeSpan.FromMilliseconds(TraceCloseBoundMs)); }
                        catch (Exception ex)
                        {
                            _traceCloseThrew = true;
                            _log("Closing the trace failed: " + ex.Message);
                        }
                        FinishRecord(closedLater);
                    }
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
            var match = _base.Compare(_wheelbase);
            bool connected = reachable && match == BaseMatch.Same;
            if (wasConnected && !connected)
                Rig.ConnectionLost();
            _status = Describe(reachable, match);
            Rig.Tick(connected);
            return connected;
        }

        // The line at the top right of the window, in a tester's words: no
        // connection errors written for a log, and names in place of codes.
        private LabStatus Describe(bool reachable, BaseMatch match)
        {
            var snap = _wheelbase.Snapshot;
            if (!reachable || !snap.Connected || match == BaseMatch.NotConnected)
                return new LabStatus("Wheelbase not connected", ok: false);
            if (match == BaseMatch.Different)
                return new LabStatus("Different wheelbase connected — reconnect the original", ok: false);
            if (match == BaseMatch.NotYetIdentified)
                return new LabStatus("Identifying wheelbase…", ok: false);

            string wheel = !snap.IdentityStable ? "checking steering wheel…"
                : !snap.WheelDetected ? "no steering wheel"
                : (snap.AttachmentFriendlyName ?? snap.WheelCode ?? "unrecognized steering wheel") +
                  (snap.ModuleCode != null ? " + " + (snap.ModuleFriendlyName ?? snap.ModuleCode) : "");
            return new LabStatus((snap.BaseFriendlyName ?? snap.ProductName ?? "Wheelbase") + " · " + wheel, ok: true);
        }

        /// <summary>Whether the plugin's connection is on the base this session started on.</summary>
        internal bool OnTheBaseItStartedOn() => _base.IsStill(_wheelbase);

        // The rig's question before every send: null while the connection is
        // on the session's base, and otherwise why it cannot be sent to. A
        // step that fails for it carries the answer it was given.
        private StepFailureKind? BaseProblem()
        {
            switch (_base.Compare(_wheelbase))
            {
                case BaseMatch.Same: return null;
                case BaseMatch.Different: return StepFailureKind.AnotherBase;
                case BaseMatch.NotYetIdentified: return StepFailureKind.BaseNotIdentified;
                default: return StepFailureKind.BaseNotConnected;
            }
        }

        // Called by the hand-over once nothing of FanaBridge's own can reach
        // the base, and before anything is sent to it: FanaBridge's blank,
        // and then the session's own reports.
        //
        // First the base is confirmed to be the one the session's identity
        // was taken from, when one was connected then. If it is not, the
        // start is refused here, with nothing sent to it. Every later send
        // is checked too; this is what keeps a test from being shown as
        // started on a base it will not send to.
        //
        // Then the session's trace starts recording what the connection
        // carries. Not earlier, or the last frame FanaBridge drew from a game
        // could be in a file the person sends on.
        private void OnceQuiet()
        {
            if (_base.Reachable)
            {
                switch (_base.Compare(_wheelbase))
                {
                    case BaseMatch.Same:
                        break;
                    case BaseMatch.NotConnected:
                        throw new LabRefusal("The wheelbase disconnected while the test was starting.");
                    case BaseMatch.NotYetIdentified:
                        throw new LabRefusal("The wheelbase reconnected while the test was starting and hasn't reported its model yet.");
                    default:
                        throw new LabRefusal("The connected wheelbase isn't the one that was connected when you pressed Start.");
                }
            }
            if (_ownTrace != null)
                HidTrace.Attach(_ownTrace);
            _quiet = true;
        }

        // A hand-over that failed, for the person: what happened, and how
        // things stand. The exception's own text is for the log and the trace.
        private static string StartFailure(Exception ex, bool fanabridgeHadStopped)
        {
            string what = ex is LabRefusal ? ex.Message
                : ex is TimeoutException ? "FanaBridge was still sending to your wheel and didn't finish in time."
                : "Something went wrong while preparing your wheelbase for the test. Details are in SimHub's log.";
            return what + (fanabridgeHadStopped
                ? " FanaBridge had already paused its wheel output for the test and has now resumed it."
                : " Nothing was sent to your wheelbase for the test, and FanaBridge is running as before.");
        }

        // What the hand-over came to goes into the trace, and into the
        // record when FanaBridge's own blank did not all arrive: a test that
        // may have started with something still showing did not start clean,
        // and whoever reads its answers has to know.
        private void NoteHandOver(FanatecPlugin.HandOver handOver)
        {
            _trace.Mark("lab.lent",
                ("blanked", handOver.Blanked), ("blankReports", handOver.BlankReports),
                ("blankNotDelivered", handOver.BlankReportsNotDelivered), ("blankErrors", handOver.BlankErrors));
            if (handOver.Clean) return;
            _startNote = "not clean: FanaBridge's own blank before the test did not all reach the wheelbase (" +
                         handOver.BlankReportsNotDelivered + " of " + handOver.BlankReports + " reports not delivered" +
                         (handOver.BlankErrors > 0 ? ", " + handOver.BlankErrors + " errors" : "") +
                         "), so something FanaBridge was showing may still have been showing";
            _log("The hand-over's blank was not fully delivered: " + _startNote + ".");
        }

        // Stops the session's own trace recording what the connection
        // carries, at once and without waiting for its file. For a hand-over
        // that failed: FanaBridge's output is about to be let go again, and
        // none of it belongs in the session's file. StopTrace finishes the file.
        private void StopRecording()
        {
            if (_ownTrace != null && ReferenceEquals(HidTrace.Session, _ownTrace))
                HidTrace.Stop(TimeSpan.Zero);
        }

        // Stops the trace this session started, so its file gets its footer,
        // and waits for the file to be closed. False when it was still being
        // written at the end of the wait.
        private bool StopTrace(int waitMs)
        {
            if (_ownTrace == null) return true;
            try
            {
                var wait = TimeSpan.FromMilliseconds(waitMs);
                return ReferenceEquals(HidTrace.Session, _ownTrace) ? HidTrace.Stop(wait) : _ownTrace.Close(wait);
            }
            catch (Exception ex)
            {
                _traceCloseThrew = true;
                _log("Closing the trace failed: " + ex.Message);
                return true;
            }
        }

        /// <summary>
        /// Makes the folder as complete as it will get: saves the answers as
        /// text, and says in <see cref="RecordProblem"/> when the trace is
        /// not all there or the answers could not be saved. Only after this
        /// is the folder offered as a zip (<see cref="FilesClosed"/>).
        /// </summary>
        private void FinishRecord(bool traceClosed)
        {
            string? trace = null;
            try
            {
                if (_ownTrace != null)
                {
                    if (_traceCloseThrew)
                        trace = "the trace file couldn't be closed";
                    else if (!traceClosed)
                        trace = "the trace file was still being written when the results became ready, so it may be cut short";
                    else if (_ownTrace.Faulted)
                        trace = "the trace file couldn't be completely written";
                    else if (_ownTrace.Dropped > 0)
                        trace = _ownTrace.Dropped + " trace entries were dropped because events arrived faster than they could be written";
                }
                else if (_trace.Faulted)
                    trace = "the existing HID trace stopped writing";
                else if (_trace.Dropped > _droppedBefore)
                    trace = (_trace.Dropped - _droppedBefore) + " trace entries were dropped because events arrived faster than they could be written";
            }
            catch (Exception ex)
            {
                trace = "the trace file couldn't be verified";
                _log("Checking the trace failed: " + ex.Message);
            }

            string? answers = null;
            try
            {
                // A test that never started has no steps or answers to save.
                if (!_neverBegan)
                {
                    var about = new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>("FanaBridge", BuildIdentity.Full),
                        new KeyValuePair<string, string>("Wheelbase", _startedOn),
                    };
                    if (_startNote != null)
                        about.Add(new KeyValuePair<string, string>("Start", _startNote));
                    if (trace != null)
                        about.Add(new KeyValuePair<string, string>("Record", "incomplete: " + trace));
                    WriteAnswers(Path.Combine(_info.Directory, PluginLabHost.AnswersFile), _record.ToText(about));
                }
            }
            catch (Exception ex)
            {
                // Without them the folder does not say what the person saw.
                answers = "your answers couldn't be saved to " + PluginLabHost.AnswersFile;
                _log("Saving the answers failed: " + ex.Message);
            }

            string? problem = trace != null && answers != null ? trace + ", and " + answers : trace ?? answers;
            if (problem != null) _log("The record of the test is incomplete: " + problem + ".");
            _recordProblem = problem;
            _filesClosed = true;
        }

        // ── Ending, from another thread ──────────────────────────────────

        private bool Unstarted => (_thread.ThreadState & ThreadState.Unstarted) != 0;

        // Waits for the session to finish with the wheelbase. Not for its
        // thread: that can go on closing a slow file afterwards.
        private bool WaitUntilEnded(int timeoutMs) => Unstarted || _done.Wait(timeoutMs);

        /// <summary>
        /// Ends the session from the thread that closes it (the UI's). The rig
        /// thread finishes the tick it is in, runs the exit rules, closes the
        /// files and hands the base back. This waits for that, but not for
        /// ever: when the wait runs out <see cref="Problem"/> says the test
        /// is still finishing, FanaBridge's output stays paused until the rig
        /// thread is done, and what became of ITM is told when it is known
        /// (<see cref="PluginLabHost.GateLeftOffLate"/>).
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Rig.CloseToWork();
            _stopping = true;
            if (Unstarted) return;
            WaitUntilEnded(StopTimeoutMs);
            bool ended;
            lock (_endLock)
            {
                ended = _ended;
                if (!ended) _waitedOut = true;
            }
            if (_forTeardown) return;
            if (!ended)
            {
                Problem = new LabNotice("The test is still finishing", PluginLabHost.StillFinishing);
                _log("The test has not finished with the wheelbase yet; it leaves it tidy when it has.");
            }
            else if (Rig.GateLeftOff)
            {
                Problem = new LabNotice(PluginLabHost.GateLeftOffTitle, PluginLabHost.GateLeftOff);
            }
        }

        /// <summary>
        /// Says the plugin is going away, before anything else is done about
        /// it: from here the session does not hand the base back, whoever
        /// ends it. Does not wait.
        /// </summary>
        internal void MarkForTeardown()
        {
            lock (_endLock)
            {
                if (!_ended) _forTeardown = true;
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
        /// When that cannot be done (the base cannot be reached, or a report
        /// of the test's is still being written and nothing can be sent
        /// behind it), the log says so and the person is told the next time
        /// FanaBridge's settings page is open.
        /// </summary>
        /// <returns>False when the rig thread was still in a step when the wait ended.</returns>
        public bool EndForTeardown()
        {
            // A session that was over before teardown began has said what it
            // had to say, to the person, and FanaBridge has had the base back
            // since. What ITM is set to now is no longer this session's to
            // change. One that ended after teardown began (the window can
            // get to closing it first) has said nothing and handed nothing
            // back, since teardown owns it: it is settled here like any other.
            if (Ended && !_forTeardown) return true;

            _forTeardown = true;
            Rig.CloseToWork();
            _stopping = true;
            bool stopped = WaitUntilEnded(TeardownTimeoutMs);
            if (!stopped)
                SimHub.Logging.Current.Warn(
                    "FanaBridge: a hardware test had not finished with the wheelbase when FanaBridge shut down. What the test lit may be left on.");

            switch (Rig.SealAndSettleGate())
            {
                case GateSettlement.TurnedBackOn:
                    SimHub.Logging.Current.Info(
                        "FanaBridge: the hardware test had left ITM switched off; it was switched back on before the connection was closed.");
                    break;
                case GateSettlement.LeftOff:
                    SimHub.Logging.Current.Warn(
                        "FanaBridge: the hardware test had left ITM switched off, and the wheelbase it was switched off on could not be reached to switch it back on. " +
                        "It stays off until FanaBridge next drives an ITM display on that base, or the ITM switch in the Fanatec app is used.");
                    HardwareTestNotices.Add(new LabNotice(PluginLabHost.GateLeftOffTitle, PluginLabHost.GateLeftOffAtShutdown));
                    break;
                case GateSettlement.WriteStuck:
                    if (Rig.GateLeftOff)
                    {
                        SimHub.Logging.Current.Warn(
                            "FanaBridge: a report of the hardware test's was still being written when FanaBridge shut down, and the test had switched ITM off or was switching it off. " +
                            "Nothing can be sent behind that report, so ITM was not switched back on. " +
                            "It stays off until FanaBridge next drives an ITM display on that base, or the ITM switch in the Fanatec app is used.");
                        HardwareTestNotices.Add(new LabNotice(PluginLabHost.GateLeftOffTitle, PluginLabHost.GateLeftOffAtShutdown));
                    }
                    else
                    {
                        SimHub.Logging.Current.Warn(
                            "FanaBridge: a report of the hardware test's was still being written when FanaBridge shut down. The test had not switched ITM off.");
                    }
                    break;
            }
            return stopped;
        }
    }
}
