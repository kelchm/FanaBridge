using System.Linq;
using FanaBridge.Core.Leds;
using FanaBridge.Display;
using Newtonsoft.Json.Linq;

namespace FanaBridge.Settings
{
    /// <summary>
    /// The FanaBridge-owned settings of one device, as an immutable value.
    /// </summary>
    /// <remarks>
    /// Immutability is what lets a save read a coherent set of values without
    /// holding a lock across serialization, and what stops a cached settings
    /// panel from editing an object the device has already replaced.
    /// </remarks>
    internal sealed class FanatecSettingsSnapshot
    {
        public string DisplayMode { get; private set; }
        public string IdleDisplayMode { get; private set; }
        public int IdleDisplayMinutes { get; private set; }
        public bool ItmEnabled { get; private set; }
        public bool ItmShowLapTotal { get; private set; }
        public bool ItmShowPositionTotal { get; private set; }
        public bool ItmShowClassPosition { get; private set; }
        public byte ItmDefaultPage { get; private set; }
        public bool ItmKeepOnDuringGame { get; private set; }
        public bool ItmBlankWhenIdle { get; private set; }

        /// <summary>
        /// The wheel's encoder mode, or null when the stored document never had
        /// one. Kept as a string, and absent rather than defaulted, so a value
        /// this build doesn't recognise still round-trips; it is only validated
        /// when a tuning command is actually sent.
        /// </summary>
        public string EncoderMode { get; private set; }

        /// <summary>The Button Lighting tab's settings. Never null.</summary>
        public ButtonLightingSettings ButtonLighting { get; private set; } = ButtonLightingSettings.Default;

        public static FanatecSettingsSnapshot Defaults() => new FanatecSettingsSnapshot
        {
            DisplayMode = DisplaySettings.DefaultMode,
            IdleDisplayMode = DisplaySettings.DefaultIdleMode,
            IdleDisplayMinutes = DisplaySettings.DefaultIdleMinutes,
            ItmEnabled = DisplaySettings.DefaultItmEnabled,
            ItmShowLapTotal = DisplaySettings.DefaultShowLapTotal,
            ItmShowPositionTotal = DisplaySettings.DefaultShowPositionTotal,
            ItmShowClassPosition = DisplaySettings.DefaultShowClassPosition,
            ItmDefaultPage = DisplaySettings.DefaultItmDefaultPage,
            ItmKeepOnDuringGame = DisplaySettings.DefaultItmKeepOnDuringGame,
            ItmBlankWhenIdle = DisplaySettings.DefaultItmBlankWhenIdle,
            EncoderMode = null,
        };

        /// <summary>
        /// Reads the typed settings out of a stored document. Missing or null
        /// values fall back to defaults, so a partial document still yields a
        /// usable device.
        /// </summary>
        public static FanatecSettingsSnapshot FromJson(JObject source)
        {
            int? rawIdleMinutes = (int?)source["idleDisplayMinutes"];
            int idleMinutes = rawIdleMinutes.HasValue && rawIdleMinutes.Value >= 0
                ? rawIdleMinutes.Value
                : DisplaySettings.DefaultIdleMinutes;

            return new FanatecSettingsSnapshot
            {
                DisplayMode = (string)source["displayMode"] ?? DisplaySettings.DefaultMode,
                IdleDisplayMode = (string)source["idleDisplayMode"] ?? DisplaySettings.DefaultIdleMode,
                IdleDisplayMinutes = idleMinutes,
                ItmEnabled = (bool?)source["itmEnabled"] ?? DisplaySettings.DefaultItmEnabled,
                ItmShowLapTotal = (bool?)source["itmShowLapTotal"] ?? DisplaySettings.DefaultShowLapTotal,
                ItmShowPositionTotal =
                    (bool?)source["itmShowPositionTotal"] ?? DisplaySettings.DefaultShowPositionTotal,
                ItmShowClassPosition =
                    (bool?)source["itmShowClassPosition"] ?? DisplaySettings.DefaultShowClassPosition,
                ItmDefaultPage = (byte?)source["itmDefaultPage"] ?? DisplaySettings.DefaultItmDefaultPage,
                ItmKeepOnDuringGame =
                    (bool?)source["itmKeepOnDuringGame"] ?? DisplaySettings.DefaultItmKeepOnDuringGame,
                ItmBlankWhenIdle =
                    (bool?)source["itmBlankWhenIdle"] ?? DisplaySettings.DefaultItmBlankWhenIdle,
                EncoderMode = (string)source["encoderMode"],
                ButtonLighting = ReadButtonLighting(source["buttonLighting"] as JObject),
            };
        }

        private static ButtonLightingSettings ReadButtonLighting(JObject source)
        {
            if (source == null)
                return ButtonLightingSettings.Default;

            var colors = (source["colors"] as JArray)?.Select(c => c.Type == JTokenType.String ? (string)c : null).ToList();
            return new ButtonLightingSettings(
                colors,
                source["whileRunning"]?.Type == JTokenType.String ? (string)source["whileRunning"] : null,
                source["onExit"]?.Type == JTokenType.String ? (string)source["onExit"] : null,
                source["savedToWheel"]?.Type == JTokenType.String ? (string)source["savedToWheel"] : null);
        }

        private static JObject WriteButtonLighting(ButtonLightingSettings lighting)
        {
            var result = new JObject
            {
                ["whileRunning"] = lighting.WhileRunning,
                ["onExit"] = lighting.OnExit,
            };
            if (lighting.Colors != null)
                result["colors"] = new JArray(lighting.Colors.Cast<object>().ToArray());
            if (lighting.SavedToWheel != null)
                result["savedToWheel"] = lighting.SavedToWheel;
            return result;
        }

        /// <summary>Writes these values into a document being persisted.</summary>
        public void WriteTo(JObject target)
        {
            target["displayMode"] = DisplayMode;
            target["idleDisplayMode"] = IdleDisplayMode;
            target["idleDisplayMinutes"] = IdleDisplayMinutes;
            target["itmEnabled"] = ItmEnabled;
            target["itmShowLapTotal"] = ItmShowLapTotal;
            target["itmShowPositionTotal"] = ItmShowPositionTotal;
            target["itmShowClassPosition"] = ItmShowClassPosition;
            target["itmDefaultPage"] = ItmDefaultPage;
            target["itmKeepOnDuringGame"] = ItmKeepOnDuringGame;
            target["itmBlankWhenIdle"] = ItmBlankWhenIdle;
            // Never set stays absent, like the encoder mode below.
            if (!ReferenceEquals(ButtonLighting, ButtonLightingSettings.Default))
                target["buttonLighting"] = WriteButtonLighting(ButtonLighting);

            // Absent stays absent: writing a null would turn "never set" into a
            // stored value and change what a later build reads.
            if (EncoderMode != null)
                target["encoderMode"] = EncoderMode;
            else
                target.Remove("encoderMode");
        }

        // Deliberately no ToDisplaySettings(): the live DisplaySettings is
        // never replaced, so it is copied into field by field.

        public FanatecSettingsSnapshot WithDisplay(DisplaySettings display) =>
            new FanatecSettingsSnapshot
            {
                DisplayMode = display.DisplayMode ?? DisplaySettings.DefaultMode,
                IdleDisplayMode = display.IdleDisplayMode ?? DisplaySettings.DefaultIdleMode,
                IdleDisplayMinutes = display.IdleDisplayMinutes >= 0
                    ? display.IdleDisplayMinutes
                    : DisplaySettings.DefaultIdleMinutes,
                ItmEnabled = display.ItmEnabled,
                ItmShowLapTotal = display.ItmShowLapTotal,
                ItmShowPositionTotal = display.ItmShowPositionTotal,
                ItmShowClassPosition = display.ItmShowClassPosition,
                ItmDefaultPage = display.ItmDefaultPage,
                ItmKeepOnDuringGame = display.ItmKeepOnDuringGame,
                ItmBlankWhenIdle = display.ItmBlankWhenIdle,
                EncoderMode = EncoderMode,
                ButtonLighting = ButtonLighting,
            };

        public FanatecSettingsSnapshot WithEncoderMode(string encoderMode) =>
            new FanatecSettingsSnapshot
            {
                DisplayMode = DisplayMode,
                IdleDisplayMode = IdleDisplayMode,
                IdleDisplayMinutes = IdleDisplayMinutes,
                ItmEnabled = ItmEnabled,
                ItmShowLapTotal = ItmShowLapTotal,
                ItmShowPositionTotal = ItmShowPositionTotal,
                ItmShowClassPosition = ItmShowClassPosition,
                ItmDefaultPage = ItmDefaultPage,
                ItmKeepOnDuringGame = ItmKeepOnDuringGame,
                ItmBlankWhenIdle = ItmBlankWhenIdle,
                EncoderMode = encoderMode,
                ButtonLighting = ButtonLighting,
            };

        public FanatecSettingsSnapshot WithButtonLighting(ButtonLightingSettings buttonLighting) =>
            new FanatecSettingsSnapshot
            {
                DisplayMode = DisplayMode,
                IdleDisplayMode = IdleDisplayMode,
                IdleDisplayMinutes = IdleDisplayMinutes,
                ItmEnabled = ItmEnabled,
                ItmShowLapTotal = ItmShowLapTotal,
                ItmShowPositionTotal = ItmShowPositionTotal,
                ItmShowClassPosition = ItmShowClassPosition,
                ItmDefaultPage = ItmDefaultPage,
                ItmKeepOnDuringGame = ItmKeepOnDuringGame,
                ItmBlankWhenIdle = ItmBlankWhenIdle,
                EncoderMode = EncoderMode,
                ButtonLighting = buttonLighting ?? ButtonLightingSettings.Default,
            };
    }
}
