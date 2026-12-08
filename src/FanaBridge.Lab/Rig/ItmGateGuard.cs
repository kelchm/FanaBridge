using System;
using System.Diagnostics;
using System.Threading;
using FanaBridge.Core.Display.Protocol;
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
    ///
    /// Everything the rig sends goes through here, so this is also where the
    /// rig is stopped from sending. Nothing is sent while the connection's
    /// owner says the base on it is not the one the session is for, and
    /// nothing at all once the owner has sealed it (<see cref="Seal"/>),
    /// which it does when it has to close the connection without waiting any
    /// longer for the hardware thread.
    /// </summary>
    internal sealed class ItmGateGuard : IDeviceTransport
    {
        private readonly IDeviceTransport _inner;
        private readonly Func<bool>? _stillThisBase;

        // Guards _sealed, the count of sends on their way, and the gate's
        // state changing with a send's result. Never held across a send: a
        // send that hangs must not hang whoever seals the guard.
        private readonly object _state = new object();
        private bool _sealed;
        private bool _settledByOwner;
        private int _sending;
        private int _sendingGateOff;
        private volatile bool _gatedOff;
        private volatile bool _heldOff;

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

        /// <summary>A gate-off was delivered and no gate-on has been delivered since.</summary>
        public bool GatedOff => _gatedOff;

        /// <summary>
        /// The gate-off that is outstanding was sent by a raw step. The
        /// scenario sent it on purpose, so it stays until the scenario turns
        /// the gate back on or the session ends.
        /// </summary>
        public bool HeldOff => _heldOff;

        /// <summary>True once <see cref="Seal"/> has been called: nothing more is sent through here.</summary>
        public bool IsSealed
        {
            get { lock (_state) return _sealed; }
        }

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
            if (!Begin(gateOff: gate && !on)) return false;
            bool ok = false;
            try
            {
                ok = BaseIsStillTheOne() && _inner.SendCol03(data);
            }
            finally
            {
                lock (_state)
                {
                    // A gate report still on its way when the owner settled
                    // the gate was counted by the owner, whose gate-on went
                    // out after it.
                    if (ok && gate && !_settledByOwner)
                    {
                        _gatedOff = !on;
                        _heldOff = byScenario && !on;
                    }
                    _sending--;
                    if (gate && !on) _sendingGateOff--;
                    Monitor.PulseAll(_state);
                }
            }
            return ok;
        }

        // Admits a send, or refuses it once the guard is sealed. Admitting and
        // sealing are decided under one lock, so after Seal has returned no
        // send can begin.
        private bool Begin(bool gateOff)
        {
            lock (_state)
            {
                if (_sealed) return false;
                _sending++;
                if (gateOff) _sendingGateOff++;
                return true;
            }
        }

        private void End()
        {
            lock (_state)
            {
                _sending--;
                Monitor.PulseAll(_state);
            }
        }

        private bool BaseIsStillTheOne() => _stillThisBase == null || _stillThisBase();

        /// <summary>
        /// Stops everything: from here on no send through this guard, by any
        /// thread, reaches the connection. A send already on its way is given
        /// <paramref name="waitMs"/> to finish, so that what it did to the
        /// gate is known. For an owner about to close the connection while
        /// the hardware thread may still be in a step. Any thread.
        /// </summary>
        /// <returns>
        /// True when a gate-off is outstanding, or one was still on its way
        /// when the wait ended: the owner now owes the gate-on, and sends it
        /// with <see cref="SendGateOnAfterSeal"/>.
        /// </returns>
        public bool Seal(int waitMs)
        {
            lock (_state)
            {
                _sealed = true;
                var waited = Stopwatch.StartNew();
                while (_sending > 0)
                {
                    long left = waitMs - waited.ElapsedMilliseconds;
                    if (left <= 0) break;
                    Monitor.Wait(_state, (int)left);
                }
                return _gatedOff || _sendingGateOff > 0;
            }
        }

        /// <summary>
        /// The owner's own gate-on, after <see cref="Seal"/>: sent straight to
        /// the connection, on the calling thread, since nothing goes through
        /// a sealed guard. A gate-off that was still on its way holds the
        /// connection's write lock, or is about to, so this goes out after it.
        /// Not sent when the base on the connection is not the session's.
        /// </summary>
        /// <returns>Whether the gate-on was delivered.</returns>
        public bool SendGateOnAfterSeal()
        {
            if (!BaseIsStillTheOne() || !_inner.IsConnected) return false;
            bool ok = new ItmEncoder(_inner).SetItmMode(true);
            if (ok)
            {
                lock (_state)
                {
                    _settledByOwner = true;
                    _gatedOff = false;
                    _heldOff = false;
                }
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
            if (!Begin(gateOff: false)) return false;
            try { return BaseIsStillTheOne() && _inner.SendCol01(data); }
            finally { End(); }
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
