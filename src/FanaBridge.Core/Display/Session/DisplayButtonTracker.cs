using System;
using System.Threading;

namespace FanaBridge.Core.Display.Session
{
    /// <summary>
    /// Follows the button used to change ITM pages, on the setups where the wheelbase's input
    /// report shows it, so a drop to the Legacy page can be told apart from one made by other
    /// software. Fed from an input reader thread and read from the device update thread.
    /// </summary>
    public sealed class DisplayButtonTracker
    {
        /// <summary>How long after the button is let go a page change is still put down to it.
        /// Page changes have been seen to arrive within about 0.1 s of letting go.</summary>
        public const int DefaultTouchWindowMs = 500;

        // With no input report for this long, nothing is known about the button.
        private const int StaleAfterMs = 1_000;

        private readonly int _index;
        private readonly byte _mask;
        private readonly Func<long> _now;

        // Interlocked: 64-bit reads and writes are not atomic in a 32-bit process.
        private long _lastReportAt = long.MinValue / 2;
        private long _lastHeldAt = long.MinValue / 2;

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
            if ((report[_index] & _mask) != 0)
                Interlocked.Exchange(ref _lastHeldAt, now);
            Interlocked.Exchange(ref _lastReportAt, now);
        }

        /// <summary>
        /// True while the button is held or within <see cref="TouchWindowMs"/> of letting it
        /// go, false otherwise, or null when no input report has arrived lately.
        /// </summary>
        public bool? Touched()
        {
            long now = _now();
            if (now - Interlocked.Read(ref _lastReportAt) > StaleAfterMs)
                return null;
            return now - Interlocked.Read(ref _lastHeldAt) <= TouchWindowMs;
        }
    }
}
