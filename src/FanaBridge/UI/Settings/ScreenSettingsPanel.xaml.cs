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

        // What the display shows in a game, other than nothing; on ITM devices, what the
        // Basic mode shows. And what the no-game list shows where it counts.
        private string _lastMode = DisplaySettings.DefaultMode;
        private string _idleChoice = DisplaySettings.IdleModeBlank;

        // ITM devices: the in-game list picks one of these modes. Whether the Legacy page is
        // drawn on only counts in the ITM mode, and is remembered while another is picked.
        private const string ModeItm = "Itm";
        private const string ModeBasic = "Basic";
        private string _itmMode = ModeItm;
        private bool _legacyPage = true;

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
            _lastMode = IsTelemetryMode(storedMode) || (_logoOptions && IsScreen(storedMode))
                ? storedMode
                : DisplaySettings.DefaultMode;

            string idle = _settings.IdleDisplayMode;
            _idleChoice = (_isItm && idle == DisplaySettings.IdleModeItmPage) || (_logoOptions && IsScreen(idle))
                ? idle
                : DisplaySettings.IdleModeBlank;

            string shown;
            if (_isItm)
            {
                // ITM on is the ITM mode, where the stored mode says whether the Legacy
                // page is drawn on. ITM off with a mode stored is Basic, and with
                // "None" nothing is in use.
                bool drawsBasic = storedMode != DisplaySettings.ModeNone;
                _itmMode = _settings.ItmEnabled ? ModeItm : drawsBasic ? ModeBasic : DisplaySettings.ModeNone;
                _legacyPage = !_settings.ItmEnabled || drawsBasic;
                shown = _itmMode;
            }
            else
                shown = storedMode == DisplaySettings.ModeNone ? DisplaySettings.ModeNone : _lastMode;

            FillModes();
            SelectByTag(cmbDisplayMode, shown);

            cmbBasicMode.Items.Clear();
            AddTelemetry(cmbBasicMode);
            cmbBasicMode.Items.Add(new Separator());
            cmbBasicMode.Items.Add(new ComboBoxItem { Content = "Nothing", Tag = DisplaySettings.ModeNone });

            FillIdleChoices();
            FillIdleTimeouts(_settings.IdleDisplayMinutes);

            chkKeepOnDuringGame.IsChecked = _settings.ItmKeepOnDuringGame;
            chkShowLapTotal.IsChecked = _settings.ItmShowLapTotal;
            chkShowPositionTotal.IsChecked = _settings.ItmShowPositionTotal;
            chkShowClassPosition.IsChecked = _settings.ItmShowClassPosition;

            // Default-page choices depend on the display device (e.g. Bentley has fewer pages).
            PopulateDefaultPages(itmDeviceId);
            SelectByPageNumber(cmbDefaultPage, _settings.ItmDefaultPage);

            sectionItmOptions.Visibility = _isItm ? Visibility.Visible : Visibility.Collapsed;
            sectionBasic.Visibility = _isItm ? Visibility.Visible : Visibility.Collapsed;

            UpdateItmModeState();
            UpdateIdleState();
            UpdateItmHelp();
            UpdateHelp();

            _suppressEvents = false;
        }

        private static bool IsScreen(string mode) =>
            mode == DisplaySettings.ModeLogo || mode == DisplaySettings.ModeLogoInverted;

        private static bool IsTelemetryMode(string mode) =>
            mode == "Gear" || mode == "Speed" || mode == "GearAndSpeed" || mode == "GearUpshiftBrackets";

        // The in-game list. On an ITM device, the modes. Otherwise the telemetry modes,
        // then the built-in screens on a wheel that has them, each group under its own
        // heading. Last, leaving the display to other software.
        private void FillModes()
        {
            cmbDisplayMode.Items.Clear();
            if (_isItm)
            {
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "ITM", Tag = ModeItm });
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Basic (Legacy)", Tag = ModeBasic });
            }
            else
            {
                if (_logoOptions)
                    cmbDisplayMode.Items.Add(GroupHeading("Telemetry"));
                AddTelemetry(cmbDisplayMode);
                if (_logoOptions)
                {
                    cmbDisplayMode.Items.Add(GroupHeading("Built-in screen"));
                    AddScreens(cmbDisplayMode);
                }
            }
            cmbDisplayMode.Items.Add(new Separator());
            cmbDisplayMode.Items.Add(new ComboBoxItem
            {
                Content = "Nothing (leave it to other software)",
                Tag = DisplaySettings.ModeNone,
            });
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

        // The no-game list: the display off, and whatever this display can keep up.
        private void FillIdleChoices()
        {
            cmbIdleDisplayMode.Items.Clear();
            cmbIdleDisplayMode.Items.Add(new ComboBoxItem { Content = "Turn the display off", Tag = DisplaySettings.IdleModeBlank });
            if (_isItm)
                cmbIdleDisplayMode.Items.Add(new ComboBoxItem { Content = "Keep the ITM page up", Tag = DisplaySettings.IdleModeItmPage });
            if (_logoOptions)
            {
                cmbIdleDisplayMode.Items.Add(new ComboBoxItem { Content = "Show the Fanatec logo", Tag = DisplaySettings.IdleModeLogo });
                cmbIdleDisplayMode.Items.Add(new ComboBoxItem { Content = "Show the inverted Fanatec logo", Tag = DisplaySettings.IdleModeLogoInverted });
            }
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

        // The no-game list is shown where there is something to pick, and counts except on
        // an ITM device outside the ITM mode, where it shows the display off. The time limit
        // is beside a screen that stays up.
        private void UpdateIdleState()
        {
            bool counts = !_isItm || _itmMode == ModeItm;
            bool suppressed = _suppressEvents;
            _suppressEvents = true;
            SelectByTag(cmbIdleDisplayMode, counts ? _idleChoice : DisplaySettings.IdleModeBlank);
            _suppressEvents = suppressed;

            cmbIdleDisplayMode.IsEnabled = counts;
            cmbIdleDisplayMode.Visibility = cmbIdleDisplayMode.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            cmbIdleDisplayMinutes.Visibility = counts && _idleChoice != DisplaySettings.IdleModeBlank
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        // The line under each part says what its current setting does.
        private void UpdateHelp()
        {
            if (_isItm)
            {
                UpdateItmModeHelp();
                return;
            }

            bool inGame = SelectedTag(cmbDisplayMode) != DisplaySettings.ModeNone;
            txtDisplayInGameHelp.Text = inGame
                ? "Shows " + Says(SelectedTag(cmbDisplayMode)) + "."
                : "FanaBridge writes nothing during a game, so other software can use the display.";

            if (_idleChoice == DisplaySettings.IdleModeBlank)
                txtIdleHelp.Text = inGame
                    ? "Turns the display off when a game ends."
                    : "With both off, FanaBridge never writes to this display.";
            else
                txtIdleHelp.Text = ShowsWithoutAGame(Says(_idleChoice), "turns the display off.");
        }

        // What a screen kept up with no game does: shows, for its time limit, then ends.
        private string ShowsWithoutAGame(string screen, string then)
        {
            int minutes = (cmbIdleDisplayMinutes.SelectedItem as ComboBoxItem)?.Tag as int? ?? 0;
            return minutes <= 0
                ? "Shows " + screen + " whenever no game is running."
                : "Shows " + screen + " for the first " + Span(minutes) + " without a game, then " + then;
        }

        private void UpdateItmModeHelp()
        {
            const string comesBack = "ITM comes back on the Starting Page when a game starts.";
            bool itm = _itmMode == ModeItm;
            if (_itmMode == DisplaySettings.ModeNone)
                txtDisplayInGameHelp.Text = "FanaBridge switches ITM off and leaves the display alone, so other software can use it.";
            else if (itm)
                txtDisplayInGameHelp.Text = "Shows live telemetry on the ITM pages. "
                    + "Change page with the wheel's display button or a SimHub control.";
            else
                txtDisplayInGameHelp.Text = "Switches ITM off and shows " + Says(_lastMode) + ".";

            if (_itmMode == DisplaySettings.ModeNone)
                txtIdleHelp.Text = "FanaBridge writes nothing to the display.";
            else if (!itm)
                txtIdleHelp.Text = "Turns the display off when a game ends.";
            else if (_idleChoice == DisplaySettings.IdleModeBlank)
                txtIdleHelp.Text = "Turns the display off when a game ends. " + comesBack;
            else
                txtIdleHelp.Text = ShowsWithoutAGame(Says(DisplaySettings.IdleModeItmPage),
                    "turns the display off. " + comesBack);

            if (itm)
                txtLegacyPageHelp.Text = _legacyPage
                    ? "The Legacy page, the last ITM page, shows this."
                    : "FanaBridge writes nothing to the Legacy page, the last ITM page.";
            else
                txtLegacyPageHelp.Text = _itmMode == ModeBasic
                    ? "Shown with ITM off."
                    : "Not used while FanaBridge leaves the display alone.";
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
            foreach (var entry in combo.Items)
            {
                if (entry is ComboBoxItem item && (string)item.Tag == tag)
                    combo.SelectedItem = item;
            }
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
                UpdateIdleState();
            }
            else
            {
                if (mode != DisplaySettings.ModeNone)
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
            bool itm = _itmMode == ModeItm;
            bool basic = _itmMode == ModeBasic;
            _settings.ItmEnabled = itm;
            _settings.DisplayMode = basic || (itm && _legacyPage) ? _lastMode : DisplaySettings.ModeNone;
            UpdateItmModeState();
        }

        // Each mode's settings stay in place, disabled while the mode is not in use. The Basic
        // list says what the Legacy page shows in the ITM mode, and what the display shows in
        // the Basic mode, where "Nothing" would be the in-game "Nothing".
        private void UpdateItmModeState()
        {
            if (!_isItm) return;

            bool itm = _itmMode == ModeItm;
            bool basicInUse = _itmMode == ModeBasic || (itm && _legacyPage);

            panelItmOptions.IsEnabled = itm;
            sectionItmOptions.Title = itm ? "ITM" : "ITM (not in use)";
            cmbBasicMode.IsEnabled = _itmMode != DisplaySettings.ModeNone;
            sectionBasic.Title = basicInUse ? "Basic (Legacy)" : "Basic (Legacy, not in use)";

            bool suppressed = _suppressEvents;
            _suppressEvents = true;
            foreach (var entry in cmbBasicMode.Items)
            {
                if (entry is ComboBoxItem item && (string)item.Tag == DisplaySettings.ModeNone)
                    item.IsEnabled = itm;
            }
            SelectByTag(cmbBasicMode, itm && !_legacyPage ? DisplaySettings.ModeNone : _lastMode);
            _suppressEvents = suppressed;
        }

        private void CmbBasicMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            string mode = SelectedTag(cmbBasicMode);
            if (mode == null) return;

            if (mode == DisplaySettings.ModeNone)
                _legacyPage = false;
            else
            {
                _lastMode = mode;
                if (_itmMode == ModeItm)
                    _legacyPage = true;
            }
            StoreItmMode();
            UpdateHelp();
            SettingsChanged?.Invoke();
        }

        private void CmbIdleDisplayMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            string choice = SelectedTag(cmbIdleDisplayMode);
            if (choice == null) return;

            _idleChoice = choice;
            _settings.IdleDisplayMode = choice;
            UpdateIdleState();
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
