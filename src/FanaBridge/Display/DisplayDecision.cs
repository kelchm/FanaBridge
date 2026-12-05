using System;

namespace FanaBridge.Display
{
    /// <summary>
    /// What the basic 7-segment / OLED display should show right now.
    /// </summary>
    public enum DisplayContent
    {
        /// <summary>Do not drive the display; blank once and release ownership if previously driven.</summary>
        LeaveAlone,

        /// <summary>Blank once if content was showing, then stay dark while idle.</summary>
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
        /// </summary>
        public static DisplayContent Decide(
            bool gameRunning,
            DisplaySettings settings,
            bool hasLogoScreens,
            TimeSpan idleElapsed)
        {
            if (gameRunning)
            {
                string displayMode = settings?.DisplayMode ?? DisplaySettings.DefaultMode;
                switch (displayMode)
                {
                    case DisplaySettings.ModeNone:
                        return DisplayContent.LeaveAlone;
                    case "Speed":
                        return DisplayContent.Speed;
                    case "GearAndSpeed":
                        return DisplayContent.GearAndSpeed;
                    case "GearUpshiftBrackets":
                        return DisplayContent.GearUpshiftBrackets;
                    case DisplaySettings.ModeLogo:
                        return hasLogoScreens ? DisplayContent.Logo : DisplayContent.Gear;
                    case DisplaySettings.ModeLogoInverted:
                        return hasLogoScreens ? DisplayContent.LogoInverted : DisplayContent.Gear;
                    case "Gear":
                    default:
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

            return DisplayContent.Blank;
        }
    }
}
