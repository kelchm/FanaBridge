#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Security;

namespace FanaBridge.Core.Tracing
{
    /// <summary>
    /// Wall-clock UTC with sub-microsecond resolution. .NET Framework's
    /// <see cref="DateTime.UtcNow"/> follows the system tick (about a
    /// millisecond, up to 15.6 ms on some machines).
    /// <c>GetSystemTimePreciseAsFileTime</c> reads the same clock at QPC
    /// resolution. The trace stamps events with QPC itself, which never steps;
    /// this clock only supplies the UTC half of each session's anchor pair.
    /// Falls back to <see cref="DateTime.UtcNow"/> where the call is missing.
    /// </summary>
    public static class PreciseClock
    {
        private static bool _precise = true;

        [DllImport("kernel32.dll")]
        [SuppressUnmanagedCodeSecurity]
        private static extern void GetSystemTimePreciseAsFileTime(out long fileTime);

        /// <summary>Current UTC time as <see cref="DateTime.Ticks"/>.</summary>
        public static long UtcTicks()
        {
            if (_precise)
            {
                try
                {
                    GetSystemTimePreciseAsFileTime(out long fileTime);
                    return DateTime.FromFileTimeUtc(fileTime).Ticks;
                }
                catch (EntryPointNotFoundException)
                {
                    _precise = false;
                }
            }
            return DateTime.UtcNow.Ticks;
        }

        /// <summary>Current UTC time.</summary>
        public static DateTime UtcNow() => new DateTime(UtcTicks(), DateTimeKind.Utc);
    }
}
