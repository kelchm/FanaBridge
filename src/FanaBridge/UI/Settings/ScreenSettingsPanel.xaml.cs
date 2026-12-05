using System;
using System.Windows;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Display.Catalog;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Display;

namespace FanaBridge.UI.Settings
{
    public partial class ScreenSettingsPanel : UserControl
    {
        // Minutes offered for the no-game time limit; 0 is no limit.
        private static readonly int[] IdleTimeoutChoices = { 1, 5, 15, 60, 0 };

        // What the display is for; the list beside it then says which one.
        private const string KindDisabled = "Disabled";
        private const string KindTelemetry = "Telemetry";
        private const string KindScreen = "Screen";
        private const string KindBlank = "Blank";

        private const string NotApplicable = "\u2014";

        private DisplaySettings _settings;
        private bool _suppressEvents;
        private bool _logoOptions;
        private bool _isItm;

        // The choice each list returns to when its kind is picked again.
        private string _lastTelemetryMode = DisplaySettings.DefaultMode;
        private string _lastScreenMode = DisplaySettings.ModeLogo;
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
            // the info banner plus the ITM Options section. Built-in screens are
            // offered only on basic OLED displays.
            _isItm = displayType == DisplayType.Itm;
            _logoOptions = displayType == DisplayType.Basic && hasLogoScreens;

            // A stored value this wheel cannot show is left as stored: the lists
            // show what the display does instead, and only a choice made here
            // replaces it.
            string storedMode = _settings.DisplayMode ?? DisplaySettings.DefaultMode;
            string kind = KindOf(storedMode);
            if (kind == KindScreen) _lastScreenMode = storedMode;
            else if (kind == KindTelemetry && IsTelemetryMode(storedMode)) _lastTelemetryMode = storedMode;

            bool idleScreen = _logoOptions && IsScreen(_settings.IdleDisplayMode);
            if (idleScreen) _lastIdleScreen = _settings.IdleDisplayMode;

            cmbDisplayKind.Items.Clear();
            cmbDisplayKind.Items.Add(new ComboBoxItem { Content = "Disabled", Tag = KindDisabled });
            cmbDisplayKind.Items.Add(new ComboBoxItem { Content = "Telemetry", Tag = KindTelemetry });
            if (_logoOptions)
                cmbDisplayKind.Items.Add(new ComboBoxItem { Content = "Built-in screen", Tag = KindScreen });
            SelectByTag(cmbDisplayKind, kind);

            cmbIdleKind.Items.Clear();
            cmbIdleKind.Items.Add(new ComboBoxItem { Content = "Blank", Tag = KindBlank });
            cmbIdleKind.Items.Add(new ComboBoxItem { Content = "Built-in screen", Tag = KindScreen });
            SelectByTag(cmbIdleKind, idleScreen ? KindScreen : KindBlank);

            chkEnableItm.IsChecked = _settings.ItmEnabled;
            chkShowLapTotal.IsChecked = _settings.ItmShowLapTotal;
            chkShowPositionTotal.IsChecked = _settings.ItmShowPositionTotal;

            // Default-page choices depend on the display device (e.g. Bentley has fewer pages).
            PopulateDefaultPages(itmDeviceId);
            SelectByPageNumber(cmbDefaultPage, _settings.ItmDefaultPage);

            borderItmInfo.Visibility = _isItm ? Visibility.Visible : Visibility.Collapsed;
            sectionItmOptions.Visibility = _isItm ? Visibility.Visible : Visibility.Collapsed;
            // The mode selector drives the simple 7-seg gear/speed — the only display on
            // basic wheels, and the optional legacy page on an ITM OLED. Shown in both
            // cases, but titled "Legacy Display Mode" on ITM wheels.
            sectionDisplayMode.Title = _isItm ? "Legacy Display Mode" : "Display Mode";
            sectionDisplayMode.Visibility = Visibility.Visible;
            panelIdleDisplay.Visibility = _logoOptions ? Visibility.Visible : Visibility.Collapsed;
            // The ITM banner already says what the legacy page does.
            borderDisplayExplainer.Visibility = _isItm ? Visibility.Collapsed : Visibility.Visible;

            UpdateItmEnabledState();   // grey out the ITM sub-options when the display is off
            RefreshDependentLists();

            _suppressEvents = false;
        }

        private string KindOf(string displayMode)
        {
            if (displayMode == DisplaySettings.ModeNone)
                return KindDisabled;
            // A screen saved for a wheel that can show it; this one falls back to Gear.
            return _logoOptions && IsScreen(displayMode) ? KindScreen : KindTelemetry;
        }

        private static bool IsScreen(string mode) =>
            mode == DisplaySettings.ModeLogo || mode == DisplaySettings.ModeLogoInverted;

        private static bool IsTelemetryMode(string mode) =>
            mode == "Gear" || mode == "Speed" || mode == "GearAndSpeed" || mode == "GearUpshiftBrackets";

        // Fills the lists that depend on the "what kind" choice beside them. One
        // that does not apply keeps its place, disabled, instead of disappearing.
        private void RefreshDependentLists()
        {
            bool suppressed = _suppressEvents;
            _suppressEvents = true;

            string kind = SelectedTag(cmbDisplayKind);
            if (kind == KindDisabled)
            {
                ShowNotApplicable(cmbDisplayMode);
            }
            else if (kind == KindScreen)
            {
                ShowScreens(cmbDisplayMode, _lastScreenMode);
            }
            else
            {
                cmbDisplayMode.Items.Clear();
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear", Tag = "Gear" });
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Speed", Tag = "Speed" });
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear + Speed", Tag = "GearAndSpeed" });
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear + Upshift Brackets", Tag = "GearUpshiftBrackets" });
                SelectByTag(cmbDisplayMode, _lastTelemetryMode);
                cmbDisplayMode.IsEnabled = true;
            }

            if (_logoOptions && SelectedTag(cmbIdleKind) == KindScreen)
            {
                ShowScreens(cmbIdleDisplayMode, _lastIdleScreen);
                ShowIdleTimeouts(_settings.IdleDisplayMinutes);
            }
            else
            {
                ShowNotApplicable(cmbIdleDisplayMode);
                ShowNotApplicable(cmbIdleDisplayMinutes);
            }

            UpdateExplainer();
            _suppressEvents = suppressed;
        }

        private static void ShowNotApplicable(ComboBox combo)
        {
            combo.Items.Clear();
            combo.Items.Add(new ComboBoxItem { Content = NotApplicable });
            combo.SelectedIndex = 0;
            combo.IsEnabled = false;
        }

        private static void ShowScreens(ComboBox combo, string selected)
        {
            combo.Items.Clear();
            combo.Items.Add(new ComboBoxItem { Content = "Fanatec logo", Tag = DisplaySettings.ModeLogo });
            combo.Items.Add(new ComboBoxItem { Content = "Fanatec logo (inverted)", Tag = DisplaySettings.ModeLogoInverted });
            SelectByTag(combo, selected);
            combo.IsEnabled = true;
        }

        private void ShowIdleTimeouts(int stored)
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
            cmbIdleDisplayMinutes.IsEnabled = true;
        }

        private static string LimitLabel(int minutes) =>
            minutes == 0 ? "Don't blank" : "Blank after " + Span(minutes);

        private static string Span(int minutes) =>
            minutes == 1 ? "1 minute" : minutes == 60 ? "1 hour" : minutes + " minutes";

        private static bool SelectByTag(ComboBox combo, string tag)
        {
            foreach (ComboBoxItem item in combo.Items)
            {
                if ((string)item.Tag == tag)
                {
                    combo.SelectedItem = item;
                    return true;
                }
            }
            if (combo.Items.Count > 0)
                combo.SelectedIndex = 0;
            return false;
        }

        private void CmbDisplayKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            string kind = SelectedTag(cmbDisplayKind);
            if (kind == null) return;

            _settings.DisplayMode = kind == KindDisabled ? DisplaySettings.ModeNone
                : kind == KindScreen ? _lastScreenMode
                : _lastTelemetryMode;
            RefreshDependentLists();
            SettingsChanged?.Invoke();
        }

        private void CmbDisplayMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            string mode = SelectedTag(cmbDisplayMode);
            if (mode == null) return;

            if (SelectedTag(cmbDisplayKind) == KindScreen) _lastScreenMode = mode;
            else _lastTelemetryMode = mode;

            _settings.DisplayMode = mode;
            UpdateExplainer();
            SettingsChanged?.Invoke();
        }

        private void CmbIdleKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            string kind = SelectedTag(cmbIdleKind);
            if (kind == null) return;

            _settings.IdleDisplayMode = kind == KindScreen ? _lastIdleScreen : DisplaySettings.IdleModeBlank;
            RefreshDependentLists();
            SettingsChanged?.Invoke();
        }

        private void CmbIdleDisplayMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            string screen = SelectedTag(cmbIdleDisplayMode);
            if (screen == null) return;

            _lastIdleScreen = screen;
            _settings.IdleDisplayMode = screen;
            UpdateExplainer();
            SettingsChanged?.Invoke();
        }

        private void CmbIdleDisplayMinutes_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            if (cmbIdleDisplayMinutes.SelectedItem is ComboBoxItem selected && selected.Tag is int minutes)
            {
                _settings.IdleDisplayMinutes = minutes;
                UpdateExplainer();
                SettingsChanged?.Invoke();
            }
        }

        // Says in a sentence or two what the lists above add up to.
        private void UpdateExplainer()
        {
            string idleScreen = _logoOptions && SelectedTag(cmbIdleKind) == KindScreen
                ? SelectedTag(cmbIdleDisplayMode)
                : null;
            int minutes = (cmbIdleDisplayMinutes.SelectedItem as ComboBoxItem)?.Tag as int? ?? 0;

            runDisplayExplainer.Text = Explain(
                SelectedTag(cmbDisplayKind), SelectedTag(cmbDisplayMode), idleScreen, minutes);
        }

        private static string Explain(string kind, string mode, string idleScreen, int minutes)
        {
            bool noLimit = minutes <= 0;
            string limit = noLimit
                ? "It stays up until the next game."
                : "After " + Span(minutes) + " without a game the display is blanked.";

            if (kind == KindScreen && idleScreen != null && mode == idleScreen)
            {
                return noLimit
                    ? "Shows " + Says(mode) + " all the time."
                    : "Shows " + Says(mode) + " whether or not a game is running. " + limit;
            }

            if (kind == KindDisabled)
            {
                return idleScreen == null
                    ? "FanaBridge never writes to this display, so other software can use it."
                    : "FanaBridge leaves this display alone while a game is running, so other software can use it. "
                        + "When no game is running it shows " + Says(idleScreen) + ". " + limit;
            }

            return "Shows " + Says(mode) + " while a game is running. "
                + (idleScreen == null
                    ? "When the game ends the display is blanked."
                    : "When no game is running it shows " + Says(idleScreen) + ". " + limit);
        }

        private static string Says(string mode)
        {
            switch (mode)
            {
                case "Speed": return "the speed";
                case "GearAndSpeed": return "the speed, and the gear after each shift";
                case "GearUpshiftBrackets": return "the gear, with brackets when it is time to shift up";
                case DisplaySettings.ModeLogo: return "the Fanatec logo";
                case DisplaySettings.ModeLogoInverted: return "the inverted Fanatec logo";
                default: return "the gear";
            }
        }

        private void ItmOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            _settings.ItmEnabled = chkEnableItm.IsChecked == true;
            _settings.ItmShowLapTotal = chkShowLapTotal.IsChecked == true;
            _settings.ItmShowPositionTotal = chkShowPositionTotal.IsChecked == true;
            UpdateItmEnabledState();   // enabling/disabling ITM greys the dependent options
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
                SettingsChanged?.Invoke();
            }
        }

        // Grey out the ITM sub-options (default page, totals) when the display is disabled —
        // they have no effect until ITM is turned back on.
        private void UpdateItmEnabledState()
        {
            bool on = chkEnableItm.IsChecked == true;
            panelDefaultPage.IsEnabled = on;
            panelTotals.IsEnabled = on;
        }

        private static string SelectedTag(ComboBox combo) =>
            (combo.SelectedItem as ComboBoxItem)?.Tag as string;
    }
}
