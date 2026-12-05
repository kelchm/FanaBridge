using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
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

        private static readonly (string, object)[] Limits =
        {
            ("Blank after 1 minute", 1),
            ("Blank after 5 minutes", 5),
            ("Blank after 15 minutes", 15),
            ("Blank after 1 hour", 60),
            ("Don't blank", 0),
        };

        private sealed class Page
        {
            public readonly ScreenSettingsPanel Panel = new ScreenSettingsPanel();
            public int Changed;

            public Page() { Panel.SettingsChanged += () => Changed++; }

            public ComboBox Kind => Find<ComboBox>("cmbDisplayKind");
            public ComboBox Mode => Find<ComboBox>("cmbDisplayMode");
            public ComboBox NoGameKind => Find<ComboBox>("cmbIdleKind");
            public ComboBox NoGameScreen => Find<ComboBox>("cmbIdleDisplayMode");
            public ComboBox Limit => Find<ComboBox>("cmbIdleDisplayMinutes");
            public bool NoGameRowShown => Find<StackPanel>("panelIdleDisplay").Visibility == Visibility.Visible;
            public bool ExplainerShown => Find<Border>("borderDisplayExplainer").Visibility == Visibility.Visible;
            public string Explainer => Find<Run>("runDisplayExplainer").Text;

            public static object Selected(ComboBox combo) => ((ComboBoxItem)combo.SelectedItem).Tag;

            /// <summary>A list that does not apply: in place, disabled, showing a dash.</summary>
            public static void AssertNotApplicable(ComboBox combo)
            {
                Assert.Equal(Visibility.Visible, combo.Visibility);
                Assert.False(combo.IsEnabled);
                Assert.Equal(("\u2014", (object)null!), Assert.Single(Items(combo)));
                Assert.Equal(0, combo.SelectedIndex);
            }

            private T Find<T>(string name) => Assert.IsType<T>(Panel.FindName(name));
        }

        [Fact]
        public void Defaults_OnAnOledWheel_ShowEveryListWithTheOnesThatDoNotApplyDisabled()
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
                Assert.True(page.Mode.IsEnabled);

                Assert.True(page.NoGameRowShown);
                Assert.Equal(new[]
                {
                    ("Blank", (object)"Blank"),
                    ("Built-in screen", (object)"Screen"),
                }, Items(page.NoGameKind));
                Assert.Equal("Blank", Page.Selected(page.NoGameKind));
                Page.AssertNotApplicable(page.NoGameScreen);
                Page.AssertNotApplicable(page.Limit);

                Assert.True(page.ExplainerShown);
                Assert.Equal(
                    "Shows the gear while a game is running. When the game ends the display is blanked.",
                    page.Explainer);
                Assert.Equal(0, page.Changed);
            });
        }

        [Fact]
        public void NoGameRow_IsSetOnItsOwn_AndRemembersItsScreen()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { DisplayMode = "Speed" };
                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                page.NoGameKind.SelectedIndex = 1; // Built-in screen
                Assert.Equal("Logo", settings.IdleDisplayMode);
                Assert.Equal(Screens, Items(page.NoGameScreen));
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.Equal(Limits, Items(page.Limit));
                Assert.True(page.Limit.IsEnabled);
                Assert.Equal(15, Page.Selected(page.Limit));
                Assert.Equal(
                    "Shows the speed while a game is running. When no game is running it shows the "
                    + "Fanatec logo. After 15 minutes without a game the display is blanked.",
                    page.Explainer);

                page.NoGameScreen.SelectedIndex = 1; // Fanatec logo (inverted)
                Assert.Equal("LogoInverted", settings.IdleDisplayMode);

                page.Limit.SelectedIndex = 4; // Don't blank
                Assert.Equal(0, settings.IdleDisplayMinutes);
                Assert.Equal(
                    "Shows the speed while a game is running. When no game is running it shows the "
                    + "inverted Fanatec logo. It stays up until the next game.",
                    page.Explainer);

                page.NoGameKind.SelectedIndex = 0; // Blank
                Assert.Equal("Blank", settings.IdleDisplayMode);
                Page.AssertNotApplicable(page.NoGameScreen);
                Page.AssertNotApplicable(page.Limit);
                Assert.Equal(0, settings.IdleDisplayMinutes);

                page.NoGameKind.SelectedIndex = 1;
                Assert.Equal("LogoInverted", settings.IdleDisplayMode);
                Assert.Equal(0, Page.Selected(page.Limit));

                // None of it touched the in-game choice.
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal("Speed", Page.Selected(page.Mode));
                Assert.Equal(5, page.Changed);
            });
        }

        [Fact]
        public void InGameRow_IsSetOnItsOwn_AndEachKindRemembersItsChoice()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings
                {
                    DisplayMode = "Speed",
                    IdleDisplayMode = DisplaySettings.IdleModeLogo,
                    IdleDisplayMinutes = 5,
                };
                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                page.Kind.SelectedIndex = 2; // Built-in screen
                Assert.Equal("Logo", settings.DisplayMode);
                Assert.Equal(Screens, Items(page.Mode));
                Assert.Equal("Logo", Page.Selected(page.Mode));
                Assert.Equal(
                    "Shows the Fanatec logo whether or not a game is running. "
                    + "After 5 minutes without a game the display is blanked.",
                    page.Explainer);

                page.Mode.SelectedIndex = 1; // Fanatec logo (inverted)
                Assert.Equal("LogoInverted", settings.DisplayMode);
                Assert.Equal(
                    "Shows the inverted Fanatec logo while a game is running. When no game is running it "
                    + "shows the Fanatec logo. After 5 minutes without a game the display is blanked.",
                    page.Explainer);

                page.Kind.SelectedIndex = 1; // Telemetry
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal("Speed", Page.Selected(page.Mode));

                page.Kind.SelectedIndex = 2;
                Assert.Equal("LogoInverted", settings.DisplayMode);

                // None of it touched the no-game choice.
                Assert.Equal("Logo", settings.IdleDisplayMode);
                Assert.Equal("Screen", Page.Selected(page.NoGameKind));
                Assert.Equal("Logo", Page.Selected(page.NoGameScreen));
                Assert.Equal(5, settings.IdleDisplayMinutes);
                Assert.Equal(4, page.Changed);
            });
        }

        [Fact]
        public void SameScreenInBothRows_WithNoLimit_IsExplainedAsAllTheTime()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings
                {
                    DisplayMode = DisplaySettings.ModeLogoInverted,
                    IdleDisplayMode = DisplaySettings.IdleModeLogoInverted,
                    IdleDisplayMinutes = 0,
                };

                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                Assert.Equal("Shows the inverted Fanatec logo all the time.", page.Explainer);
            });
        }

        [Fact]
        public void Disabled_KeepsItsListInPlace_AndLeavesTheNoGameRowAlone()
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

                page.Kind.SelectedIndex = 0; // Disabled
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Page.AssertNotApplicable(page.Mode);
                Assert.Equal("Logo", settings.IdleDisplayMode);
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.True(page.Limit.IsEnabled);
                Assert.Equal(
                    "FanaBridge leaves this display alone while a game is running, so other software "
                    + "can use it. When no game is running it shows the Fanatec logo. "
                    + "After 15 minutes without a game the display is blanked.",
                    page.Explainer);

                page.NoGameKind.SelectedIndex = 0; // Blank
                Assert.Equal(
                    "FanaBridge never writes to this display, so other software can use it.",
                    page.Explainer);

                // The same page when it opens on what was stored.
                var reopened = new Page();
                reopened.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);
                Assert.Equal("Disabled", Page.Selected(reopened.Kind));
                Page.AssertNotApplicable(reopened.Mode);
                Assert.Equal("Blank", Page.Selected(reopened.NoGameKind));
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

                // The lists show what the display does with these values.
                Assert.Equal("Telemetry", Page.Selected(page.Kind));
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.Equal("Blank", Page.Selected(page.NoGameKind));

                // Opening the page changes nothing that was stored.
                Assert.Equal("UnknownMode", settings.DisplayMode);
                Assert.Equal("UnknownIdle", settings.IdleDisplayMode);
                Assert.Equal(999, settings.IdleDisplayMinutes);
                Assert.Equal(0, page.Changed);

                // A limit set by hand stays selectable as it is once a screen is chosen.
                page.NoGameKind.SelectedIndex = 1;
                Assert.Equal(("Blank after 999 minutes", (object)999), Items(page.Limit).Last());
                Assert.Equal(999, Page.Selected(page.Limit));
                Assert.Equal(999, settings.IdleDisplayMinutes);
            });
        }

        [Fact]
        public void NegativeStoredLimit_IsShownAsNoLimit_AndNotRewritten()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings
                {
                    IdleDisplayMode = DisplaySettings.IdleModeLogo,
                    IdleDisplayMinutes = -5,
                };

                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                Assert.Equal(Limits, Items(page.Limit));
                Assert.Equal(0, Page.Selected(page.Limit));
                Assert.Equal(-5, settings.IdleDisplayMinutes);
                Assert.Equal(0, page.Changed);
            });
        }

        [Theory]
        [InlineData(DisplayType.Basic, false)]   // LED display, hub, or a profile made with the wizard
        [InlineData(DisplayType.Itm, true)]      // an ITM wheel's legacy page never gets them
        public void WheelWithoutBuiltInScreens_HasNoNoGameRow_AndKeepsAStoredScreen(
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
                Assert.False(page.NoGameRowShown);

                // Shown as Gear, which is what the display falls back to, while the
                // stored choice survives for a wheel that can show it.
                Assert.Equal("Telemetry", Page.Selected(page.Kind));
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.Equal(DisplaySettings.ModeLogo, settings.DisplayMode);
                Assert.Equal(0, page.Changed);

                // The explainer speaks for the missing row, except on an ITM wheel,
                // whose banner already covers the legacy page.
                Assert.Equal(displayType != DisplayType.Itm, page.ExplainerShown);
                Assert.Equal(
                    "Shows the gear while a game is running. When the game ends the display is blanked.",
                    page.Explainer);

                // A choice made here stores that choice and nothing else.
                page.Mode.SelectedIndex = 1; // Speed
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal(DisplaySettings.IdleModeLogoInverted, settings.IdleDisplayMode);

                page.Kind.SelectedIndex = 0; // Disabled
                Page.AssertNotApplicable(page.Mode);
                Assert.Equal(
                    "FanaBridge never writes to this display, so other software can use it.",
                    page.Explainer);
            });
        }
    }
}
