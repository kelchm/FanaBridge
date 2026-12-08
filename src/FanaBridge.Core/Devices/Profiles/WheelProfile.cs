using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace FanaBridge.Core.Devices.Profiles
{
    /// <summary>
    /// A complete wheel profile — the single source of truth for a device's
    /// LED and display configuration.  Loaded from JSON files in the Profiles
    /// directory.  Can be shipped with the plugin (built-in) or created by
    /// users for unsupported wheels.
    /// </summary>
    public class WheelProfile
    {
        /// <summary>JSON Schema reference — always "wheel-profile.schema.json".</summary>
        [JsonProperty("$schema", Order = -3)]
        public string Schema { get; set; }

        /// <summary>Current schema version for new profiles.</summary>
        public const int CurrentSchemaVersion = 2;

        /// <summary>
        /// Profile format version.
        /// Version 1: original channel names (rev, flag, color, mono).
        /// Version 2: renamed channels (revRgb, flagRgb, buttonRgb, buttonAuxIntensity) and
        /// added legacy channels (legacyRevOnOff, legacyRevStripe, legacyRev3Bit, legacyFlag3Bit).
        /// </summary>
        [JsonProperty("schemaVersion", Order = -2)]
        public int SchemaVersion { get; set; }

        /// <summary>Unique profile identifier (e.g. "PSWBMW", "PHUB_PBMR").</summary>
        [JsonProperty("id")]
        public string Id { get; set; }

        /// <summary>Full product name.</summary>
        [JsonProperty("name")]
        public string Name { get; set; }

        /// <summary>Short display name for SimHub UI.</summary>
        [JsonProperty("shortName")]
        public string ShortName { get; set; }

        /// <summary>Matching criteria for auto-detection via FF 08 identity.</summary>
        [JsonProperty("match")]
        public ProfileMatch Match { get; set; }

        /// <summary>Display type: "None", "Basic", or "Itm".</summary>
        [JsonProperty("display")]
        public string Display { get; set; }

        /// <summary>ITM display wire id — 1 base, 3 wheel OLED (PBME/GTSWX), 4 Bentley.
        /// Omit to default to 3 (correct for PBME/GTSWX).</summary>
        [JsonProperty("itmDeviceId", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public byte? ItmDeviceIdRaw { get; set; }

        /// <summary>
        /// Physical panel technology for a basic display: "oled" or "segment".
        /// Absent or unrecognized means not classified (<see cref="Profiles.DisplayPanel.Unknown"/>).
        /// </summary>
        [JsonProperty("displayPanel", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public string DisplayPanelRaw { get; set; }

        /// <summary>Parsed display panel enum (defaults to Unknown when omitted or unrecognized).</summary>
        [JsonIgnore]
        public DisplayPanel DisplayPanel
        {
            get
            {
                if (string.Equals(DisplayPanelRaw, "oled", StringComparison.OrdinalIgnoreCase))
                    return FanaBridge.Core.Devices.Profiles.DisplayPanel.Oled;
                if (string.Equals(DisplayPanelRaw, "segment", StringComparison.OrdinalIgnoreCase))
                    return FanaBridge.Core.Devices.Profiles.DisplayPanel.Segment;
                return FanaBridge.Core.Devices.Profiles.DisplayPanel.Unknown;
            }
        }

        /// <summary>
        /// True when this profile has a basic OLED display, enabling the built-in
        /// logo screens (normal and inverted). Unclassified, segment, none, and ITM
        /// displays never get them.
        /// </summary>
        [JsonIgnore]
        public bool HasLogoScreens =>
            DisplayType == FanaBridge.Core.Devices.Profiles.DisplayType.Basic
            && DisplayPanel == FanaBridge.Core.Devices.Profiles.DisplayPanel.Oled;

        /// <summary>
        /// Pixel encoding for the Color LED channel.
        /// Defaults to "Rgb565" when omitted.  Set to "Rgb555" for hardware
        /// whose LED controller only reads 5 green bits (e.g. Button Module Rally).
        /// </summary>
        [JsonProperty("colorFormat", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public string ColorFormatRaw { get; set; }

        /// <summary>
        /// Whether this profile has been tested on physical hardware.
        /// Defaults to true when omitted (existing profiles are verified).
        /// Unverified profiles show a warning banner in the UI.
        /// </summary>
        [JsonProperty("verified", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool? VerifiedRaw { get; set; }

        /// <summary>Parsed verified flag (defaults to true when omitted).</summary>
        [JsonIgnore]
        public bool Verified => VerifiedRaw ?? true;

        /// <summary>
        /// Vibration motors built into the rim that a host can drive: 0 (the
        /// default when omitted) or 2.
        /// </summary>
        [JsonProperty("rumbleMotors", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public int RumbleMotors { get; set; }

        /// <summary>Parsed color format enum (defaults to Rgb565).</summary>
        [JsonIgnore]
        public ColorFormat ColorFormat
        {
            get
            {
                if (Enum.TryParse(ColorFormatRaw, true, out ColorFormat cf))
                    return cf;
                return ColorFormat.Rgb565;
            }
        }

        /// <summary>
        /// Ordered array of LED definitions.  Array index = SimHub logical index.
        /// The driver iterates this list each frame and dispatches to the
        /// appropriate hardware channel based on <see cref="LedDefinition.Channel"/>.
        /// </summary>
        [JsonProperty("leds")]
        public List<LedDefinition> Leds
        {
            get => _leds;
            // "leds": null in a profile file means no LEDs.
            set => _leds = value ?? new List<LedDefinition>();
        }

        private List<LedDefinition> _leds = new List<LedDefinition>();

        // ── Computed views ───────────────────────────────────────────────

        /// <summary>Parsed display type enum.</summary>
        [JsonIgnore]
        public DisplayType DisplayType
        {
            get
            {
                if (Enum.TryParse(Display, true, out DisplayType dt))
                    return dt;
                return FanaBridge.Core.Devices.Profiles.DisplayType.None;
            }
        }

        /// <summary>
        /// ITM display wire id (which device the wheel's ITM screen is: 1 base, 3 wheel OLED,
        /// 4 Bentley). Defaults to <see cref="FanaBridge.Core.Display.Protocol.ItmEncoder.DefaultDeviceId"/>
        /// (3) when omitted — correct for PBME and GTSWX.
        /// </summary>
        [JsonIgnore]
        public byte ItmDeviceId => ItmDeviceIdRaw ?? FanaBridge.Core.Display.Protocol.ItmEncoder.DefaultDeviceId;

        /// <summary>Total LED count across all channels.</summary>
        [JsonIgnore]
        public int TotalLedCount => Leds.Count;

        /// <summary>Count of RevRgb LEDs (col03 subcmd 0x00).</summary>
        [JsonIgnore]
        public int RevRgbCount => Leds.Count(l => l.Channel == LedChannel.RevRgb);

        /// <summary>Count of FlagRgb LEDs (col03 subcmd 0x01).</summary>
        [JsonIgnore]
        public int FlagRgbCount => Leds.Count(l => l.Channel == LedChannel.FlagRgb);

        /// <summary>Count of ButtonRgb LEDs (col03 subcmd 0x02).</summary>
        [JsonIgnore]
        public int ButtonRgbCount => Leds.Count(l => l.Channel == LedChannel.ButtonRgb);

        /// <summary>Count of ButtonAuxIntensity LEDs (col03 subcmd 0x03 overflow slots).</summary>
        [JsonIgnore]
        public int ButtonAuxIntensityCount => Leds.Count(l => l.Channel == LedChannel.ButtonAuxIntensity);

        /// <summary>Count of LegacyRevOnOff LEDs (col01 bitmask).</summary>
        [JsonIgnore]
        public int LegacyRevOnOffCount => Leds.Count(l => l.Channel == LedChannel.LegacyRevOnOff);

        /// <summary>Count of LegacyRevStripe LEDs (col01 RGB333, typically 1).</summary>
        [JsonIgnore]
        public int LegacyRevStripeCount => Leds.Count(l => l.Channel == LedChannel.LegacyRevStripe);

        /// <summary>Count of LegacyRev3Bit LEDs (col01 subcmd 0x0A).</summary>
        [JsonIgnore]
        public int LegacyRev3BitCount => Leds.Count(l => l.Channel == LedChannel.LegacyRev3Bit);

        /// <summary>Count of LegacyFlag3Bit LEDs (col01 subcmd 0x0B).</summary>
        [JsonIgnore]
        public int LegacyFlag3BitCount => Leds.Count(l => l.Channel == LedChannel.LegacyFlag3Bit);

        /// <summary>Count of "button" LEDs for SimHub (ButtonRgb + ButtonAuxIntensity).</summary>
        [JsonIgnore]
        public int ButtonLedCount => ButtonRgbCount + ButtonAuxIntensityCount;

        /// <summary>Rev + Flag count for SimHub's LedCount — includes all rev-like and flag-like channels.</summary>
        [JsonIgnore]
        public int RevFlagCount => RevRgbCount + FlagRgbCount + LegacyRevOnOffCount + LegacyRevStripeCount + LegacyRev3BitCount + LegacyFlag3BitCount;

        /// <summary>True if this device has any LEDs at all.</summary>
        [JsonIgnore]
        public bool HasLeds => Leds.Count > 0;

        /// <summary>
        /// True for a profile with no LEDs and no display — nothing to drive, so
        /// it never backs a SimHub device on its own and never wins automatic
        /// resolution over a profile that can drive something.
        /// </summary>
        [JsonIgnore]
        public bool IsBare => !HasLeds && DisplayType == FanaBridge.Core.Devices.Profiles.DisplayType.None;

        // ── Runtime metadata (set by WheelProfileStore, not serialized) ──

        /// <summary>
        /// Whether this profile is built-in (embedded resource) or user-created.
        /// Set by <see cref="WheelProfileStore"/> during loading.
        /// </summary>
        [JsonIgnore]
        public ProfileSource Source { get; set; }

        /// <summary>
        /// Disk path for user profiles, or the embedded resource name for
        /// built-in profiles.  Useful for diagnostics and UI display.
        /// </summary>
        [JsonIgnore]
        public string SourcePath { get; set; }
    }
}
