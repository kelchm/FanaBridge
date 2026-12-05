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

        private DisplaySettings _settings;
        private bool _suppressEvents;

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
            // the info banner plus the ITM Options section. Built-in logo screens are
            // offered only on basic OLED displays.
            bool isItm = displayType == DisplayType.Itm;
            bool showLogoOptions = displayType == DisplayType.Basic && hasLogoScreens;

            // A stored value this wheel cannot show is left as stored: the lists
            // show what the display does instead, and only a choice made here
            // replaces it.
            PopulateDisplayModes(showLogoOptions);
            if (!SelectByTag(cmbDisplayMode, _settings.DisplayMode ?? DisplaySettings.DefaultMode))
                SelectByTag(cmbDisplayMode, DisplaySettings.DefaultMode);

            PopulateIdleDisplayModes(showLogoOptions);
            if (!SelectByTag(cmbIdleDisplayMode, _settings.IdleDisplayMode ?? DisplaySettings.DefaultIdleMode))
                SelectByTag(cmbIdleDisplayMode, DisplaySettings.DefaultIdleMode);

            PopulateIdleTimeouts(_settings.IdleDisplayMinutes);
            SelectByIntTag(cmbIdleDisplayMinutes, _settings.IdleDisplayMinutes);

            lblDisplayMode.Visibility = showLogoOptions ? Visibility.Visible : Visibility.Collapsed;
            panelIdleDisplay.Visibility = showLogoOptions ? Visibility.Visible : Visibility.Collapsed;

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
            UpdateIdleTimeoutEnabledState();

            _suppressEvents = false;
        }

        private void PopulateDisplayModes(bool includeLogos)
        {
            cmbDisplayMode.Items.Clear();
            cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "None", Tag = DisplaySettings.ModeNone });
            cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear", Tag = "Gear" });
            cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Speed", Tag = "Speed" });
            cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear + Speed", Tag = "GearAndSpeed" });
            cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Gear + Upshift Brackets", Tag = "GearUpshiftBrackets" });
            if (includeLogos)
            {
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Fanatec logo", Tag = DisplaySettings.ModeLogo });
                cmbDisplayMode.Items.Add(new ComboBoxItem { Content = "Fanatec logo (inverted)", Tag = DisplaySettings.ModeLogoInverted });
            }
        }

        private void PopulateIdleDisplayModes(bool includeLogos)
        {
            cmbIdleDisplayMode.Items.Clear();
            cmbIdleDisplayMode.Items.Add(new ComboBoxItem { Content = "Off", Tag = DisplaySettings.IdleModeOff });
            if (includeLogos)
            {
                cmbIdleDisplayMode.Items.Add(new ComboBoxItem { Content = "Fanatec logo", Tag = DisplaySettings.IdleModeLogo });
                cmbIdleDisplayMode.Items.Add(new ComboBoxItem { Content = "Fanatec logo (inverted)", Tag = DisplaySettings.IdleModeLogoInverted });
            }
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

        private void CmbDisplayMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            if (cmbDisplayMode.SelectedItem is ComboBoxItem selected)
            {
                _settings.DisplayMode = (string)selected.Tag;
                SettingsChanged?.Invoke();
            }
        }

        private void CmbIdleDisplayMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            if (cmbIdleDisplayMode.SelectedItem is ComboBoxItem selected)
            {
                _settings.IdleDisplayMode = (string)selected.Tag;
                UpdateIdleTimeoutEnabledState();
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

        private void UpdateIdleTimeoutEnabledState()
        {
            string idleMode = (cmbIdleDisplayMode.SelectedItem as ComboBoxItem)?.Tag as string
                ?? DisplaySettings.DefaultIdleMode;
            panelIdleTimeout.IsEnabled = idleMode != DisplaySettings.IdleModeOff;
        }
    }
}
