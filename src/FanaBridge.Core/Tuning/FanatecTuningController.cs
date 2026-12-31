using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Tuning
{
    /// <summary>
    /// Manages the Fanatec tuning configuration protocol (col03, cmd class 0x03).
    /// Handles the read-modify-write cycle for encoder mode and exposes raw
    /// tuning state reads. A read describes whichever tuning setup the base is
    /// using, and a write goes back to that same setup.
    ///
    /// All HID I/O goes through <see cref="IDeviceTransport"/>, making the
    /// protocol logic testable without hardware.
    /// </summary>
    public class FanatecTuningController
    {
        // ── Protocol constants ───────────────────────────────────────────
        internal const int REPORT_LENGTH = 64;
        internal const byte CMD_CLASS = 0x03;
        internal const byte SUBCMD_WRITE = 0x00;
        internal const byte SUBCMD_SELECT_SETUP = 0x01;
        internal const byte SUBCMD_READ = 0x02;
        internal const byte SUBCMD_SAVE = 0x03;
        internal const int READ_TIMEOUT_MS = 1000;
        // Replies carry no correlation id, and the base also sends tuning reports
        // nobody asked for. A read waits for the stream to stay quiet this long,
        // drops everything received so far, and only then sends its request, so
        // the report it takes left the base no earlier than one transit delay
        // before the request.
        internal const int STALE_GRACE_MS = 50;
        internal const int READ_BACK_ATTEMPTS = 3;
        internal const int READ_BACK_DELAY_MS = 120;

        // A payload field at offset n is byte n+2 of a READ reply and byte n+3
        // of a WRITE. Byte 2 of a reply names the setup it describes; each
        // setup holds its own values, encoder mode included.
        internal const int READ_SETUP_OFFSET = 2;
        internal const int WRITE_SETUP_OFFSET = 3;
        internal const int READ_ENCODER_MODE_OFFSET = 18;
        internal const int WRITE_ENCODER_MODE_OFFSET = 19;

        internal const byte COL01_TUNING_ACK = 0x06;
        internal const int ACK_BURST_COUNT = 4;
        internal const int ACK_BURST_DELAY_MS = 1;
        internal const int HOST_OP_GRACE_MS = 500;

        private readonly IDeviceTransport _transport;
        private readonly Action<string> _logWarn;
        private readonly Action<string> _logInfo;
        private int _activeHostOps;
        private long _lastHostOpEndedAtMs = long.MinValue / 2;

        // Test seam for deterministic IsHostOperationActive grace timing.
        internal Func<long> ClockForTest;

        private long NowMs => ClockForTest != null ? ClockForTest() : ReportClock.NowMs;

        /// <param name="transport">HID transport for col03/col01 I/O.</param>
        /// <param name="logWarn">Optional warning logger (defaults to no-op).</param>
        /// <param name="logInfo">Optional info logger (defaults to no-op).</param>
        public FanatecTuningController(
            IDeviceTransport transport,
            Action<string> logWarn = null,
            Action<string> logInfo = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _logWarn = logWarn ?? (_ => { });
            _logInfo = logInfo ?? (_ => { });
        }

        /// <summary>Whether the underlying transport is connected.</summary>
        // TODO: This passthrough exists only because TuningSettingsPanel binds
        // directly to this controller to gate its UI. The UI should not integrate
        // with the tuning controller directly — route connectivity through the
        // plugin (FanatecPlugin.IsDeviceConnected) like the other panels, then
        // remove this property (it duplicates the internal _transport.IsConnected
        // checks and is the lone encoder/controller exposing transport state).
        public bool IsConnected => _transport.IsConnected;

        // Never equal to a real connection, so a change made while there was
        // none is not sent to the next one.
        private static readonly object NoConnection = new object();

        /// <summary>
        /// Stands for the current connection, never null. Give it to a change
        /// so that it can't reach a base connected later.
        /// </summary>
        public object Connection =>
            _transport is IConnectionIdentity identity ? identity.Connection ?? NoConnection : _transport;

        // Only means something inside a batch, where the connection can't be swapped.
        private bool IsStill(object expectedConnection) =>
            expectedConnection == null || ReferenceEquals(expectedConnection, Connection);

        /// <summary>
        /// True while this controller is running a tuning read/write, or within
        /// <see cref="HOST_OP_GRACE_MS"/> after one finished. Lock-free so col03
        /// tuning-tap observers can ignore FanaBridge's own elicited <c>FF 03</c>
        /// replies without taking any lock.
        /// </summary>
        public bool IsHostOperationActive
        {
            get
            {
                if (Volatile.Read(ref _activeHostOps) > 0)
                    return true;
                long endedAt = Volatile.Read(ref _lastHostOpEndedAtMs);
                long delta = NowMs - endedAt;
                return delta >= 0 && delta < HOST_OP_GRACE_MS;
            }
        }

        private IDisposable BeginHostOperation()
        {
            Interlocked.Increment(ref _activeHostOps);
            return new HostOperationToken(this);
        }

        private sealed class HostOperationToken : IDisposable
        {
            private readonly FanatecTuningController _owner;
            private bool _disposed;

            public HostOperationToken(FanatecTuningController owner) { _owner = owner; }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                // Stamp end time BEFORE decrementing _activeHostOps so observers never
                // see a gap between active==0 and the grace window taking effect.
                Volatile.Write(ref _owner._lastHostOpEndedAtMs, _owner.NowMs);
                Interlocked.Decrement(ref _owner._activeHostOps);
            }
        }

        /// <summary>
        /// Sets the encoder operating mode on the connected button module, on
        /// the tuning setup the base is using. When <paramref name="expectedSetup"/>
        /// is set and the base is now on another setup, returns
        /// <see cref="TuningWriteStatus.SetupChanged"/> without writing. Nothing
        /// is sent when <paramref name="expectedConnection"/> is set and has ended.
        /// </summary>
        public TuningWriteResult SetEncoderMode(
            EncoderMode mode, byte? expectedSetup = null, object expectedConnection = null) =>
            WriteField(TuningField.EncoderMode, (byte)mode, expectedSetup, expectedConnection);

        /// <summary>
        /// Sets force feedback strength, 0 to 100%, on the setup the base is using.
        /// When <paramref name="expectedSetup"/> is set and the base is now on
        /// another setup, returns <see cref="TuningWriteStatus.SetupChanged"/>
        /// without writing. Nothing is sent when
        /// <paramref name="expectedConnection"/> is set and has ended.
        /// </summary>
        public TuningWriteResult SetForceFeedback(
            int percent, byte? expectedSetup = null, object expectedConnection = null)
        {
            if (percent < 0 || percent > 100)
                throw new ArgumentOutOfRangeException(nameof(percent));
            return WriteField(TuningField.ForceFeedback, (byte)percent, expectedSetup, expectedConnection);
        }

        /// <summary>
        /// Changes one field of the setup the base is using: reads the current
        /// tuning state, changes only that byte, writes it back, then reads
        /// again to learn whether the base took it.
        /// </summary>
        private TuningWriteResult WriteField(
            TuningField field, byte value, byte? expectedSetup, object expectedConnection) =>
            WriteFields(
                new[] { new KeyValuePair<TuningField, byte>(field, value) }, expectedSetup, expectedConnection);

        /// <summary>
        /// Changes several fields of the setup the base is using in one write,
        /// leaving every other byte as the base reported it. When
        /// <paramref name="expectedSetup"/> is set and the base is now on
        /// another setup, returns <see cref="TuningWriteStatus.SetupChanged"/>
        /// without writing. When <paramref name="expectedConnection"/> is set and
        /// is no longer <see cref="Connection"/>, nothing is sent and the result
        /// is <see cref="TuningWriteStatus.NotConnected"/>.
        /// </summary>
        public TuningWriteResult WriteFields(
            IReadOnlyList<KeyValuePair<TuningField, byte>> changes, byte? expectedSetup, object expectedConnection = null)
        {
            if (changes == null || changes.Count == 0)
                throw new ArgumentException("No fields to change", nameof(changes));
            if (!_transport.IsConnected)
                return new TuningWriteResult(TuningWriteStatus.NotConnected, null);

            string names = string.Join(", ", changes.Select(c => c.Key.Name));
            using (BeginHostOperation())
            using (_transport.BeginBatch())
            {
                if (!IsStill(expectedConnection))
                    return new TuningWriteResult(TuningWriteStatus.NotConnected, null);

                _logInfo("FanatecTuning: Setting " + string.Join(", ",
                    changes.Select(c => c.Key.Name + " to 0x" + c.Value.ToString("X2"))));

                var before = ReadTuningState();
                if (before == null)
                {
                    _logWarn("FanatecTuning: Cannot set " + names + " — failed to read current tuning state");
                    return new TuningWriteResult(TuningWriteStatus.ReadFailed, null);
                }

                if (expectedSetup != null && TuningReport.SetupByte(before) != expectedSetup.Value)
                {
                    _logWarn("FanatecTuning: Not setting " + names
                        + " — base switched setup from 0x" + expectedSetup.Value.ToString("X2")
                        + " to 0x" + TuningReport.SetupByte(before).ToString("X2"));
                    return new TuningWriteResult(TuningWriteStatus.SetupChanged, before);
                }

                _logInfo("FanatecTuning: Current tuning state read OK (setup=0x"
                    + before[READ_SETUP_OFFSET].ToString("X2") + ", " + string.Join(", ",
                        changes.Select(c => c.Key.Name + "=0x" + c.Key.Raw(before).ToString("X2"))) + ")");

                var writeBuf = BuildWriteBuffer(before);
                foreach (var change in changes)
                    writeBuf[change.Key.Offset + WRITE_SETUP_OFFSET] = change.Value;

                if (!_transport.SendCol03(writeBuf))
                {
                    _logWarn("FanatecTuning: Failed to send tuning config report");
                    return new TuningWriteResult(TuningWriteStatus.SendFailed, before);
                }

                bool acked = SendAckBurst();
                if (!acked)
                    _logWarn("FanatecTuning: Ack burst failed (" + names + " may still have been set)");

                // The send succeeding only means the report left the host. The
                // read back is what says the base holds the new value.
                var after = ReadUntil(
                    before[READ_SETUP_OFFSET], r => changes.All(c => c.Key.Raw(r) == c.Value));
                // Even when the acknowledgement failed, a reply for another
                // setup must not be treated as confirmation for this one.
                if (after != null && TuningReport.SetupByte(after) != TuningReport.SetupByte(before))
                {
                    _logWarn("FanatecTuning: Cannot confirm " + names + " because the tuning setup changed");
                    return new TuningWriteResult(TuningWriteStatus.NotConfirmed, after);
                }

                if (!acked)
                    return new TuningWriteResult(TuningWriteStatus.SendFailed, after);

                if (after == null)
                {
                    _logWarn("FanatecTuning: " + names + " written, but the read back failed");
                    return new TuningWriteResult(TuningWriteStatus.NotConfirmed, null);
                }

                if (!changes.All(c => c.Key.Raw(after) == c.Value))
                {
                    _logWarn("FanatecTuning: " + names + " written, but the base still reports 0x"
                        + string.Join(", 0x", changes.Select(c => c.Key.Raw(after).ToString("X2"))));
                    return new TuningWriteResult(TuningWriteStatus.NotApplied, after);
                }

                return new TuningWriteResult(TuningWriteStatus.Applied, after);
            }
        }

        /// <summary>
        /// Switches the base to another setup in the tuning menu it is in:
        /// 1 is Auto Setup, 2 to 6 are Setup 1 to 5. In the Standard menu only
        /// 1 and 2 are offered, matching the wheel's own menu. Nothing is sent
        /// when <paramref name="expectedConnection"/> is set and has ended.
        /// </summary>
        public TuningWriteResult SelectSetup(byte setupNumber, object expectedConnection = null)
        {
            if (setupNumber < 0x01 || setupNumber > 0x06)
                throw new ArgumentOutOfRangeException(nameof(setupNumber));
            if (!_transport.IsConnected)
                return new TuningWriteResult(TuningWriteStatus.NotConnected, null);

            using (BeginHostOperation())
            using (_transport.BeginBatch())
            {
                if (!IsStill(expectedConnection))
                    return new TuningWriteResult(TuningWriteStatus.NotConnected, null);

                var before = ReadTuningState();
                if (before == null)
                    return new TuningWriteResult(TuningWriteStatus.ReadFailed, null);

                // The base would take any of 1 to 6 there and land on a setup
                // the wheel's Standard menu never shows.
                if (TuningReport.IsStandardMenu(before) && setupNumber > 0x02)
                    return new TuningWriteResult(TuningWriteStatus.Refused, before);

                _logInfo("FanatecTuning: Selecting setup 0x" + setupNumber.ToString("X2"));

                var request = new byte[REPORT_LENGTH];
                request[0] = 0xFF;
                request[1] = CMD_CLASS;
                request[2] = SUBCMD_SELECT_SETUP;
                request[3] = setupNumber;
                if (!_transport.SendCol03(request))
                    return new TuningWriteResult(TuningWriteStatus.SendFailed, before);

                byte expectedSetup = (byte)((TuningReport.SetupByte(before) & 0x80) | setupNumber);
                var after = ReadUntil(before[READ_SETUP_OFFSET], r => TuningReport.SetupByte(r) == expectedSetup);
                if (after == null)
                    return new TuningWriteResult(TuningWriteStatus.NotConfirmed, null);

                return new TuningWriteResult(
                    TuningReport.SetupByte(after) == expectedSetup
                        ? TuningWriteStatus.Applied
                        : TuningWriteStatus.NotApplied,
                    after);
            }
        }

        /// <summary>
        /// Has the base store its tuning settings, so that an emergency stop
        /// doesn't lose them. The base doesn't say whether it did:
        /// <see cref="TuningWriteStatus.Applied"/> means the request was sent and
        /// the base still reports the same values. The setup and connection
        /// expected work as in <see cref="WriteFields"/>. Only call this when the
        /// user asks for it, as every save may wear the base's memory.
        /// </summary>
        public TuningWriteResult Save(byte? expectedSetup = null, object expectedConnection = null)
        {
            if (!_transport.IsConnected)
                return new TuningWriteResult(TuningWriteStatus.NotConnected, null);

            using (BeginHostOperation())
            using (_transport.BeginBatch())
            {
                if (!IsStill(expectedConnection))
                    return new TuningWriteResult(TuningWriteStatus.NotConnected, null);

                var before = ReadTuningState();
                if (before == null)
                    return new TuningWriteResult(TuningWriteStatus.ReadFailed, null);
                if (expectedSetup != null && TuningReport.SetupByte(before) != expectedSetup.Value)
                    return new TuningWriteResult(TuningWriteStatus.SetupChanged, before);

                _logInfo("FanatecTuning: Saving the tuning settings to the base (setup=0x"
                    + TuningReport.SetupByte(before).ToString("X2") + ")");

                var request = new byte[REPORT_LENGTH];
                request[0] = 0xFF;
                request[1] = CMD_CLASS;
                request[2] = SUBCMD_SAVE;
                if (!_transport.SendCol03(request))
                {
                    _logWarn("FanatecTuning: Failed to send the save request");
                    return new TuningWriteResult(TuningWriteStatus.SendFailed, before);
                }

                // The base may be busy storing, so it gets a second chance to answer.
                Thread.Sleep(READ_BACK_DELAY_MS);
                var after = ReadTuningState() ?? ReadTuningState();
                if (after == null || !TuningReport.SameValues(before, after))
                {
                    _logWarn("FanatecTuning: Save sent, but " + (after == null
                        ? "the read back failed" : "the base now reports other values"));
                    return new TuningWriteResult(TuningWriteStatus.NotConfirmed, after);
                }
                return new TuningWriteResult(TuningWriteStatus.Applied, after);
            }
        }

        /// <summary>
        /// Passes every complete tuning report the base sends, asked for or not, to
        /// <paramref name="onReport"/> as a 64-byte copy in the same form as
        /// <see cref="ReadTuningStateRaw"/>. Runs on the transport's reader
        /// thread. Lasts for the current connection only; dispose to stop.
        /// </summary>
        public IDisposable Observe(Action<byte[]> onReport)
        {
            if (onReport == null) throw new ArgumentNullException(nameof(onReport));
            return _transport.TuningReports.Tap(frame =>
            {
                var report = Normalize(frame, frame.Length);
                if (report != null) onReport(report);
            });
        }

        /// <summary>
        /// Reads the current encoder mode from the connected button module.
        /// Read-only operation.
        /// </summary>
        /// <returns>The current encoder mode, or null if the read fails.</returns>
        public EncoderMode? ReadEncoderMode()
        {
            using (BeginHostOperation())
            using (_transport.BeginBatch())
            {
                var readBuf = ReadTuningState();
                if (readBuf == null)
                {
                    _logWarn("FanatecTuning: ReadEncoderMode — failed to read tuning state");
                    return null;
                }

                byte raw = readBuf[READ_ENCODER_MODE_OFFSET];
                if (Enum.IsDefined(typeof(EncoderMode), raw))
                    return (EncoderMode)raw;

                _logWarn("FanatecTuning: ReadEncoderMode — unknown mode byte 0x" + raw.ToString("X2"));
                return null;
            }
        }

        /// <summary>
        /// Returns the raw 64-byte tuning state of the setup the base is
        /// using, or null on failure. Read-only.
        /// </summary>
        public byte[] ReadTuningStateRaw()
        {
            using (BeginHostOperation())
            using (_transport.BeginBatch())
            {
                return ReadTuningState();
            }
        }

        // ── Protocol internals (internal for testing) ────────────────────

        /// <summary>
        /// Builds a WRITE buffer from a READ response by shifting the payload
        /// right by one byte and inserting the WRITE subcode. The setup byte
        /// moves with the payload, so the write addresses the setup it read.
        /// </summary>
        internal static byte[] BuildWriteBuffer(byte[] readBuf)
        {
            var writeBuf = new byte[REPORT_LENGTH];
            writeBuf[0] = 0xFF;
            writeBuf[1] = CMD_CLASS;
            writeBuf[2] = SUBCMD_WRITE;
            Array.Copy(readBuf, 2, writeBuf, 3, REPORT_LENGTH - 3);
            return writeBuf;
        }

        /// <summary>
        /// Reads back after a change, asking again while the base still gives
        /// what it held before: a Podium DD1 can take a moment to report a
        /// change it has accepted. Stops at once when the base says nothing or
        /// has moved off <paramref name="setupBefore"/>.
        /// </summary>
        private byte[] ReadUntil(byte setupBefore, Func<byte[], bool> settled)
        {
            var report = ReadTuningState();
            for (int i = 1; i < READ_BACK_ATTEMPTS; i++)
            {
                if (report == null || settled(report) || TuningReport.SetupByte(report) != setupBefore)
                    break;
                Thread.Sleep(READ_BACK_DELAY_MS);
                // No answer means not known: the earlier report may be out of date.
                report = ReadTuningState();
            }
            return report;
        }

        /// <summary>
        /// Reads the current tuning state from the device: an elicit on the
        /// tuning response stream (this controller is its single owner, so the
        /// stale-frame flush can't discard identity/ITM pushes and the response
        /// can't be consumed by anyone else). Any complete tuning report is accepted,
        /// whichever setup it names; see <see cref="STALE_GRACE_MS"/> for why
        /// that report is current. Safe inside an outer batch (the elicit's own
        /// batch is re-entrant).
        /// </summary>
        private byte[] ReadTuningState()
        {
            if (!_transport.IsConnected) return null;

            var request = new byte[REPORT_LENGTH];
            request[0] = 0xFF;
            request[1] = CMD_CLASS;
            request[2] = SUBCMD_READ;

            try
            {
                int maxInputLen = _transport.Col03MaxInputReportLength;
                if (maxInputLen <= 0) maxInputLen = REPORT_LENGTH;
                var buf = new byte[maxInputLen];

                byte[] result = null;
                int n = ReportElicit.Elicit(
                    _transport, _transport.TuningReports,
                    new[] { request },
                    (frame, len) =>
                    {
                        result = Normalize(frame, len);
                        return result != null;
                    },
                    READ_TIMEOUT_MS, buf, STALE_GRACE_MS);

                if (n < 0)
                    _logWarn("FanatecTuning: Read — no complete tuning report within timeout");
                return result;
            }
            catch (Exception ex)
            {
                _logWarn("FanatecTuning: Read error: " + ex.Message);
                return null;
            }
        }

        // A READ carries 64 bytes starting at FF 03, excluding any report-id
        // prefix. Never pad a fragment: a WRITE copies the whole setup back.
        private static byte[] Normalize(byte[] frame, int length)
        {
            int sig = Col03FrameClassifier.FindTuningSignature(frame, length);
            if (sig < 0 || length - sig < REPORT_LENGTH) return null;

            var result = new byte[REPORT_LENGTH];
            Array.Copy(frame, sig, result, 0, REPORT_LENGTH);
            return result;
        }

        /// <summary>
        /// Sends the col01 sub-command 0x06 burst pattern after tuning writes.
        /// Must be called inside the write lock.
        /// </summary>
        private bool SendAckBurst()
        {
            var onPacket = new byte[8];
            onPacket[0] = 0x01;
            onPacket[1] = 0xF8;
            onPacket[2] = 0x09;
            onPacket[3] = 0x01;
            onPacket[4] = COL01_TUNING_ACK;
            onPacket[5] = 0xFF;
            onPacket[6] = 0x02;
            onPacket[7] = 0x00;

            var offPacket = new byte[8];
            offPacket[0] = 0x01;
            offPacket[1] = 0xF8;
            offPacket[2] = 0x09;
            offPacket[3] = 0x01;
            offPacket[4] = COL01_TUNING_ACK;
            offPacket[5] = 0x00;
            offPacket[6] = 0x00;
            offPacket[7] = 0x00;

            bool ok = true;
            for (int i = 0; i < ACK_BURST_COUNT; i++)
            {
                ok = _transport.SendCol01(onPacket) && ok;
                Thread.Sleep(ACK_BURST_DELAY_MS);
                ok = _transport.SendCol01(offPacket) && ok;
                Thread.Sleep(ACK_BURST_DELAY_MS);
            }

            return ok;
        }
    }
}
