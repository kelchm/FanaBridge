using System;
using FanaBridge.Display;
using Xunit;

namespace FanaBridge.Tests.Plugin.Display
{
    public class DisplayDecisionTests
    {
        private static DisplayContent Decide(
            DisplaySettings? settings, bool gameRunning, bool hasLogoScreens = true,
            bool hasTelemetry = true, int idleSeconds = 0) =>
            DisplayDecision.Decide(
                gameRunning, gameRunning && hasTelemetry, settings, hasLogoScreens,
                TimeSpan.FromSeconds(idleSeconds));

        [Theory]
        [InlineData("None", true, DisplayContent.LeaveAlone)]
        [InlineData("Gear", true, DisplayContent.Gear)]
        [InlineData("Speed", true, DisplayContent.Speed)]
        [InlineData("GearAndSpeed", true, DisplayContent.GearAndSpeed)]
        [InlineData("GearUpshiftBrackets", true, DisplayContent.GearUpshiftBrackets)]
        [InlineData("Logo", true, DisplayContent.Logo)]
        [InlineData("Logo", false, DisplayContent.Gear)]
        [InlineData("LogoInverted", true, DisplayContent.LogoInverted)]
        [InlineData("LogoInverted", false, DisplayContent.Gear)]
        [InlineData("UnknownMode", true, DisplayContent.Gear)]
        public void InGame_SelectsExpectedContent(
            string displayMode, bool hasLogoScreens, DisplayContent expected)
        {
            var settings = new DisplaySettings { DisplayMode = displayMode };

            Assert.Equal(expected, Decide(settings, gameRunning: true, hasLogoScreens));
        }

        [Theory]
        // A running game with no sample yet: a built-in screen and "None" do not
        // need one, the telemetry modes have nothing current to show.
        [InlineData("None", true, DisplayContent.LeaveAlone)]
        [InlineData("Logo", true, DisplayContent.Logo)]
        [InlineData("LogoInverted", true, DisplayContent.LogoInverted)]
        [InlineData("Logo", false, DisplayContent.Blank)]
        [InlineData("Gear", true, DisplayContent.Blank)]
        [InlineData("Speed", true, DisplayContent.Blank)]
        [InlineData("GearAndSpeed", true, DisplayContent.Blank)]
        [InlineData("GearUpshiftBrackets", true, DisplayContent.Blank)]
        public void InGame_WithoutASample_NeverShowsTheNoGameChoice(
            string displayMode, bool hasLogoScreens, DisplayContent expected)
        {
            var settings = new DisplaySettings
            {
                DisplayMode = displayMode,
                IdleDisplayMode = DisplaySettings.IdleModeLogoInverted,
                IdleDisplayMinutes = 0,
            };

            Assert.Equal(
                expected, Decide(settings, gameRunning: true, hasLogoScreens, hasTelemetry: false));
        }

        [Theory]
        // Blank always yields Blank regardless of the limit.
        [InlineData("Blank", 15, true, 0, DisplayContent.Blank)]
        [InlineData("Blank", 0, true, 0, DisplayContent.Blank)]
        // A screen within the limit, at the boundary, past it, and with no limit.
        [InlineData("Logo", 15, true, 0, DisplayContent.Logo)]
        [InlineData("Logo", 15, true, 899, DisplayContent.Logo)]
        [InlineData("Logo", 15, true, 900, DisplayContent.Blank)]
        [InlineData("Logo", 15, true, 901, DisplayContent.Blank)]
        [InlineData("Logo", 0, true, 360000, DisplayContent.Logo)]
        [InlineData("LogoInverted", 5, true, 299, DisplayContent.LogoInverted)]
        [InlineData("LogoInverted", 5, true, 300, DisplayContent.Blank)]
        [InlineData("LogoInverted", 0, true, 360000, DisplayContent.LogoInverted)]
        // A wheel without the screens, and a value that is not a screen, are Blank.
        [InlineData("Logo", 15, false, 0, DisplayContent.Blank)]
        [InlineData("LogoInverted", 15, false, 0, DisplayContent.Blank)]
        [InlineData("Off", 15, true, 0, DisplayContent.Blank)]
        [InlineData("UnknownIdle", 15, true, 0, DisplayContent.Blank)]
        public void WithNoGame_FollowsTheNoGameChoice(
            string idleMode, int idleMinutes, bool hasLogoScreens, int idleSeconds, DisplayContent expected)
        {
            var settings = new DisplaySettings
            {
                DisplayMode = "Gear",
                IdleDisplayMode = idleMode,
                IdleDisplayMinutes = idleMinutes,
            };

            Assert.Equal(
                expected, Decide(settings, gameRunning: false, hasLogoScreens, idleSeconds: idleSeconds));
        }

        [Theory]
        // The two are set independently: with no game, the in-game choice of a
        // built-in screen counts for nothing.
        [InlineData("Logo", "Blank", 15, 0, DisplayContent.Blank)]
        [InlineData("Logo", "LogoInverted", 15, 899, DisplayContent.LogoInverted)]
        [InlineData("Logo", "LogoInverted", 15, 900, DisplayContent.Blank)]
        [InlineData("LogoInverted", "Logo", 0, 360000, DisplayContent.Logo)]
        public void BuiltInScreenMode_WithNoGame_FollowsTheNoGameChoice(
            string displayMode, string idleMode, int idleMinutes, int idleSeconds, DisplayContent expected)
        {
            var settings = new DisplaySettings
            {
                DisplayMode = displayMode,
                IdleDisplayMode = idleMode,
                IdleDisplayMinutes = idleMinutes,
            };

            Assert.Equal(expected, Decide(settings, gameRunning: false, idleSeconds: idleSeconds));
        }

        [Theory]
        // Disabled with no game: a no-game screen still shows for its time, and
        // otherwise the display is given up rather than merely blanked.
        [InlineData("Blank", 15, 0, true, DisplayContent.LeaveAlone)]
        [InlineData("Logo", 15, 60, true, DisplayContent.Logo)]
        [InlineData("Logo", 15, 900, true, DisplayContent.LeaveAlone)]
        [InlineData("Logo", 0, 360000, true, DisplayContent.Logo)]
        [InlineData("Logo", 15, 60, false, DisplayContent.LeaveAlone)]
        public void Disabled_WithNoGame_ShowsTheNoGameScreenOrLeavesTheDisplayAlone(
            string idleMode, int idleMinutes, int idleSeconds, bool hasLogoScreens, DisplayContent expected)
        {
            var settings = new DisplaySettings
            {
                DisplayMode = DisplaySettings.ModeNone,
                IdleDisplayMode = idleMode,
                IdleDisplayMinutes = idleMinutes,
            };

            Assert.Equal(
                expected, Decide(settings, gameRunning: false, hasLogoScreens, idleSeconds: idleSeconds));
        }

        [Fact]
        public void NoGame_WithNullSettings_ReturnsBlank()
        {
            Assert.Equal(DisplayContent.Blank, Decide(null, gameRunning: false));
        }
    }
}
