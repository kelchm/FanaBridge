using System;
using System.Threading;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Display.Session
{
    /// <summary>
    /// Keeps a <see cref="TuningMenuTracker"/> fed from the base's col01 input
    /// stream (HID Button 28) and col03 tuning stream (<c>FF 03</c> tap) while a
    /// basic OLED display is configured to show a built-in logo screen.
    /// </summary>
    public sealed class TuningMenuFollower : IDisposable
    {
        /// <summary>How long after a watch fails to start or stops before another is tried.</summary>
        public const int RetryMs = DisplayButtonFollower.RetryMs;

        private readonly Func<object, ButtonPlace?> _locate;
        private readonly Func<object, AxisPlace?> _locateClutchAxis;
        private readonly Func<object, Action<byte[], int>, IInputWatch> _startInputWatch;
        private readonly Func<object, Action<byte[]>, IDisposable> _tapTuningReports;
        private readonly Func<long> _now;
        private readonly Func<bool> _isHostTuningActive;
        private readonly Action<string> _log;

        private readonly object _lock = new object();
        private object _transport;
        private string _attached;
        private bool _located;
        private ButtonPlace? _place;
        private AxisPlace? _clutchAxis;
        private bool _watchFailLogged;
        private volatile TuningMenuTracker _tracker;
        private volatile IInputWatch _watch;
        private IDisposable _tuningTap;
        private long _nextTryAt = long.MinValue / 2;
        private int _baseTransitions;

        /// <param name="locate">Where HID Button 28 sits in the transport's col01 input report; null when absent.</param>
        /// <param name="startInputWatch">Starts reading col01 input reports on the transport; null when it can't.</param>
        /// <param name="tapTuningReports">Registers a non-consuming tap on col03 <c>FF 03</c> tuning reports; may be null.</param>
        /// <param name="nowMs">Monotonic millisecond clock.</param>
        /// <param name="isHostTuningActive">True while FanaBridge itself is reading/writing tuning state (update the baseline only).</param>
        /// <param name="log">Told once per attachment whether the tuning-menu button can be followed.</param>
        /// <param name="locateClutchAxis">Optional lookup for the col01 analog clutch axis (Y) used to pause during CBP holds.</param>
        public TuningMenuFollower(
            Func<object, ButtonPlace?> locate,
            Func<object, Action<byte[], int>, IInputWatch> startInputWatch,
            Func<object, Action<byte[]>, IDisposable> tapTuningReports,
            Func<long> nowMs,
            Func<bool> isHostTuningActive = null,
            Action<string> log = null,
            Func<object, AxisPlace?> locateClutchAxis = null)
        {
            _locate = locate ?? throw new ArgumentNullException(nameof(locate));
            _locateClutchAxis = locateClutchAxis;
            _startInputWatch = startInputWatch ?? throw new ArgumentNullException(nameof(startInputWatch));
            _tapTuningReports = tapTuningReports;
            _now = nowMs ?? throw new ArgumentNullException(nameof(nowMs));
            _isHostTuningActive = isHostTuningActive ?? (() => false);
            _log = log ?? (_ => { });
        }

        /// <summary>
        /// Follows the tuning menu on <paramref name="transport"/> while
        /// <paramref name="wanted"/>; <paramref name="attached"/> identifies the
        /// current attachment generation so swaps or reseats start afresh.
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
                    if (_locateClutchAxis != null)
                    {
                        try { _clutchAxis = _locateClutchAxis(transport); }
                        catch { }
                    }
                    if (_place.HasValue)
                        _log("Built-in display: following the tuning-menu button (HID Button "
                             + DisplayButtonTracker.TuningMenuButton + ": report " + _place.Value.ReportId
                             + ", byte " + _place.Value.ByteIndex + ", mask 0x" + _place.Value.Mask.ToString("X2") + ")");
                    else
                        _log("Built-in display: the wheelbase reports no tuning-menu button (HID Button "
                             + DisplayButtonTracker.TuningMenuButton + ") — built-in logo will not pause for the tuning menu");
                }
                if (!_place.HasValue)
                    return false;

                long now = _now();
                var watch = _watch;
                if (watch != null && !watch.IsAlive)
                {
                    _watch = null;
                    _tracker.EndInputWatch();
                    try { watch.Dispose(); } catch { }
                }
                if (_watch == null && now >= _nextTryAt)
                {
                    _nextTryAt = now + RetryMs;

                    // Only the button stream restarts. Keep the attachment's tracker
                    // and tap so even an FF 03 already queued for delivery reaches it.
                    var tracker = _tracker ?? new TuningMenuTracker(
                        _place.Value, _now, initialTransitionCount: Volatile.Read(ref _baseTransitions),
                        clutchAxis: _clutchAxis);
                    IInputWatch started = null;
                    try { started = _startInputWatch(transport, tracker.BeginInputWatch()); }
                    catch { }

                    if (started != null && started.IsAlive)
                    {
                        _tracker = tracker;
                        _watch = started;
                        // Subscribe only after the first successful watch. IsOpen
                        // stays false during outages even if an edit arrives.
                        if (_tuningTap == null && _tapTuningReports != null)
                        {
                            try
                            {
                                _tuningTap = _tapTuningReports(transport, report =>
                                    tracker.OnTuningReport(report, _isHostTuningActive()));
                            }
                            catch { }
                        }
                        tracker.HasTuningStream = _tuningTap != null;
                    }
                    else
                    {
                        tracker.EndInputWatch();
                        try { started?.Dispose(); } catch { }
                        if (!_watchFailLogged)
                        {
                            _watchFailLogged = true;
                            _log("Built-in display: can't read the wheelbase's input reports — built-in logo"
                                 + " will not pause for the tuning menu, retrying every " + (RetryMs / 1000) + " s");
                        }
                    }
                }
                return true;
            }
        }

        /// <summary>
        /// True while the col01 watch is alive and the tracker reports the tuning
        /// menu open. Safe to read from any thread without taking the follower lock.
        /// </summary>
        public bool IsOpen
        {
            get
            {
                var tracker = _tracker;
                var watch = _watch;
                return tracker != null && watch != null && watch.IsAlive && tracker.IsOpen;
            }
        }

        /// <summary>
        /// Monotonic count of tuning-menu state transitions across the follower's
        /// lifetime, lock-free so the display driver can detect an open+close cycle
        /// that finished between two frames.
        /// </summary>
        public int TransitionCount
        {
            get
            {
                var tracker = _tracker;
                return tracker != null ? tracker.TransitionCount : Volatile.Read(ref _baseTransitions);
            }
        }

        /// <summary>Stops following until the next <see cref="Follow"/>.</summary>
        public void Stop()
        {
            lock (_lock)
                StopLocked();
        }

        public void Dispose() => Stop();

        private void StopLocked()
        {
            var tracker = _tracker;
            if (tracker != null)
            {
                // Freeze the count before detaching. Both streams can have
                // callbacks in flight after their subscriptions are disposed.
                Volatile.Write(ref _baseTransitions, tracker.Retire());
                _tracker = null;
            }
            try { _tuningTap?.Dispose(); } catch { }
            _tuningTap = null;
            try { _watch?.Dispose(); } catch { }
            _watch = null;
            _place = null;
            _clutchAxis = null;
            _located = false;
            _watchFailLogged = false;
            _transport = null;
            _attached = null;
            _nextTryAt = long.MinValue / 2;
        }
    }
}
