using System;
using System.Threading;
using FanaBridge.Core.Tracing;
using FanaBridge.Core.Transport;

namespace FanaBridge.HardwareTest
{
    /// <summary>
    /// The transport FanaBridge's own output goes through: the plugin builds
    /// its LED, display, ITM and tuning encoders on this, not on the
    /// wheelbase's transport itself. While a hardware test has the base it is
    /// paused, and every send through it is refused without reaching the
    /// hardware, whoever makes it and whenever it was started. The test sends
    /// through the wheelbase's transport, which this does not touch, and so
    /// does the wheelbase's own upkeep of the connection.
    ///
    /// <see cref="Pause"/> returns only once no send or batch that began
    /// before it is still in progress, so from then on nothing of FanaBridge's
    /// can land between two of the test's reports.
    ///
    /// One thread can be let through while paused
    /// (<see cref="LetThisThreadThrough"/>): the hand-over's, which blanks
    /// what FanaBridge was showing after everything else has been stopped, so
    /// its blank is the last thing of FanaBridge's on the wire.
    ///
    /// A refused send is written to the HID trace as refused, with
    /// <see cref="RefusedReason"/>, so a test's own trace shows that something
    /// tried to write during it, on which channel and what kind of report.
    /// Only the report's first <see cref="RefusedBytesKept"/> bytes are kept:
    /// they name the command, and what follows them can be what a game or a
    /// person put there.
    /// </summary>
    internal sealed class PausableTransport : IDeviceTransport
    {
        /// <summary>The reason recorded with each send refused while paused.</summary>
        internal const string RefusedReason = "paused: a hardware test has the base";

        /// <summary>
        /// How much of a refused report is recorded. The first three bytes of
        /// every report FanaBridge sends say which command it is (col03:
        /// <c>FF</c>, class, subcommand; col01: <c>01 F8</c>, command); the
        /// colours, digits and values come after.
        /// </summary>
        internal const int RefusedBytesKept = 3;

        private readonly IDeviceTransport _inner;

        // Held for the length of each send and each batch, and to change
        // _paused. Sits between the encoders' locks and the transport's write
        // lock: taken after the first, before the second, and never the other
        // way round.
        private readonly object _gate = new object();
        private volatile bool _paused;
        private long _refused;

        // The managed id of the one thread whose sends pass while paused, or 0.
        private volatile int _letThrough;

        public PausableTransport(IDeviceTransport inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            IdentityReports = new Reports(this, inner.IdentityReports);
            ItmReports = new Reports(this, inner.ItmReports);
            SrmReports = new Reports(this, inner.SrmReports);
            TuningReports = new Reports(this, inner.TuningReports);
        }

        /// <summary>True while sends are refused.</summary>
        public bool IsPaused => _paused;

        /// <summary>How many sends have been refused since this was built.</summary>
        public long Refused => Interlocked.Read(ref _refused);

        /// <summary>
        /// Refuses every send from here on. Waits for a send or batch already
        /// in progress on another thread to finish first.
        /// </summary>
        public void Pause()
        {
            lock (_gate) _paused = true;
        }

        /// <summary>Lets sends through again.</summary>
        public void Resume()
        {
            lock (_gate) _paused = false;
        }

        /// <summary>
        /// Lets the calling thread, and no other, send while paused, until the
        /// returned token is disposed. Everyone else is still refused, so
        /// whatever this thread sends cannot be followed by a send that was
        /// already on its way when the pause began.
        /// </summary>
        public IDisposable LetThisThreadThrough()
        {
            lock (_gate)
            {
                if (_letThrough != 0)
                    throw new InvalidOperationException("Another thread is already being let through the pause.");
                _letThrough = Environment.CurrentManagedThreadId;
            }
            return new Pass(this);
        }

        // Whether a send from the calling thread is refused right now.
        private bool Held => _paused && _letThrough != Environment.CurrentManagedThreadId;

        private sealed class Pass : IDisposable
        {
            private readonly PausableTransport _owner;
            private int _disposed;

            public Pass(PausableTransport owner) { _owner = owner; }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                lock (_owner._gate) _owner._letThrough = 0;
            }
        }

        public bool IsConnected => _inner.IsConnected;

        public bool SendCol03(byte[] data)
        {
            lock (_gate)
                return Held ? Refuse(TraceChannel.Col03, data) : _inner.SendCol03(data);
        }

        public bool SendCol01(byte[] data)
        {
            lock (_gate)
                return Held ? Refuse(TraceChannel.Col01, data) : _inner.SendCol01(data);
        }

        private bool Refuse(TraceChannel channel, byte[] data)
        {
            Interlocked.Increment(ref _refused);
            HidTrace.Session?.Sent(channel, data, Math.Min(data?.Length ?? 0, RefusedBytesKept), TraceOutcome.Refused, RefusedReason);
            return false;
        }

        // Reads change nothing on the wire, but while the base is lent the
        // replies on it are the test's to read, so a paused reader finds none.
        public IReportStream IdentityReports { get; }
        public IReportStream ItmReports { get; }
        public IReportStream SrmReports { get; }
        public IReportStream TuningReports { get; }

        public int Col03MaxInputReportLength => _inner.Col03MaxInputReportLength;

        public int ReadCol01(byte[] buffer, int timeoutMs) => _paused ? -1 : _inner.ReadCol01(buffer, timeoutMs);

        public int Col01MaxInputReportLength => _inner.Col01MaxInputReportLength;

        /// <summary>
        /// A batch holds this transport for its whole length, so a pause waits
        /// for it to end. A batch begun while paused takes nothing from the
        /// wheelbase's transport: its sends are refused one by one, and it
        /// must not hold up the test's own sends.
        /// </summary>
        public IDisposable BeginBatch()
        {
            Monitor.Enter(_gate);
            try
            {
                return new Batch(_gate, Held ? null : _inner.BeginBatch());
            }
            catch
            {
                Monitor.Exit(_gate);
                throw;
            }
        }

        private sealed class Batch : IDisposable
        {
            private readonly object _gate;
            private readonly IDisposable _inner;
            private int _disposed;

            public Batch(object gate, IDisposable inner)
            {
                _gate = gate;
                _inner = inner;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                try { _inner?.Dispose(); }
                finally { Monitor.Exit(_gate); }
            }
        }

        private sealed class Reports : IReportStream
        {
            private readonly PausableTransport _owner;
            private readonly IReportStream _inner;

            public Reports(PausableTransport owner, IReportStream inner)
            {
                _owner = owner;
                _inner = inner;
            }

            public int TryRead(byte[] destination, int timeoutMs) =>
                _owner._paused ? -1 : _inner.TryRead(destination, timeoutMs);

            public void Flush()
            {
                if (!_owner._paused) _inner.Flush();
            }

            // A tap only watches: it takes nothing from the owner of the stream.
            public IDisposable Tap(Action<byte[]> observer) => _inner.Tap(observer);
        }
    }
}
