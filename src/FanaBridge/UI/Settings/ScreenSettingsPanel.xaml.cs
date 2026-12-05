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
        private static readonly (string Label, int Minutes)[] IdleTimeoutChoices =
        {
            ("1 minute", 1),
            ("5 minutes", 5),
            ("15 minutes", 15),
            ("1 hour", 60),
            ("Never", 0),
        };

        // What the display is for; the second list then says which one.
        private const string KindDisabled = "Disabled";
        private const string KindTelemetry = "Telemetry";
        private const string KindScreen = "Screen";

        private DisplaySettings _settings;
        private bool _suppressEvents;
        private bool _logoOptions;

        // The choice to return to when the first list comes back to a kind.
        private string _lastTelemetryMode = DisplaySettings.DefaultMode;
        private string _lastScreenMode = DisplaySettings.ModeLogo;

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
            bool isItm = displayType == DisplayType.Itm;
            _logoOptions = displayType == DisplayType.Basic && hasLogoScreens;

            // A stored value this wheel cannot show is left as stored: the lists
            // show what the display does instead, and only a choice made here
            // replaces it.
            string storedMode = _settings.DisplayMode ?? DisplaySettings.DefaultMode;
            string kind = KindOf(storedMode);
            PopulateDisplayKinds();
            SelectByTag(cmbDisplayKind, kind);
            PopulateDisplayModes(kind);
            if (SelectByTag(cmbDisplayMode, storedMode))
            {
                if (kind == KindTelemetry) _lastTelemetryMode = storedMode;
                else if (kind == KindScreen) _lastScreenMode = storedMode;
            }
            else if (cmbDisplayMode.Items.Count > 0)
            {
                cmbDisplayMode.SelectedIndex = 0;
            }

            PopulateIdleDisplayModes();
            if (!SelectByTag(cmbIdleDisplayMode, _settings.IdleDisplayMode ?? DisplaySettings.DefaultIdleMode))
                SelectByTag(cmbIdleDisplayMode, DisplaySettings.DefaultIdleMode);

            PopulateIdleTimeouts(_settings.IdleDisplayMinutes);
            SelectByIntTag(cmbIdleDisplayMinutes, _settings.IdleDisplayMinutes);

            chkEnableItm.IsChecked = _settings.ItmEnabled;
            chkShowLapTotal.IsChecked = _settings.ItmShowLapTotal;
            chkShowPositionTotal.IsChecked = _settings.ItmShowPositionTotal;

            // Default-page choices depend on the display device (e.g. Bentley has fewer pages).
            PopulateDefaultPages(itmDeviceId);
            SelectByPageNumber(cmbDefaultPage, _settings.ItmDefaultPage);

            borderItmInfo.Visibility = isItm ? Visibility.Visible : Visibility.Collapsed;
            sectionItmOptions.Visibility = isItm ? Visibility.Visible : Visibility.Collapsed;
            // The mode selector drives the simple 7-seg gear/speed — the only display on
            // basic wheels, and the optional legacy page on an ITM OLED. Shown in both
            // cases, but titled "Legacy Display Mode" on ITM wheels.
            sectionDisplayMode.Title = isItm ? "Legacy Display Mode" : "Display Mode";
            sectionDisplayMode.Visibility = Visibility.Visible;

            UpdateItmEnabledState();   // grey out the ITM sub-options when the display is off
            UpdateDisplayModeRows();

            _suppressEvents = false;
        }

        private string KindOf(string displayMode)
        {
            switch (displayMode)
            {
                case DisplaySettings.ModeNone:
                    return KindDisabled;
                case DisplaySettings.ModeLogo:
                case DisplaySettings.ModeLogoInverted:
                    // Saved for a wheel that can show it; this one falls back to Gear.
                    return _logoOptions ? KindScreen : KindTelemetry;
                default:
                    return KindTelemetry;
            }
        }

        private void PopulateDisplayKinds()
        {
            cmbDisplayKind.Items.Clear();
            cmbDisplayKind.Items.Add(new ComboBoxItem { Content = "Disabled", Tag = KindDisabled });
            cmbDisplayKind.Items.Add(new ComboBoxItem { Content = "Telemetry", Tag = KindTelemetry });
            if (_logoOptions)
                cmbDisplayKind.Items.Add(new ComboBoxItem { Content = "Built-in screen", Tag = KindScreen });
        }

        private void PopulateDisplayModes(string kind)
        {
            cmbDisplayMode.Items.Clear();
            if (kind == KindTelemetry)
            {
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear", Tag = "Gear" });
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Speed", Tag = "Speed" });
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear + Speed", Tag = "GearAndSpeed" });
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear + Upshift Brackets", Tag = "GearUpshiftBrackets" });
            }
            else if (kind == KindScreen)
            {
                AddScreens(cmbDisplayMode);
            }
        }

        private void PopulateIdleDisplayModes()
        {
            cmbIdleDisplayMode.Items.Clear();
            cmbIdleDisplayMode.Items.Add(new ComboBoxItem { Content = "Blank", Tag = DisplaySettings.IdleModeBlank });
            if (_logoOptions)
                AddScreens(cmbIdleDisplayMode);
        }

        private static void AddScreens(ComboBox combo)
        {
            combo.Items.Add(new ComboBoxItem { Content = "Fanatec logo", Tag = DisplaySettings.ModeLogo });
            combo.Items.Add(new ComboBoxItem { Content = "Fanatec logo (inverted)", Tag = DisplaySettings.ModeLogoInverted });
        }

        private void PopulateIdleTimeouts(int stored)
        {
            cmbIdleDisplayMinutes.Items.Clear();
            bool listed = false;
            foreach (var choice in IdleTimeoutChoices)
            {
                cmbIdleDisplayMinutes.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Minutes });
                listed |= choice.Minutes == stored;
            }

            // A limit set by hand in the settings file stays selectable.
            if (!listed)
                cmbIdleDisplayMinutes.Items.Add(new ComboBoxItem { Content = stored + " minutes", Tag = stored });
        }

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
            return false;
        }

        private static bool SelectByIntTag(ComboBox combo, int value)
        {
            foreach (ComboBoxItem item in combo.Items)
            {
                if (item.Tag is int n && n == value)
                {
                    combo.SelectedItem = item;
                    return true;
                }
            }
            return false;
        }

        private void CmbDisplayKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;
            if (!(cmbDisplayKind.SelectedItem is ComboBoxItem selected)) return;

            string kind = (string)selected.Tag;
            string mode = kind == KindDisabled ? DisplaySettings.ModeNone
                : kind == KindScreen ? _lastScreenMode
                : _lastTelemetryMode;

            _suppressEvents = true;
            PopulateDisplayModes(kind);
            SelectByTag(cmbDisplayMode, mode);
            _suppressEvents = false;

            _settings.DisplayMode = mode;
            UpdateDisplayModeRows();
            SettingsChanged?.Invoke();
        }

        private void CmbDisplayMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            if (cmbDisplayMode.SelectedItem is ComboBoxItem selected)
            {
                string mode = (string)selected.Tag;
                if (SelectedTag(cmbDisplayKind) == KindScreen) _lastScreenMode = mode;
                else _lastTelemetryMode = mode;

                _settings.DisplayMode = mode;
                SettingsChanged?.Invoke();
            }
        }

        private void CmbIdleDisplayMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            if (cmbIdleDisplayMode.SelectedItem is ComboBoxItem selected)
            {
                _settings.IdleDisplayMode = (string)selected.Tag;
                UpdateDisplayModeRows();
                SettingsChanged?.Invoke();
            }
        }

        private void CmbIdleDisplayMinutes_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            if (cmbIdleDisplayMinutes.SelectedItem is ComboBoxItem selected && selected.Tag is int minutes)
            {
                _settings.IdleDisplayMinutes = minutes;
                SettingsChanged?.Invoke();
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

        // Shows only the rows that apply: the second list unless disabled, the
        // no-game choice for telemetry, and the time limit whenever a built-in
        // screen would be up with no game running.
        private void UpdateDisplayModeRows()
        {
            string kind = SelectedTag(cmbDisplayKind);
            string idleMode = SelectedTag(cmbIdleDisplayMode);

            bool idleRow = _logoOptions && kind == KindTelemetry;
            bool screenAtIdle = _logoOptions
                && (kind == KindScreen || (idleRow && idleMode != DisplaySettings.IdleModeBlank));

            cmbDisplayMode.Visibility = kind == KindDisabled ? Visibility.Collapsed : Visibility.Visible;
            panelIdleDisplay.Visibility = idleRow ? Visibility.Visible : Visibility.Collapsed;
            panelIdleTimeout.Visibility = screenAtIdle ? Visibility.Visible : Visibility.Collapsed;
            lblIdleTimeout.Text = kind == KindScreen ? "Without a game, blank after" : "Blank after";
        }
    }
}
