using FanaBridge.Core.Devices.Profiles;
using Xunit;

namespace FanaBridge.Tests.Core.Devices.Profiles
{
    public class DeviceConfigTests
    {
        private static DeviceConfig ConfigFor(string? wheelType, string? moduleType = null) =>
            new DeviceConfig
            {
                Profile = new WheelProfile
                {
                    Id = "test",
                    Match = wheelType == null && moduleType == null
                        ? null
                        : new ProfileMatch { WheelType = wheelType, ModuleType = moduleType },
                },
            };

        [Theory]
        [InlineData("PSWBMW", null, true, "PSWBMW", null, true)]
        [InlineData("pswbmw", null, true, "PSWBMW", null, true)]
        [InlineData("PSWBMW", null, false, "PSWBMW", null, false)]
        [InlineData("PSWBMW", null, true, "CSSWRS", null, false)]
        [InlineData("PHUB", "PBME", true, "PHUB", "PBME", true)]
        [InlineData("PHUB", null, true, "PHUB", "PBME", false)]
        [InlineData("PHUB", "PBME", true, "PHUB", null, false)]
        // A module FanaBridge can't name is still a module.
        [InlineData("CSUHV2", null, true, "CSUHV2", "UNKNOWN03", false)]
        [InlineData("CSUHV2", "PBME", true, "CSUHV2", "UNKNOWN03", false)]
        [InlineData("CSUHV2", "unknown03", true, "CSUHV2", "UNKNOWN03", true)]
        public void MatchesExactly_OnWheelAndModule(
            string wheelType, string? moduleType,
            bool detected, string attachedWheel, string? attachedModule, bool expected)
        {
            Assert.Equal(expected,
                ConfigFor(wheelType, moduleType).MatchesAttachment(detected, attachedWheel, attachedModule));
        }

        // An unrecognized rim is detected with no code; a profile with no wheel
        // code must not claim it.
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void ConfigWithoutWheelCode_NeverMatchesAnUnrecognizedRim(string? wheelType)
        {
            var noMatchBlock = ConfigFor(null);
            var noWheelType = ConfigFor(wheelType, "PBME");

            Assert.False(noMatchBlock.MatchesAttachment(true, null, null));
            Assert.False(noMatchBlock.MatchesAttachment(true, "", null));
            Assert.False(noWheelType.MatchesAttachment(true, null, "PBME"));
            Assert.False(noWheelType.MatchesAttachment(true, "", "PBME"));
        }

        [Fact]
        public void LogoFileNames_Wheel_IsItsOwnLogoOnly()
        {
            Assert.Equal(
                new[] { "Fanatec_PSWBMW.png", "Fanatec_PSWBMW.jpg" },
                ConfigFor("PSWBMW").LogoFileNames);
        }

        // Hubs that share a module share its logo, without sharing a parent id.
        // A device's own logo, in either format, comes before the shared one.
        [Fact]
        public void LogoFileNames_HubModule_FallsBackToTheModuleLogo()
        {
            Assert.Equal(
                new[]
                {
                    "Fanatec_CSUHV2_PBME.png", "Fanatec_CSUHV2_PBME.jpg",
                    "Fanatec_Module_PBME.png", "Fanatec_Module_PBME.jpg",
                },
                ConfigFor("CSUHV2", "PBME").LogoFileNames);
        }

        // SimHub's Add-device list shows a module on its own and a hub on its own.
        [Fact]
        public void ModuleAndHubLogoFileNames_NameEachPartAlone()
        {
            var config = ConfigFor("CSUHV2", "PBME");

            Assert.Equal(new[] { "Fanatec_Module_PBME.png", "Fanatec_Module_PBME.jpg" }, config.ModuleLogoFileNames);
            Assert.Equal(new[] { "Fanatec_CSUHV2.png", "Fanatec_CSUHV2.jpg" }, config.HubLogoFileNames);
            Assert.Empty(ConfigFor("PSWBMW").ModuleLogoFileNames);
        }
    }
}
