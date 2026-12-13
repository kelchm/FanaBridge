namespace FanaBridge.Display
{
    /// <summary>
    /// What a device's display is set to show: one immutable set of values.
    /// </summary>
    /// <remarks>
    /// The device's settings owner holds the current one, the display and ITM
    /// drivers are handed it once a frame, and the Screen page edits by asking
    /// the owner to replace it. Nothing changes one in place, so a reader
    /// always has values that were stored together.
    /// </remarks>
    public sealed record DisplaySettings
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
        public const string IdleModeItmPage = "ItmPage";
        // The ITM page stays up until the next game, as it always has; a display that can't
        // show it is blanked.
        public const string DefaultIdleMode = IdleModeItmPage;
        public const int DefaultIdleMinutes = 0;

        /// <summary>
        /// What the display shows while a game is running: "None" (disabled), a
        /// telemetry mode ("Gear", "Speed", "GearAndSpeed", "GearUpshiftBrackets"),
        /// or a built-in screen ("Logo", "LogoInverted"), which counts as "Gear" on
        /// a wheel without built-in screens. On basic wheels this drives the wheel's
        /// only display; on ITM wheels it selects the optional legacy gear/speed
        /// page's mode.
        /// ITM telemetry pages themselves are firmware-driven (chosen with the wheel button).
        /// </summary>
        public string DisplayMode { get; init; } = DefaultMode;

        /// <summary>
        /// What the display shows when no game is running: "Blank" (clear what
        /// FanaBridge drew once, then write nothing), "Logo" or "LogoInverted" on a
        /// wheel with built-in screens, or "ItmPage" (the ITM page, its fields empty)
        /// on an ITM display in the ITM mode. Anything the display can't show counts
        /// as "Blank".
        /// </summary>
        public string IdleDisplayMode { get; init; } = DefaultIdleMode;

        /// <summary>
        /// Minutes the no-game screen stays up before the display is blanked
        /// (on an ITM display, by switching ITM off). 0 means no limit.
        /// </summary>
        public int IdleDisplayMinutes { get; init; } = DefaultIdleMinutes;

        // ── ITM options ───────────────────────────────────────────────────

        public const bool DefaultItmEnabled = true;
        /// <summary>
        /// Whether the ITM telemetry display is enabled. Unchecking sends the firmware
        /// "ITM off" command (as the Fanatec software does); rechecking re-enables it.
        /// </summary>
        public bool ItmEnabled { get; init; } = DefaultItmEnabled;

        // Some games don't report a usable total laps or field size, producing misleading
        // "/0" or "/2" suffixes. These let the user turn the totals off per total.

        public const bool DefaultShowLapTotal = true;
        /// <summary>Show the "/total laps" suffix on the ITM lap field.</summary>
        public bool ItmShowLapTotal { get; init; } = DefaultShowLapTotal;

        public const bool DefaultShowPositionTotal = true;
        /// <summary>Show the "/field size" suffix on the ITM position field.</summary>
        public bool ItmShowPositionTotal { get; init; } = DefaultShowPositionTotal;

        public const bool DefaultShowClassPosition = false;
        /// <summary>
        /// Show position and field size within the player's car class during multi-class races,
        /// falling back to overall when class data is unavailable or in single-class races.
        /// </summary>
        public bool ItmShowClassPosition { get; init; } = DefaultShowClassPosition;

        public const byte DefaultItmDefaultPage = 1;   // Lap Info
        /// <summary>
        /// The ITM page (wire page number) forced when the display starts. The wheel's display
        /// button navigates from there. Defaults to page 1 (Lap Info). Valid page numbers depend
        /// on the display device — see <c>ItmDeviceCatalog.PagesFor</c>.
        /// </summary>
        public byte ItmDefaultPage { get; init; } = DefaultItmDefaultPage;

        public const bool DefaultItmKeepOnDuringGame = false;
        /// <summary>
        /// When true, ITM switched off by other software is switched back on, to the telemetry
        /// page the display was showing: during a game, and in the first seconds after the
        /// wheelbase connects, a wheel is attached or Fanatec's background service starts; and,
        /// where the wheel's tuning-menu button is followed, whenever it wasn't just used. See
        /// <see cref="FanaBridge.Core.Display.Session.ItmLifecycleController"/>.
        /// </summary>
        public bool ItmKeepOnDuringGame { get; init; } = DefaultItmKeepOnDuringGame;

    }
}
