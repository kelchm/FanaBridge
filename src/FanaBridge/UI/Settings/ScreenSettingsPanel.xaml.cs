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

            // ITM displays are firmware-driven (pages chosen on the wheel), so they get
            // the ITM Display and Experimental sections. Built-in screens are offered
            // only on basic OLED displays.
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

            bool idleScreen = _logoOptions && IsScreen(_settings.IdleDisplayMode);
            _lastIdleScreen = idleScreen ? _settings.IdleDisplayMode : DisplaySettings.ModeLogo;

            chkDisplayInGame.Content = _isItm
                ? "Show gear and speed on the legacy page"
                : "Use the display while a game is running";
            chkDisplayInGame.IsChecked = inGame;
            FillModes();
            SelectByTag(cmbDisplayMode, _lastMode);
            cmbDisplayMode.IsEnabled = inGame;

            chkIdleScreen.IsChecked = idleScreen;
            cmbIdleDisplayMode.Items.Clear();
            AddScreens(cmbIdleDisplayMode);
            SelectByTag(cmbIdleDisplayMode, _lastIdleScreen);
            FillIdleTimeouts(_settings.IdleDisplayMinutes);
            cmbIdleDisplayMode.IsEnabled = idleScreen;
            cmbIdleDisplayMinutes.IsEnabled = idleScreen;

            chkEnableItm.IsChecked = _settings.ItmEnabled;
            chkKeepOnDuringGame.IsChecked = _settings.ItmKeepOnDuringGame;
            chkShowLapTotal.IsChecked = _settings.ItmShowLapTotal;
            chkShowPositionTotal.IsChecked = _settings.ItmShowPositionTotal;
            chkShowClassPosition.IsChecked = _settings.ItmShowClassPosition;

            // Default-page choices depend on the display device (e.g. Bentley has fewer pages).
            PopulateDefaultPages(itmDeviceId);
            SelectByPageNumber(cmbDefaultPage, _settings.ItmDefaultPage);

            sectionItmOptions.Visibility = _isItm ? Visibility.Visible : Visibility.Collapsed;
            sectionExperimental.Visibility = _isItm ? Visibility.Visible : Visibility.Collapsed;
            // The mode selector drives the simple 7-seg gear/speed — the only display on
            // basic wheels, and the optional legacy page on an ITM OLED. Shown in both
            // cases, but titled "Legacy Page" on ITM wheels.
            sectionDisplayMode.Title = _isItm ? "Legacy Page" : "Display Mode";
            sectionDisplayMode.Visibility = Visibility.Visible;
            panelIdleDisplay.Visibility = _logoOptions ? Visibility.Visible : Visibility.Collapsed;

            UpdateItmEnabledState();   // grey out the ITM sub-options when the display is off
            UpdateItmHelp();
            UpdateHelp();

            _suppressEvents = false;
        }

        private static bool IsScreen(string mode) =>
            mode == DisplaySettings.ModeLogo || mode == DisplaySettings.ModeLogoInverted;

        private static bool IsTelemetryMode(string mode) =>
            mode == "Gear" || mode == "Speed" || mode == "GearAndSpeed" || mode == "GearUpshiftBrackets";

        // The in-game list: the telemetry modes, then the built-in screens on a
        // wheel that has them, each group under its own heading.
        private void FillModes()
        {
            cmbDisplayMode.Items.Clear();
            if (_logoOptions)
                cmbDisplayMode.Items.Add(GroupHeading("Telemetry"));
            cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear", Tag = "Gear" });
            cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Speed", Tag = "Speed" });
            cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear + Speed", Tag = "GearAndSpeed" });
            cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear + Upshift Brackets", Tag = "GearUpshiftBrackets" });
            if (_logoOptions)
            {
                cmbDisplayMode.Items.Add(GroupHeading("Built-in screen"));
                AddScreens(cmbDisplayMode);
            }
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
            if (inGame)
                txtDisplayInGameHelp.Text = "Shows " + Says(SelectedTag(cmbDisplayMode)) + ".";
            else if (_isItm)
                txtDisplayInGameHelp.Text = "FanaBridge writes nothing to the legacy page.";
            else
                txtDisplayInGameHelp.Text = "FanaBridge writes nothing during a game, so other software can use the display.";

            if (chkIdleScreen.IsChecked != true)
            {
                txtIdleHelp.Text = inGame
                    ? "The display is blanked when a game ends."
                    : "With both off, FanaBridge never writes to this display.";
                return;
            }

            string screen = Says(SelectedTag(cmbIdleDisplayMode));
            int minutes = (cmbIdleDisplayMinutes.SelectedItem as ComboBoxItem)?.Tag as int? ?? 0;
            txtIdleHelp.Text = minutes <= 0
                ? "Shows " + screen + " whenever no game is running."
                : "Shows " + screen + " for the first " + Span(minutes) + " without a game, then blanks the display.";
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
            _settings.DisplayMode = on ? _lastMode : DisplaySettings.ModeNone;
            cmbDisplayMode.IsEnabled = on;
            UpdateHelp();
            SettingsChanged?.Invoke();
        }

        private void CmbDisplayMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            string mode = SelectedTag(cmbDisplayMode);
            if (mode == null) return;

            _lastMode = mode;
            _settings.DisplayMode = mode;
            UpdateHelp();
            SettingsChanged?.Invoke();
        }

        private void IdleScreen_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            bool on = chkIdleScreen.IsChecked == true;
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

            _settings.ItmEnabled = chkEnableItm.IsChecked == true;
            _settings.ItmKeepOnDuringGame = chkKeepOnDuringGame.IsChecked == true;
            _settings.ItmShowLapTotal = chkShowLapTotal.IsChecked == true;
            _settings.ItmShowPositionTotal = chkShowPositionTotal.IsChecked == true;
            _settings.ItmShowClassPosition = chkShowClassPosition.IsChecked == true;
            UpdateItmEnabledState();   // enabling/disabling ITM greys the dependent options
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

        // Grey out everything that depends on the ITM display when it is off — none of
        // it has any effect until ITM is turned back on.
        private void UpdateItmEnabledState()
        {
            bool on = chkEnableItm.IsChecked == true;
            panelItmOptions.IsEnabled = on;
            chkKeepOnDuringGame.IsEnabled = on;
        }

        // The line under each ITM part says what its current setting does.
        private void UpdateItmHelp()
        {
            txtItmHelp.Text = chkEnableItm.IsChecked == true
                ? "Live telemetry on the wheel's pages. Switch between them with the wheel's display button or a SimHub control."
                : "FanaBridge switches the ITM display off.";

            string page = (cmbDefaultPage.SelectedItem as ComboBoxItem)?.Content as string;
            txtDefaultPageHelp.Text = page == null ? "" : "Each game starts on the " + page + " page.";

            string lap = chkShowLapTotal.IsChecked == true ? "Lap 5 / 34" : "Lap 5";
            string position = chkShowPositionTotal.IsChecked == true ? "P3 / 20" : "P3";
            txtTotalsHelp.Text = "Reads " + lap + " and " + position
                + (chkShowClassPosition.IsChecked == true ? " (in class, in multi-class races)" : "")
                + ". Turn a total off for games that don't report it.";

            txtKeepOnHelp.Text = chkKeepOnDuringGame.IsChecked == true
                ? "During a game, a drop to the basic gear view is undone, up to "
                    + ItmLifecycleController.DefaultKeepOnMaxRestores + " times in "
                    + (ItmLifecycleController.DefaultKeepOnWindowMs / 1000) + " seconds. "
                    + "That includes picking Legacy with the wheel's button; use a SimHub control to go there instead."
                : "Most setups don't need this. Turn it on if the display drops to the basic gear view during a game.";
        }

        private static string SelectedTag(ComboBox combo) =>
            (combo.SelectedItem as ComboBoxItem)?.Tag as string;
    }
}
