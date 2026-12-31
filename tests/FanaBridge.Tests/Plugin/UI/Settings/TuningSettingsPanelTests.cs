using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Tuning;
using FanaBridge.Settings;
using FanaBridge.Tests.TestDoubles;
using FanaBridge.UI.Settings;
using Xunit;

namespace FanaBridge.Tests.Plugin.UI.Settings
{
    /// <summary>
    /// The Tuning tab shows what the setup in use holds and follows the base's
    /// changes, says so when it cannot read or change it, and never saves a
    /// mode the base did not report.
    /// </summary>
    public class TuningSettingsPanelTests
    {
        private static void OnStaThread(Action body)
        {
            ExceptionDispatchInfo? failure = null;
            var thread = new Thread(() =>
            {
                try { body(); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            failure?.Throw();
        }

        private sealed class Page
        {
            public readonly TuningSettingsPanel Panel = new TuningSettingsPanel();
            public readonly FanatecDeviceSettings Settings;
            public readonly FakeTuningBase Base;
            public readonly ForceFeedbackControls Controls;

            public Page(FakeTuningBase @base)
            {
                Base = @base;
                var profile = WheelProfileStore.FindByWheelType("PSWBMW");
                Assert.NotNull(profile);
                Settings = new FanatecDeviceSettings(
                    new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) },
                    new FakeLedModuleHost());

                var controller = new FanatecTuningController(@base);
                Panel.TuningSource = () => controller;
                // At once, unless a test queues the jobs to run them later.
                Controls = new ForceFeedbackControls(controller, () => true, () => true) { RunInBackground = job => job() };
                Panel.WriteRunner = Controls.Write;
                Panel.SetupRunner = Controls.SelectSetup;
                Panel.SaveRunner = (setup, connection, done) => Controls.Save(setup, connection, done);
                Panel.Bind(Settings);
            }

            public string? Saved => Settings.Current.EncoderMode;
            public string? Selected => (string?)((ComboBoxItem?)Combo.SelectedItem)?.Tag;
            public string Setup => Find<TextBlock>("txtSetup").Text;
            public string Source => Find<TextBlock>("txtSource").Text;
            public string? Problem => Shown("panelProblem") ? Find<TextBlock>("txtProblem").Text : null;
            public bool AutoSetupNote => Shown("txtAutoSetup");
            public Slider ForceFeedback => Find<Slider>("sldForceFeedback");

            public List<Button> SetupButtons =>
                Find<WrapPanel>("panelSetupButtons").Children.OfType<Button>().ToList();

            public List<TuningSettingsPanel.FieldRow> Rows =>
                (Find<ItemsControl>("lstFields").ItemsSource as IEnumerable<TuningSettingsPanel.FieldRow>)?.ToList()
                ?? new List<TuningSettingsPanel.FieldRow>();

            public TuningSettingsPanel.FieldRow Row(string name) => Rows.Single(r => r.Name == name);

            public void Pick(EncoderMode mode) =>
                Combo.SelectedItem = Combo.Items.OfType<ComboBoxItem>().Single(i => (string)i.Tag == mode.ToString());

            public void Click(string setupName) =>
                SetupButtons.Single(b => (string)b.Content == setupName)
                    .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            public void SetForceFeedback(int percent)
            {
                ForceFeedback.Value = percent;
                Panel.CommitForceFeedback();
            }

            private ComboBox Combo => Find<ComboBox>("cmbEncoderMode");
            private bool Shown(string name) =>
                ((FrameworkElement)Panel.FindName(name)).Visibility == Visibility.Visible;
            private T Find<T>(string name) => Assert.IsType<T>(Panel.FindName(name));
        }

        private static FakeTuningBase BaseOn(byte setup, EncoderMode mode, byte forceFeedback = 100)
        {
            var state = FakeTuningBase.Report(setup, (byte)mode);
            state[TuningField.ForceFeedback.Offset + 2] = forceFeedback;
            return new FakeTuningBase { State = state };
        }

        // ── Reading ──────────────────────────────────────────────────────

        [Theory]
        [InlineData(0x02, "Advanced menu, Setup 1")]
        [InlineData(0x03, "Advanced menu, Setup 2")]
        [InlineData(0x81, "Standard menu, Auto Setup")]
        [InlineData(0x82, "Standard menu, Custom")]
        public void Refresh_ShowsTheSetupTheBaseIsUsing_AndItsValues(byte setup, string described)
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(setup, EncoderMode.Constant, forceFeedback: 80));

                page.Panel.Refresh();

                Assert.Equal(described, page.Setup);
                Assert.Equal("Constant", page.Selected);
                Assert.Equal("Constant", page.Saved);
                Assert.Equal(80, page.ForceFeedback.Value);
                Assert.Null(page.Problem);
                Assert.Equal(TuningField.All.Count, page.Rows.Count);
                Assert.Equal("80%", page.Row("FF").Value);
                Assert.Equal("Constant", page.Row("MPS").Value);
            });
        }

        [Fact]
        public void TheValueTable_MarksFieldsWhoseMeaningIsUnconfirmed()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder));

                page.Panel.Refresh();

                Assert.Equal("", page.Row("FF").Note);
                Assert.Equal("unconfirmed", page.Row("BRF").Note);
                Assert.StartsWith("0x", page.Row("BRF").Raw);
            });
        }

        [Fact]
        public void Refresh_ReportsAMissingReply_WhenConnected()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Pulse));
                page.Panel.Refresh();
                page.Base.State = null;

                page.Panel.Refresh();

                Assert.Contains("connected but didn't return a complete tuning report", page.Problem);
                Assert.DoesNotContain("isn't connected", page.Problem);
                Assert.Equal("Setup not known", page.Setup);
                Assert.Null(page.Selected);
                Assert.Empty(page.Rows);
                Assert.Empty(page.SetupButtons);
                Assert.False(page.ForceFeedback.IsEnabled);
            });
        }

        [Fact]
        public void Refresh_SaysNotConnected_OnlyWhenItIsNot()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Pulse));
                page.Base.IsConnected = false;

                page.Panel.Refresh();

                Assert.Contains("isn't connected", page.Problem);
                Assert.Empty(page.Base.SentCol03Reports);
            });
        }

        [Fact]
        public void Refresh_SaysNotConnected_WhenTheBaseGoesDuringTheRead()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Pulse));
                page.Base.DisconnectsOnRead = true;

                page.Panel.Refresh();

                Assert.Single(page.Base.SentCol03Reports);
                Assert.Contains("isn't connected", page.Problem);
                Assert.DoesNotContain("is connected", page.Problem);
            });
        }

        [Fact]
        public void Picking_SaysNotConnected_WhenTheBaseGoesDuringTheFirstRead()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder));
                page.Panel.Refresh();
                page.Base.DisconnectsOnRead = true;

                page.Pick(EncoderMode.Pulse);

                Assert.Contains("isn't connected", page.Problem);
                Assert.DoesNotContain("is connected", page.Problem);
                Assert.Empty(page.Base.Writes);
                Assert.Equal("Encoder", page.Saved);
            });
        }

        [Fact]
        public void Refresh_ShowsAModeItDoesNotKnow_RawAndUnsaved()
        {
            OnStaThread(() =>
            {
                var page = new Page(new FakeTuningBase { State = FakeTuningBase.Report(0x02, 0x7E) });

                page.Panel.Refresh();

                Assert.Null(page.Selected);
                Assert.Null(page.Saved);
                Assert.Equal("0x7E", page.Row("MPS").Raw);
            });
        }

        // ── Following the base ───────────────────────────────────────────

        [Fact]
        public void AReportTheBasePushes_ShowsWithoutARefresh()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder, forceFeedback: 100));
                page.Panel.Refresh();

                // A change made at the wheel: Setup 2, with its own values.
                var pushed = FakeTuningBase.Report(0x03, (byte)EncoderMode.Auto);
                pushed[TuningField.ForceFeedback.Offset + 2] = 60;
                page.Base.Tuning.Enqueue(pushed);

                Assert.Equal("Advanced menu, Setup 2", page.Setup);
                Assert.Equal("Auto", page.Selected);
                Assert.Equal(60, page.ForceFeedback.Value);
                Assert.Empty(page.Base.Writes);
            });
        }

        [Fact]
        public void PushedReports_AreIgnored_OnceThePanelStopsFollowing()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder));
                page.Panel.Refresh();

                page.Panel.StopLive();
                page.Base.Tuning.Enqueue(FakeTuningBase.Report(0x03, (byte)EncoderMode.Auto));

                Assert.Equal("Advanced menu, Setup 1", page.Setup);
            });
        }

        // ── Encoder mode ─────────────────────────────────────────────────

        [Theory]
        [InlineData(0x02)]
        [InlineData(0x03)]
        [InlineData(0x82)]
        public void Picking_SavesTheMode_OnceTheBaseReportsIt(byte setup)
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(setup, EncoderMode.Encoder));
                page.Panel.Refresh();

                page.Pick(EncoderMode.Pulse);

                Assert.Equal("Pulse", page.Selected);
                Assert.Equal("Pulse", page.Saved);
                Assert.Null(page.Problem);
                Assert.Equal(setup, Assert.Single(page.Base.Writes)[FanatecTuningController.WRITE_SETUP_OFFSET]);
            });
        }

        [Fact]
        public void Picking_SavesNothing_WhenTheReadFails()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder));
                page.Panel.Refresh();
                page.Base.State = null;

                page.Pick(EncoderMode.Pulse);

                Assert.Equal("Encoder", page.Saved);
                Assert.Contains("Nothing was changed", page.Problem);
                Assert.DoesNotContain("isn't connected", page.Problem);
                Assert.Empty(page.Base.Writes);
            });
        }

        [Fact]
        public void Picking_PutsTheBasesModeBack_WhenTheBaseDoesNotTakeTheChange()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder));
                page.Panel.Refresh();
                page.Base.IgnoresWrites = true;

                page.Pick(EncoderMode.Pulse);

                Assert.Equal("Encoder", page.Saved);
                Assert.Equal("Encoder", page.Selected);
                Assert.Contains("didn't take the change", page.Problem);
            });
        }

        [Fact]
        public void Picking_SavesNothing_WhenTheChangeCannotBeConfirmed()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder));
                page.Panel.Refresh();
                page.Base.ReadsAnswered = 1;

                page.Pick(EncoderMode.Pulse);

                Assert.Single(page.Base.Writes);
                Assert.Equal("Encoder", page.Saved);
                Assert.Contains("no complete tuning report", page.Problem);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Picking_ShowsTheNewSetupWithoutSavingItsModeAsConfirmation(bool failsAck)
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder));
                page.Panel.Refresh();
                page.Base.IgnoresWrites = true;
                page.Base.FailsAck = failsAck;
                using (page.Base.Tuning.Tap(_ => page.Base.State = FakeTuningBase.Report(0x82, (byte)EncoderMode.Pulse)))
                    page.Pick(EncoderMode.Pulse);

                Assert.Contains("setup changed", page.Problem);
                Assert.Equal("Standard menu, Custom", page.Setup);
                Assert.Equal("Pulse", page.Selected);
                Assert.Equal("Encoder", page.Saved);
            });
        }

        // ── Force feedback ───────────────────────────────────────────────

        [Fact]
        public void ForceFeedback_IsWrittenToTheSetupInUse()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x03, EncoderMode.Encoder, forceFeedback: 100));
                page.Panel.Refresh();

                page.SetForceFeedback(75);

                var write = Assert.Single(page.Base.Writes);
                Assert.Equal(0x03, write[FanatecTuningController.WRITE_SETUP_OFFSET]);
                Assert.Equal(75, write[TuningField.ForceFeedback.Offset + 3]);
                Assert.Equal("75%", page.Row("FF").Value);
                Assert.Null(page.Problem);
            });
        }

        [Fact]
        public void ForceFeedback_ShowsTheNewSetupWithoutClaimingTheChangeFailed()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder));
                page.Panel.Refresh();
                page.Base.IgnoresWrites = true;
                var other = BaseOn(0x03, EncoderMode.Auto, forceFeedback: 80);
                using (page.Base.Tuning.Tap(_ => page.Base.State = other.State))
                    page.SetForceFeedback(70);

                Assert.Contains("setup changed", page.Problem);
                Assert.Equal("Advanced menu, Setup 2", page.Setup);
                Assert.Equal(80, page.ForceFeedback.Value);
                Assert.Equal("Encoder", page.Saved);
            });
        }

        [Fact]
        public void ForceFeedback_IsNotWritten_WhenUnchanged()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder, forceFeedback: 90));
                page.Panel.Refresh();

                page.SetForceFeedback(90);

                Assert.Empty(page.Base.Writes);
            });
        }

        [Fact]
        public void ForceFeedback_GoesBackToTheBasesValue_WhenTheBaseDoesNotTakeIt()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder, forceFeedback: 90));
                page.Panel.Refresh();
                page.Base.IgnoresWrites = true;

                page.SetForceFeedback(50);

                Assert.Equal(90, page.ForceFeedback.Value);
                Assert.Contains("didn't take the change", page.Problem);
            });
        }

        [Fact]
        public void PendingForceFeedback_IsDropped_WhenASetupButtonSwitchesSetups()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Constant, forceFeedback: 100));
                var setup2 = FakeTuningBase.Report(0x03, (byte)EncoderMode.Auto);
                setup2[TuningField.ForceFeedback.Offset + 2] = 60;
                page.Base.OtherSetups[0x03] = setup2;
                page.Panel.Refresh();

                // Nudge the slider on Setup 1 (starts the 400 ms delay), then
                // switch to Setup 2 before the delay fires.
                page.ForceFeedback.Value = 40;
                page.Click("Setup 2");
                page.Panel.CommitForceFeedback();

                Assert.Equal("Advanced menu, Setup 2", page.Setup);
                Assert.Equal(60, page.ForceFeedback.Value);
                Assert.Empty(page.Base.Writes);
            });
        }

        [Fact]
        public void PendingForceFeedback_IsDropped_WhenTheWheelSwitchesSetups()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Constant, forceFeedback: 100));
                page.Panel.Refresh();

                page.ForceFeedback.Value = 40;

                var setup2 = FakeTuningBase.Report(0x03, (byte)EncoderMode.Auto);
                setup2[TuningField.ForceFeedback.Offset + 2] = 60;
                page.Base.State = setup2;
                page.Base.Tuning.Enqueue(setup2);
                page.Panel.CommitForceFeedback();

                Assert.Equal("Advanced menu, Setup 2", page.Setup);
                Assert.Equal(60, page.ForceFeedback.Value);
                Assert.Empty(page.Base.Writes);
            });
        }

        [Fact]
        public void ForceFeedbackDrag_IsDropped_WhenTheWheelSwitchesSetupsMidDrag()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Constant, forceFeedback: 100));
                page.Panel.Refresh();

                page.ForceFeedback.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                page.ForceFeedback.Value = 40;

                // Wheel switches to Setup 2 while the thumb is still held.
                var setup2 = FakeTuningBase.Report(0x03, (byte)EncoderMode.Auto);
                setup2[TuningField.ForceFeedback.Offset + 2] = 60;
                page.Base.State = setup2;
                page.Base.Tuning.Enqueue(setup2);

                Assert.Equal(60, page.ForceFeedback.Value);

                // Even if the thumb moves slightly before release, releasing
                // must not write onto Setup 2 and must snap back to Setup 2's value.
                page.ForceFeedback.Value = 35;
                page.ForceFeedback.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });

                Assert.Equal("Advanced menu, Setup 2", page.Setup);
                Assert.Equal(60, page.ForceFeedback.Value);
                Assert.Empty(page.Base.Writes);
            });
        }

        [Fact]
        public void ForceFeedbackDrag_SurvivesASameSetupPush_AndWritesOnRelease()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Constant, forceFeedback: 100));
                page.Panel.Refresh();

                page.ForceFeedback.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                page.ForceFeedback.Value = 55;

                // Another field changes on the same setup while dragging.
                var sameSetup = FakeTuningBase.Report(0x02, (byte)EncoderMode.Pulse);
                sameSetup[TuningField.ForceFeedback.Offset + 2] = 100;
                page.Base.State = sameSetup;
                page.Base.Tuning.Enqueue(sameSetup);

                Assert.Equal(55, page.ForceFeedback.Value);

                page.ForceFeedback.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });

                var write = Assert.Single(page.Base.Writes);
                Assert.Equal(0x02, write[FanatecTuningController.WRITE_SETUP_OFFSET]);
                Assert.Equal(55, write[TuningField.ForceFeedback.Offset + 3]);
            });
        }

        // ── Setups ───────────────────────────────────────────────────────

        [Fact]
        public void TheAdvancedMenu_OffersAutoSetupAndFiveSetups()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x03, EncoderMode.Encoder));
                page.Panel.Refresh();

                Assert.Equal(
                    new[] { "Auto Setup", "Setup 1", "Setup 2", "Setup 3", "Setup 4", "Setup 5" },
                    page.SetupButtons.Select(b => (string)b.Content));
                Assert.Equal("Setup 2", (string)page.SetupButtons.Single(b => !b.IsEnabled).Content);
            });
        }

        [Fact]
        public void TheStandardMenu_OffersOnlyAutoSetupAndCustom()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x82, EncoderMode.Encoder));
                page.Panel.Refresh();

                Assert.Equal(new[] { "Auto Setup", "Custom" }, page.SetupButtons.Select(b => (string)b.Content));
            });
        }

        [Fact]
        public void ASetupButton_SwitchesTheBase_AndShowsThatSetupsValues()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Constant, forceFeedback: 100));
                var setup2 = FakeTuningBase.Report(0x03, (byte)EncoderMode.Auto);
                setup2[TuningField.ForceFeedback.Offset + 2] = 60;
                page.Base.OtherSetups[0x03] = setup2;
                page.Panel.Refresh();

                page.Click("Setup 2");

                Assert.Equal("Advanced menu, Setup 2", page.Setup);
                Assert.Equal("Auto", page.Selected);
                Assert.Equal(60, page.ForceFeedback.Value);
                Assert.Null(page.Problem);
                Assert.Empty(page.Base.Writes);
            });
        }

        // PROVISIONAL (issue 201): on Auto Setup the change is sent, with a note.
        [Theory]
        [InlineData(0x01)]
        [InlineData(0x81)]
        public void Picking_OnAutoSetup_StillWrites_AndSaysTheGameOwnsTheValues(byte setup)
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(setup, EncoderMode.Encoder));
                page.Panel.Refresh();
                Assert.True(page.AutoSetupNote);

                page.Pick(EncoderMode.Pulse);

                Assert.Single(page.Base.Writes);
                Assert.Equal("Pulse", page.Saved);
                Assert.True(page.AutoSetupNote);
            });
        }

        [Theory]
        [InlineData(0x02)]
        [InlineData(0x82)]
        public void TheAutoSetupNote_IsHidden_OnOtherSetups(byte setup)
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(setup, EncoderMode.Encoder));

                page.Panel.Refresh();

                Assert.False(page.AutoSetupNote);
            });
        }

        [Fact]
        public void HardwareTestActive_RefusesReadsAndWrites_AndRefreshesWhenTestEnds()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder, forceFeedback: 90));
                page.Panel.Refresh();
                page.Base.SentCol03Reports.Clear();

                bool testActive = true;
                page.Panel.HardwareTestActiveSource = () => testActive;

                page.Panel.Refresh();
                Assert.Empty(page.Base.SentCol03Reports);
                Assert.Contains("hardware test is running", page.Problem);
                Assert.Null(page.Selected);
                Assert.False(page.ForceFeedback.IsEnabled);

                // Pushed reports while the test owns the base are ignored.
                page.Base.Tuning.Enqueue(FakeTuningBase.Report(0x03, (byte)EncoderMode.Auto));
                Assert.Equal("Setup not known", page.Setup);

                page.Pick(EncoderMode.Pulse);
                Assert.Empty(page.Base.SentCol03Reports);
                Assert.Equal("Encoder", page.Saved);
                Assert.Contains("hardware test is running", page.Problem);

                // Once the test finishes, the connection check reads the base again.
                testActive = false;
                page.Panel.CheckConnection();
                Assert.Equal("Advanced menu, Setup 1", page.Setup);
                Assert.Equal("Encoder", page.Selected);
                Assert.Equal(90, page.ForceFeedback.Value);
                Assert.Null(page.Problem);
            });
        }

        [Fact]
        public void ForceFeedback_DoesNotWrite_WhenTheBaseSwitchedSetupsBeforeItsPushReachedThePanel()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder, forceFeedback: 100));
                page.Panel.Refresh();

                // Base switches to Setup 2 without pushing a live report first.
                var setup2 = FakeTuningBase.Report(0x03, (byte)EncoderMode.Auto);
                setup2[TuningField.ForceFeedback.Offset + 2] = 60;
                page.Base.State = setup2;

                page.SetForceFeedback(40);

                Assert.Empty(page.Base.Writes);
                Assert.Contains("switched to a different setup", page.Problem);
                Assert.Equal("Advanced menu, Setup 2", page.Setup);
                Assert.Equal(60, page.ForceFeedback.Value);
                Assert.Equal("Encoder", page.Saved);
            });
        }

        [Fact]
        public void Picking_DoesNotWrite_WhenTheBaseSwitchedSetupsBeforeItsPushReachedThePanel()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder));
                page.Panel.Refresh();

                page.Base.State = FakeTuningBase.Report(0x03, (byte)EncoderMode.Auto);

                page.Pick(EncoderMode.Pulse);

                Assert.Empty(page.Base.Writes);
                Assert.Contains("switched to a different setup", page.Problem);
                Assert.Equal("Advanced menu, Setup 2", page.Setup);
                Assert.Equal("Auto", page.Selected);
                Assert.Equal("Encoder", page.Saved);
            });
        }

        [Fact]
        public void ForceFeedbackDrag_DoesNotWrite_WhenCanceled()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Constant, forceFeedback: 80));
                page.Panel.Refresh();

                page.ForceFeedback.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                page.ForceFeedback.Value = 35;
                page.ForceFeedback.RaiseEvent(new DragCompletedEventArgs(0, 0, canceled: true) { RoutedEvent = Thumb.DragCompletedEvent });

                Assert.Empty(page.Base.Writes);
                Assert.Equal(80, page.ForceFeedback.Value);
            });
        }

        [Fact]
        public void ForceFeedback_StillCommitsAfterMidDragDisconnectAndReconnect()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Constant, forceFeedback: 80));
                page.Panel.Refresh();

                // Start dragging, then disconnect without WPF firing DragCompleted.
                page.ForceFeedback.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                page.Base.IsConnected = false;
                page.Panel.CheckConnection();

                // Reconnect and nudge the slider via keyboard/value change.
                page.Base.IsConnected = true;
                page.Panel.CheckConnection();
                page.SetForceFeedback(65);

                var write = Assert.Single(page.Base.Writes);
                Assert.Equal(65, write[TuningField.ForceFeedback.Offset + 3]);
            });
        }

        [Fact]
        public void QueuedTapCallback_DoesNotRestoreStaleState_AfterUnconfirmedWrite()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder, forceFeedback: 90));
                page.Panel.Refresh();

                // Enqueue a live report from a worker thread so it queues via Dispatcher.BeginInvoke,
                // then complete an unconfirmed write on the UI thread before pumping the dispatcher.
                var stale = FakeTuningBase.Report(0x02, (byte)EncoderMode.Encoder);
                stale[TuningField.ForceFeedback.Offset + 2] = 90;
                var worker = new Thread(() => page.Base.Tuning.Enqueue(stale));
                worker.Start();
                worker.Join();

                page.Base.ReadsAnswered = 1;
                page.Pick(EncoderMode.Pulse);

                Assert.Equal("Setup not known", page.Setup);
                Assert.False(page.ForceFeedback.IsEnabled);

                // Pump the queued BeginInvoke callback; it belongs to the superseded tap and must be ignored.
                var frame = new System.Windows.Threading.DispatcherFrame();
                page.Panel.Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() => frame.Continue = false));
                System.Windows.Threading.Dispatcher.PushFrame(frame);

                Assert.Equal("Setup not known", page.Setup);
                Assert.False(page.ForceFeedback.IsEnabled);
                Assert.Contains("no complete tuning report", page.Problem);
            });
        }

        [Fact]
        public void LiveReport_ClearsPreviousProblemBanner()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder, forceFeedback: 90));
                page.Panel.Refresh();
                page.Base.IgnoresWrites = true;
                page.Pick(EncoderMode.Pulse);
                Assert.NotNull(page.Problem);

                var live = FakeTuningBase.Report(0x03, (byte)EncoderMode.Auto);
                live[TuningField.ForceFeedback.Offset + 2] = 70;
                page.Base.Tuning.Enqueue(live);

                Assert.Null(page.Problem);
                Assert.Equal("Advanced menu, Setup 2", page.Setup);
                Assert.Equal(70, page.ForceFeedback.Value);
            });
        }

        // ── Undo ─────────────────────────────────────────────────────────

        [Fact]
        public void Undo_PutsBackWhatTheSetupHeld_InOneWrite()
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                var controls = new ForceFeedbackControls(
                    page.Panel.TuningSource(), () => true, () => true) { RunInBackground = job => job() };
                controls.Tick();
                page.Panel.UndoSource = controls.UndoFor;
                page.Panel.UndoRunner = (setup, connection, done) => controls.Undo(setup, connection, done);
                page.Panel.Refresh();
                var before = (byte[])page.Base.State!.Clone();
                var undo = (Button)page.Panel.FindName("btnUndo");
                Assert.False(undo.IsEnabled);

                SliderFor(page, "NDP").Value = 60;
                page.Panel.Sliders.CommitPending();
                SliderFor(page, "SEN").Value = 90;
                page.Panel.Sliders.CommitPending();
                Assert.True(undo.IsEnabled);
                page.Base.SentCol03Reports.Clear();

                SliderFor(page, "NFR").Value = 77; // not sent yet, and must not be
                page.Panel.BtnUndo_Click(undo, new RoutedEventArgs());
                page.Panel.Sliders.CommitPending();

                Assert.Single(page.Base.Writes);
                Assert.Equal(before, page.Base.State);
                Assert.Equal(20, SliderFor(page, "NDP").Value);
                Assert.False(undo.IsEnabled);
                Assert.Null(page.Problem);
            });
        }

        [Fact]
        public void Undo_LandsAfterAButtonPressAlreadyOnItsWay()
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                var jobs = new Queue<Action>();
                void RunJobs() { while (jobs.Count > 0) jobs.Dequeue()(); }
                var controls = new ForceFeedbackControls(
                    page.Panel.TuningSource(), () => true, () => true) { RunInBackground = jobs.Enqueue };
                controls.Tick();
                RunJobs();
                page.Panel.UndoSource = controls.UndoFor;
                page.Panel.UndoRunner = (setup, connection, done) => controls.Undo(setup, connection, done);
                page.Panel.Refresh();
                SliderFor(page, "NDP").Value = 60;
                page.Panel.Sliders.CommitPending();

                controls.Adjust(ForceFeedbackSetting.NaturalDamper, 1);
                page.Panel.BtnUndo_Click(page.Panel, new RoutedEventArgs());
                RunJobs();

                Assert.Equal(20, ForceFeedbackSetting.NaturalDamper.Read(page.Base.State!));
                Assert.Equal(20, SliderFor(page, "NDP").Value);
                Assert.Null(page.Problem);
            });
        }

        [Fact]
        public void AReconnectBetweenChecks_IsReadAgain()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Constant, forceFeedback: 80));
                page.Panel.Refresh();
                page.Base.State![TuningField.ForceFeedback.Offset + 2] = 35;
                page.Panel.CheckConnection();
                Assert.Equal(80, page.ForceFeedback.Value); // same connection: nothing to catch up on

                page.Base.Connection = new object();
                page.Panel.CheckConnection();
                Assert.Equal(35, page.ForceFeedback.Value);

                page.Base.Connection = new object();
                page.SetForceFeedback(90);
                Assert.Empty(page.Base.Writes); // chosen for the base before
                Assert.Equal(35, page.ForceFeedback.Value);
            });
        }

        [Fact]
        public void ASettingSliderDrag_IsDropped_WhenTheSetupChangesMidDrag()
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                page.Panel.Refresh();
                var slider = SliderFor(page, "NDP");
                slider.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                slider.Value = 40;

                var other = (byte[])page.Base.State!.Clone();
                other[FanatecTuningController.READ_SETUP_OFFSET] = 0x03;
                page.Base.State = other;
                page.Base.Tuning.Enqueue((byte[])other.Clone());
                slider.Value = 70;
                slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
                page.Panel.Sliders.CommitPending();

                Assert.Empty(page.Base.Writes);
                Assert.Equal(20, slider.Value);
            });
        }

        [Theory]
        [InlineData("NDP")]
        [InlineData("FF")]
        public void AHeldDrag_WritesNothing_AfterAReconnect(string name)
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                var slider = name == "FF" ? page.ForceFeedback : SliderFor(page, name);
                double reported = slider.Value;
                void Commit()
                {
                    page.Panel.Sliders.CommitPending();
                    page.Panel.CommitForceFeedback();
                }

                slider.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                slider.Value = 40;
                page.Base.Connection = new object();
                page.Panel.CheckConnection();
                slider.Value = 50; // still held
                Commit();
                Assert.Empty(page.Base.Writes);

                slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
                Commit();
                Assert.Empty(page.Base.Writes);
                Assert.Equal(reported, slider.Value);

                slider.Value = 60; // let go, so this is a change of its own
                Commit();
                Assert.Single(page.Base.Writes);
            });
        }

        [Fact]
        public void AChange_IsNotWritten_WhenTheBaseReconnectsJustBeforeIt()
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                var changes = new Action[]
                {
                    () => page.SetForceFeedback(55),
                    () => page.Pick(EncoderMode.Pulse),
                    () => page.Click("Setup 2"),
                    () =>
                    {
                        SliderFor(page, "NDP").Value = 60;
                        page.Panel.Sliders.CommitPending();
                    },
                };
                foreach (var change in changes)
                {
                    // After the page's own check, as the write takes the base.
                    page.Base.OnNextBatch = () => page.Base.Connection = new object();
                    change();
                    Assert.Null(page.Base.OnNextBatch);
                    Assert.DoesNotContain(page.Base.SentCol03Reports,
                        r => r[2] != FanatecTuningController.SUBCMD_READ);
                    Assert.Null(page.Problem);
                    Assert.Equal("Advanced menu, Setup 1", page.Setup);
                    Assert.Equal(20, SliderFor(page, "NDP").Value);
                }
            });
        }

        [Fact]
        public void Undo_IsForTheConnectionShown_AndReadsTheNewOneInstead()
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                var controls = new ForceFeedbackControls(
                    page.Panel.TuningSource(), () => true, () => true) { RunInBackground = job => job() };
                page.Panel.UndoSource = controls.UndoFor;
                page.Panel.UndoRunner = (setup, connection, done) => controls.Undo(setup, connection, done);

                page.Base.Connection = new object(); // not noticed by the page yet
                controls.Tick();
                controls.Adjust(ForceFeedbackSetting.NaturalDamper, 1);
                int adjusted = ForceFeedbackSetting.NaturalDamper.Read(page.Base.State!)!.Value;
                Assert.NotEqual(20, adjusted);
                page.Base.SentCol03Reports.Clear();

                page.Panel.BtnUndo_Click(page.Panel, new RoutedEventArgs());

                Assert.Empty(page.Base.Writes);
                Assert.Equal(adjusted, SliderFor(page, "NDP").Value);
                Assert.Null(page.Problem);
            });
        }

        [Fact]
        public void AnUndoOutcome_IsIgnored_OnceSomethingNewerIsShown()
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                Action<TuningWriteResult>? finish = null;
                page.Panel.UndoRunner = (setup, connection, done) => finish = done;
                var lost = new TuningWriteResult(TuningWriteStatus.NotConfirmed, null);

                foreach (var newer in new Action[] { page.Panel.Refresh, () => page.SetForceFeedback(45) })
                {
                    page.Panel.BtnUndo_Click(page.Panel, new RoutedEventArgs());
                    newer();
                    finish!(lost);
                    Assert.Equal("Advanced menu, Setup 1", page.Setup);
                    Assert.Null(page.Problem);
                }

                page.Panel.BtnUndo_Click(page.Panel, new RoutedEventArgs());
                finish!(lost);
                Assert.Equal("Setup not known", page.Setup);
                Assert.NotNull(page.Problem);
            });
        }

        // ── Saving ───────────────────────────────────────────────────────

        private static Page PageThatSaves(byte setup = 0x02)
        {
            var page = PageWithDamperAt20(setup);
            page.Controls.Tick();
            page.Panel.Refresh();
            return page;
        }

        // From here on the page's changes wait until the returned action runs them.
        private static Action QueueJobs(Page page)
        {
            var jobs = new Queue<Action>();
            page.Controls.RunInBackground = jobs.Enqueue;
            return () => { while (jobs.Count > 0) jobs.Dequeue()(); };
        }

        private static bool ShowsSaved(Page page) =>
            ((TextBlock)page.Panel.FindName("txtSaved")).Visibility == Visibility.Visible;

        [Fact]
        public void Save_StoresWhatTheSlidersShow_AndSaysSoUntilItChanges()
        {
            OnStaThread(() =>
            {
                var page = PageThatSaves();
                Assert.False(ShowsSaved(page));

                SliderFor(page, "NDP").Value = 60; // not sent yet
                page.Panel.BtnSave_Click(page.Panel, new RoutedEventArgs());

                Assert.Equal(60, ForceFeedbackSetting.NaturalDamper.Read(page.Base.Stored!));
                Assert.True(ShowsSaved(page));
                Assert.Null(page.Problem);

                SliderFor(page, "NDP").Value = 30;
                page.Panel.Sliders.CommitPending();
                Assert.False(ShowsSaved(page));
            });
        }

        [Fact]
        public void Save_IsSkipped_WhenASliderChangeBeforeItFails()
        {
            OnStaThread(() =>
            {
                var page = PageThatSaves();
                page.Base.IgnoresWrites = true;
                SliderFor(page, "NDP").Value = 60;
                SliderFor(page, "NFR").Value = SliderFor(page, "NFR").Value; // no change
                page.Panel.BtnSave_Click(page.Panel, new RoutedEventArgs());

                Assert.Null(page.Base.Stored);
                Assert.False(ShowsSaved(page));
                Assert.NotNull(page.Problem);
            });
        }

        [Fact]
        public void ASliderChange_LandsAfterAnOlderButtonPress_AndIsWhatGetsSaved()
        {
            OnStaThread(() =>
            {
                var page = PageThatSaves();
                var run = QueueJobs(page);
                page.Controls.Adjust(ForceFeedbackSetting.NaturalDamper, 1); // still resting
                SliderFor(page, "NDP").Value = 60;
                page.Panel.BtnSave_Click(page.Panel, new RoutedEventArgs());
                Assert.Empty(page.Base.Writes);
                run();

                Assert.Equal(60, page.Base.Writes.Last()[0x0E]);
                Assert.Equal(60, ForceFeedbackSetting.NaturalDamper.Read(page.Base.Stored!));
                Assert.Equal(60, SliderFor(page, "NDP").Value);
                Assert.True(ShowsSaved(page));
            });
        }

        [Fact]
        public void Save_IsRefused_WhenASliderChangeStillWaitingFails()
        {
            OnStaThread(() =>
            {
                var page = PageThatSaves();
                var run = QueueJobs(page);
                page.Base.IgnoresWrites = true;
                SliderFor(page, "NDP").Value = 60;
                page.Panel.BtnSave_Click(page.Panel, new RoutedEventArgs());
                run();

                Assert.Null(page.Base.Stored);
                Assert.False(ShowsSaved(page));
                Assert.Contains("Nothing was saved", page.Problem);
                Assert.Equal(20, SliderFor(page, "NDP").Value);
            });
        }

        [Fact]
        public void ASaveOutcome_DoesNotReplaceANewerReport()
        {
            OnStaThread(() =>
            {
                var page = PageThatSaves();
                Action<TuningWriteResult>? finish = null;
                page.Panel.SaveRunner = (setup, connection, done) => finish = done;
                page.Panel.BtnSave_Click(page.Panel, new RoutedEventArgs());
                var saved = (byte[])page.Base.State!.Clone();

                page.Base.State[0x0D] = 45; // turned at the wheel meanwhile
                page.Base.Tuning.Enqueue((byte[])page.Base.State.Clone());
                finish!(new TuningWriteResult(TuningWriteStatus.Applied, saved));

                Assert.Equal(45, SliderFor(page, "NDP").Value);
                Assert.False(ShowsSaved(page));
                Assert.Null(page.Problem);
            });
        }

        [Fact]
        public void AFailedSave_IsShownAsAProblem()
        {
            OnStaThread(() =>
            {
                var page = PageThatSaves();
                page.Base.FailsSaves = true;
                page.Panel.BtnSave_Click(page.Panel, new RoutedEventArgs());
                Assert.False(ShowsSaved(page));
                Assert.Contains("couldn't be confirmed", page.Problem);
            });
        }

        [Theory]
        [InlineData(0x02, true)]
        [InlineData(0x01, false)]
        public void Save_IsOffered_ExceptOnAutoSetup(byte setup, bool offered)
        {
            OnStaThread(() =>
            {
                var page = PageThatSaves(setup);
                Assert.Equal(offered, ((Button)page.Panel.FindName("btnSave")).IsEnabled);
            });
        }

        // ── The other force feedback sliders ─────────────────────────────

        private static Slider SliderFor(Page page, string name) =>
            ((StackPanel)page.Panel.FindName("panelForceFeedbackSettings")).Children
                .OfType<StackPanel>().SelectMany(r => r.Children.OfType<Slider>())
                .Single(s => (string)s.Tag == name);

        private static Page PageWithDamperAt20(byte setup = 0x02)
        {
            var page = new Page(BaseOn(setup, EncoderMode.Encoder));
            page.Panel.SensitivityKnownSource = () => true;
            page.Base.State![0x0D] = 20;
            page.Panel.Refresh();
            return page;
        }

        [Fact]
        public void ASettingSlider_WritesItsOwnByte_OnceItRests()
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                var expected = FanatecTuningController.BuildWriteBuffer(page.Base.State!);
                expected[0x0E] = 25;
                var slider = SliderFor(page, "NDP");
                Assert.Equal(20, slider.Value);

                slider.Value = 25;
                Assert.Empty(page.Base.Writes);
                page.Panel.Sliders.CommitPending();

                Assert.Equal(expected, Assert.Single(page.Base.Writes));
                Assert.Null(page.Problem);
            });
        }

        [Fact]
        public void ASlider_StaysWhereItWasPut_WhileItsChangeIsOnItsWay()
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                Action<TuningWriteResult>? finish = null;
                page.Panel.WriteRunner = (changes, setup, connection, done) => finish = done;
                SliderFor(page, "NDP").Value = 60;
                page.Panel.Sliders.CommitPending();

                var report = (byte[])page.Base.State!.Clone();
                page.Base.Tuning.Enqueue((byte[])report.Clone()); // read before the write
                Assert.Equal(60, SliderFor(page, "NDP").Value);

                var written = (byte[])report.Clone();
                written[0x0D] = 60;
                var newer = (byte[])written.Clone();
                newer[0x0E] = 77; // friction, turned at the wheel after the read back
                page.Base.Tuning.Enqueue((byte[])written.Clone());
                page.Base.Tuning.Enqueue((byte[])newer.Clone());
                finish!(new TuningWriteResult(TuningWriteStatus.Applied, written));

                Assert.Equal(60, SliderFor(page, "NDP").Value);
                Assert.Equal(77, SliderFor(page, "NFR").Value);
                Assert.Null(page.Problem);
            });
        }

        [Theory]
        [InlineData("NDP")]
        [InlineData("FF")]
        public void ASliderPutBack_WhileItsChangeIsOnItsWay_IsWrittenToo(string name)
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                var slider = name == "FF" ? page.ForceFeedback : SliderFor(page, name);
                double before = slider.Value;
                var run = QueueJobs(page);
                foreach (double value in new[] { 60, before })
                {
                    slider.Value = value;
                    page.Panel.CommitForceFeedback();
                    page.Panel.Sliders.CommitPending();
                }
                run();

                Assert.Equal(2, page.Base.Writes.Count);
                Assert.Equal(before, slider.Value);
                Assert.Equal(before, page.Base.State![name == "FF" ? 0x04 : 0x0D]);
            });
        }

        [Fact]
        public void ASetupButton_WaitsForTheSliderChangeBeforeIt()
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                var run = QueueJobs(page);
                page.SetForceFeedback(45);
                page.Click("Setup 2");
                run();

                var write = Assert.Single(page.Base.Writes);
                Assert.Equal(0x02, write[FanatecTuningController.WRITE_SETUP_OFFSET]);
                Assert.Equal(45, page.Base.OtherSetups[0x02][0x04]);
                Assert.Equal("Advanced menu, Setup 2", page.Setup);
                Assert.Null(page.Problem);
            });
        }

        [Fact]
        public void ASettingSlider_IsNotWritten_AfterTheSetupChanged()
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                SliderFor(page, "NDP").Value = 25;

                // Changed at the base, and not yet reported when the slider is let go.
                page.Base.State![FanatecTuningController.READ_SETUP_OFFSET] = 0x04;
                page.Panel.Sliders.CommitPending();

                Assert.Empty(page.Base.Writes);
                Assert.Equal(20, SliderFor(page, "NDP").Value);
            });
        }

        [Fact]
        public void TheSensitivitySlider_IsOff_WhereItsScaleIsNotKnown()
        {
            OnStaThread(() =>
            {
                var page = PageWithDamperAt20();
                page.Base.State![0x03] = 0xB7;
                page.Panel.Refresh();
                Assert.True(SliderFor(page, "SEN").IsEnabled);
                Assert.Equal(540, SliderFor(page, "SEN").Value);

                page.Panel.SensitivityKnownSource = () => false;
                page.Panel.Refresh();
                Assert.False(SliderFor(page, "SEN").IsEnabled);
                Assert.True(SliderFor(page, "NDP").IsEnabled);
            });
        }
    }
}
