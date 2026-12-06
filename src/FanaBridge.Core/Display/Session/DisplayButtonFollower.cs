using System;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Display.Session
{
    /// <summary>
    /// Keeps a <see cref="DisplayButtonTracker"/> fed for the attached wheel while it is
    /// wanted, restarting the input watch if it stops.
    /// </summary>
    public sealed class DisplayButtonFollower : IDisposable
    {
        /// <summary>How long after a watch fails to start or stops before another is tried.</summary>
        public const int RetryMs = 5_000;

        private readonly Func<Action<byte[], int>, IInputWatch> _startWatch;
        private readonly Func<long> _now;
        private readonly object _lock = new object();

        private string _wheel;
        private string _module;
        private DisplayButtonTracker _tracker;
        private Func<bool?> _touched;
        private IInputWatch _watch;
        private long _nextTryAt = long.MinValue / 2;

        /// <param name="startWatch">Starts reading the base's input reports into the given
        /// callback; null when it can't.</param>
        public DisplayButtonFollower(Func<Action<byte[], int>, IInputWatch> startWatch, Func<long> nowMs)
        {
            _startWatch = startWatch ?? throw new ArgumentNullException(nameof(startWatch));
            _now = nowMs ?? throw new ArgumentNullException(nameof(nowMs));
        }

        /// <summary>
        /// Follows the button for this wheel and module while <paramref name="wanted"/>.
        /// Returns how to ask whether it was touched, or null where it can't be followed.
        /// </summary>
        public Func<bool?> Follow(bool wanted, string wheelCode, string moduleCode)
        {
            lock (_lock)
                return FollowLocked(wanted, wheelCode, moduleCode);
        }

        private Func<bool?> FollowLocked(bool wanted, string wheelCode, string moduleCode)
        {
            if (!wanted || wheelCode != _wheel || moduleCode != _module)
            {
                StopLocked();
                _wheel = wheelCode;
                _module = moduleCode;
            }
            if (!wanted)
                return null;
            if (_tracker == null)
            {
                _tracker = DisplayButtonTracker.For(wheelCode, moduleCode, _now);
                if (_tracker == null)
                    return null;
                _touched = _tracker.Touched;
            }

            long now = _now();
            if ((_watch == null || !_watch.IsAlive) && now >= _nextTryAt)
            {
                _watch?.Dispose();
                _watch = null;
                _nextTryAt = now + RetryMs;
                try { _watch = _startWatch(_tracker.OnReport); }
                catch { }
            }
            return _touched;
        }

        /// <summary>Stops following until the next <see cref="Follow"/>.</summary>
        public void Stop()
        {
            lock (_lock)
                StopLocked();
        }

        private void StopLocked()
        {
            try { _watch?.Dispose(); } catch { }
            _watch = null;
            _tracker = null;
            _touched = null;
            _wheel = null;
            _module = null;
            _nextTryAt = long.MinValue / 2;
        }

        public void Dispose() => Stop();
    }
}
