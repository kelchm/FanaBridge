using System;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Settings;
using FanaBridge.UI.Settings;

namespace FanaBridge.UI.Devices
{
    /// <summary>UI-side implementation of the device settings-panel factory.</summary>
    internal sealed class DevicePanelFactory : IDevicePanelFactory
    {
        public Control CreateScreenPanel(FanatecDeviceSettings settings, DisplayType display, byte itmDeviceId, bool hasLogoScreens,
            Func<string> itmHeldBackBy)
        {
            var panel = new ScreenSettingsPanel();
            panel.Bind(settings, display, itmDeviceId, hasLogoScreens, itmHeldBackBy);
            return panel;
        }

        public Control CreateTuningPanel(FanatecDeviceSettings settings)
        {
            var panel = new TuningSettingsPanel();
            panel.Bind(settings);
            return panel;
        }

        public Control CreateButtonLightingSection(
            FanatecDeviceSettings settings, DeviceConfig config, Func<Leds.PowerOnLightingStatus> status)
        {
            var section = new ButtonLightingSection();
            section.Bind(settings, config, status);
            return section;
        }
    }
}
