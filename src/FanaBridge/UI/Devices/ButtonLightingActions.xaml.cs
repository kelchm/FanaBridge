using System;
using System.Windows;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using FanaBridge.Leds;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// The LEDs tab's button for the wheel's power-on lighting: save the
    /// active default lighting preset to the wheel.
    /// </summary>
    public partial class ButtonLightingActions : UserControl
    {
        private const string Help =
            "Makes the active preset what the wheel shows when it powers on and after SimHub closes. " +
            "FanaBridge changes this only when you press the button, and can't read back what the wheel has saved. " +
            "To go back to factory colors, press Reset in the preset's editor, then save it here.";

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

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            bool ok = false;
            try
            {
                ok = _owner.SaveButtonColorsToWheel(_activePreset() ?? new System.Drawing.Color[0]);
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("ButtonLightingActions: saving the preset failed: " + ex.Message);
            }

            txtResult.Text = ok
                ? "Saved. The wheel will power on with this."
                : "The wheel didn't take it. Check that this wheel is connected, then try again.";
        }
    }
}
