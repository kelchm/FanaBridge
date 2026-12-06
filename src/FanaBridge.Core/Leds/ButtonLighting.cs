using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using FanaBridge.Core.Devices.Profiles;

namespace FanaBridge.Core.Leds
{
    /// <summary>
    /// A wheel's button lighting outside the running frames: the colors SimHub
    /// starts its default lighting presets from, what the button LEDs show once
    /// FanaBridge stops, and the user's explicit writes to the wheel's
    /// power-on lighting.
    /// </summary>
    /// <remarks>
    /// "Button LEDs" here are the profile's buttonRgb and buttonAuxIntensity
    /// LEDs in profile order, which is the order of SimHub's buttons section.
    /// A buttonAuxIntensity LED (such as a PSWBMW encoder ring) has no color,
    /// so only the brightness of its color counts.
    /// </remarks>
    public static class ButtonLighting
    {
        // Brightness the color buttons are left at. Their color is what darkens
        // them, so a host that later restores colors without touching
        // brightness, as the Fanatec app does, shows them.
        private const byte FullBrightness = 7;

        /// <summary>Whether the profile has color button LEDs.</summary>
        public static bool AppliesTo(WheelCapabilities caps) => caps != null && caps.ButtonRgbCount > 0;

        /// <summary>The profile's button LEDs, in the order of SimHub's buttons section.</summary>
        public static IReadOnlyList<LedDefinition> ButtonLeds(WheelProfile profile) =>
            profile?.Leds?
                .Where(l => l.Channel == LedChannel.ButtonRgb || l.Channel == LedChannel.ButtonAuxIntensity)
                .ToList()
            ?? new List<LedDefinition>();

        /// <summary>
        /// Each button LED's default color from the profile, white where the
        /// profile gives none or one that doesn't parse.
        /// </summary>
        public static Color[] DefaultColors(WheelProfile profile) =>
            ButtonLeds(profile).Select(l => ParseColor(l.DefaultColor) ?? Color.White).ToArray();

        /// <summary>
        /// Whether every button LED has a position on the device photo, so the
        /// lighting editor can lay its swatches out on it.
        /// </summary>
        public static bool HasPhotoLayout(WheelProfile profile)
        {
            var leds = ButtonLeds(profile);
            return leds.Count > 0 && leds.All(l => l.EditorPosition != null);
        }

        /// <summary>
        /// Hands the button LEDs back to the wheel once FanaBridge stops: they
        /// show the colors the wheel powers on with, at full brightness, and
        /// nothing is saved. Blanks first, so a wheel that ignores the reload is
        /// left dark rather than on the last frame SimHub drew.
        /// </summary>
        public static bool HandBack(LedEncoder leds, WheelCapabilities caps)
        {
            if (leds == null) throw new ArgumentNullException(nameof(leds));
            if (caps == null) throw new ArgumentNullException(nameof(caps));

            if (!AppliesTo(caps))
            {
                // Nothing to hand back to: brightness-only LEDs just go dark.
                return leds.SetButtonLedState(new ushort[ButtonColorSlotCount(caps)], Intensities(caps, auxLevel: 0));
            }

            bool blanked = leds.SetButtonLedState(new ushort[ButtonColorSlotCount(caps)], Intensities(caps, FullBrightness));
            return leds.ShowSavedButtonColors() && blanked;
        }

        /// <summary>
        /// Saves the wheel's factory colors as its power-on lighting, at full
        /// brightness, and shows them. For an explicit user action only.
        /// </summary>
        public static bool RestoreFactory(LedEncoder leds, WheelCapabilities caps)
        {
            if (leds == null) throw new ArgumentNullException(nameof(leds));
            if (!AppliesTo(caps)) return false;

            // No color report: one saved after the reset would replace it.
            bool savedBrightness = leds.SaveButtonLedState(null, Intensities(caps, FullBrightness));
            return leds.ShowFactoryButtonColors(save: true) && savedBrightness;
        }

        /// <summary>
        /// Saves <paramref name="colors"/>, one per button LED in SimHub's
        /// order, as the wheel's power-on lighting, and shows them. For an
        /// explicit user action only. Missing entries are saved dark.
        /// </summary>
        public static bool Save(LedEncoder leds, WheelCapabilities caps, IReadOnlyList<Color> colors)
        {
            if (leds == null) throw new ArgumentNullException(nameof(leds));
            if (!AppliesTo(caps) || colors == null) return false;

            Func<Color, ushort> toWire = caps.ColorFormat == ColorFormat.Rgb555
                ? (Func<Color, ushort>)ColorHelper.ToRgb555Premultiplied
                : ColorHelper.ToRgb565Premultiplied;

            var slots = new ushort[ButtonColorSlotCount(caps)];
            var intensities = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            var buttonLeds = ButtonLeds(caps.Profile);
            for (int i = 0; i < buttonLeds.Count; i++)
            {
                var led = buttonLeds[i];
                var color = i < colors.Count ? colors[i] : Color.Black;
                if (led.HwIndex < 0 || led.HwIndex >= intensities.Length)
                    continue;

                if (led.Channel == LedChannel.ButtonRgb)
                {
                    if (led.HwIndex < slots.Length)
                        slots[led.HwIndex] = toWire(color);
                    intensities[led.HwIndex] = FullBrightness;
                }
                else
                {
                    intensities[led.HwIndex] = ColorHelper.ColorToIntensity(color);
                }
            }

            return leds.SaveButtonLedState(slots, intensities);
        }

        /// <summary>
        /// Color slots the profile addresses: one past the highest button
        /// hardware index, matching what the running frames send.
        /// </summary>
        public static int ButtonColorSlotCount(WheelCapabilities caps)
        {
            int max = -1;
            foreach (var led in caps?.Profile?.Leds ?? Enumerable.Empty<LedDefinition>())
            {
                if (led.Channel == LedChannel.ButtonRgb && led.HwIndex > max)
                    max = led.HwIndex;
            }
            return max + 1;
        }

        /// <summary>
        /// The brightness payload: color buttons at full brightness, and
        /// brightness-only slots such as the PSWBMW encoders at
        /// <paramref name="auxLevel"/>, since brightness is the only way to
        /// turn those off.
        /// </summary>
        public static byte[] Intensities(WheelCapabilities caps, byte auxLevel)
        {
            var payload = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            foreach (var led in caps?.Profile?.Leds ?? Enumerable.Empty<LedDefinition>())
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

        /// <summary>Parses <c>#RRGGBB</c>; null for anything else.</summary>
        public static Color? ParseColor(string value)
        {
            if (value == null || value.Length != 7 || value[0] != '#')
                return null;
            if (!int.TryParse(value.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
                return null;
            return Color.FromArgb((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        }
    }
}
