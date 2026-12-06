using System;
using System.Windows;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using FanaBridge.Leds;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// The LEDs tab's choice of what a wheel's button lights show once
    /// FanaBridge stops driving them, and the button that saves it as the
    /// wheel's power-on lighting.
    /// </summary>
    public partial class ButtonLightingPanel : UserControl
    {
        private const string SaveHelp =
            "Makes this the wheel's power-on lighting too. FanaBridge only changes that when you press " +
            "Save to Wheel, and it can't read back what the wheel has saved.";

        private const string EncoderNote = " The encoder lights always power on bright.";

        private readonly IButtonLightingOwner _owner;

        // Set while the list is being filled from the stored choice, so that
        // doesn't count as the user choosing.
        private bool _refreshing;

        internal ButtonLightingPanel(IButtonLightingOwner owner)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            InitializeComponent();
            Loaded += (s, e) => Refresh();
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
            string choice;
            try
            {
                caps = _owner.CurrentCapabilities;
                choice = _owner.ButtonLighting;
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("ButtonLightingPanel: reading the device failed: " + ex.Message);
                return;
            }

            if (!ButtonLighting.AppliesTo(caps))
            {
                root.Visibility = Visibility.Collapsed;
                return;
            }

            _refreshing = true;
            try
            {
                // A choice from a newer build shows as the one this build acts
                // on, and stays stored unless the user picks another.
                string resolved = ButtonLighting.Resolve(choice);
                foreach (ComboBoxItem item in cmbChoice.Items)
                {
                    if ((string)item.Tag == resolved)
                        cmbChoice.SelectedItem = item;
                }
            }
            finally
            {
                _refreshing = false;
            }

            txtSaveHelp.Text = caps.ButtonAuxIntensityCount > 0 ? SaveHelp + EncoderNote : SaveHelp;
            root.Visibility = Visibility.Visible;
        }

        private void CmbChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_refreshing || !(cmbChoice.SelectedItem is ComboBoxItem item))
                return;

            txtSaveResult.Text = "";
            try
            {
                _owner.ButtonLighting = (string)item.Tag;
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("ButtonLightingPanel: storing the choice failed: " + ex.Message);
            }
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            bool ok = false;
            try
            {
                ok = _owner.SaveButtonLightingToWheel();
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("ButtonLightingPanel: saving to the wheel failed: " + ex.Message);
            }

            txtSaveResult.Text = ok
                ? "Saved. The wheel will power on with this."
                : "The wheel didn't take it. Check that this wheel is connected, then try again.";
        }
    }
}
