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
            combo.Items.OfType<ComboBoxItem>()
                .Select(i => ((string)i.Content, i.Tag))
                .ToList();

        private static readonly (string, object)[] TelemetryModes =
        {
            ("Gear", "Gear"),
            ("Speed", "Speed"),
            ("Gear + Speed", "GearAndSpeed"),
            ("Gear + Upshift Brackets", "GearUpshiftBrackets"),
        };

        private static readonly (string, object) Nothing = ("Nothing (leave it to other software)", "None");

        private static readonly (string, object)[] TelemetryModesInGame = TelemetryModes.Append(Nothing).ToArray();

        private static readonly (string, object)[] NoGameOnOled =
        {
            ("Turn the display off", "Blank"),
            ("Show the Fanatec logo", "Logo"),
            ("Show the inverted Fanatec logo", "LogoInverted"),
        };

        private static readonly (string, object)[] NoGameOnItm =
        {
            ("Turn the display off", "Blank"),
            ("Keep the ITM page up", "ItmPage"),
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
                .Append(Nothing)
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

            public ComboBox Mode => Find<ComboBox>("cmbDisplayMode");
            public string InGameHelp => Find<TextBlock>("txtDisplayInGameHelp").Text;
            public ComboBox NoGameScreen => Find<ComboBox>("cmbIdleDisplayMode");
            public ComboBox Limit => Find<ComboBox>("cmbIdleDisplayMinutes");
            public string NoGameHelp => Find<TextBlock>("txtIdleHelp").Text;
            public bool NoGameListShown => NoGameScreen.Visibility == Visibility.Visible;
            public bool LimitShown => Limit.Visibility == Visibility.Visible;

            public static object Selected(ComboBox combo) => ((ComboBoxItem)combo.SelectedItem).Tag;

            public static void Pick(ComboBox combo, object tag) =>
                combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().Single(i => Equals(i.Tag, tag));

            public bool Shown(string name) =>
                ((FrameworkElement)Panel.FindName(name)).Visibility == Visibility.Visible;
            public bool Enabled(string name) => ((FrameworkElement)Panel.FindName(name)).IsEnabled;
            public CheckBox Check(string name) => Find<CheckBox>(name);
            public string Text(string name) => Find<TextBlock>(name).Text;
            public ComboBox StartingPage => Find<ComboBox>("cmbDefaultPage");
            public string BasicHelp => Find<TextBlock>("txtLegacyPageHelp").Text;
            public bool Pickable(ComboBox combo, string tag) =>
                combo.Items.OfType<ComboBoxItem>().Single(i => Equals(i.Tag, tag)).IsEnabled;
            public ComboBox Basic => Find<ComboBox>("cmbBasicMode");

            public string Title(string section)
            {
                object found = Panel.FindName(section);
                return (string)found.GetType().GetProperty("Title")!.GetValue(found)!;
            }

            private T Find<T>(string name) => Assert.IsType<T>(Panel.FindName(name));
        }

        [Fact]
        public void Defaults_OnAnOledWheel_ShowBothRows_WithTheDisplayOffWithoutAGame()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings();

                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                Assert.Equal(ModesWithScreens, Items(page.Mode));
                Assert.Equal(
                    new[] { "Telemetry", "Built-in screen" },
                    page.Mode.Items.OfType<ComboBoxItem>().Where(i => !i.IsEnabled).Select(i => (string)i.Content));
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.Equal("Shows the current gear.", page.InGameHelp);

                // The time limit waits, with its value, until a screen is picked.
                Assert.True(page.NoGameListShown);
                Assert.Equal(NoGameOnOled, Items(page.NoGameScreen));
                Assert.Equal("Blank", Page.Selected(page.NoGameScreen));
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.False(page.LimitShown);
                Assert.Equal(Limits, Items(page.Limit));
                Assert.Equal(15, Page.Selected(page.Limit));
                Assert.Equal("Turns the display off when a game ends.", page.NoGameHelp);

                Assert.Equal(0, page.Changed);
            });
        }

        [Fact]
        public void NoGameRow_IsSetOnItsOwn_AndKeepsItsTimeLimit()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { DisplayMode = "Speed" };
                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                Page.Pick(page.NoGameScreen, "Logo");
                Assert.Equal("Logo", settings.IdleDisplayMode);
                Assert.True(page.LimitShown);
                Assert.Equal(15, settings.IdleDisplayMinutes);
                Assert.Equal(
                    "Shows the Fanatec logo for the first 15 minutes without a game, then turns the display off.",
                    page.NoGameHelp);

                Page.Pick(page.NoGameScreen, "LogoInverted");
                Assert.Equal("LogoInverted", settings.IdleDisplayMode);

                Page.Pick(page.Limit, 0);
                Assert.Equal(0, settings.IdleDisplayMinutes);
                Assert.Equal("Shows the inverted Fanatec logo whenever no game is running.", page.NoGameHelp);

                Page.Pick(page.NoGameScreen, "Blank");
                Assert.Equal("Blank", settings.IdleDisplayMode);
                Assert.Equal("Turns the display off when a game ends.", page.NoGameHelp);
                Assert.False(page.LimitShown);
                Assert.Equal(0, Page.Selected(page.Limit));
                Assert.Equal(0, settings.IdleDisplayMinutes);

                // None of it touched the in-game choice.
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal("Speed", Page.Selected(page.Mode));
                Assert.Equal(4, page.Changed);
            });
        }

        [Fact]
        public void InGameRow_IsSetOnItsOwn()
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

                Page.Pick(page.Mode, "None");
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Assert.Equal("FanaBridge writes nothing during a game, so other software can use the display.", page.InGameHelp);

                Page.Pick(page.Mode, "GearAndSpeed");
                Assert.Equal("GearAndSpeed", settings.DisplayMode);
                Assert.Equal("Shows the speed, and the gear for a moment after each shift.", page.InGameHelp);

                // None of it touched the no-game choice.
                Assert.Equal("Logo", settings.IdleDisplayMode);
                Assert.Equal("Logo", Page.Selected(page.NoGameScreen));
                Assert.Equal(5, settings.IdleDisplayMinutes);
                Assert.Equal(3, page.Changed);
            });
        }

        [Fact]
        public void StoredNone_OpensAsNothing_AndLeavesTheNoGameScreenAlone()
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

                Assert.Equal("None", Page.Selected(page.Mode));
                // Leaving the display alone in a game does not switch off the no-game screen.
                Assert.Equal("Logo", Page.Selected(page.NoGameScreen));
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Assert.Equal(0, page.Changed);

                Page.Pick(page.NoGameScreen, "Blank");
                Assert.Equal("With both off, FanaBridge never writes to this display.", page.NoGameHelp);
                Page.Pick(page.NoGameScreen, "Logo");

                Page.Pick(page.Mode, "Gear");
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
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.Equal("Blank", Page.Selected(page.NoGameScreen));

                // A limit set by hand stays selectable as it is.
                Assert.Equal(("for 999 minutes", (object)999), Items(page.Limit).Last());
                Assert.Equal(999, Page.Selected(page.Limit));

                // Opening the page changes nothing that was stored.
                Assert.Equal("UnknownMode", settings.DisplayMode);
                Assert.Equal("UnknownIdle", settings.IdleDisplayMode);
                Assert.Equal(999, settings.IdleDisplayMinutes);
                Assert.Equal(0, page.Changed);

                Page.Pick(page.NoGameScreen, "Logo");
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
        public void WheelWithoutBuiltInScreens_HasNothingToPickWithoutAGame_AndKeepsAStoredScreen()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings
                {
                    DisplayMode = DisplaySettings.ModeLogo,
                    IdleDisplayMode = DisplaySettings.IdleModeLogoInverted,
                };

                page.Panel.Bind(settings, DisplayType.Basic, hasLogoScreens: false);

                Assert.Equal("Shows the current gear.", page.InGameHelp);
                Assert.Equal(TelemetryModesInGame, Items(page.Mode));
                Assert.False(page.NoGameListShown);
                Assert.False(page.LimitShown);
                Assert.Equal("Turns the display off when a game ends.", page.NoGameHelp);

                // Shown as Gear, which is what the display falls back to, while the
                // stored choice survives for a wheel that can show it.
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.Equal(DisplaySettings.ModeLogo, settings.DisplayMode);
                Assert.Equal(0, page.Changed);

                // A choice made here stores that choice and nothing else.
                Page.Pick(page.Mode, "Speed");
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal(DisplaySettings.IdleModeLogoInverted, settings.IdleDisplayMode);

                Page.Pick(page.Mode, "None");
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Assert.Equal(
                    "FanaBridge writes nothing during a game, so other software can use the display.", page.InGameHelp);
                Assert.Equal("With both off, FanaBridge never writes to this display.", page.NoGameHelp);
                Assert.Equal(DisplaySettings.IdleModeLogoInverted, settings.IdleDisplayMode);
            });
        }

        private const string TotalsHint = " Turn a total off for games that don't report it.";

        private const string ItmModeHelp =
            "Shows live telemetry on the ITM pages. Change page with the wheel's display button or a SimHub control.";
        private const string RecoveryDoes =
            "Switches ITM back on if other software switches it off during a game, or in the first seconds after a wheel is attached or Fanatec's software starts";

        private static readonly (string, object)[] ItmModes = { ("ITM", "Itm"), ("Basic (Legacy)", "Basic"), Nothing };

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
                Assert.True(itm.NoGameListShown);
                Assert.Equal(NoGameOnItm, Items(itm.NoGameScreen));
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

                Assert.Equal(ItmModes, Items(page.Mode));
                Assert.Equal("Itm", Page.Selected(page.Mode));
                Assert.Equal(ItmModeHelp, page.InGameHelp);

                Assert.Equal("Blank", Page.Selected(page.NoGameScreen));
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.False(page.LimitShown);
                Assert.Equal(
                    "Turns the display off when a game ends. "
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
                Assert.Equal("Basic (Legacy)", page.Title("sectionBasic"));
                Assert.True(page.Basic.IsEnabled);
                Assert.Equal(TelemetryModes.Append(("Nothing", (object)"None")), Items(page.Basic));
                Assert.Equal("Gear", Page.Selected(page.Basic));
                Assert.True(page.Pickable(page.Basic, "None"));
                Assert.Equal("The Legacy page, the last ITM page, shows this.", page.BasicHelp);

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
        public void LegacyPage_Nothing_StoresNoBasicDisplay_AndPutsBasicOutOfUse()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { DisplayMode = "Speed" };
                page.Panel.Bind(settings, DisplayType.Itm);

                Page.Pick(page.Basic, "None");

                Assert.True(settings.ItmEnabled);
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Assert.Equal("FanaBridge writes nothing to the Legacy page, the last ITM page.", page.BasicHelp);
                Assert.Equal("Basic (Legacy, not in use)", page.Title("sectionBasic"));
                Assert.True(page.Basic.IsEnabled);

                // Back on, with what it showed before.
                Page.Pick(page.Basic, "Speed");

                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal("Basic (Legacy)", page.Title("sectionBasic"));
                Assert.Equal("The Legacy page, the last ITM page, shows this.", page.BasicHelp);
                Assert.Equal(2, page.Changed);
            });
        }

        [Fact]
        public void LegacyPage_Nothing_IsRememberedAcrossModes_AndCantBePickedInTheBasicMode()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { DisplayMode = "Speed" };
                page.Panel.Bind(settings, DisplayType.Itm);
                Page.Pick(page.Basic, "None");

                // In the Basic mode the list says what the display shows; nothing is the
                // in-game "Nothing".
                Page.Pick(page.Mode, "Basic");
                Assert.Equal("Speed", Page.Selected(page.Basic));
                Assert.False(page.Pickable(page.Basic, "None"));
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal("Shown with ITM off.", page.BasicHelp);

                Page.Pick(page.Mode, "Itm");
                Assert.Equal("None", Page.Selected(page.Basic));
                Assert.True(page.Pickable(page.Basic, "None"));
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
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
                Assert.Equal("Basic (Legacy)", page.Title("sectionBasic"));
                Assert.True(page.Basic.IsEnabled);
                // Nothing would be the in-game "Nothing" here.
                Assert.False(page.Pickable(page.Basic, "None"));
                Assert.Equal("Shown with ITM off.", page.BasicHelp);
                // Without ITM there is no page to keep up: the list says so, and waits.
                Assert.Equal("Blank", Page.Selected(page.NoGameScreen));
                Assert.False(page.NoGameScreen.IsEnabled);
                Assert.False(page.LimitShown);
                Assert.Equal("Turns the display off when a game ends.", page.NoGameHelp);

                Page.Pick(page.Basic, "Speed");

                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal("Switches ITM off and shows the current speed.", page.InGameHelp);

                // Nothing: ITM off and nothing drawn.
                Page.Pick(page.Mode, "None");

                Assert.False(settings.ItmEnabled);
                Assert.Equal(DisplaySettings.ModeNone, settings.DisplayMode);
                Assert.Equal(
                    "FanaBridge switches ITM off and leaves the display alone, so other software can use it.",
                    page.InGameHelp);
                Assert.Equal("FanaBridge writes nothing to the display.", page.NoGameHelp);
                Assert.Equal("ITM (not in use)", page.Title("sectionItmOptions"));
                Assert.Equal("Basic (Legacy, not in use)", page.Title("sectionBasic"));
                Assert.False(page.Basic.IsEnabled);
                Assert.Equal("Not used while FanaBridge leaves the display alone.", page.BasicHelp);
                Assert.False(page.NoGameScreen.IsEnabled);

                Page.Pick(page.Mode, "Basic");

                Assert.False(settings.ItmEnabled);
                Assert.Equal("Speed", settings.DisplayMode);

                // Back to ITM: on again, with the Legacy page still showing Basic.
                Page.Pick(page.Mode, "Itm");

                Assert.True(settings.ItmEnabled);
                Assert.Equal("Speed", settings.DisplayMode);
                Assert.Equal(ItmModeHelp, page.InGameHelp);
                Assert.Equal("ITM", page.Title("sectionItmOptions"));
                Assert.True(page.Enabled("panelItmOptions"));
                Assert.True(page.Pickable(page.Basic, "None"));
                Assert.Equal("ItmPage", Page.Selected(page.NoGameScreen));
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.True(page.LimitShown);

                // None of that touched the no-game choice.
                Assert.Equal("ItmPage", settings.IdleDisplayMode);
                Assert.Equal(5, page.Changed);
            });
        }

        [Fact]
        public void ItmNoGame_KeepsThePageUpForItsTimeLimit_AndIsRememberedAcrossModes()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { IdleDisplayMode = DisplaySettings.IdleModeItmPage };
                page.Panel.Bind(settings, DisplayType.Itm);
                Assert.Equal("ItmPage", Page.Selected(page.NoGameScreen));
                Assert.True(page.LimitShown);
                Assert.Equal(
                    "Shows the ITM page, with its fields empty, for the first 15 minutes without a game, "
                    + "then turns the display off. "
                    + "ITM comes back on the Starting Page when a game starts.",
                    page.NoGameHelp);

                Page.Pick(page.Limit, 0);
                Assert.Equal(0, settings.IdleDisplayMinutes);
                Assert.Equal("Shows the ITM page, with its fields empty, whenever no game is running.", page.NoGameHelp);

                Page.Pick(page.NoGameScreen, "Blank");
                Assert.Equal("Blank", settings.IdleDisplayMode);
                Assert.False(page.LimitShown);
                Assert.Equal(
                    "Turns the display off when a game ends. "
                    + "ITM comes back on the Starting Page when a game starts.",
                    page.NoGameHelp);
                Assert.Equal(2, page.Changed);

                Page.Pick(page.NoGameScreen, "ItmPage");

                // The choice comes back with the ITM mode, and is never rewritten meanwhile.
                Page.Pick(page.Mode, "Basic");
                Assert.Equal("Blank", Page.Selected(page.NoGameScreen));
                Assert.Equal("ItmPage", settings.IdleDisplayMode);
                Page.Pick(page.Mode, "Itm");
                Assert.Equal("ItmPage", Page.Selected(page.NoGameScreen));
                Assert.Equal("ItmPage", settings.IdleDisplayMode);
                Assert.Equal(0, settings.IdleDisplayMinutes);
            });
        }

        [Theory]
        // ITM on, nothing on the Legacy page.
        [InlineData(true, "None", "ItmPage", "Itm", "None", "ItmPage")]
        // ITM off with a mode stored is the Basic mode.
        [InlineData(false, "Speed", "ItmPage", "Basic", "Speed", "Blank")]
        // ITM off and nothing drawn.
        [InlineData(false, "None", "ItmPage", "None", "Gear", "Blank")]
        // ITM switched off whenever no game is running.
        [InlineData(true, "Gear", "Blank", "Itm", "Gear", "Blank")]
        // A built-in screen saved for a display without one.
        [InlineData(true, "Gear", "Logo", "Itm", "Gear", "Blank")]
        public void ItmStoredSettings_OpenAsTheModeTheyMean_AndAreNotRewritten(
            bool itmEnabled, string displayMode, string idleMode,
            string mode, string legacyShown, string noGameShown)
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

                Assert.Equal(mode, Page.Selected(page.Mode));
                Assert.Equal(legacyShown, Page.Selected(page.Basic));
                Assert.Equal(noGameShown, Page.Selected(page.NoGameScreen));
                Assert.Equal(mode == "Itm", page.NoGameScreen.IsEnabled);

                Assert.Equal(itmEnabled, settings.ItmEnabled);
                Assert.Equal(displayMode, settings.DisplayMode);
                Assert.Equal(idleMode, settings.IdleDisplayMode);
                Assert.Equal(0, page.Changed);
            });
        }
    }
}
