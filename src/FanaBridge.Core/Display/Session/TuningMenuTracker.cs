using System;
using System.Threading;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Display.Session
{
    /// <summary>
    /// Tracks whether the wheel's on-screen tuning/setup menu is open so a basic
    /// OLED display's periodic built-in logo refresh (<c>0x50</c>) does not
    /// overwrite it. Fed from the col01 input watch thread (HID Button 28) and
    /// optionally from the col03 reader thread (unsolicited <c>FF 03</c> tuning
    /// pushes); asked from the device update thread.
    ///
    /// Hardware-grounded on CS DD+ + Podium Hub + PBMR:
    /// - HID Button 28 fires cleanly on every tuning-menu press and release.
    /// - The PBMR tuning menu does NOT auto-close (observed >50 s with hands off),
    ///   so there is no short inactivity timeout.
    /// - Holding Button 28 (~2–3 s) toggles Standard ↔ Advanced menu mode without
    ///   closing an open menu; a release after <see cref="LongHoldMs"/> leaves the
    ///   open/closed state unchanged (if a closed-menu hold toggles mode, the base
    ///   pushes a changed <c>FF 03</c> report which marks it open).
    /// - In-menu navigation inputs are swallowed by firmware; editing a value emits
    ///   an unsolicited col03 <c>FF 03</c> report, which recovers from desync if the
    ///   menu was already open before watching started (after the initial connect-time
    ///   <c>FF 03</c> push window, ignoring identical read-poll replies).
    /// </summary>
    public sealed class TuningMenuTracker
    {
        /// <summary>
        /// Holding the tuning-menu button at least this long switches between
        /// Standard and Advanced tuning mode rather than toggling open/closed.
        /// </summary>
        public const int DefaultLongHoldMs = 1_500;

        /// <summary>
        /// Grace window after tracker creation during which an unsolicited
        /// <c>FF 03</c> report is ignored: wheelbases push one tuning report
        /// ~0.1–1 s after connect/power-on without the tuning menu being open.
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
        private long _pressStartMs;
        private byte[] _lastTuningReport;
        private int _transitionCount;

        /// <summary>Minimum hold duration (ms) treated as a Standard/Advanced mode hold rather than a close tap.</summary>
        public int LongHoldMs { get; set; } = DefaultLongHoldMs;

        /// <summary>Initial window (ms) after creation in which <c>FF 03</c> reports are ignored as connect-time pushes.</summary>
        public int ConnectGraceMs { get; set; }

        /// <param name="place">Where HID Button 28 sits in the col01 input report.</param>
        /// <param name="nowMs">Monotonic millisecond clock.</param>
        /// <param name="initialOpen">Optional carried-over open state across a transient col01 watch restart.</param>
        /// <param name="connectGraceMs">Initial connect-grace window (pass 0 on same-connection watch restarts).</param>
        /// <param name="initialTransitionCount">Starting value for <see cref="TransitionCount"/> so counts stay monotonic across restarts.</param>
        public TuningMenuTracker(
            ButtonPlace place,
            Func<long> nowMs,
            bool initialOpen = false,
            int connectGraceMs = DefaultConnectGraceMs,
            int initialTransitionCount = 0)
        {
            _reportId = place.ReportId;
            _index = place.ByteIndex;
            _mask = place.Mask;
            _now = nowMs ?? throw new ArgumentNullException(nameof(nowMs));
            _startedAtMs = _now();
            _open = initialOpen;
            ConnectGraceMs = connectGraceMs;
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
        /// The latched open/closed state excluding a transient button hold —
        /// used to preserve menu state across a same-connection col01 watch restart.
        /// </summary>
        internal bool LatchedOpen
        {
            get
            {
                lock (_lock)
                    return _open;
            }
        }

        /// <summary>
        /// Monotonic count of tuning-menu state transitions (button open/close
        /// cycles and desync open detections). Lets frame-rate display drivers
        /// detect a complete open+close cycle that happened between two frames.
        /// </summary>
        public int TransitionCount => Volatile.Read(ref _transitionCount);

        /// <summary>Takes one col01 input report, report id first.</summary>
        public void OnInputReport(byte[] report, int length)
        {
            if (report == null || length <= _index || (_reportId != 0 && report[0] != _reportId))
                return;

            long now = _now();
            bool held = (report[_index] & _mask) != 0;

            lock (_lock)
            {
                if (held && !_held)
                {
                    _held = true;
                    _pressStartMs = now;
                }
                else if (!held && _held)
                {
                    _held = false;
                    long heldMs = now - _pressStartMs;
                    if (heldMs < LongHoldMs)
                    {
                        _open = !_open;
                        Interlocked.Increment(ref _transitionCount);
                    }
                }
            }
        }

        /// <summary>
        /// Notifies the tracker of an unsolicited col03 <c>FF 03</c> tuning report
        /// (after filtering out FanaBridge's own tuning reads). Outside the initial
        /// connect grace window, a changed report marks the menu open to recover
        /// from desync when the menu was already open before watching started.
        /// Identical reports (such as external read polls) are ignored.
        /// </summary>
        public void OnTuningReport(byte[] report)
        {
            if (report == null || report.Length == 0)
                return;

            long now = _now();
            lock (_lock)
            {
                bool sameAsLast = ReportsEqual(_lastTuningReport, report);
                _lastTuningReport = (byte[])report.Clone();

                if (now - _startedAtMs < ConnectGraceMs)
                    return;

                if (sameAsLast)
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
        /// screen) without restarting the initial connect grace window.
        /// </summary>
        public void Reset()
        {
            lock (_lock)
            {
                if (_open || _held)
                    Interlocked.Increment(ref _transitionCount);
                _open = false;
                _held = false;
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
