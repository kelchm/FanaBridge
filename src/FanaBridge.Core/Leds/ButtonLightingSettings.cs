using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using FanaBridge.Core.Devices.Profiles;

namespace FanaBridge.Core.Leds
{
    /// <summary>
    /// A device's button lighting, as the user set it in the Button Lighting
    /// tab: one color per button LED, when SimHub shows them, and what the
    /// wheel shows once SimHub closes. Immutable.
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
            new ButtonLightingSettings(null, Always, Keep, null);

        public ButtonLightingSettings(
            IReadOnlyList<string> colors, string whileRunning, string onExit, string savedToWheel)
        {
            Colors = colors?.ToList();
            WhileRunning = whileRunning ?? Always;
            OnExit = onExit ?? Keep;
            SavedToWheel = savedToWheel;
        }

        /// <summary>
        /// One <c>#RRGGBB</c> per button LED in profile order, or null for the
        /// profile's default colors. An entry that doesn't parse, or one past
        /// the end, takes the profile's default for that LED.
        /// </summary>
        public IReadOnlyList<string> Colors { get; }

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

        /// <summary>The colors for <paramref name="profile"/>'s button LEDs, in profile order.</summary>
        public Color[] ResolveColors(WheelProfile profile)
        {
            var defaults = ButtonLighting.DefaultColors(profile);
            for (int i = 0; i < defaults.Length && Colors != null && i < Colors.Count; i++)
                defaults[i] = ButtonLighting.ParseColor(Colors[i]) ?? defaults[i];
            return defaults;
        }

        /// <summary>What the wheel shows once SimHub closes, and powers on with.</summary>
        public Color[] PowerOnColors(WheelProfile profile)
        {
            var colors = ResolveColors(profile);
            return KeepOnExit ? colors : colors.Select(_ => Color.Black).ToArray();
        }

        public ButtonLightingSettings WithColors(IEnumerable<Color> colors) =>
            new ButtonLightingSettings(colors?.Select(ToHex).ToList(), WhileRunning, OnExit, SavedToWheel);

        public ButtonLightingSettings WithWhileRunning(string whileRunning) =>
            new ButtonLightingSettings(Colors, whileRunning, OnExit, SavedToWheel);

        public ButtonLightingSettings WithOnExit(string onExit) =>
            new ButtonLightingSettings(Colors, WhileRunning, onExit, SavedToWheel);

        public ButtonLightingSettings WithSavedToWheel(string savedToWheel) =>
            new ButtonLightingSettings(Colors, WhileRunning, OnExit, savedToWheel);

        /// <summary>Formats <paramref name="color"/> as <c>#RRGGBB</c>.</summary>
        public static string ToHex(Color color) =>
            "#" + color.R.ToString("X2", CultureInfo.InvariantCulture) +
            color.G.ToString("X2", CultureInfo.InvariantCulture) +
            color.B.ToString("X2", CultureInfo.InvariantCulture);
    }
}
