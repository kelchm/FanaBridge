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

        private static readonly (string, object)[] TelemetryModes =
        {
            ("Gear", "Gear"),
            ("Speed", "Speed"),
            ("Gear + Speed", "GearAndSpeed"),
            ("Gear + Upshift Brackets", "GearUpshiftBrackets"),
        };

        private static readonly (string, object)[] Screens =
        {
            ("Fanatec logo", "Logo"),
            ("Fanatec logo (inverted)", "LogoInverted"),
        };

        private sealed class Page
        {
            public readonly ScreenSettingsPanel Panel = new ScreenSettingsPanel();
            public int Changed;

            public Page() { Panel.SettingsChanged += () => Changed++; }

            public ComboBox Kind => Find<ComboBox>("cmbDisplayKind");
            public ComboBox Mode => Find<ComboBox>("cmbDisplayMode");
            public ComboBox NoGame => Find<ComboBox>("cmbIdleDisplayMode");
            public ComboBox Limit => Find<ComboBox>("cmbIdleDisplayMinutes");
            public bool ModeShown => Mode.Visibility == Visibility.Visible;
            public bool NoGameShown => Find<StackPanel>("panelIdleDisplay").Visibility == Visibility.Visible;
            public bool LimitShown => Find<StackPanel>("panelIdleTimeout").Visibility == Visibility.Visible;
            public string LimitLabel => Find<TextBlock>("lblIdleTimeout").Text;

            public static object Selected(ComboBox combo) => ((ComboBoxItem)combo.SelectedItem).Tag;

            private T Find<T>(string name) => Assert.IsType<T>(Panel.FindName(name));
        }

        [Fact]
        public void Telemetry_OnAnOledWheel_OffersTheNoGameChoice_AndTheLimitOnlyForAScreen()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings();

                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                Assert.Equal(new[]
                {
                    ("Disabled", (object)"Disabled"),
                    ("Telemetry", (object)"Telemetry"),
                    ("Built-in screen", (object)"Screen"),
                }, Items(page.Kind));
                Assert.Equal("Telemetry", Page.Selected(page.Kind));
                Assert.Equal(TelemetryModes, Items(page.Mode));
                Assert.Equal("Gear", Page.Selected(page.Mode));

                Assert.True(page.NoGameShown);
                Assert.Equal(new[] { ("Blank", (object)"Blank") }.Concat(Screens), Items(page.NoGame));
                Assert.Equal("Blank", Page.Selected(page.NoGame));
                Assert.False(page.LimitShown);

                page.NoGame.SelectedIndex = 2; // Fanatec logo (inverted)
                Assert.Equal("LogoInverted", settings.IdleDisplayMode);
                Assert.True(page.LimitShown);
                Assert.Equal("Blank after", page.LimitLabel);
                Assert.Equal(new[]
                {
                    ("1 minute", (object)1),
                    ("5 minutes", (object)5),
                    ("15 minutes", (object)15),
                    ("1 hour", (object)60),
                    ("Never", (object)0),
                }, Items(page.Limit));
                Assert.Equal(15, Page.Selected(page.Limit));

                page.Limit.SelectedIndex = 4; // Never
                Assert.Equal(0, settings.IdleDisplayMinutes);

                page.NoGame.SelectedIndex = 0; // Blank
                Assert.Equal("Blank", settings.IdleDisplayMode);
                Assert.False(page.LimitShown);

                Assert.Equal("Gear", settings.DisplayMode);
                Assert.Equal(3, page.Changed);
            });
        }

        [Fact]
        public void BuiltInScreen_ReplacesTheNoGameChoiceWithTheLimit_AndEachKindRemembersItsChoice()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { DisplayMode = "Speed" };
                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                page.Kind.SelectedIndex = 2; // Built-in screen
                Assert.Equal("Logo", settings.DisplayMode);
                Assert.Equal(Screens, Items(page.Mode));
                Assert.Equal("Logo", Page.Selected(page.Mode));
                Assert.False(page.NoGameShown);
                Assert.True(page.LimitShown);
                Assert.Equal("Without a game, blank after", page.LimitLabel);

                page.Mode.SelectedIndex = 1; // Fanatec logo (inverted)
                Assert.Equal("LogoInverted", settings.DisplayMode);

                page.Kind.SelectedIndex = 1; // Telemetry
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal("Speed", Page.Selected(page.Mode));
                Assert.True(page.NoGameShown);
                Assert.False(page.LimitShown);

                page.Kind.SelectedIndex = 2;
                Assert.Equal("LogoInverted", settings.DisplayMode);
                Assert.Equal(4, page.Changed);
            });
        }

        [Fact]
        public void Disabled_ShowsNothingElse()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings
                {
                    DisplayMode = "Gear",
                    IdleDisplayMode = DisplaySettings.IdleModeLogo,
                };
                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);
                Assert.True(page.LimitShown);

                page.Kind.SelectedIndex = 0; // Disabled
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Assert.False(page.ModeShown);
                Assert.False(page.NoGameShown);
                Assert.False(page.LimitShown);

                // The same page when it opens on a stored "None".
                var reopened = new Page();
                reopened.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);
                Assert.Equal("Disabled", Page.Selected(reopened.Kind));
                Assert.False(reopened.ModeShown);
                Assert.False(reopened.NoGameShown);
                Assert.False(reopened.LimitShown);
                Assert.Equal(0, reopened.Changed);
            });
        }

        [Fact]
        public void UnrecognizedStoredValues_AreShownAsDefaultsButNotRewritten()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings
                {
                    DisplayMode = "UnknownMode",
                    IdleDisplayMode = "UnknownIdle",
                    IdleDisplayMinutes = 999,
                };

                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                // The lists show what the display does with these values...
                Assert.Equal("Telemetry", Page.Selected(page.Kind));
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.Equal("Blank", Page.Selected(page.NoGame));
                // ...and a limit set by hand stays selectable as it is.
                Assert.Equal(("999 minutes", (object)999), Items(page.Limit).Last());
                Assert.Equal(999, Page.Selected(page.Limit));

                // Opening the page changes nothing that was stored.
                Assert.Equal("UnknownMode", settings.DisplayMode);
                Assert.Equal("UnknownIdle", settings.IdleDisplayMode);
                Assert.Equal(999, settings.IdleDisplayMinutes);
                Assert.Equal(0, page.Changed);
            });
        }

        [Theory]
        [InlineData(DisplayType.Basic, false)]   // LED display, hub, or a profile made with the wizard
        [InlineData(DisplayType.Itm, true)]      // an ITM wheel's legacy page never gets them
        public void WheelWithoutBuiltInScreens_OffersDisabledAndTelemetryOnly_AndKeepsAStoredScreen(
            DisplayType displayType, bool hasLogoScreens)
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings
                {
                    DisplayMode = DisplaySettings.ModeLogo,
                    IdleDisplayMode = DisplaySettings.IdleModeLogoInverted,
                };

                page.Panel.Bind(settings, displayType, hasLogoScreens: hasLogoScreens);

                Assert.Equal(new[]
                {
                    ("Disabled", (object)"Disabled"),
                    ("Telemetry", (object)"Telemetry"),
                }, Items(page.Kind));
                Assert.Equal(TelemetryModes, Items(page.Mode));
                Assert.False(page.NoGameShown);
                Assert.False(page.LimitShown);

                // Shown as Gear, which is what the display falls back to, while the
                // stored choice survives for a wheel that can show it.
                Assert.Equal("Telemetry", Page.Selected(page.Kind));
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.Equal(DisplaySettings.ModeLogo, settings.DisplayMode);
                Assert.Equal(0, page.Changed);

                // A choice made here stores that choice and nothing else.
                page.Mode.SelectedIndex = 1; // Speed
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal(DisplaySettings.IdleModeLogoInverted, settings.IdleDisplayMode);
                Assert.False(page.NoGameShown);
                Assert.False(page.LimitShown);
            });
        }
    }
}
