using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using FanaBridge.Core.Devices.Profiles;

namespace FanaBridge.Core.Leds
{
    /// <summary>
    /// A device's button lighting, as the user set it in the LEDs tab's Base
    /// lighting section: a color per color LED, a brightness per
    /// brightness-only LED, when SimHub shows them, and what the wheel shows
    /// once SimHub closes. Immutable.
    /// </summary>
    /// <remarks>
    /// The two choices are kept as stored strings, so a value from a later
    /// build round-trips; anything unrecognized acts as the default.
    /// </remarks>
    public sealed class ButtonLightingSettings
    {
        /// <summary>SimHub shows the colors whenever it runs.</summary>
        public const string Always = "always";

        /// <summary>SimHub shows the colors only while a game runs.</summary>
        public const string InGame = "inGame";

        /// <summary>SimHub leaves the buttons dark unless an effect lights them.</summary>
        public const string Off = "off";

        /// <summary>The wheel keeps showing the colors after SimHub closes.</summary>
        public const string Keep = "keep";

        public static readonly ButtonLightingSettings Default =
            new ButtonLightingSettings(null, null, Always, Keep, null);

        public ButtonLightingSettings(
            IReadOnlyList<string> colors, IReadOnlyList<int?> brightness,
            string whileRunning, string onExit, string savedToWheel)
        {
            Colors = colors?.ToList();
            Brightness = brightness?.ToList();
            WhileRunning = whileRunning ?? Always;
            OnExit = onExit ?? Keep;
            SavedToWheel = savedToWheel;
        }

        /// <summary>
        /// One <c>#RRGGBB</c> per color LED (buttonRgb) in profile order, or
        /// null for the profile's default colors. An entry that doesn't parse,
        /// or one past the end, takes the profile's default for that LED.
        /// </summary>
        public IReadOnlyList<string> Colors { get; }

        /// <summary>
        /// One level, 0 (off) to 7, per brightness-only LED (buttonAuxIntensity)
        /// in profile order, or null for full brightness. Such an LED's color
        /// is fixed. An entry out of range, or one past the end, is full.
        /// </summary>
        public IReadOnlyList<int?> Brightness { get; }

        /// <summary>When SimHub shows the colors: <see cref="Always"/>, <see cref="InGame"/> or <see cref="Off"/>.</summary>
        public string WhileRunning { get; }

        /// <summary>What the wheel shows once SimHub closes: <see cref="Keep"/> or <see cref="Off"/>.</summary>
        public string OnExit { get; }

        /// <summary>
        /// What FanaBridge last saved to the wheel as its power-on lighting (see
        /// <see cref="ButtonLighting.PowerOnSignature"/>), or null if it never
        /// has. The wheel can't be read back, so this is the only record.
        /// </summary>
        public string SavedToWheel { get; }

        /// <summary>Whether SimHub shows the colors at all while it runs.</summary>
        public bool ShowWhileRunning => !string.Equals(WhileRunning, Off, StringComparison.Ordinal);

        /// <summary>Whether SimHub shows the colors only while a game runs.</summary>
        public bool OnlyInGame => string.Equals(WhileRunning, InGame, StringComparison.Ordinal);

        /// <summary>Whether the wheel keeps the colors once SimHub closes, rather than going dark.</summary>
        public bool KeepOnExit => !string.Equals(OnExit, Off, StringComparison.Ordinal);

        /// <summary>
        /// What <paramref name="profile"/>'s button LEDs show, in profile order:
        /// each color LED's color, and each brightness-only LED's fixed color at
        /// its brightness, whose brightest channel is what gets sent.
        /// </summary>
        public Color[] ResolveColors(WheelProfile profile)
        {
            var leds = ButtonLighting.ButtonLeds(profile);
            var result = ButtonLighting.DefaultColors(profile);
            int color = 0, aux = 0;
            for (int i = 0; i < leds.Count; i++)
            {
                if (leds[i].Channel == LedChannel.ButtonAuxIntensity)
                {
                    int? level = Brightness != null && aux < Brightness.Count ? Brightness[aux] : null;
                    aux++;
                    if (level >= 0 && level <= ButtonLighting.FullBrightness)
                        result[i] = ButtonLighting.AtLevel(ButtonLighting.FixedColor(leds[i]), level.Value);
                }
                else
                {
                    string stored = Colors != null && color < Colors.Count ? Colors[color] : null;
                    color++;
                    result[i] = ButtonLighting.ParseColor(stored) ?? result[i];
                }
            }
            return result;
        }

        /// <summary>What the wheel shows once SimHub closes, and powers on with.</summary>
        public Color[] PowerOnColors(WheelProfile profile)
        {
            var colors = ResolveColors(profile);
            return KeepOnExit ? colors : colors.Select(_ => Color.Black).ToArray();
        }

        /// <summary>
        /// Takes what <paramref name="profile"/>'s button LEDs should show, in
        /// profile order: a color for each color LED, and for each
        /// brightness-only LED a color whose brightest channel is its
        /// brightness. Either part that matches the profile's defaults is
        /// stored as none, so a later fix to the defaults reaches it.
        /// </summary>
        public ButtonLightingSettings WithButtonLeds(WheelProfile profile, IReadOnlyList<Color> shown)
        {
            var leds = ButtonLighting.ButtonLeds(profile);
            var defaults = ButtonLighting.DefaultColors(profile);
            var colors = new List<string>();
            var levels = new List<int?>();
            bool factoryColors = true, factoryLevels = true;
            for (int i = 0; i < leds.Count; i++)
            {
                var value = shown != null && i < shown.Count ? shown[i] : defaults[i];
                if (leds[i].Channel == LedChannel.ButtonAuxIntensity)
                {
                    int level = ColorHelper.ColorToIntensity(value);
                    levels.Add(level);
                    factoryLevels &= level == ButtonLighting.FullBrightness;
                }
                else
                {
                    colors.Add(ToHex(value));
                    factoryColors &= value.ToArgb() == defaults[i].ToArgb();
                }
            }
            return new ButtonLightingSettings(
                factoryColors ? null : colors, factoryLevels ? null : levels, WhileRunning, OnExit, SavedToWheel);
        }

        public ButtonLightingSettings WithWhileRunning(string whileRunning) =>
            new ButtonLightingSettings(Colors, Brightness, whileRunning, OnExit, SavedToWheel);

        public ButtonLightingSettings WithOnExit(string onExit) =>
            new ButtonLightingSettings(Colors, Brightness, WhileRunning, onExit, SavedToWheel);

        public ButtonLightingSettings WithSavedToWheel(string savedToWheel) =>
            new ButtonLightingSettings(Colors, Brightness, WhileRunning, OnExit, savedToWheel);

        /// <summary>Formats <paramref name="color"/> as <c>#RRGGBB</c>.</summary>
        public static string ToHex(Color color) =>
            "#" + color.R.ToString("X2", CultureInfo.InvariantCulture) +
            color.G.ToString("X2", CultureInfo.InvariantCulture) +
            color.B.ToString("X2", CultureInfo.InvariantCulture);
    }
}
