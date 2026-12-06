using System;

namespace FanaBridge.Core.Display.Session
{
    /// <summary>
    /// Follows the button used to change ITM pages, on the setups where the wheelbase's input
    /// report shows it, so a drop to the Legacy page can be told apart from one made by other
    /// software. Fed from an input reader thread; asked from any thread.
    /// </summary>
    public sealed class DisplayButtonTracker
    {
        /// <summary>How long before a page push the button may have been let go for the push to
        /// be put down to it. Pushes have been seen within about 0.1 s of letting go.</summary>
        public const int DefaultTouchWindowMs = 500;

        // The input and the push are read on different threads, so a press seen a little
        // after the push still counts.
        private const int ReadSkewMs = 50;

        // With no input report for this long around a push, nothing is known about the button.
        private const int StaleAfterMs = 1_000;

        // Presses remembered: more than can happen in the touch window.
        private const int Remembered = 8;

        private readonly int _index;
        private readonly byte _mask;
        private readonly Func<long> _now;
        private readonly object _lock = new object();

        // Under _lock: when each remembered press started and when it was last seen held.
        private readonly long[] _pressStart = new long[Remembered];
        private readonly long[] _pressEnd = new long[Remembered];
        private int _presses;
        private bool _held;
        private long _lastReportAt = long.MinValue / 2;

        public int TouchWindowMs { get; set; } = DefaultTouchWindowMs;

        private DisplayButtonTracker(int index, byte mask, Func<long> nowMs)
        {
            _index = index;
            _mask = mask;
            _now = nowMs;
        }

        /// <summary>
        /// A tracker for the attached wheel, or null where the button's place in the input
        /// report isn't known. Known only for a Podium Button Module Endurance on a Podium Hub:
        /// input report 1, byte 4, bit 7, set while the button by the display is held.
        /// </summary>
        public static DisplayButtonTracker For(string wheelCode, string moduleCode, Func<long> nowMs)
        {
            if (wheelCode == "PHUB" && moduleCode == "PBME")
                return new DisplayButtonTracker(4, 0x80, nowMs ?? throw new ArgumentNullException(nameof(nowMs)));
            return null;
        }

        /// <summary>Takes one input report, report id first.</summary>
        public void OnReport(byte[] report, int length)
        {
            if (report == null || length <= _index || report[0] != 1)
                return;
            long now = _now();
            bool held = (report[_index] & _mask) != 0;
            lock (_lock)
            {
                if (held)
                {
                    int slot = (_held ? _presses - 1 : _presses++) % Remembered;
                    if (!_held) _pressStart[slot] = now;
                    _pressEnd[slot] = now;
                }
                _held = held;
                _lastReportAt = now;
            }
        }

        /// <summary>
        /// Whether the button was held at <paramref name="at"/> or let go within
        /// <see cref="TouchWindowMs"/> before it; null when input reports weren't arriving
        /// around then.
        /// </summary>
        public bool? TouchedAt(long at)
        {
            lock (_lock)
            {
                if (_lastReportAt < at - StaleAfterMs || _now() - _lastReportAt > StaleAfterMs)
                    return null;
                int count = Math.Min(_presses, Remembered);
                for (int i = 0; i < count; i++)
                {
                    int slot = (_presses - 1 - i) % Remembered;
                    if (_pressStart[slot] <= at + ReadSkewMs && _pressEnd[slot] >= at - TouchWindowMs)
                        return true;
                }
                return false;
            }
        }
    }
}
