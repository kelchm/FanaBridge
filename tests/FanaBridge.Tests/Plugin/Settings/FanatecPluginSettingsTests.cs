using System.Collections.Generic;
using FanaBridge.Settings;
using Newtonsoft.Json;
using Xunit;

namespace FanaBridge.Tests.Plugin.Settings
{
    public class FanatecPluginSettingsTests
    {
        // The registration-time reader (PersistedPluginSettings) matches override
        // keys case-insensitively; the running plugin must too, or a hand-edited
        // key resolves differently at registration and at runtime.

        [Fact]
        public void ProfileOverrides_AssignedDictionary_MatchesKeysCaseInsensitively()
        {
            var settings = new FanatecPluginSettings
            {
                ProfileOverrides = new Dictionary<string, string> { ["pswbmw"] = "X:User" },
            };

            Assert.True(settings.ProfileOverrides.TryGetValue("PSWBMW", out var value));
            Assert.Equal("X:User", value);
        }

        [Fact]
        public void ProfileOverrides_Deserialized_MatchesKeysCaseInsensitively()
        {
            var settings = JsonConvert.DeserializeObject<FanatecPluginSettings>(
                "{ \"ProfileOverrides\": { \"pswbmw\": \"X:User\" } }");

            Assert.NotNull(settings);
            Assert.Equal("X:User", settings!.ProfileOverrides["PSWBMW"]);
        }

        [Fact]
        public void ProfileOverrides_AssignedNull_IsAnEmptyDictionary()
        {
            var settings = new FanatecPluginSettings { ProfileOverrides = null };

            Assert.NotNull(settings.ProfileOverrides);
            Assert.Empty(settings.ProfileOverrides);
        }

        [Fact]
        public void ControlMapperStamps_RoundTripThroughJson()
        {
            var settings = new FanatecPluginSettings();
            settings.SetControlMapperStamp("FS_WHEEL_SWTYPE_PSWBMW", "My rim", fromDevice: true);
            settings.SetControlMapperStamp("FS_WHEEL_SWTYPE_PHUB", null, fromDevice: false);

            var reloaded = JsonConvert.DeserializeObject<FanatecPluginSettings>(
                JsonConvert.SerializeObject(settings))!;

            var stamp = reloaded.GetControlMapperStamp("fs_wheel_swtype_pswbmw")!;
            Assert.Equal("My rim", stamp.Name);
            Assert.True(stamp.FromDevice);
            Assert.True(reloaded.GetControlMapperStamp("FS_WHEEL_SWTYPE_PHUB")!.IsUsers);
        }

        [Fact]
        public void ControlMapperStamps_MissingFromOlderSettingsFile_IsEmpty()
        {
            var settings = JsonConvert.DeserializeObject<FanatecPluginSettings>(
                "{ \"EnableControlMapperIntegration\": true }");

            Assert.Empty(settings!.ControlMapperStamps);
            Assert.Null(settings.GetControlMapperStamp("FS_WHEEL_SWTYPE_PSWBMW"));
        }

        [Fact]
        public void SetControlMapperStamp_ReplacesTheMap_SoASaveInProgressSeesAStableOne()
        {
            var settings = new FanatecPluginSettings();
            settings.SetControlMapperStamp("A", "one", fromDevice: true);
            Dictionary<string, ControlMapperStamp> published = settings.ControlMapperStamps;

            settings.SetControlMapperStamp("B", "two", fromDevice: true);

            Assert.Single(published);
            Assert.Equal(2, settings.ControlMapperStamps.Count);
        }
    }
}
