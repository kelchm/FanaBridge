using System;
using System.Windows;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using FanaBridge.Leds;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// The LEDs tab's buttons for the wheel's power-on lighting: save the
    /// active default lighting preset, or restore the factory colors.
    /// </summary>
    public partial class ButtonLightingActions : UserControl
    {
        private const string Help =
            "The wheel shows this lighting when it powers on and after SimHub closes. FanaBridge changes it " +
            "only when you press one of these buttons, and can't read back what the wheel has saved.";

        private const string EncoderNote = " The encoder rings always power on bright.";

        private readonly IButtonLightingOwner _owner;
        private readonly Func<System.Drawing.Color[]> _activePreset;

        internal ButtonLightingActions(IButtonLightingOwner owner, Func<System.Drawing.Color[]> activePreset)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _activePreset = activePreset ?? throw new ArgumentNullException(nameof(activePreset));
            InitializeComponent();
            IsVisibleChanged += (s, e) =>
            {
                if ((bool)e.NewValue)
                    Refresh();
            };
            Refresh();
        }

        internal void Refresh()
        {
            WheelCapabilities caps;
            try
            {
                caps = _owner.CurrentCapabilities;
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("ButtonLightingActions: reading the device failed: " + ex.Message);
                return;
            }

            bool show = ButtonLighting.AppliesTo(caps);
            root.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
                txtHelp.Text = caps.ButtonAuxIntensityCount > 0 ? Help + EncoderNote : Help;
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e) =>
            Run("saving the preset", () => _owner.SaveButtonColorsToWheel(_activePreset() ?? new System.Drawing.Color[0]));

        private void BtnFactory_Click(object sender, RoutedEventArgs e) =>
            Run("restoring factory colors", _owner.RestoreFactoryButtonColors);

        private void Run(string what, Func<bool> write)
        {
            bool ok = false;
            try
            {
                ok = write();
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("ButtonLightingActions: " + what + " failed: " + ex.Message);
            }

            txtResult.Text = ok
                ? "Saved. The wheel will power on with this."
                : "The wheel didn't take it. Check that this wheel is connected, then try again.";
        }
    }
}
