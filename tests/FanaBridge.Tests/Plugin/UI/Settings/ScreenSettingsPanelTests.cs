using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Display;
using FanaBridge.UI.Settings;
using Xunit;

namespace FanaBridge.Tests.Plugin.UI.Settings
{
    public class ScreenSettingsPanelTests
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

        private static List<(string Content, object Tag)> Items(ComboBox combo) =>
            combo.Items.Cast<ComboBoxItem>()
                .Select(i => ((string)i.Content, i.Tag))
                .ToList();

        [Fact]
        public void BasicOledWheel_ShowsLabelsBothLogoChoicesAndIdleControls()
        {
            OnStaThread(() =>
            {
                var panel = new ScreenSettingsPanel();
                var settings = new DisplaySettings();

                panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                var lblDisplayMode = Assert.IsType<TextBlock>(panel.FindName("lblDisplayMode"));
                var cmbDisplayMode = Assert.IsType<ComboBox>(panel.FindName("cmbDisplayMode"));
                var panelIdle = Assert.IsType<StackPanel>(panel.FindName("panelIdleDisplay"));
                var cmbIdleMode = Assert.IsType<ComboBox>(panel.FindName("cmbIdleDisplayMode"));
                var panelTimeout = Assert.IsType<StackPanel>(panel.FindName("panelIdleTimeout"));
                var cmbTimeout = Assert.IsType<ComboBox>(panel.FindName("cmbIdleDisplayMinutes"));

                Assert.Equal(Visibility.Visible, lblDisplayMode.Visibility);
                Assert.Equal("While a game is running", lblDisplayMode.Text);
                Assert.Equal(Visibility.Visible, panelIdle.Visibility);

                var modeItems = Items(cmbDisplayMode);
                Assert.Equal(7, modeItems.Count);
                Assert.Equal(("Fanatec logo", (object)"Logo"), modeItems[5]);
                Assert.Equal(("Fanatec logo (inverted)", (object)"LogoInverted"), modeItems[6]);

                var idleItems = Items(cmbIdleMode);
                Assert.Equal(new[]
                {
                    ("Off", (object)"Off"),
                    ("Fanatec logo", (object)"Logo"),
                    ("Fanatec logo (inverted)", (object)"LogoInverted"),
                }, idleItems);

                var timeoutItems = Items(cmbTimeout);
                Assert.Equal(new[]
                {
                    ("1 minute", (object)1),
                    ("5 minutes", (object)5),
                    ("15 minutes", (object)15),
                    ("1 hour", (object)60),
                    ("Never", (object)0),
                }, timeoutItems);

                // Timeout disabled while idle mode is Off; enabled when Logo or LogoInverted is chosen.
                Assert.False(panelTimeout.IsEnabled);

                int changed = 0;
                panel.SettingsChanged += () => changed++;

                cmbIdleMode.SelectedIndex = 2; // Fanatec logo (inverted)
                Assert.True(panelTimeout.IsEnabled);
                Assert.Equal("LogoInverted", settings.IdleDisplayMode);
                Assert.Equal(1, changed);

                cmbTimeout.SelectedIndex = 4; // Never (0)
                Assert.Equal(0, settings.IdleDisplayMinutes);
                Assert.Equal(2, changed);

                cmbIdleMode.SelectedIndex = 0; // Off
                Assert.False(panelTimeout.IsEnabled);
                Assert.Equal("Off", settings.IdleDisplayMode);
                Assert.Equal(3, changed);
            });
        }

        [Fact]
        public void BasicOledWheel_UnrecognizedStoredValues_AreShownAsDefaultsButNotRewritten()
        {
            OnStaThread(() =>
            {
                var panel = new ScreenSettingsPanel();
                var settings = new DisplaySettings
                {
                    DisplayMode = "UnknownMode",
                    IdleDisplayMode = "UnknownIdle",
                    IdleDisplayMinutes = 999,
                };

                panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                var cmbMode = Assert.IsType<ComboBox>(panel.FindName("cmbDisplayMode"));
                var cmbIdleMode = Assert.IsType<ComboBox>(panel.FindName("cmbIdleDisplayMode"));
                var cmbTimeout = Assert.IsType<ComboBox>(panel.FindName("cmbIdleDisplayMinutes"));

                // The lists show what the display does with these values...
                Assert.Equal(DisplaySettings.DefaultMode, ((ComboBoxItem)cmbMode.SelectedItem).Tag);
                Assert.Equal(DisplaySettings.DefaultIdleMode, ((ComboBoxItem)cmbIdleMode.SelectedItem).Tag);
                // ...and a limit set by hand stays selectable as it is.
                Assert.Equal(("999 minutes", (object)999), Items(cmbTimeout).Last());
                Assert.Equal(999, ((ComboBoxItem)cmbTimeout.SelectedItem).Tag);

                // Opening the page changes nothing that was stored.
                Assert.Equal("UnknownMode", settings.DisplayMode);
                Assert.Equal("UnknownIdle", settings.IdleDisplayMode);
                Assert.Equal(999, settings.IdleDisplayMinutes);
            });
        }

        [Fact]
        public void SegmentOrUnclassifiedOrItmWheel_HidesIdleSectionAndLogoChoices_AndKeepsAStoredLogo()
        {
            OnStaThread(() =>
            {
                // Basic wheel without OLED panel (segment or unclassified).
                var basicSettings = new DisplaySettings
                {
                    DisplayMode = DisplaySettings.ModeLogo,
                    IdleDisplayMode = DisplaySettings.IdleModeLogoInverted,
                };
                var basicPanel = new ScreenSettingsPanel();
                basicPanel.Bind(basicSettings, DisplayType.Basic, hasLogoScreens: false);

                var lblBasic = Assert.IsType<TextBlock>(basicPanel.FindName("lblDisplayMode"));
                var panelIdleBasic = Assert.IsType<StackPanel>(basicPanel.FindName("panelIdleDisplay"));
                var cmbBasic = Assert.IsType<ComboBox>(basicPanel.FindName("cmbDisplayMode"));

                Assert.Equal(Visibility.Collapsed, lblBasic.Visibility);
                Assert.Equal(Visibility.Collapsed, panelIdleBasic.Visibility);
                Assert.Equal(5, cmbBasic.Items.Count);
                // Shown as Gear, which is what the display falls back to, while the
                // stored choice survives for a wheel that can show it.
                Assert.Equal(DisplaySettings.DefaultMode, ((ComboBoxItem)cmbBasic.SelectedItem).Tag);
                Assert.Equal(DisplaySettings.ModeLogo, basicSettings.DisplayMode);
                Assert.Equal(DisplaySettings.IdleModeLogoInverted, basicSettings.IdleDisplayMode);

                // Changing another setting stores that choice and nothing else.
                cmbBasic.SelectedIndex = 2; // Speed
                Assert.Equal("Speed", basicSettings.DisplayMode);
                Assert.Equal(DisplaySettings.IdleModeLogoInverted, basicSettings.IdleDisplayMode);

                // ITM wheel never shows logo options even if hasLogoScreens were passed true.
                var itmSettings = new DisplaySettings { DisplayMode = DisplaySettings.ModeLogoInverted };
                var itmPanel = new ScreenSettingsPanel();
                itmPanel.Bind(itmSettings, DisplayType.Itm, hasLogoScreens: true);

                var lblItm = Assert.IsType<TextBlock>(itmPanel.FindName("lblDisplayMode"));
                var panelIdleItm = Assert.IsType<StackPanel>(itmPanel.FindName("panelIdleDisplay"));
                var cmbItm = Assert.IsType<ComboBox>(itmPanel.FindName("cmbDisplayMode"));

                Assert.Equal(Visibility.Collapsed, lblItm.Visibility);
                Assert.Equal(Visibility.Collapsed, panelIdleItm.Visibility);
                Assert.Equal(5, cmbItm.Items.Count);
                Assert.Equal(DisplaySettings.ModeLogoInverted, itmSettings.DisplayMode);
            });
        }
    }
}
