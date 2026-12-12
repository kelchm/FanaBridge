using System;
using System.Linq;
using FanaBridge.Tests.TestDoubles;
using FanaBridge.Core.Tuning;
using Xunit;

namespace FanaBridge.Tests.Core.Tuning
{
    public class FanatecTuningControllerTests
    {
        // ── Helpers ──────────────────────────────────────────────────────

        // Setup byte values observed on hardware: 0x01 to 0x06 in the Advanced
        // menu, 0x81 to 0x83 in the Standard menu. 0x86 has not been seen.
        public static TheoryData<byte> SetupBytes => new TheoryData<byte>
        {
            0x01, 0x02, 0x03, 0x06, 0x81, 0x82, 0x83, 0x86,
        };

        private const byte Setup1 = 0x02;

        private static FakeTuningBase BaseOn(byte setup, EncoderMode mode) =>
            new FakeTuningBase { State = FakeTuningBase.Report(setup, (byte)mode) };

        // ── BuildWriteBuffer ─────────────────────────────────────────────

        [Fact]
        public void BuildWriteBuffer_SetsHeader()
        {
            var readBuf = FakeTuningBase.Report(Setup1, 0x01);
            var writeBuf = FanatecTuningController.BuildWriteBuffer(readBuf);

            Assert.Equal(0xFF, writeBuf[0]);
            Assert.Equal(FanatecTuningController.CMD_CLASS, writeBuf[1]);
            Assert.Equal(FanatecTuningController.SUBCMD_WRITE, writeBuf[2]);
        }

        [Fact]
        public void BuildWriteBuffer_ShiftsPayload()
        {
            var readBuf = FakeTuningBase.Report(0xAA, 0x01);
            readBuf[3] = 0xBB;

            var writeBuf = FanatecTuningController.BuildWriteBuffer(readBuf);

            // The setup byte and everything after it move one place right.
            Assert.Equal(0xAA, writeBuf[FanatecTuningController.WRITE_SETUP_OFFSET]);
            Assert.Equal(0xBB, writeBuf[4]);
        }

        [Fact]
        public void BuildWriteBuffer_Length64()
        {
            var readBuf = new byte[64];
            var writeBuf = FanatecTuningController.BuildWriteBuffer(readBuf);

            Assert.Equal(64, writeBuf.Length);
        }

        // ── IsConnected ──────────────────────────────────────────────────

        [Fact]
        public void IsConnected_DelegatesToTransport()
        {
            var transport = new FakeTuningBase { IsConnected = false };
            var controller = new FanatecTuningController(transport);
            Assert.False(controller.IsConnected);

            transport.IsConnected = true;
            Assert.True(controller.IsConnected);
        }

        // ── ReadEncoderMode ──────────────────────────────────────────────

        [Theory]
        [MemberData(nameof(SetupBytes))]
        public void ReadEncoderMode_ReturnsMode_OnAnySetup(byte setup)
        {
            var controller = new FanatecTuningController(BaseOn(setup, EncoderMode.Constant));

            Assert.Equal(EncoderMode.Constant, controller.ReadEncoderMode());
        }

        [Fact]
        public void ReadEncoderMode_ReturnsNull_WhenDisconnected()
        {
            var transport = new FakeTuningBase { IsConnected = false };
            var controller = new FanatecTuningController(transport);

            Assert.Null(controller.ReadEncoderMode());
        }

        [Fact]
        public void ReadEncoderMode_ReturnsNull_WhenUnknownByte()
        {
            var transport = new FakeTuningBase { State = FakeTuningBase.Report(Setup1, 0xFE) };

            string? lastWarn = null;
            var controller = new FanatecTuningController(transport, logWarn: msg => lastWarn = msg);
            var result = controller.ReadEncoderMode();

            Assert.Null(result);
            Assert.Contains("unknown mode byte", lastWarn);
        }

        // ── ReadTuningStateRaw ───────────────────────────────────────────

        [Theory]
        [MemberData(nameof(SetupBytes))]
        public void ReadTuningStateRaw_ReturnsTheReport_OnAnySetup(byte setup)
        {
            var transport = BaseOn(setup, EncoderMode.Pulse);
            var controller = new FanatecTuningController(transport);

            var raw = controller.ReadTuningStateRaw();

            Assert.Equal(transport.State, raw);
            Assert.Equal(setup, TuningReport.SetupByte(raw));
        }

        [Fact]
        public void ReadTuningStateRaw_ReturnsNull_WhenDisconnected()
        {
            var transport = new FakeTuningBase { IsConnected = false };
            var controller = new FanatecTuningController(transport);

            Assert.Null(controller.ReadTuningStateRaw());
        }

        [Fact]
        public void ReadTuningStateRaw_ReturnsNull_WhenTheBaseDoesNotAnswer()
        {
            var controller = new FanatecTuningController(new FakeTuningBase());

            Assert.Null(controller.ReadTuningStateRaw());
        }

        // ── SetEncoderMode ───────────────────────────────────────────────

        [Theory]
        [MemberData(nameof(SetupBytes))]
        public void SetEncoderMode_WritesToTheSetupItRead(byte setup)
        {
            var transport = BaseOn(setup, EncoderMode.Encoder);
            var before = (byte[])transport.State!.Clone();
            var controller = new FanatecTuningController(transport);

            var result = controller.SetEncoderMode(EncoderMode.Pulse);

            Assert.Equal(EncoderModeWriteStatus.Applied, result.Status);

            var write = Assert.Single(transport.Writes);
            Assert.Equal(0xFF, write[0]);
            Assert.Equal(FanatecTuningController.CMD_CLASS, write[1]);
            Assert.Equal(FanatecTuningController.SUBCMD_WRITE, write[2]);
            Assert.Equal(setup, write[FanatecTuningController.WRITE_SETUP_OFFSET]);
            Assert.Equal((byte)EncoderMode.Pulse, write[FanatecTuningController.WRITE_ENCODER_MODE_OFFSET]);

            // Every other payload byte goes back as it was read.
            var expected = FanatecTuningController.BuildWriteBuffer(before);
            expected[FanatecTuningController.WRITE_ENCODER_MODE_OFFSET] = (byte)EncoderMode.Pulse;
            Assert.Equal(expected, write);

            // The state handed back is the read back, still on the same setup.
            Assert.Equal(setup, TuningReport.SetupByte(result.State));
            Assert.Equal(EncoderMode.Pulse, TuningReport.EncoderModeOf(result.State));
        }

        [Fact]
        public void SetEncoderMode_ReadsWritesAcksThenReadsBack()
        {
            var transport = BaseOn(Setup1, EncoderMode.Encoder);
            var controller = new FanatecTuningController(transport);

            controller.SetEncoderMode(EncoderMode.Pulse);

            Assert.Equal(
                new[]
                {
                    FanatecTuningController.SUBCMD_READ,
                    FanatecTuningController.SUBCMD_WRITE,
                    FanatecTuningController.SUBCMD_READ,
                },
                transport.SentCol03Reports.Select(r => r[2]));
            Assert.Equal(FanatecTuningController.ACK_BURST_COUNT * 2, transport.SentCol01Reports.Count);
        }

        [Fact]
        public void SetEncoderMode_WritesNothing_WhenTheReadFails()
        {
            var transport = new FakeTuningBase();
            var controller = new FanatecTuningController(transport);

            var result = controller.SetEncoderMode(EncoderMode.Pulse);

            Assert.Equal(EncoderModeWriteStatus.ReadFailed, result.Status);
            Assert.Null(result.State);
            Assert.Empty(transport.Writes);
            Assert.Empty(transport.SentCol01Reports);
        }

        [Theory]
        [InlineData(0, 3)]  // signature and setup only
        [InlineData(0, 63)]
        [InlineData(1, 63)] // 64 bytes including the prefix
        [InlineData(2, 63)]
        public void SetEncoderMode_WritesNothing_WhenTheReportIsIncomplete(int prefix, int length)
        {
            var frame = new byte[prefix + length];
            Array.Copy(FakeTuningBase.Report(0x03, 0), 0, frame, prefix, length);
            var transport = new FakeTuningBase { State = frame, Col03MaxInputReportLength = 66 };

            var result = new FanatecTuningController(transport).SetEncoderMode(EncoderMode.Pulse);

            Assert.Equal(EncoderModeWriteStatus.ReadFailed, result.Status);
            Assert.Null(result.State);
            Assert.Empty(transport.Writes);
            Assert.Empty(transport.SentCol01Reports);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void SetEncoderMode_StripsThePrefixBeforeCopyingTheSetup(int prefix)
        {
            var report = FakeTuningBase.Report(0x83, (byte)EncoderMode.Encoder);
            var frame = new byte[prefix + report.Length];
            Array.Copy(report, 0, frame, prefix, report.Length);
            var transport = new FakeTuningBase
            {
                State = frame, Col03MaxInputReportLength = frame.Length, IgnoresWrites = true,
            };

            var result = new FanatecTuningController(transport).SetEncoderMode(EncoderMode.Pulse);

            Assert.Equal(EncoderModeWriteStatus.NotApplied, result.Status);
            Assert.Equal(report, result.State);
            var expected = FanatecTuningController.BuildWriteBuffer(report);
            expected[FanatecTuningController.WRITE_ENCODER_MODE_OFFSET] = (byte)EncoderMode.Pulse;
            Assert.Equal(expected, Assert.Single(transport.Writes));
        }

        [Fact]
        public void SetEncoderMode_SendsNothing_WhenDisconnected()
        {
            var transport = BaseOn(Setup1, EncoderMode.Encoder);
            transport.IsConnected = false;
            var controller = new FanatecTuningController(transport);

            var result = controller.SetEncoderMode(EncoderMode.Pulse);

            Assert.Equal(EncoderModeWriteStatus.NotConnected, result.Status);
            Assert.Empty(transport.SentCol03Reports);
        }

        [Fact]
        public void SetEncoderMode_ReportsSendFailed_WhenTheWriteCannotBeSent()
        {
            var transport = BaseOn(Setup1, EncoderMode.Encoder);
            transport.FailsWrites = true;
            var controller = new FanatecTuningController(transport);

            var result = controller.SetEncoderMode(EncoderMode.Pulse);

            Assert.Equal(EncoderModeWriteStatus.SendFailed, result.Status);
            Assert.Equal(EncoderMode.Encoder, TuningReport.EncoderModeOf(result.State));
            Assert.Empty(transport.SentCol01Reports);
        }

        [Fact]
        public void SetEncoderMode_ReportsNotApplied_WhenTheBaseKeepsItsMode()
        {
            var transport = BaseOn(0x81, EncoderMode.Encoder);
            transport.IgnoresWrites = true;
            var controller = new FanatecTuningController(transport);

            var result = controller.SetEncoderMode(EncoderMode.Pulse);

            Assert.Equal(EncoderModeWriteStatus.NotApplied, result.Status);
            Assert.Equal(EncoderMode.Encoder, TuningReport.EncoderModeOf(result.State));
        }

        [Fact]
        public void SetEncoderMode_ReportsNotConfirmed_WhenTheReadBackFails()
        {
            var transport = BaseOn(Setup1, EncoderMode.Encoder);
            transport.ReadsAnswered = 1;
            var controller = new FanatecTuningController(transport);

            var result = controller.SetEncoderMode(EncoderMode.Pulse);

            Assert.Equal(EncoderModeWriteStatus.NotConfirmed, result.Status);
            Assert.Null(result.State);
            Assert.Single(transport.Writes);
        }

        [Theory]
        [InlineData(Setup1, EncoderMode.Pulse)]
        [InlineData(0x83, EncoderMode.Pulse)]
        [InlineData(0x83, EncoderMode.Encoder)]
        public void SetEncoderMode_CannotConfirmFromAnotherSetup(byte setup, EncoderMode mode)
        {
            var transport = BaseOn(0x03, EncoderMode.Encoder);
            transport.IgnoresWrites = true;
            var other = FakeTuningBase.Report(setup, (byte)mode);
            using (transport.Tuning.Tap(_ => transport.State = other))
            {
                var result = new FanatecTuningController(transport).SetEncoderMode(EncoderMode.Pulse);

                Assert.Equal(0x03, Assert.Single(transport.Writes)[FanatecTuningController.WRITE_SETUP_OFFSET]);
                Assert.Equal(EncoderModeWriteStatus.NotConfirmed, result.Status);
                Assert.Equal(other, result.State);
            }
        }

        [Fact]
        public void SetEncoderMode_CannotConfirmFromAnIncompleteReadBack()
        {
            var transport = BaseOn(Setup1, EncoderMode.Pulse);
            transport.IgnoresWrites = true;
            using (transport.Tuning.Tap(_ => transport.State = new byte[] { 0xFF, 0x03, Setup1 }))
            {
                var result = new FanatecTuningController(transport).SetEncoderMode(EncoderMode.Encoder);

                Assert.Single(transport.Writes);
                Assert.Equal(EncoderModeWriteStatus.NotConfirmed, result.Status);
                Assert.Null(result.State);
            }
        }

        [Fact]
        public void SetEncoderMode_AckBurst_HasCorrectPacketStructure()
        {
            var transport = BaseOn(Setup1, EncoderMode.Encoder);
            var controller = new FanatecTuningController(transport);
            controller.SetEncoderMode(EncoderMode.Pulse);

            // Verify the on-packet structure
            var onPacket = transport.SentCol01Reports[0];
            Assert.Equal(0x01, onPacket[0]);
            Assert.Equal(0xF8, onPacket[1]);
            Assert.Equal(0x09, onPacket[2]);
            Assert.Equal(0x01, onPacket[3]);
            Assert.Equal(FanatecTuningController.COL01_TUNING_ACK, onPacket[4]);
            Assert.Equal(0xFF, onPacket[5]);
            Assert.Equal(0x02, onPacket[6]);

            // Verify the off-packet structure
            var offPacket = transport.SentCol01Reports[1];
            Assert.Equal(0x01, offPacket[0]);
            Assert.Equal(FanatecTuningController.COL01_TUNING_ACK, offPacket[4]);
            Assert.Equal(0x00, offPacket[5]);
            Assert.Equal(0x00, offPacket[6]);
        }

        // ── Stale and unsolicited reports ────────────────────────────────

        [Fact]
        public void ReadTuningStateRaw_DropsAReportThatArrivedBeforeTheRequest()
        {
            var transport = BaseOn(0x82, EncoderMode.Pulse);

            // A report already waiting (a late reply, or one the base sent
            // unasked) describes another setup and another mode.
            transport.Tuning.Enqueue(FakeTuningBase.Report(Setup1, (byte)EncoderMode.Constant));

            var controller = new FanatecTuningController(transport);
            var raw = controller.ReadTuningStateRaw();

            Assert.Equal(1, transport.Tuning.FlushCount);
            Assert.Equal(0x82, TuningReport.SetupByte(raw));
            Assert.Equal(EncoderMode.Pulse, TuningReport.EncoderModeOf(raw));
        }

        [Fact]
        public void SetEncoderMode_DoesNotWriteAStaleReportBack()
        {
            var transport = BaseOn(0x82, EncoderMode.Encoder);
            transport.Tuning.Enqueue(FakeTuningBase.Report(Setup1, (byte)EncoderMode.Constant));
            var controller = new FanatecTuningController(transport);

            var result = controller.SetEncoderMode(EncoderMode.Pulse);

            Assert.Equal(EncoderModeWriteStatus.Applied, result.Status);
            Assert.Equal(0x82, Assert.Single(transport.Writes)[FanatecTuningController.WRITE_SETUP_OFFSET]);
        }

        [Fact]
        public void SetEncoderMode_ReadsBackPastTheReportTheBasePushesAfterAWrite()
        {
            var transport = BaseOn(0x03, EncoderMode.Encoder);
            transport.PushesAfterWrite = true;
            var controller = new FanatecTuningController(transport);

            var result = controller.SetEncoderMode(EncoderMode.Pulse);

            Assert.Equal(EncoderModeWriteStatus.Applied, result.Status);
            // The pushed report was dropped and the read back answered: nothing
            // is left waiting to be mistaken for the next read's reply.
            Assert.Equal(0, transport.Tuning.PendingCount);
        }

        // ── Family isolation (the old shared-stream steal scenarios) ─────

        [Fact]
        public void ReadTuningStateRaw_NeverTouchesOtherFamilies()
        {
            var transport = BaseOn(Setup1, EncoderMode.Pulse);

            // Pending pushes on the streams the tuning controller does NOT own.
            var identityPush = new byte[64];
            identityPush[0] = 0xFF; identityPush[1] = 0x08;
            transport.Identity.Enqueue(identityPush);
            var itmPush = new byte[64];
            itmPush[0] = 0xFF; itmPush[1] = 0x05;
            transport.Itm.Enqueue(itmPush);

            var controller = new FanatecTuningController(transport);
            var raw = controller.ReadTuningStateRaw();

            Assert.NotNull(raw);
            // The old code's 50 ms pre-drain swallowed ANY pending frame; the
            // elicit touches only the tuning stream — the pushes survive, unread.
            Assert.Equal(1, transport.Identity.PendingCount);
            Assert.Equal(1, transport.Itm.PendingCount);
            Assert.Equal(0, transport.Identity.ReadCount);
            Assert.Equal(0, transport.Itm.ReadCount);
        }

        // ── TuningReport ─────────────────────────────────────────────────

        [Theory]
        [InlineData(0x01, true)]
        [InlineData(0x81, true)]
        [InlineData(0x02, false)]
        [InlineData(0x82, false)]
        [InlineData(0x03, false)]
        [InlineData(0x86, false)]
        public void IsAutoSetup_IsValueOneWithOrWithoutTheTopBit(byte setup, bool expected)
        {
            Assert.Equal(expected, TuningReport.IsAutoSetup(FakeTuningBase.Report(setup, 0x00)));
        }

        // ── IsHostOperationActive ────────────────────────────────────────

        [Fact]
        public void IsHostOperationActive_TrueDuringReadAndGraceWindow_FalseAfterwards()
        {
            var transport = new StubTransport();
            transport.ReadQueue.Enqueue(FakeReadResponse(0x01));

            long now = 10_000;
            var controller = new FanatecTuningController(transport) { ClockForTest = () => now };
            Assert.False(controller.IsHostOperationActive);

            bool activeWhenTapSawReply = false;
            using (transport.Tuning.Tap(_ => activeWhenTapSawReply = controller.IsHostOperationActive))
            {
                Assert.NotNull(controller.ReadTuningStateRaw());
            }

            Assert.True(activeWhenTapSawReply);
            Assert.True(controller.IsHostOperationActive);

            now += FanatecTuningController.HOST_OP_GRACE_MS - 1;
            Assert.True(controller.IsHostOperationActive);

            now += 1;
            Assert.False(controller.IsHostOperationActive);
        }

        // ── Constructor ──────────────────────────────────────────────────

        [Fact]
        public void Constructor_NullTransport_Throws()
        {
            Assert.Throws<ArgumentNullException>(
                () => new FanatecTuningController(null));
        }
    }
}
