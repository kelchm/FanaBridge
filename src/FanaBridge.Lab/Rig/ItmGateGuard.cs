using System;
using System.Threading;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Core.Transport;

namespace FanaBridge.Lab.Rig
{
    /// <summary>What an owner found when it sealed the guard (<see cref="ItmGateGuard.Seal"/>).</summary>
    internal enum SealOutcome
    {
        /// <summary>Nothing of the lab's is on its way, and the lab has not left the gate off.</summary>
        NothingOwed,

        /// <summary>Nothing of the lab's is on its way, and the lab left the gate off: the owner owes the gate-on.</summary>
        GateOwed,

        /// <summary>
        /// A report of the lab's was still being written when the wait ran
        /// out. It holds the connection, so nothing can be sent behind it,
        /// and what the gate will be once it lands is not the owner's to
        /// settle.
        /// </summary>
        WriteStuck,
    }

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
    ///
    /// Everything the rig sends goes through here, so this is also where the
    /// rig is stopped from sending. Nothing is sent while the connection's
    /// owner says the base on it is not the one the session is for, and
    /// nothing at all once the owner has sealed it (<see cref="Seal"/>),
    /// which it does when it has to close the connection without waiting any
    /// longer for the hardware thread.
    ///
    /// One lock orders all of it. A send holds it from the moment it is let
    /// in until its report has been written, and sealing takes it. So once a
    /// seal has the lock, no report let in earlier can still be on its way to
    /// the connection, and what is remembered of the gate is what the base
    /// was last sent.
    /// </summary>
    internal sealed class ItmGateGuard : IDeviceTransport
    {
        private readonly IDeviceTransport _inner;
        private readonly Func<bool>? _stillThisBase;

        // Held by a send from its check of _sealed through the write, and by
        // Seal. A write that hangs therefore holds it, which is why Seal
        // waits for it with a bound and never without one.
        private readonly object _wire = new object();
        private volatile bool _sealed;              // set under _wire
        // Set by Seal before it waits for _wire, and never cleared: a send
        // that gets the lock after a seal gave up waiting is still refused.
        private volatile bool _sealing;
        private volatile bool _gatedOff;
        private volatile bool _heldOff;
        // A gate-off has the lock and has not yet been refused or written.
        private volatile bool _gateOffOnItsWay;

        /// <param name="inner">The connection.</param>
        /// <param name="stillThisBase">
        /// The owner's word, asked before every send, on whether the base on
        /// the connection is the one the session is for. Null when the
        /// connection can only ever be that base.
        /// </param>
        public ItmGateGuard(IDeviceTransport inner, Func<bool>? stillThisBase = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _stillThisBase = stillThisBase;
        }

        /// <summary>
        /// A gate-off was delivered and no gate-on has been delivered since,
        /// or a gate-off is being let in or written right now and may yet
        /// land. Never false while the lab could still leave the gate off.
        /// </summary>
        public bool GatedOff => _gatedOff || _gateOffOnItsWay;

        /// <summary>
        /// The gate-off that is outstanding was sent by a raw step. The
        /// scenario sent it on purpose, so it stays until the scenario turns
        /// the gate back on or the session ends.
        /// </summary>
        public bool HeldOff => _heldOff;

        /// <summary>True once <see cref="Seal"/> has been called: nothing more is let through here.</summary>
        public bool IsSealed => _sealing;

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
            bool on = false;
            bool gate = IsKnownGate(data) && IsGate(data, out on);
            // Letting the report in, writing it and noting what it did to the
            // gate are one step as far as Seal is concerned.
            lock (_wire)
            {
                bool ok = false;
                // Marked before anything below that can take time, the
                // owner's word on the base included: a seal that gives up
                // waiting for this lock then finds a gate-off on its way,
                // whichever line this thread is at. The mark is cleared on
                // every way out, a refusal included.
                if (gate && !on)
                {
                    _gateOffOnItsWay = true;
                    // So that of this mark and Seal's own, each made before
                    // the other is read, at least one is seen.
                    Thread.MemoryBarrier();
                }
                try
                {
                    if (_sealed || _sealing) return false;
                    if (!BaseIsStillTheOne()) return false;
                    ok = _inner.SendCol03(data);
                }
                finally
                {
                    if (ok && gate)
                    {
                        _gatedOff = !on;
                        _heldOff = byScenario && !on;
                    }
                    _gateOffOnItsWay = false;
                }
                return ok;
            }
        }

        private bool BaseIsStillTheOne() => _stillThisBase == null || _stillThisBase();

        /// <summary>
        /// Stops everything: from here on no send through this guard, by any
        /// thread, is let in. A report already being written is given
        /// <paramref name="waitMs"/> to finish. For an owner about to close
        /// the connection while the hardware thread may still be in a step.
        /// Any thread.
        /// </summary>
        /// <returns>
        /// <see cref="SealOutcome.GateOwed"/> when the lab left the gate off:
        /// the owner sends the gate-on with <see cref="SendGateOnAfterSeal"/>,
        /// and nothing of the lab's can land after it.
        /// <see cref="SealOutcome.WriteStuck"/> when a report was still being
        /// written at the end of the wait: the owner sends nothing, since a
        /// report still on its way could land after it.
        /// </returns>
        public SealOutcome Seal(int waitMs)
        {
            _sealing = true;
            if (!Monitor.TryEnter(_wire, Math.Max(0, waitMs))) return SealOutcome.WriteStuck;
            try
            {
                _sealed = true;
                return _gatedOff ? SealOutcome.GateOwed : SealOutcome.NothingOwed;
            }
            finally
            {
                Monitor.Exit(_wire);
            }
        }

        /// <summary>
        /// The owner's own gate-on, after a <see cref="Seal"/> that returned
        /// <see cref="SealOutcome.GateOwed"/>: sent straight to the
        /// connection, on the calling thread, since nothing goes through a
        /// sealed guard. Not sent when the base on the connection is not the
        /// session's, nor when the guard could not be sealed.
        /// </summary>
        /// <returns>Whether the gate-on was delivered.</returns>
        public bool SendGateOnAfterSeal()
        {
            // Without the lock: a guard that could not be sealed has a write
            // stuck inside it, and this must not wait behind that.
            if (!_sealed) return false;
            if (!BaseIsStillTheOne() || !_inner.IsConnected) return false;
            bool ok = new ItmEncoder(_inner).SetItmMode(true);
            if (ok)
            {
                _gatedOff = false;
                _heldOff = false;
            }
            return ok;
        }

        public bool IsConnected => _inner.IsConnected;
        public IReportStream IdentityReports => _inner.IdentityReports;
        public IReportStream ItmReports => _inner.ItmReports;
        public IReportStream SrmReports => _inner.SrmReports;
        public IReportStream TuningReports => _inner.TuningReports;
        public int Col03MaxInputReportLength => _inner.Col03MaxInputReportLength;

        public bool SendCol01(byte[] data)
        {
            lock (_wire)
            {
                if (_sealed || _sealing) return false;
                return BaseIsStillTheOne() && _inner.SendCol01(data);
            }
        }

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
