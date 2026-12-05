using System;

namespace FanaBridge.Display
{
    /// <summary>
    /// What the basic 7-segment / OLED display should show right now.
    /// </summary>
    public enum DisplayContent
    {
        /// <summary>Blank what FanaBridge drew, give the display up, then write nothing.</summary>
        LeaveAlone,

        /// <summary>Blank what FanaBridge drew, then write nothing.</summary>
        Blank,

        Gear,
        Speed,
        GearAndSpeed,
        GearUpshiftBrackets,
        Logo,
        LogoInverted,
    }

    public static class DisplayDecision
    {
        /// <summary>
        /// Decides what the basic display should show for the current frame.
        /// <paramref name="hasTelemetry"/> says whether the running game has
        /// supplied a sample for the modes that draw one.
        /// </summary>
        public static DisplayContent Decide(
            bool gameRunning,
            bool hasTelemetry,
            DisplaySettings settings,
            bool hasLogoScreens,
            TimeSpan idleElapsed)
        {
            string displayMode = settings?.DisplayMode ?? DisplaySettings.DefaultMode;

            // Disabled: FanaBridge keeps out, game or no game.
            if (displayMode == DisplaySettings.ModeNone)
                return DisplayContent.LeaveAlone;

            // A built-in screen chosen as the mode needs no game, so it is up all
            // the time; telemetry modes fall to the idle choice when no game runs.
            DisplayContent? screen = hasLogoScreens ? ScreenFor(displayMode) : null;

            if (gameRunning)
            {
                if (screen.HasValue)
                    return screen.Value;

                // With no sample there is nothing current to draw, and the last
                // values must not stay up.
                if (!hasTelemetry)
                    return DisplayContent.Blank;

                switch (displayMode)
                {
                    case "Speed":
                        return DisplayContent.Speed;
                    case "GearAndSpeed":
                        return DisplayContent.GearAndSpeed;
                    case "GearUpshiftBrackets":
                        return DisplayContent.GearUpshiftBrackets;
                    default:
                        // Includes a built-in screen saved for a wheel that cannot show it.
                        return DisplayContent.Gear;
                }
            }

            if (hasLogoScreens && !screen.HasValue)
                screen = ScreenFor(settings?.IdleDisplayMode);

            if (screen.HasValue)
            {
                int limitMinutes = settings?.IdleDisplayMinutes ?? DisplaySettings.DefaultIdleMinutes;
                if (limitMinutes <= 0 || idleElapsed < TimeSpan.FromMinutes(limitMinutes))
                    return screen.Value;
            }

            return DisplayContent.Blank;
        }

        private static DisplayContent? ScreenFor(string mode)
        {
            switch (mode)
            {
                case DisplaySettings.ModeLogo:
                    return DisplayContent.Logo;
                case DisplaySettings.ModeLogoInverted:
                    return DisplayContent.LogoInverted;
                default:
                    return null;
            }
        }
    }
}
