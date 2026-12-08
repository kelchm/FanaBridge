using System;
using System.IO;
using System.Linq;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Devices;
using FanaBridge.Settings;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Plugin.Devices
{
    /// <summary>
    /// Issue #189: one bad user profile must not cost SimHub its devices.
    /// Registration throwing reaches SimHub, which is asking every vendor's
    /// registry for its devices at the time.
    /// </summary>
    public class DeviceRegistryMalformedProfileTests : IDisposable
    {
        private const string TestWheel = "FB189WHEEL";
        private const string Led = "{ \"channel\": \"revRgb\", \"hwIndex\": 0, \"role\": \"rev\", \"label\": \"Rev 1\" }";

        private readonly TempUserProfiles _profiles = new TempUserProfiles();

        public DeviceRegistryMalformedProfileTests()
        {
            PersistedPluginSettings.SettingsPathResolver =
                () => Path.Combine(Path.GetTempPath(), "fanabridge-does-not-exist.json");
        }

        public void Dispose()
        {
            PersistedPluginSettings.SettingsPathResolver = PersistedPluginSettings.DefaultSettingsPath;
            _profiles.Dispose();
        }

        private static DeviceConfig ConfigFor(string deviceTypeId) =>
            FanatecDevicesRegistry.BuildConfigs().FirstOrDefault(c => c.DeviceTypeId == deviceTypeId);

        [Fact]
        public void NullLeds_InAnyUserProfile_LeavesRegistrationWorking()
        {
            _profiles.WriteJson("fb189-null-leds.json", "{ \"schemaVersion\": 2, \"id\": \"FB189\", " +
                "\"match\": { \"wheelType\": \"" + TestWheel + "\" }, \"display\": \"basic\", \"leds\": null }");
            _profiles.Reload();

            var config = ConfigFor("Fanatec_" + TestWheel);

            Assert.NotNull(config);
            Assert.Equal(0, config.Capabilities.AllLedCount);
            Assert.NotNull(ConfigFor("Fanatec_CSLSWGT3"));
        }

        [Fact]
        public void StrayComma_InACopyOfABuiltIn_RegistersTheBuiltInInstead()
        {
            // Keeping the built-in's id makes the copy the profile its wheel
            // resolves to, so this is the case that threw.
            _profiles.WriteJson("fb189-gt3-copy.json", "{ \"schemaVersion\": 2, \"id\": \"CSLSWGT3\", " +
                "\"match\": { \"wheelType\": \"CSLSWGT3\" }, \"display\": \"basic\", " +
                "\"leds\": [ " + Led + ",, " + Led + " ] }");
            _profiles.Reload();

            var config = ConfigFor("Fanatec_CSLSWGT3");

            Assert.NotNull(config);
            Assert.Equal(ProfileSource.BuiltIn, config.Profile.Source);
        }

        [Fact]
        public void AProfileThatStillThrows_IsSkipped_AndTheRestRegister()
        {
            // Nothing loadable throws any more, so break one after it loads.
            _profiles.Write("fb189-broken.json", "FB189", TestWheel);
            _profiles.Reload();
            WheelProfileStore.GetById("FB189").Leds.Add(null);

            var configs = FanatecDevicesRegistry.BuildConfigs();

            Assert.DoesNotContain(configs, c => c.DeviceTypeId == "Fanatec_" + TestWheel);
            Assert.Contains(configs, c => c.DeviceTypeId == "Fanatec_CSLSWGT3");
            Assert.NotEmpty(new FanatecDevicesRegistry().GetDevices(() => null, swapSupported: false));
        }
    }
}
