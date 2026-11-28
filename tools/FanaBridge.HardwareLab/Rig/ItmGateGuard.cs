using System;
using FanaBridge.Core.Transport;

namespace FanaBridge.HardwareLab.Rig
{
    /// <summary>
    /// Passes the lab's ITM traffic through and remembers the ITM gate. The
    /// gate (<c>FF 05 02 00</c> off, <c>FF 05 02 01</c> on) is persistent: it
    /// survives power cycles. The lifecycle's recovery ladder sends gate-off,
    /// waits, then sends gate-on. An abort or a timeout in between would leave
    /// the base gated off for good, so the rig checks <see cref="GatedOff"/>
    /// and sends gate-on when it lets ITM go. There is no wire query for the
    /// gate, so this only tracks what the lab itself sent: it never touches a
    /// gate the session found off.
    /// </summary>
    internal sealed class ItmGateGuard : IDeviceTransport
    {
        private readonly IDeviceTransport _inner;

        public ItmGateGuard(IDeviceTransport inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        /// <summary>A gate-off was delivered and no gate-on has been delivered since.</summary>
        public bool GatedOff { get; private set; }

        internal static bool IsGate(byte[] data, out bool on)
        {
            on = data != null && data.Length > 3 && data[3] != 0;
            return data != null && data.Length > 3 && data[0] == 0xFF && data[1] == 0x05 && data[2] == 0x02;
        }

        public bool SendCol03(byte[] data)
        {
            bool ok = _inner.SendCol03(data);
            if (ok && IsGate(data, out bool on)) GatedOff = !on;
            return ok;
        }

        public bool IsConnected => _inner.IsConnected;
        public IReportStream IdentityReports => _inner.IdentityReports;
        public IReportStream ItmReports => _inner.ItmReports;
        public IReportStream SrmReports => _inner.SrmReports;
        public IReportStream TuningReports => _inner.TuningReports;
        public int Col03MaxInputReportLength => _inner.Col03MaxInputReportLength;
        public bool SendCol01(byte[] data) => _inner.SendCol01(data);
        public int ReadCol01(byte[] buffer, int timeoutMs) => _inner.ReadCol01(buffer, timeoutMs);
        public int Col01MaxInputReportLength => _inner.Col01MaxInputReportLength;
        public IDisposable BeginBatch() => _inner.BeginBatch();
    }
}
