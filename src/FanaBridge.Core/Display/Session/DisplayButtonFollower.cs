using System;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Display.Session
{
    /// <summary>
    /// Keeps a <see cref="DisplayButtonTracker"/> fed while it is wanted, and judges the button
    /// as it was when each ITM push was read rather than when it is handled.
    /// </summary>
    public sealed class DisplayButtonFollower : IDisposable
    {
        /// <summary>How long after a watch fails to start or stops before another is tried.</summary>
        public const int RetryMs = 5_000;

        private readonly Func<object, ButtonPlace?> _locate;
        private readonly Func<object, Action<byte[], int>, IInputWatch> _startInputWatch;
        private readonly Func<long> _now;
        private readonly Action<string> _log;

        private readonly object _lock = new object();
        private object _transport;
        private string _attached;
        private bool _located;
        private ButtonPlace? _place;
        private bool _watchFailLogged;
        private volatile DisplayButtonTracker _tracker;
        private volatile IInputWatch _watch;
        private long _nextTryAt = long.MinValue / 2;

        // The button as it was when the push being handled was read.
        private bool? _touched;

        /// <param name="locate">Where the tuning-menu button sits in the given transport's input
        /// report; null when it has none.</param>
        /// <param name="startInputWatch">Starts reading the base's input reports on the given
        /// transport into the callback; null when it can't.</param>
        /// <param name="nowMs">The clock pushes are stamped with when read.</param>
        /// <param name="log">Told once per attachment whether the button can be followed.</param>
        public DisplayButtonFollower(
            Func<object, ButtonPlace?> locate,
            Func<object, Action<byte[], int>, IInputWatch> startInputWatch,
            Func<long> nowMs,
            Action<string> log = null)
        {
            _locate = locate ?? throw new ArgumentNullException(nameof(locate));
            _startInputWatch = startInputWatch ?? throw new ArgumentNullException(nameof(startInputWatch));
            _now = nowMs ?? throw new ArgumentNullException(nameof(nowMs));
            _log = log ?? (_ => { });
        }

        /// <summary>
        /// Follows the button on <paramref name="transport"/> while <paramref name="wanted"/>;
        /// <paramref name="attached"/> names what is attached, so a change starts afresh.
        /// False where it can't be followed.
        /// </summary>
        public bool Follow(bool wanted, object transport, string attached)
        {
            lock (_lock)
            {
                if (!wanted || !ReferenceEquals(transport, _transport) || attached != _attached)
                {
                    StopLocked();
                    _transport = transport;
                    _attached = attached;
                }
                if (!wanted || transport == null)
                    return false;
                if (!_located)
                {
                    _located = true;
                    try { _place = _locate(transport); }
                    catch { }
                    if (_place.HasValue)
                        _log("ITM Recovery: following the tuning-menu button (HID Button "
                             + DisplayButtonTracker.TuningMenuButton + ": report " + _place.Value.ReportId
                             + ", byte " + _place.Value.ByteIndex + ", mask 0x" + _place.Value.Mask.ToString("X2") + ")");
                    else
                        _log("ITM Recovery: the wheelbase reports no tuning-menu button (HID Button "
                             + DisplayButtonTracker.TuningMenuButton + ") — judging drops without it");
                }
                if (!_place.HasValue)
                    return false;

                long now = _now();
                var watch = _watch;
                if ((watch == null || !watch.IsAlive) && now >= _nextTryAt)
                {
                    StopWatchLocked();
                    _nextTryAt = now + RetryMs;
                    // A fresh tracker: what an earlier watch last saw may have changed unseen.
                    var tracker = new DisplayButtonTracker(_place.Value, _now);
                    try { _watch = _startInputWatch(transport, tracker.OnReport); }
                    catch { }
                    if (_watch != null)
                        _tracker = tracker;
                    if ((_watch == null || !_watch.IsAlive) && !_watchFailLogged)
                    {
                        _watchFailLogged = true;
                        _log("ITM Recovery: can't read the wheelbase's input reports — judging drops"
                             + " without the tuning-menu button, retrying every " + (RetryMs / 1000) + " s");
                    }
                }
                return true;
            }
        }

        /// <summary>
        /// Called with when each ITM push was read, on the <c>nowMs</c> clock, just before it is
        /// handled, from the thread that then asks <see cref="Touched"/>.
        /// </summary>
        public void OnPushHandling(long readAtMs)
        {
            var tracker = _tracker;
            var watch = _watch;
            _touched = tracker != null && watch != null && watch.IsAlive
                ? tracker.TouchedAt(readAtMs)
                : null;
        }

        /// <summary>Whether the button was touched when the push being handled was read: null
        /// when that can't be told.</summary>
        public bool? Touched() => _touched;

        /// <summary>Stops following until the next <see cref="Follow"/>.</summary>
        public void Stop()
        {
            lock (_lock)
                StopLocked();
        }

        public void Dispose() => Stop();

        private void StopLocked()
        {
            StopWatchLocked();
            _place = null;
            _located = false;
            _watchFailLogged = false;
            _transport = null;
            _attached = null;
            _nextTryAt = long.MinValue / 2;
        }

        private void StopWatchLocked()
        {
            try { _watch?.Dispose(); } catch { }
            _watch = null;
            _tracker = null;
            _touched = null;
        }
    }
}
