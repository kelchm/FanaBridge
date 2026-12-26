using System;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Settings;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// Constructs the per-device WPF settings panels.
    ///
    /// Injected when the device registry builds an instance, rather than
    /// resolved from the plugin: SimHub shows a device's settings whether or not
    /// FanaBridge is running, and routing this through the plugin singleton made
    /// the Screen and Tuning tabs disappear while it was disabled — even though
    /// nothing about editing stored settings needs the hardware.
    /// </summary>
    internal interface IDevicePanelFactory
    {
        /// <summary>
        /// A Screen settings panel bound to the device's settings owner, which it reads and edits.
        /// <paramref name="itmHeldBackBy"/> gives the name of the host the device is attached
        /// through while that doesn't carry ITM to its display, and null otherwise.
        /// </summary>
        Control CreateScreenPanel(FanatecDeviceSettings settings, DisplayType display, byte itmDeviceId, bool hasLogoScreens,
            Func<string> itmHeldBackBy);

        /// <summary>A bound Tuning settings panel.</summary>
        Control CreateTuningPanel(FanatecDeviceSettings settings);

        /// <summary>
        /// A bound Base lighting section for the LEDs tab. <paramref name="status"/>
        /// feeds its saved-to-the-wheel line.
        /// </summary>
        Control CreateButtonLightingSection(
            FanatecDeviceSettings settings, DeviceConfig config, Func<Leds.PowerOnLightingStatus> status);
    }
}
