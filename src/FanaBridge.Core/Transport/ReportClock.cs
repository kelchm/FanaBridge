using System.Diagnostics;

namespace FanaBridge.Core.Transport
{
    /// <summary>
    /// The monotonic clock input reports are stamped with as they are read, so times taken on
    /// different reader threads can be compared.
    /// </summary>
    public static class ReportClock
    {
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        public static long NowMs => (long)(Stopwatch.GetTimestamp() * MsPerTick);
    }
}
