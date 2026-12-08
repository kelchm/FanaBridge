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
    /// it may have left a motor on.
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
        private long _lastChangeMs;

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
        /// Sets both motors. Returns false only when a report was not
        /// delivered; a level held back by <see cref="MinChangeIntervalMs"/>
        /// or equal to the one in force returns true.
        /// </summary>
        public bool Set(byte motor1, byte motor2)
        {
            lock (_sync)
            {
                if (motor1 == 0 && motor2 == 0)
                    return StopLocked();

                if (_active && motor1 == _motor1 && motor2 == _motor2)
                    return true;

                long now = _clockMs();
                if (_active && now - _lastChangeMs < MinChangeIntervalMs)
                    return true;

                if (!Send(motor1, motor2))
                    return false;

                _motor1 = motor1;
                _motor2 = motor2;
                _active = true;
                _lastChangeMs = now;
                return true;
            }
        }

        /// <summary>
        /// Stops both motors if this encoder may have left one on. Returns
        /// false when the stop was not delivered; it stays owed.
        /// </summary>
        public bool Stop()
        {
            lock (_sync)
                return StopLocked();
        }

        private bool StopLocked()
        {
            if (!_active)
                return true;

            if (!Send(0, 0))
                return false;

            _motor1 = 0;
            _motor2 = 0;
            _active = false;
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
