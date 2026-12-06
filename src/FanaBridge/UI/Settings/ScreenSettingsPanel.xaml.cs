using System;
using System.Windows;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Display.Catalog;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Core.Display.Session;
using FanaBridge.Display;

namespace FanaBridge.UI.Settings
{
    public partial class ScreenSettingsPanel : UserControl
    {
        // Minutes offered for the no-game time limit; 0 is no limit.
        private static readonly int[] IdleTimeoutChoices = { 1, 5, 15, 60, 0 };

        private DisplaySettings _settings;
        private bool _suppressEvents;
        private bool _logoOptions;
        private bool _isItm;

        // What each list goes back to when its checkbox is ticked again.
        private string _lastMode = DisplaySettings.DefaultMode;
        private string _lastIdleScreen = DisplaySettings.ModeLogo;

        // ITM devices: the in-game list picks one of these modes, and _lastMode is
        // what the Basic one shows. The two checkboxes that only count in the ITM
        // mode are remembered while another mode has them unticked and disabled.
        private const string ModeItm = "Itm";
        private const string ModeBasic = "Basic";
        private string _itmMode = ModeItm;
        private bool _legacyPage = true;
        private bool _idlePage;

        /// <summary>Fired when the user changes a setting. The parent should persist.</summary>
        public event Action SettingsChanged;

        public ScreenSettingsPanel()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Binds the panel to a DisplaySettings instance.
        /// Call once after construction, before the panel is displayed.
        /// </summary>
        public void Bind(DisplaySettings settings, DisplayType displayType = DisplayType.Basic,
            byte itmDeviceId = ItmEncoder.DefaultDeviceId,
            bool hasLogoScreens = false)
        {
            _settings = settings ?? new DisplaySettings();
            _suppressEvents = true;

            // ITM devices pick a mode, ITM or Basic, and get a settings section for
            // each. Built-in screens are offered only on basic OLED displays.
            _isItm = displayType == DisplayType.Itm;
            _logoOptions = displayType == DisplayType.Basic && hasLogoScreens;

            // A stored value this wheel cannot show is left as stored: the lists
            // show what the display does instead, and only a choice made here
            // replaces it.
            string storedMode = _settings.DisplayMode ?? DisplaySettings.DefaultMode;
            bool inGame = storedMode != DisplaySettings.ModeNone;
            _lastMode = IsTelemetryMode(storedMode) || (_logoOptions && IsScreen(storedMode))
                ? storedMode
                : DisplaySettings.DefaultMode;

            // The no-game screens: the built-in ones, or on an ITM device the ITM page.
            bool idleScreen = _isItm
                ? _settings.IdleDisplayMode == DisplaySettings.IdleModeItmPage
                : _logoOptions && IsScreen(_settings.IdleDisplayMode);
            _lastIdleScreen = _isItm ? DisplaySettings.IdleModeItmPage
                : idleScreen ? _settings.IdleDisplayMode : DisplaySettings.ModeLogo;

            if (_isItm)
            {
                // ITM on is the ITM mode, where the stored mode says whether the Legacy
                // page is drawn on. ITM off with a mode stored is Basic, and with
                // "None" nothing is in use; the list then shows ITM, the default.
                bool drawsBasic = inGame;
                inGame = _settings.ItmEnabled || drawsBasic;
                _itmMode = _settings.ItmEnabled || !drawsBasic ? ModeItm : ModeBasic;
                _legacyPage = !_settings.ItmEnabled || drawsBasic;
                _idlePage = idleScreen;
            }

            chkDisplayInGame.IsChecked = inGame;
            FillModes();
            SelectByTag(cmbDisplayMode, _isItm ? _itmMode : _lastMode);
            cmbDisplayMode.IsEnabled = inGame;

            cmbBasicMode.Items.Clear();
            AddTelemetry(cmbBasicMode);
            SelectByTag(cmbBasicMode, _lastMode);
            chkLegacyPage.IsChecked = _legacyPage;

            chkIdleScreen.IsChecked = idleScreen;
            cmbIdleDisplayMode.Items.Clear();
            if (_isItm)
                cmbIdleDisplayMode.Items.Add(new ComboBoxItem { Content = "ITM page", Tag = DisplaySettings.IdleModeItmPage });
            else
                AddScreens(cmbIdleDisplayMode);
            SelectByTag(cmbIdleDisplayMode, _lastIdleScreen);
            FillIdleTimeouts(_settings.IdleDisplayMinutes);
            cmbIdleDisplayMode.IsEnabled = idleScreen;
            cmbIdleDisplayMinutes.IsEnabled = idleScreen;

            chkKeepOnDuringGame.IsChecked = _settings.ItmKeepOnDuringGame;
            chkShowLapTotal.IsChecked = _settings.ItmShowLapTotal;
            chkShowPositionTotal.IsChecked = _settings.ItmShowPositionTotal;
            chkShowClassPosition.IsChecked = _settings.ItmShowClassPosition;

            // Default-page choices depend on the display device (e.g. Bentley has fewer pages).
            PopulateDefaultPages(itmDeviceId);
            SelectByPageNumber(cmbDefaultPage, _settings.ItmDefaultPage);

            sectionItmOptions.Visibility = _isItm ? Visibility.Visible : Visibility.Collapsed;
            sectionBasic.Visibility = _isItm ? Visibility.Visible : Visibility.Collapsed;
            panelIdleDisplay.Visibility = _logoOptions || _isItm ? Visibility.Visible : Visibility.Collapsed;

            UpdateItmModeState();
            UpdateItmHelp();
            UpdateHelp();

            _suppressEvents = false;
        }

        private static bool IsScreen(string mode) =>
            mode == DisplaySettings.ModeLogo || mode == DisplaySettings.ModeLogoInverted;

        private static bool IsTelemetryMode(string mode) =>
            mode == "Gear" || mode == "Speed" || mode == "GearAndSpeed" || mode == "GearUpshiftBrackets";

        // The in-game list. On an ITM device, the two modes. Otherwise the telemetry
        // modes, then the built-in screens on a wheel that has them, each group
        // under its own heading.
        private void FillModes()
        {
            cmbDisplayMode.Items.Clear();
            if (_isItm)
            {
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "ITM", Tag = ModeItm });
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Basic", Tag = ModeBasic });
                return;
            }

            if (_logoOptions)
                cmbDisplayMode.Items.Add(GroupHeading("Telemetry"));
            AddTelemetry(cmbDisplayMode);
            if (_logoOptions)
            {
                cmbDisplayMode.Items.Add(GroupHeading("Built-in screen"));
                AddScreens(cmbDisplayMode);
            }
        }

        private static void AddTelemetry(ComboBox combo)
        {
            combo.Items.Add(new ComboBoxItem { Content = "Gear", Tag = "Gear" });
            combo.Items.Add(new ComboBoxItem { Content = "Speed", Tag = "Speed" });
            combo.Items.Add(new ComboBoxItem { Content = "Gear + Speed", Tag = "GearAndSpeed" });
            combo.Items.Add(new ComboBoxItem { Content = "Gear + Upshift Brackets", Tag = "GearUpshiftBrackets" });
        }

        // A heading inside a list: shown, but it cannot be picked.
        private static ComboBoxItem GroupHeading(string text) =>
            new ComboBoxItem { Content = text, IsEnabled = false, FontSize = 11, FontWeight = FontWeights.SemiBold };

        private static void AddScreens(ComboBox combo)
        {
            combo.Items.Add(new ComboBoxItem { Content = "Fanatec logo", Tag = DisplaySettings.ModeLogo });
            combo.Items.Add(new ComboBoxItem { Content = "Fanatec logo (inverted)", Tag = DisplaySettings.ModeLogoInverted });
        }

        private void FillIdleTimeouts(int stored)
        {
            // Anything at or below zero is no limit, and is shown as that.
            if (stored < 0) stored = 0;

            cmbIdleDisplayMinutes.Items.Clear();
            bool listed = false;
            foreach (int minutes in IdleTimeoutChoices)
            {
                cmbIdleDisplayMinutes.Items.Add(new ComboBoxItem { Content = LimitLabel(minutes), Tag = minutes });
                listed |= minutes == stored;
            }

            // A limit set by hand in the settings file stays selectable.
            if (!listed)
                cmbIdleDisplayMinutes.Items.Add(new ComboBoxItem { Content = LimitLabel(stored), Tag = stored });

            foreach (ComboBoxItem item in cmbIdleDisplayMinutes.Items)
            {
                if (item.Tag is int n && n == stored)
                    cmbIdleDisplayMinutes.SelectedItem = item;
            }
        }

        private static string LimitLabel(int minutes) =>
            minutes == 0 ? "until the next game" : "for " + Span(minutes);

        private static string Span(int minutes) =>
            minutes == 1 ? "1 minute" : minutes == 60 ? "1 hour" : minutes + " minutes";

        // The line under each part says what its current setting does.
        private void UpdateHelp()
        {
            bool inGame = chkDisplayInGame.IsChecked == true;
            if (_isItm)
            {
                UpdateItmModeHelp(inGame);
                return;
            }

            if (inGame)
                txtDisplayInGameHelp.Text = "Shows " + Says(SelectedTag(cmbDisplayMode)) + ".";
            else
                txtDisplayInGameHelp.Text = "FanaBridge writes nothing during a game, so other software can use the display.";

            if (chkIdleScreen.IsChecked != true)
            {
                txtIdleHelp.Text = inGame
                    ? "Blanks the display when a game ends."
                    : "With both off, FanaBridge never writes to this display.";
                return;
            }

            txtIdleHelp.Text = ShowsWithoutAGame(Says(SelectedTag(cmbIdleDisplayMode)), "blanks the display.");
        }

        // What the no-game screen does: shows a screen, for its time limit, then ends it.
        private string ShowsWithoutAGame(string screen, string then)
        {
            int minutes = (cmbIdleDisplayMinutes.SelectedItem as ComboBoxItem)?.Tag as int? ?? 0;
            return minutes <= 0
                ? "Shows " + screen + " whenever no game is running."
                : "Shows " + screen + " for the first " + Span(minutes) + " without a game, then " + then;
        }

        private void UpdateItmModeHelp(bool inGame)
        {
            bool itm = inGame && _itmMode == ModeItm;
            if (!inGame)
                txtDisplayInGameHelp.Text = "FanaBridge switches ITM off and writes nothing else to the display.";
            else if (itm)
                txtDisplayInGameHelp.Text = "Shows live telemetry on the ITM pages. "
                    + "Change page with the wheel's display button or a SimHub control.";
            else
                txtDisplayInGameHelp.Text = "Switches ITM off and shows " + Says(_lastMode) + ".";

            const string comesBack = "ITM comes back on the Starting Page when a game starts.";
            if (!inGame)
                txtIdleHelp.Text = "FanaBridge writes nothing to the display.";
            else if (!itm)
                txtIdleHelp.Text = "Blanks the display when a game ends.";
            else if (!_idlePage)
                txtIdleHelp.Text = "Switches ITM off and blanks the display when a game ends. " + comesBack;
            else
                txtIdleHelp.Text = ShowsWithoutAGame(Says(DisplaySettings.IdleModeItmPage),
                    "switches ITM off and blanks the display. " + comesBack);

            if (!itm)
                txtLegacyPageHelp.Text = "The Legacy page is the last ITM page.";
            else if (_legacyPage)
                txtLegacyPageHelp.Text = "The Legacy page, the last ITM page, shows this too.";
            else
                txtLegacyPageHelp.Text = "FanaBridge writes nothing to the Legacy page, the last ITM page.";
        }

        private static string Says(string mode)
        {
            switch (mode)
            {
                case "Speed": return "the current speed";
                case "GearAndSpeed": return "the speed, and the gear for a moment after each shift";
                case "GearUpshiftBrackets": return "the gear, with brackets when it is time to shift up";
                case DisplaySettings.ModeLogo: return "the Fanatec logo";
                case DisplaySettings.ModeLogoInverted: return "the inverted Fanatec logo";
                case DisplaySettings.IdleModeItmPage: return "the ITM page, with its fields empty,";
                default: return "the current gear";
            }
        }

        private static void SelectByTag(ComboBox combo, string tag)
        {
            foreach (ComboBoxItem item in combo.Items)
            {
                if ((string)item.Tag == tag)
                    combo.SelectedItem = item;
            }
        }

        private void DisplayInGame_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            bool on = chkDisplayInGame.IsChecked == true;
            cmbDisplayMode.IsEnabled = on;
            if (_isItm)
                StoreItmMode();
            else
                _settings.DisplayMode = on ? _lastMode : DisplaySettings.ModeNone;
            UpdateHelp();
            SettingsChanged?.Invoke();
        }

        private void CmbDisplayMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            string mode = SelectedTag(cmbDisplayMode);
            if (mode == null) return;

            if (_isItm)
            {
                _itmMode = mode;
                StoreItmMode();
            }
            else
            {
                _lastMode = mode;
                _settings.DisplayMode = mode;
            }
            UpdateHelp();
            SettingsChanged?.Invoke();
        }

        // ITM devices: ITM is on only in the ITM mode, and the stored display mode is
        // what the Basic display shows wherever it is in use, "None" where it is not.
        private void StoreItmMode()
        {
            bool inGame = chkDisplayInGame.IsChecked == true;
            bool itm = inGame && _itmMode == ModeItm;
            bool basic = inGame && !itm;
            _settings.ItmEnabled = itm;
            _settings.DisplayMode = basic || (itm && _legacyPage) ? _lastMode : DisplaySettings.ModeNone;
            UpdateItmModeState();
        }

        // Each mode's settings stay in place, disabled while the mode is not in use.
        // The no-game checkbox only counts in the ITM mode, and shows unticked outside it.
        private void UpdateItmModeState()
        {
            if (!_isItm) return;

            bool inGame = chkDisplayInGame.IsChecked == true;
            bool itm = inGame && _itmMode == ModeItm;
            bool basicInUse = (inGame && !itm) || (itm && _legacyPage);

            panelItmOptions.IsEnabled = itm;
            sectionItmOptions.Title = itm ? "ITM" : "ITM (not in use)";
            cmbBasicMode.IsEnabled = basicInUse;
            chkLegacyPage.IsEnabled = itm;
            sectionBasic.Title = basicInUse ? "Basic" : "Basic (not in use)";

            bool suppressed = _suppressEvents;
            _suppressEvents = true;
            chkIdleScreen.IsEnabled = itm;
            chkIdleScreen.IsChecked = itm && _idlePage;
            cmbIdleDisplayMode.IsEnabled = itm && _idlePage;
            cmbIdleDisplayMinutes.IsEnabled = itm && _idlePage;
            _suppressEvents = suppressed;
        }

        private void LegacyPage_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            _legacyPage = chkLegacyPage.IsChecked == true;
            StoreItmMode();
            UpdateHelp();
            SettingsChanged?.Invoke();
        }

        private void CmbBasicMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            string mode = SelectedTag(cmbBasicMode);
            if (mode == null) return;

            _lastMode = mode;
            StoreItmMode();
            UpdateHelp();
            SettingsChanged?.Invoke();
        }

        private void IdleScreen_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            bool on = chkIdleScreen.IsChecked == true;
            if (_isItm)
                _idlePage = on;
            _settings.IdleDisplayMode = on ? _lastIdleScreen : DisplaySettings.IdleModeBlank;
            cmbIdleDisplayMode.IsEnabled = on;
            cmbIdleDisplayMinutes.IsEnabled = on;
            UpdateHelp();
            SettingsChanged?.Invoke();
        }

        private void CmbIdleDisplayMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            string screen = SelectedTag(cmbIdleDisplayMode);
            if (screen == null) return;

            _lastIdleScreen = screen;
            _settings.IdleDisplayMode = screen;
            UpdateHelp();
            SettingsChanged?.Invoke();
        }

        private void CmbIdleDisplayMinutes_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            if (cmbIdleDisplayMinutes.SelectedItem is ComboBoxItem selected && selected.Tag is int minutes)
            {
                _settings.IdleDisplayMinutes = minutes;
                UpdateHelp();
                SettingsChanged?.Invoke();
            }
        }

        private void ItmOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            _settings.ItmKeepOnDuringGame = chkKeepOnDuringGame.IsChecked == true;
            _settings.ItmShowLapTotal = chkShowLapTotal.IsChecked == true;
            _settings.ItmShowPositionTotal = chkShowPositionTotal.IsChecked == true;
            _settings.ItmShowClassPosition = chkShowClassPosition.IsChecked == true;
            UpdateItmHelp();
            SettingsChanged?.Invoke();
        }

        // Populate the default-page choices for the given display device — name shown, wire page
        // number stored. Includes the legacy page (some setups prefer to start there).
        private void PopulateDefaultPages(byte itmDeviceId)
        {
            cmbDefaultPage.Items.Clear();
            foreach (var page in ItmDeviceCatalog.PagesFor(itmDeviceId))
                cmbDefaultPage.Items.Add(new ComboBoxItem { Content = page.Name, Tag = page.Number });
        }

        private void SelectByPageNumber(ComboBox combo, byte pageNumber)
        {
            foreach (ComboBoxItem item in combo.Items)
            {
                if (item.Tag is byte n && n == pageNumber)
                {
                    combo.SelectedItem = item;
                    return;
                }
            }
            // Stored page isn't offered by this device — fall back to the first page AND correct the
            // backing setting, so it can't persist a page this device doesn't have. (SelectionChanged
            // is suppressed during Bind, so the setting is synced here directly.)
            if (combo.Items.Count > 0)
            {
                combo.SelectedIndex = 0;
                if (_settings != null && ((ComboBoxItem)combo.Items[0]).Tag is byte first)
                    _settings.ItmDefaultPage = first;
            }
        }

        private void CmbDefaultPage_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            if (cmbDefaultPage.SelectedItem is ComboBoxItem selected && selected.Tag is byte pageNumber)
            {
                _settings.ItmDefaultPage = pageNumber;
                UpdateItmHelp();
                SettingsChanged?.Invoke();
            }
        }

        // The line under each ITM part says what its current setting does.
        private void UpdateItmHelp()
        {
            string page = (cmbDefaultPage.SelectedItem as ComboBoxItem)?.Content as string;
            txtDefaultPageHelp.Text = page == null ? "" : "Each game starts on the " + page + " page.";

            string lap = chkShowLapTotal.IsChecked == true ? "Lap 5 / 34" : "Lap 5";
            string position = chkShowPositionTotal.IsChecked == true ? "P3 / 20" : "P3";
            txtTotalsHelp.Text = "Reads " + lap + " and " + position
                + (chkShowClassPosition.IsChecked == true ? " (in class, in multi-class races)" : "")
                + ". Turn a total off for games that don't report it.";

            txtKeepOnHelp.Text = "Switches ITM back on if other software switches it off during a game, or in the first seconds after a wheel is attached or Fanatec's software starts"
                + (chkKeepOnDuringGame.IsChecked == true
                    ? ", up to " + ItmLifecycleController.DefaultKeepOnMaxRestores + " times in "
                        + (ItmLifecycleController.DefaultKeepOnWindowMs / 1000) + " seconds."
                    : ". Most setups don't need this.");
        }

        private static string SelectedTag(ComboBox combo) =>
            (combo.SelectedItem as ComboBoxItem)?.Tag as string;
    }
}
