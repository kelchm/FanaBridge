using System;
using System.Threading;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Display.Session
{
    /// <summary>
    /// Tracks whether the wheel's on-screen tuning/setup menu is open so a basic
    /// OLED display's periodic built-in logo refresh (<c>0x50</c>) does not
    /// overwrite it. Fed from the col01 input watch thread (HID Button 28) and
    /// optionally from the col03 reader thread (<c>FF 03</c> tuning
    /// reports); asked from the device update thread.
    ///
    /// Hardware-grounded on CS DD+ + Podium Hub + PBMR:
    /// - HID Button 28 fires cleanly on every tuning-menu press and release.
    /// - The PBMR tuning menu does NOT auto-close (observed >50 s with hands off),
    ///   so there is no short inactivity timeout.
    /// - Holding Button 28 (~2–3 s) toggles Standard ↔ Advanced menu mode only when
    ///   already inside the tuning menu (leaving it open) and emits a col03
    ///   <c>FF 03</c> report with bit 7 of the setup byte (byte 2) flipped.
    ///   Releasing before the switch fires closes the menu, while any press from
    ///   closed opens it. When col03 tuning reports are wired
    ///   (<see cref="HasTuningStream"/>), an in-menu hold stays open only if a
    ///   non-host <c>FF 03</c> mode-bit flip arrived after at least
    ///   <see cref="MinModeSwitchHoldMs"/> of holding; without col03,
    ///   <see cref="LongHoldMs"/> is used as a fallback.
    /// - Unsolicited <c>FF 03</c> reports never open a closed menu, so external
    ///   software (Fanatec App / FanaLab) and volatile payload bytes (25–27)
    ///   cannot pause logo refreshes or invert Button 28 tracking.
    /// </summary>
    public sealed class TuningMenuTracker
    {
        /// <summary>Generic Desktop HID usage page for the col01 clutch axis.</summary>
        public const uint GenericDesktopUsagePage = 0x0001;

        /// <summary>HID Usage Y (0x31), which Fanatec wheelbases assign to the analog clutch axis.</summary>
        public const uint ClutchAxisUsageY = 0x0031;

        /// <summary>
        /// How long (ms) after the clutch axis returns to rest to keep built-in logo
        /// refreshes paused so firmware finishes exiting the CBP overlay and blanking
        /// the OLED before FanaBridge repaints the logo.
        /// </summary>
        public const int DefaultClutchReleaseSettleMs = 300;

        /// <summary>
        /// Upper bound (ms) on how long a single clutch-axis hold can pause built-in
        /// logo refreshes. Protects against a hypothetical reversed-polarity wheelbase
        /// whose clutch axis rests at LogicalMin (0) instead of LogicalMax (65535).
        /// </summary>
        public const int DefaultMaxClutchHoldMs = 60_000;

        /// <summary>
        /// Minimum hold duration (ms) before a col03 <c>FF 03</c> mode-bit flip
        /// counts as a Standard ↔ Advanced hold rather than a stray report during
        /// a closing tap. Well below the ~2–3 s firmware threshold.
        /// </summary>
        public const int DefaultMinModeSwitchHoldMs = 1_000;

        /// <summary>
        /// Fallback hold duration (ms) used only when <see cref="HasTuningStream"/> is
        /// false (no col03 <c>FF 03</c> stream to confirm a Standard ↔ Advanced switch).
        /// </summary>
        public const int DefaultLongHoldMs = 2_500;

        private readonly byte _reportId;
        private readonly int _index;
        private readonly byte _mask;
        private readonly bool _hasClutchAxis;
        private readonly byte _clutchReportId;
        private readonly int _clutchIndex;
        private readonly int _clutchEnterMax;
        private readonly int _clutchExitMin;
        private readonly Func<long> _now;
        private readonly object _lock = new object();

        // Under _lock:
        private bool _open;
        private bool _held;
        private bool _openAtPress;
        private bool _clutchRestSeen;
        private bool _clutchHeld;
        private long _clutchHoldStartMs;
        private long _clutchReleaseHoldUntilMs = long.MinValue / 2;
        private bool _hasTuningStream;
        private bool _modeSwitchedWhileHeld;
        private object _inputSource;
        private bool _retired;
        private long _pressStartMs;
        private bool _hasSetupBaseline;
        private byte _lastSetupByte;
        private int _transitionCount;

        /// <summary>
        /// When true, an in-menu hold stays open only if a non-host <c>FF 03</c>
        /// report flipped the Standard/Advanced setup bit (byte 2, bit 7) after at
        /// least <see cref="MinModeSwitchHoldMs"/> of holding; otherwise release
        /// closes the menu. When false, <see cref="LongHoldMs"/> is used as a fallback.
        /// </summary>
        public bool HasTuningStream
        {
            get { lock (_lock) return _hasTuningStream; }
            set { lock (_lock) _hasTuningStream = value; }
        }

        /// <summary>Minimum hold duration (ms) for a col03 mode-switch confirmation.</summary>
        public int MinModeSwitchHoldMs { get; set; } = DefaultMinModeSwitchHoldMs;

        /// <summary>Fallback hold duration (ms) when <see cref="HasTuningStream"/> is false.</summary>
        public int LongHoldMs { get; set; } = DefaultLongHoldMs;

        /// <summary>Post-release settle hold (ms) after the clutch axis returns to rest.</summary>
        public int ClutchReleaseSettleMs { get; set; } = DefaultClutchReleaseSettleMs;

        /// <summary>Maximum duration (ms) a single clutch hold can pause logo refreshes.</summary>
        public int MaxClutchHoldMs { get; set; } = DefaultMaxClutchHoldMs;

        /// <param name="place">Where HID Button 28 sits in the col01 input report.</param>
        /// <param name="nowMs">Monotonic millisecond clock.</param>
        /// <param name="initialTransitionCount">Starting value for <see cref="TransitionCount"/> so counts stay monotonic across restarts.</param>
        /// <param name="clutchAxis">Optional location of the col01 clutch axis (Y) so CBP paddle holds also pause logo refreshes and repaint on release.</param>
        public TuningMenuTracker(
            ButtonPlace place,
            Func<long> nowMs,
            int initialTransitionCount = 0,
            AxisPlace? clutchAxis = null)
        {
            _reportId = place.ReportId;
            _index = place.ByteIndex;
            _mask = place.Mask;
            if (clutchAxis.HasValue && clutchAxis.Value.LogicalMax > clutchAxis.Value.LogicalMin)
            {
                var axis = clutchAxis.Value;
                int range = axis.LogicalMax - axis.LogicalMin;
                _hasClutchAxis = true;
                _clutchReportId = axis.ReportId;
                _clutchIndex = axis.ByteIndex;
                // Verified on ClubSport DD+: the analog clutch axis rests at LogicalMax (65535)
                // and pulls down to LogicalMin (0). Use 90%/10% hysteresis so resting jitter never
                // triggers and holding bite point after releasing one paddle stays paused until
                // both paddles return near rest. MaxClutchHoldMs caps any single hold in case an
                // untested base uses reversed polarity.
                _clutchEnterMax = axis.LogicalMin + (range / 10);
                _clutchExitMin = axis.LogicalMax - (range / 10);
            }
            _now = nowMs ?? throw new ArgumentNullException(nameof(nowMs));
            _transitionCount = initialTransitionCount;
        }

        /// <summary>
        /// True while the tuning menu is believed to be open, while the
        /// tuning-menu button is currently held down, or while the clutch axis
        /// is held or settling after release (CBP adjustment).
        /// </summary>
        public bool IsOpen
        {
            get
            {
                long now = _now();
                lock (_lock)
                    return _open || _held || IsClutchHoldActiveLocked(now) || now < _clutchReleaseHoldUntilMs;
            }
        }

        private bool IsClutchHoldActiveLocked(long now) =>
            _clutchHeld && now - _clutchHoldStartMs < MaxClutchHoldMs;

        /// <summary>
        /// Monotonic count of tuning-menu state transitions (button open/close
        /// cycles). Lets frame-rate display drivers detect a complete open+close
        /// cycle that happened between two frames.
        /// </summary>
        public int TransitionCount => Volatile.Read(ref _transitionCount);

        /// <summary>
        /// Starts a fresh Button 28 stream. A release from the previous watch
        /// must never complete a press on this one, or vice versa.
        /// </summary>
        public Action<byte[], int> BeginInputWatch()
        {
            var source = new object();
            long now = _now();
            lock (_lock)
            {
                if (IsClutchHoldActiveLocked(now) || now < _clutchReleaseHoldUntilMs)
                    Interlocked.Increment(ref _transitionCount);
                _inputSource = source;
                _held = false;
                _clutchHeld = false;
                _clutchReleaseHoldUntilMs = long.MinValue / 2;
                _modeSwitchedWhileHeld = false;
            }
            return (report, length) => OnInputReport(source, report, length);
        }

        internal void EndInputWatch()
        {
            long now = _now();
            lock (_lock)
            {
                if (IsClutchHoldActiveLocked(now) || now < _clutchReleaseHoldUntilMs)
                    Interlocked.Increment(ref _transitionCount);
                _inputSource = null;
                _held = false;
                _clutchHeld = false;
                _clutchReleaseHoldUntilMs = long.MinValue / 2;
                _modeSwitchedWhileHeld = false;
            }
        }

        internal int Retire()
        {
            lock (_lock)
            {
                _retired = true;
                return _transitionCount;
            }
        }

        private void OnInputReport(object source, byte[] report, int length)
        {
            if (report == null || length <= 0)
                return;

            bool matchesButton = length > _index && (_reportId == 0 || report[0] == _reportId);
            bool matchesClutch = _hasClutchAxis
                && length > _clutchIndex + 1
                && (_clutchReportId == 0 || report[0] == _clutchReportId);
            if (!matchesButton && !matchesClutch)
                return;

            long now = _now();
            bool held = matchesButton && (report[_index] & _mask) != 0;

            lock (_lock)
            {
                if (_retired || source != _inputSource)
                    return;

                if (matchesButton)
                {
                    if (held && !_held)
                    {
                        _held = true;
                        _openAtPress = _open;
                        _modeSwitchedWhileHeld = false;
                        _pressStartMs = now;
                    }
                    else if (!held && _held)
                    {
                        _held = false;
                        bool modeSwitched = _modeSwitchedWhileHeld;
                        _modeSwitchedWhileHeld = false;
                        long heldMs = now - _pressStartMs;
                        if (!_openAtPress)
                        {
                            // Starting from closed, any press (short tap or long hold) opens
                            // the menu — hold-to-switch Standard ↔ Advanced only activates
                            // once already inside the menu.
                            if (!_open)
                            {
                                _open = true;
                                Interlocked.Increment(ref _transitionCount);
                            }
                        }
                        else
                        {
                            // Starting from open: with a live col03 tuning stream, only a
                            // non-host FF 03 mode-bit flip arriving after MinModeSwitchHoldMs
                            // confirms the firmware switched Standard ↔ Advanced (leaving the
                            // menu open). Releasing before it fires closes the menu.
                            bool stayedOpen = _hasTuningStream ? modeSwitched : heldMs >= LongHoldMs;
                            if (!stayedOpen)
                            {
                                _open = false;
                                Interlocked.Increment(ref _transitionCount);
                            }
                        }
                    }
                }

                if (matchesClutch)
                {
                    int raw = report[_clutchIndex] | (report[_clutchIndex + 1] << 8);
                    if (raw >= _clutchExitMin)
                    {
                        _clutchRestSeen = true;
                        if (_clutchHeld)
                        {
                            bool wasActive = IsClutchHoldActiveLocked(now);
                            _clutchHeld = false;
                            if (wasActive)
                            {
                                _clutchReleaseHoldUntilMs = now + ClutchReleaseSettleMs;
                                Interlocked.Increment(ref _transitionCount);
                            }
                        }
                    }
                    else if (_clutchRestSeen && !_clutchHeld && raw <= _clutchEnterMax)
                    {
                        _clutchHeld = true;
                        _clutchHoldStartMs = now;
                        _clutchReleaseHoldUntilMs = long.MinValue / 2;
                    }
                }
            }
        }

        /// <summary>
        /// Learns the setup byte (2 bytes after the <c>FF 03</c> signature) from col03
        /// tuning reports so an in-menu Button 28 hold can confirm a Standard ↔ Advanced
        /// mode switch (bit 7 flip). Never opens a closed menu.
        /// </summary>
        public void OnTuningReport(byte[] report, bool hostOperationActive = false)
        {
            if (report == null)
                return;

            int sig = Col03FrameClassifier.FindTuningSignature(report, report.Length);
            if (sig < 0 || report.Length <= sig + 2)
                return;

            byte setupByte = report[sig + 2];
            long now = _now();
            lock (_lock)
            {
                if (_retired)
                    return;

                bool modeBitFlipped = !_hasSetupBaseline || ((setupByte ^ _lastSetupByte) & 0x80) != 0;
                _hasSetupBaseline = true;
                _lastSetupByte = setupByte;

                // While Button 28 is held in an open menu past MinModeSwitchHoldMs,
                // a non-host FF 03 report that flips the Standard/Advanced bit
                // (or the session's first report if no baseline was seen yet)
                // confirms the firmware's mode switch fired.
                if (_held && _openAtPress && !hostOperationActive
                    && modeBitFlipped && now - _pressStartMs >= MinModeSwitchHoldMs)
                {
                    _modeSwitchedWhileHeld = true;
                }
            }
        }
    }
}
