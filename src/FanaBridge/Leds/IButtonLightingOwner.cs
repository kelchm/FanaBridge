using FanaBridge.Core.Devices.Profiles;

namespace FanaBridge.Leds
{
    /// <summary>
    /// The device a button lighting panel edits: its stored choice, the
    /// capabilities that decide whether the panel shows, and the one action
    /// that writes to the wheel's power-on state.
    /// </summary>
    internal interface IButtonLightingOwner
    {
        /// <summary>This device's capabilities as of now.</summary>
        WheelCapabilities CurrentCapabilities { get; }

        /// <summary>The stored <see cref="Core.Leds.ButtonLighting"/> choice.</summary>
        string ButtonLighting { get; set; }

        /// <summary>
        /// Saves the current choice as the wheel's power-on lighting. Returns
        /// false when this device's wheel isn't attached or didn't take it.
        /// </summary>
        bool SaveButtonLightingToWheel();
    }
}
