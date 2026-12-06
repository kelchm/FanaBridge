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

        // On a wheel with built-in screens the in-game list has both groups,
        // each under a heading that cannot be picked.
        private static readonly (string, object)[] ModesWithScreens =
            new[] { ("Telemetry", (object)null!) }
                .Concat(TelemetryModes)
                .Concat(new[] { ("Built-in screen", (object)null!) })
                .Concat(Screens)
                .ToArray();

        private static readonly (string, object)[] Limits =
        {
            ("for 1 minute", 1),
            ("for 5 minutes", 5),
            ("for 15 minutes", 15),
            ("for 1 hour", 60),
            ("until the next game", 0),
        };

        private sealed class Page
        {
            public readonly ScreenSettingsPanel Panel = new ScreenSettingsPanel();
            public int Changed;

            public Page() { Panel.SettingsChanged += () => Changed++; }

            public CheckBox InGame => Find<CheckBox>("chkDisplayInGame");
            public ComboBox Mode => Find<ComboBox>("cmbDisplayMode");
            public string InGameHelp => Find<TextBlock>("txtDisplayInGameHelp").Text;
            public CheckBox NoGame => Find<CheckBox>("chkIdleScreen");
            public ComboBox NoGameScreen => Find<ComboBox>("cmbIdleDisplayMode");
            public ComboBox Limit => Find<ComboBox>("cmbIdleDisplayMinutes");
            public string NoGameHelp => Find<TextBlock>("txtIdleHelp").Text;
            public bool NoGamePartShown => Find<StackPanel>("panelIdleDisplay").Visibility == Visibility.Visible;

            public static object Selected(ComboBox combo) => ((ComboBoxItem)combo.SelectedItem).Tag;

            public static void Pick(ComboBox combo, object tag) =>
                combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(i => Equals(i.Tag, tag));

            public bool Shown(string name) =>
                ((FrameworkElement)Panel.FindName(name)).Visibility == Visibility.Visible;
            public bool Enabled(string name) => ((FrameworkElement)Panel.FindName(name)).IsEnabled;
            public CheckBox Check(string name) => Find<CheckBox>(name);
            public string Text(string name) => Find<TextBlock>(name).Text;
            public ComboBox StartingPage => Find<ComboBox>("cmbDefaultPage");
            public CheckBox LegacyPage => Find<CheckBox>("chkLegacyPage");
            public ComboBox Basic => Find<ComboBox>("cmbBasicMode");

            public string Title(string section)
            {
                object found = Panel.FindName(section);
                return (string)found.GetType().GetProperty("Title")!.GetValue(found)!;
            }

            private T Find<T>(string name) => Assert.IsType<T>(Panel.FindName(name));
        }

        [Fact]
        public void Defaults_OnAnOledWheel_ShowBothParts_WithTheNoGameListsDisabled()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings();

                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                Assert.Equal("Use the display while a game is running", page.InGame.Content);
                Assert.True(page.InGame.IsChecked);
                Assert.Equal(ModesWithScreens, Items(page.Mode));
                Assert.Equal(
                    new[] { "Telemetry", "Built-in screen" },
                    page.Mode.Items.Cast<ComboBoxItem>().Where(i => !i.IsEnabled).Select(i => (string)i.Content));
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.True(page.Mode.IsEnabled);
                Assert.Equal("Shows the current gear.", page.InGameHelp);

                // Unticked, the lists underneath stay in place with their values.
                Assert.True(page.NoGamePartShown);
                Assert.False(page.NoGame.IsChecked);
                Assert.Equal(Screens, Items(page.NoGameScreen));
                Assert.Equal("Logo", Page.Selected(page.NoGameScreen));
                Assert.False(page.NoGameScreen.IsEnabled);
                Assert.Equal(Limits, Items(page.Limit));
                Assert.Equal(15, Page.Selected(page.Limit));
                Assert.False(page.Limit.IsEnabled);
                Assert.Equal("Blanks the display when a game ends.", page.NoGameHelp);

                Assert.Equal(0, page.Changed);
            });
        }

        [Fact]
        public void NoGamePart_IsSetOnItsOwn_AndRemembersItsScreen()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { DisplayMode = "Speed" };
                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                page.NoGame.IsChecked = true;
                Assert.Equal("Logo", settings.IdleDisplayMode);
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.True(page.Limit.IsEnabled);
                Assert.Equal(15, settings.IdleDisplayMinutes);
                Assert.Equal(
                    "Shows the Fanatec logo for the first 15 minutes without a game, then blanks the display.",
                    page.NoGameHelp);

                Page.Pick(page.NoGameScreen, "LogoInverted");
                Assert.Equal("LogoInverted", settings.IdleDisplayMode);

                Page.Pick(page.Limit, 0);
                Assert.Equal(0, settings.IdleDisplayMinutes);
                Assert.Equal("Shows the inverted Fanatec logo whenever no game is running.", page.NoGameHelp);

                page.NoGame.IsChecked = false;
                Assert.Equal("Blank", settings.IdleDisplayMode);
                Assert.Equal("Blanks the display when a game ends.", page.NoGameHelp);
                Assert.False(page.NoGameScreen.IsEnabled);
                Assert.False(page.Limit.IsEnabled);
                Assert.Equal("LogoInverted", Page.Selected(page.NoGameScreen));
                Assert.Equal(0, Page.Selected(page.Limit));
                Assert.Equal(0, settings.IdleDisplayMinutes);

                page.NoGame.IsChecked = true;
                Assert.Equal("LogoInverted", settings.IdleDisplayMode);

                // None of it touched the in-game choice.
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal("Speed", Page.Selected(page.Mode));
                Assert.Equal(5, page.Changed);
            });
        }

        [Fact]
        public void InGamePart_IsSetOnItsOwn_AndRemembersItsChoice()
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

                Page.Pick(page.Mode, "LogoInverted");
                Assert.Equal("LogoInverted", settings.DisplayMode);
                Assert.Equal("Shows the inverted Fanatec logo.", page.InGameHelp);

                page.InGame.IsChecked = false;
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Assert.Equal("FanaBridge writes nothing during a game, so other software can use the display.", page.InGameHelp);
                Assert.False(page.Mode.IsEnabled);
                Assert.Equal("LogoInverted", Page.Selected(page.Mode));

                page.InGame.IsChecked = true;
                Assert.Equal("LogoInverted", settings.DisplayMode);
                Assert.True(page.Mode.IsEnabled);

                Page.Pick(page.Mode, "GearAndSpeed");
                Assert.Equal("GearAndSpeed", settings.DisplayMode);
                Assert.Equal("Shows the speed, and the gear for a moment after each shift.", page.InGameHelp);

                // None of it touched the no-game choice.
                Assert.Equal("Logo", settings.IdleDisplayMode);
                Assert.True(page.NoGame.IsChecked);
                Assert.Equal("Logo", Page.Selected(page.NoGameScreen));
                Assert.Equal(5, settings.IdleDisplayMinutes);
                Assert.Equal(4, page.Changed);
            });
        }

        [Fact]
        public void StoredNone_OpensUnticked_AndTickingStoresTheShownMode()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings
                {
                    DisplayMode = DisplaySettings.ModeNone,
                    IdleDisplayMode = DisplaySettings.IdleModeLogo,
                };

                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                Assert.False(page.InGame.IsChecked);
                Assert.False(page.Mode.IsEnabled);
                Assert.Equal("Gear", Page.Selected(page.Mode));
                // Leaving the display alone in a game does not switch off the no-game screen.
                Assert.True(page.NoGame.IsChecked);
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Assert.Equal(0, page.Changed);

                page.NoGame.IsChecked = false;
                Assert.Equal("With both off, FanaBridge never writes to this display.", page.NoGameHelp);
                page.NoGame.IsChecked = true;

                page.InGame.IsChecked = true;
                Assert.Equal("Gear", settings.DisplayMode);
                Assert.Equal("Logo", settings.IdleDisplayMode);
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

                // The page shows what the display does with these values.
                Assert.True(page.InGame.IsChecked);
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.False(page.NoGame.IsChecked);

                // A limit set by hand stays selectable as it is.
                Assert.Equal(("for 999 minutes", (object)999), Items(page.Limit).Last());
                Assert.Equal(999, Page.Selected(page.Limit));

                // Opening the page changes nothing that was stored.
                Assert.Equal("UnknownMode", settings.DisplayMode);
                Assert.Equal("UnknownIdle", settings.IdleDisplayMode);
                Assert.Equal(999, settings.IdleDisplayMinutes);
                Assert.Equal(0, page.Changed);

                page.NoGame.IsChecked = true;
                Assert.Equal("Logo", settings.IdleDisplayMode);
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

        // LED display, hub, or a profile made with the wizard.
        [Fact]
        public void WheelWithoutBuiltInScreens_HasNoNoGamePart_AndKeepsAStoredScreen()
        {
            const DisplayType displayType = DisplayType.Basic;
            const bool hasLogoScreens = false;
            const string label = "Use the display while a game is running";
            const string helpWhenOff =
                "FanaBridge writes nothing during a game, so other software can use the display.";

            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings
                {
                    DisplayMode = DisplaySettings.ModeLogo,
                    IdleDisplayMode = DisplaySettings.IdleModeLogoInverted,
                };

                page.Panel.Bind(settings, displayType, hasLogoScreens: hasLogoScreens);

                Assert.Equal(label, page.InGame.Content);
                Assert.Equal("Shows the current gear.", page.InGameHelp);
                Assert.Equal(TelemetryModes, Items(page.Mode));
                Assert.False(page.NoGamePartShown);

                // Shown as Gear, which is what the display falls back to, while the
                // stored choice survives for a wheel that can show it.
                Assert.True(page.InGame.IsChecked);
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.Equal(DisplaySettings.ModeLogo, settings.DisplayMode);
                Assert.Equal(0, page.Changed);

                // A choice made here stores that choice and nothing else.
                Page.Pick(page.Mode, "Speed");
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal(DisplaySettings.IdleModeLogoInverted, settings.IdleDisplayMode);

                page.InGame.IsChecked = false;
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Assert.False(page.Mode.IsEnabled);
                Assert.Equal(helpWhenOff, page.InGameHelp);
                Assert.Equal(DisplaySettings.IdleModeLogoInverted, settings.IdleDisplayMode);
            });
        }

        private const string TotalsHint = " Turn a total off for games that don't report it.";

        private const string ItmModeHelp =
            "Shows live telemetry on the ITM pages. Change page with the wheel's display button or a SimHub control.";
        private const string RecoveryDoes =
            "Switches ITM back on if other software switches it off during a game, or in the first seconds after a wheel is attached or Fanatec's software starts";

        private static readonly (string, object)[] ItmModes = { ("ITM", "Itm"), ("Basic", "Basic") };

        [Fact]
        public void ItmParts_AreShownOnlyOnItmDevices()
        {
            OnStaThread(() =>
            {
                var basic = new Page();
                basic.Panel.Bind(new DisplaySettings(), DisplayType.Basic, hasLogoScreens: true);
                Assert.False(basic.Shown("sectionItmOptions"));
                Assert.False(basic.Shown("sectionBasic"));

                // An ITM device never gets the built-in screens.
                var itm = new Page();
                itm.Panel.Bind(new DisplaySettings(), DisplayType.Itm, hasLogoScreens: true);
                Assert.True(itm.Shown("sectionDisplayMode"));
                Assert.True(itm.Shown("sectionItmOptions"));
                Assert.True(itm.Shown("sectionBasic"));
                // Its no-game row offers the ITM page instead.
                Assert.True(itm.NoGamePartShown);
                Assert.Equal(new[] { ("ITM page", (object)"ItmPage") }, Items(itm.NoGameScreen));
            });
        }

        [Fact]
        public void ItmDefaults_AreTheItmMode_AndEachLineSaysWhatItsSettingDoes()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings();

                page.Panel.Bind(settings, DisplayType.Itm);

                Assert.Equal("Use the display while a game is running", page.InGame.Content);
                Assert.True(page.InGame.IsChecked);
                Assert.Equal(ItmModes, Items(page.Mode));
                Assert.Equal("Itm", Page.Selected(page.Mode));
                Assert.Equal(ItmModeHelp, page.InGameHelp);

                Assert.Equal("Show a screen when no game is running", page.NoGame.Content);
                Assert.False(page.NoGame.IsChecked);
                Assert.True(page.NoGame.IsEnabled);
                Assert.False(page.NoGameScreen.IsEnabled);
                Assert.False(page.Limit.IsEnabled);
                Assert.Equal(
                    "Switches ITM off and blanks the display when a game ends. "
                    + "ITM comes back on the Starting Page when a game starts.",
                    page.NoGameHelp);

                Assert.Equal("ITM", page.Title("sectionItmOptions"));
                Assert.True(page.Enabled("panelItmOptions"));
                string start = (string)((ComboBoxItem)page.StartingPage.SelectedItem).Content;
                Assert.Equal("Each game starts on the " + start + " page.", page.Text("txtDefaultPageHelp"));
                Assert.Equal("Reads Lap 5 / 34 and P3 / 20." + TotalsHint, page.Text("txtTotalsHelp"));
                Assert.False(page.Check("chkKeepOnDuringGame").IsChecked);
                Assert.Equal(RecoveryDoes + ". Most setups don't need this.", page.Text("txtKeepOnHelp"));

                // In use here because the Legacy page shows it.
                Assert.Equal("Basic", page.Title("sectionBasic"));
                Assert.True(page.Basic.IsEnabled);
                Assert.Equal(TelemetryModes, Items(page.Basic));
                Assert.Equal("Gear", Page.Selected(page.Basic));
                Assert.True(page.LegacyPage.IsChecked);
                Assert.True(page.LegacyPage.IsEnabled);
                Assert.Equal("The Legacy page, the last ITM page, shows this too.", page.Text("txtLegacyPageHelp"));

                Assert.Equal(0, page.Changed);
            });
        }

        [Fact]
        public void ItmLines_FollowTheSettingsAsTheyChange()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings();
                page.Panel.Bind(settings, DisplayType.Itm);

                page.Check("chkShowLapTotal").IsChecked = false;
                Assert.False(settings.ItmShowLapTotal);
                Assert.Equal("Reads Lap 5 and P3 / 20." + TotalsHint, page.Text("txtTotalsHelp"));

                page.Check("chkShowClassPosition").IsChecked = true;
                Assert.True(settings.ItmShowClassPosition);
                Assert.Equal(
                    "Reads Lap 5 and P3 / 20 (in class, in multi-class races)." + TotalsHint,
                    page.Text("txtTotalsHelp"));

                page.Check("chkShowPositionTotal").IsChecked = false;
                Assert.Equal(
                    "Reads Lap 5 and P3 (in class, in multi-class races)." + TotalsHint,
                    page.Text("txtTotalsHelp"));

                page.StartingPage.SelectedIndex = 2;
                var picked = (ComboBoxItem)page.StartingPage.SelectedItem;
                Assert.Equal((byte)picked.Tag, settings.ItmDefaultPage);
                Assert.Equal("Each game starts on the " + picked.Content + " page.", page.Text("txtDefaultPageHelp"));

                page.Check("chkKeepOnDuringGame").IsChecked = true;
                Assert.True(settings.ItmKeepOnDuringGame);
                Assert.Equal(RecoveryDoes + ", up to 3 times in 30 seconds.", page.Text("txtKeepOnHelp"));

                Assert.Equal(5, page.Changed);
            });
        }

        [Fact]
        public void LegacyPage_Unticked_StoresNoBasicDisplay_AndPutsBasicOutOfUse()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { DisplayMode = "Speed" };
                page.Panel.Bind(settings, DisplayType.Itm);

                page.LegacyPage.IsChecked = false;

                Assert.True(settings.ItmEnabled);
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Assert.Equal(
                    "FanaBridge writes nothing to the Legacy page, the last ITM page.",
                    page.Text("txtLegacyPageHelp"));
                Assert.Equal("Basic (not in use)", page.Title("sectionBasic"));
                Assert.False(page.Basic.IsEnabled);
                Assert.True(page.LegacyPage.IsEnabled);
                Assert.Equal("Speed", Page.Selected(page.Basic));

                page.LegacyPage.IsChecked = true;

                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal("Basic", page.Title("sectionBasic"));
                Assert.True(page.Basic.IsEnabled);
                Assert.Equal(2, page.Changed);
            });
        }

        [Fact]
        public void ItmModes_StoreWhatEachOneMeans_AndKeepTheOtherModesSettingsInPlace()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { IdleDisplayMode = DisplaySettings.IdleModeItmPage };
                page.Panel.Bind(settings, DisplayType.Itm);

                // Basic: ITM off, and the display shows what Basic is set to.
                Page.Pick(page.Mode, "Basic");

                Assert.False(settings.ItmEnabled);
                Assert.Equal("Gear", settings.DisplayMode);
                Assert.Equal("Switches ITM off and shows the current gear.", page.InGameHelp);
                Assert.Equal("ITM (not in use)", page.Title("sectionItmOptions"));
                Assert.False(page.Enabled("panelItmOptions"));
                Assert.False(page.Enabled("cmbDefaultPage"));
                Assert.False(page.Enabled("chkKeepOnDuringGame"));
                Assert.Equal("Basic", page.Title("sectionBasic"));
                Assert.True(page.Basic.IsEnabled);
                // The Legacy page is an ITM page: its box keeps its tick, and waits.
                Assert.False(page.LegacyPage.IsEnabled);
                Assert.True(page.LegacyPage.IsChecked);
                Assert.Equal("The Legacy page is the last ITM page.", page.Text("txtLegacyPageHelp"));
                Assert.False(page.NoGame.IsChecked);
                Assert.False(page.NoGame.IsEnabled);
                Assert.Equal("Blanks the display when a game ends.", page.NoGameHelp);

                Page.Pick(page.Basic, "Speed");

                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal("Switches ITM off and shows the current speed.", page.InGameHelp);

                // Unticked: ITM off and nothing drawn, with the list left as it was.
                page.InGame.IsChecked = false;

                Assert.False(settings.ItmEnabled);
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Assert.Equal(
                    "FanaBridge switches ITM off and writes nothing else to the display.", page.InGameHelp);
                Assert.Equal("FanaBridge writes nothing to the display.", page.NoGameHelp);
                Assert.False(page.Mode.IsEnabled);
                Assert.Equal("Basic", Page.Selected(page.Mode));
                Assert.Equal("ITM (not in use)", page.Title("sectionItmOptions"));
                Assert.Equal("Basic (not in use)", page.Title("sectionBasic"));
                Assert.False(page.Basic.IsEnabled);
                Assert.False(page.LegacyPage.IsEnabled);

                page.InGame.IsChecked = true;

                Assert.False(settings.ItmEnabled);
                Assert.Equal("Speed", settings.DisplayMode);

                // Back to ITM: on again, with the Legacy page still showing Basic.
                Page.Pick(page.Mode, "Itm");

                Assert.True(settings.ItmEnabled);
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal(ItmModeHelp, page.InGameHelp);
                Assert.Equal("ITM", page.Title("sectionItmOptions"));
                Assert.True(page.Enabled("panelItmOptions"));
                Assert.True(page.LegacyPage.IsEnabled);
                Assert.True(page.NoGame.IsChecked);
                Assert.True(page.NoGame.IsEnabled);

                // None of that touched the no-game choice.
                Assert.Equal("ItmPage", settings.IdleDisplayMode);
                Assert.Equal(5, page.Changed);
            });
        }

        [Fact]
        public void ItmNoGame_Unticked_SwitchesItmOffWithoutAGame_AndIsRememberedAcrossModes()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { IdleDisplayMode = DisplaySettings.IdleModeItmPage };
                page.Panel.Bind(settings, DisplayType.Itm);
                Assert.True(page.NoGame.IsChecked);
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.True(page.Limit.IsEnabled);
                Assert.Equal(
                    "Shows the ITM page, with its fields empty, for the first 15 minutes without a game, "
                    + "then switches ITM off and blanks the display. "
                    + "ITM comes back on the Starting Page when a game starts.",
                    page.NoGameHelp);

                page.NoGame.IsChecked = false;

                Assert.Equal("Blank", settings.IdleDisplayMode);
                Assert.Equal(
                    "Switches ITM off and blanks the display when a game ends. "
                    + "ITM comes back on the Starting Page when a game starts.",
                    page.NoGameHelp);
                Assert.Equal(1, page.Changed);

                Page.Pick(page.Mode, "Basic");
                Page.Pick(page.Mode, "Itm");

                Assert.False(page.NoGame.IsChecked);
                Assert.Equal("Blank", settings.IdleDisplayMode);

                page.NoGame.IsChecked = true;
                Assert.Equal("ItmPage", settings.IdleDisplayMode);

                // The time limit works as it does for a built-in screen.
                Page.Pick(page.Limit, 0);
                Assert.Equal(0, settings.IdleDisplayMinutes);
                Assert.Equal("Shows the ITM page, with its fields empty, whenever no game is running.", page.NoGameHelp);

                // Ticked comes back ticked, and the stored choice never moves meanwhile.
                Page.Pick(page.Mode, "Basic");
                Assert.False(page.NoGame.IsChecked);
                Assert.Equal("ItmPage", settings.IdleDisplayMode);
                Page.Pick(page.Mode, "Itm");
                Assert.True(page.NoGame.IsChecked);
                Assert.Equal("ItmPage", settings.IdleDisplayMode);
            });
        }

        [Theory]
        // ITM on, nothing on the Legacy page.
        [InlineData(true, "None", "ItmPage", true, "Itm", false, true)]
        // ITM off with a mode stored is the Basic mode.
        [InlineData(false, "Speed", "ItmPage", true, "Basic", true, false)]
        // ITM off and nothing drawn: unticked, with the list showing the default.
        [InlineData(false, "None", "ItmPage", false, "Itm", true, false)]
        // ITM switched off whenever no game is running.
        [InlineData(true, "Gear", "Blank", true, "Itm", true, false)]
        // A built-in screen saved for a display without one.
        [InlineData(true, "Gear", "Logo", true, "Itm", true, false)]
        public void ItmStoredSettings_OpenAsTheModeTheyMean_AndAreNotRewritten(
            bool itmEnabled, string displayMode, string idleMode,
            bool inGame, string mode, bool legacyPage, bool noGamePage)
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings
                {
                    ItmEnabled = itmEnabled,
                    DisplayMode = displayMode,
                    IdleDisplayMode = idleMode,
                };

                page.Panel.Bind(settings, DisplayType.Itm);

                Assert.Equal(inGame, page.InGame.IsChecked);
                Assert.Equal(inGame, page.Mode.IsEnabled);
                Assert.Equal(mode, Page.Selected(page.Mode));
                Assert.Equal(legacyPage, page.LegacyPage.IsChecked);
                Assert.Equal(noGamePage, page.NoGame.IsChecked);
                Assert.Equal(inGame && mode == "Itm", page.NoGame.IsEnabled);

                Assert.Equal(itmEnabled, settings.ItmEnabled);
                Assert.Equal(displayMode, settings.DisplayMode);
                Assert.Equal(idleMode, settings.IdleDisplayMode);
                Assert.Equal(0, page.Changed);
            });
        }
    }
}
