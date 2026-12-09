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
        private bool _watchFailLogged;
        private volatile TuningMenuTracker _tracker;
        private volatile IInputWatch _watch;
        private IDisposable _tuningTap;
        private long _nextTryAt = long.MinValue / 2;
        private bool _hasStartedForAttachment;
        private bool _preservedOpen;
        private int _baseTransitions;

        /// <param name="locate">Where HID Button 28 sits in the transport's col01 input report; null when absent.</param>
        /// <param name="startInputWatch">Starts reading col01 input reports on the transport; null when it can't.</param>
        /// <param name="tapTuningReports">Registers a non-consuming tap on col03 <c>FF 03</c> tuning reports; may be null.</param>
        /// <param name="nowMs">Monotonic millisecond clock.</param>
        /// <param name="isHostTuningActive">True while FanaBridge itself is reading/writing tuning state (suppresses elicited <c>FF 03</c>).</param>
        /// <param name="log">Told once per attachment whether the tuning-menu button can be followed.</param>
        public TuningMenuFollower(
            Func<object, ButtonPlace?> locate,
            Func<object, Action<byte[], int>, IInputWatch> startInputWatch,
            Func<object, Action<byte[]>, IDisposable> tapTuningReports,
            Func<long> nowMs,
            Func<bool> isHostTuningActive = null,
            Action<string> log = null)
        {
            _locate = locate ?? throw new ArgumentNullException(nameof(locate));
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
                if ((watch == null || !watch.IsAlive) && now >= _nextTryAt)
                {
                    bool restart = _hasStartedForAttachment;
                    StopWatchLocked(preserveOpen: restart);
                    _nextTryAt = now + RetryMs;
                    // On a transient col01 watch restart for the same transport and
                    // attachment, keep the last latched open state (and skip connect
                    // grace) so closing the menu after watch recovery does not invert
                    // the toggle. A disconnect, reseat, or Stop() clears _preservedOpen.
                    var tracker = new TuningMenuTracker(
                        _place.Value,
                        _now,
                        initialOpen: restart && _preservedOpen,
                        connectGraceMs: restart ? 0 : TuningMenuTracker.DefaultConnectGraceMs,
                        initialTransitionCount: Volatile.Read(ref _baseTransitions));
                    IInputWatch started = null;
                    try { started = _startInputWatch(transport, tracker.OnInputReport); }
                    catch { }

                    if (started != null && started.IsAlive)
                    {
                        _hasStartedForAttachment = true;
                        _preservedOpen = false;
                        _watch = started;
                        _tracker = tracker;
                        // Only tap FF 03 while the Button 28 watch is alive: without Button 28
                        // to detect closing the menu, an FF 03 latch could never be cleared.
                        if (_tapTuningReports != null)
                        {
                            try
                            {
                                _tuningTap = _tapTuningReports(transport, report =>
                                {
                                    if (!_isHostTuningActive())
                                        tracker.OnTuningReport(report);
                                });
                            }
                            catch { }
                        }
                    }
                    else
                    {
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

        /// <summary>Clears any open state on the active tracker without restarting the watch.</summary>
        public void Reset()
        {
            lock (_lock)
            {
                _preservedOpen = false;
                _tracker?.Reset();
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
            StopWatchLocked(preserveOpen: false);
            _hasStartedForAttachment = false;
            _preservedOpen = false;
            _place = null;
            _located = false;
            _watchFailLogged = false;
            _transport = null;
            _attached = null;
            _nextTryAt = long.MinValue / 2;
        }

        private void StopWatchLocked(bool preserveOpen)
        {
            try { _tuningTap?.Dispose(); } catch { }
            _tuningTap = null;
            try { _watch?.Dispose(); } catch { }
            _watch = null;
            var old = _tracker;
            if (old != null)
            {
                if (preserveOpen)
                    _preservedOpen = old.LatchedOpen;
                // Record the tracker's transition count before clearing _tracker so
                // TransitionCount stays monotonic for concurrent lock-free readers.
                Volatile.Write(ref _baseTransitions, old.TransitionCount);
                _tracker = null;
            }
        }
    }
}
