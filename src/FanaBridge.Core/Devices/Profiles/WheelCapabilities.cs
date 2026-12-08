using System.Linq;
using FanaBridge.Core.Rumble;

namespace FanaBridge.Core.Devices.Profiles
{
    /// <summary>
    /// Runtime view of a wheel's hardware capabilities, computed from a
    /// <see cref="WheelProfile"/>.  Provides the derived counts and flags
    /// that the driver and SimHub integration layers need.
    ///
    /// This is NOT the source of truth — the <see cref="WheelProfile"/> JSON
    /// is.  This class exists so that downstream code doesn't need to
    /// repeatedly query/filter the LED list.
    /// </summary>
    public class WheelCapabilities
    {
        /// <summary>Full product name.</summary>
        public string Name { get; }

        /// <summary>Short display name for SimHub UI.</summary>
        public string ShortName { get; }

        /// <summary>Display type.</summary>
        public DisplayType Display { get; }

        /// <summary>Physical panel technology behind a basic display (Unknown when unclassified).</summary>
        public DisplayPanel DisplayPanel { get; }

        /// <summary>ITM display wire id — which device the ITM screen is (base=1, wheel OLED/PBME/GTSWX=3, Bentley=4).</summary>
        public byte ItmDeviceId { get; }

        /// <summary>
        /// True when this device has a basic OLED display and therefore offers the
        /// built-in Fanatec logo screens (normal and inverted).
        /// </summary>
        public bool HasLogoScreens => Display == DisplayType.Basic && DisplayPanel == DisplayPanel.Oled;

        /// <summary>The source profile this was built from (null for the None sentinel).</summary>
        public WheelProfile Profile { get; }

        /// <summary>Whether the active profile is built-in or user-created.</summary>
        public ProfileSource? ProfileSource { get; }

        /// <summary>
        /// For user profiles, the disk file path.  For built-in profiles,
        /// the embedded resource name.  Null for the None sentinel.
        /// </summary>
        public string ProfileSourcePath { get; }

        // ── Derived LED counts ───────────────────────────────────────────

        /// <summary>Number of RevRgb LEDs — col03 subcmd 0x00.</summary>
        public int RevRgbCount { get; }

        /// <summary>Number of FlagRgb LEDs — col03 subcmd 0x01.</summary>
        public int FlagRgbCount { get; }

        /// <summary>Number of ButtonRgb LEDs — col03 subcmd 0x02.</summary>
        public int ButtonRgbCount { get; }

        /// <summary>Number of ButtonAuxIntensity LEDs — col03 subcmd 0x03 overflow slots.</summary>
        public int ButtonAuxIntensityCount { get; }

        /// <summary>Number of LegacyRevOnOff LEDs — col01 bitmask.</summary>
        public int LegacyRevOnOffCount { get; }

        /// <summary>Number of LegacyRevStripe LEDs — col01 RGB333 (typically 1).</summary>
        public int LegacyRevStripeCount { get; }

        /// <summary>Number of LegacyRev3Bit LEDs — col01 subcmd 0x0A.</summary>
        public int LegacyRev3BitCount { get; }

        /// <summary>Number of LegacyFlag3Bit LEDs — col01 subcmd 0x0B.</summary>
        public int LegacyFlag3BitCount { get; }

        /// <summary>Rev + Flag count (all rev-like and flag-like channels) — used for LedModuleOptions.LedCount.</summary>
        public int RevFlagCount { get; }

        /// <summary>ButtonRgb + ButtonAuxIntensity count — "button" LEDs for SimHub.</summary>
        public int ButtonLedCount { get; }

        /// <summary>Total LED count across all channels.</summary>
        public int AllLedCount { get; }

        /// <summary>
        /// Pixel encoding for the ButtonRgb channel.
        /// See <see cref="WheelProfile.ColorFormat"/>.
        /// </summary>
        public ColorFormat ColorFormat { get; }

        // ── Convenience flags ────────────────────────────────────────────

        public bool HasRevRgb => RevRgbCount > 0;
        public bool HasFlagRgb => FlagRgbCount > 0;
        public bool HasLegacyRevOnOff => LegacyRevOnOffCount > 0;
        public bool HasLegacyRevStripe => LegacyRevStripeCount > 0;
        public bool HasLegacyRev3Bit => LegacyRev3BitCount > 0;
        public bool HasLegacyFlag3Bit => LegacyFlag3BitCount > 0;
        public bool HasLeds => AllLedCount > 0;
        public bool HasEncoders { get; }

        /// <summary>Whether this profile has been tested on physical hardware.</summary>
        public bool Verified { get; }

        /// <summary>Vibration motors in the rim that a host can drive; 0 for none.</summary>
        public int RumbleMotorCount { get; }

        public bool HasRumble => RumbleMotorCount > 0;

        /// <summary>
        /// Checks whether a SimHub device built from <paramref name="registered"/>
        /// needs a SimHub restart to fully reflect this capabilities set.
        /// Returns a human-readable reason string, or null if no restart is needed.
        /// </summary>
        /// <remarks>
        /// Most output switches live: the device instance resolves its
        /// capabilities override-aware each frame and hot-swaps the LED and ITM
        /// drivers. A device registered without LEDs can't start driving them,
        /// though, and the device's tabs never switch. SimHub builds the
        /// LED editor (sized from the LED counts), the Screen tab (shown for a
        /// display, with the controls and page catalog for its type and ITM
        /// device) and the Tuning tab (shown for encoders) once per device, and
        /// keeps them for the session.
        /// </remarks>
        public string GetRestartReason(WheelCapabilities registered)
        {
            if (registered == null)
                return null;

            if (RevFlagCount != registered.RevFlagCount || ButtonLedCount != registered.ButtonLedCount)
            {
                return AllLedCount == registered.AllLedCount
                    ? "LED layout changed"
                    : "LED count changed (" + registered.AllLedCount + " → " + AllLedCount + ")";
            }

            if (Display != registered.Display)
                return "Display changed (" + DisplayLabel(registered.Display) + " → " + DisplayLabel(Display) + ")";

            if (HasLogoScreens != registered.HasLogoScreens)
                return HasLogoScreens ? "Built-in screens added" : "Built-in screens removed";

            if (Display == DisplayType.Itm && ItmDeviceId != registered.ItmDeviceId)
                return "ITM display changed (device " + registered.ItmDeviceId + " → " + ItmDeviceId + ")";

            if (HasEncoders != registered.HasEncoders)
                return HasEncoders ? "Encoders added" : "Encoders removed";
            if (HasRumble != registered.HasRumble)
                return HasRumble ? "Vibration motors added" : "Vibration motors removed";

            return null;
        }

        private static string DisplayLabel(DisplayType display)
        {
            switch (display)
            {
                case DisplayType.Basic: return "basic";
                case DisplayType.Itm: return "ITM";
                default: return "none";
            }
        }

        // ── Constructors ─────────────────────────────────────────────────

        /// <summary>
        /// Builds a capabilities object from a loaded wheel profile.
        /// </summary>
        public WheelCapabilities(WheelProfile profile)
        {
            Profile = profile ?? throw new System.ArgumentNullException(nameof(profile));
            // A blank name is no name: readers fall back with "ShortName ?? Name".
            Name = string.IsNullOrWhiteSpace(profile.Name) ? null : profile.Name;
            ShortName = string.IsNullOrWhiteSpace(profile.ShortName) ? null : profile.ShortName;
            Display = profile.DisplayType;
            DisplayPanel = profile.DisplayPanel;
            ItmDeviceId = profile.ItmDeviceId;
            ProfileSource = profile.Source;
            ProfileSourcePath = profile.SourcePath;

            RevRgbCount = profile.RevRgbCount;
            FlagRgbCount = profile.FlagRgbCount;
            ButtonRgbCount = profile.ButtonRgbCount;
            ButtonAuxIntensityCount = profile.ButtonAuxIntensityCount;
            LegacyRevOnOffCount = profile.LegacyRevOnOffCount;
            LegacyRevStripeCount = profile.LegacyRevStripeCount;
            LegacyRev3BitCount = profile.LegacyRev3BitCount;
            LegacyFlag3BitCount = profile.LegacyFlag3BitCount;
            RevFlagCount = profile.RevFlagCount;
            ButtonLedCount = profile.ButtonLedCount;
            AllLedCount = profile.TotalLedCount;
            ColorFormat = profile.ColorFormat;
            HasEncoders = profile.Leds.Any(l => l.Role == LedRole.Encoder);
            Verified = profile.Verified;
            RumbleMotorCount = profile.RumbleMotors >= RumbleEncoder.MotorCount ? RumbleEncoder.MotorCount : 0;
        }

        /// <summary>Private constructor for the None sentinel.</summary>
        private WheelCapabilities()
        {
            Name = null;
            ShortName = null;
            Display = DisplayType.None;
            Verified = true;
        }

        // ── Null object ──────────────────────────────────────────────────

        /// <summary>
        /// Represents "no wheel connected" or "not yet identified".
        /// All capabilities are zeroed — this is not a real device config.
        /// </summary>
        public static WheelCapabilities None { get; } = new WheelCapabilities();
    }
}
