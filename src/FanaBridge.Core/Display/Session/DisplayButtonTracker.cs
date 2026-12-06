using System;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Display.Session
{
    /// <summary>
    /// Follows the wheel's tuning-menu button, which also changes ITM pages, so a drop to the
    /// Legacy page can be told apart from one made by other software. Fed from an input reader
    /// thread; asked from any thread.
    /// </summary>
    public sealed class DisplayButtonTracker
    {
        /// <summary>The HID button the wheelbase reports the wheel's tuning-menu button as.</summary>
        public const int TuningMenuButton = 28;

        /// <summary>How long before a page push the button may have been let go for the push to
        /// be put down to it. Pushes have been seen within about 0.1 s of letting go.</summary>
        public const int DefaultTouchWindowMs = 1_500;

        // The input and the push are read on different threads, so a press seen a little
        // after the push still counts.
        private const int ReadSkewMs = 50;

        // Presses remembered: more than can happen in the touch window.
        private const int Remembered = 8;

        private readonly byte _reportId;
        private readonly int _index;
        private readonly byte _mask;
        private readonly Func<long> _now;
        private readonly object _lock = new object();

        // Under _lock: when each remembered press started and ended. The base reports only
        // changes, so a press ends when its release is reported, and one still held hasn't.
        private readonly long[] _pressStart = new long[Remembered];
        private readonly long[] _pressEnd = new long[Remembered];
        private int _presses;
        private bool _held;
        private bool _seen;
        // When the first report came: what the button did before it is unknown.
        private long _firstSeenAt;

        public int TouchWindowMs { get; set; } = DefaultTouchWindowMs;

        /// <param name="place">Where the button sits in the input report.</param>
        public DisplayButtonTracker(ButtonPlace place, Func<long> nowMs)
        {
            _reportId = place.ReportId;
            _index = place.ByteIndex;
            _mask = place.Mask;
            _now = nowMs ?? throw new ArgumentNullException(nameof(nowMs));
        }

        /// <summary>Takes one input report, report id first.</summary>
        public void OnReport(byte[] report, int length)
        {
            if (report == null || length <= _index || (_reportId != 0 && report[0] != _reportId))
                return;
            long now = _now();
            bool held = (report[_index] & _mask) != 0;
            lock (_lock)
            {
                if (held && !_held)
                    _pressStart[_presses++ % Remembered] = now;
                else if (!held && _held)
                    _pressEnd[(_presses - 1) % Remembered] = now;
                if (!_seen)
                    _firstSeenAt = now;
                _held = held;
                _seen = true;
            }
        }

        /// <summary>
        /// Whether the button was held at <paramref name="at"/> or let go within
        /// <see cref="TouchWindowMs"/> before it; null when that window reaches back before the
        /// first input report and no press shows. The base sends a report when something in it
        /// changes, so none since means none changed.
        /// </summary>
        public bool? TouchedAt(long at)
        {
            lock (_lock)
            {
                if (!_seen)
                    return null;
                int count = Math.Min(_presses, Remembered);
                for (int i = 0; i < count; i++)
                {
                    int slot = (_presses - 1 - i) % Remembered;
                    long end = i == 0 && _held ? long.MaxValue : _pressEnd[slot];
                    if (_pressStart[slot] <= at + ReadSkewMs && end >= at - TouchWindowMs)
                        return true;
                }
                return at - TouchWindowMs < _firstSeenAt ? (bool?)null : false;
            }
        }
    }
}
