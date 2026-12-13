using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Tuning;
using FanaBridge.Settings;
using FanaBridge.Tests.TestDoubles;
using FanaBridge.UI.Settings;
using Xunit;

namespace FanaBridge.Tests.Plugin.UI.Settings
{
    /// <summary>
    /// The Tuning tab shows what the base holds, says so when it cannot read or
    /// change it, and never saves a mode the base did not report.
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
                Panel.Bind(Settings);
            }

            public string? Saved => Settings.Current.EncoderMode;
            public string? Selected => (string?)((ComboBoxItem?)Combo.SelectedItem)?.Tag;
            public string Source => Find<TextBlock>("txtSource").Text;
            public string? Problem => Shown("panelProblem") ? Find<TextBlock>("txtProblem").Text : null;
            public bool AutoSetupNote => Shown("txtAutoSetup");

            public void Pick(EncoderMode mode) =>
                Combo.SelectedItem = Combo.Items.OfType<ComboBoxItem>().Single(i => (string)i.Tag == mode.ToString());

            private ComboBox Combo => Find<ComboBox>("cmbEncoderMode");
            private bool Shown(string name) =>
                ((FrameworkElement)Panel.FindName(name)).Visibility == Visibility.Visible;
            private T Find<T>(string name) => Assert.IsType<T>(Panel.FindName(name));
        }

        private static FakeTuningBase BaseOn(byte setup, EncoderMode mode) =>
            new FakeTuningBase { State = FakeTuningBase.Report(setup, (byte)mode) };

        [Theory]
        [InlineData(0x02)]
        [InlineData(0x03)]
        [InlineData(0x81)]
        [InlineData(0x82)]
        public void Refresh_ShowsAndSavesTheModeTheBaseReports_OnAnySetup(byte setup)
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(setup, EncoderMode.Constant));

                page.Panel.Refresh();

                Assert.Equal("Constant", page.Selected);
                Assert.Equal("Constant", page.Saved);
                Assert.Null(page.Problem);
                Assert.Contains("0x" + setup.ToString("X2"), page.Source);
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
                // Still the earlier mode, and labelled as not read.
                Assert.Equal("Pulse", page.Selected);
                Assert.StartsWith("Not read from the base", page.Source);
            });
        }

        [Fact]
        public void Refresh_SelectsNothing_WhenNothingWasEverRead()
        {
            OnStaThread(() =>
            {
                var page = new Page(new FakeTuningBase());

                page.Panel.Refresh();

                Assert.Null(page.Selected);
                Assert.Null(page.Saved);
                Assert.NotNull(page.Problem);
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
        public void Refresh_FlagsAModeItDoesNotKnow_WithoutSavingIt()
        {
            OnStaThread(() =>
            {
                var page = new Page(new FakeTuningBase { State = FakeTuningBase.Report(0x02, 0x7E) });

                page.Panel.Refresh();

                Assert.Null(page.Selected);
                Assert.Null(page.Saved);
                Assert.Contains("0x7E", page.Problem);
            });
        }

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
                Assert.Equal("Encoder", page.Selected);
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
                Assert.Contains("Encoder (Relative)", page.Problem);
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
                Assert.StartsWith("Not read from the base", page.Source);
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
                Assert.Contains("0x82", page.Source);
                Assert.Equal("Pulse", page.Selected);
                Assert.Equal("Encoder", page.Saved);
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
        public void HardwareTestActive_RefusesReadsAndWritesWithoutSaving()
        {
            OnStaThread(() =>
            {
                var page = new Page(BaseOn(0x02, EncoderMode.Encoder));
                page.Panel.Refresh();
                page.Base.SentCol03Reports.Clear();
                page.Panel.HardwareTestActiveSource = () => true;

                page.Panel.Refresh();
                Assert.Empty(page.Base.SentCol03Reports);
                Assert.Contains("hardware test is running", page.Problem);

                page.Pick(EncoderMode.Pulse);
                Assert.Empty(page.Base.SentCol03Reports);
                Assert.Equal("Encoder", page.Saved);
                Assert.Equal("Encoder", page.Selected);
                Assert.Contains("hardware test is running", page.Problem);
            });
        }
    }
}
