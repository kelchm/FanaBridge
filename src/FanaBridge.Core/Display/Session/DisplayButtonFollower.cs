using System;
using System.Collections.Generic;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Display.Session
{
    /// <summary>
    /// Keeps a <see cref="DisplayButtonTracker"/> fed while it is wanted, and notes when each
    /// ITM push was read, so the button can be judged as it was when the push arrived rather
    /// than when it is handled.
    /// </summary>
    public sealed class DisplayButtonFollower : IDisposable
    {
        /// <summary>How long after a watch fails to start or stops before another is tried.</summary>
        public const int RetryMs = 5_000;

        // Pushes read but not yet handled that are remembered; more than a frame's worth.
        private const int MaxUnhandled = 64;

        private readonly Func<object, ButtonPlace?> _locate;
        private readonly Func<object, Action<byte[], int>, IInputWatch> _startInputWatch;
        private readonly Func<object, Action<byte[]>, IDisposable> _tapPushes;
        private readonly Func<long> _now;
        private readonly Action<string> _log;

        private readonly object _lock = new object();
        private object _transport;
        private string _attached;
        private bool _located;
        private bool _watchFailLogged;
        private volatile DisplayButtonTracker _tracker;
        private volatile IInputWatch _watch;
        private IDisposable _tap;
        private long _nextTryAt = long.MinValue / 2;

        // Pushes read and when, oldest first. Under itself: added on the reader thread.
        private readonly List<KeyValuePair<byte[], long>> _read = new List<KeyValuePair<byte[], long>>();

        // The button as it was when the push being handled arrived.
        private bool? _touched;

        /// <param name="locate">Where the tuning-menu button sits in the given transport's input
        /// report; null when it has none.</param>
        /// <param name="startInputWatch">Starts reading the base's input reports on the given
        /// transport into the callback; null when it can't.</param>
        /// <param name="tapPushes">Has the given transport hand each ITM push to the callback as
        /// it is read; null when it can't.</param>
        /// <param name="log">Told once per attachment whether the button can be followed.</param>
        public DisplayButtonFollower(
            Func<object, ButtonPlace?> locate,
            Func<object, Action<byte[], int>, IInputWatch> startInputWatch,
            Func<object, Action<byte[]>, IDisposable> tapPushes,
            Func<long> nowMs,
            Action<string> log = null)
        {
            _locate = locate ?? throw new ArgumentNullException(nameof(locate));
            _startInputWatch = startInputWatch ?? throw new ArgumentNullException(nameof(startInputWatch));
            _tapPushes = tapPushes ?? throw new ArgumentNullException(nameof(tapPushes));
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
                    ButtonPlace? place = null;
                    try { place = _locate(transport); }
                    catch { }
                    if (place.HasValue)
                    {
                        _tracker = new DisplayButtonTracker(place.Value, _now);
                        _log("ITM Recovery: following the tuning-menu button (HID Button "
                             + DisplayButtonTracker.TuningMenuButton + ": report " + place.Value.ReportId
                             + ", byte " + place.Value.ByteIndex + ", mask 0x" + place.Value.Mask.ToString("X2") + ")");
                    }
                    else
                        _log("ITM Recovery: the wheelbase reports no tuning-menu button (HID Button "
                             + DisplayButtonTracker.TuningMenuButton + ") — judging drops without it");
                }
                if (_tracker == null)
                    return false;

                long now = _now();
                var watch = _watch;
                if ((watch == null || !watch.IsAlive) && now >= _nextTryAt)
                {
                    StopReadsLocked();
                    _nextTryAt = now + RetryMs;
                    try { _tap = _tapPushes(transport, OnPushRead); }
                    catch { }
                    try { _watch = _startInputWatch(transport, _tracker.OnReport); }
                    catch { }
                    if (_watch == null && !_watchFailLogged)
                    {
                        _watchFailLogged = true;
                        _log("ITM Recovery: can't read the wheelbase's input reports — judging drops"
                             + " without the tuning-menu button, retrying every " + (RetryMs / 1000) + " s");
                    }
                }
                return true;
            }
        }

        // Reader thread: note when the push was read.
        private void OnPushRead(byte[] report)
        {
            long now = _now();
            lock (_read)
            {
                if (_read.Count >= MaxUnhandled)
                    _read.RemoveAt(0);
                _read.Add(new KeyValuePair<byte[], long>(report, now));
            }
        }

        /// <summary>
        /// Called with each ITM push just before it is handled, from the thread that then asks
        /// <see cref="Touched"/>.
        /// </summary>
        public void OnPushHandling(byte[] report)
        {
            long? readAt = null;
            lock (_read)
            {
                for (int i = 0; i < _read.Count; i++)
                {
                    if (SameReport(_read[i].Key, report))
                    {
                        readAt = _read[i].Value;
                        _read.RemoveRange(0, i + 1);
                        break;
                    }
                }
            }
            var tracker = _tracker;
            var watch = _watch;
            _touched = readAt.HasValue && tracker != null && watch != null && watch.IsAlive
                ? tracker.TouchedAt(readAt.Value)
                : null;
        }

        /// <summary>Whether the button was touched when the push being handled arrived: null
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
            StopReadsLocked();
            _tracker = null;
            _located = false;
            _watchFailLogged = false;
            _transport = null;
            _attached = null;
            _nextTryAt = long.MinValue / 2;
        }

        private void StopReadsLocked()
        {
            try { _watch?.Dispose(); } catch { }
            try { _tap?.Dispose(); } catch { }
            _watch = null;
            _tap = null;
            lock (_read)
                _read.Clear();
            _touched = null;
        }

        private static bool SameReport(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }
    }
}
