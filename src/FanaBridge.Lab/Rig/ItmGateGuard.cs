using System;
using FanaBridge.Core.Transport;

namespace FanaBridge.Lab.Rig
{
    /// <summary>
    /// Passes what the lab sends through and remembers the ITM gate. The
    /// gate (<c>FF 05 02 00</c> off, <c>FF 05 02 01</c> on) is persistent: it
    /// survives power cycles. The lifecycle's recovery ladder sends gate-off,
    /// waits, then sends gate-on. An abort or a timeout in between would leave
    /// the base gated off for good, so the rig checks <see cref="GatedOff"/>
    /// and sends gate-on when it lets ITM go. A raw step can send a gate-off
    /// too. That one is the scenario's own doing, so it is left alone while the
    /// session runs (<see cref="HeldOff"/>), until a later gate report replaces
    /// it, and turned back on when the session ends.
    /// There is no wire query for the gate, so this only tracks what the lab
    /// itself sent: it never touches a gate the session found off.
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

        /// <summary>
        /// The gate-off that is outstanding was sent by a raw step. The
        /// scenario sent it on purpose, so it stays until the scenario turns
        /// the gate back on or the session ends.
        /// </summary>
        public bool HeldOff { get; private set; }

        /// <summary>
        /// What raw steps and the other outputs send through: the same
        /// connection and the same memory of the gate, with a gate-off marked
        /// as the scenario's own.
        /// </summary>
        public IDeviceTransport ForOutputs() => new Outputs(this);

        internal static bool IsGate(byte[] data, out bool on)
        {
            on = data != null && data.Length > 3 && data[3] == 0x01;
            return data != null && data.Length > 3 && data[0] == 0xFF && data[1] == 0x05 && data[2] == 0x02;
        }

        /// <summary>
        /// A gate report with a value the protocol documents: 00 is off and
        /// 01 is on. Any other value is not known to do either, so it changes
        /// nothing the guard remembers, and a raw step may not send one.
        /// </summary>
        internal static bool IsKnownGate(byte[] data) => IsGate(data, out _) && data[3] <= 0x01;

        public bool SendCol03(byte[] data) => Send(data, byScenario: false);

        private bool Send(byte[] data, bool byScenario)
        {
            bool ok = _inner.SendCol03(data);
            if (ok && IsKnownGate(data) && IsGate(data, out bool on))
            {
                GatedOff = !on;
                HeldOff = byScenario && !on;
            }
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

        private sealed class Outputs : IDeviceTransport
        {
            private readonly ItmGateGuard _guard;

            public Outputs(ItmGateGuard guard) { _guard = guard; }

            public bool SendCol03(byte[] data) => _guard.Send(data, byScenario: true);

            public bool IsConnected => _guard.IsConnected;
            public IReportStream IdentityReports => _guard.IdentityReports;
            public IReportStream ItmReports => _guard.ItmReports;
            public IReportStream SrmReports => _guard.SrmReports;
            public IReportStream TuningReports => _guard.TuningReports;
            public int Col03MaxInputReportLength => _guard.Col03MaxInputReportLength;
            public bool SendCol01(byte[] data) => _guard.SendCol01(data);
            public int ReadCol01(byte[] buffer, int timeoutMs) => _guard.ReadCol01(buffer, timeoutMs);
            public int Col01MaxInputReportLength => _guard.Col01MaxInputReportLength;
            public IDisposable BeginBatch() => _guard.BeginBatch();
        }
    }
}
