using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using FanaBridge.Core.Devices.Profiles;

namespace FanaBridge.Core.Leds
{
    /// <summary>
    /// A wheel's button lighting outside SimHub's effects: each button LED's
    /// default color, the frame the buttons show once FanaBridge stops, and
    /// the wheel's power-on lighting.
    /// </summary>
    /// <remarks>
    /// "Button LEDs" here are the profile's buttonRgb and buttonAuxIntensity
    /// LEDs in profile order, which is the order of SimHub's buttons section.
    /// A buttonAuxIntensity LED (such as a PSWBMW encoder ring) has a fixed
    /// color, so it is handled as that color at its brightness, and only the
    /// brightness of its color is sent.
    /// </remarks>
    public static class ButtonLighting
    {
        /// <summary>
        /// The brightest level. Color buttons are always left at it, since their
        /// color is what darkens them: a host that later restores colors without
        /// touching brightness, as the Fanatec app does, then shows them.
        /// Brightness-only LEDs start at it.
        /// </summary>
        public const byte FullBrightness = 7;

        /// <summary>Whether the profile has color button LEDs.</summary>
        public static bool AppliesTo(WheelCapabilities caps) => caps != null && caps.ButtonRgbCount > 0;

        /// <summary>The profile's button LEDs, in the order of SimHub's buttons section.</summary>
        public static IReadOnlyList<LedDefinition> ButtonLeds(WheelProfile profile) =>
            profile?.Leds?
                .Where(l => l.Channel == LedChannel.ButtonRgb || l.Channel == LedChannel.ButtonAuxIntensity)
                .ToList()
            ?? new List<LedDefinition>();

        /// <summary>
        /// What each button LED shows by default: a color LED's default color,
        /// and a brightness-only LED's fixed color at full brightness. White
        /// where the profile gives none or one that doesn't parse.
        /// </summary>
        public static Color[] DefaultColors(WheelProfile profile) =>
            ButtonLeds(profile)
                .Select(l => l.Channel == LedChannel.ButtonAuxIntensity
                    ? FixedColor(l)
                    : ParseColor(l.DefaultColor) ?? Color.White)
                .ToArray();

        /// <summary>
        /// A brightness-only LED's own color at full strength, white when the
        /// profile doesn't say. Brightness is applied on top of it, so a
        /// profile color given dimmer is brought up to full strength.
        /// </summary>
        public static Color FixedColor(LedDefinition led)
        {
            var color = ParseColor(led?.FixedColor) ?? Color.White;
            int max = Math.Max(color.R, Math.Max(color.G, color.B));
            if (max == 0 || max == 255)
                return color;
            double scale = 255.0 / max;
            return Color.FromArgb(
                (int)Math.Round(color.R * scale), (int)Math.Round(color.G * scale), (int)Math.Round(color.B * scale));
        }

        /// <summary><paramref name="color"/> dimmed to <paramref name="level"/> of <see cref="FullBrightness"/>.</summary>
        public static Color AtLevel(Color color, int level)
        {
            double scale = Math.Min(Math.Max(level, 0), FullBrightness) / (double)FullBrightness;
            return Color.FromArgb(
                (int)Math.Round(color.R * scale), (int)Math.Round(color.G * scale), (int)Math.Round(color.B * scale));
        }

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
        /// Shows <paramref name="colors"/>, one per button LED in profile order,
        /// without saving anything. Null, or a missing entry, is dark. This is
        /// what the buttons show once FanaBridge stops.
        /// </summary>
        public static bool Show(LedEncoder leds, WheelCapabilities caps, IReadOnlyList<Color> colors)
        {
            if (leds == null) throw new ArgumentNullException(nameof(leds));
            if (caps == null) throw new ArgumentNullException(nameof(caps));

            BuildFrame(caps, colors, out var slots, out var intensities);
            return leds.SetButtonLedState(slots, intensities);
        }

        /// <summary>
        /// Saves <paramref name="colors"/>, one per button LED in profile order,
        /// as the wheel's power-on lighting, and shows them. Missing entries are
        /// saved dark. Only for a change the user made (or the one-time save of
        /// their setting to a wheel that has never had it): the wheel stores
        /// this, so it must never run per frame.
        /// </summary>
        public static bool Save(LedEncoder leds, WheelCapabilities caps, IReadOnlyList<Color> colors)
        {
            if (leds == null) throw new ArgumentNullException(nameof(leds));
            if (!AppliesTo(caps) || colors == null) return false;

            BuildFrame(caps, colors, out var slots, out var intensities);
            return leds.SaveButtonLedState(slots, intensities);
        }

        /// <summary>
        /// Identifies the power-on lighting <see cref="Save"/> would write for
        /// these colors on this profile, so a device can tell whether the wheel
        /// already has it.
        /// </summary>
        public static string PowerOnSignature(WheelCapabilities caps, IReadOnlyList<Color> colors)
        {
            if (caps == null) throw new ArgumentNullException(nameof(caps));

            BuildFrame(caps, colors, out var slots, out var intensities);
            return (caps.Profile?.Id ?? "") + ":" +
                   string.Concat(slots.Select(v => v.ToString("X4", CultureInfo.InvariantCulture))) + ":" +
                   string.Concat(intensities.Select(v => v.ToString("X1", CultureInfo.InvariantCulture)));
        }

        /// <summary>
        /// The color and brightness reports for <paramref name="colors"/>. Color
        /// buttons go at full brightness, since their color is what darkens
        /// them; a brightness-only LED takes the brightness of its color.
        /// </summary>
        private static void BuildFrame(
            WheelCapabilities caps, IReadOnlyList<Color> colors, out ushort[] slots, out byte[] intensities)
        {
            Func<Color, ushort> toWire = caps.ColorFormat == ColorFormat.Rgb555
                ? (Func<Color, ushort>)ColorHelper.ToRgb555Premultiplied
                : ColorHelper.ToRgb565Premultiplied;

            slots = new ushort[ButtonColorSlotCount(caps)];
            intensities = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            var buttonLeds = ButtonLeds(caps.Profile);
            for (int i = 0; i < buttonLeds.Count; i++)
            {
                var led = buttonLeds[i];
                var color = colors != null && i < colors.Count ? colors[i] : Color.Black;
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

        /// <summary>Parses <c>#RRGGBB</c>; null for anything else.</summary>
        public static Color? ParseColor(string value)
        {
            if (value == null || value.Length != 7 || value[0] != '#')
                return null;
            // AllowHexSpecifier alone: HexNumber also allows surrounding spaces.
            if (!int.TryParse(value.Substring(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb))
                return null;
            return Color.FromArgb((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        }
    }
}
