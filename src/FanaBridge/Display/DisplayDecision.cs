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
        /// <paramref name="gameRunning"/> picks between the in-game mode and the
        /// no-game choice, which are set independently;
        /// <paramref name="hasTelemetry"/> says whether the game has supplied a
        /// sample for the modes that draw one.
        /// </summary>
        public static DisplayContent Decide(
            bool gameRunning,
            bool hasTelemetry,
            DisplaySettings settings,
            bool hasLogoScreens,
            TimeSpan idleElapsed)
        {
            string displayMode = settings?.DisplayMode ?? DisplaySettings.DefaultMode;

            if (gameRunning)
            {
                if (displayMode == DisplaySettings.ModeNone)
                    return DisplayContent.LeaveAlone;
                if (hasLogoScreens && displayMode == DisplaySettings.ModeLogo)
                    return DisplayContent.Logo;
                if (hasLogoScreens && displayMode == DisplaySettings.ModeLogoInverted)
                    return DisplayContent.LogoInverted;

                // Everything else draws telemetry. With no sample there is nothing
                // current to draw, and the last values must not stay up.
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
                        // Includes a logo mode saved for a wheel that cannot show it.
                        return DisplayContent.Gear;
                }
            }

            if (hasLogoScreens)
            {
                string idleMode = settings?.IdleDisplayMode ?? DisplaySettings.DefaultIdleMode;
                DisplayContent? idleScreen = null;
                if (idleMode == DisplaySettings.IdleModeLogo)
                    idleScreen = DisplayContent.Logo;
                else if (idleMode == DisplaySettings.IdleModeLogoInverted)
                    idleScreen = DisplayContent.LogoInverted;

                if (idleScreen.HasValue)
                {
                    int limitMinutes = settings?.IdleDisplayMinutes ?? DisplaySettings.DefaultIdleMinutes;
                    if (limitMinutes <= 0 || idleElapsed < TimeSpan.FromMinutes(limitMinutes))
                        return idleScreen.Value;
                }
            }

            // Blank. With "None" nothing of FanaBridge's is left once that is done,
            // so the display is given up as well.
            return displayMode == DisplaySettings.ModeNone
                ? DisplayContent.LeaveAlone
                : DisplayContent.Blank;
        }
    }
}
