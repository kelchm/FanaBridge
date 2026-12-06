using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using FanaBridge.Leds;
using FanaBridge.Settings;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// The LEDs tab's Base lighting section: a preview of the base colors,
    /// which opens the color editor, when SimHub shows them, and what the
    /// buttons do once SimHub closes. Choices go straight to the device's
    /// settings; the device saves the power-on lighting to the wheel.
    /// </summary>
    public partial class ButtonLightingSection : UserControl
    {
        private const double PreviewWidth = 300;

        private static readonly Brush SavedBrush = new SolidColorBrush(Color.FromRgb(0x7C, 0xC4, 0x7C));

        private readonly DispatcherTimer _statusTimer;

        private FanatecDeviceSettings _settings;
        private WheelProfile _profile;
        private System.Windows.Media.Imaging.BitmapSource _photo;
        private ButtonLightingPhoto _preview;
        private bool _hasEncoderRings;
        private Func<PowerOnLightingStatus> _status;
        private bool _suppress;
        private bool _editing;

        public ButtonLightingSection()
        {
            InitializeComponent();

            // Saving happens on the frame thread and a wheel can come and go,
            // so the status is re-read while the section is on screen. SimHub
            // builds a new section each time it builds the tab, so everything
            // is attached on load and detached on unload.
            _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _statusTimer.Tick += (s, e) => RefreshStatus();
            Loaded += (s, e) =>
            {
                if (_settings == null)
                    return;
                _settings.Changed += OnSettingsChanged;
                Refresh();
                _statusTimer.Start();
            };
            Unloaded += (s, e) =>
            {
                _statusTimer.Stop();
                if (_settings != null)
                    _settings.Changed -= OnSettingsChanged;
            };
        }

        /// <summary>Binds the section to a device. Call once, before it is shown.</summary>
        internal void Bind(FanatecDeviceSettings settings, DeviceConfig config, Func<PowerOnLightingStatus> status)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _status = status ?? throw new ArgumentNullException(nameof(status));
            _profile = config.Capabilities.Profile;
            _hasEncoderRings = config.Capabilities.ButtonAuxIntensityCount > 0;
            _photo = ButtonLightingPhoto.LoadPhoto(config);
            _preview = new ButtonLightingPhoto(_photo, ButtonLighting.ButtonLeds(_profile), PreviewWidth);
            previewHost.Child = _preview;
            Refresh();
        }

        private void OnSettingsChanged(object sender, EventArgs e) =>
            Dispatcher.BeginInvoke(new Action(Refresh));

        private void Refresh()
        {
            if (_settings == null)
                return;

            var lighting = _settings.Current.ButtonLighting;
            _preview.Show(lighting.ResolveColors(_profile));

            _suppress = true;
            try
            {
                Select(cmbWhileRunning, !lighting.ShowWhileRunning ? ButtonLightingSettings.Off
                    : lighting.OnlyInGame ? ButtonLightingSettings.InGame
                    : ButtonLightingSettings.Always);
                Select(cmbOnExit, lighting.KeepOnExit ? ButtonLightingSettings.Keep : ButtonLightingSettings.Off);
            }
            finally
            {
                _suppress = false;
            }

            txtWhileRunningHelp.Text = !lighting.ShowWhileRunning
                ? "Leaves the buttons dark while SimHub is running, unless a button effect lights them."
                : lighting.OnlyInGame
                    ? "Lights the buttons in these colors while a game is running, and leaves them dark between games unless an effect lights them."
                    : "Lights the buttons in these colors whenever SimHub is running. Button effects draw on top.";

            string encoders = _hasEncoderRings ? " The encoder rings always power on bright." : "";
            txtOnExitHelp.Text = (lighting.KeepOnExit
                ? "The buttons keep these colors after SimHub closes, and the wheel powers on with them."
                : "Turns the buttons off when SimHub closes, and the wheel powers on with them off.") + encoders;

            RefreshStatus();
        }

        private void RefreshStatus()
        {
            if (_status == null)
                return;

            PowerOnLightingStatus status;
            try
            {
                status = _status();
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("ButtonLightingSection: reading the wheel's state failed: " + ex.Message);
                return;
            }

            if (status == PowerOnLightingStatus.Saved)
            {
                txtStatus.Text = "✓ Saved to the wheel";
                txtStatus.Foreground = SavedBrush;
            }
            else
            {
                txtStatus.Text = status == PowerOnLightingStatus.Saving
                    ? "Saving to the wheel…"
                    : "Saved to the wheel the next time it's connected.";
                txtStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99));
            }
        }

        private static void Select(ComboBox box, string tag)
        {
            foreach (ComboBoxItem item in box.Items)
            {
                if ((string)item.Tag == tag)
                {
                    box.SelectedItem = item;
                    return;
                }
            }
        }

        private static string SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

        private void WhileRunning_Changed(object sender, SelectionChangedEventArgs e)
        {
            string choice = SelectedTag(cmbWhileRunning);
            if (_suppress || _settings == null || choice == null)
                return;
            var lighting = _settings.Current.ButtonLighting;
            if (lighting.WhileRunning != choice)
                _settings.UpdateButtonLighting(lighting.WithWhileRunning(choice));
        }

        private void OnExit_Changed(object sender, SelectionChangedEventArgs e)
        {
            string choice = SelectedTag(cmbOnExit);
            if (_suppress || _settings == null || choice == null)
                return;
            var lighting = _settings.Current.ButtonLighting;
            if (lighting.OnExit != choice)
                _settings.UpdateButtonLighting(lighting.WithOnExit(choice));
        }

        private void Preview_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => EditColors();

        private void Edit_Click(object sender, RoutedEventArgs e) => EditColors();

        private async void EditColors()
        {
            if (_settings == null || _editing)
                return;

            _editing = true;
            try
            {
                var dialog = new ButtonColorsDialog(
                    _photo, _profile, _settings.Current.ButtonLighting.ResolveColors(_profile));
                if (await dialog.ShowDialogWindowAsync(this) != System.Windows.Forms.DialogResult.OK)
                    return;

                var lighting = _settings.Current.ButtonLighting;
                _settings.UpdateButtonLighting(lighting.WithColors(
                    IsFactory(dialog.EditedColors) ? null : dialog.EditedColors));
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("ButtonLightingSection: editing the base colors failed: " + ex.Message);
            }
            finally
            {
                _editing = false;
            }
        }

        // Factory colors are stored as "none", so a later fix to a profile's
        // defaults reaches everyone who never changed them.
        private bool IsFactory(System.Drawing.Color[] colors)
        {
            var factory = ButtonLighting.DefaultColors(_profile);
            if (colors.Length != factory.Length)
                return false;
            for (int i = 0; i < colors.Length; i++)
                if (colors[i].ToArgb() != factory[i].ToArgb())
                    return false;
            return true;
        }
    }
}
