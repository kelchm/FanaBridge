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
    /// - Holding Button 28 (~3 s) toggles Standard ↔ Advanced menu mode only when
    ///   already inside the tuning menu (leaving it open) and emits a changed col03
    ///   <c>FF 03</c> report when the switch fires. Releasing before the switch fires
    ///   closes the menu, while any press from closed opens it. When col03 tuning
    ///   reports are wired (<see cref="HasTuningStream"/>), an in-menu hold stays
    ///   open only if a non-host <c>FF 03</c> change arrived while held (avoiding any
    ///   fixed timer dead zone); without col03, <see cref="LongHoldMs"/> is used as a
    ///   fallback.
    /// - In-menu navigation inputs are swallowed by firmware; editing a value emits
    ///   an unsolicited col03 <c>FF 03</c> report, which recovers from desync if the
    ///   menu was already open before watching started (after the initial connect-time
    ///   <c>FF 03</c> push window, once a comparison baseline exists).
    /// </summary>
    public sealed class TuningMenuTracker
    {
        /// <summary>
        /// Fallback hold duration (ms) used only when <see cref="HasTuningStream"/> is
        /// false (no col03 <c>FF 03</c> stream to confirm a Standard ↔ Advanced switch).
        /// </summary>
        public const int DefaultLongHoldMs = 3_000;

        /// <summary>
        /// Initial window in which <c>FF 03</c> reports only seed the baseline.
        /// Wheelbases push a report ~0.1–1 s after connect/power-on even when
        /// the tuning menu is closed.
        /// </summary>
        public const int DefaultConnectGraceMs = 2_000;

        private readonly byte _reportId;
        private readonly int _index;
        private readonly byte _mask;
        private readonly Func<long> _now;
        private readonly long _startedAtMs;
        private readonly object _lock = new object();

        // Under _lock:
        private bool _open;
        private bool _held;
        private bool _openAtPress;
        private bool _hasTuningStream;
        private bool _tuningChangedWhileHeld;
        private object _inputSource;
        private bool _retired;
        private long _pressStartMs;
        private byte[] _lastTuningReport;
        private int _transitionCount;

        /// <summary>
        /// When true, an in-menu hold stays open only if a non-host <c>FF 03</c>
        /// tuning report arrived while Button 28 was held; otherwise release closes
        /// the menu regardless of hold duration. When false, <see cref="LongHoldMs"/>
        /// is used as a fallback.
        /// </summary>
        public bool HasTuningStream
        {
            get { lock (_lock) return _hasTuningStream; }
            set { lock (_lock) _hasTuningStream = value; }
        }

        /// <summary>Fallback hold duration (ms) when <see cref="HasTuningStream"/> is false.</summary>
        public int LongHoldMs { get; set; } = DefaultLongHoldMs;

        /// <summary>Initial window (ms) after creation in which <c>FF 03</c> reports only seed the baseline.</summary>
        public int ConnectGraceMs { get; set; } = DefaultConnectGraceMs;

        /// <param name="place">Where HID Button 28 sits in the col01 input report.</param>
        /// <param name="nowMs">Monotonic millisecond clock.</param>
        /// <param name="initialTransitionCount">Starting value for <see cref="TransitionCount"/> so counts stay monotonic across restarts.</param>
        public TuningMenuTracker(
            ButtonPlace place,
            Func<long> nowMs,
            int initialTransitionCount = 0)
        {
            _reportId = place.ReportId;
            _index = place.ByteIndex;
            _mask = place.Mask;
            _now = nowMs ?? throw new ArgumentNullException(nameof(nowMs));
            _startedAtMs = _now();
            _transitionCount = initialTransitionCount;
        }

        /// <summary>
        /// True while the tuning menu is believed to be open, or while the
        /// tuning-menu button is currently held down.
        /// </summary>
        public bool IsOpen
        {
            get
            {
                lock (_lock)
                    return _open || _held;
            }
        }

        /// <summary>
        /// Monotonic count of tuning-menu state transitions (button open/close
        /// cycles and desync open detections). Lets frame-rate display drivers
        /// detect a complete open+close cycle that happened between two frames.
        /// </summary>
        public int TransitionCount => Volatile.Read(ref _transitionCount);

        /// <summary>
        /// Starts a fresh Button 28 stream. A release from the previous watch
        /// must never complete a press on this one, or vice versa.
        /// </summary>
        public Action<byte[], int> BeginInputWatch()
        {
            var source = new object();
            lock (_lock)
            {
                _inputSource = source;
                _held = false;
                _tuningChangedWhileHeld = false;
            }
            return (report, length) => OnInputReport(source, report, length);
        }

        internal void EndInputWatch()
        {
            lock (_lock)
            {
                _inputSource = null;
                _held = false;
                _tuningChangedWhileHeld = false;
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
            if (report == null || length <= _index || (_reportId != 0 && report[0] != _reportId))
                return;

            long now = _now();
            bool held = (report[_index] & _mask) != 0;

            lock (_lock)
            {
                if (_retired || source != _inputSource)
                    return;

                if (held && !_held)
                {
                    _held = true;
                    _openAtPress = _open;
                    _tuningChangedWhileHeld = false;
                    _pressStartMs = now;
                }
                else if (!held && _held)
                {
                    _held = false;
                    bool modeSwitched = _tuningChangedWhileHeld;
                    _tuningChangedWhileHeld = false;
                    long heldMs = now - _pressStartMs;
                    if (!_openAtPress)
                    {
                        // Starting from closed, any press (short tap or long hold) opens
                        // the menu — hold-to-switch Standard ↔ Advanced only activates
                        // once already inside the menu. If an FF 03 report already marked
                        // it open while held, keep it open without double-counting.
                        if (!_open)
                        {
                            _open = true;
                            Interlocked.Increment(ref _transitionCount);
                        }
                    }
                    else
                    {
                        // Starting from open: with a live col03 tuning stream, only an
                        // actual non-host FF 03 change during the hold means the firmware
                        // switched Standard ↔ Advanced (leaving the menu open). Releasing
                        // before it fires closes the menu with no timer dead zone.
                        bool stayedOpen = _hasTuningStream ? modeSwitched : heldMs >= LongHoldMs;
                        if (!stayedOpen)
                        {
                            _open = false;
                            Interlocked.Increment(ref _transitionCount);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Learns the latest tuning state from every col03 <c>FF 03</c> report.
        /// A first report could just be a read poll. Only an observed change
        /// outside connect grace and host operations can recover an open menu.
        /// </summary>
        public void OnTuningReport(byte[] report, bool hostOperationActive = false)
        {
            if (report == null || report.Length == 0)
                return;

            long now = _now();
            lock (_lock)
            {
                if (_retired || ReportsEqual(_lastTuningReport, report))
                    return;

                bool hasBaseline = _lastTuningReport != null;
                _lastTuningReport = (byte[])report.Clone();
                // While Button 28 is held in an open menu, a non-host FF 03 report
                // confirms the firmware's Standard ↔ Advanced switch actually fired
                // (even if no baseline report was seen before this hold).
                if (_held && _openAtPress && !hostOperationActive)
                    _tuningChangedWhileHeld = true;

                if (!hasBaseline || hostOperationActive || now - _startedAtMs < ConnectGraceMs)
                    return;

                if (!_open)
                {
                    _open = true;
                    Interlocked.Increment(ref _transitionCount);
                }
            }
        }

        /// <summary>
        /// Clears the open/held state (e.g. after a display test overwrote the
        /// screen). The attachment keeps its tuning baseline and elapsed grace.
        /// </summary>
        public void Reset()
        {
            lock (_lock)
            {
                if (_open || _held)
                    Interlocked.Increment(ref _transitionCount);
                _open = false;
                _held = false;
                _tuningChangedWhileHeld = false;
            }
        }

        private static bool ReportsEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                    return false;
            }
            return true;
        }
    }
}
