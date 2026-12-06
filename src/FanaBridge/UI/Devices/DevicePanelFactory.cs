using System;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Display;
using FanaBridge.Settings;
using FanaBridge.UI.Settings;

namespace FanaBridge.UI.Devices
{
    /// <summary>UI-side implementation of the device settings-panel factory.</summary>
    internal sealed class DevicePanelFactory : IDevicePanelFactory
    {
        public Control CreateScreenPanel(DisplaySettings settings, DisplayType display, byte itmDeviceId, bool hasLogoScreens, Action settingsChanged)
        {
            var panel = new ScreenSettingsPanel();
            panel.Bind(settings, display, itmDeviceId, hasLogoScreens);
            if (settingsChanged != null)
                panel.SettingsChanged += () => settingsChanged();
            return panel;
        }

        public Control CreateTuningPanel(FanatecDeviceSettings settings)
        {
            var panel = new TuningSettingsPanel();
            panel.Bind(settings);
            return panel;
        }

        public Control CreateButtonLightingPanel(
            FanatecDeviceSettings settings, DeviceConfig config, Func<bool> isAttached, Func<bool> isSaved)
        {
            var panel = new ButtonLightingPanel();
            panel.Bind(settings, config, isAttached, isSaved);
            return panel;
        }
    }
}
