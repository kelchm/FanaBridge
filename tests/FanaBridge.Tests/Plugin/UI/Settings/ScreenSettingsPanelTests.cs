using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Display;
using FanaBridge.Settings;
using FanaBridge.Tests.TestDoubles;
using FanaBridge.UI.Settings;
using Newtonsoft.Json.Linq;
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
                finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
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
            ("Blank the display", "Blank"),
            ("Show the Fanatec logo", "Logo"),
            ("Show the inverted Fanatec logo", "LogoInverted"),
        };

        private static readonly (string, object)[] NoGameOnItm =
        {
            ("Blank the display", "Blank"),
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

        // Runs what the page has queued for itself, as the UI thread would.
        private static void PumpDispatcher()
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        private static FanatecDeviceSettings NewOwner(FakeLedModuleHost? host = null)
        {
            var profile = WheelProfileStore.FindByWheelType("PSWBMW");
            Assert.NotNull(profile);
            return new FanatecDeviceSettings(
                new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) },
                host ?? new FakeLedModuleHost());
        }

        // A page on a device's real settings owner, which is the only place
        // the page keeps what it is set to.
        private sealed class Page
        {
            public readonly ScreenSettingsPanel Panel = new ScreenSettingsPanel();
            public readonly FanatecDeviceSettings Owner;

            /// <summary>How often the stored settings have changed since the page was bound.</summary>
            public int Changed;

            public Page(FakeLedModuleHost? host = null) { Owner = NewOwner(host); }

            /// <summary>The display settings as the owner now holds them.</summary>
            public DisplaySettings Stored => Owner.Current.Display;

            /// <summary>Stores <paramref name="stored"/>, then opens the page on the owner.</summary>
            public void Bind(DisplaySettings stored, DisplayType displayType = DisplayType.Basic,
                bool hasLogoScreens = false, byte itmDeviceId = FanaBridge.Core.Display.Protocol.ItmEncoder.DefaultDeviceId)
            {
                Owner.UpdateDisplay(_ => stored);
                Bind(displayType, hasLogoScreens, itmDeviceId);
            }

            /// <summary>Opens the page on what the owner already holds.</summary>
            public void Bind(DisplayType displayType, bool hasLogoScreens = false,
                byte itmDeviceId = FanaBridge.Core.Display.Protocol.ItmEncoder.DefaultDeviceId)
            {
                Owner.Changed += (_, __) => Changed++;
                Panel.Bind(Owner, displayType, itmDeviceId, hasLogoScreens);
            }

            public void Load() => Panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            public void Unload() => Panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));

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

                page.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                Assert.Equal(ModesWithScreens, Items(page.Mode));
                Assert.Equal(
                    new[] { "Telemetry", "Built-in screen" },
                    page.Mode.Items.OfType<ComboBoxItem>().Where(i => !i.IsEnabled).Select(i => (string)i.Content));
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.Equal("Shows the current gear.", page.InGameHelp);

                // The time limit waits until a screen is picked.
                Assert.True(page.NoGameListShown);
                Assert.Equal(NoGameOnOled, Items(page.NoGameScreen));
                Assert.Equal("Blank", Page.Selected(page.NoGameScreen));
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.False(page.LimitShown);
                Assert.Equal(Limits, Items(page.Limit));
                Assert.Equal(0, Page.Selected(page.Limit));
                Assert.Equal("Blanks the display when a game ends.", page.NoGameHelp);
                // The default, the ITM page, is blank here, and is left as stored.
                Assert.Equal("ItmPage", page.Stored.IdleDisplayMode);

                Assert.Equal(0, page.Changed);
            });
        }

        [Fact]
        public void NoGameRow_IsSetOnItsOwn_AndKeepsItsTimeLimit()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { DisplayMode = "Speed", IdleDisplayMinutes = 15 };
                page.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                Page.Pick(page.NoGameScreen, "Logo");
                Assert.Equal("Logo", page.Stored.IdleDisplayMode);
                Assert.True(page.LimitShown);
                Assert.Equal(15, page.Stored.IdleDisplayMinutes);
                Assert.Equal(
                    "Shows the Fanatec logo for the first 15 minutes without a game, then blanks the display.",
                    page.NoGameHelp);

                Page.Pick(page.NoGameScreen, "LogoInverted");
                Assert.Equal("LogoInverted", page.Stored.IdleDisplayMode);

                Page.Pick(page.Limit, 0);
                Assert.Equal(0, page.Stored.IdleDisplayMinutes);
                Assert.Equal("Shows the inverted Fanatec logo whenever no game is running.", page.NoGameHelp);

                Page.Pick(page.NoGameScreen, "Blank");
                Assert.Equal("Blank", page.Stored.IdleDisplayMode);
                Assert.Equal("Blanks the display when a game ends.", page.NoGameHelp);
                Assert.False(page.LimitShown);
                Assert.Equal(0, Page.Selected(page.Limit));
                Assert.Equal(0, page.Stored.IdleDisplayMinutes);

                // None of it touched the in-game choice.
                Assert.Equal("Speed", page.Stored.DisplayMode);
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
                page.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                Page.Pick(page.Mode, "LogoInverted");
                Assert.Equal("LogoInverted", page.Stored.DisplayMode);
                Assert.Equal("Shows the inverted Fanatec logo.", page.InGameHelp);

                Page.Pick(page.Mode, "None");
                Assert.Equal(DisplaySettings.ModeNone, page.Stored.DisplayMode);
                Assert.Equal("FanaBridge writes nothing during a game, so other software can use the display.", page.InGameHelp);

                Page.Pick(page.Mode, "GearAndSpeed");
                Assert.Equal("GearAndSpeed", page.Stored.DisplayMode);
                Assert.Equal("Shows the speed, and the gear for a moment after each shift.", page.InGameHelp);

                // None of it touched the no-game choice.
                Assert.Equal("Logo", page.Stored.IdleDisplayMode);
                Assert.Equal("Logo", Page.Selected(page.NoGameScreen));
                Assert.Equal(5, page.Stored.IdleDisplayMinutes);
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

                page.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                Assert.Equal("None", Page.Selected(page.Mode));
                // Leaving the display alone in a game does not switch off the no-game screen.
                Assert.Equal("Logo", Page.Selected(page.NoGameScreen));
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.Equal(DisplaySettings.ModeNone, page.Stored.DisplayMode);
                Assert.Equal(0, page.Changed);

                Page.Pick(page.NoGameScreen, "Blank");
                Assert.Equal("With both off, FanaBridge never writes to this display.", page.NoGameHelp);
                Page.Pick(page.NoGameScreen, "Logo");

                Page.Pick(page.Mode, "Gear");
                Assert.Equal("Gear", page.Stored.DisplayMode);
                Assert.Equal("Logo", page.Stored.IdleDisplayMode);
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

                page.Bind(settings, DisplayType.Basic, hasLogoScreens: true);

                // The page shows what the display does with these values.
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.Equal("Blank", Page.Selected(page.NoGameScreen));

                // A limit set by hand stays selectable as it is.
                Assert.Equal(("for 999 minutes", (object)999), Items(page.Limit).Last());
                Assert.Equal(999, Page.Selected(page.Limit));

                // Opening the page changes nothing that was stored.
                Assert.Equal("UnknownMode", page.Stored.DisplayMode);
                Assert.Equal("UnknownIdle", page.Stored.IdleDisplayMode);
                Assert.Equal(999, page.Stored.IdleDisplayMinutes);
                Assert.Equal(0, page.Changed);

                Page.Pick(page.NoGameScreen, "Logo");
                Assert.Equal("Logo", page.Stored.IdleDisplayMode);
                Assert.Equal(999, page.Stored.IdleDisplayMinutes);
            });
        }

        [Fact]
        public void NegativeStoredLimit_IsShownAsNoLimit_AndOpeningThePageChangesNothing()
        {
            OnStaThread(() =>
            {
                var page = new Page();

                // The settings owner reads a negative limit as no limit, so
                // that is what the page is given.
                page.Owner.Apply(new JObject
                {
                    ["idleDisplayMode"] = DisplaySettings.IdleModeLogo,
                    ["idleDisplayMinutes"] = -5,
                }, isDefault: false);
                var stored = page.Owner.Current;

                page.Bind(DisplayType.Basic, hasLogoScreens: true);

                Assert.Equal(Limits, Items(page.Limit));
                Assert.Equal(0, Page.Selected(page.Limit));
                Assert.Equal(0, page.Stored.IdleDisplayMinutes);
                Assert.Same(stored, page.Owner.Current);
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

                page.Bind(settings, DisplayType.Basic, hasLogoScreens: false);

                Assert.Equal("Shows the current gear.", page.InGameHelp);
                Assert.Equal(TelemetryModesInGame, Items(page.Mode));
                Assert.False(page.NoGameListShown);
                Assert.False(page.LimitShown);
                Assert.Equal("Blanks the display when a game ends.", page.NoGameHelp);

                // Shown as Gear, which is what the display falls back to, while the
                // stored choice survives for a wheel that can show it.
                Assert.Equal("Gear", Page.Selected(page.Mode));
                Assert.Equal(DisplaySettings.ModeLogo, page.Stored.DisplayMode);
                Assert.Equal(0, page.Changed);

                // A choice made here stores that choice and nothing else.
                Page.Pick(page.Mode, "Speed");
                Assert.Equal("Speed", page.Stored.DisplayMode);
                Assert.Equal(DisplaySettings.IdleModeLogoInverted, page.Stored.IdleDisplayMode);

                Page.Pick(page.Mode, "None");
                Assert.Equal(DisplaySettings.ModeNone, page.Stored.DisplayMode);
                Assert.Equal(
                    "FanaBridge writes nothing during a game, so other software can use the display.", page.InGameHelp);
                Assert.Equal("With both off, FanaBridge never writes to this display.", page.NoGameHelp);
                Assert.Equal(DisplaySettings.IdleModeLogoInverted, page.Stored.IdleDisplayMode);
            });
        }

        private const string TotalsHint = " Turn a total off for games that don't report it.";

        private const string ItmModeHelp =
            "Shows live telemetry on the ITM pages. Change page with the wheel's display button or a SimHub control.";
        private const string RecoveryDoes =
            "Switches ITM back on when other software turns it off during a game.";

        private static readonly (string, object)[] ItmModes = { ("ITM", "Itm"), ("Basic (Legacy)", "Basic"), Nothing };

        [Fact]
        public void ItmParts_AreShownOnlyOnItmDevices()
        {
            OnStaThread(() =>
            {
                var basic = new Page();
                basic.Bind(new DisplaySettings(), DisplayType.Basic, hasLogoScreens: true);
                Assert.False(basic.Shown("sectionItmOptions"));
                Assert.False(basic.Shown("sectionBasic"));

                // An ITM device never gets the built-in screens.
                var itm = new Page();
                itm.Bind(new DisplaySettings(), DisplayType.Itm, hasLogoScreens: true);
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

                page.Bind(settings, DisplayType.Itm);

                Assert.Equal(ItmModes, Items(page.Mode));
                Assert.Equal("Itm", Page.Selected(page.Mode));
                Assert.Equal(ItmModeHelp, page.InGameHelp);

                // As before there was a choice: the page stays up until the next game.
                Assert.Equal("ItmPage", Page.Selected(page.NoGameScreen));
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.True(page.LimitShown);
                Assert.Equal(0, Page.Selected(page.Limit));
                Assert.Equal("Shows the ITM page, with its fields empty, whenever no game is running.", page.NoGameHelp);

                Assert.Equal("ITM", page.Title("sectionItmOptions"));
                Assert.True(page.Enabled("panelItmOptions"));
                string start = (string)((ComboBoxItem)page.StartingPage.SelectedItem).Content;
                Assert.Equal("Each game starts on the " + start + " page.", page.Text("txtDefaultPageHelp"));
                Assert.Equal("Reads Lap 5 / 34 and P3 / 20." + TotalsHint, page.Text("txtTotalsHelp"));
                Assert.False(page.Check("chkKeepOnDuringGame").IsChecked);
                Assert.Equal(RecoveryDoes, page.Text("txtKeepOnHelp"));

                // In use here because the Legacy page shows it.
                Assert.Equal("Basic (Legacy)", page.Title("sectionBasic"));
                Assert.True(page.Basic.IsEnabled);
                Assert.Equal(TelemetryModes.Append(("Nothing", (object)"None")), Items(page.Basic));
                Assert.Equal("Gear", Page.Selected(page.Basic));
                Assert.True(page.Pickable(page.Basic, "None"));
                Assert.Equal("Also used for the ITM Legacy page.", page.BasicHelp);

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
                page.Bind(settings, DisplayType.Itm);

                page.Check("chkShowLapTotal").IsChecked = false;
                Assert.False(page.Stored.ItmShowLapTotal);
                Assert.Equal("Reads Lap 5 and P3 / 20." + TotalsHint, page.Text("txtTotalsHelp"));

                page.Check("chkShowClassPosition").IsChecked = true;
                Assert.True(page.Stored.ItmShowClassPosition);
                Assert.Equal(
                    "Reads Lap 5 and P3 / 20 (in class, in multi-class races)." + TotalsHint,
                    page.Text("txtTotalsHelp"));

                page.Check("chkShowPositionTotal").IsChecked = false;
                Assert.Equal(
                    "Reads Lap 5 and P3 (in class, in multi-class races)." + TotalsHint,
                    page.Text("txtTotalsHelp"));

                page.StartingPage.SelectedIndex = 2;
                var picked = (ComboBoxItem)page.StartingPage.SelectedItem;
                Assert.Equal((byte)picked.Tag, page.Stored.ItmDefaultPage);
                Assert.Equal("Each game starts on the " + picked.Content + " page.", page.Text("txtDefaultPageHelp"));

                page.Check("chkKeepOnDuringGame").IsChecked = true;
                Assert.True(page.Stored.ItmKeepOnDuringGame);
                Assert.Equal(RecoveryDoes, page.Text("txtKeepOnHelp"));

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
                page.Bind(settings, DisplayType.Itm);

                Page.Pick(page.Basic, "None");

                Assert.True(page.Stored.ItmEnabled);
                Assert.Equal(DisplaySettings.ModeNone, page.Stored.DisplayMode);
                Assert.Equal("Nothing is written to the ITM Legacy page.", page.BasicHelp);
                Assert.Equal("Basic (Legacy, not in use)", page.Title("sectionBasic"));
                Assert.True(page.Basic.IsEnabled);

                // Back on, with what it showed before.
                Page.Pick(page.Basic, "Speed");

                Assert.Equal("Speed", page.Stored.DisplayMode);
                Assert.Equal("Basic (Legacy)", page.Title("sectionBasic"));
                Assert.Equal("Also used for the ITM Legacy page.", page.BasicHelp);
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
                page.Bind(settings, DisplayType.Itm);
                Page.Pick(page.Basic, "None");

                // In the Basic mode the list says what the display shows; nothing is the
                // in-game "Nothing".
                Page.Pick(page.Mode, "Basic");
                Assert.Equal("Speed", Page.Selected(page.Basic));
                Assert.False(page.Pickable(page.Basic, "None"));
                Assert.Equal("Speed", page.Stored.DisplayMode);
                Assert.Equal("Shown with ITM off.", page.BasicHelp);

                Page.Pick(page.Mode, "Itm");
                Assert.Equal("None", Page.Selected(page.Basic));
                Assert.True(page.Pickable(page.Basic, "None"));
                Assert.Equal(DisplaySettings.ModeNone, page.Stored.DisplayMode);
            });
        }

        [Fact]
        public void ItmHeldBack_SaysSo_ShowsWhatTheBasicDisplayDoes_AndKeepsWhatIsStored()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var stored = new DisplaySettings { DisplayMode = "Speed", ItmDefaultPage = 3, IdleDisplayMinutes = 15 };
                page.Owner.UpdateDisplay(_ => stored);
                page.Owner.Changed += (_, __) => page.Changed++;
                string? heldBackBy = "SRM Conversion Kit";
                page.Panel.Bind(page.Owner, DisplayType.Itm, itmHeldBackBy: () => heldBackBy!, pluginResolver: () => null!);

                Assert.True(page.Shown("noticeItmHeldBack"));
                Assert.Equal("Itm", Page.Selected(page.Mode));
                Assert.False(page.Enabled("panelItmOptions"));
                Assert.Equal("ITM (not in use)", page.Title("sectionItmOptions"));
                Assert.False(page.NoGameScreen.IsEnabled);
                Assert.False(page.LimitShown);
                Assert.Equal("Instead of ITM, FanaBridge sends the current speed.", page.InGameHelp);
                Assert.Equal("Used while ITM isn't available, and for the ITM Legacy page.", page.BasicHelp);
                Assert.True(page.Basic.IsEnabled);
                Assert.Equal("Speed", Page.Selected(page.Basic));

                // What the basic display shows can still be chosen, and ITM stays the stored mode.
                Page.Pick(page.Basic, "Gear");
                Assert.Contains("the current gear", page.InGameHelp);
                Assert.Equal(stored with { DisplayMode = "Gear" }, page.Stored);
                Page.Pick(page.Basic, "None");
                Assert.StartsWith("FanaBridge writes nothing.", page.InGameHelp);
                Assert.Equal("FanaBridge writes nothing to the display.", page.NoGameHelp);
                Page.Pick(page.Basic, "Speed");
                Assert.Equal(stored, page.Stored);

                // The notice says what goes to the display in the mode that is picked.
                Assert.StartsWith("ITM isn't supported through an SRM Conversion Kit, so FanaBridge uses what you pick under Basic (Legacy)",
                    page.Text("txtItmHeldBack"));
                Page.Pick(page.Mode, "Basic");
                Assert.Equal("ITM isn't supported through an SRM Conversion Kit. Basic (Legacy) works normally.", page.Text("txtItmHeldBack"));
                Assert.Equal("Shows the current speed.", page.InGameHelp);
                Page.Pick(page.Mode, "None");
                Assert.Equal("ITM isn't supported through an SRM Conversion Kit. FanaBridge writes nothing to the display, as chosen.",
                    page.Text("txtItmHeldBack"));
                Assert.Equal("FanaBridge writes nothing during a game, so other software can use the display.", page.InGameHelp);
                Page.Pick(page.Mode, "Itm");
                Assert.Contains("so FanaBridge uses", page.Text("txtItmHeldBack"));
                Assert.Equal(stored, page.Stored);
                int changes = page.Changed;

                // The wheel goes onto a Fanatec wheelbase while the page is open, and back.
                page.Load();
                heldBackBy = null;
                FanatecPlugin.NotifyInstanceChanged();
                Assert.False(page.Shown("noticeItmHeldBack"));
                Assert.True(page.Enabled("panelItmOptions"));
                Assert.Equal("ITM", page.Title("sectionItmOptions"));
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.Equal("ItmPage", Page.Selected(page.NoGameScreen));
                Assert.True(page.LimitShown);
                Assert.Equal(ItmModeHelp, page.InGameHelp);

                heldBackBy = "SRM Conversion Kit";
                FanatecPlugin.NotifyInstanceChanged();
                Assert.True(page.Shown("noticeItmHeldBack"));
                Assert.False(page.Enabled("panelItmOptions"));
                page.Unload();

                Assert.Equal(changes, page.Changed);
                Assert.Equal(stored, page.Stored);
            });
        }

        [Fact]
        public void ItmModes_StoreWhatEachOneMeans_AndKeepTheOtherModesSettingsInPlace()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { IdleDisplayMode = DisplaySettings.IdleModeItmPage };
                page.Bind(settings, DisplayType.Itm);

                // Basic: ITM off, and the display shows what Basic is set to.
                Page.Pick(page.Mode, "Basic");

                Assert.False(page.Stored.ItmEnabled);
                Assert.Equal("Gear", page.Stored.DisplayMode);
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
                Assert.Equal("Blanks the display when a game ends.", page.NoGameHelp);

                Page.Pick(page.Basic, "Speed");

                Assert.Equal("Speed", page.Stored.DisplayMode);
                Assert.Equal("Switches ITM off and shows the current speed.", page.InGameHelp);

                // Nothing: ITM off and nothing drawn.
                Page.Pick(page.Mode, "None");

                Assert.False(page.Stored.ItmEnabled);
                Assert.Equal(DisplaySettings.ModeNone, page.Stored.DisplayMode);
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

                Assert.False(page.Stored.ItmEnabled);
                Assert.Equal("Speed", page.Stored.DisplayMode);

                // Back to ITM: on again, with the Legacy page still showing Basic.
                Page.Pick(page.Mode, "Itm");

                Assert.True(page.Stored.ItmEnabled);
                Assert.Equal("Speed", page.Stored.DisplayMode);
                Assert.Equal(ItmModeHelp, page.InGameHelp);
                Assert.Equal("ITM", page.Title("sectionItmOptions"));
                Assert.True(page.Enabled("panelItmOptions"));
                Assert.True(page.Pickable(page.Basic, "None"));
                Assert.Equal("ItmPage", Page.Selected(page.NoGameScreen));
                Assert.True(page.NoGameScreen.IsEnabled);
                Assert.True(page.LimitShown);

                // None of that touched the no-game choice.
                Assert.Equal("ItmPage", page.Stored.IdleDisplayMode);
                Assert.Equal(5, page.Changed);
            });
        }

        [Fact]
        public void ItmNoGame_KeepsThePageUpForItsTimeLimit_AndIsRememberedAcrossModes()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var settings = new DisplaySettings { IdleDisplayMinutes = 15 };
                page.Bind(settings, DisplayType.Itm);
                Assert.Equal("ItmPage", Page.Selected(page.NoGameScreen));
                Assert.True(page.LimitShown);
                Assert.Equal(
                    "Shows the ITM page, with its fields empty, for the first 15 minutes without a game, "
                    + "then blanks the display. "
                    + "ITM comes back on the Starting Page when a game starts.",
                    page.NoGameHelp);

                Page.Pick(page.Limit, 0);
                Assert.Equal(0, page.Stored.IdleDisplayMinutes);
                Assert.Equal("Shows the ITM page, with its fields empty, whenever no game is running.", page.NoGameHelp);

                Page.Pick(page.NoGameScreen, "Blank");
                Assert.Equal("Blank", page.Stored.IdleDisplayMode);
                Assert.False(page.LimitShown);
                Assert.Equal(
                    "Blanks the display when a game ends. "
                    + "ITM comes back on the Starting Page when a game starts.",
                    page.NoGameHelp);
                Assert.Equal(2, page.Changed);

                Page.Pick(page.NoGameScreen, "ItmPage");

                // The choice comes back with the ITM mode, and is never rewritten meanwhile.
                Page.Pick(page.Mode, "Basic");
                Assert.Equal("Blank", Page.Selected(page.NoGameScreen));
                Assert.Equal("ItmPage", page.Stored.IdleDisplayMode);
                Page.Pick(page.Mode, "Itm");
                Assert.Equal("ItmPage", Page.Selected(page.NoGameScreen));
                Assert.Equal("ItmPage", page.Stored.IdleDisplayMode);
                Assert.Equal(0, page.Stored.IdleDisplayMinutes);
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

                page.Bind(settings, DisplayType.Itm);

                Assert.Equal(mode, Page.Selected(page.Mode));
                Assert.Equal(legacyShown, Page.Selected(page.Basic));
                Assert.Equal(noGameShown, Page.Selected(page.NoGameScreen));
                Assert.Equal(mode == "Itm", page.NoGameScreen.IsEnabled);

                Assert.Equal(itmEnabled, page.Stored.ItmEnabled);
                Assert.Equal(displayMode, page.Stored.DisplayMode);
                Assert.Equal(idleMode, page.Stored.IdleDisplayMode);
                Assert.Equal(0, page.Changed);
            });
        }

        // ── The page and the settings owner ────────────────────────────────

        private static JObject Document(
            string displayMode, string idleMode, int idleMinutes, bool itmEnabled, bool totals, byte startingPage) =>
            new JObject
            {
                ["displayMode"] = displayMode,
                ["idleDisplayMode"] = idleMode,
                ["idleDisplayMinutes"] = idleMinutes,
                ["itmEnabled"] = itmEnabled,
                ["itmShowLapTotal"] = totals,
                ["itmShowPositionTotal"] = totals,
                ["itmShowClassPosition"] = !totals,
                ["itmDefaultPage"] = startingPage,
                ["itmKeepOnDuringGame"] = !totals,
            };

        private static JObject FirstDocument() => Document("Speed", "ItmPage", 15, true, totals: true, startingPage: 1);
        private static JObject SecondDocument() => Document("GearAndSpeed", "Blank", 5, true, totals: false, startingPage: 2);

        [Fact]
        public void AChoice_GoesToTheSettingsOwner_AndIntoTheSavedDocument()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                page.Owner.Apply(FirstDocument(), isDefault: false);
                page.Bind(DisplayType.Itm);

                Page.Pick(page.Limit, 60);
                page.Check("chkShowClassPosition").IsChecked = true;

                // Nothing is kept on the page: the owner has it, and saves it.
                Assert.Equal(60, page.Stored.IdleDisplayMinutes);
                Assert.True(page.Stored.ItmShowClassPosition);
                var expected = FirstDocument();
                expected["idleDisplayMinutes"] = 60;
                expected["itmShowClassPosition"] = true;
                var saved = page.Owner.Capture(false, false);
                foreach (var setting in expected.Properties())
                    Assert.True(JToken.DeepEquals(setting.Value, saved[setting.Name]), setting.Name);
                Assert.Equal(2, page.Changed);
            });
        }

        [Fact]
        public void OpenPage_FollowsADocumentAppliedUnderIt_UntilItIsClosed()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                page.Owner.Apply(FirstDocument(), isDefault: false);
                page.Bind(DisplayType.Itm);
                page.Load();
                Assert.Equal("Speed", Page.Selected(page.Basic));

                // Applied on another thread, as SimHub does.
                System.Threading.Tasks.Task.Run(
                    () => page.Owner.Apply(SecondDocument(), isDefault: false)).GetAwaiter().GetResult();
                PumpDispatcher();

                Assert.Equal("GearAndSpeed", Page.Selected(page.Basic));
                Assert.Equal("Blank", Page.Selected(page.NoGameScreen));
                Assert.False(page.Check("chkShowLapTotal").IsChecked);
                Assert.True(page.Check("chkShowClassPosition").IsChecked);
                Assert.True(page.Check("chkKeepOnDuringGame").IsChecked);
                Assert.Equal((byte)2, Page.Selected(page.StartingPage));
                // Showing it stored nothing.
                Assert.Equal(1, page.Changed);

                // Off screen it stops listening, and catches up when it is shown again.
                page.Unload();
                page.Owner.Apply(FirstDocument(), isDefault: false);
                PumpDispatcher();
                Assert.Equal("GearAndSpeed", Page.Selected(page.Basic));

                page.Load();
                Assert.Equal("Speed", Page.Selected(page.Basic));
                Assert.Equal("ItmPage", Page.Selected(page.NoGameScreen));
                Assert.Equal(15, Page.Selected(page.Limit));
                Assert.Equal(2, page.Changed);
                page.Unload();
            });
        }

        [Fact]
        public void AChoiceMadeBeforeThePageHasCaughtUp_ChangesOnlyTheSettingItIsAbout()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                page.Owner.Apply(FirstDocument(), isDefault: false);
                page.Bind(DisplayType.Itm);
                page.Load();

                // A second document is in, and the page still shows the first.
                page.Owner.Apply(SecondDocument(), isDefault: false);
                var second = page.Stored;
                Assert.True(page.Check("chkShowLapTotal").IsChecked);

                // Unticking one box must not store what the other boxes, and
                // the rest of the page, still show from the first document.
                page.Check("chkShowPositionTotal").IsChecked = false;
                Assert.Equal(second, page.Stored);

                page.Check("chkShowLapTotal").IsChecked = false;
                Assert.Equal(second, page.Stored);

                Page.Pick(page.Limit, 60);
                Assert.Equal(second with { IdleDisplayMinutes = 60 }, page.Stored);

                // Then the page catches up with what is stored.
                PumpDispatcher();
                Assert.Equal("GearAndSpeed", Page.Selected(page.Basic));
                Assert.Equal("Blank", Page.Selected(page.NoGameScreen));
                Assert.True(page.Check("chkShowClassPosition").IsChecked);
                Assert.Equal(second with { IdleDisplayMinutes = 60 }, page.Stored);
                page.Unload();
            });
        }

        [Fact]
        public void ChoicesMadeOnThePage_AndOtherSettingsChanging_DoNotRefillIt()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                page.Bind(new DisplaySettings { DisplayMode = "Speed" }, DisplayType.Itm);
                page.Load();

                // "Nothing" on the Legacy page stores no mode, and the page
                // remembers Speed for when the Basic display is used again.
                // Filling the page again from what is stored would forget it.
                Page.Pick(page.Basic, "None");
                PumpDispatcher();
                Assert.Equal(DisplaySettings.ModeNone, page.Stored.DisplayMode);

                // Settings the page doesn't show changing is no reason either.
                page.Owner.UpdateEncoderMode("mode-b");
                PumpDispatcher();

                Page.Pick(page.Mode, "Basic");
                Assert.Equal("Speed", Page.Selected(page.Basic));
                Assert.Equal("Speed", page.Stored.DisplayMode);
                page.Unload();
            });
        }

        [Fact]
        public void AStartingPageThisDisplayLacks_IsShownAsTheFirstPage_AndOpeningThePageChangesNothing()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                var stored = new DisplaySettings { ItmDefaultPage = 250, DisplayMode = "Speed" };
                page.Bind(stored, DisplayType.Itm);

                // The first page is the one the display starts on when the stored page is not one of its own.
                Assert.Same(page.StartingPage.Items[0], page.StartingPage.SelectedItem);
                Assert.Equal(stored, page.Stored);
                Assert.Equal(0, page.Changed);

                // A choice made here is what replaces it.
                var second = (ComboBoxItem)page.StartingPage.Items[1];
                page.StartingPage.SelectedItem = second;
                Assert.Equal(stored with { ItmDefaultPage = (byte)second.Tag }, page.Stored);
            });
        }

        [Fact]
        public void APickInTheBasicList_OnAPageThatHasNotCaughtUp_NeverTurnsItmBackOn()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                page.Bind(new DisplaySettings { ItmEnabled = true, DisplayMode = "Speed" }, DisplayType.Itm);
                page.Load();
                Assert.Equal("Itm", Page.Selected(page.Mode));

                // The device is put in the Basic mode elsewhere, and the page still shows ITM.
                var basic = new DisplaySettings { ItmEnabled = false, DisplayMode = "Speed" };
                page.Owner.UpdateDisplay(_ => basic);

                Page.Pick(page.Basic, "Gear");
                Assert.Equal(basic with { DisplayMode = "Gear" }, page.Stored);

                PumpDispatcher();
                Assert.Equal("Basic", Page.Selected(page.Mode));
                Assert.Equal("Gear", Page.Selected(page.Basic));
                page.Unload();
            });
        }

        [Fact]
        public void APickInTheBasicList_ThatNoLongerApplies_StoresNothing()
        {
            OnStaThread(() =>
            {
                var itm = new DisplaySettings { ItmEnabled = true, DisplayMode = "Speed" };
                var page = new Page();
                page.Bind(itm, DisplayType.Itm);
                page.Load();

                // Elsewhere the display is set to show nothing at all, where the Basic list is
                // not in use. A mode picked on the page that still shows ITM must not bring it back
                // or replace the mode the page remembers.
                var nothing = new DisplaySettings { ItmEnabled = false, DisplayMode = DisplaySettings.ModeNone };
                page.Owner.UpdateDisplay(_ => nothing);
                Page.Pick(page.Basic, "Gear");
                Assert.Equal(nothing, page.Stored);
                PumpDispatcher();
                Assert.Equal(DisplaySettings.ModeNone, Page.Selected(page.Mode));

                Page.Pick(page.Mode, "Basic");
                Assert.Equal("Speed", page.Stored.DisplayMode);
                Assert.Equal("Speed", Page.Selected(page.Basic));

                // "Nothing" in the list is the Legacy page's choice, which only the ITM mode
                // has. Picked on a page that still shows ITM after the device was put in the
                // Basic mode, it must not blank the Basic display or forget that the Legacy page
                // was on.
                page.Owner.UpdateDisplay(_ => itm);
                PumpDispatcher();
                var basic = new DisplaySettings { ItmEnabled = false, DisplayMode = "Speed" };
                page.Owner.UpdateDisplay(_ => basic);
                Page.Pick(page.Basic, DisplaySettings.ModeNone);
                Assert.Equal(basic, page.Stored);
                PumpDispatcher();
                Assert.Equal("Basic", Page.Selected(page.Mode));
                Assert.Equal("Speed", Page.Selected(page.Basic));

                Page.Pick(page.Mode, "Itm");
                Assert.True(page.Stored.ItmEnabled);
                Assert.Equal("Speed", page.Stored.DisplayMode);
                Assert.Equal("Speed", Page.Selected(page.Basic));
                page.Unload();
            });
        }

        [Fact]
        public void AStaleTopLevelModeSwitch_PreservesNewlyAppliedTelemetryMode()
        {
            OnStaThread(() =>
            {
                // 1. Page shows ITM + Speed; SimHub applies ITM + Gear; user switches to Basic
                //    before refresh -> must preserve Gear rather than overwriting with Speed.
                var page = new Page();
                page.Bind(new DisplaySettings { ItmEnabled = true, DisplayMode = "Speed" }, DisplayType.Itm);
                page.Load();

                page.Owner.UpdateDisplay(_ => new DisplaySettings { ItmEnabled = true, DisplayMode = "Gear" });
                Page.Pick(page.Mode, "Basic");
                Assert.False(page.Stored.ItmEnabled);
                Assert.Equal("Gear", page.Stored.DisplayMode);

                PumpDispatcher();
                Assert.Equal("Basic", Page.Selected(page.Mode));
                Assert.Equal("Gear", Page.Selected(page.Basic));

                // 2. Page shows Basic + Speed (remembering Legacy page off); SimHub applies
                //    ITM + Gear; user picks ITM before refresh -> must not wipe Legacy to None.
                page.Owner.UpdateDisplay(_ => new DisplaySettings { ItmEnabled = true, DisplayMode = DisplaySettings.ModeNone });
                PumpDispatcher();
                Page.Pick(page.Mode, "Basic");
                PumpDispatcher();

                page.Owner.UpdateDisplay(_ => new DisplaySettings { ItmEnabled = true, DisplayMode = "Gear" });
                Page.Pick(page.Mode, "Itm");
                Assert.True(page.Stored.ItmEnabled);
                Assert.Equal("Gear", page.Stored.DisplayMode);

                PumpDispatcher();
                Assert.Equal("Itm", Page.Selected(page.Mode));
                Assert.Equal("Gear", Page.Selected(page.Basic));

                // 3. Page shows Basic + Speed (remembering Legacy page on); SimHub applies
                //    Basic + Gear; user switches to ITM before refresh -> must preserve Gear.
                page.Owner.UpdateDisplay(_ => new DisplaySettings { ItmEnabled = true, DisplayMode = "Speed" });
                PumpDispatcher();
                Page.Pick(page.Mode, "Basic");
                PumpDispatcher();

                page.Owner.UpdateDisplay(_ => new DisplaySettings { ItmEnabled = false, DisplayMode = "Gear" });
                Page.Pick(page.Mode, "Itm");
                Assert.True(page.Stored.ItmEnabled);
                Assert.Equal("Gear", page.Stored.DisplayMode);

                PumpDispatcher();
                Assert.Equal("Itm", Page.Selected(page.Mode));
                Assert.Equal("Gear", Page.Selected(page.Basic));

                // 4. Round trip leaving ITM before refresh: page shows ITM + Legacy Nothing,
                //    SimHub applies ITM + Gear, user switches to Basic, refreshes, then switches
                //    back to ITM -> must remember that Legacy was on with Gear.
                page.Owner.UpdateDisplay(_ => new DisplaySettings { ItmEnabled = true, DisplayMode = DisplaySettings.ModeNone });
                PumpDispatcher();
                page.Owner.UpdateDisplay(_ => new DisplaySettings { ItmEnabled = true, DisplayMode = "Gear" });
                Page.Pick(page.Mode, "Basic");
                Assert.False(page.Stored.ItmEnabled);
                Assert.Equal("Gear", page.Stored.DisplayMode);
                PumpDispatcher();

                Page.Pick(page.Mode, "Itm");
                Assert.True(page.Stored.ItmEnabled);
                Assert.Equal("Gear", page.Stored.DisplayMode);
                Assert.Equal("Gear", Page.Selected(page.Basic));

                // 5. Symmetric round trip: page shows ITM + Speed, SimHub applies ITM + Legacy Nothing,
                //    user switches to Basic, refreshes, then switches back to ITM -> must remember
                //    that Legacy was off.
                page.Owner.UpdateDisplay(_ => new DisplaySettings { ItmEnabled = true, DisplayMode = "Speed" });
                PumpDispatcher();
                page.Owner.UpdateDisplay(_ => new DisplaySettings { ItmEnabled = true, DisplayMode = DisplaySettings.ModeNone });
                Page.Pick(page.Mode, "Basic");
                Assert.False(page.Stored.ItmEnabled);
                Assert.Equal("Speed", page.Stored.DisplayMode);
                PumpDispatcher();

                Page.Pick(page.Mode, "Itm");
                Assert.True(page.Stored.ItmEnabled);
                Assert.Equal(DisplaySettings.ModeNone, page.Stored.DisplayMode);
                Assert.Equal(DisplaySettings.ModeNone, Page.Selected(page.Basic));

                // 6. Leaving ITM for Nothing before refresh also captures the newer Legacy + telemetry mode.
                page.Owner.UpdateDisplay(_ => new DisplaySettings { ItmEnabled = true, DisplayMode = DisplaySettings.ModeNone });
                PumpDispatcher();
                page.Owner.UpdateDisplay(_ => new DisplaySettings { ItmEnabled = true, DisplayMode = "Gear" });
                Page.Pick(page.Mode, DisplaySettings.ModeNone);
                Assert.False(page.Stored.ItmEnabled);
                Assert.Equal(DisplaySettings.ModeNone, page.Stored.DisplayMode);
                PumpDispatcher();

                Page.Pick(page.Mode, "Itm");
                Assert.True(page.Stored.ItmEnabled);
                Assert.Equal("Gear", page.Stored.DisplayMode);
                Assert.Equal("Gear", Page.Selected(page.Basic));
                page.Unload();
            });
        }

        [Fact]
        public void AStaleEdit_FollowedByReapplyingOriginalDocument_StillRedrawsOnRefreshAndReload()
        {
            OnStaThread(() =>
            {
                var docA = new DisplaySettings
                {
                    ItmEnabled = true,
                    DisplayMode = "Speed",
                    IdleDisplayMode = DisplaySettings.IdleModeItmPage,
                    IdleDisplayMinutes = 5,
                    ItmShowLapTotal = true,
                };
                var docB = docA with { ItmShowLapTotal = false };

                // Refresh path: A -> B -> stale pick 60 min -> reapply A -> pump dispatcher.
                var page = new Page();
                page.Bind(docA, DisplayType.Itm);
                page.Load();
                Assert.Equal(5, Page.Selected(page.Limit));

                page.Owner.UpdateDisplay(_ => docB);
                Page.Pick(page.Limit, 60);
                Assert.Equal(docB with { IdleDisplayMinutes = 60 }, page.Stored);

                page.Owner.UpdateDisplay(_ => docA);
                PumpDispatcher();
                Assert.Equal(5, Page.Selected(page.Limit));
                Assert.Equal(docA, page.Stored);

                // Unload + reload path before any queued refresh runs.
                page.Owner.UpdateDisplay(_ => docB);
                Page.Pick(page.Limit, 60);
                page.Owner.UpdateDisplay(_ => docA);
                page.Unload();
                PumpDispatcher();
                page.Load();
                Assert.Equal(5, Page.Selected(page.Limit));
                Assert.Equal(docA, page.Stored);
                page.Unload();
            });
        }

        [Fact]
        public void WhatThePageRemembers_SurvivesBeingFilledAgain()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                page.Bind(new DisplaySettings { ItmEnabled = true, DisplayMode = "Speed" }, DisplayType.Itm);
                page.Load();

                // Legacy page off: "None" is stored, and the page remembers Speed.
                Page.Pick(page.Basic, DisplaySettings.ModeNone);
                Assert.Equal(DisplaySettings.ModeNone, page.Stored.DisplayMode);

                // Another setting is changed elsewhere, so the page is filled again.
                page.Owner.UpdateDisplay(d => d with { ItmShowLapTotal = !d.ItmShowLapTotal });
                PumpDispatcher();

                Page.Pick(page.Mode, "Basic");
                Assert.False(page.Stored.ItmEnabled);
                Assert.Equal("Speed", page.Stored.DisplayMode);

                // In the Basic mode nothing stored says the Legacy page was off. The page still knows.
                page.Owner.UpdateDisplay(d => d with { ItmShowLapTotal = !d.ItmShowLapTotal });
                PumpDispatcher();

                Page.Pick(page.Mode, "Itm");
                Assert.True(page.Stored.ItmEnabled);
                Assert.Equal(DisplaySettings.ModeNone, page.Stored.DisplayMode);
                page.Unload();
            });
        }

        [Fact]
        public void ARefreshStillQueuedWhenThePageLeavesTheScreen_DoesNothing()
        {
            OnStaThread(() =>
            {
                var page = new Page();
                page.Bind(new DisplaySettings { ItmEnabled = true, DisplayMode = "Speed" }, DisplayType.Itm);
                page.Load();

                page.Owner.UpdateDisplay(d => d with { DisplayMode = "Gear" });
                var stored = page.Stored;
                page.Unload();
                PumpDispatcher();

                Assert.Equal("Speed", Page.Selected(page.Basic));
                Assert.Equal(stored, page.Stored);

                // It catches up when it is shown again.
                page.Load();
                Assert.Equal("Gear", Page.Selected(page.Basic));
                page.Unload();
            });
        }
    }
}
