using System;
using System.Collections.Generic;
using System.Linq;
using FanaBridge.Core.Tuning;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Core.Tuning
{
    /// <summary>Adjusting force feedback by button: what is written, when, and what is refused.</summary>
    public class ForceFeedbackControlsTests
    {
        private sealed class Rig
        {
            public readonly FakeTuningBase Base;
            public readonly ForceFeedbackControls Controls;
            public bool Available = true;
            public bool SensitivityKnown = true;
            public long Now;
            private readonly Queue<Action> _jobs = new Queue<Action>();

            public Rig(byte setup = 0x02, bool load = true)
            {
                Base = new FakeTuningBase { State = Report(setup) };
                Controls = new ForceFeedbackControls(
                    new FanatecTuningController(Base), () => Available, () => SensitivityKnown)
                {
                    RunInBackground = _jobs.Enqueue,
                    ClockMs = () => Now,
                };
                Controls.Sleep = ms => Now += ms;
                if (!load) return;
                Controls.Tick();
                Run();
                Base.SentCol03Reports.Clear();
            }

            public int JobsWaiting => _jobs.Count;

            public void Run()
            {
                while (_jobs.Count > 0) _jobs.Dequeue()();
            }

            public string Text(ForceFeedbackSetting setting) => Controls.ValueText(setting);
        }

        // Setup 1 of a Podium DD1, with a marker in a byte nothing here knows.
        private static byte[] Report(byte setup)
        {
            var r = new byte[]
            {
                0xFF, 0x03, setup, 0xB7, 0x50, 0x0A, 0x65, 0x00, 0x00, 0x00, 0x0A, 0x0A, 0x0A,
                0x14, 0x05, 0x32, 0x32, 0x32, 0x03, 0x01, 0x02, 0x0A,
            };
            Array.Resize(ref r, 64);
            r[0x20] = 0x5A;
            return r;
        }

        [Fact]
        public void PressesCloseTogether_AreOneWrite_ThatChangesOnlyThoseBytes()
        {
            var rig = new Rig();
            var expected = FanatecTuningController.BuildWriteBuffer(rig.Base.State!);
            expected[5] = 90;
            expected[14] = 15;

            rig.Controls.AdjustSelected(1);
            rig.Controls.AdjustSelected(1);
            rig.Controls.Adjust(ForceFeedbackSetting.NaturalDamper, -1);
            Assert.Empty(rig.Base.SentCol03Reports);
            Assert.Equal("90%", rig.Text(ForceFeedbackSetting.Strength)); // shown before it is written
            rig.Run();

            Assert.Equal(expected, Assert.Single(rig.Base.Writes));
            Assert.Equal("90%", rig.Text(ForceFeedbackSetting.Strength));
            Assert.Equal("15", rig.Text(ForceFeedbackSetting.NaturalDamper));
            Assert.Equal("", rig.Controls.Message);
        }

        [Fact]
        public void APressDuringTheWrite_IsWrittenAfterIt()
        {
            var rig = new Rig();
            bool pressed = false;
            rig.Controls.AdjustSelected(1);
            using (rig.Base.Tuning.Tap(_ =>
            {
                if (pressed) return;
                pressed = true;
                rig.Controls.AdjustSelected(1);
            }))
                rig.Run();

            Assert.Equal(new byte[] { 85, 90 }, rig.Base.Writes.Select(w => w[5]));
            Assert.Equal("90%", rig.Text(ForceFeedbackSetting.Strength));
        }

        [Fact]
        public void UpAndBackDown_WritesNothing()
        {
            var rig = new Rig();
            rig.Controls.AdjustSelected(1);
            rig.Controls.AdjustSelected(-1);
            rig.Run();
            Assert.Empty(rig.Base.SentCol03Reports);
        }

        [Theory]
        [InlineData(0x01)]
        [InlineData(0x81)]
        public void OnAutoSetup_NothingIsWritten(byte setup)
        {
            var rig = new Rig(setup);
            rig.Controls.AdjustSelected(1);
            rig.Controls.Undo();
            rig.Run();
            Assert.Empty(rig.Base.Writes);
            Assert.Contains("Auto Setup", rig.Controls.Message);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AValue_IsNeverCarriedToAnotherSetup(bool baseTellsUs)
        {
            var rig = new Rig();
            rig.Controls.AdjustSelected(1);
            rig.Base.State = Report(0x04);
            if (baseTellsUs) rig.Base.Tuning.Enqueue(Report(0x04));

            rig.Run();

            Assert.Empty(rig.Base.Writes);
            Assert.Equal("Setup 3", rig.Controls.SetupName);
            Assert.Equal("80%", rig.Text(ForceFeedbackSetting.Strength));
        }

        [Fact]
        public void WhenTheBaseKeepsItsValue_ThatIsWhatIsShown()
        {
            var rig = new Rig();
            rig.Base.IgnoresWrites = true;
            rig.Controls.AdjustSelected(1);
            rig.Run();
            Assert.Equal("80%", rig.Text(ForceFeedbackSetting.Strength));
            Assert.Contains("didn't take", rig.Controls.Message);
        }

        [Fact]
        public void Undo_RestoresTheSetupAsFirstSeen_AndLeavesOtherBytes()
        {
            var rig = new Rig();
            rig.Controls.AdjustSelected(1);
            rig.Controls.Adjust(ForceFeedbackSetting.Sensitivity, 1);
            rig.Run();
            rig.Base.State![FanatecTuningController.READ_ENCODER_MODE_OFFSET] = 0x01; // not ours to undo
            rig.Base.SentCol03Reports.Clear();

            rig.Controls.Undo();
            rig.Run();

            var write = Assert.Single(rig.Base.Writes);
            Assert.Equal(80, write[5]);
            Assert.Equal(0xB7, write[4]);
            Assert.Equal(0x01, write[FanatecTuningController.WRITE_ENCODER_MODE_OFFSET]);
        }

        [Fact]
        public void SwitchingSetup_WritesWhatWasChosenFirst()
        {
            var rig = new Rig();
            rig.Base.OtherSetups[0x03] = Report(0x03);
            rig.Controls.AdjustSelected(1);
            rig.Controls.StepSetup(1);
            rig.Run();

            Assert.Equal(0x02, Assert.Single(rig.Base.Writes)[3]);
            Assert.Equal("Setup 2", rig.Controls.SetupName);
            Assert.Equal("80%", rig.Text(ForceFeedbackSetting.Strength));
        }

        [Theory]
        [InlineData(0x06, 1)]
        [InlineData(0x02, -1)] // stops short of Auto Setup
        [InlineData(0x82, 1)]
        public void StepSetup_StopsAtTheEnds(byte setup, int direction)
        {
            var rig = new Rig(setup);
            rig.Controls.StepSetup(direction);
            rig.Run();
            Assert.Empty(rig.Base.SentCol03Reports);
        }

        [Fact]
        public void Sensitivity_IsLeftAlone_WhereItsScaleIsNotKnown()
        {
            var rig = new Rig { SensitivityKnown = false };
            rig.Controls.Adjust(ForceFeedbackSetting.Sensitivity, 1);
            rig.Run();
            Assert.Empty(rig.Base.Writes);
            Assert.Equal("", rig.Text(ForceFeedbackSetting.Sensitivity));
            rig.Controls.SelectSetting(1);
            Assert.Same(ForceFeedbackSetting.Scaling, rig.Controls.Selected);
        }

        [Fact]
        public void FineAndCoarsePresses_AddUp_InOneWrite()
        {
            var rig = new Rig();
            int start = ForceFeedbackSetting.Sensitivity.Read(rig.Base.State!)!.Value;
            int wanted = ForceFeedbackSetting.Sensitivity.Next(start, -1) - 20;
            rig.Controls.Adjust(ForceFeedbackSetting.Sensitivity, -1);
            rig.Controls.Adjust(ForceFeedbackSetting.Sensitivity, -1, fine: true);
            rig.Controls.Adjust(ForceFeedbackSetting.Sensitivity, -1, fine: true);
            rig.Run();
            Assert.Single(rig.Base.Writes);
            Assert.Equal(wanted + "°", rig.Text(ForceFeedbackSetting.Sensitivity));
        }

        [Fact]
        public void AFinePressAfterASetupSwitch_IsStillFine()
        {
            var rig = new Rig();
            rig.Controls.Adjust(ForceFeedbackSetting.Sensitivity, 1);
            rig.Run();
            int before = ForceFeedbackSetting.Sensitivity.Read(rig.Base.State!)!.Value;
            rig.Controls.SelectSetup(0x02); // already there, but the press waits behind it
            rig.Controls.Adjust(ForceFeedbackSetting.Sensitivity, -1, fine: true);
            rig.Run();
            Assert.Equal(before - 10 + "°", rig.Text(ForceFeedbackSetting.Sensitivity));
        }

        [Fact]
        public void SelectSetting_WrapsBothWays()
        {
            var rig = new Rig();
            rig.Controls.SelectSetting(-1);
            Assert.Same(ForceFeedbackSetting.DamperEffect, rig.Controls.Selected);
            rig.Controls.SelectSetting(1);
            Assert.Same(ForceFeedbackSetting.Strength, rig.Controls.Selected);
        }

        [Fact]
        public void WhenNotAvailable_NothingTouchesTheBase()
        {
            var rig = new Rig(load: false) { Available = false };
            rig.Controls.Tick();
            rig.Controls.AdjustSelected(1);
            rig.Controls.StepSetup(1);
            rig.Controls.Undo();
            Assert.Equal(0, rig.JobsWaiting);
            Assert.Empty(rig.Base.SentCol03Reports);
        }

        [Fact]
        public void TheFirstPress_OnlyReads_WhenTheValueIsNotKnown()
        {
            var rig = new Rig(load: false);
            rig.Controls.AdjustSelected(1);
            rig.Run();
            Assert.Empty(rig.Base.Writes);
            Assert.Equal("80%", rig.Text(ForceFeedbackSetting.Strength));
            rig.Controls.AdjustSelected(1);
            rig.Run();
            Assert.Equal(85, Assert.Single(rig.Base.Writes)[5]);
        }

        [Fact]
        public void ABaseThatNeverAnswers_IsAskedAFewTimesOnly()
        {
            var rig = new Rig(load: false);
            rig.Base.State = null;
            for (int i = 0; i < 20; i++)
            {
                rig.Controls.Tick();
                rig.Run();
                rig.Now += ForceFeedbackControls.LOAD_RETRY_MS;
            }
            Assert.Equal(ForceFeedbackControls.LOAD_ATTEMPTS, rig.Base.SentCol03Reports.Count);
        }

        [Fact]
        public void AReconnect_DropsUnsentChanges_AndTheControlsStillWork()
        {
            var rig = new Rig();
            rig.Controls.AdjustSelected(1);
            rig.Controls.Reset();
            rig.Controls.Tick();
            rig.Run();
            Assert.Empty(rig.Base.Writes);

            rig.Controls.Tick();
            rig.Run();
            rig.Controls.AdjustSelected(1);
            rig.Run();
            Assert.Equal(85, Assert.Single(rig.Base.Writes)[5]);
        }

        [Fact]
        public void ChangesMadeAtTheWheel_AreFollowed_UntilReset()
        {
            var rig = new Rig();
            var atWheel = Report(0x02);
            atWheel[4] = 42;
            rig.Base.Tuning.Enqueue(atWheel);
            Assert.Equal("42%", rig.Text(ForceFeedbackSetting.Strength));

            rig.Controls.Reset();
            rig.Base.Tuning.Enqueue(atWheel);
            Assert.Equal("", rig.Text(ForceFeedbackSetting.Strength));
        }

        [Fact]
        public void PressesAfterUndo_CountFromTheUndoneValue()
        {
            var rig = new Rig();
            rig.Controls.AdjustSelected(1);
            rig.Run();
            rig.Base.SentCol03Reports.Clear();

            rig.Controls.Undo();
            rig.Controls.AdjustSelected(-1);
            rig.Run();

            Assert.Equal(new byte[] { 80, 75 }, rig.Base.Writes.Select(w => w[5]));
        }

        [Fact]
        public void Save_StoresWhatWasPressedBeforeIt_AndNotWhatCameAfter()
        {
            var rig = new Rig();
            rig.Controls.AdjustSelected(1);
            rig.Controls.Save();
            rig.Controls.AdjustSelected(1);
            rig.Run();

            Assert.Equal(85, rig.Base.Stored![4]);
            Assert.Equal(90, rig.Base.State![4]);
            Assert.Equal("", rig.Controls.Message);
        }

        [Fact]
        public void Save_SaysSo_UntilAValueChanges()
        {
            var rig = new Rig();
            rig.Controls.Save();
            rig.Run();
            Assert.Contains("Saved", rig.Controls.Message);

            rig.Base.Tuning.Enqueue((byte[])rig.Base.State!.Clone()); // nothing new
            Assert.Contains("Saved", rig.Controls.Message);

            var turned = (byte[])rig.Base.State!.Clone();
            turned[4] = 40;
            rig.Base.Tuning.Enqueue(turned);
            Assert.Equal("", rig.Controls.Message);
        }

        [Fact]
        public void NothingIsSaved_WhenTheChangeBeforeItFailed()
        {
            var rig = new Rig();
            rig.Base.IgnoresWrites = true;
            TuningWriteResult? told = null;
            rig.Controls.AdjustSelected(1);
            rig.Controls.Save(done: r => told = r);
            rig.Run();

            Assert.Null(rig.Base.Stored);
            Assert.Equal(TuningWriteStatus.Refused, told!.Status);
            Assert.Contains("didn't take", rig.Controls.Message);

            rig.Base.IgnoresWrites = false; // the next one isn't held back by it
            rig.Controls.Save();
            rig.Run();
            Assert.NotNull(rig.Base.Stored);
        }

        [Fact]
        public void NothingIsSaved_WhenTheUndoBeforeItFailed()
        {
            var rig = new Rig();
            rig.Controls.AdjustSelected(1);
            rig.Run();
            rig.Base.IgnoresWrites = true;
            rig.Controls.Undo();
            rig.Controls.Save();
            rig.Run();
            Assert.Null(rig.Base.Stored);
        }

        [Fact]
        public void AFailedSave_IsNotCalledSaved()
        {
            var rig = new Rig();
            rig.Base.FailsSaves = true;
            rig.Controls.Save();
            rig.Run();
            Assert.Contains("couldn't be confirmed", rig.Controls.Message);
        }

        [Fact]
        public void PressesQueuedBehindAReadWithoutAnswer_DoNotReadAgain()
        {
            var rig = new Rig(load: false);
            rig.Base.State = null;
            for (int i = 0; i < 5; i++) rig.Controls.StepSetup(1);
            rig.Controls.Undo();
            rig.Controls.Save();
            rig.Run();
            Assert.Single(rig.Base.SentCol03Reports);

            rig.Base.State = Report(0x02);
            rig.Controls.StepSetup(1); // pressed since, so it asks again
            rig.Run();
            Assert.Equal("Setup 2", rig.Controls.SetupName);
        }

        [Fact]
        public void AWriteLeftFromBeforeAReconnect_DoesNotHoldBackALaterSave()
        {
            var rig = new Rig();
            rig.Controls.AdjustSelected(1);
            rig.Base.IgnoresWrites = true;
            bool reconnected = false;
            // The connection goes while the old write is under way, and the
            // save is pressed on the new one before that write is given up.
            using (rig.Base.Tuning.Tap(_ =>
            {
                if (reconnected || rig.Base.Writes.Count == 0) return;
                reconnected = true;
                rig.Controls.Reset();
                rig.Controls.Save();
            }))
                rig.Run();

            Assert.True(reconnected);
            Assert.NotNull(rig.Base.Stored);
        }

        [Fact]
        public void APageChange_GoesAfterOlderPresses_AndBeforeLaterOnes()
        {
            var rig = new Rig();
            TuningWriteResult? told = null;
            rig.Controls.AdjustSelected(1);
            rig.Controls.Write(
                new[] { new KeyValuePair<TuningField, byte>(TuningField.ForceFeedback, 40) },
                0x02, rig.Base.Connection, r => told = r);
            rig.Controls.AdjustSelected(1);
            rig.Run();

            Assert.Equal(new byte[] { 85, 40, 45 }, rig.Base.Writes.Select(w => w[5]));
            Assert.Equal(TuningWriteStatus.Applied, told!.Status);
        }

        [Fact]
        public void APageChange_IsAlwaysAnswered_AndAFailedOneHoldsBackTheSave()
        {
            var rig = new Rig();
            var told = new List<TuningWriteStatus>();
            void Change() => rig.Controls.Write(
                new[] { new KeyValuePair<TuningField, byte>(TuningField.ForceFeedback, 40) },
                0x02, rig.Base.Connection, r => told.Add(r.Status));

            rig.Base.IgnoresWrites = true;
            Change();
            rig.Controls.Save();
            rig.Run();
            Assert.Null(rig.Base.Stored);

            rig.Base.OnNextBatch = () => throw new InvalidOperationException();
            Change();
            rig.Run();
            rig.Available = false;
            Change();

            Assert.Equal(new[]
            {
                TuningWriteStatus.NotApplied, TuningWriteStatus.SendFailed, TuningWriteStatus.NotConnected,
            }, told);
        }

        [Theory]
        [InlineData(0x01)]
        [InlineData(0x81)]
        public void AutoSetup_IsNotSaved(byte setup)
        {
            var rig = new Rig(setup);
            rig.Controls.Save();
            rig.Run();
            Assert.Null(rig.Base.Stored);
            Assert.Contains("Auto Setup", rig.Controls.Message);
        }

        [Fact]
        public void ASave_DoesNotReachABaseConnectedSinceThePress()
        {
            var rig = new Rig();
            rig.Controls.Save();
            rig.Base.Connection = new object();
            rig.Run();
            Assert.Null(rig.Base.Stored);
        }

        [Fact]
        public void PressesAfterASetupSwitch_GoToTheNewSetup()
        {
            var rig = new Rig();
            var next = Report(0x03);
            next[4] = 40;
            rig.Base.OtherSetups[0x03] = next;

            rig.Controls.AdjustSelected(1);
            rig.Controls.StepSetup(1);
            rig.Controls.AdjustSelected(1);
            rig.Controls.AdjustSelected(1);
            rig.Run();

            Assert.Equal(new[] { (0x02, 85), (0x03, 50) }, rig.Base.Writes.Select(w => ((int)w[3], (int)w[5])));
        }

        [Fact]
        public void PressesAfterASwitchThatFailed_DoNotGoToTheOldSetup()
        {
            var rig = new Rig(0x82); // the Standard menu has no Setup 3
            rig.Controls.SelectSetup(0x04);
            rig.Controls.AdjustSelected(1);
            rig.Controls.AdjustSelected(1);
            rig.Run();
            Assert.Empty(rig.Base.Writes);
            Assert.Contains("Standard", rig.Controls.Message);

            rig.Controls.AdjustSelected(1); // pressed knowing where it is
            rig.Run();
            Assert.Equal(85, Assert.Single(rig.Base.Writes)[5]);
        }

        [Fact]
        public void PressesAfterAnUndoThatFailed_AreDropped()
        {
            var rig = new Rig();
            rig.Controls.AdjustSelected(1);
            rig.Run();
            rig.Base.SentCol03Reports.Clear();
            rig.Base.IgnoresWrites = true;
            rig.Controls.Undo();
            rig.Controls.AdjustSelected(1);
            rig.Run();
            Assert.Equal(80, Assert.Single(rig.Base.Writes)[5]);
            Assert.Contains("didn't take", rig.Controls.Message);
        }

        [Fact]
        public void NothingReachesABase_ConnectedSinceThePress()
        {
            var rig = new Rig();
            rig.Controls.AdjustSelected(1);
            rig.Controls.StepSetup(1);
            rig.Base.Connection = new object(); // and no Reset yet
            rig.Run();

            Assert.Empty(rig.Base.SentCol03Reports.Where(r => r[2] != FanatecTuningController.SUBCMD_READ));
        }

        [Fact]
        public void AHardwareTest_DoesNotCostTheUndo_ButAReconnectDoes()
        {
            var rig = new Rig();
            rig.Controls.AdjustSelected(1);
            rig.Run();
            rig.Available = false;
            rig.Controls.Tick();
            rig.Available = true;
            rig.Controls.Tick();
            rig.Run();
            Assert.NotEmpty(rig.Controls.UndoFor(rig.Base.State!));
            rig.Controls.Undo();
            rig.Run();
            Assert.Equal("80%", rig.Text(ForceFeedbackSetting.Strength));

            rig.Controls.AdjustSelected(1);
            rig.Run();
            rig.Controls.Reset();
            Assert.Empty(rig.Controls.UndoFor(rig.Base.State!));
        }

        [Fact]
        public void PressesWhileNothingIsKnown_ShareOneRead()
        {
            var rig = new Rig(load: false);
            rig.Base.State = null;
            for (int i = 0; i < 20; i++) rig.Controls.AdjustSelected(1);
            rig.Run();
            Assert.Single(rig.Base.SentCol03Reports);

            rig.Base.State = Report(0x02);
            rig.Controls.AdjustSelected(1); // asks again, now that the last one is over
            rig.Run();
            Assert.Equal(2, rig.Base.SentCol03Reports.Count);
            Assert.Equal("80%", rig.Text(ForceFeedbackSetting.Strength));
        }

        [Fact]
        public void AReconnectWhileAReadWaits_DoesNotKeepTheNextOneFromRunning()
        {
            var rig = new Rig(load: false);
            rig.Controls.AdjustSelected(1);
            rig.Controls.Reset();
            rig.Controls.AdjustSelected(1);
            rig.Run();
            Assert.Equal("80%", rig.Text(ForceFeedbackSetting.Strength));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void WorkLeftFromBeforeAReconnect_DoesNotDropLaterPresses(bool undo)
        {
            var rig = new Rig();
            rig.Base.OtherSetups[0x03] = Report(0x03);
            if (undo) rig.Controls.Undo();
            else rig.Controls.SelectSetup(0x04);
            rig.Controls.Reset();
            rig.Controls.SelectSetup(0x03);
            rig.Controls.AdjustSelected(1);
            rig.Run();

            var write = Assert.Single(rig.Base.Writes);
            Assert.Equal(0x03, write[3]);
            Assert.Equal(85, write[5]);
        }

        [Fact]
        public void AJobThatThrows_AfterItsSessionEnded_DoesNotDropLaterPresses()
        {
            var rig = new Rig();
            rig.Base.OtherSetups[0x03] = Report(0x03);
            rig.Controls.SelectSetup(0x04);
            rig.Base.OnNextBatch = () =>
            {
                rig.Controls.Reset();
                rig.Controls.SelectSetup(0x03);
                rig.Controls.AdjustSelected(1);
                throw new InvalidOperationException("gone");
            };
            rig.Run();

            Assert.Equal(85, Assert.Single(rig.Base.Writes)[5]);
            Assert.Equal("", rig.Controls.Message);
        }

        [Fact]
        public void AnUndoMeantForAnotherConnection_ChangesNothing()
        {
            var rig = new Rig();
            var before = rig.Base.Connection;
            rig.Base.Connection = new object();
            rig.Controls.Reset();
            rig.Controls.Tick();
            rig.Run();
            rig.Controls.AdjustSelected(1);
            rig.Run();
            rig.Base.SentCol03Reports.Clear();

            TuningWriteResult? result = null;
            rig.Controls.AdjustSelected(1); // not written yet, and still wanted
            rig.Controls.Undo(0x02, before, r => result = r);
            rig.Run();

            Assert.Equal(TuningWriteStatus.NotConnected, result!.Status);
            Assert.Equal(90, Assert.Single(rig.Base.Writes)[5]);

            rig.Controls.Undo(0x02, rig.Base.Connection, r => result = r);
            rig.Run();
            Assert.Equal(TuningWriteStatus.Applied, result.Status);
            Assert.Equal("80%", rig.Text(ForceFeedbackSetting.Strength));
        }

        [Fact]
        public void ASingleFieldWrite_IsRefused_OnAnotherConnection()
        {
            var other = new FakeTuningBase { State = Report(0x02) };
            var controller = new FanatecTuningController(other);
            var before = other.Connection;
            other.OnNextBatch = () => other.Connection = new object();
            Assert.Equal(TuningWriteStatus.NotConnected, controller.SetForceFeedback(70, 0x02, before).Status);
            Assert.Equal(TuningWriteStatus.NotConnected,
                controller.SetEncoderMode(EncoderMode.Pulse, 0x02, before).Status);
            Assert.Empty(other.SentCol03Reports);
        }

        [Fact]
        public void WhenALaterReadBackFails_TheValueIsNotKnown()
        {
            var silent = new FakeTuningBase { State = Report(0x02), IgnoresWrites = true, ReadsAnswered = 2 };
            var result = new FanatecTuningController(silent).SetForceFeedback(70);
            Assert.Equal(TuningWriteStatus.NotConfirmed, result.Status);
            Assert.Null(result.State);
        }

        [Fact]
        public void ASlowBase_IsReadAgainBeforeTheChangeIsCalledLost()
        {
            var slow = new FakeTuningBase { State = Report(0x02), IgnoresWrites = true };
            int replies = 0;
            using (slow.Tuning.Tap(_ => { if (++replies == 2) slow.State![4] = 70; }))
            {
                var result = new FanatecTuningController(slow).SetForceFeedback(70);
                Assert.Equal(TuningWriteStatus.Applied, result.Status);
                Assert.Single(slow.Writes);
            }
        }
    }
}
