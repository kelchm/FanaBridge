using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FanaBridge.ControlMapper;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Core.Display.Session;
using FanaBridge.Core.Leds;
using FanaBridge.Core.Transport;
using FanaBridge.Core.Tuning;
using FanaBridge.Devices;
using FanaBridge.Diagnostics;
using FanaBridge.HardwareTest;
using FanaBridge.Logging;
using FanaBridge.Settings;
using FanaBridge.UI.Settings;
using FanaBridge.Updater;
using FanaBridge.Updates;
using GameReaderCommon;
using SimHub.Plugins;

namespace FanaBridge
{
    [PluginDescription("Fanatec wheel LED and display control via HID")]
    [PluginAuthor("kelchm")]
    [PluginName("FanaBridge")]
    public class FanatecPlugin : IPlugin, IDataPlugin, IWPFSettingsV2, IReusable
    {
        /// <summary>
        /// Fired whenever <see cref="Instance"/> changes (plugin init or finalize).
        /// May fire from any thread.
        /// </summary>
        internal static event Action InstanceChanged;

        internal static void NotifyInstanceChanged()
        {
            try { InstanceChanged?.Invoke(); }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("FanaBridge: InstanceChanged handler failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Singleton reference so DeviceInstance wrappers can access the shared
        /// hardware without owning their own HID connections.
        /// Set during Init(), cleared during FinalizePlugin().
        /// </summary>
        public static FanatecPlugin Instance
        {
            get => _instance;
            private set
            {
                var previous = _instance;
                _instance = value;
                if (!ReferenceEquals(previous, value))
                    NotifyInstanceChanged();
            }
        }
        private static volatile FanatecPlugin _instance;

        public FanatecPluginSettings Settings { get; set; }

        /// <summary>
        /// True once the hardware core (wheelbase, encoders, connection monitor)
        /// has been built. SimHub restarts its plugin manager IN-PROCESS on every
        /// game change; because this plugin implements <see cref="IReusable"/>,
        /// SimHub adopts this same instance into the new manager and calls
        /// <see cref="Init"/> again. The core must be built exactly once and
        /// survive those restarts — SimHub's DevicesPlugin keeps our
        /// DeviceInstances alive across them, and they drive output through this
        /// instance's encoders (issue #37). Per-manager registrations
        /// (AttachDelegate/AddEvent/AddAction) still re-run on every Init.
        /// </summary>
        private bool _coreInitialized;

        private volatile FanatecWheelbase _wheelbase;
        // What FanaBridge's own output is sent through: the wheelbase's
        // transport, behind a pause a hardware test closes while it has the base.
        private PausableTransport _output;
        private ConnectionMonitor _connectionMonitor;
        private FanatecTuningController _tuning;
        private ForceFeedbackControls _forceFeedback;
        private LedEncoder _leds;
        private LegacyLedEncoder _legacyLeds;
        private DisplayEncoder _display;
        private ItmSession _itmSession;

        /// <summary>
        /// Experimental Control Mapper integration. Owns the bridge (created lazily
        /// the first time the feature is enabled), reconciled to
        /// <see cref="FanatecPluginSettings.EnableControlMapperIntegration"/> each
        /// frame in <see cref="DataUpdate"/> and retired in <see cref="FinalizePlugin"/>.
        /// </summary>
        private readonly ControlMapperIntegration _controlMapper = new ControlMapperIntegration();

        /// <summary>Frame counter that throttles the Control Mapper reconcile (see <see cref="UpdateControlMapperIntegration"/>).</summary>
        private int _cmReconcileTick;

        // Live registry of this plugin's DeviceInstances (each adds itself lazily,
        // removes itself on End) so the Control Mapper integration can read the
        // connected wheel's SimHub device name — the user's rename if set, else the
        // short name — and label the mapped controller consistently with the Devices view.
        private readonly object _deviceInstancesLock = new object();
        private readonly List<FanatecWheelDeviceInstance> _deviceInstances =
            new List<FanatecWheelDeviceInstance>();

        /// <summary>Fired when connection status or wheel identity changes. May fire from any thread.</summary>
        public event Action StateChanged;

        /// <summary>
        /// Fired on every self-updater phase change. Deliberately separate from
        /// <see cref="StateChanged"/>, which drives the device-chain refresh in
        /// the settings UI. May fire from any thread.
        /// </summary>
        public event Action UpdateStateChanged;

        /// <summary>
        /// Self-updater state machine. Like the hardware core it is built once
        /// per SimHub process and survives in-process plugin manager restarts,
        /// so a check result (and its banner) persists across game changes.
        /// Null when the updater couldn't start (unknown assembly location).
        /// </summary>
        public UpdateService Updates => _updateService;

        /// <summary>
        /// True once the settings UI has offered the post-update restart prompt.
        /// Held here (not on the control) because SimHub creates a fresh
        /// SettingsControl per page open while the updater — and its
        /// ReadyToRestart state — lives for the whole process.
        /// </summary>
        public bool UpdateRestartPromptShown { get; set; }

        /// <summary>
        /// Manual "check for updates" entry point. Routes through the
        /// updater-lifetime cancellation token so FinalizePlugin can stop it.
        /// </summary>
        public Task CheckForUpdatesAsync()
            => _updateService?.CheckAsync(_updaterCts?.Token ?? CancellationToken.None)
               ?? Task.CompletedTask;

        /// <summary>
        /// One-click update entry point (download + verify + swap). Cancellable
        /// via the updater-lifetime token up to the commit point only; the swap
        /// itself always runs to completion.
        /// </summary>
        public Task ApplyUpdateAsync()
            => _updateService?.DownloadAndApplyAsync(_updaterCts?.Token ?? CancellationToken.None)
               ?? Task.CompletedTask;

        private UpdateService _updateService;
        private CancellationTokenSource _updaterCts;
        private bool _updaterInitialized;
        private System.Timers.Timer _updateRecheckTimer;

        /// <summary>
        /// When true, device instances skip all LED and display output so the
        /// profile wizard can send probe signals without being overwritten by
        /// SimHub's frame-by-frame updates.  Set by the wizard dialog (UI
        /// thread), read by the device data loop — hence volatile.
        /// </summary>
        public bool WizardActive
        {
            get { return _wizardActive; }
            set { _wizardActive = value; }
        }
        private volatile bool _wizardActive;

        /// <summary>
        /// When true, device instances skip driving the legacy 7-segment display
        /// so the settings page's display test owns it (LEDs and the col03 ITM
        /// display are unaffected). Set by the settings page (UI thread) on any
        /// test send, released on Clear / Stop / page unload; read by the device
        /// data loop — hence volatile.
        /// </summary>
        public bool DisplayTestActive
        {
            get { return _displayTestActive; }
            set { _displayTestActive = value; }
        }
        private volatile bool _displayTestActive;

        /// <summary>
        /// True while the base is lent to a hardware test (see
        /// docs/hardware-testing.md): from just before FanaBridge's devices are
        /// stopped for it until the test's last report has been sent. While it
        /// is set, nothing of FanaBridge's own may send to the base. Device
        /// instances, the ITM page actions and the settings UI check it, and
        /// <see cref="PausableTransport"/> refuses whatever does not. Set and
        /// cleared by the hand-over and hand-back below, on the test's own
        /// thread; read from every thread, hence volatile.
        /// </summary>
        public bool HardwareTestActive => _hardwareTestActive;
        private volatile bool _hardwareTestActive;

        /// <summary>What a hand-over to a hardware test came to (<see cref="LendToHardwareTest"/>).</summary>
        internal sealed class HandOver
        {
            /// <summary>False when no base was connected, so there was nothing to blank.</summary>
            public bool Blanked { get; internal set; }

            /// <summary>How many reports the blank sent.</summary>
            public int BlankReports { get; internal set; }

            /// <summary>How many of them the connection did not take.</summary>
            public int BlankReportsNotDelivered { get; internal set; }

            /// <summary>How many devices threw while they were being blanked.</summary>
            public int BlankErrors { get; internal set; }

            /// <summary>True when the blank was sent and all of it arrived, or there was nothing to blank.</summary>
            public bool Clean => BlankReportsNotDelivered == 0 && BlankErrors == 0;
        }

        /// <summary>
        /// How long a hand-over waits, in all, for a device frame or a send
        /// of FanaBridge's own that is in progress to finish. When it runs
        /// out the hand-over fails and is undone: a frame or a batch that
        /// will not end must not hold a test's start for ever.
        /// </summary>
        internal int HandOverWaitMs { get; set; } = 5000;

        /// <summary>Test hook: runs on the hand-over's thread once the base is marked as lent, before anything else.</summary>
        internal Action HandOverBegunForTest { get; set; }

        // Orders the end of a loan against a device handing over a debt
        // (TakeItmRestoreDebt), so a debt is either taken while the base is
        // lent and paid at hand-back, or refused. Never held while a device's
        // output gate is being waited for.
        private readonly object _loanLock = new object();

        // ITM gate-ons that devices owed and could not send because the base
        // was lent. Under _loanLock.
        private readonly List<ItmRestoreDebt> _itmRestoreDebts = new List<ItmRestoreDebt>();

        // One removed device's gate-on: the base it is owed to, and the
        // device's two ways into its debt. The debt itself is recorded for the
        // device's display in the connection's ITM session, which is also
        // where it is paid.
        private sealed class ItmRestoreDebt
        {
            public BaseIdentity Base;
            public Func<bool> StillOwed;
            public Func<bool> Pay;
        }

        private enum DebtStanding
        {
            /// <summary>The base and wheel it is owed to are connected: send it.</summary>
            Due,

            /// <summary>That base is away, or what is connected has not yet said what it is: keep it, send nothing.</summary>
            Waiting,

            /// <summary>No longer owed, or owed to a base or wheel that another has replaced: drop it.</summary>
            Void,
        }

        // The wheel keeps the ITM switch, so a gate-on sent to the wrong base
        // would change that base's own setting for good.
        private static DebtStanding StandingOf(ItmRestoreDebt debt, FanatecWheelbase wheelbase)
        {
            if (wheelbase == null) return DebtStanding.Waiting;
            switch (debt.Base.Compare(wheelbase))
            {
                case BaseMatch.Different:
                    return DebtStanding.Void;
                case BaseMatch.Same:
                    // Just reconnected: the wheel on it has not been read yet.
                    var snap = wheelbase.Snapshot;
                    if (!snap.HasIdentity || !snap.IdentityStable) return DebtStanding.Waiting;
                    return debt.StillOwed() ? DebtStanding.Due : DebtStanding.Void;
                default:
                    return DebtStanding.Waiting;
            }
        }

        /// <summary>
        /// For a device that owes ITM its gate-on and may not send it because
        /// a hardware test has the base: SimHub removed the device during the
        /// test, or while the base was being handed over. The plugin takes
        /// the debt and pays it: in the hand-over's blank when that is still
        /// to come, otherwise when the base is handed back, before any of
        /// FanaBridge's own output resumes, and at teardown. A hand-over that
        /// gave up before it had paused the output pays nothing: the debt is
        /// kept for the next of those.
        ///
        /// The gate-on stays recorded where the device's display recorded
        /// it, in the connection's ITM session, and is sent through the
        /// session for that display. So it is sent once: whoever sends it
        /// first, the device or the plugin, the session no longer has it as
        /// owed afterwards.
        /// </summary>
        /// <param name="owedTo">
        /// The base the device switched ITM off on. The gate-on goes to that
        /// base or to none: it waits while that base is away, and is dropped
        /// when another one is connected in its place.
        /// </param>
        /// <param name="stillOwed">
        /// The device's own check, made again when the debt is paid: false
        /// when its display is no longer owed a gate-on, or when the wheel
        /// whose ITM it switched off is no longer the one fitted. The gate-on
        /// is then not sent.
        /// </param>
        /// <param name="pay">
        /// Sends the gate-on for the device's display, through the session,
        /// and returns whether it was taken.
        /// </param>
        /// <returns>
        /// False when the base is not lent (any more): the debt was not
        /// taken, and the device sends its gate-on itself, as it would
        /// outside a test.
        /// </returns>
        internal bool TakeItmRestoreDebt(BaseIdentity owedTo, Func<bool> stillOwed, Func<bool> pay)
        {
            if (owedTo == null) throw new ArgumentNullException(nameof(owedTo));
            if (stillOwed == null) throw new ArgumentNullException(nameof(stillOwed));
            if (pay == null) throw new ArgumentNullException(nameof(pay));
            lock (_loanLock)
            {
                if (!_hardwareTestActive) return false;
                _itmRestoreDebts.Add(new ItmRestoreDebt { Base = owedTo, StillOwed = stillOwed, Pay = pay });
                return true;
            }
        }

        // Sends each gate-on a device handed over, if it is still owed. The
        // caller makes sure the send can pass: the output is not paused, or
        // this thread is let through the pause. A gate-on that is not
        // delivered stays owed.
        private void PayItmRestoreDebts()
        {
            ItmRestoreDebt[] debts;
            lock (_loanLock)
            {
                if (_itmRestoreDebts.Count == 0) return;
                debts = _itmRestoreDebts.ToArray();
            }

            var wheelbase = _wheelbase;
            foreach (var debt in debts)
            {
                var standing = DebtStanding.Void;
                try { standing = StandingOf(debt, wheelbase); }
                catch (Exception ex)
                {
                    SimHub.Logging.Current.Warn("FanaBridge: checking an ITM gate-on a removed device left: " + ex.Message);
                }
                if (standing == DebtStanding.Waiting) continue;

                bool settled = standing == DebtStanding.Void;
                if (!settled)
                {
                    try { settled = debt.Pay(); }
                    catch (Exception ex)
                    {
                        SimHub.Logging.Current.Warn("FanaBridge: switching ITM back on for a removed device: " + ex.Message);
                    }
                    SimHub.Logging.Current.Info(settled
                        ? "FanaBridge: a device removed while a hardware test had the wheel base owed ITM its gate-on; it has been sent."
                        : "FanaBridge: a device removed while a hardware test had the wheel base owed ITM its gate-on, and it could not be sent yet.");
                }
                if (!settled) continue;
                lock (_loanLock) _itmRestoreDebts.Remove(debt);
            }
        }

        /// <summary>
        /// Hands the base to a hardware test. Returns once nothing of
        /// FanaBridge's is being sent or can be, with its devices left the way
        /// they are when the plugin shuts down: outputs blanked, ITM let go
        /// with any gate-on that is owed. The caller's first report is the
        /// next thing on the wire. The connection itself stays the plugin's,
        /// serviced on its update thread as always.
        ///
        /// ITM is let go through the connection's ITM session, which sends
        /// through the pause like everything else of FanaBridge's: each
        /// device's stop sends the gate-on its display is owed and takes the
        /// display off the session, the session then stands down whatever
        /// display is still on it, and the replies waiting are discarded.
        /// From here until the base is back no display of FanaBridge's sends
        /// an ITM command or reads an ITM reply: the test is the only reader.
        ///
        /// The order is what makes the blank the last thing of FanaBridge's on
        /// the wire. Everything that could still send is stopped first (frames
        /// by the flag and their output gates, everything else by the pause),
        /// and only then are the devices blanked, by this thread, which the
        /// pause lets through for that and nothing else.
        ///
        /// The waits for a frame or a send in progress are bounded
        /// (<see cref="HandOverWaitMs"/>). If any of it fails the loan is
        /// undone before the exception leaves: FanaBridge is never left
        /// paused by a hand-over that did not happen.
        /// </summary>
        /// <param name="onceQuiet">
        /// Called once nothing of FanaBridge's own can reach the base any
        /// more, and before the devices are blanked: where a test starts
        /// recording, so its record can hold the blank but no frame that was
        /// drawn from a game, and where it can still refuse the base without
        /// anything having been sent.
        /// </param>
        /// <param name="onFailure">
        /// Called when the hand-over fails, before FanaBridge's output is let
        /// go again: where a test stops recording, for the same reason.
        /// </param>
        /// <returns>What the blank came to.</returns>
        /// <exception cref="TimeoutException">A frame or a send of FanaBridge's own did not finish in time.</exception>
        internal HandOver LendToHardwareTest(Action onceQuiet = null, Action onFailure = null)
        {
            var result = new HandOver();
            // Whether the hand-over got as far as stopping FanaBridge's own
            // displays. Until then nothing of theirs has changed, and a
            // hand-over that fails leaves them going as they were.
            bool displaysLetGo = false;
            // Whether it gave up waiting to get into the ITM session.
            bool itmSessionBusy = false;
            // First, so a device frame that has not yet started does nothing.
            lock (_loanLock) _hardwareTestActive = true;
            try
            {
                HandOverBegunForTest?.Invoke();
                var waited = System.Diagnostics.Stopwatch.StartNew();
                int Left() => (int)Math.Max(0, HandOverWaitMs - waited.ElapsedMilliseconds);

                var devices = DeviceInstancesSnapshot();

                // A frame already drawing, or already stopping its device
                // because its wheel went, finishes what it is sending. Each
                // checks the flag under its output gate, so none starts again.
                foreach (var device in devices)
                {
                    if (!device.WaitForFrameInFlight(Left()))
                        throw new TimeoutException("A device was still sending a frame to the wheel base.");
                }

                // Whatever else is still on its way (an LED write on a pool
                // thread, a display test tick, a tuning read) finishes or is
                // refused here, and everything after it is refused.
                if (_output != null && !_output.Pause(Left()))
                    throw new TimeoutException("Something of FanaBridge's own was still being sent to the wheel base.");

                onceQuiet?.Invoke();

                // Blanked last, through the pause, by this thread alone: no
                // write that was in flight when the base was lent can land
                // after its device was blanked.
                displaysLetGo = true;
                using (var pass = _output?.LetThisThreadThroughCounting())
                {
                    if (_wheelbase?.IsConnected == true)
                    {
                        result.Blanked = true;
                        result.BlankErrors = BlankOwnOutput(devices);
                        // A device SimHub removed since the base was marked
                        // as lent could not send the ITM gate-on it owed, and
                        // is not among the ones just blanked.
                        PayItmRestoreDebts();
                    }
                    if (pass != null)
                    {
                        result.BlankReports = pass.Sent;
                        result.BlankReportsNotDelivered = pass.NotDelivered;
                    }
                }

                // A display test left showing was blanked with the rest, so it is
                // over: afterwards the display is the device's to draw again.
                _displayTestActive = false;

                // Each device's stop took its display off the ITM session.
                // One that is still on it (its device's stop threw part-way,
                // or it was never this plugin's to blank) is stopped here, so
                // no display holds a queue, a window or an expectation while
                // the test has the base.
                //
                // Bounded like the waits above. A device SimHub removed a
                // moment ago is no longer among the ones waited for, and a
                // frame of its that is still in the session would otherwise
                // hold the hand-over up for as long as it stays there.
                var itm = _wheelbase?.ItmSession;
                if (itm != null && !itm.StandDown(Left()))
                {
                    itmSessionBusy = true;
                    throw new TimeoutException("A device was still at work on its ITM display.");
                }

                // ITM replies the base sent before now answer FanaBridge's ITM
                // traffic, not the test's. They wait in the transport's queue,
                // which is the test's to read from here on.
                itm?.DiscardReplies();
            }
            catch
            {
                try { onFailure?.Invoke(); }
                catch (Exception ex)
                {
                    SimHub.Logging.Current.Warn("FanaBridge: undoing a hardware test's hand-over: " + ex.Message);
                }
                UndoLoan(discardItmReplies: displaysLetGo, payItmDebts: !itmSessionBusy);
                throw;
            }
            NotifyStateChanged();
            return result;
        }

        /// <summary>
        /// Takes the base back after a hardware test's last report. Each
        /// device starts again on its next frame as it does after a
        /// reconnect: LEDs repainted in full, the display redrawn, ITM brought
        /// up from cold.
        /// </summary>
        internal void TakeBackFromHardwareTest()
        {
            // Every display starts from cold: none carries a queued command, a
            // settle window, an expectation or the time of a page set from
            // before the test. The hand-over already left them so, and
            // nothing of FanaBridge's has run since; this is said again here
            // because it is here that it has to be true. A gate-on a display
            // is still owed is kept.
            //
            // Bounded, so that nothing in the session can keep FanaBridge
            // paused for good. The hand-over stood the displays down and
            // nothing has driven one since, so a wait that runs out leaves
            // only the gate-ons of removed devices unpaid: they are sent
            // through the session, and are kept for later.
            bool stoodDown = true;
            try
            {
                var itm = _wheelbase?.ItmSession;
                stoodDown = itm == null || itm.StandDown(HandOverWaitMs);
                if (!stoodDown)
                    SimHub.Logging.Current.Warn("FanaBridge: a device was still at work on its ITM display when the wheel base came back from a hardware test.");
            }
            catch (Exception ex)
            {
                stoodDown = false;
                SimHub.Logging.Current.Warn("FanaBridge: standing the ITM displays down at hand-back: " + ex.Message);
            }
            UndoLoan(discardItmReplies: true, payItmDebts: stoodDown);
            NotifyStateChanged();
        }

        // The hand-back, and what a failed hand-over falls back to. No step
        // of it may stop the ones after it: the pause has to be lifted and
        // the flag cleared whatever else goes wrong.
        private void UndoLoan(bool discardItmReplies, bool payItmDebts = true)
        {
            try
            {
                // Replies to the test's ITM traffic are not for FanaBridge's
                // displays, and nor are replies to a display the hand-over
                // stopped. A hand-over that failed before it stopped any
                // display keeps them: they answer displays that are still
                // waiting, and one that lost its answer would go through a
                // recovery for nothing. Emptying the queue does not enter the
                // ITM session, so it cannot wait behind a frame the hand-over
                // gave up on.
                if (discardItmReplies)
                {
                    try { _wheelbase?.ItmSession.DiscardReplies(); }
                    catch { /* a stream that is closing has nothing left to drop */ }
                }

                // What the encoders remember sending is no longer what the wheel shows.
                _leds?.ForceDirty();
                _legacyLeds?.ForceDirty();
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("FanaBridge: taking the wheel base back from a hardware test: " + ex.Message);
            }
            finally
            {
                // The end of the loan and the last of the debts are one step
                // as far as a device being removed is concerned: it either
                // hands its gate-on over in time to be paid here, ahead of
                // anything FanaBridge sends of its own, or finds the base no
                // longer lent and sends it itself.
                //
                // Not when the output was never paused: the hand-over gave
                // up on a frame or a send that would not end, and a gate-on
                // sent now would wait behind the same one, with the base
                // still marked as lent and the failed start not yet
                // reported. The loan is undone first. The gate-on stays
                // owed, and is sent at the next hand-over, hand-back or
                // teardown. Nor when the ITM session could not be entered in
                // time (payItmDebts is false): a gate-on is sent through the
                // session, and would wait there in the same way.
                lock (_loanLock)
                {
                    try
                    {
                        if (payItmDebts && (_output == null || _output.IsPaused))
                            PayItmRestoreDebtsThroughThePause();
                        else if (_itmRestoreDebts.Count > 0)
                            SimHub.Logging.Current.Info(payItmDebts
                                ? "FanaBridge: a device removed while a hardware test was starting owed ITM its gate-on. The test did not start, and the gate-on is sent later."
                                : "FanaBridge: a removed device owes ITM its gate-on, and the ITM displays were busy. The gate-on is sent later.");
                    }
                    catch (Exception ex)
                    {
                        SimHub.Logging.Current.Warn("FanaBridge: paying an ITM gate-on at hand-back: " + ex.Message);
                    }
                    finally
                    {
                        try { _output?.Resume(); }
                        finally { _hardwareTestActive = false; }
                    }
                }
            }
        }

        // The debts, paid while FanaBridge's output is still paused: this
        // thread is let through for it, unless it already is.
        private void PayItmRestoreDebtsThroughThePause()
        {
            lock (_loanLock)
            {
                if (_itmRestoreDebts.Count == 0) return;
            }
            if (_output == null || !_output.IsPaused)
            {
                PayItmRestoreDebts();
                return;
            }
            using (_output.LetThisThreadThrough())
                PayItmRestoreDebts();
        }

        // A subscriber that throws must not undo a hand-over or a hand-back
        // that has already happened.
        private void NotifyStateChanged()
        {
            try { StateChanged?.Invoke(); }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("FanaBridge: a StateChanged handler failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Whether the base can be reached right now: the connection monitor's
        /// word, and the transport's own health. For a hardware test's rig
        /// thread, which borrows the connection and never services it.
        /// </summary>
        internal bool BaseReachable
        {
            get
            {
                var wheelbase = _wheelbase;
                if (wheelbase == null || !wheelbase.IsConnected) return false;
                // A core installed by a test has no monitor: the transport's word stands.
                return _connectionMonitor == null || _connectionMonitor.IsConnected;
            }
        }

        // The plugin as a host of the hardware lab's runner. Built the first
        // time the settings page asks for it, and told when the plugin goes away.
        private PluginLabHost _hardwareTest;

        /// <summary>The host that runs hardware tests on this plugin's connection.</summary>
        internal PluginLabHost HardwareTest =>
            LazyInitializer.EnsureInitialized(ref _hardwareTest, () => new PluginLabHost(this));

        /// <summary>Test hook: the host to use, in place of the one that saves under SimHub's PluginsData.</summary>
        internal void UseHardwareTestHostForTest(PluginLabHost host) => Volatile.Write(ref _hardwareTest, host);

        /// <summary>
        /// Opens the hardware test window over <paramref name="owner"/> and
        /// returns when it is closed. Called from the settings page, on the
        /// UI thread.
        /// </summary>
        public void ShowHardwareTest(System.Windows.Window owner) => HardwareTest.Show(owner);

        /// <summary>Whether the Fanatec device is currently connected (for UI binding).</summary>
        public bool IsDeviceConnected => _connectionMonitor?.IsConnected == true;

        /// <summary>
        /// When disconnected according to <paramref name="isDeviceConnected"/>, a
        /// short reason for it (the latest connect-attempt failure, else the latest
        /// runtime disconnect reason); null while connected.
        /// </summary>
        internal string GetStatusDetail(bool isDeviceConnected) =>
            isDeviceConnected
                ? null
                : (_wheelbase?.LastConnectError ?? _connectionMonitor?.LastDisconnectReason);

        /// <summary>
        /// When disconnected, a short reason for it (the latest connect-attempt
        /// failure, else the latest runtime disconnect reason); null while
        /// connected. Surfaced on the Status row and in the diagnostics capture.
        /// </summary>
        public string StatusDetail => GetStatusDetail(IsDeviceConnected);

        /// <summary>Name of the connected device (for UI binding).</summary>
        public string DeviceName => _wheelbase?.ProductName ?? "Not connected";

        /// <summary>Name of the currently detected steering wheel.</summary>
        public string WheelName => _wheelbase?.DisplayName ?? "Unknown";

        /// <summary>Current wheel capabilities (for UI binding).</summary>
        public WheelCapabilities CurrentCapabilities => _wheelbase?.CurrentCapabilities ?? WheelCapabilities.None;

        /// <summary>
        /// Resolves the capabilities a specific device descriptor should use
        /// against a captured wheelbase snapshot. Returns the live capabilities
        /// whenever the snapshot is connected and matches <paramref name="config"/>
        /// — including <see cref="WheelCapabilities.None"/> when the attachment's
        /// last profile was deleted — so output stops instead of falling back to
        /// registration capabilities. Otherwise returns the config's own
        /// registration capabilities.
        /// </summary>
        internal static WheelCapabilities ResolveCapsFor(DeviceConfig config, WheelbaseSnapshot snap)
        {
            if (config == null)
                return WheelCapabilities.None;

            if (snap != null && snap.Connected
                && config.MatchesAttachment(snap.WheelDetected, snap.WheelCode, snap.ModuleCode))
            {
                return snap.Capabilities;
            }

            return config.Capabilities ?? WheelCapabilities.None;
        }

        /// <summary>
        /// Resolves the capabilities a specific device descriptor should use.
        /// Returns the live, currently-active capabilities (which respect any
        /// user override) only when the connected wheel actually matches this
        /// <paramref name="config"/>; otherwise returns the config's own
        /// registration capabilities. <see cref="CurrentCapabilities"/> is
        /// global, so unrelated device instances must NOT consume it directly —
        /// this is the single guard that prevents the connected wheel's caps
        /// from leaking into every descriptor.
        /// </summary>
        public WheelCapabilities ResolveCapsFor(DeviceConfig config)
        {
            return ResolveCapsFor(config, _wheelbase?.Snapshot);
        }

        /// <summary>
        /// Replaces the stored profile overrides (copy-on-write) and hands the
        /// new map to the wheelbase so capability resolution sees it atomically.
        /// </summary>
        internal void SetProfileOverrides(Dictionary<string, string> overrides)
        {
            if (Settings != null)
                Settings.ProfileOverrides = overrides;
            _wheelbase?.SetProfileOverrides(Settings?.ProfileOverrides ?? overrides);
        }

        /// <summary>
        /// Test hook: installs a wheelbase as this plugin's hardware core so
        /// DeviceInstance state/generation logic can run against an injected
        /// identity without a SimHub host. Production cores are built only by
        /// InitializeCore. Also called by name, through reflection, from the
        /// merged-artifact check in tests/FanaBridge.ArtifactSmoke: renaming it
        /// or changing its parameters fails that CI step.
        /// </summary>
        internal void InstallWheelbaseForTest(FanatecWheelbase wheelbase, bool withDisplayEncoder = false)
        {
            _wheelbase = wheelbase;
            _output = wheelbase == null ? null : new PausableTransport(wheelbase.Transport);
            wheelbase?.ItmSession.SendThrough(_output);
            if (wheelbase != null)
                wheelbase.WheelChanged += () => StateChanged?.Invoke();
            // Real init builds the encoders in InitializeCore. Display tests opt in
            // to an encoder wired to the (fake) transport; everything else leaves it
            // null so the no-encoder guards keep being exercised.
            if (withDisplayEncoder && wheelbase != null)
                _display = new DisplayEncoder(_output);
        }

        /// <summary>
        /// Test hook: builds LED encoders bound to the installed test wheelbase's
        /// transport, and takes up its ITM session, so tests can drive real LED
        /// and ITM paths without running full <see cref="Init"/>.
        /// </summary>
        internal void InstallEncodersForTest()
        {
            if (_wheelbase == null) return;
            _leds = new LedEncoder(_output);
            _legacyLeds = new LegacyLedEncoder(_output);
            _itmSession = _wheelbase.ItmSession;
        }

        /// <summary>Called by each <see cref="FanatecWheelDeviceInstance"/> so the
        /// plugin can read the connected wheel's SimHub device name for the Control Mapper
        /// integration. Idempotent.</summary>
        internal void RegisterDeviceInstance(FanatecWheelDeviceInstance instance)
        {
            if (instance == null) return;
            lock (_deviceInstancesLock)
                if (!_deviceInstances.Contains(instance))
                    _deviceInstances.Add(instance);
        }

        /// <summary>Removes a DeviceInstance from the registry (on its End).</summary>
        internal void UnregisterDeviceInstance(FanatecWheelDeviceInstance instance)
        {
            if (instance == null) return;
            lock (_deviceInstancesLock)
                _deviceInstances.Remove(instance);
        }

        /// <summary>
        /// The SimHub device display name for the wheel attached in
        /// <paramref name="snap"/> — the user's device rename if they set one,
        /// otherwise the same short name shown elsewhere in FanaBridge
        /// (<c>DeviceDescriptor.Name</c> = caps.ShortName). Null when no device
        /// instance matches that snapshot.
        /// </summary>
        internal string GetConnectedWheelDisplayName(WheelbaseSnapshot snap)
        {
            if (snap == null || !snap.Connected || !snap.WheelDetected) return null;
            lock (_deviceInstancesLock)
            {
                foreach (var inst in _deviceInstances)
                {
                    try
                    {
                        if (FanatecWheelDeviceInstance.IsAttached(snap, inst.Config))
                        {
                            string name = inst.MainDisplayName;
                            if (!string.IsNullOrEmpty(name)) return name;
                        }
                    }
                    catch { }
                }
            }
            return null;
        }

        /// <summary>
        /// The SimHub device display name for the currently-connected wheel — the user's
        /// device rename if they set one, otherwise the same short name shown elsewhere in
        /// FanaBridge (<c>DeviceDescriptor.Name</c> = caps.ShortName). Null when no device
        /// instance reports Connected. Used by the Control Mapper integration so the mapped
        /// controller is labelled consistently with the Devices view.
        /// </summary>
        public string GetConnectedWheelDisplayName()
        {
            var wheelbase = _wheelbase;
            if (wheelbase == null || !wheelbase.IsConnected) return null;
            return GetConnectedWheelDisplayName(wheelbase.Snapshot);
        }

        /// <summary>
        /// The registration capabilities of the added FanaBridge device for the
        /// attachment in <paramref name="snap"/>: what SimHub built that device's
        /// LED editor, Screen and Tuning tabs from. Null when no added device is
        /// attached in that snapshot, including while the identity is still settling.
        /// </summary>
        internal WheelCapabilities GetAttachedDeviceRegistrationCaps(WheelbaseSnapshot snap)
        {
            if (snap == null || !snap.Connected || !snap.IdentityStable || !snap.WheelDetected)
                return null;

            lock (_deviceInstancesLock)
            {
                foreach (var inst in _deviceInstances)
                {
                    if (FanatecWheelDeviceInstance.IsAttached(snap, inst.Config))
                        return inst.Config.Capabilities;
                }
            }
            return null;
        }

        /// <summary>
        /// The registration capabilities of the added FanaBridge device matching
        /// <paramref name="wheelCode"/> / <paramref name="moduleCode"/>, or null
        /// when no added device matches that attachment.
        /// </summary>
        internal WheelCapabilities GetRegisteredCapabilitiesFor(string wheelCode, string moduleCode)
        {
            if (string.IsNullOrEmpty(wheelCode))
                return null;

            lock (_deviceInstancesLock)
            {
                foreach (var inst in _deviceInstances)
                {
                    if (inst.Config.MatchesAttachment(true, wheelCode, moduleCode))
                        return inst.Config.Capabilities;
                }
            }
            return null;
        }

        /// <summary>
        /// The registration capabilities of the added FanaBridge device for the
        /// attached wheel or hub + module: what SimHub built that device's LED
        /// editor, Screen and Tuning tabs from. Null when no added device is
        /// attached, including while the identity is still settling.
        /// </summary>
        internal WheelCapabilities GetAttachedDeviceRegistrationCaps()
        {
            return GetAttachedDeviceRegistrationCaps(_wheelbase?.Snapshot);
        }

        // Detects the vendor's app/service running alongside FanaBridge — the same
        // display, no arbitration, so it's a warning the user needs to see instead of
        // chasing phantom ITM flicker. TTL-cached; edges are logged once.
        private readonly Core.Diagnostics.FanatecSoftwareMonitor _fanatecSoftware =
            new Core.Diagnostics.FanatecSoftwareMonitor(
                log: msg => SimHub.Logging.Current.Warn("FanaBridge: " + msg));

        /// <summary>
        /// The ITM display's lifecycle status line evaluated against
        /// <paramref name="isDeviceConnected"/>, or null when disconnected or not driving ITM.
        /// </summary>
        internal string GetItmStatus(bool isDeviceConnected)
        {
            if (!isDeviceConnected) return null;
            var snap = _wheelbase?.Snapshot;
            if (snap != null && snap.ItmHeldBack)
                return "Not supported by converter";
            lock (_deviceInstancesLock)
            {
                foreach (var inst in _deviceInstances)
                {
                    var s = inst.ItmStatusDescription;   // a volatile string read — cannot throw
                    if (s != null) return s;
                }
            }
            return null;
        }

        /// <summary>
        /// The ITM display's lifecycle status line (e.g. "Synced — page 1, 6 params",
        /// "Unavailable — retry in 30 s") from the connected instance driving an ITM
        /// display, or null when none is. Shown in the Device Status panel. The value is a
        /// snapshot string the owning DataUpdate thread published, so this reads it (a
        /// volatile field) without touching live state-machine fields off-thread.
        /// </summary>
        public string ItmStatus => GetItmStatus(IsDeviceConnected);

        /// <summary>
        /// A warning line when the Fanatec app/service is running alongside FanaBridge
        /// (both write the same display; the protocol has no arbitration and no way to
        /// detect the other writer on the wire). Null when there is nothing to warn
        /// about, or the host doesn't carry ITM to the display. Callers gate on
        /// <see cref="ItmStatus"/> themselves where relevance
        /// requires an ITM display to be in play.
        /// </summary>
        public string ItmCoDriverWarning =>
            _wheelbase?.Snapshot.ItmHeldBack == true ? null : _fanatecSoftware.Warning;

        /// <summary>Milliseconds since Fanatec's background service started; null when it
        /// isn't running, long.MaxValue when that can't be told.</summary>
        internal long? FanatecServiceAgeMs() => _fanatecSoftware.ServiceAgeMs();

        internal static readonly IReadOnlyList<KeyValuePair<string, ItmPage>> ItmPageJumpActions =
            Array.AsReadOnly(new[]
            {
                new KeyValuePair<string, ItmPage>("ItmPageLapInfo", ItmPage.LapInfo),
                new KeyValuePair<string, ItmPage>("ItmPageFuelErsDrs", ItmPage.FuelErsDrs),
                new KeyValuePair<string, ItmPage>("ItmPageCarSettings", ItmPage.CarSettings),
                new KeyValuePair<string, ItmPage>("ItmPageLapTimes", ItmPage.LapTimes),
                new KeyValuePair<string, ItmPage>("ItmPageTireTemps", ItmPage.TyreTemps),
                new KeyValuePair<string, ItmPage>("ItmPageLegacy", ItmPage.Legacy),
            });

        internal void RequestItmNextPage() =>
            DispatchItmAction(inst => inst.RequestItmNextPage());

        internal void RequestItmPreviousPage() =>
            DispatchItmAction(inst => inst.RequestItmPreviousPage());

        internal void RequestItmPage(ItmPage page) =>
            DispatchItmAction(inst => inst.RequestItmPage(page));

        // An action may fire on any thread. It only records a request with each ITM driver;
        // the driver applies it on its own device thread.
        private void DispatchItmAction(Action<FanatecWheelDeviceInstance> action)
        {
            var wheelbase = _wheelbase;
            if (WizardActive || HardwareTestActive || wheelbase == null || !wheelbase.IsConnected)
                return;

            FanatecWheelDeviceInstance[] snapshot;
            lock (_deviceInstancesLock)
            {
                if (_deviceInstances.Count == 0)
                    return;
                snapshot = _deviceInstances.ToArray();
            }

            for (int i = 0; i < snapshot.Length; i++)
                action(snapshot[i]);
        }

        /// <summary>
        /// Runs the TTL-cached co-driver check (the monitor logs detection edges itself).
        /// Called from the ITM path while the display is in a failure state, so the
        /// detection line lands in the log next to the failure it may explain.
        /// </summary>
        internal void ProbeItmCoDriver()
        {
            var _ = _fanatecSoftware.DetectedProcess;
        }

        /// <summary>
        /// Whether Control Mapper's "Recognize Individual Wheels" is on (the setting the
        /// integration depends on), or null if it can't be determined. Read-only; used by
        /// the settings UI to flag the case where the integration is enabled but inert.
        /// </summary>
        public bool? IsControlMapperRecognizingIndividualWheels()
        {
            try
            {
                var bridge = _controlMapper.Bridge ?? new ControlMapperBridge();
                return bridge.IsRecognizeIndividualWheelsOn(PluginManager);
            }
            catch { return null; }
        }

        /// <summary>
        /// Whether the Control Mapper integration has permanently disabled itself
        /// for this session (SimHub internals no longer match what the bridge
        /// reflects into). Surfaced in the settings UI so enabled-but-dead is
        /// distinguishable from "Control Mapper not installed".
        /// </summary>
        public bool IsControlMapperIntegrationGivenUp =>
            _controlMapper.Bridge?.IsGivenUp == true;

        /// <summary>The connected wheelbase — used by DeviceInstance wrappers to query wheel identity.</summary>
        // ARCHITECTURE: single-device assumption. When multi-device support lands
        // (pedals/shifter/SRM), this becomes a DeviceManager owning a collection;
        // don't add callers that bake in "exactly one base". See the device-
        // architecture direction note (Connection / IIdentitySource / Device).
        public FanatecWheelbase Wheelbase => _wheelbase;

        /// <summary>
        /// Shared HID transport for FanaBridge's own output — the one the
        /// encoders below are built on. Sends through it are refused while a
        /// hardware test has the base (<see cref="HardwareTestActive"/>).
        /// </summary>
        public IDeviceTransport Transport => _output;

        /// <summary>Shared LED encoder (col03) — used by DeviceInstance LED drivers and wizard.</summary>
        public LedEncoder Leds => _leds;

        /// <summary>Shared legacy LED encoder (col01) — used by DeviceInstance LED drivers for legacy/RevStripe wheels.</summary>
        public LegacyLedEncoder LegacyLeds => _legacyLeds;

        /// <summary>Shared display encoder — used by DeviceInstance display managers and wizard.</summary>
        public DisplayEncoder Display => _display;

        /// <summary>
        /// The wheelbase connection's ITM channel — every DeviceInstance ITM display
        /// driver sends and reads through it, so there is one sender of ITM commands
        /// and one reader of the firmware's replies however many devices are
        /// registered. Each display's queued commands are kept apart inside it.
        /// </summary>
        public ItmSession ItmSession => _itmSession;

        /// <summary>Shared tuning controller — used by TuningSettingsPanel for encoder config.</summary>
        public FanatecTuningController Tuning => _tuning;

        /// <summary>
        /// Whether the connected base's sensitivity (SEN) scale is known, so
        /// an angle can be set on it. False while no base is identified.
        /// </summary>
        internal bool IsSensitivityScaleKnown =>
            ForceFeedbackSetting.IsSensitivityScaleKnown(_wheelbase?.BaseCode);

        /// <summary>The force feedback controls behind the Ffb actions. Null until Init.</summary>
        internal ForceFeedbackControls ForceFeedback => _forceFeedback;

        // The force feedback controls keep off the base unless tuning is
        // turned on, and while the wizard or a hardware test has it.
        private bool ForceFeedbackAvailable =>
            Settings?.EnableTuning == true && !WizardActive && !HardwareTestActive
            && _wheelbase?.IsConnected == true;

        // Names bound in people's SimHub settings: don't rename them.
        private void RegisterForceFeedback()
        {
            this.AttachDelegate("FanaBridge.Ffb.Setup", () => _forceFeedback.SetupName);
            this.AttachDelegate("FanaBridge.Ffb.SelectedSetting", () => _forceFeedback.Selected.Name);
            this.AttachDelegate("FanaBridge.Ffb.SelectedLabel", () => _forceFeedback.Selected.Label);
            this.AttachDelegate("FanaBridge.Ffb.SelectedValue", () => _forceFeedback.ValueText(_forceFeedback.Selected));
            this.AttachDelegate("FanaBridge.Ffb.Message", () => _forceFeedback.Message);

            this.AddAction("FfbNextSetting", (a, b) => _forceFeedback.SelectSetting(1));
            this.AddAction("FfbPreviousSetting", (a, b) => _forceFeedback.SelectSetting(-1));
            this.AddAction("FfbIncrease", (a, b) => _forceFeedback.AdjustSelected(1));
            this.AddAction("FfbDecrease", (a, b) => _forceFeedback.AdjustSelected(-1));
            this.AddAction("FfbUndo", (a, b) => _forceFeedback.Undo());
            this.AddAction("FfbSave", (a, b) => _forceFeedback.Save());

            foreach (var entry in ForceFeedbackSetting.All)
            {
                var setting = entry;
                this.AttachDelegate("FanaBridge.Ffb." + setting.Name, () => _forceFeedback.ValueText(setting));
                this.AddAction("Ffb" + setting.Name + "Increase", (a, b) => _forceFeedback.Adjust(setting, 1));
                this.AddAction("Ffb" + setting.Name + "Decrease", (a, b) => _forceFeedback.Adjust(setting, -1));
            }

            // The only range too wide to cross by its smallest step.
            var sensitivity = ForceFeedbackSetting.Sensitivity;
            this.AddAction("FfbSENIncreaseFine", (a, b) => _forceFeedback.Adjust(sensitivity, 1, fine: true));
            this.AddAction("FfbSENDecreaseFine", (a, b) => _forceFeedback.Adjust(sensitivity, -1, fine: true));

            this.AddAction("FfbNextSetup", (a, b) => _forceFeedback.StepSetup(1));
            this.AddAction("FfbPreviousSetup", (a, b) => _forceFeedback.StepSetup(-1));
            this.AddAction("FfbSetupAuto", (a, b) => _forceFeedback.SelectSetup(0x01));
            for (int n = 1; n <= 5; n++)
            {
                byte setup = (byte)(n + 1);
                this.AddAction("FfbSetup" + n, (a, b) => _forceFeedback.SelectSetup(setup));
            }
        }

        public PluginManager PluginManager { get; set; }

        public ImageSource PictureIcon => new BitmapImage(new Uri(
            "pack://application:,,,/FanaBridge;component/Resources/Images/plugin-icon.png"));

        public string LeftMenuTitle => "FanaBridge";

        public void Init(PluginManager pluginManager)
        {
            SimHub.Logging.Current.Info(_coreInitialized
                ? "FanaBridge: Init starting (plugin manager restart — reusing hardware core)"
                : "FanaBridge: Init starting");

            if (!_coreInitialized)
            {
                InitializeCore();
                _coreInitialized = true;
            }

            // Everything below registers with the CURRENT plugin manager, which
            // is a fresh object on every in-process restart — so it re-runs on
            // every Init, against the stable core built above.

            // --- Properties ---
            this.AttachDelegate("FanaBridge.Connected", () => _connectionMonitor.IsConnected);
            this.AttachDelegate("FanaBridge.DeviceName", () => _wheelbase.ProductName ?? "Not connected");
            this.AttachDelegate("FanaBridge.BaseName", () =>
            {
                var wb = _wheelbase;
                if (wb == null || !wb.IsConnected)
                    return "Not connected";
                var snap = wb.Snapshot;
                if (!snap.Connected)
                    return "Not connected";
                return snap.Host.Kind == HostKind.Converter ? snap.Host.Name : snap.BaseCode ?? "Unknown";
            });
            this.AttachDelegate("FanaBridge.WheelName", () => _wheelbase.DisplayName);
            this.AttachDelegate("FanaBridge.ModuleName", () => _wheelbase.ModuleCode ?? "None");
            this.AttachDelegate("FanaBridge.DisplayName", () => _wheelbase.DisplayName);
            this.AttachDelegate("FanaBridge.IsHub", () => _wheelbase.IsHub);
            this.AttachDelegate("FanaBridge.WheelDetected", () => _wheelbase.WheelDetected);
            this.AttachDelegate("FanaBridge.WheelCode", () => _wheelbase.WheelCode ?? "");
            this.AttachDelegate("FanaBridge.WheelWireCode", () => (int)_wheelbase.WheelWireCode);
            this.AttachDelegate("FanaBridge.ModuleType", () => _wheelbase.ModuleCode ?? "");
            this.AttachDelegate("FanaBridge.Capabilities.ButtonLedCount", () => _wheelbase.CurrentCapabilities.ButtonLedCount);
            this.AttachDelegate("FanaBridge.Capabilities.ButtonRgbCount", () => _wheelbase.CurrentCapabilities.ButtonRgbCount);
            this.AttachDelegate("FanaBridge.Capabilities.ButtonAuxIntensityCount", () => _wheelbase.CurrentCapabilities.ButtonAuxIntensityCount);
            this.AttachDelegate("FanaBridge.Capabilities.TotalLedCount", () => _wheelbase.CurrentCapabilities.AllLedCount);
            this.AttachDelegate("FanaBridge.Capabilities.DisplayType", () => _wheelbase.CurrentCapabilities.Display.ToString());

            // The friendly per-rim name FanaBridge applies as the Control Mapper
            // controller's CustomName (e.g. "Podium Hub + Button Module Rally"); empty
            // when no wheel is detected. Lets a user watch per-rim identity live on a
            // dashboard while testing the experimental Control Mapper integration.
            // Cheap (no reflection) — it only reads live wheel state.
            this.AttachDelegate("FanaBridge.ControlMapperVariant",
                () => FanaBridgeVariantProvider.ComputeFriendlyName() ?? "");

            // --- Events ---
            this.AddEvent("DeviceConnected");
            this.AddEvent("DeviceDisconnected");
            this.AddEvent("WheelChanged");

            // --- Actions ---
            this.AddAction("ItmNextPage", (a, b) => RequestItmNextPage());
            this.AddAction("ItmPreviousPage", (a, b) => RequestItmPreviousPage());
            foreach (var entry in ItmPageJumpActions)
            {
                var page = entry.Value;
                this.AddAction(entry.Key, (a, b) => RequestItmPage(page));
            }
            RegisterForceFeedback();

            SimHub.Logging.Current.Info(
                $"FanaBridge: Init complete, connected={_connectionMonitor.IsConnected}");

            // Very last, after ALL first-Init work (core + the registrations
            // above): a FanaBridge.dll.old left by a self-update survives as a
            // manual rollback copy until this (new) build has proven it can
            // complete a full Init — only then does the updater sweep it.
            if (!_updaterInitialized)
            {
                _updaterInitialized = true;
                LogSimHubVersion();
                InitializeUpdater();
            }
        }

        private static void LogSimHubVersion()
        {
            string running = SimHubHost.Version ?? "unknown";
            if (SimHubHost.IsTooOld)
                SimHub.Logging.Current.Warn("FanaBridge: requires SimHub "
                    + BuildIdentity.MinimumSimHubVersion + " or later, running in " + running);
            else
                SimHub.Logging.Current.Info("FanaBridge: running in SimHub " + running);
        }

        /// <summary>
        /// One-time construction of the hardware core: wheelbase + transport,
        /// encoders, tuning controller, connection monitor, and the event
        /// subscriptions between them. Runs on the first <see cref="Init"/> only;
        /// in-process plugin manager restarts (game changes) reuse all of it.
        /// The handlers subscribed here resolve the plugin manager at fire time
        /// (via <c>this.TriggerEvent</c>), so they stay correct across restarts.
        /// </summary>
        private void InitializeCore()
        {
            Settings = this.ReadCommonSettings<FanatecPluginSettings>(
                "FanaBridgeSettings",
                () => new FanatecPluginSettings());

            // Load the profile catalog before any state transition so capability
            // resolution under the wheelbase's state lock is pure in-memory.
            WheelProfileStore.EnsureLoaded();

            // The wheelbase owns the HID transport and reads the FF 08 identity
            // report through it (no SimHub.FanatecManaged.dll). Encoders share
            // that same transport for hardware I/O.
            _wheelbase = new FanatecWheelbase();
            // Everything FanaBridge sends of its own goes through the pause.
            // Only the wheelbase's upkeep of its connection, the diagnostics
            // probe and a hardware test use the wheelbase's transport itself.
            _output = new PausableTransport(_wheelbase.Transport);
            var transport = _output;
            _leds = new LedEncoder(transport);
            _legacyLeds = new LegacyLedEncoder(transport);
            _display = new DisplayEncoder(transport);
            // The connection's ITM session is the wheelbase's. Its displays'
            // commands and replies go through the pause with the rest; the
            // wheelbase's own discards, and a hardware test's reads, do not.
            _itmSession = _wheelbase.ItmSession;
            _itmSession.SendThrough(_output);
            _tuning = new FanatecTuningController(
                transport,
                msg => SimHub.Logging.Current.Warn(msg),
                msg => SimHub.Logging.Current.Info(msg));
            _forceFeedback = new ForceFeedbackControls(
                _tuning,
                () => ForceFeedbackAvailable,
                () => IsSensitivityScaleKnown,
                msg => SimHub.Logging.Current.Warn(msg));

            // Hand the wheelbase an immutable copy of the stored profile overrides.
            _wheelbase.SetProfileOverrides(Settings.ProfileOverrides);

            _connectionMonitor = new ConnectionMonitor(
                _wheelbase, TryConnect,
                msg => SimHub.Logging.Current.Warn(msg),
                msg => SimHub.Logging.Current.Info(msg));

            _connectionMonitor.Connected += () =>
            {
                // A reconnect can fall between two frames, and what was
                // being followed ended with the old connection.
                _forceFeedback.Reset();
                this.TriggerEvent("DeviceConnected");
                StateChanged?.Invoke();
            };

            _connectionMonitor.Disconnected += () =>
            {
                _forceFeedback.Reset();
                this.TriggerEvent("DeviceDisconnected");
                StateChanged?.Invoke();
            };

            _wheelbase.WheelChanged += () =>
            {
                var snap = _wheelbase.Snapshot;
                SimHub.Logging.Current.Info("FanaBridge: Wheel changed to " + snap.DisplayName);

                // The physical rim just changed — firmware resets LED state
                // but our dirty-tracking arrays still hold the old instance's
                // last output.  Force a full resend on the next frame so the
                // new DeviceInstance's first write always reaches hardware.
                _leds.ForceDirty();
                _legacyLeds.ForceDirty();

                this.TriggerEvent("WheelChanged");
                StateChanged?.Invoke();

                // Tell Control Mapper to re-read the variant for the just-swapped
                // rim (no-op unless the experimental bridge is registered).
                _controlMapper.Bridge?.RequestReEnumerate();
            };

            // Publish the singleton only now that every shared field is
            // constructed. DeviceInstance wrappers reach back through
            // Instance.Wheelbase / Instance.Transport, so exposing it earlier
            // would let them observe a half-built plugin (null Wheelbase).
            Instance = this;

            // Attempt initial connection
            _connectionMonitor.TryInitialConnect();
        }

        /// <summary>
        /// Builds the self-updater, sweeps stale swap artifacts, and kicks the
        /// once-per-process background check (opt-out via
        /// <see cref="FanatecPluginSettings.EnableUpdateCheck"/>). Runs once,
        /// at the END of the first <see cref="Init"/>, so the rollback copy
        /// outlives every step that could fail a fresh build's load. Strictly
        /// best-effort: no failure in here may affect plugin init.
        /// </summary>
        private void InitializeUpdater()
        {
            try
            {
                string installDir = System.IO.Path.GetDirectoryName(
                    typeof(FanatecPlugin).Assembly.Location);
                if (string.IsNullOrEmpty(installDir))
                {
                    SimHub.Logging.Current.Warn(
                        "FanaBridge: self-updater disabled (assembly location unknown)");
                    return;
                }

                UpdateFileSwapper.CleanupStaleArtifacts(
                    installDir,
                    System.IO.Path.GetTempPath(),
                    msg => SimHub.Logging.Current.Warn(msg));

                _updateService = new UpdateService(
                    BuildIdentity.Version,
                    installDir,
                    GitHubHttpClient.GetStringAsync,
                    GitHubHttpClient.GetBytesAsync,
                    GitHubHttpClient.LatestReleaseUrl,
                    msg => SimHub.Logging.Current.Info(msg),
                    msg => SimHub.Logging.Current.Warn(msg),
                    simHubVersion: SimHubHost.Version);
                _updateService.Changed += _ => UpdateStateChanged?.Invoke();

                // One CTS for the updater's whole lifetime — it also covers
                // MANUAL checks/applies started from the settings UI, so
                // FinalizePlugin can stop those too, not just the startup check.
                _updaterCts = new CancellationTokenSource();

                if (Settings.EnableUpdateCheck)
                {
                    var token = _updaterCts.Token;
                    Task.Run(async () =>
                    {
                        // CheckAsync converts failures to states; this catch is
                        // belt-and-braces so a bug can never surface as an
                        // unobserved task exception.
                        try { await _updateService.CheckAsync(token); }
                        catch (Exception ex)
                        {
                            SimHub.Logging.Current.Warn(
                                "FanaBridge: update check failed unexpectedly: " + ex.Message);
                        }
                    });
                }

                // Rigs can leave SimHub running for weeks, so a launch-only
                // check goes stale — re-check daily while running. The handler
                // re-reads the setting (live opt-out, no restart needed), and
                // the service's serialization + terminal ReadyToRestart make a
                // redundant fire a no-op.
                _updateRecheckTimer = new System.Timers.Timer(
                    TimeSpan.FromHours(24).TotalMilliseconds)
                { AutoReset = true };
                _updateRecheckTimer.Elapsed += (s, e) =>
                {
                    if (Settings?.EnableUpdateCheck == true)
                        _ = CheckForUpdatesAsync();
                };
                _updateRecheckTimer.Start();
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("FanaBridge: self-updater init failed: " + ex.Message);
            }
        }

        public void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            // Reconcile the Control Mapper bridge first — it must run regardless
            // of connection or game state (the user maps controllers outside of
            // a running game), so it sits ahead of the early returns below.
            UpdateControlMapperIntegration();

            bool connected = _connectionMonitor.Update();
            _forceFeedback.Tick();
            if (!connected)
                return;

            if (!data.GameRunning || data.NewData == null)
                return;
        }

        /// <summary>
        /// Reconciles the experimental Control Mapper integration bridge to the
        /// current setting. Registers (lazily constructing the bridge) when
        /// enabled, unregisters when disabled — live, no restart — and does
        /// nothing once <see cref="FinalizePlugin"/> has run. Throttled so it
        /// isn't doing reflection work every single frame; the bridge itself is
        /// idempotent, so a coarse cadence is fine and keeps it responsive to the
        /// user toggling the setting or Control Mapper's "Recognize Individual
        /// Wheels".
        /// </summary>
        private void UpdateControlMapperIntegration()
        {
            // ~every 30 frames (about twice a second at typical update rates).
            if (++_cmReconcileTick < 30)
                return;
            _cmReconcileTick = 0;

            try
            {
                _controlMapper.Reconcile(Settings.EnableControlMapperIntegration, PluginManager);
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn(
                    "FanaBridge: Control Mapper integration error: " + ex.Message);
            }
        }

        public void End(PluginManager pluginManager)
        {
            // Called on EVERY plugin manager stop — including the IN-PROCESS
            // restart SimHub performs on each game change — not just app exit.
            // SimHub's DevicesPlugin keeps our DeviceInstances alive across
            // those restarts and they keep driving output through this
            // instance's encoders, so the hardware core must stay up here
            // (issue #37: disposing it left every surviving DeviceInstance
            // writing into a dead transport until SimHub was restarted).
            // Real teardown lives in FinalizePlugin(), which SimHub calls only
            // at application exit or when the plugin leaves the active set.
            SimHub.Logging.Current.Info("FanaBridge: End (plugin manager stopping; hardware core stays up)");

            // The Control Mapper provider registration stays put: Control Mapper's
            // plugin is IReusable too, so both sides survive the manager restart
            // and unregistering here would only churn CM's controller list (and
            // briefly resolve FanaBridge-only wheels to no variant). The provider
            // is retired in FinalizePlugin(); the per-frame reconcile handles the
            // settings toggle.

            // Guarded because the host wraps End() and FinalizePlugin() in one
            // try/catch — a settings-persistence failure here must not cancel
            // the hardware teardown at application exit.
            try
            {
                this.SaveCommonSettings("FanaBridgeSettings", Settings);
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("FanaBridge: Failed to save settings on End: " + ex.Message);
            }
        }

        /// <summary>
        /// Final teardown — SimHub calls this (after <see cref="End"/>) at
        /// application exit, or when the plugin is dropped from the active set
        /// (e.g. disabled by the user). Only here is it safe to dispose the
        /// hardware core: no further plugin manager will adopt this instance.
        /// When the plugin is disabled SimHub has no try of its own around this,
        /// and a throw would stop it before it starts any other plugin.
        /// </summary>
        public void FinalizePlugin()
        {
            try { TearDown(); }
            catch (Exception ex) { LastResortLog.Error("FanaBridge: final teardown failed.", ex); }
        }

        // Out of line so that a library SimHub refuses to load for FanaBridge
        // fails inside the try above.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TearDown()
        {
            SimHub.Logging.Current.Info("FanaBridge: FinalizePlugin (final teardown)");

            // Stop any in-flight update work — the startup check, the daily
            // re-check, and manual checks/applies from the settings UI all
            // share this token. A swap that already reached its commit point
            // still runs to completion (UpdateService stops honoring the token
            // past the last safe point).
            try { _updateRecheckTimer?.Stop(); _updateRecheckTimer?.Dispose(); } catch { /* best-effort */ }
            try { _updaterCts?.Cancel(); } catch { /* best-effort */ }

            // Unpublish FIRST: device DataUpdate frames can still be in flight
            // (the host doesn't join them on a manager restart), and they must
            // observe a null Instance — not a core mid-disposal.
            if (ReferenceEquals(Instance, this))
                Instance = null;

            // Retire rather than Unregister: no later reconcile tick, including one
            // still in flight, may create, register or re-activate a provider after
            // teardown, even if the bridge was never created.
            try { _controlMapper.Retire(); }
            catch (Exception ex) { SimHub.Logging.Current.Debug("FanaBridge: CM retire on finalize: " + ex.Message); }

            // A hardware test that is still running ends first: its last
            // reports, the exit rules included, go out while the connection is
            // still open and before anything below is sent. The wait is
            // bounded and nothing is asked of anyone. FanaBridge's output stays
            // paused afterwards: its devices were blanked when the test took
            // the base, and the test has just left the base as it should be.
            try { Volatile.Read(ref _hardwareTest)?.EndForTeardown(); }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("FanaBridge: ending the hardware test on finalize: " + ex.Message);
            }

            // A device that was removed while the test had the base may have
            // left an ITM gate-on with the plugin. The connection is about to
            // be closed, so this is the last moment it can be sent.
            try { PayItmRestoreDebtsThroughThePause(); }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("FanaBridge: paying an ITM gate-on on finalize: " + ex.Message);
            }

            if (_connectionMonitor?.IsConnected == true)
                BlankOwnOutput();

            _wheelbase?.Dispose();
        }

        /// <summary>
        /// Darkens whatever FanaBridge was driving, while the transport is
        /// still alive: what disabling the plugin leaves on the wheel, and what
        /// a hardware test starts from. Each device's output gate serializes
        /// this against any frame still in flight; see
        /// docs/device-settings-lifecycle.md.
        /// </summary>
        private void BlankOwnOutput() => BlankOwnOutput(DeviceInstancesSnapshot());

        // The registered devices, copied out of the lock so no device work
        // runs while holding the instance list.
        private List<FanatecWheelDeviceInstance> DeviceInstancesSnapshot()
        {
            lock (_deviceInstancesLock)
                return new List<FanatecWheelDeviceInstance>(_deviceInstances);
        }

        // Returns how many parts of it threw.
        private int BlankOwnOutput(List<FanatecWheelDeviceInstance> instances)
        {
            int errors = 0;
            foreach (var inst in instances)
            {
                try { inst.BlankOutput(); }
                catch (Exception ex)
                {
                    errors++;
                    SimHub.Logging.Current.Warn(
                        $"FanaBridge: blanking a device: {ex.Message}");
                }
            }

            try
            {
                // Only blank what we wrote: if no display report was ever sent
                // (every device on mode "None"), the display isn't ours and the
                // exit blank would stomp another application's content.
                if (_display != null && _display.HasWritten)
                    _display.ClearDisplay();
            }
            catch (Exception ex)
            {
                errors++;
                SimHub.Logging.Current.Warn($"FanaBridge: Cleanup error: {ex.Message}");
            }
            return errors;
        }

        /// <summary>
        /// Forces a disconnect and immediate reconnect attempt. Called from UI.
        /// </summary>
        public void ForceReconnect()
        {
            // ConnectionMonitor.ForceReconnect() already fires Connected/Disconnected,
            // which invoke StateChanged via the event subscriptions set up in Init().
            _connectionMonitor.ForceReconnect();
        }

        /// <summary>
        /// Builds the device detection report for "Copy Debug Info". With a device connected, it
        /// sends the engage handshake and the SRM kit query, holding the write lock for about a
        /// second. It writes no tuning or saved settings.
        /// </summary>
        public string BuildDiagnosticsReport()
        {
            // Capture connection state, one wheelbase snapshot, and the latest raw
            // FF 08 frame together before any Control Mapper or HID probes run so
            // every section of the report describes the same state.
            bool isConnected = IsDeviceConnected;
            var wheelbase = _wheelbase;
            var snap = wheelbase?.Snapshot;
            var lastRawReport = wheelbase?.LastRawReport;
            var cmSnap = (wheelbase != null && wheelbase.IsConnected) ? snap : null;

            // Build the read-only Control Mapper snapshot first so it can be embedded
            // inside the report's code fence as a trailing feature section (not dangling
            // after it). It lets a user confirm, on their own hardware, whether the stock
            // Fanatec provider identifies their base (variant non-null => FanaBridge is
            // masked) or not (variant null => FanaBridge fills the gap). Uses a throwaway
            // bridge when the feature is off so the diagnostic is always available; it
            // only reads, never registers.
            string controlMapperSection;
            try
            {
                var bridge = _controlMapper.Bridge ?? new ControlMapperBridge();
                controlMapperSection = bridge.DescribeResolution(PluginManager, cmSnap);
            }
            catch (Exception ex)
            {
                controlMapperSection = "Control Mapper integration (diagnostic)" + Environment.NewLine
                    + "  diagnostic error: " + ex.Message;
            }

            // ITM display lifecycle state + co-driver detection — the flaky-display
            // context a report is usually filed about.
            string itmSection = null;
            var itmStatus = GetItmStatus(isConnected);
            if (itmStatus != null)
            {
                itmSection = "ITM display" + Environment.NewLine
                    + "  State:     " + itmStatus;
                if (snap?.ItmHeldBack != true)
                    itmSection += Environment.NewLine
                        + "  Co-driver: " + (ItmCoDriverWarning ?? "none detected (Fanatec app/service not running)");
            }

            // The probe sends to the device, which a hardware test has to itself.
            string probeHeld = HardwareTestActive
                ? "a hardware test is running; copy the debug info again when it has finished"
                : null;

            var report = DiagnosticsReport.Build(
                wheelbase, snap, lastRawReport, isConnected, GetStatusDetail(isConnected),
                BuildIdentity.Full, controlMapperSection, itmSection, probeHeld);

            return report;
        }

        /// <summary>
        /// Persists the current <see cref="Settings"/> to SimHub's storage.
        /// Called from the settings UI when profile overrides change.
        /// </summary>
        public void SaveSettings()
        {
            this.SaveCommonSettings("FanaBridgeSettings", Settings);
        }

        public System.Windows.Controls.Control GetWPFSettingsControl(PluginManager pluginManager)
        {
            return new SettingsControl(this);
        }

        private bool TryConnect()
        {
            try
            {
                bool connected;
                if (Settings.ProductIdOverride != 0)
                {
                    SimHub.Logging.Current.Info($"FanaBridge: Using PID override 0x{Settings.ProductIdOverride:X4}");
                    connected = _wheelbase.Connect(Settings.ProductIdOverride);
                }
                else
                {
                    connected = _wheelbase.AutoConnect();
                }

                if (!connected)
                    return false;

                var snap = _wheelbase.Snapshot;
                SimHub.Logging.Current.Info($"FanaBridge: Connected to {snap.ProductName} (PID 0x{snap.ProductId:X4})");
                return true;
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn($"FanaBridge: Connection failed: {ex.Message}");
                return false;
            }
        }
    }
}
