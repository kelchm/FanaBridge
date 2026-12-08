using System;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Rumble
{
    /// <summary>
    /// Sends the wheel rim's vibration motor levels on col01
    /// (<c>F8 09 01 03</c>, see docs/reference/protocol.md).
    /// </summary>
    /// <remarks>
    /// A level stays in force until the next report: nothing has to be resent
    /// to keep a motor running, and nothing but a zero report stops one. So
    /// this sends only changes, never holds a stop back, and remembers whether
    /// a stop is still owed.
    ///
    /// It belongs to the base and every device shares it. Each caller names
    /// itself when it sets a level, so that one device's stop cannot end what
    /// another is driving. Three things do not depend on any caller behaving:
    /// a stop that was not delivered stays owed, a level nobody has renewed is
    /// stopped by <see cref="StopIfStale"/>, and after <see cref="Retire"/>
    /// nothing can start a motor again.
    /// </remarks>
    public class RumbleEncoder
    {
        /// <summary>Motors the report addresses.</summary>
        public const int MotorCount = 2;

        private const int ReportLength = 8;

        private readonly IDeviceTransport _transport;
        private readonly Func<long> _clockMs;
        private readonly object _sync = new object();
        private readonly byte[] _report = new byte[ReportLength];

        private byte _motor1;
        private byte _motor2;
        private bool _active;
        private bool _retired;
        private object _owner;
        private long _lastChangeMs;
        private long _lastRenewedMs;
        private long _stopFailedMs = long.MinValue;

        public RumbleEncoder(IDeviceTransport transport, Func<long> clockMs = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _clockMs = clockMs ?? (() => ReportClock.NowMs);
        }

        /// <summary>
        /// The shortest time between two reports that change a running level.
        /// Levels arrive every frame and dither between neighbours; without
        /// this the col01 channel would carry a report per frame. A stop is
        /// never held back.
        /// </summary>
        public int MinChangeIntervalMs { get; set; } = 30;

        /// <summary>
        /// How long <see cref="StopIfStale"/> waits after a stop that was not
        /// delivered before it tries again, so a channel that keeps failing is
        /// not written to on every tick.
        /// </summary>
        public int StopRetryIntervalMs { get; set; } = 250;

        /// <summary>
        /// Whether the last report the wheel took had a motor on, so that a
        /// stop is still owed.
        /// </summary>
        public bool IsActive
        {
            get { lock (_sync) return _active; }
        }

        /// <summary>The wire level for a strength from 0 to 100 percent.</summary>
        public static byte LevelFromPercent(int percent)
        {
            if (percent <= 0) return 0;
            if (percent >= 100) return 0xFF;
            return (byte)(percent * 255 / 100);
        }

        /// <summary>
        /// Sets both motors for <paramref name="owner"/>, which takes them over
        /// from whoever set them last. Returns true when the level is in force
        /// or was held back by <see cref="MinChangeIntervalMs"/>; false when
        /// the report was not delivered or the encoder is retired. A call that
        /// returns true renews the level for <see cref="StopIfStale"/>.
        /// </summary>
        public bool Set(object owner, byte motor1, byte motor2)
        {
            lock (_sync)
            {
                if (motor1 == 0 && motor2 == 0)
                    return StopFor(owner);

                if (_retired)
                    return false;

                long now = _clockMs();
                bool sameLevel = _active && motor1 == _motor1 && motor2 == _motor2;
                bool heldBack = _active && now - _lastChangeMs < MinChangeIntervalMs;

                if (!sameLevel && !heldBack)
                {
                    if (!Send(motor1, motor2))
                        return false;

                    _motor1 = motor1;
                    _motor2 = motor2;
                    _active = true;
                    _lastChangeMs = now;

                    // Read again: a slow write must not make the level it just
                    // delivered look old.
                    now = _clockMs();
                }

                _owner = owner;
                _lastRenewedMs = now;
                return true;
            }
        }

        /// <summary>
        /// Stops both motors if <paramref name="owner"/> was the last to set
        /// them. Another caller's level is left alone. Returns false when the
        /// stop was not delivered; it stays owed.
        /// </summary>
        public bool Stop(object owner)
        {
            lock (_sync)
                return StopFor(owner);
        }

        private bool StopFor(object owner)
        {
            if (_active && !ReferenceEquals(_owner, owner))
                return true;

            return StopLocked();
        }

        /// <summary>
        /// Stops both motors if a level is in force that nobody has renewed for
        /// <paramref name="maxAgeMs"/>, whoever set it. Called on a thread that
        /// keeps running when a device's own thread does not, so a level never
        /// outlives whatever was feeding it, and a stop that failed is tried
        /// again. Returns false when a stop was due and not delivered.
        /// </summary>
        public bool StopIfStale(int maxAgeMs)
        {
            lock (_sync)
            {
                if (!_active)
                    return true;

                long now = _clockMs();
                if (now - _lastRenewedMs <= maxAgeMs)
                    return true;

                // Still owed, but tried too recently to try again.
                if (_stopFailedMs != long.MinValue && now - _stopFailedMs < StopRetryIntervalMs)
                    return false;

                return StopLocked();
            }
        }

        /// <summary>
        /// Stops both motors and refuses every later level. For teardown: a
        /// frame still in flight on another thread cannot start a motor after
        /// the stop that was meant to be last. Returns false when the stop was
        /// not delivered.
        /// </summary>
        public bool Retire()
        {
            lock (_sync)
            {
                _retired = true;

                // The last chance: nothing services this encoder afterwards.
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (StopLocked())
                        return true;
                }
                return false;
            }
        }

        private bool StopLocked()
        {
            if (!_active)
                return true;

            if (!Send(0, 0))
            {
                _stopFailedMs = _clockMs();
                return false;
            }

            _motor1 = 0;
            _motor2 = 0;
            _active = false;
            _owner = null;
            _stopFailedMs = long.MinValue;
            return true;
        }

        private bool Send(byte motor1, byte motor2)
        {
            Fill(_report, motor1, motor2);
            return _transport.SendCol01(_report);
        }

        /// <summary>The 8-byte col01 report that sets both motors.</summary>
        public static byte[] BuildReport(byte motor1, byte motor2)
        {
            var report = new byte[ReportLength];
            Fill(report, motor1, motor2);
            return report;
        }

        private static void Fill(byte[] report, byte motor1, byte motor2)
        {
            report[0] = 0x01;  // Report ID
            report[1] = 0xF8;
            report[2] = 0x09;
            report[3] = 0x01;
            report[4] = 0x03;
            report[5] = motor1;
            report[6] = motor2;
            report[7] = 0x00;
        }
    }
}
