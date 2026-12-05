using System;
using FanaBridge.Display;
using Xunit;

namespace FanaBridge.Tests.Plugin.Display
{
    public class DisplayDecisionTests
    {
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

            var result = DisplayDecision.Decide(
                gameRunning: true,
                hasTelemetry: true,
                settings: settings,
                hasLogoScreens: hasLogoScreens,
                idleElapsed: TimeSpan.Zero);

            Assert.Equal(expected, result);
        }

        [Theory]
        // Idle Off always yields Blank regardless of capabilities or elapsed time.
        [InlineData("Off", 15, true, 0, DisplayContent.Blank)]
        [InlineData("Off", 0, true, 0, DisplayContent.Blank)]
        // Idle Logo within limit, at boundary, past boundary, and with limit 0 (no limit).
        [InlineData("Logo", 15, true, 0, DisplayContent.Logo)]
        [InlineData("Logo", 15, true, 899, DisplayContent.Logo)]
        [InlineData("Logo", 15, true, 900, DisplayContent.Blank)]
        [InlineData("Logo", 15, true, 901, DisplayContent.Blank)]
        [InlineData("Logo", 0, true, 360000, DisplayContent.Logo)]
        // Idle LogoInverted within limit, at boundary, and with limit 0.
        [InlineData("LogoInverted", 5, true, 299, DisplayContent.LogoInverted)]
        [InlineData("LogoInverted", 5, true, 300, DisplayContent.Blank)]
        [InlineData("LogoInverted", 0, true, 360000, DisplayContent.LogoInverted)]
        // Without basic OLED capability, both logo modes fall back to Blank (Off).
        [InlineData("Logo", 15, false, 0, DisplayContent.Blank)]
        [InlineData("LogoInverted", 15, false, 0, DisplayContent.Blank)]
        // Unknown idle mode falls back to Blank.
        [InlineData("UnknownIdle", 15, true, 0, DisplayContent.Blank)]
        public void Idle_SelectsExpectedContent(
            string idleMode,
            int idleMinutes,
            bool hasLogoScreens,
            int idleElapsedSeconds,
            DisplayContent expected)
        {
            var settings = new DisplaySettings
            {
                DisplayMode = "Gear",
                IdleDisplayMode = idleMode,
                IdleDisplayMinutes = idleMinutes,
            };

            var result = DisplayDecision.Decide(
                gameRunning: false,
                hasTelemetry: false,
                settings: settings,
                hasLogoScreens: hasLogoScreens,
                idleElapsed: TimeSpan.FromSeconds(idleElapsedSeconds));

            Assert.Equal(expected, result);
        }

        [Fact]
        public void Idle_WithNullSettings_ReturnsBlank()
        {
            Assert.Equal(
                DisplayContent.Blank,
                DisplayDecision.Decide(false, false, null, hasLogoScreens: true, TimeSpan.Zero));
        }

        [Fact]
        public void Idle_InGameModeNone_DoesNotSuppressIdleLogo()
        {
            var settings = new DisplaySettings
            {
                DisplayMode = DisplaySettings.ModeNone,
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
                IdleDisplayMinutes = 15,
            };

            Assert.Equal(
                DisplayContent.Logo,
                DisplayDecision.Decide(false, false, settings, hasLogoScreens: true, TimeSpan.FromMinutes(1)));
            Assert.Equal(
                DisplayContent.LeaveAlone,
                DisplayDecision.Decide(true, true, settings, hasLogoScreens: true, TimeSpan.Zero));
        }

        [Theory]
        // A running game with no sample yet: the logo and "None" do not need one,
        // the modes that draw telemetry have nothing current to show.
        [InlineData("None", true, DisplayContent.LeaveAlone)]
        [InlineData("Logo", true, DisplayContent.Logo)]
        [InlineData("LogoInverted", true, DisplayContent.LogoInverted)]
        [InlineData("Logo", false, DisplayContent.Blank)]
        [InlineData("Gear", true, DisplayContent.Blank)]
        [InlineData("Speed", true, DisplayContent.Blank)]
        [InlineData("GearAndSpeed", true, DisplayContent.Blank)]
        [InlineData("GearUpshiftBrackets", true, DisplayContent.Blank)]
        public void InGame_WithoutASample_NeverShowsTheIdleScreen(
            string displayMode, bool hasLogoScreens, DisplayContent expected)
        {
            var settings = new DisplaySettings
            {
                DisplayMode = displayMode,
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
                IdleDisplayMinutes = 0,
            };

            Assert.Equal(
                expected,
                DisplayDecision.Decide(true, false, settings, hasLogoScreens, TimeSpan.Zero));
        }

        [Theory]
        // Mode "None" gives the display up at idle too, unless an idle screen is due.
        [InlineData("Off", 15, 0, DisplayContent.LeaveAlone)]
        [InlineData("Logo", 15, 60, DisplayContent.Logo)]
        [InlineData("Logo", 15, 900, DisplayContent.LeaveAlone)]
        public void Idle_InGameModeNone_LeavesTheDisplayAlone(
            string idleMode, int idleMinutes, int idleElapsedSeconds, DisplayContent expected)
        {
            var settings = new DisplaySettings
            {
                DisplayMode = DisplaySettings.ModeNone,
                IdleDisplayMode = idleMode,
                IdleDisplayMinutes = idleMinutes,
            };

            Assert.Equal(
                expected,
                DisplayDecision.Decide(
                    false, false, settings, hasLogoScreens: true, TimeSpan.FromSeconds(idleElapsedSeconds)));
        }
    }
}
