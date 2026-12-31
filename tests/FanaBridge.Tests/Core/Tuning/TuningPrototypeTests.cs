using System;
using System.Collections.Generic;
using FanaBridge.Core.Tuning;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Core.Tuning
{
    /// <summary>Force feedback writes, setup switching, following the base, and field decoding.</summary>
    public class TuningPrototypeTests
    {
        private static FakeTuningBase BaseOn(byte setup) =>
            new FakeTuningBase { State = FakeTuningBase.Report(setup, (byte)EncoderMode.Encoder) };

        // ── Force feedback ───────────────────────────────────────────────

        [Fact]
        public void SetForceFeedback_ChangesOnlyThatByte_OnTheSetupInUse()
        {
            var transport = BaseOn(0x04);
            var before = (byte[])transport.State!.Clone();

            var result = new FanatecTuningController(transport).SetForceFeedback(70);

            Assert.Equal(TuningWriteStatus.Applied, result.Status);
            var expected = FanatecTuningController.BuildWriteBuffer(before);
            expected[TuningField.ForceFeedback.Offset + 3] = 70;
            Assert.Equal(expected, Assert.Single(transport.Writes));
            Assert.Equal(70, TuningField.ForceFeedback.Raw(result.State));
        }

        [Theory]
        [InlineData(70)]
        [InlineData(90)]
        public void SetForceFeedback_CannotConfirmFromAnotherMenu(byte readBack)
        {
            var transport = BaseOn(0x02);
            transport.IgnoresWrites = true;
            var other = FakeTuningBase.Report(0x82, (byte)EncoderMode.Pulse);
            other[TuningField.ForceFeedback.Offset + 2] = readBack;
            using (transport.Tuning.Tap(_ => transport.State = other))
            {
                var result = new FanatecTuningController(transport).SetForceFeedback(70);

                Assert.Equal(0x02, Assert.Single(transport.Writes)[FanatecTuningController.WRITE_SETUP_OFFSET]);
                Assert.Equal(TuningWriteStatus.NotConfirmed, result.Status);
                Assert.Equal(other, result.State);
            }
        }

        [Fact]
        public void IncompletePrefixedReport_IsNeitherShownNorWrittenBack()
        {
            var transport = BaseOn(0x02);
            var fragment = new byte[64];
            Array.Copy(transport.State!, 0, fragment, 1, 63);
            transport.State = fragment;
            var controller = new FanatecTuningController(transport);
            var seen = new List<byte[]>();

            using (controller.Observe(seen.Add))
            {
                var result = controller.SetForceFeedback(70);

                Assert.Equal(TuningWriteStatus.ReadFailed, result.Status);
                Assert.Empty(transport.Writes);
                Assert.Empty(transport.SentCol01Reports);
                Assert.Empty(seen);
            }
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(101)]
        public void SetForceFeedback_RejectsValuesOutsideZeroToHundred(int percent)
        {
            var transport = BaseOn(0x02);
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new FanatecTuningController(transport).SetForceFeedback(percent));
            Assert.Empty(transport.SentCol03Reports);
        }

        // ── Setups ───────────────────────────────────────────────────────

        [Theory]
        [InlineData(0x02, 0x01, 0x01)]
        [InlineData(0x02, 0x06, 0x06)]
        [InlineData(0x81, 0x02, 0x82)]
        public void SelectSetup_SwitchesWithinTheMenuInUse(byte from, byte select, byte expected)
        {
            var transport = BaseOn(from);

            var result = new FanatecTuningController(transport).SelectSetup(select);

            Assert.Equal(TuningWriteStatus.Applied, result.Status);
            Assert.Equal(expected, TuningReport.SetupByte(result.State));
            var request = transport.SentCol03Reports.Find(r => r[2] == FanatecTuningController.SUBCMD_SELECT_SETUP);
            Assert.NotNull(request);
            Assert.Equal(select, request![3]);
            Assert.Empty(transport.Writes);
            Assert.Empty(transport.SentCol01Reports);
        }

        [Fact]
        public void SelectSetup_RefusesASetupTheStandardMenuDoesNotOffer()
        {
            var transport = BaseOn(0x82);

            var result = new FanatecTuningController(transport).SelectSetup(0x03);

            Assert.Equal(TuningWriteStatus.Refused, result.Status);
            Assert.DoesNotContain(transport.SentCol03Reports, r => r[2] == FanatecTuningController.SUBCMD_SELECT_SETUP);
        }

        [Theory]
        [InlineData(0x00)]
        [InlineData(0x07)]
        [InlineData(0x82)]
        public void SelectSetup_RejectsValuesThatAreNotASetup(byte setup)
        {
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new FanatecTuningController(BaseOn(0x02)).SelectSetup(setup));
        }

        [Fact]
        public void SelectSetup_SendsNothing_WhenTheReadFails()
        {
            var transport = new FakeTuningBase();

            var result = new FanatecTuningController(transport).SelectSetup(0x03);

            Assert.Equal(TuningWriteStatus.ReadFailed, result.Status);
            Assert.DoesNotContain(transport.SentCol03Reports, r => r[2] == FanatecTuningController.SUBCMD_SELECT_SETUP);
        }

        // ── Saving ───────────────────────────────────────────────────────

        [Fact]
        public void Save_SendsOnlyTheSaveRequest_AndReadsBack()
        {
            var transport = BaseOn(0x04);

            var result = new FanatecTuningController(transport).Save(expectedSetup: 0x04);

            Assert.Equal(TuningWriteStatus.Applied, result.Status);
            Assert.Equal(transport.State, result.State);
            var expected = new byte[64];
            expected[0] = 0xFF;
            expected[1] = 0x03;
            expected[2] = 0x03;
            Assert.Equal(expected, Assert.Single(transport.SentCol03Reports, r => r[2] != FanatecTuningController.SUBCMD_READ));
            Assert.Empty(transport.SentCol01Reports);
        }

        [Fact]
        public void Save_SendsNothing_OnAnotherSetupOrConnection_OrWithoutAReply()
        {
            var transport = BaseOn(0x02);
            var controller = new FanatecTuningController(transport);

            Assert.Equal(TuningWriteStatus.SetupChanged, controller.Save(expectedSetup: 0x03).Status);
            Assert.Equal(TuningWriteStatus.NotConnected, controller.Save(expectedConnection: new object()).Status);
            transport.ReadsAnswered = 0;
            Assert.Equal(TuningWriteStatus.ReadFailed, controller.Save().Status);
            Assert.Null(transport.Stored);
        }

        [Fact]
        public void Save_IsNotCalledDone_WhenItCouldNotBeSentOrConfirmed()
        {
            var transport = BaseOn(0x02);
            var controller = new FanatecTuningController(transport);
            transport.FailsSaves = true;
            Assert.Equal(TuningWriteStatus.SendFailed, controller.Save().Status);

            transport.FailsSaves = false;
            transport.ReadsAnswered = 1; // the one before the save
            Assert.Equal(TuningWriteStatus.NotConfirmed, controller.Save().Status);
        }

        // ── Following the base ───────────────────────────────────────────

        [Fact]
        public void Observe_PassesOnEveryTuningReport_UntilDisposed()
        {
            var transport = BaseOn(0x02);
            var seen = new List<byte[]>();
            var observation = new FanatecTuningController(transport).Observe(seen.Add);

            transport.Tuning.Enqueue(FakeTuningBase.Report(0x03, 0x01));
            observation.Dispose();
            transport.Tuning.Enqueue(FakeTuningBase.Report(0x04, 0x01));

            var report = Assert.Single(seen);
            Assert.Equal(0x03, TuningReport.SetupByte(report));
        }

        [Fact]
        public void Observe_NormalizesAReportIdPrefix()
        {
            var transport = BaseOn(0x02);
            var seen = new List<byte[]>();
            new FanatecTuningController(transport).Observe(seen.Add);

            var prefixed = new byte[65];
            Array.Copy(FakeTuningBase.Report(0x05, 0x02), 0, prefixed, 1, 64);
            transport.Tuning.Enqueue(prefixed);

            var report = Assert.Single(seen);
            Assert.Equal(64, report.Length);
            Assert.Equal(0x05, TuningReport.SetupByte(report));
            Assert.Equal(EncoderMode.Constant, TuningReport.EncoderModeOf(report));
        }

        // ── Decoding ─────────────────────────────────────────────────────

        [Theory]
        [InlineData(0x01, "Advanced menu, Auto Setup")]
        [InlineData(0x02, "Advanced menu, Setup 1")]
        [InlineData(0x06, "Advanced menu, Setup 5")]
        [InlineData(0x81, "Standard menu, Auto Setup")]
        [InlineData(0x82, "Standard menu, Custom")]
        [InlineData(0x83, "Standard menu, Setup 0x03")]
        public void Describe_NamesTheSetupAsTheWheelsMenuDoes(byte setup, string expected)
        {
            Assert.Equal(expected, TuningReport.Describe(FakeTuningBase.Report(setup, 0)));
        }

        // Observed on hardware on a base that turns more than 1080 degrees.
        [Theory]
        [InlineData(0x7E, "Auto")]
        [InlineData(0x8A, "90°")]
        [InlineData(0xDB, "900°")]
        [InlineData(0xED, "1080°")]
        [InlineData(0x7D, "2520°")]
        public void Sensitivity_DecodesTheObservedValues(byte raw, string expected)
        {
            var report = FakeTuningBase.Report(0x02, 0);
            report[TuningField.Sensitivity.Offset + 2] = raw;
            Assert.Equal(expected, TuningField.Sensitivity.Format(report));
        }

        // MPS and ACP on a ClubSport DD+; the rest also written and read back on a Podium DD1.
        [Fact]
        public void TheFieldTable_MarksWhatHardwareHasConfirmed()
        {
            var confirmed = new List<string>();
            foreach (var field in TuningField.All)
                if (field.Confirmed) confirmed.Add(field.Name);
            Assert.Equal(new[] { "SEN", "FF", "FFS", "NDP", "NFR", "FEI", "MPS", "ACP", "INT", "NIN" }, confirmed);
        }

        [Fact]
        public void TheFieldTable_CoversEveryPayloadOffsetAfterTheSetupByte_Once()
        {
            var offsets = new List<int>();
            foreach (var field in TuningField.All) offsets.Add(field.Offset);
            Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22 }, offsets);
            Assert.Equal(FanatecTuningController.READ_ENCODER_MODE_OFFSET, TuningField.EncoderMode.Offset + 2);
        }

        [Fact]
        public void SelectSetup_MarksHostOperationActiveDuringRepliesAndGraceWindow()
        {
            var transport = BaseOn(0x02);
            long now = 10_000;
            var controller = new FanatecTuningController(transport) { ClockForTest = () => now };

            var observedActive = new List<bool>();
            using (transport.Tuning.Tap(_ => observedActive.Add(controller.IsHostOperationActive)))
            {
                var result = controller.SelectSetup(0x03);
                Assert.Equal(TuningWriteStatus.Applied, result.Status);
            }

            Assert.NotEmpty(observedActive);
            Assert.All(observedActive, Assert.True);
            Assert.True(controller.IsHostOperationActive);

            now += FanatecTuningController.HOST_OP_GRACE_MS;
            Assert.False(controller.IsHostOperationActive);
        }

        [Fact]
        public void SetForceFeedback_MarksHostOperationActiveDuringRepliesAndGraceWindow()
        {
            var transport = BaseOn(0x02);
            long now = 20_000;
            var controller = new FanatecTuningController(transport) { ClockForTest = () => now };

            var observedActive = new List<bool>();
            using (transport.Tuning.Tap(_ => observedActive.Add(controller.IsHostOperationActive)))
            {
                var result = controller.SetForceFeedback(65);
                Assert.Equal(TuningWriteStatus.Applied, result.Status);
            }

            Assert.NotEmpty(observedActive);
            Assert.All(observedActive, Assert.True);
            Assert.True(controller.IsHostOperationActive);

            now += FanatecTuningController.HOST_OP_GRACE_MS;
            Assert.False(controller.IsHostOperationActive);
        }

        [Fact]
        public void SelectSetup_ReturnsNotApplied_WhenReplyComesFromOppositeMenu()
        {
            var transport = BaseOn(0x02); // Advanced menu, Setup 1
            var controller = new FanatecTuningController(transport);
            transport.OtherSetups[0x01] = FakeTuningBase.Report(0x81, (byte)EncoderMode.Auto); // Standard menu, Auto Setup

            var result = controller.SelectSetup(0x01);

            Assert.Equal(TuningWriteStatus.NotApplied, result.Status);
            Assert.Equal(0x81, TuningReport.SetupByte(result.State));
        }
    }
}
