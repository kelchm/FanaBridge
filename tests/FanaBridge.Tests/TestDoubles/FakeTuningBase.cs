using System;
using System.Collections.Generic;
using FanaBridge.Core.Transport;
using FanaBridge.Core.Tuning;

namespace FanaBridge.Tests.TestDoubles
{
    /// <summary>
    /// A transport with a base behind it that holds one tuning report: it
    /// answers a READ with that report and takes a WRITE into it. The answer is
    /// delivered when the request is SENT, after the elicit's stale-frame flush,
    /// as a real reply would be.
    /// </summary>
    internal sealed class FakeTuningBase : IDeviceTransport, IConnectionIdentity
    {
        /// <summary>The report for the setup the base is using. Null: it never answers.</summary>
        public byte[]? State;

        /// <summary>The other setups' reports, by setup byte, kept while another is in use.</summary>
        public Dictionary<byte, byte[]> OtherSetups { get; } = new Dictionary<byte, byte[]>();

        /// <summary>How many READs the base answers before going silent.</summary>
        public int ReadsAnswered = int.MaxValue;

        /// <summary>The base disconnects when asked for its report, without answering.</summary>
        public bool DisconnectsOnRead;

        /// <summary>The base keeps its state when written to.</summary>
        public bool IgnoresWrites;

        /// <summary>The base reports its state unasked after a WRITE.</summary>
        public bool PushesAfterWrite;

        /// <summary>Sending a WRITE fails at the host.</summary>
        public bool FailsWrites;

        /// <summary>What the base held when last asked to SAVE. Null: it wasn't.</summary>
        public byte[]? Stored;

        /// <summary>Sending a SAVE fails at the host.</summary>
        public bool FailsSaves;

        /// <summary>The host cannot send the post-write trigger.</summary>
        public bool FailsAck;

        /// <summary>Runs once, as the next batch begins.</summary>
        public Action? OnNextBatch;

        public bool IsConnected { get; set; } = true;

        /// <summary>Replace it to stand for a reconnect.</summary>
        public object Connection { get; set; } = new object();
        public int Col03MaxInputReportLength { get; set; } = 64;
        public int Col01MaxInputReportLength => 34;
        public int ReadCol01(byte[] buffer, int timeoutMs) => -1;

        public List<byte[]> SentCol03Reports { get; } = new List<byte[]>();
        public List<byte[]> SentCol01Reports { get; } = new List<byte[]>();

        public FakeReportStream Tuning { get; } = new FakeReportStream();
        public FakeReportStream Identity { get; } = new FakeReportStream();
        public FakeReportStream Itm { get; } = new FakeReportStream();

        public IReportStream IdentityReports => Identity;
        public IReportStream ItmReports => Itm;
        public IReportStream SrmReports => FakeReportStream.Empty;
        public IReportStream TuningReports => Tuning;

        /// <summary>
        /// A 64-byte tuning report for the given setup byte and encoder mode
        /// byte, with distinct values in the other payload bytes.
        /// </summary>
        public static byte[] Report(byte setup, byte encoderMode)
        {
            var buf = new byte[64];
            for (int i = 3; i < buf.Length; i++) buf[i] = (byte)(0x40 + i);
            buf[0] = 0xFF;
            buf[1] = FanatecTuningController.CMD_CLASS;
            buf[FanatecTuningController.READ_SETUP_OFFSET] = setup;
            buf[FanatecTuningController.READ_ENCODER_MODE_OFFSET] = encoderMode;
            return buf;
        }

        /// <summary>The WRITEs sent, in order.</summary>
        public List<byte[]> Writes => SentCol03Reports.FindAll(r => IsTuning(r, FanatecTuningController.SUBCMD_WRITE));

        public bool SendCol03(byte[] data)
        {
            if (IsTuning(data, FanatecTuningController.SUBCMD_WRITE) && FailsWrites)
                return false;
            if (IsTuning(data, FanatecTuningController.SUBCMD_SAVE) && FailsSaves)
                return false;

            SentCol03Reports.Add((byte[])data.Clone());

            if (DisconnectsOnRead && IsTuning(data, FanatecTuningController.SUBCMD_READ))
            {
                IsConnected = false;
                return true;
            }

            if (State == null) return true;

            if (IsTuning(data, FanatecTuningController.SUBCMD_READ))
            {
                if (ReadsAnswered > 0)
                {
                    ReadsAnswered--;
                    Tuning.Enqueue((byte[])State.Clone());
                }
            }
            else if (IsTuning(data, FanatecTuningController.SUBCMD_SELECT_SETUP))
            {
                // Selecting keeps the menu bit, and always reports the new setup.
                byte from = State[FanatecTuningController.READ_SETUP_OFFSET];
                byte to = (byte)((from & 0x80) | data[3]);
                OtherSetups[from] = State;
                if (!OtherSetups.TryGetValue(to, out var next))
                {
                    next = (byte[])State.Clone();
                    next[FanatecTuningController.READ_SETUP_OFFSET] = to;
                }
                OtherSetups.Remove(to);
                State = next;
                Tuning.Enqueue((byte[])State.Clone());
            }
            else if (IsTuning(data, FanatecTuningController.SUBCMD_SAVE))
            {
                Stored = (byte[])State.Clone();
            }
            else if (IsTuning(data, FanatecTuningController.SUBCMD_WRITE))
            {
                if (!IgnoresWrites)
                    Array.Copy(data, 3, State, 2, State.Length - 3);
                if (PushesAfterWrite)
                    Tuning.Enqueue((byte[])State.Clone());
            }
            return true;
        }

        public bool SendCol01(byte[] data)
        {
            SentCol01Reports.Add((byte[])data.Clone());
            return !FailsAck;
        }

        public IDisposable BeginBatch()
        {
            var action = OnNextBatch;
            OnNextBatch = null;
            action?.Invoke();
            return new NoOp();
        }

        private static bool IsTuning(byte[] data, byte subcommand) =>
            data.Length > 2 && data[0] == 0xFF &&
            data[1] == FanatecTuningController.CMD_CLASS && data[2] == subcommand;

        private sealed class NoOp : IDisposable
        {
            public void Dispose() { }
        }
    }
}
