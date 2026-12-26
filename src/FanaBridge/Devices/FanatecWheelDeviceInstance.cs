using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using FanaBridge;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Display.Session;
using FanaBridge.Core.Leds;
using FanaBridge.Display;
using FanaBridge.Display.Drivers;
using FanaBridge.HardwareTest;
using FanaBridge.Leds;
using FanaBridge.Settings;
using FanaBridge.UI.Devices;
using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.Devices;
using SimHub.Plugins.OutputPlugins.GraphicalDash.LedModules;

namespace FanaBridge.Devices
{
    /// <summary>
    /// DeviceInstance for a specific Fanatec wheel type.
    ///
    /// Owns a single <c>LedModuleSettings</c> that handles all LED types
    /// (Rev, Flag, Button/Encoder) through the unified <c>FanatecLedDriver</c>.
    /// All LEDs appear under a single "LEDs" tab in SimHub's LED Editor.
    ///
    /// Provides the native SimHub LED profile editor, settings persistence,
    /// brightness controls, and the full .shdevice export structure.
    ///
    /// Does NOT own hardware — delegates to the shared FanatecPlugin singleton
    /// for all HID access. Reports Connected only when the singleton's
    /// current wheel identity matches this instance's wheel type.
    /// </summary>
    public class FanatecWheelDeviceInstance : DeviceInstance, INotifyPropertyChanged
    {
        private readonly DeviceConfig _config;

        // Built at construction from registered capabilities, never runtime
        // state — the lifecycle doc explains why that is load-bearing.
        private readonly IFanatecLedModuleHost _ledHost;
        private readonly FanatecDeviceSettings _settings;
        private readonly IDevicePanelFactory _panels;

        // Whether SimHub has taken ownership of this device. Until it has, a
        // failure means the instance is abandoned without End() ever running,
        // so it has to clean up after itself (see GuardBeforePublication).
        private bool _published;

        // Display manager — null when the wheel has no display.
        private FanatecDisplayDriver _displayManager;

        // ITM display driver — null until a wheel with an ITM display is driven.
        // Volatile so SimHub action callbacks on other threads read a safely published driver.
        private volatile ItmDisplayDriver _itmDisplay;

        // Follows the tuning-menu button for ITM Recovery, on an input reader thread of its own.
        private readonly DisplayButtonFollower _displayButton;
        private readonly Func<bool?> _displayButtonTouched;
        private readonly Action<long> _displayButtonPushRead;

        // Follows the tuning menu on basic OLED wheels using built-in logo screens
        // so periodic 0x50 refreshes pause while the menu is open and repaint on close.
        private readonly TuningMenuFollower _tuningMenu;
        // The display id the ITM driver was built against; an override changing
        // it hot-swaps the driver (deviceId is a ctor-fixed value).
        private byte _itmDeviceId;
        private bool _itmWasRunning;
        // The basic display, brought into view by ITM going off for want of a game,
        // has been marked for blanking.
        private bool _itmIdleRevealNoted;
        private bool _itmErrorLogged;
        // Wheel-change edge detection (polled — no event subscription that could
        // outlive a plugin generation, see issue #37). A wheel/hub/module change
        // resets the display cold with no trace on the ITM channel, so the ITM
        // lifecycle must restart from bring-up.
        private int _itmWheelChangeCount;
        // True once the 7-segment display (the legacy page on ITM wheels) has been
        // blanked after switching to mode "None", so it is cleared once on the
        // transition rather than every frame.
        private bool _legacyBlanked;
        // Tracks the settings page's display test so the handback edge (test just
        // ended) can blank the residue and reset the driver's value latches.
        private bool _displayTestWasActive;

        // Track connection state transitions for cleanup on disconnect.
        private bool _wasConnected;

        // The base this device last drove, kept after it stops: an ITM gate-on it
        // still owes is owed to that base and no other. Under _outputGate.
        private BaseIdentity _drivenBase;

        // Serializes hardware output against teardown: a frame that captured a
        // generation being finalized must not draw after BlankOutput ran.
        private readonly object _outputGate = new object();

        // Registered once with the plugin so it can read this device's display name
        // for the Control Mapper integration. Lazy (in DataUpdate) so it doesn't
        // depend on construction-vs-plugin-Init ordering.
        private bool _registeredWithPlugin;

        // The plugin generation the cached drivers were built against. SimHub
        // keeps DeviceInstances alive across in-process plugin manager restarts,
        // but FanatecPlugin can still be replaced (e.g. disabled then re-enabled)
        // — after which the drivers above hold encoders bound to a disposed
        // transport (issue #37). When Instance no longer matches, the drivers
        // are dropped/rebuilt against the current generation.
        private FanatecPlugin _boundPlugin;

        // Test seam for the issue-#37 generation matrix: resolves the current
        // plugin generation everywhere this class would read the singleton.
        // Production keeps the default; tests substitute plugin generations to
        // drive the null→A, A→A, A→B, and connected→scanning transitions.
        internal Func<FanatecPlugin> PluginResolver = () => FanatecPlugin.Instance;

        // Test seams for deterministic basic-OLED tuning-menu tracking without hardware.
        internal Func<object, Core.Transport.ButtonPlace?> LocateTuningButtonForTest;
        internal Func<object, Core.Transport.AxisPlace?> LocateClutchAxisForTest;
        internal Func<object, Action<byte[], int>, Core.Transport.IInputWatch> WatchCol01ForTest;
        internal Func<long> TuningClockForTest;
        internal Func<DateTime> DisplayClockForTest;
        /// <summary>Test hook: the generation the cached drivers were built against.</summary>
        internal FanatecPlugin BoundPluginForTest => _boundPlugin;

        /// <summary>Test hook: this device's settings owner.</summary>
        internal FanatecDeviceSettings SettingsForTest => _settings;

        internal ItmDisplayDriver ItmDisplayForTest => _itmDisplay;

        /// <summary>
        /// For tests: runs in <see cref="End"/> once it has looked for a
        /// hardware test and before it sends anything, so a test can have one
        /// start in between.
        /// </summary>
        internal Action EndLookedForALoanForTest { get; set; }

        // ITM status snapshot for the Device Status panel / diagnostics. Composed on the
        // DataUpdate thread (under _outputGate; the lifecycle itself is serialized by
        // ItmSession.Sync) and read from the UI's DispatcherTimer — a volatile string
        // hand-off instead of cross-thread reads of live state-machine fields. Refreshed
        // on state/sync changes plus a coarse 1 s tick (the Unavailable line carries a
        // retry countdown).
        private volatile string _itmStatusSnapshot;
        private ItmLifecycleState _itmSnapState;
        private int _itmSnapGen;
        private int _itmSnapTick;

        private void PublishItmStatusSnapshot(ItmLifecycleState state)
        {
            int gen = _itmDisplay.Lifecycle.SyncGeneration;
            int tick = Environment.TickCount;
            // Wrap-safe elapsed check: Environment.TickCount rolls to int.MinValue every ~24.9
            // days (and net48 has no TickCount64), so measure the delta as an unsigned difference
            // — correct across the wrap, and it never throws even under a checked-arithmetic build.
            if (_itmStatusSnapshot != null && state == _itmSnapState && gen == _itmSnapGen
                && unchecked((uint)(tick - _itmSnapTick)) < 1000)
                return;
            _itmSnapState = state;
            _itmSnapGen = gen;
            _itmSnapTick = tick;
            _itmStatusSnapshot = _itmDisplay.Lifecycle.Describe();
        }

        /// <summary>
        /// The ITM lifecycle status line for the Device Status panel, or null when this
        /// instance isn't driving an ITM display. Safe to read from any thread.
        /// </summary>
        internal string ItmStatusDescription => _itmDisplay == null ? null : _itmStatusSnapshot;

        internal void RequestItmNextPage()
        {
            var driver = _itmDisplay;
            if (driver != null && _itmStatusSnapshot != null)
                driver.RequestNextPage();
        }

        internal void RequestItmPreviousPage()
        {
            var driver = _itmDisplay;
            if (driver != null && _itmStatusSnapshot != null)
                driver.RequestPreviousPage();
        }

        internal void RequestItmPage(Core.Display.Protocol.ItmPage page)
        {
            var driver = _itmDisplay;
            if (driver != null && _itmStatusSnapshot != null)
                driver.RequestPage(page);
        }

        /// <summary>The registration config this device was built from.</summary>
        internal DeviceConfig Config => _config;

        public FanatecWheelDeviceInstance(DeviceConfig config)
            : this(config, null, null)
        {
        }

        /// <summary>
        /// Builds the device, its LED editor and its settings owner — from
        /// registered capabilities only; nothing here touches hardware or the
        /// plugin singleton (see the lifecycle doc, "Building it up front").
        /// </summary>
        internal FanatecWheelDeviceInstance(
            DeviceConfig config,
            IDevicePanelFactory panels,
            IFanatecLedModuleHost ledHost)
        {
            _config = config;
            _panels = panels;

            _ledHost = ledHost ?? CreateLedHost(config);
            _settings = new FanatecDeviceSettings(config, _ledHost);
            _settings.Changed += OnSettingsChanged;
            _powerOnWanted = PowerOnWanted(_settings.Current.ButtonLighting);

            _displayButton = new DisplayButtonFollower(
                transport => (transport as Core.Transport.FanatecTransport)
                    ?.LocateCol01Button(DisplayButtonTracker.TuningMenuButton),
                (transport, onReport) => (transport as Core.Transport.FanatecTransport)?.WatchCol01Input(onReport),
                () => Core.Transport.ReportClock.NowMs,
                message => SimHub.Logging.Current.Info("FanaBridge: " + message));
            _displayButtonTouched = _displayButton.Touched;
            _displayButtonPushRead = _displayButton.OnPushHandling;

            _tuningMenu = new TuningMenuFollower(
                transport => LocateTuningButtonForTest != null
                    ? LocateTuningButtonForTest(transport)
                    : (transport as Core.Transport.FanatecTransport)
                        ?.LocateCol01Button(DisplayButtonTracker.TuningMenuButton),
                (transport, onReport) => WatchCol01ForTest != null
                    ? WatchCol01ForTest(transport, onReport)
                    : (transport as Core.Transport.FanatecTransport)?.WatchCol01Input(onReport),
                (transport, onReport) => transport is Core.Transport.FanatecTransport ft
                    ? ft.TapLiveTuningReports(onReport)
                    : (transport as Core.Transport.IDeviceTransport)?.TuningReports.Tap(onReport),
                () => TuningClockForTest != null ? TuningClockForTest() : Core.Transport.ReportClock.NowMs,
                () => PluginResolver()?.Tuning?.IsHostOperationActive == true,
                message => SimHub.Logging.Current.Info("FanaBridge: " + message),
                locateClutchAxis: transport => LocateClutchAxisForTest != null
                    ? LocateClutchAxisForTest(transport)
                    : (transport as Core.Transport.FanatecTransport)?.LocateCol01Axis16(
                        Core.Display.Session.TuningMenuTracker.GenericDesktopUsagePage,
                        Core.Display.Session.TuningMenuTracker.ClutchAxisUsageY));

            // Everything SimHub raises has to reach subscribers of the hiding
            // event, or a device that hides one property would go quiet on all
            // the others. Self-referential, so it cannot keep this alive.
            base.PropertyChanged += ForwardBaseNotification;
        }

        private IFanatecLedModuleHost CreateLedHost(DeviceConfig config)
        {
            if (config.Capabilities.AllLedCount == 0)
                return new NoLedModuleHost();

            // The Base lighting section is built when the LEDs tab is, by which
            // time this device's settings exist.
            return new FanatecLedModuleHost(
                config, () => PluginResolver(), ResolveCurrentCapabilities,
                () => _panels?.CreateButtonLightingSection(_settings, _config, GetPowerOnLightingStatus));
        }

        // Display settings need no listener: each frame reads the current ones.
        private void OnSettingsChanged(object sender, EventArgs e) => NotePowerOnLightingEdit();

        // ── Wheel power-on lighting ──────────────────────────────────────

        // How long the lighting has to stay unchanged before it is saved, so
        // working through the editor writes to the wheel once, not per click.
        internal TimeSpan PowerOnLightingSaveDelay { get; set; } = TimeSpan.FromSeconds(1.5);

        // After a save the wheel didn't take, how long to wait before trying again.
        internal TimeSpan PowerOnLightingRetryDelay { get; set; } = TimeSpan.FromSeconds(10);

        // What the user last asked the wheel to power on with, and when that
        // changed. Frame thread and settings listeners both touch these.
        private readonly object _powerOnGate = new object();
        private string _powerOnWanted;
        private DateTime _powerOnEditedAt = DateTime.MinValue;
        private DateTime _powerOnFailedAt = DateTime.MinValue;

        // Restarts the save delay when what the wheel should power on with
        // changes. Recording that it was saved doesn't count.
        private void NotePowerOnLightingEdit()
        {
            string wanted = PowerOnWanted(_settings.Current.ButtonLighting);
            lock (_powerOnGate)
            {
                if (wanted == _powerOnWanted)
                    return;
                _powerOnWanted = wanted;
                _powerOnEditedAt = DateTime.UtcNow;
            }
        }

        private static string PowerOnWanted(ButtonLightingSettings lighting) =>
            lighting.OnExit + "|" + string.Join(",", lighting.Colors ?? new string[0]) +
            "|" + string.Join(",", lighting.Brightness ?? new int?[0]);

        /// <summary>
        /// Saves the button lighting the user chose as this wheel's power-on
        /// lighting when the wheel doesn't have it yet: after the user changes
        /// it, and once on a wheel FanaBridge has never saved it to. Runs from
        /// the frame, so only while this device's own wheel is attached.
        /// </summary>
        private void SavePowerOnLightingIfNeeded(FanatecPlugin plugin, WheelCapabilities caps)
        {
            if (_settings.IsFaulted || !ButtonLighting.AppliesTo(caps) || plugin.Leds == null)
                return;

            var lighting = _settings.Current.ButtonLighting;
            var colors = lighting.PowerOnColors(caps.Profile);
            string signature = ButtonLighting.PowerOnSignature(caps, colors);
            if (signature == lighting.SavedToWheel)
                return;

            var now = DateTime.UtcNow;
            lock (_powerOnGate)
            {
                if (now - _powerOnEditedAt < PowerOnLightingSaveDelay
                    || now - _powerOnFailedAt < PowerOnLightingRetryDelay)
                    return;
            }

            // The frame checked the wheel when it started; a save is persistent,
            // so check again that this device's wheel is still the one attached.
            if (!IsAttached(plugin, _config))
                return;

            bool ok = ButtonLighting.Save(plugin.Leds, caps, colors);
            SimHub.Logging.Current.Info(
                "FanatecWheelDeviceInstance[" + _config.Capabilities.Name + "]: saving the button lighting " +
                "as the wheel's power-on lighting " + (ok ? "succeeded" : "was not delivered"));

            // A saved report also shows live, and SimHub's next frame is
            // skipped when it hasn't changed, so ask for it to be drawn again.
            _ledHost.RepaintNextFrame();

            // Recorded on the current settings, which the user may have changed
            // meanwhile. A failed save may still have saved part of it, so what
            // the wheel has is then unknown, and the next attempt saves again.
            _settings.RecordSavedToWheel(ok ? signature : null);
            if (!ok)
            {
                lock (_powerOnGate)
                    _powerOnFailedAt = now;
            }
        }

        /// <summary>
        /// Whether the wheel has the power-on lighting the user chose, as far
        /// as FanaBridge knows (it can't read the wheel back), and if not,
        /// whether it's about to get it.
        /// </summary>
        internal PowerOnLightingStatus GetPowerOnLightingStatus()
        {
            var caps = ResolveCurrentCapabilities();
            if (!ButtonLighting.AppliesTo(caps))
                caps = _config.Capabilities;
            var lighting = _settings.Current.ButtonLighting;
            if (lighting.SavedToWheel == ButtonLighting.PowerOnSignature(caps, lighting.PowerOnColors(caps.Profile)))
                return PowerOnLightingStatus.Saved;

            // Only saved while the device is switched on and its settings are sound.
            return IsAttached(PluginResolver(), _config) && ShouldBeRunning() && !_settings.IsFaulted
                ? PowerOnLightingStatus.Saving
                : PowerOnLightingStatus.WaitingForWheel;
        }

        // ── LED module setup ─────────────────────────────────────────────

        /// <summary>
        /// Resolves this descriptor's capabilities as of now, rather than as of
        /// whenever the LED module happened to be created.
        /// </summary>
        internal WheelCapabilities ResolveCurrentCapabilities()
        {
            var plugin = PluginResolver() ?? _boundPlugin;
            return plugin == null ? WheelCapabilities.None : plugin.ResolveCapsFor(_config);
        }


        /// <summary>
        /// Drops every driver bound to a previous plugin generation so it is
        /// rebuilt against the current one. The LED module itself survives
        /// (its settings and UI bindings must persist); only its driver is
        /// closed, which makes the base class re-request one via
        /// <c>FanatecLedManager.GetDriver()</c> — that path resolves the live
        /// encoders from <see cref="FanatecPlugin.Instance"/>.
        /// </summary>
        private void RebindToCurrentGeneration()
        {
            SimHub.Logging.Current.Info(
                "FanatecWheelDeviceInstance[" + _config.Capabilities.Name +
                "]: Plugin generation changed — rebinding drivers to the current hardware core");

            _ledHost.StopDriving();

            // Display/ITM drivers hold their encoder for life — recreate them
            // lazily (DataUpdate builds them on demand from the live plugin).
            _displayManager = null;
            _itmDisplay = null;
            _tuningMenu.Stop();
            // Clear the status cache the instant the driver is invalidated (not just at the
            // rebuild site) so the Device Status row can never read a disposed generation's
            // description in the window before the new driver publishes (issue #37 path).
            _itmStatusSnapshot = null;
            _itmWasRunning = false;
            _itmErrorLogged = false;
            _legacyBlanked = false;

            // Re-register with the new plugin's instance list (used by the
            // Control Mapper integration to read display names).
            _registeredWithPlugin = false;
        }

        // ── DeviceInstance overrides ─────────────────────────────────────

        public override void LoadDefaultSettings()
        {
            SimHub.Logging.Current.Info(
                "FanatecWheelDeviceInstance[" + _config.Capabilities.Name + "]: LoadDefaultSettings");

            GuardBeforePublication(_settings.LoadDefaults);
        }

        /// <summary>
        /// Whether this device is switched on <em>and</em> has something able
        /// to drive it. HIDES the base property, deliberately: WPF resolves on
        /// the runtime type (pane greys), while SimHub persists the user's real
        /// choice through the base member. Overriding would write "off" into
        /// their settings whenever the plugin was disabled. Pinned by
        /// EnabledHidingProbeTests; rationale in
        /// docs/device-settings-lifecycle.md ("Presenting availability").
        /// </summary>
        public new bool Enabled
        {
            get => base.Enabled && PluginResolver() != null;
            set
            {
                // Only WPF's toggle binding reaches this setter. A click the UI
                // refuses to show must not rewrite the stored choice.
                if (PluginResolver() != null)
                    base.Enabled = value;

                AnnounceEnabled(force: true);   // declined or no-op clicks spring back
            }
        }

        // Hides the base event as the property does: the base raises through a
        // compiler-generated member no derived class can call, and re-listing
        // the interface points WPF's subscription here. Pinned by
        // EnabledNotificationProbeTests.
        public new event PropertyChangedEventHandler PropertyChanged;

        // 1/0 once evaluated, -1 while unknown. Swapped atomically so exactly
        // one caller sees each transition: the UI thread writes it through the
        // setter while the update thread polls it every frame.
        private int _announcedEnabled = -1;

        // Named rather than a lambda so End() can unsubscribe it again.
        private void ForwardBaseNotification(object sender, PropertyChangedEventArgs e) =>
            PropertyChanged?.Invoke(this, e);

        /// <summary>
        /// Tells the UI to re-read <see cref="Enabled"/> when the answer has
        /// moved (or unconditionally, when the user just acted on it).
        /// </summary>
        private void AnnounceEnabled(bool force = false)
        {
            int now = Enabled ? 1 : 0;
            if (System.Threading.Interlocked.Exchange(ref _announcedEnabled, now) == now && !force)
                return;

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
        }

        public override DeviceState GetDeviceState()
        {
            // Never Disabled: SimHub reserves that for the user's own switch and
            // forces an enabled device claiming it back to Scanning every frame,
            // so it never settles and floods the log (see the lifecycle doc,
            // "Presenting availability").
            return IsAttached(PluginResolver(), _config) ? DeviceState.Connected : DeviceState.Scanning;
        }

        /// <summary>
        /// The attachment check shared by device state and the Add-device picker.
        /// Checks live transport health so a faulted reader sends devices to
        /// Scanning immediately, then evaluates identity and stability from one
        /// wheelbase snapshot.
        /// </summary>
        internal static bool IsAttached(FanatecPlugin plugin, DeviceConfig config)
        {
            // ARCHITECTURE: reaches into wheelbase identity fields; when the
            // peripheral model lands, bind to a peripheral snapshot instead.
            var wheelbase = plugin?.Wheelbase;
            if (wheelbase == null || !wheelbase.IsConnected)
                return false;

            return IsAttached(wheelbase.Snapshot, config);
        }

        /// <summary>
        /// Evaluates attachment against a pre-captured wheelbase snapshot.
        /// </summary>
        internal static bool IsAttached(WheelbaseSnapshot snap, DeviceConfig config)
        {
            if (snap == null || config == null || !snap.Connected)
                return false;

            // Identity still settling: don't drive a half-(re)connected wheel.
            if (!snap.IdentityStable)
                return false;

            return config.MatchesAttachment(snap.WheelDetected, snap.WheelCode, snap.ModuleCode);
        }

        /// <summary>
        /// The name of the host this device is attached through, where that doesn't carry ITM to its
        /// display, else null.
        /// </summary>
        private string ItmHeldBackBy()
        {
            // Whether or not the identity is settled: one that settles back to what it was is
            // announced to nobody, so an answer given meanwhile has to be right already.
            var snap = PluginResolver()?.Wheelbase?.Snapshot;
            return snap != null && snap.ItmHeldBack
                && _config.MatchesAttachment(snap.WheelDetected, snap.WheelCode, snap.ModuleCode)
                ? snap.Host.Name : null;
        }

        /// <summary>
        /// Produces the persisted document. Complete or throw — SimHub rewrites
        /// the file wholesale, and a throw leaves the existing file alone.
        /// </summary>
        public override JToken GetSettings(bool forTemplate, bool forDefaultSettings) =>
            _settings.Capture(forTemplate, forDefaultSettings);

        public override void SetSettings(JToken settings, bool isDefault) =>
            GuardBeforePublication(() => _settings.Apply(settings, isDefault));

        public override void Init(PluginManager pluginManager)
        {
            GuardBeforePublication(() => base.Init(pluginManager));

            // Past this point SimHub owns the instance and will call End() on it,
            // so failures no longer need to clean up here.
            _published = true;
        }

        /// <summary>
        /// Cleans up if the device fails before SimHub takes ownership of it.
        /// </summary>
        /// <remarks>
        /// SimHub builds a device, gives it its settings, initializes it, and only
        /// then adds it to its list — and it does not call End() on one that threw
        /// on the way. Since the LED host is built with the device, an instance
        /// abandoned there would keep the manager's subscription to a static event
        /// alive for the rest of the session, once per failed attempt.
        ///
        /// After publication the opposite applies: the device stays in SimHub's
        /// list, so its host must survive and simply refuse to save.
        /// </remarks>
        private void GuardBeforePublication(Action action)
        {
            if (_published)
            {
                action();
                return;
            }

            try
            {
                action();
            }
            catch
            {
                _ledHost.Dispose();
                throw;
            }
        }

        public override void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            // Generation guard: if the plugin was replaced since our drivers were
            // built, drop them so they rebuild against the current hardware core
            // (see _boundPlugin). Must run before anything below touches them.
            var currentPlugin = PluginResolver();
            if (currentPlugin != null && _boundPlugin != null
                && !ReferenceEquals(_boundPlugin, currentPlugin))
            {
                RebindToCurrentGeneration();
            }
            if (currentPlugin != null)
                _boundPlugin = currentPlugin;

            if (!_registeredWithPlugin && currentPlugin != null)
            {
                currentPlugin.RegisterDeviceInstance(this);
                _registeredWithPlugin = true;
            }

            // Nothing else tells the UI when plugin availability moves.
            AnnounceEnabled();

            // SimHub calls DataUpdate regardless of the device's own switch —
            // honouring it is our job. ShouldBeRunning() is the SDK's gate and
            // reads the base Enabled (the user's real choice).
            bool switchedOn = ShouldBeRunning();

            // Capture the wheelbase and one immutable snapshot for this frame so
            // attachment state, capabilities, and wheel-change counter all agree.
            var wheelbase = currentPlugin?.Wheelbase;
            bool transportConnected = wheelbase != null && wheelbase.IsConnected;
            var snap = wheelbase?.Snapshot;

            bool isConnected = switchedOn && transportConnected && IsAttached(snap, _config);

            // A hardware test has the base (docs/hardware-testing.md).
            bool lentToTest = currentPlugin != null && currentPlugin.HardwareTestActive;

            // The LEDs tab badge: hidden while nothing can drive the device;
            // connected state pushed because the module only refreshes its own
            // copy while driving output — exactly when it can't notice a loss.
            _ledHost.SetStatus(
                canDrive: switchedOn && currentPlugin != null,
                connected: isConnected && !lentToTest);

            // The plugin stopped and blanked this device when it lent the base,
            // and nothing here may send until it is handed back: not a frame,
            // and not the stop a lost connection would run. Output restarts by
            // itself on the first frame afterwards, as it does after a reconnect.
            if (lentToTest)
                return;

            // The stop a lost connection runs is serialized by the output gate,
            // as a frame's drawing is, so a hardware test's hand-over (which
            // takes the gate to stop each device) never finds one half-way
            // through stopping itself.
            lock (_outputGate)
            {
                // Lent since the top of the frame: the hand-over stops this
                // device, or already has. The edge is left for it.
                if (currentPlugin != null && currentPlugin.HardwareTestActive)
                    return;

                // Edge recorded before acting, so a throwing teardown can't re-arm it.
                bool lostConnection = _wasConnected && !isConnected;
                // Which base this device drives, and so switches ITM off on.
                // When a different base appears, discard any unfulfilled ITM
                // driver from the earlier base before adopting the new one so
                // an earlier gate-on obligation can never inherit the new base.
                if (isConnected)
                {
                    if (_drivenBase == null)
                    {
                        _drivenBase = BaseIdentity.Of(wheelbase);
                    }
                    else if (_drivenBase.Compare(wheelbase) == BaseMatch.Different)
                    {
                        if (_itmDisplay != null)
                        {
                            _itmDisplay.Stop();
                            _itmDisplay = null;
                            _displayButton.Stop();
                            _itmWasRunning = false;
                            _itmStatusSnapshot = null;
                            _itmErrorLogged = false;
                        }
                        _drivenBase = BaseIdentity.Of(wheelbase);
                    }
                }
                _wasConnected = isConnected;

                if (lostConnection)
                {
                    SimHub.Logging.Current.Info(
                        "FanatecWheelDeviceInstance[" + _config.Capabilities.Name +
                        "]: " + (switchedOn ? "Lost connection" : "Switched off"));

                    try
                    {
                        // A live transport that no longer has this wheel on it — or is
                        // now a different wheelbase with the same wheel — is where ITM
                        // must not be switched back on. Nor is it through a host known
                        // not to carry ITM, whether or not its transport still lives.
                        bool sameBase = wheelbase == null || _drivenBase?.Compare(wheelbase) != BaseMatch.Different;
                        bool wheelHasIt = snap?.Host.CarriesItm != false && (!transportConnected || IsAttached(snap, _config));
                        StopDrivingHardware(restoreItm: wheelHasIt && sameBase);
                    }
                    catch (Exception ex)
                    {
                        LogCleanupFailure("stopping output on disconnect", ex);
                    }
                }
            }

            if (!isConnected)
                return;

            lock (_outputGate)
            {
                // Unpublished since the top of the frame: whoever unpublished it
                // blanks the wheel, and this frame must not relight it.
                if (!ReferenceEquals(PluginResolver(), currentPlugin))
                    return;

                // Lent to a hardware test since the top of the frame: the
                // hand-over has stopped this device, or is waiting on this gate
                // to, and either way this frame must not draw.
                if (currentPlugin.HardwareTestActive)
                    return;

                DriveHardware(currentPlugin, wheelbase, snap, ref data);
            }
        }

        /// <summary>
        /// One frame of display/ITM/LED output, driven from the frame's captured
        /// generation and wheelbase snapshot. Callers hold <see cref="_outputGate"/>.
        /// </summary>
        private void DriveHardware(
            FanatecPlugin plugin, FanatecWheelbase wheelbase, WheelbaseSnapshot snap, ref GameData data)
        {
            var device = wheelbase.Transport;
            if (device == null || !device.IsConnected)
                return;

            // While the wizard is probing hardware, suspend all output so
            // SimHub's per-frame LED writes don't overwrite the test signals.
            if (plugin.WizardActive)
                return;

            // One set of display settings for the whole frame, read once and
            // never changed in place, so both display drivers work from values
            // that were stored together. The owner's lock is held only for the
            // read, not while anything is sent to the wheel.
            var display = _settings.Current.Display;

            // ── Display ──────────────────────────────────────────────────
            // Resolve THIS descriptor's caps override-aware from the frame's
            // snapshot — shared by both display and LED paths so a mid-frame
            // profile refresh or wheel swap cannot split them.
            var frameCaps = FanatecPlugin.ResolveCapsFor(_config, snap);
            // An ITM display the host doesn't carry ITM to is driven as a basic one.
            var displayType = snap.ItmHeldBack ? DisplayType.Basic : frameCaps.Display;

            // While the settings page's display test owns the 7-segment display,
            // skip the legacy col01 drive so the test text isn't overwritten each
            // frame (LEDs and the col03 ITM display are unaffected). On handback,
            // the driver is told here, ahead of anything below that can fail, so
            // it repaints (or blanks & releases in mode "None" / no-display) the
            // next time it runs.
            bool displayTest = plugin.DisplayTestActive;
            if (!displayTest && _displayTestWasActive)
            {
                _displayManager?.OnDisplayTestEnded();
                _legacyBlanked = false;
            }
            _displayTestWasActive = displayTest;

            // Follow the tuning menu only on basic OLED wheels that actually use a
            // built-in logo screen (in-game or idle), so no extra col01 handle is
            // opened for 7-segment or non-logo configurations. Include WheelChangeCount
            // so reseating the same wheel starts a fresh tracker.
            _tuningMenu.Follow(
                frameCaps.HasLogoScreens && UsesBuiltInLogo(display),
                device,
                snap.WheelCode + "/" + snap.ModuleCode + "#" + snap.WheelChangeCount);

            // Switched away from ITM (e.g. override to a basic-display profile,
            // or capabilities went empty after deleting the wheel's last profile):
            // stop the session so the next Itm selection re-runs bring-up. By
            // choice we leave the OLED on its last frame (matching existing
            // switch-away-from-ITM behavior and avoiding persistent SetItmMode(false))
            // rather than issuing DisplayReset.
            if (displayType != DisplayType.Itm && _itmDisplay != null)
            {
                // ITM off on the wheel because of us: nothing else would switch it back on,
                // so the stopped driver is kept until the wheel has taken the gate-on
                // (unless the wheel or wheelbase is no longer the one we switched ITM off on).
                bool settled = !ItmSwitchIsStillOurs() || _itmDisplay.RestoreItmIfOwed() || !_itmDisplay.ItmRestoreOwed;
                _itmDisplay.Stop();
                _displayButton.Stop();
                _itmWasRunning = false;
                _itmStatusSnapshot = null;   // stop routing page actions to it
                _itmErrorLogged = false;
                if (settled)
                    _itmDisplay = null;
            }

            if (displayType == DisplayType.Itm)
            {
                // Override retargeted the ITM display id — the driver's deviceId
                // is ctor-fixed, so hot-swap it like the LED pipeline does.
                if (_itmDisplay != null && _itmDeviceId != frameCaps.ItmDeviceId)
                {
                    _itmDisplay.Stop();
                    _itmDisplay = null;
                    SimHub.Logging.Current.Info(
                        "FanatecWheelDeviceInstance[" + _config.Capabilities.Name +
                        "]: ITM display id changed (" + _itmDeviceId + " → " +
                        frameCaps.ItmDeviceId + ") — rebuilding ITM driver");
                }
                if (_itmDisplay == null)
                {
                    _itmDeviceId = frameCaps.ItmDeviceId;
                    // On the connection's ITM session: every device driving a display
                    // through this wheelbase sends through it and gets its replies from
                    // it. What this display queues there is sent only on its own update.
                    _itmDisplay = new ItmDisplayDriver(plugin.ItmSession,
                        log: msg => SimHub.Logging.Current.Info("FanaBridge: " + msg),
                        deviceId: _itmDeviceId);
                    _itmDisplay.Lifecycle.VendorServiceAgeMs = plugin.FanatecServiceAgeMs;
                    // Baseline the wheel-change counter at creation — the driver is starting
                    // cold anyway, so changes before this point are already accounted for.
                    _itmWheelChangeCount = snap.WheelChangeCount;
                    // Drop any status snapshot cached from a disposed generation's controller,
                    // so the Device Status row never shows the old controller's description
                    // (a plugin-generation rebind or a display-id change rebuilds the driver here).
                    _itmStatusSnapshot = null;
                    SimHub.Logging.Current.Info(
                        "FanatecWheelDeviceInstance[" + _config.Capabilities.Name + "]: Created ITM display driver");
                }

                // Guard the ITM/legacy display work: an exception here (firmware quirk,
                // transport hiccup) must not skip the LED update further down this same
                // DataUpdate call. Log the first failure, then stay quiet to avoid spam.
                try
                {
                    _itmDisplay.Enabled = display.ItmEnabled;
                    if (display.ItmEnabled)
                        _itmDisplay.Start();   // idempotent — re-arms bring-up after a disconnect
                    _itmDisplay.ShowLapTotal = display.ItmShowLapTotal;
                    _itmDisplay.ShowPositionTotal = display.ItmShowPositionTotal;
                    _itmDisplay.ShowClassPosition = display.ItmShowClassPosition;
                    _itmDisplay.DefaultPage = display.ItmDefaultPage;
                    _itmDisplay.KeepOnDuringGame = display.ItmKeepOnDuringGame;
                    // Only ITM Recovery asks whose drop it was. The tuning-menu button changes
                    // pages on the wheel and module displays (id 3), not the base's or Bentley's.
                    bool followButton = _displayButton.Follow(
                        display.ItmKeepOnDuringGame && frameCaps.ItmDeviceId == 3,
                        device, snap.WheelCode + "/" + snap.ModuleCode);
                    _itmDisplay.Lifecycle.DisplayButtonTouched = followButton ? _displayButtonTouched : null;
                    _itmDisplay.Lifecycle.PushReadAt = followButton ? _displayButtonPushRead : null;
                    _itmDisplay.IdleDisplayMode = display.IdleDisplayMode;
                    _itmDisplay.IdleDisplayMinutes = display.IdleDisplayMinutes;

                    // A wheel/hub/module change (identity layer, FF 08) resets the display to
                    // a cold state that is invisible on the ITM channel — restart the ITM
                    // lifecycle from bring-up. Polled via the monotonic counter.
                    int wheelChanges = snap.WheelChangeCount;
                    if (wheelChanges != _itmWheelChangeCount)
                    {
                        _itmWheelChangeCount = wheelChanges;
                        _itmDisplay.OnWheelChanged();
                        // A hot-swap fully cold-restarts the lifecycle — re-arm the one-shot
                        // "ITM enabled" log so the re-sync on the new wheel gets a fresh
                        // confirmation line (swaps are infrequent, so no reconnect-loop noise).
                        _itmWasRunning = false;
                    }

                    // Have the session read the firmware's pushed ITM subscription reports
                    // (col03-IN) and hand this display its own, so it follows the page the
                    // wheel button selects. Read here, on this device's thread: the plugin
                    // update thread does no ITM work.
                    _itmDisplay.ReadReplies();

                    if (!_itmDisplay.WaitingForGame)
                        _itmIdleRevealNoted = false;
                    _itmDisplay.Update(data);

                    // Log the FIRST bring-up completing per connection, so hardware
                    // verification can confirm from the SimHub log that ITM went live.
                    // Sticky until disconnect: IsRunning legitimately flaps through page
                    // switches, game exits, and recoveries (the controller logs those
                    // itself), and re-firing here would read as a reconnect loop.
                    if (_itmDisplay.IsRunning && !_itmWasRunning)
                    {
                        _itmWasRunning = true;
                        SimHub.Logging.Current.Info(
                            "FanatecWheelDeviceInstance[" + _config.Capabilities.Name +
                            "]: ITM enabled — following firmware subscriptions");
                    }

                    // While the display is failing (recovery ladder / unavailable), run the
                    // TTL-cached co-driver probe so its detection edge lands in the session
                    // log next to the failure it may explain — not only while the settings
                    // tab happens to be open.
                    var itmState = _itmDisplay.Lifecycle.State;
                    if (itmState == ItmLifecycleState.Recovery || itmState == ItmLifecycleState.Unavailable)
                        plugin.ProbeItmCoDriver();

                    PublishItmStatusSnapshot(itmState);

                    // Optionally also drive the legacy 7-segment gear/speed over col01. On an
                    // ITM OLED (e.g. PBME) the firmware renders this on its legacy page. This
                    // adds col01 traffic interleaved with col03 ITM, which can destabilise the
                    // firmware under load, so it is opt-in — the Screen page's legacy page
                    // checkbox, stored as mode "None" when it is off.
                    //
                    // ITM going off for want of a game brings the basic display into view
                    // with whatever was last written to it, by anyone: have it blanked.
                    if (_itmDisplay.WaitingForGame && !_itmIdleRevealNoted && _displayManager != null)
                    {
                        _itmIdleRevealNoted = true;
                        _displayManager.OnUnknownContentRevealed();
                    }
                    UpdateSegmentDisplay(plugin, data, display, frameCaps.HasLogoScreens, displayTest);
                }
                catch (Exception ex)
                {
                    if (!_itmErrorLogged)
                    {
                        _itmErrorLogged = true;
                        SimHub.Logging.Current.Error(
                            "FanatecWheelDeviceInstance[" + _config.Capabilities.Name +
                            "]: ITM display update failed (LEDs unaffected): " + ex);
                    }
                }
            }
            else if (displayType != DisplayType.None)
            {
                // Same drive (and mode-"None" gate) as the ITM legacy page: "None"
                // stops all display writes so another application can own the screen
                // while FanaBridge keeps driving the LEDs.
                UpdateSegmentDisplay(plugin, data, display, frameCaps.HasLogoScreens, displayTest);
            }
            else
            {
                // Capabilities dropped the display (e.g. last profile deleted or
                // overridden to a no-display profile): blank the 7-segment display
                // once and release ownership so it isn't left frozen on stale text.
                BlankAndReleaseSegmentDisplay(plugin, displayTest);
            }

            // ── LEDs ─────────────────────────────────────────────────────
            // Hot-swap (or stop) the driver if the active profile changed —
            // including when capabilities go empty after profile deletion.
            _ledHost.HotSwapIfNeeded(frameCaps);

            // Settings the module could not fully take leave it partially
            // populated, so driving LEDs from it would show something the user
            // never chose. Output resumes once a later load or a reset makes it
            // trustworthy again -- the same condition that unblocks saving.
            // Also skip Display() when live capabilities have no LEDs (deleted
            // profile or bare override) so output stays stopped.
            if (!_settings.IsFaulted && frameCaps.AllLedCount > 0)
            {
                _ledHost.Display();
                SavePowerOnLightingIfNeeded(plugin, frameCaps);
            }
        }

        /// <summary>
        /// Stops driving the wheel and darkens it. Blanks unconditionally: a
        /// write at a gone transport quietly fails, and unconditional blanking
        /// is what keeps teardown correct from either racer (see the lifecycle
        /// doc, "Teardown ordering").
        /// </summary>
        // A display test seen running leaves its text up until the driver is
        // told it ended, which a device that stops being driven never is.
        private bool DisplayNeedsExitBlank =>
            _displayManager != null
            && (_displayTestWasActive || (_displayManager.HasActiveContent && !_legacyBlanked));

        // A live transport that now carries another wheel, or is another base with
        // the same wheel on it, is the one place ITM must not be switched back on:
        // the switch there is not the one this device turned. Where the host doesn't
        // carry ITM, this device never turned one.
        private bool ItmSwitchIsStillOurs()
        {
            var wheelbase = _boundPlugin?.Wheelbase;
            if (wheelbase == null) return true;
            var snap = wheelbase.Snapshot;
            if (!snap.Host.CarriesItm) return false;
            if (!wheelbase.IsConnected) return true;
            return IsAttached(snap, _config)
                && _drivenBase?.Compare(wheelbase) != BaseMatch.Different;
        }

        private void StopDrivingHardware(bool restoreItm)
        {
            try
            {
                _ledHost.StopDriving();

                // Skip the display blank when nothing is ours on the display (mode
                // "None" while in-game, already blanked/released, or idle-off) — on an
                // identity transition the transport may still be live.
                if (DisplayNeedsExitBlank)
                    _displayManager.Clear();
                // ITM switched off by us (until the next game, or part-way through a bring-up)
                // would otherwise stay off: the wheel keeps that switch, and nothing is left
                // running to turn it back on.
                if (restoreItm)
                    _itmDisplay?.RestoreItmIfOwed();
            }
            finally
            {
                _itmStatusSnapshot = null;   // stop routing actions / don't show a stale ITM row while disconnected
                try { _itmDisplay?.Stop(); }
                catch (Exception ex) { LogCleanupFailure("stopping the ITM display", ex); }

                try { _displayButton.Stop(); }
                catch (Exception ex) { LogCleanupFailure("stopping the display button follower", ex); }

                try { _tuningMenu.Stop(); }
                catch (Exception ex) { LogCleanupFailure("stopping the tuning menu follower", ex); }

                _itmWasRunning = false;
                // Reset the one-shot error latch so a reconnect can log again. Leave
                // _legacyBlanked intact: a display already blanked and released must
                // stay released across disable/re-enable and End() (UpdateSegmentDisplay
                // resets it once active display driving resumes).
                _itmErrorLogged = false;
            }
        }

        /// <summary>
        /// Darkens this device on the plugin's way out, while its transport is
        /// still alive. See docs/device-settings-lifecycle.md for the teardown
        /// ordering this participates in.
        /// </summary>
        internal void BlankOutput()
        {
            // The gate waits out a frame already drawing, so the blank always
            // lands after the last lit write.
            lock (_outputGate)
            {
                // Skip devices that were not being driven: nothing is lit, and
                // teardown should not pay their drivers' bounded refresh wait.
                if (!_wasConnected)
                    return;

                _wasConnected = false;

                try
                {
                    StopDrivingHardware(restoreItm: ItmSwitchIsStillOurs());
                }
                catch (Exception ex)
                {
                    LogCleanupFailure("blanking output", ex);
                }
            }
        }

        internal static bool UsesBuiltInLogo(DisplaySettings settings)
        {
            if (settings == null) return false;
            return settings.DisplayMode == DisplaySettings.ModeLogo
                || settings.DisplayMode == DisplaySettings.ModeLogoInverted
                || settings.IdleDisplayMode == DisplaySettings.IdleModeLogo
                || settings.IdleDisplayMode == DisplaySettings.IdleModeLogoInverted;
        }

        /// <summary>
        /// Returns once no frame of this device is in the middle of its
        /// hardware work: a frame drawing, or stopping the device because its
        /// wheel went, finishes first. For a hardware test's hand-over, which
        /// sets <see cref="FanatecPlugin.HardwareTestActive"/> beforehand, so
        /// no frame starts that work again afterwards.
        /// </summary>
        /// <returns>False when a frame was still at it after <paramref name="timeoutMs"/>.</returns>
        internal bool WaitForFrameInFlight(int timeoutMs)
        {
            if (!System.Threading.Monitor.TryEnter(_outputGate, Math.Max(0, timeoutMs))) return false;
            System.Threading.Monitor.Exit(_outputGate);
            return true;
        }

        /// <summary>
        /// Drives the 7-segment / basic OLED display (the legacy page on ITM wheels).
        /// Mode "None" and idle screens are decided inside <see cref="FanatecDisplayDriver"/>
        /// so in-game "None" combined with an idle built-in screen works seamlessly.
        /// </summary>
        private void UpdateSegmentDisplay(
            FanatecPlugin plugin, GameData data, DisplaySettings display, bool hasLogoScreens, bool displayTest)
        {
            // No encoder means this generation cannot reach a display at all;
            // a driver built around one could only throw.
            if (_displayManager == null && plugin.Display != null)
            {
                _displayManager = new FanatecDisplayDriver(
                    plugin.Display, display, hasLogoScreens,
                    clock: DisplayClockForTest,
                    isTuningMenuOpen: () => _tuningMenu.IsOpen,
                    tuningMenuTransitionCount: () => _tuningMenu.TransitionCount);
                SimHub.Logging.Current.Info(
                    "FanatecWheelDeviceInstance[" + _config.Capabilities.Name + "]: Created display manager");
            }

            if (_displayManager == null)
                return;

            _displayManager.UpdateSettings(display);
            _displayManager.HasLogoScreens = hasLogoScreens;
            if (!displayTest)
                _displayManager.Update(data);
            _legacyBlanked = false;
        }

        /// <summary>
        /// Blanks the 7-segment display once (retried until the write is accepted)
        /// and releases encoder ownership, when this instance previously drove it.
        /// </summary>
        private void BlankAndReleaseSegmentDisplay(FanatecPlugin plugin, bool displayTest)
        {
            if (_displayManager == null || _legacyBlanked || displayTest)
                return;

            // Only latch once the display is handed back, so a declined blank
            // gets retried instead of leaving the display frozen on its last value.
            _legacyBlanked = _displayManager.HandBack();
        }

        public override void End()
        {
            SimHub.Logging.Current.Info(
                "FanatecWheelDeviceInstance[" + _config.Capabilities.Name + "]: End called");

            // Each step is independent: an earlier failure must not skip the
            // LED host's cleanup, which is the only thing that removes its
            // subscription to a static event SimHub never unhooks for us.
            try { PluginResolver()?.UnregisterDeviceInstance(this); }
            catch (Exception ex) { LogCleanupFailure("unregistering the device", ex); }

            // What this sends is ordered by the output gate, as a frame's
            // drawing and BlankOutput are, and is not sent at all while a
            // hardware test has the base: the hand-over stopped and blanked
            // this device, and the wheel is the test's until it is handed back.
            lock (_outputGate)
            {
                FanatecPlugin lender = HardwareTestLender();
                bool lentToTest = lender != null;
                EndLookedForALoanForTest?.Invoke();

                // The ITM gate-on this device owes cannot be sent while the
                // test has the base, and after this nothing of the device is
                // left to send it. The plugin that lent the base takes the
                // debt and pays it. If the loan has ended since the look
                // above, the debt is not taken and the gate-on is sent from
                // here after all.
                if (lentToTest)
                {
                    try
                    {
                        if (ItmGateOnIsOwed() && !HandItmGateOnTo(lender))
                            lentToTest = false;
                    }
                    catch (Exception ex) { LogCleanupFailure("handing over the ITM gate-on", ex); }
                }

                // When nothing is ours on the display (mode "None" in game, or already
                // blanked & released), the exit blank would stomp whatever another app has.
                if (!lentToTest && DisplayNeedsExitBlank)
                {
                    try { _displayManager.Clear(); }
                    catch (Exception ex) { LogCleanupFailure("clearing the display", ex); }
                }

                // Tried again here in case the wheel declined it when output stopped.
                try
                {
                    if (!lentToTest && ItmSwitchIsStillOurs())
                    {
                        _itmDisplay?.RestoreItmIfOwed();

                        // A hardware test can have taken the base since the
                        // look above. Its pause then refused that gate-on,
                        // and its hand-over neither waited for nor blanked a
                        // device that was already unregistered. The plugin
                        // that lent the base takes the debt, as it would
                        // have had the loan been seen. If that loan is over
                        // already, the gate-on is sent from here after all.
                        if (ItmGateOnIsOwed())
                        {
                            lender = HardwareTestLender();
                            if (lender != null && !HandItmGateOnTo(lender))
                                _itmDisplay?.RestoreItmIfOwed();
                        }
                    }
                }
                catch (Exception ex) { LogCleanupFailure("restoring ITM", ex); }
                finally
                {
                    try { _itmDisplay?.Stop(); }
                    catch (Exception ex) { LogCleanupFailure("stopping the ITM display", ex); }

                    try { _displayButton.Stop(); }
                    catch (Exception ex) { LogCleanupFailure("stopping the display button follower", ex); }

                    try { _tuningMenu.Stop(); }
                    catch (Exception ex) { LogCleanupFailure("stopping the tuning menu follower", ex); }
                }
            }

            _settings.Changed -= OnSettingsChanged;

            // Let go of the UI's subscription. Forwarding is a self-reference so
            // it cannot keep this object alive, but a device SimHub has finished
            // with should not still be talking to bindings.
            base.PropertyChanged -= ForwardBaseNotification;
            PropertyChanged = null;

            _ledHost.Dispose();
        }

        // The plugin generation that has lent the base to a hardware test, or
        // null. Asked of the bound one first: End must get through its
        // cleanup even when the current generation cannot be resolved.
        private FanatecPlugin HardwareTestLender()
        {
            if (_boundPlugin?.HardwareTestActive == true) return _boundPlugin;
            try
            {
                var current = PluginResolver();
                if (current?.HardwareTestActive == true) return current;
            }
            catch (Exception ex) { LogCleanupFailure("checking for a hardware test", ex); }
            return null;
        }

        // True while this device has ITM switched off. Whether the base and
        // wheel it did that on are the ones connected is asked when the
        // gate-on is sent: the plugin waits for them if they are away.
        private bool ItmGateOnIsOwed() => _itmDisplay?.ItmRestoreOwed == true;

        // Leaves the ITM gate-on this device owes with the plugin that lent
        // the base. False when the base is not lent (any more).
        private bool HandItmGateOnTo(FanatecPlugin lender)
        {
            // Asked again when the debt is paid: by then the hand-over's own
            // blank may have sent the gate-on, or the wheel may have gone.
            var display = _itmDisplay;
            return lender.TakeItmRestoreDebt(
                _drivenBase,
                () => display.ItmRestoreOwed && ItmSwitchIsStillOurs(),
                display.RestoreItmIfOwed);
        }

        private void LogCleanupFailure(string what, Exception ex)
        {
            SimHub.Logging.Current.Warn(
                "FanatecWheelDeviceInstance[" + _config.Capabilities.Name + "]: " +
                what + " failed during shutdown: " + ex.Message);
        }

        public override IEnumerable<DynamicButtonAction> GetDynamicButtonActions()
        {
            return _ledHost.GetDynamicActions();
        }

        /// <summary>
        /// The device's settings tabs. Built without a plugin so the device
        /// can always show what it stores; SimHub deliberately greys them while
        /// nothing can drive it (via the hiding Enabled) — do not "fix" that.
        /// </summary>
        public override IEnumerable<DeviceSettingControl> GetSettingsControls()
        {
            var ledEditControl = _ledHost.EditControl;
            if (ledEditControl != null)
            {
                yield return new DeviceSettingControl(
                    ledEditControl,
                    0,
                    "LEDs",
                    DeviceSettingControlKind.None,
                    true);
            }

            if (_panels == null)
                yield break;

            // Screen settings tab (only for wheels with a display)
            if (_config.Capabilities.Display != DisplayType.None)
            {
                // The logo choices follow the profile in use now, which a profile
                // override can change without the restart a display change needs.
                var capsNow = PluginResolver()?.ResolveCapsFor(_config) ?? _config.Capabilities;
                var screenPanel = _panels.CreateScreenPanel(
                    _settings, _config.Capabilities.Display, _config.Capabilities.ItmDeviceId,
                    capsNow.HasLogoScreens, ItmHeldBackBy);

                yield return new DeviceSettingControl(
                    screenPanel,
                    1,
                    "Screen",
                    DeviceSettingControlKind.None,
                    true);
            }

            // Tuning settings tab (only for wheels with encoders)
            if (_config.Capabilities.HasEncoders)
            {
                yield return new DeviceSettingControl(
                    _panels.CreateTuningPanel(_settings),
                    2,
                    "Tuning",
                    DeviceSettingControlKind.None,
                    true);
            }
        }
    }
}
