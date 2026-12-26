using System;
using System.Windows;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Display.Catalog;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Display;
using FanaBridge.Settings;
using FanaBridge.UI.Devices;

namespace FanaBridge.UI.Settings
{
    /// <summary>
    /// The Screen tab. It keeps no settings of its own: it shows the device's
    /// stored display settings, and each choice made here asks the settings
    /// owner to change the settings that choice is about.
    /// </summary>
    public partial class ScreenSettingsPanel : UserControl
    {
        // Minutes offered for the no-game time limit; 0 is no limit.
        private static readonly int[] IdleTimeoutChoices = { 1, 5, 15, 60, 0 };

        private FanatecDeviceSettings _settings;

        // The stored settings the page was last filled from, or last left them as.
        // _needsRefresh is set whenever an edit commits something other than what
        // the page's controls expected, so a later refresh redraws even if the
        // owner returns to _shown before the dispatcher runs.
        private DisplaySettings _shown;
        private bool _needsRefresh;
        private bool _attached;
        private bool _suppressEvents;
        private bool _logoOptions;
        private bool _isItm;
        private byte _itmDeviceId;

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

        // ITM devices: the name of the host the device is attached through, where that doesn't
        // carry ITM, else null. The basic display is then shown in the ITM mode too. Nothing
        // stored changes.
        private Func<string> _readItmHeldBackBy = () => null;
        private string _itmHeldBackBy;

        private bool ItmHeldBack => _itmHeldBackBy != null;
        private bool ItmInUse => _itmMode == ModeItm && !ItmHeldBack;

        public ScreenSettingsPanel()
        {
            InitializeComponent();

            // The stored settings can be replaced while the page is open, by
            // SimHub applying another document or resetting the device, so the
            // page follows them while it is on screen. SimHub can build the tab
            // more than once, so that is attached on load and detached on unload.
            Loaded += (s, e) =>
            {
                if (_settings == null || _attached)
                    return;
                _attached = true;
                _settings.Changed += OnSettingsChanged;
                Refresh();
            };
            Unloaded += (s, e) =>
            {
                if (_attached)
                    _settings.Changed -= OnSettingsChanged;
                _attached = false;
            };
        }

        /// <summary>
        /// Binds the panel to the device's settings owner, and says what kind
        /// of display the device has. Call once after construction, before the
        /// panel is displayed.
        /// </summary>
        internal void Bind(FanatecDeviceSettings settings, DisplayType displayType = DisplayType.Basic,
            byte itmDeviceId = ItmEncoder.DefaultDeviceId,
            bool hasLogoScreens = false,
            Func<string> itmHeldBackBy = null,
            Func<FanatecPlugin> pluginResolver = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));

            // ITM devices pick a mode, ITM or Basic, and get a settings section for
            // each. Built-in screens are offered only on basic OLED displays.
            _isItm = displayType == DisplayType.Itm;
            _logoOptions = displayType == DisplayType.Basic && hasLogoScreens;
            _itmDeviceId = itmDeviceId;

            if (_isItm && itmHeldBackBy != null)
            {
                _readItmHeldBackBy = itmHeldBackBy;
                _itmHeldBackBy = itmHeldBackBy();
                _ = new PluginStateWatcher(this, pluginResolver, RefreshItmHeldBack);
            }

            Show(_settings.Current.Display);
        }

        private void RefreshItmHeldBack()
        {
            string by = _readItmHeldBackBy();
            if (by == _itmHeldBackBy)
                return;

            _itmHeldBackBy = by;
            UpdateItmModeState();
            UpdateIdleState();
            UpdateHelp();
        }

        private void ShowItmHeldBack()
        {
            noticeItmHeldBack.Visibility = ItmHeldBack ? Visibility.Visible : Visibility.Collapsed;
            if (!ItmHeldBack)
                return;

            string unsupported = "ITM isn't supported through an " + _itmHeldBackBy;
            if (_itmMode == ModeItm)
                txtItmHeldBack.Text = unsupported + ", so FanaBridge uses what you pick under Basic (Legacy) below instead. "
                    + "Your ITM settings are kept for when this wheel is on a Fanatec wheelbase.";
            else if (_itmMode == ModeBasic)
                txtItmHeldBack.Text = unsupported + ". Basic (Legacy) works normally.";
            else
                txtItmHeldBack.Text = unsupported + ". FanaBridge writes nothing to the display, as chosen.";
        }

        // Settings are committed on whichever thread changed them.
        private void OnSettingsChanged(object sender, EventArgs e) =>
            Dispatcher.BeginInvoke(new Action(Refresh));

        // Fills the page again when the stored settings are no longer the ones it
        // shows. A choice made here leaves them as shown, so it is not redrawn,
        // and what the page remembers between choices is kept.
        private void Refresh()
        {
            // One queued before the page left the screen has nothing to redraw;
            // the page catches up when it is shown again.
            if (_settings == null || !_attached)
                return;

            var stored = _settings.Current.Display;
            if (_needsRefresh || !stored.Equals(_shown))
                Show(stored);
        }

        // Asks the owner to make one change to the stored settings, whatever they
        // now are. If they were replaced since the page was filled, the result is
        // not what the page shows, so the page is marked stale for the refresh to
        // redraw — even if the owner returns to _shown before the refresh runs.
        private DisplaySettings Store(Func<DisplaySettings, DisplaySettings> edit)
        {
            var expected = edit(_shown);
            var stored = _settings.UpdateDisplay(edit);
            if (stored.Equals(expected) && !_needsRefresh)
                _shown = stored;
            else
                _needsRefresh = true;
            return stored;
        }

        private void Show(DisplaySettings stored)
        {
            _shown = stored;
            _needsRefresh = false;
            _suppressEvents = true;

            // A stored value this wheel cannot show is left as stored: the lists
            // show what the display does instead, and only a choice made here
            // replaces it.
            // "None" says nothing about the mode to go back to, so the one the page
            // remembers is kept when the page is filled again.
            string storedMode = stored.DisplayMode ?? DisplaySettings.DefaultMode;
            if (IsTelemetryMode(storedMode) || (_logoOptions && IsScreen(storedMode)))
                _lastMode = storedMode;
            else if (storedMode != DisplaySettings.ModeNone)
                _lastMode = DisplaySettings.DefaultMode;

            string idle = stored.IdleDisplayMode;
            _idleChoice = (_isItm && idle == DisplaySettings.IdleModeItmPage) || (_logoOptions && IsScreen(idle))
                ? idle
                : DisplaySettings.IdleModeBlank;

            string shown;
            if (_isItm)
            {
                // ITM on is the ITM mode, where the stored mode says whether the Legacy
                // page is drawn on. ITM off with a mode stored is Basic, and with
                // "None" nothing is in use. Outside the ITM mode nothing stored says
                // whether the Legacy page is drawn on, so what the page remembers is kept.
                bool drawsBasic = storedMode != DisplaySettings.ModeNone;
                _itmMode = stored.ItmEnabled ? ModeItm : drawsBasic ? ModeBasic : DisplaySettings.ModeNone;
                if (stored.ItmEnabled)
                    _legacyPage = drawsBasic;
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
            FillIdleTimeouts(stored.IdleDisplayMinutes);

            chkKeepOnDuringGame.IsChecked = stored.ItmKeepOnDuringGame;
            chkShowLapTotal.IsChecked = stored.ItmShowLapTotal;
            chkShowPositionTotal.IsChecked = stored.ItmShowPositionTotal;
            chkShowClassPosition.IsChecked = stored.ItmShowClassPosition;

            // Default-page choices depend on the display device (e.g. Bentley has fewer pages).
            PopulateDefaultPages(_itmDeviceId);
            SelectByPageNumber(cmbDefaultPage, stored.ItmDefaultPage);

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
            cmbIdleDisplayMode.Items.Add(new ComboBoxItem { Content = "Blank the display", Tag = DisplaySettings.IdleModeBlank });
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
        // an ITM device while ITM is not in use, where it shows the display off. The time limit
        // is beside a screen that stays up.
        private void UpdateIdleState()
        {
            bool counts = !_isItm || ItmInUse;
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
                    ? "Blanks the display when a game ends."
                    : "With both off, FanaBridge never writes to this display.";
            else
                txtIdleHelp.Text = ShowsWithoutAGame(Says(_idleChoice), "blanks the display.");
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
            ShowItmHeldBack();
            if (ItmHeldBack && _itmMode == ModeItm)
            {
                txtDisplayInGameHelp.Text = _legacyPage
                    ? "Instead of ITM, FanaBridge sends " + Says(_lastMode) + "."
                    : "FanaBridge writes nothing. Pick gear or speed under Basic (Legacy) to change that.";
                txtIdleHelp.Text = _legacyPage
                    ? "Blanks the display when a game ends."
                    : "FanaBridge writes nothing to the display.";
                txtLegacyPageHelp.Text = _legacyPage
                    ? "Used while ITM isn't available, and for the ITM Legacy page."
                    : "Nothing is written while ITM isn't available, or on the ITM Legacy page.";
                return;
            }

            const string comesBack = "ITM comes back on the Starting Page when a game starts.";
            bool itm = _itmMode == ModeItm;
            if (_itmMode == DisplaySettings.ModeNone)
                txtDisplayInGameHelp.Text = ItmHeldBack
                    ? "FanaBridge writes nothing during a game, so other software can use the display."
                    : "FanaBridge switches ITM off and leaves the display alone, so other software can use it.";
            else if (itm)
                txtDisplayInGameHelp.Text = "Shows live telemetry on the ITM pages. "
                    + "Change page with the wheel's display button or a SimHub control.";
            else
                txtDisplayInGameHelp.Text = (ItmHeldBack ? "Shows " : "Switches ITM off and shows ") + Says(_lastMode) + ".";

            if (_itmMode == DisplaySettings.ModeNone)
                txtIdleHelp.Text = "FanaBridge writes nothing to the display.";
            else if (!itm)
                txtIdleHelp.Text = "Blanks the display when a game ends.";
            else if (_idleChoice == DisplaySettings.IdleModeBlank)
                txtIdleHelp.Text = "Blanks the display when a game ends. " + comesBack;
            else
                txtIdleHelp.Text = ShowsWithoutAGame(Says(DisplaySettings.IdleModeItmPage),
                    "blanks the display. " + comesBack);

            if (itm)
                txtLegacyPageHelp.Text = _legacyPage
                    ? "Also used for the ITM Legacy page."
                    : "Nothing is written to the ITM Legacy page.";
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
                Store(d => d with { DisplayMode = mode });
            }
            UpdateHelp();
        }

        // ITM devices: ITM is on only in the ITM mode, and the stored display mode is
        // what the Basic display shows wherever it is in use, "None" where it is not.
        // Any telemetry mode already stored is preserved under the owner's lock so a
        // mode switch made before a refresh does not overwrite a newer mode with what
        // the page last showed.
        private void StoreItmMode()
        {
            bool itm = _itmMode == ModeItm;
            bool basic = _itmMode == ModeBasic;
            string fallback = _lastMode;
            bool legacyPage = _legacyPage;
            bool? leftItmWithLegacy = null;
            string observedTelemetry = null;
            Store(d =>
            {
                string current = d.DisplayMode ?? DisplaySettings.DefaultMode;
                observedTelemetry = IsTelemetryMode(current) ? current : null;

                if (itm && d.ItmEnabled)
                {
                    leftItmWithLegacy = null;
                    return d;
                }

                // Leaving ITM: remember whether the Legacy page was drawn on in what
                // was actually stored, not what the page last showed before a refresh.
                leftItmWithLegacy = !itm && d.ItmEnabled
                    ? current != DisplaySettings.ModeNone
                    : (bool?)null;

                string telemetry = observedTelemetry
                    ?? (current == DisplaySettings.ModeNone ? fallback : DisplaySettings.DefaultMode);
                string displayMode = basic || (itm && legacyPage) ? telemetry : DisplaySettings.ModeNone;
                return d with { ItmEnabled = itm, DisplayMode = displayMode };
            });
            if (observedTelemetry != null)
                _lastMode = observedTelemetry;
            if (leftItmWithLegacy.HasValue)
                _legacyPage = leftItmWithLegacy.Value;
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

            panelItmOptions.IsEnabled = ItmInUse;
            sectionItmOptions.Title = ItmInUse ? "ITM" : "ITM (not in use)";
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

            StoreBasicMode(mode);
            UpdateHelp();
        }

        // A pick in the Basic list is about the stored display mode only, never the ITM
        // switch. What it means depends on the mode the device is in, so that is read from
        // the settings as they are when the change is made, not from what the page shows:
        // "Nothing" is the Legacy page's choice, which only the ITM mode has, and a telemetry
        // mode applies wherever the Basic display is in use. If the device was put in another
        // mode since the page was filled and the pick no longer applies, nothing is stored
        // and the page's remembered choices are left alone.
        private void StoreBasicMode(string mode)
        {
            var stored = Store(d =>
            {
                bool basicInUse = d.ItmEnabled || d.DisplayMode != DisplaySettings.ModeNone;
                bool applies = mode == DisplaySettings.ModeNone ? d.ItmEnabled : basicInUse;
                return applies ? d with { DisplayMode = mode } : d;
            });

            bool applied = mode == DisplaySettings.ModeNone
                ? stored.ItmEnabled
                : stored.ItmEnabled || stored.DisplayMode != DisplaySettings.ModeNone;
            if (applied)
            {
                if (mode == DisplaySettings.ModeNone)
                    _legacyPage = false;
                else
                {
                    _lastMode = mode;
                    if (stored.ItmEnabled)
                        _legacyPage = true;
                }
            }
            UpdateItmModeState();
        }

        private void CmbIdleDisplayMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            string choice = SelectedTag(cmbIdleDisplayMode);
            if (choice == null) return;

            _idleChoice = choice;
            Store(d => d with { IdleDisplayMode = choice });
            UpdateIdleState();
            UpdateHelp();
        }

        private void CmbIdleDisplayMinutes_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            if (cmbIdleDisplayMinutes.SelectedItem is ComboBoxItem selected && selected.Tag is int minutes)
            {
                Store(d => d with { IdleDisplayMinutes = minutes });
                UpdateHelp();
            }
        }

        private void ItmOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            // Only the box that was clicked: the others may not have caught up
            // with settings that were replaced a moment ago.
            bool on = (sender as CheckBox)?.IsChecked == true;
            if (sender == chkKeepOnDuringGame)
                Store(d => d with { ItmKeepOnDuringGame = on });
            else if (sender == chkShowLapTotal)
                Store(d => d with { ItmShowLapTotal = on });
            else if (sender == chkShowPositionTotal)
                Store(d => d with { ItmShowPositionTotal = on });
            else if (sender == chkShowClassPosition)
                Store(d => d with { ItmShowClassPosition = on });
            UpdateItmHelp();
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
            // A stored page this display doesn't have is left as stored, like the other values
            // the page is filled from. The list shows the display's first page, which is the
            // page the display starts on in that case, and only a choice made here replaces it.
            if (combo.Items.Count > 0)
                combo.SelectedIndex = 0;
        }

        private void CmbDefaultPage_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            if (cmbDefaultPage.SelectedItem is ComboBoxItem selected && selected.Tag is byte pageNumber)
            {
                Store(d => d with { ItmDefaultPage = pageNumber });
                UpdateItmHelp();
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

            txtKeepOnHelp.Text = "Switches ITM back on when other software turns it off during a game.";
        }

        private static string SelectedTag(ComboBox combo) =>
            (combo.SelectedItem as ComboBoxItem)?.Tag as string;
    }
}
