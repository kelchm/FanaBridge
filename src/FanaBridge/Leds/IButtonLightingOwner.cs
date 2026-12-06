using System.Collections.Generic;
using System.Drawing;
using FanaBridge.Core.Devices.Profiles;

namespace FanaBridge.Leds
{
    /// <summary>
    /// The device whose wheel the LEDs tab's Save Preset to Wheel button
    /// writes to. The save refuses unless that device's own wheel is attached.
    /// </summary>
    internal interface IButtonLightingOwner
    {
        /// <summary>This device's capabilities as of now.</summary>
        WheelCapabilities CurrentCapabilities { get; }

        /// <summary>Saves one color per button LED, in SimHub's order, as the wheel's power-on lighting.</summary>
        bool SaveButtonColorsToWheel(IReadOnlyList<Color> colors);
    }
}
