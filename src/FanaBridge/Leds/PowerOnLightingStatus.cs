namespace FanaBridge.Leds
{
    /// <summary>Whether a wheel has the power-on button lighting its device wants.</summary>
    internal enum PowerOnLightingStatus
    {
        /// <summary>FanaBridge saved it to the wheel.</summary>
        Saved,

        /// <summary>The wheel is attached and gets it once edits settle.</summary>
        Saving,

        /// <summary>The wheel gets it the next time it's attached.</summary>
        WaitingForWheel,
    }
}
