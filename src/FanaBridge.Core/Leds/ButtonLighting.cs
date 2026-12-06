using System;
using FanaBridge.Core.Devices.Profiles;

namespace FanaBridge.Core.Leds
{
    /// <summary>
    /// What a wheel's button LEDs show when FanaBridge isn't driving them:
    /// after SimHub closes or the device is switched off, and, once the user
    /// saves it, from power-on.
    /// </summary>
    /// <remarks>
    /// Stored as a string so later choices, such as sample colour setups or
    /// colours from a lighting editor, can be added without a migration. A
    /// value this build doesn't know round-trips untouched and behaves as
    /// <see cref="Default"/>.
    /// </remarks>
    public static class ButtonLighting
    {
        /// <summary>The colours the wheel came with, at full brightness.</summary>
        public const string Factory = "factory";

        /// <summary>Every button and encoder LED dark.</summary>
        public const string Off = "off";

        public const string Default = Factory;

        // Brightness the colour buttons are left at. Black colour is what darkens
        // them, so a host that later restores colours without touching brightness,
        // as the Fanatec app does, shows them.
        private const byte FullBrightness = 7;

        /// <summary>Whether the profile has button LEDs this choice controls.</summary>
        public static bool AppliesTo(WheelCapabilities caps) => caps != null && caps.ButtonRgbCount > 0;

        /// <summary>The choice to act on: <paramref name="choice"/>, or the default when it isn't one this build knows.</summary>
        public static string Resolve(string choice) => choice == Off ? Off : Factory;

        /// <summary>
        /// Puts the button and encoder LEDs into <paramref name="choice"/>.
        /// Without <paramref name="save"/> it is live only, and the wheel keeps
        /// it until FanaBridge sends something else or the wheel powers off.
        /// With it, the wheel also keeps it as its power-on state. Profiles with
        /// no colour button LEDs get a dark frame either way.
        /// </summary>
        public static bool Apply(LedEncoder leds, WheelCapabilities caps, string choice, bool save)
        {
            if (leds == null) throw new ArgumentNullException(nameof(leds));
            if (caps == null) throw new ArgumentNullException(nameof(caps));

            bool factory = AppliesTo(caps) && Resolve(choice) == Factory;
            var colors = new ushort[ButtonColorSlotCount(caps)];
            var intensities = Intensities(caps, auxLevel: factory ? FullBrightness : (byte)0);

            if (!factory)
                return save ? leds.SaveButtonLedState(colors, intensities) : leds.SetButtonLedState(colors, intensities);

            if (save)
            {
                // No colour report: one saved after the reset would replace it.
                bool savedBrightness = leds.SaveButtonLedState(null, intensities);
                return leds.ShowFactoryButtonColors(save: true) && savedBrightness;
            }

            // Dark first, so a wheel that ignores the factory report is left
            // dark rather than on the last frame SimHub drew.
            bool blanked = leds.SetButtonLedState(colors, intensities);
            return leds.ShowFactoryButtonColors(save: false) && blanked;
        }

        /// <summary>
        /// Colour slots the profile addresses: one past the highest button
        /// hardware index, matching what the running frames send.
        /// </summary>
        public static int ButtonColorSlotCount(WheelCapabilities caps)
        {
            int max = -1;
            var profileLeds = caps.Profile?.Leds;
            if (profileLeds != null)
            {
                foreach (var led in profileLeds)
                {
                    if (led.Channel == LedChannel.ButtonRgb && led.HwIndex > max)
                        max = led.HwIndex;
                }
            }
            return max + 1;
        }

        /// <summary>
        /// The brightness payload: colour buttons at full brightness, and
        /// brightness-only slots such as the PSWBMW encoders at
        /// <paramref name="auxLevel"/>, since brightness is the only way to
        /// turn those off.
        /// </summary>
        public static byte[] Intensities(WheelCapabilities caps, byte auxLevel)
        {
            var payload = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            var profileLeds = caps.Profile?.Leds;
            if (profileLeds == null)
                return payload;

            foreach (var led in profileLeds)
            {
                if (led.HwIndex < 0 || led.HwIndex >= payload.Length)
                    continue;
                if (led.Channel == LedChannel.ButtonRgb)
                    payload[led.HwIndex] = FullBrightness;
                else if (led.Channel == LedChannel.ButtonAuxIntensity)
                    payload[led.HwIndex] = auxLevel;
            }
            return payload;
        }
    }
}
