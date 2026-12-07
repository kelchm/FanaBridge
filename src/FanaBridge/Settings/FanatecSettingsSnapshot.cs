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

        /// <summary>
        /// The wheel's encoder mode, or null when the stored document never had
        /// one. Kept as a string, and absent rather than defaulted, so a value
        /// this build doesn't recognise still round-trips; it is only validated
        /// when a tuning command is actually sent.
        /// </summary>
        public string EncoderMode { get; private set; }

        /// <summary>The Base lighting section's settings. Never null.</summary>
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
                EncoderMode = (string)source["encoderMode"],
                ButtonLighting = ReadButtonLighting(source["buttonLighting"] as JObject),
            };
        }

        // A level that isn't a whole number in range is unreadable, like a missing one.
        private static int? ReadLevel(JToken token)
        {
            if (token.Type != JTokenType.Integer)
                return null;
            try
            {
                return (int)token;
            }
            catch (System.OverflowException)
            {
                return null;
            }
        }

        private static ButtonLightingSettings ReadButtonLighting(JObject source)
        {
            if (source == null)
                return ButtonLightingSettings.Default;

            var colors = (source["colors"] as JArray)?.Select(c => c.Type == JTokenType.String ? (string)c : null).ToList();
            var brightness = (source["brightness"] as JArray)?.Select(ReadLevel).ToList();
            return new ButtonLightingSettings(
                colors,
                brightness,
                source["whileRunning"]?.Type == JTokenType.String ? (string)source["whileRunning"] : null,
                source["onExit"]?.Type == JTokenType.String ? (string)source["onExit"] : null,
                source["savedToWheel"]?.Type == JTokenType.String ? (string)source["savedToWheel"] : null);
        }

        // Writes the lighting into the stored object, keeping any part of it
        // this build doesn't know. Removes the object when it holds nothing
        // but defaults. A template leaves out what was saved to this wheel:
        // another wheel it is applied to hasn't had it.
        private static void WriteButtonLighting(JObject target, ButtonLightingSettings lighting, bool forTemplate)
        {
            var result = target["buttonLighting"] as JObject ?? new JObject();
            result["whileRunning"] = lighting.WhileRunning;
            result["onExit"] = lighting.OnExit;
            SetOrRemove(result, "colors", lighting.Colors == null ? null : new JArray(lighting.Colors.Cast<object>().ToArray()));
            SetOrRemove(result, "brightness", lighting.Brightness == null ? null : new JArray(lighting.Brightness.Cast<object>().ToArray()));
            SetOrRemove(result, "savedToWheel", forTemplate || lighting.SavedToWheel == null ? null : new JValue(lighting.SavedToWheel));

            bool onlyDefaults = result.Count == 2
                && lighting.WhileRunning == ButtonLightingSettings.Default.WhileRunning
                && lighting.OnExit == ButtonLightingSettings.Default.OnExit;
            if (onlyDefaults)
                target.Remove("buttonLighting");
            else
                target["buttonLighting"] = result;
        }

        private static void SetOrRemove(JObject target, string name, JToken value)
        {
            if (value == null)
                target.Remove(name);
            else
                target[name] = value;
        }

        /// <summary>Writes these values into a document being persisted.</summary>
        public void WriteTo(JObject target, bool forTemplate = false)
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
            // All defaults stays absent, like the encoder mode below.
            WriteButtonLighting(target, ButtonLighting, forTemplate);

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
                EncoderMode = EncoderMode,
                ButtonLighting = buttonLighting ?? ButtonLightingSettings.Default,
            };
    }
}
