namespace FanaBridge.Core.Devices.Profiles
{
    /// <summary>
    /// Physical panel technology behind a <see cref="DisplayType.Basic"/> display.
    /// Describes what the panel is, not which protocol it speaks.
    /// </summary>
    public enum DisplayPanel
    {
        /// <summary>Not classified (absent or unrecognized in the profile).</summary>
        Unknown,

        /// <summary>Physical LED 7-segment display.</summary>
        Segment,

        /// <summary>Small dot-matrix OLED display.</summary>
        Oled,
    }
}
