using System;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Display;
using GameReaderCommon;

namespace FanaBridge.Display.Drivers
{
    /// <summary>
    /// Renders <see cref="DisplayDecision"/> onto the Fanatec 3-digit 7-segment /
    /// basic OLED display, handling change gating, built-in screen keepalive,
    /// idle timeout tracking, and declined-write retries.
    /// </summary>
    public class FanatecDisplayDriver
    {
        // The firmware reverts a built-in screen after ~60 s without a refresh.
        private static readonly TimeSpan BuiltInScreenResendInterval = TimeSpan.FromSeconds(15);

        private readonly DisplayEncoder _display;
        private readonly Func<DateTime> _clock;
        private readonly Func<bool> _isTuningMenuOpen;
        private readonly Func<int> _tuningMenuTransitionCount;
        private int _knownTuningTransitions;
        // Immutable, and replaced whole: one frame draws from one set of values.
        private DisplaySettings _settings;

        private string _currentText = "";
        private string _currentGear = "";

        // Rate limiter: skip display writes if value hasn't changed
        private int _lastSentGear = int.MinValue;
        private int _lastSentSpeed = int.MinValue;
        private string _lastDisplayMode;

        // GearAndSpeed overlay: show gear for a brief period after each gear change
        // TODO: make duration configurable; revisit with a proper implementation
        private static readonly TimeSpan GearOverlayDuration = TimeSpan.FromSeconds(2);
        private int _lastKnownGear = int.MinValue;
        private DateTime _gearOverlayUntil = DateTime.MinValue;

        // GearUpshiftBrackets: bracket state
        private bool _lastBracketsShown;

        // Built-in screen hold state: tracks which screen is showing and when it was last sent.
        private byte? _shownBuiltInScreen;
        private DateTime _lastScreenSentAt = DateTime.MinValue;

        private readonly NoGameTimer _noGame;

        // True while this driver has unblanked content on the display (telemetry,
        // a built-in screen, or unblanked display-test residue). Cleared only once
        // an exit/handoff blank is accepted, so declined blanks are retried and
        // teardown knows whether an exit blank is needed.
        private volatile bool _hasContent;

        // True from this driver's first accepted write until it gives the display
        // up, so the plugin's shutdown blank is called off exactly once per hold.
        private bool _holdsDisplay;

        // The display's accepted writes this driver has accounted for: its own,
        // and any other writer's it has answered by forgetting what it last sent.
        private int _knownWrites;

        public FanatecDisplayDriver(
            DisplayEncoder display,
            DisplaySettings settings,
            bool hasLogoScreens = false,
            Func<DateTime> clock = null,
            Func<bool> isTuningMenuOpen = null,
            Func<int> tuningMenuTransitionCount = null)
        {
            _display = display ?? throw new ArgumentNullException(nameof(display));
            _settings = settings ?? new DisplaySettings();
            HasLogoScreens = hasLogoScreens;
            _clock = clock ?? (() => DateTime.UtcNow);
            _isTuningMenuOpen = isTuningMenuOpen;
            _tuningMenuTransitionCount = tuningMenuTransitionCount;
            _knownTuningTransitions = tuningMenuTransitionCount != null ? tuningMenuTransitionCount() : 0;
            _knownWrites = display.WriteCount;
            _noGame = new NoGameTimer(_settings.IdleDisplayMode ?? DisplaySettings.DefaultIdleMode,
                _settings.IdleDisplayMinutes);
        }

        /// <summary>Whether the active wheel profile has a basic OLED display with built-in logo screens.</summary>
        public bool HasLogoScreens { get; set; }

        /// <summary>True while this driver has content on the display that needs blanking on exit.</summary>
        public bool HasActiveContent => _hasContent;

        /// <summary>
        /// Replaces the settings the following frames draw from. The device
        /// calls this each frame, on the thread that calls <see cref="Update"/>,
        /// with the settings it read for that frame.
        /// </summary>
        public void UpdateSettings(DisplaySettings settings)
        {
            _settings = settings ?? new DisplaySettings();
        }

        /// <summary>The current display mode string.</summary>
        public string DisplayMode
        {
            get { return _settings.DisplayMode ?? DisplaySettings.DefaultMode; }
        }

        /// <summary>Current displayed text (for SimHub properties).</summary>
        public string CurrentText { get { return _currentText; } }

        /// <summary>Current displayed gear string (for SimHub properties).</summary>
        public string CurrentGear { get { return _currentGear; } }

        /// <summary>
        /// Signals that the settings page's display test just released the display:
        /// invalidates cached state so live content or a built-in screen repaints
        /// immediately, and marks content present so dark/None modes blank the test
        /// residue (with retry on declined writes).
        /// </summary>
        public void OnDisplayTestEnded()
        {
            _hasContent = true;
            _holdsDisplay = true;
            ResetRenderedState();
            _lastKnownGear = int.MinValue;
            _gearOverlayUntil = DateTime.MinValue;
        }

        /// <summary>
        /// Signals that the display has just come into view with something on it that this
        /// driver did not draw, so the next blank clears it (retried if the write is declined).
        /// </summary>
        public void OnUnknownContentRevealed()
        {
            _hasContent = true;
            ResetRenderedState();
        }

        /// <summary>
        /// Updates the display from telemetry. Called once per frame.
        /// </summary>
        public void Update(GameData data)
        {
            var settings = _settings;
            DateTime now = _clock();
            // A running game decides between the in-game mode and the no-game choice;
            // SimHub keeps the last sample after a game exits, so NewData alone
            // says nothing about whether one is running.
            bool gameRunning = data != null && data.GameRunning;
            bool hasTelemetry = gameRunning && data.NewData != null;

            TimeSpan idleElapsed = _noGame.Elapsed(gameRunning,
                settings.IdleDisplayMode ?? DisplaySettings.DefaultIdleMode, settings.IdleDisplayMinutes,
                now.Ticks / TimeSpan.TicksPerMillisecond);

            // Someone else has drawn since: a device that just lost this hub
            // blanking on its way out, or the display test. What this driver
            // last sent is no longer showing, so the same value or screen must go again.
            int writes = _display.WriteCount;
            if (writes != _knownWrites)
            {
                _knownWrites = writes;
                ResetRenderedState();
            }

            // A tuning-menu open+close cycle may complete entirely between two display
            // frames, leaving the OLED dark without Update ever seeing IsTuningMenuOpen()
            // true. Drop the built-in screen latch so the logo repaints on this frame.
            if (_tuningMenuTransitionCount != null)
            {
                int tuningTransitions = _tuningMenuTransitionCount();
                if (tuningTransitions != _knownTuningTransitions)
                {
                    _knownTuningTransitions = tuningTransitions;
                    _shownBuiltInScreen = null;
                    _lastScreenSentAt = DateTime.MinValue;
                }
            }

            DisplayContent content = DisplayDecision.Decide(
                gameRunning, hasTelemetry, settings, HasLogoScreens, idleElapsed);

            switch (content)
            {
                case DisplayContent.LeaveAlone:
                    if (_hasContent && IsTuningMenuOpen())
                        return;
                    HandBack();
                    return;

                case DisplayContent.Blank:
                    if (_hasContent && !IsTuningMenuOpen())
                        Clear();
                    return;

                case DisplayContent.Logo:
                    UpdateBuiltInScreen(DisplayEncoder.ScreenLogo, now);
                    return;

                case DisplayContent.LogoInverted:
                    UpdateBuiltInScreen(DisplayEncoder.ScreenLogoInverted, now);
                    return;

                case DisplayContent.Speed:
                    UpdateSpeed(data);
                    return;

                case DisplayContent.GearAndSpeed:
                    UpdateGearAndSpeed(data, now);
                    return;

                case DisplayContent.GearUpshiftBrackets:
                    UpdateGearUpshiftBrackets(data);
                    return;

                case DisplayContent.Gear:
                default:
                    UpdateGear(data);
                    return;
            }
        }

        /// <summary>
        /// Blanks whatever this driver drew and gives the display up, so the
        /// plugin's shutdown blank leaves alone what another application draws
        /// afterwards. False when the blank was declined: call again.
        /// </summary>
        public bool HandBack()
        {
            if (_hasContent && !Clear())
                return false;

            if (_holdsDisplay)
            {
                _display.Release();
                _holdsDisplay = false;
            }
            return true;
        }

        /// <summary>
        /// Blanks the display and resets cached state. Returns whether the
        /// blanking write reached the transport, so callers that latch a
        /// "cleared" state can retry a declined write instead of remembering a
        /// blank that never happened. The value latches are reset either way —
        /// the next successful write should never be suppressed by pre-clear state.
        /// </summary>
        public bool Clear()
        {
            bool sent = Sent(_display.ClearDisplay());
            _currentText = "";
            _currentGear = "";
            _lastKnownGear = int.MinValue;
            _gearOverlayUntil = DateTime.MinValue;
            ResetRenderedState();
            if (sent)
                _hasContent = false;
            return sent;
        }

        private void ResetRenderedState()
        {
            _lastSentGear = int.MinValue;
            _lastSentSpeed = int.MinValue;
            _lastDisplayMode = null;
            _lastBracketsShown = false;
            _shownBuiltInScreen = null;
            _lastScreenSentAt = DateTime.MinValue;
        }

        // =====================================================================
        // DISPLAY MODES
        // =====================================================================

        private bool IsTuningMenuOpen() => _isTuningMenuOpen != null && _isTuningMenuOpen();

        private void UpdateBuiltInScreen(byte screen, DateTime now)
        {
            if (IsTuningMenuOpen())
            {
                // Hardware-confirmed on PBMR: col01 0x50 overwrites the OLED while leaving
                // the firmware inside the tuning menu, and closing the menu leaves the OLED
                // blank. Forget the last send so the first frame after close repaints at once.
                _shownBuiltInScreen = null;
                _lastScreenSentAt = DateTime.MinValue;
                return;
            }

            // A clock set backwards must not hold the resend off past the revert.
            TimeSpan sinceSent = now - _lastScreenSentAt;
            if (_shownBuiltInScreen == screen
                && sinceSent >= TimeSpan.Zero && sinceSent < BuiltInScreenResendInterval)
                return;

            if (!Sent(_display.ShowBuiltInScreen(screen)))
                return;

            // Clear normal-display latches so returning to gear/speed afterwards
            // always writes even if the telemetry value matches what showed earlier.
            ResetRenderedState();
            _lastKnownGear = int.MinValue;
            _gearOverlayUntil = DateTime.MinValue;
            _currentText = "";
            _currentGear = "";
            _shownBuiltInScreen = screen;
            _lastScreenSentAt = now;
            _hasContent = true;
        }

        private void UpdateGear(GameData data)
        {
            int gear = ParseGear(data.NewData.Gear);

            if (gear == _lastSentGear && _lastDisplayMode == "Gear")
                return;

            ShowGear(gear, "Gear");
        }

        private void UpdateSpeed(GameData data)
        {
            int speed = ReadSpeed(data);

            if (speed == _lastSentSpeed && _lastDisplayMode == "Speed")
                return;

            ShowSpeed(speed, "Speed");
        }

        private void UpdateGearAndSpeed(GameData data, DateTime now)
        {
            int gear = ParseGear(data.NewData.Gear);
            int speed = ReadSpeed(data);

            // Trigger the gear overlay whenever the gear changes
            if (gear != _lastKnownGear)
            {
                _lastKnownGear = gear;
                _gearOverlayUntil = now + GearOverlayDuration;
            }

            if (now < _gearOverlayUntil)
            {
                // Show gear as a temporary overlay after a gear change
                if (gear != _lastSentGear || _lastDisplayMode != "GearSpeed_Gear")
                    ShowGear(gear, "GearSpeed_Gear");
            }
            else
            {
                // Default: show speed
                if (speed != _lastSentSpeed || _lastDisplayMode != "GearSpeed_Speed")
                    ShowSpeed(speed, "GearSpeed_Speed");
            }
        }

        private void UpdateGearUpshiftBrackets(GameData data)
        {
            int gear = ParseGear(data.NewData.Gear);

            bool showBrackets = data.NewData.Rpms > 0
                && data.NewData.CarSettings_RPMRedLineReached > 0;

            // Rate-limit: only write to the display when something changed
            if (gear == _lastSentGear && showBrackets == _lastBracketsShown && _lastDisplayMode == "GearUpshiftBrackets")
                return;

            if (!Sent(_display.DisplayGear(gear, showBrackets)))
                return;

            _lastSentGear       = gear;
            _lastBracketsShown  = showBrackets;
            _lastDisplayMode    = "GearUpshiftBrackets";
            _shownBuiltInScreen = null;
            _lastScreenSentAt   = DateTime.MinValue;
            _hasContent         = true;
            _currentGear        = GearToString(gear);
            _currentText        = showBrackets ? "[" + _currentGear + "]" : _currentGear;
        }

        // =====================================================================
        // HELPERS
        // =====================================================================

        /// <summary>
        /// Reads the speed from telemetry (SpeedLocal honours the user's km/h
        /// vs mph choice in SimHub) and clamps it to the 3-digit range.
        /// </summary>
        private static int ReadSpeed(GameData data)
        {
            int speed = (int)Math.Round(data.NewData.SpeedLocal);
            if (speed < 0) speed = 0;
            if (speed > 999) speed = 999;
            return speed;
        }

        /// <summary>
        /// Writes a gear to the display and updates the cached state under the
        /// given display-mode tag.
        /// </summary>
        private void ShowGear(int gear, string mode)
        {
            // Only latch the rate-limiter state when the write actually reached
            // the transport — a declined send must be retried next frame, not
            // remembered as "already shown".
            if (!Sent(_display.DisplayGear(gear)))
                return;

            _lastSentGear = gear;
            _lastDisplayMode = mode;
            _shownBuiltInScreen = null;
            _lastScreenSentAt = DateTime.MinValue;
            _hasContent = true;
            _currentGear = GearToString(gear);
            _currentText = _currentGear;
        }

        /// <summary>
        /// Writes a speed to the display and updates the cached state under the
        /// given display-mode tag.
        /// </summary>
        private void ShowSpeed(int speed, string mode)
        {
            if (!Sent(_display.DisplaySpeed(speed)))
                return;

            _lastSentSpeed = speed;
            _lastDisplayMode = mode;
            _shownBuiltInScreen = null;
            _lastScreenSentAt = DateTime.MinValue;
            _hasContent = true;
            _currentText = speed.ToString();
        }

        /// <summary>Counts a write of this driver's own that the display accepted.</summary>
        private bool Sent(bool accepted)
        {
            if (accepted)
            {
                _knownWrites++;
                _holdsDisplay = true;
            }
            return accepted;
        }

        /// <summary>
        /// Parses SimHub gear string to an integer: "R"=-1, "N"=0, "1"-"9"=1-9.
        /// </summary>
        private static int ParseGear(string gear)
        {
            if (string.IsNullOrEmpty(gear)) return 0;

            gear = gear.Trim().ToUpperInvariant();

            if (gear == "R" || gear == "REVERSE") return -1;
            if (gear == "N" || gear == "NEUTRAL") return 0;

            int result;
            if (int.TryParse(gear, out result))
            {
                return result;
            }

            return 0;
        }

        private static string GearToString(int gear)
        {
            if (gear == -1) return "R";
            if (gear == 0) return "N";
            return gear.ToString();
        }
    }
}
