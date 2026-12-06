namespace FanaBridge.Display
{
    /// <summary>
    /// Type-safe display configuration.
    /// Serialized to/from the device instance's JObject settings.
    /// </summary>
    public class DisplaySettings
    {
        public const string DefaultMode = "Gear";

        /// <summary>
        /// Sentinel <see cref="DisplayMode"/> meaning "disabled": FanaBridge writes
        /// nothing to the display while a game is running (beyond one blank of
        /// anything it had drawn), leaving it free for another application to drive.
        /// On ITM wheels this turns off the optional legacy gear/speed page.
        /// </summary>
        public const string ModeNone = "None";
        public const string ModeLogo = "Logo";
        public const string ModeLogoInverted = "LogoInverted";

        public const string IdleModeBlank = "Blank";
        public const string IdleModeLogo = ModeLogo;
        public const string IdleModeLogoInverted = ModeLogoInverted;
        public const string DefaultIdleMode = IdleModeBlank;
        public const int DefaultIdleMinutes = 15;

        /// <summary>
        /// What the display shows while a game is running: "None" (disabled), a
        /// telemetry mode ("Gear", "Speed", "GearAndSpeed", "GearUpshiftBrackets"),
        /// or a built-in screen ("Logo", "LogoInverted"), which counts as "Gear" on
        /// a wheel without built-in screens. On basic wheels this drives the wheel's
        /// only display; on ITM wheels it selects the optional legacy gear/speed
        /// page's mode.
        /// ITM telemetry pages themselves are firmware-driven (chosen with the wheel button).
        /// </summary>
        public string DisplayMode { get; set; } = DefaultMode;

        /// <summary>
        /// What the display shows when no game is running: "Blank" (clear what
        /// FanaBridge drew once, then write nothing), "Logo", or "LogoInverted".
        /// Anything else, and either logo on a wheel without built-in screens,
        /// counts as "Blank".
        /// </summary>
        public string IdleDisplayMode { get; set; } = DefaultIdleMode;

        /// <summary>
        /// Minutes a built-in screen stays up with no game running before the
        /// display is blanked. 0 means no limit.
        /// </summary>
        public int IdleDisplayMinutes { get; set; } = DefaultIdleMinutes;

        // ── ITM options ───────────────────────────────────────────────────

        public const bool DefaultItmEnabled = true;
        /// <summary>
        /// Whether the ITM telemetry display is enabled. Unchecking sends the firmware
        /// "ITM off" command (as the Fanatec software does); rechecking re-enables it.
        /// </summary>
        public bool ItmEnabled { get; set; } = DefaultItmEnabled;

        // Some games don't report a usable total laps or field size, producing misleading
        // "/0" or "/2" suffixes. These let the user turn the totals off per total.

        public const bool DefaultShowLapTotal = true;
        /// <summary>Show the "/total laps" suffix on the ITM lap field.</summary>
        public bool ItmShowLapTotal { get; set; } = DefaultShowLapTotal;

        public const bool DefaultShowPositionTotal = true;
        /// <summary>Show the "/field size" suffix on the ITM position field.</summary>
        public bool ItmShowPositionTotal { get; set; } = DefaultShowPositionTotal;

        public const bool DefaultShowClassPosition = false;
        /// <summary>
        /// Show position and field size within the player's car class during multi-class races,
        /// falling back to overall when class data is unavailable or in single-class races.
        /// </summary>
        public bool ItmShowClassPosition { get; set; } = DefaultShowClassPosition;

        public const byte DefaultItmDefaultPage = 1;   // Lap Info
        /// <summary>
        /// The ITM page (wire page number) forced when the display starts. The wheel's display
        /// button navigates from there. Defaults to page 1 (Lap Info). Valid page numbers depend
        /// on the display device — see <c>ItmDeviceCatalog.PagesFor</c>.
        /// </summary>
        public byte ItmDefaultPage { get; set; } = DefaultItmDefaultPage;

        public const bool DefaultItmKeepOnDuringGame = false;
        /// <summary>
        /// When true, ITM switched off by other software is switched back on, to the telemetry
        /// page the display was showing: during a game, and in the first seconds after the
        /// wheelbase connects, a wheel is attached or Fanatec's background service starts; and,
        /// where the wheel's tuning-menu button is followed, whenever it wasn't just used. See
        /// <see cref="FanaBridge.Core.Display.Session.ItmLifecycleController"/>.
        /// </summary>
        public bool ItmKeepOnDuringGame { get; set; } = DefaultItmKeepOnDuringGame;

        public const bool DefaultItmBlankWhenIdle = true;
        /// <summary>
        /// When true, ITM is switched off while no game is running, so the display is dark
        /// rather than showing an ITM page with empty fields, and back on when a game starts.
        /// </summary>
        public bool ItmBlankWhenIdle { get; set; } = DefaultItmBlankWhenIdle;
    }
}
