using System;

namespace FanaBridge.Display
{
    /// <summary>
    /// How long the screen picked for no game has been up, for its time limit: counted from
    /// the first frame without a game, started again when either no-game setting changes,
    /// and zero while a game runs. Each display driver keeps its own.
    /// </summary>
    internal sealed class NoGameTimer
    {
        private long? _sinceMs;
        private string _mode;
        private int _minutes;

        public NoGameTimer(string mode, int minutes)
        {
            _mode = mode;
            _minutes = minutes;
        }

        public TimeSpan Elapsed(bool gameRunning, string mode, int minutes, long nowMs)
        {
            if (mode != _mode || minutes != _minutes)
            {
                _mode = mode;
                _minutes = minutes;
                if (_sinceMs.HasValue)
                    _sinceMs = nowMs;
            }

            if (gameRunning)
            {
                _sinceMs = null;
                return TimeSpan.Zero;
            }

            // A clock set backwards restarts the limit instead of stretching it.
            if (!_sinceMs.HasValue || nowMs < _sinceMs.Value)
                _sinceMs = nowMs;
            return TimeSpan.FromMilliseconds(nowMs - _sinceMs.Value);
        }

        /// <summary>Whether a no-game screen with this limit is still up after
        /// <paramref name="elapsed"/>. A limit at or below zero is none.</summary>
        public static bool StillUp(int limitMinutes, TimeSpan elapsed) =>
            limitMinutes <= 0 || elapsed < TimeSpan.FromMinutes(limitMinutes);
    }
}
