using Newtonsoft.Json;

namespace FanaBridge.Core.Devices.Profiles
{
    /// <summary>
    /// Describes a single physical LED on the device.
    /// The array order in the profile defines the SimHub logical index.
    /// </summary>
    public class LedDefinition
    {
        /// <summary>Hardware communication channel.</summary>
        [JsonProperty("channel")]
        [JsonConverter(typeof(LedChannelConverter))]
        public LedChannel Channel { get; set; }

        /// <summary>
        /// Index within the channel's protocol array.
        /// For <see cref="LedChannel.ButtonRgb"/>: slot in the subcmd 0x02 color array (0-11).
        /// For <see cref="LedChannel.ButtonAuxIntensity"/>: byte index in the intensity payload.
        /// For <see cref="LedChannel.RevRgb"/>/<see cref="LedChannel.FlagRgb"/>: slot in subcmd 0x00/0x01.
        /// </summary>
        [JsonProperty("hwIndex")]
        public int HwIndex { get; set; }

        /// <summary>Semantic role — what kind of LED this is.</summary>
        [JsonProperty("role")]
        public LedRole Role { get; set; }

        /// <summary>Human-readable label for UI display.</summary>
        [JsonProperty("label")]
        public string Label { get; set; }

        /// <summary>
        /// Legacy single-input association (e.g. "enc_left").
        /// Kept for backward compatibility with hand-authored profiles.
        /// New profiles should use <see cref="InputMapping"/> instead.
        /// </summary>
        [JsonProperty("input", NullValueHandling = NullValueHandling.Ignore)]
        public string Input { get; set; }

        /// <summary>
        /// Structured input mapping — supports buttons, relative encoders,
        /// absolute encoders, or both encoder modes simultaneously.
        /// Null/omitted for LEDs with no associated inputs.
        /// </summary>
        [JsonProperty("inputMapping", NullValueHandling = NullValueHandling.Ignore)]
        public InputMapping InputMapping { get; set; }

        /// <summary>
        /// The color this LED shows by default, as <c>#RRGGBB</c>: SimHub's
        /// starting button lighting preset, normally the wheel's factory color.
        /// Only for a color LED. Null means white.
        /// </summary>
        [JsonProperty("defaultColor", NullValueHandling = NullValueHandling.Ignore)]
        public string DefaultColor { get; set; }

        /// <summary>
        /// The color a brightness-only LED lights in, as <c>#RRGGBB</c>, which
        /// can't be changed. Used only to draw it. Null means white.
        /// </summary>
        [JsonProperty("fixedColor", NullValueHandling = NullValueHandling.Ignore)]
        public string FixedColor { get; set; }

        /// <summary>
        /// Where this LED's marker sits on the device photo in the Base
        /// lighting section, and how big it is. Null when the profile has no photo
        /// layout.
        /// </summary>
        [JsonProperty("editorPosition", NullValueHandling = NullValueHandling.Ignore)]
        public EditorPosition EditorPosition { get; set; }
    }

    /// <summary>
    /// An LED's marker on a device photo: its center as fractions of the
    /// photo's width and height from the top-left, and its size as fractions
    /// of the photo's width.
    /// </summary>
    public class EditorPosition
    {
        [JsonProperty("x")]
        public double X { get; set; }

        [JsonProperty("y")]
        public double Y { get; set; }

        /// <summary>The marker's width: a circle's diameter, or a rectangle's width.</summary>
        [JsonProperty("size", NullValueHandling = NullValueHandling.Ignore)]
        public double? Size { get; set; }

        /// <summary>A rectangle's height. Null for a circle.</summary>
        [JsonProperty("height", NullValueHandling = NullValueHandling.Ignore)]
        public double? Height { get; set; }
    }
}
