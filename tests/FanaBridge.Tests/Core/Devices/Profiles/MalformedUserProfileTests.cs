using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Logging;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Core.Devices.Profiles
{
    /// <summary>
    /// Issue #189: a hand-edited user profile must either load into something
    /// every reader can use, or be rejected with a warning naming its file.
    /// </summary>
    public class MalformedUserProfileTests : IDisposable
    {
        // A wheel code no built-in profile matches, so the tests own every candidate.
        private const string TestWheel = "FB189WHEEL";
        private const string Led = "{ \"channel\": \"revRgb\", \"hwIndex\": 0, \"role\": \"rev\", \"label\": \"Rev 1\" }";

        private readonly TempUserProfiles _profiles = new TempUserProfiles();

        public void Dispose() => _profiles.Dispose();

        private sealed class CapturingSink : ILogSink
        {
            public List<string> Warnings { get; } = new List<string>();
            public void Info(string message) { }
            public void Warn(string message) => Warnings.Add(message);
            public void Error(string message) { }
            public void Debug(string message) { }
        }

        private static string Profile(string id, string body) =>
            "{ \"schemaVersion\": 2, \"id\": " + id + ", \"name\": \"Issue 189\", " +
            "\"match\": { \"wheelType\": \"" + TestWheel + "\" }, " + body + " }";

        /// <summary>Loads one user file and returns the warnings the load logged.</summary>
        private List<string> Load(string fileName, string json)
        {
            _profiles.WriteJson(fileName, json);

            var sink = new CapturingSink();
            var previous = Log.Sink;
            Log.Sink = sink;
            try { _profiles.Reload(); }
            finally { Log.Sink = previous; }
            return sink.Warnings;
        }

        [Fact]
        public void NullLeds_LoadsAsAProfileWithNoLeds()
        {
            var warnings = Load("fb189-null-leds.json",
                Profile("\"FB189\"", "\"display\": \"basic\", \"leds\": null"));

            var profile = WheelProfileStore.FindByWheelType(TestWheel);

            Assert.DoesNotContain(warnings, w => w.Contains("FB189") || w.Contains("fb189-null-leds.json"));
            Assert.NotNull(profile);
            Assert.False(profile.HasLeds);
            Assert.False(profile.IsBare);
            Assert.Equal(0, new WheelCapabilities(profile).AllLedCount);
        }

        [Fact]
        public void StrayCommaBetweenLeds_RejectsTheProfile_NamingTheFile()
        {
            var warnings = Load("fb189-stray-comma.json",
                Profile("\"FB189\"", "\"display\": \"none\", \"leds\": [ " + Led + ",, " + Led + " ]"));

            Assert.Null(WheelProfileStore.GetById("FB189"));
            Assert.Null(WheelProfileStore.FindByWheelType(TestWheel));
            Assert.Contains(warnings, w =>
                w.Contains("fb189-stray-comma.json") && w.Contains("'leds' entry 2 is empty"));
        }

        [Fact]
        public void TrailingCommaAfterTheLastLed_StillLoads()
        {
            Load("fb189-trailing-comma.json",
                Profile("\"FB189\"", "\"display\": \"none\", \"leds\": [ " + Led + ", ]"));

            var profile = WheelProfileStore.GetById("FB189");

            Assert.NotNull(profile);
            Assert.Equal(1, profile.TotalLedCount);
        }

        [Theory]
        [InlineData("\"match\": null")]
        [InlineData("\"match\": { \"wheelType\": null }")]
        [InlineData("\"name\": null, \"shortName\": null")]
        [InlineData("\"display\": null, \"displayPanel\": null, \"colorFormat\": null")]
        [InlineData("\"itmDeviceId\": null, \"verified\": null")]
        public void OtherNulledFields_LoadIntoAUsableProfile(string nulled)
        {
            // Later duplicate keys win, so this nulls a field Profile() already wrote.
            Load("fb189-nulled.json", Profile("\"FB189\"", "\"leds\": [ " + Led + " ], " + nulled));

            var profile = WheelProfileStore.GetById("FB189");

            Assert.NotNull(profile);
            Assert.False(profile.IsBare);
            Assert.Equal(1, new WheelCapabilities(profile).AllLedCount);
            Assert.NotNull(new DeviceConfig { Profile = profile }.DeviceTypeId);
        }

        [Theory]
        [InlineData("{ \"channel\": null, \"hwIndex\": 0, \"role\": \"rev\" }")]
        [InlineData("{ \"channel\": \"revRgb\", \"hwIndex\": null, \"role\": \"rev\" }")]
        [InlineData("{ \"channel\": \"revRgb\", \"hwIndex\": 0, \"role\": null }")]
        public void LedWithANulledRequiredField_RejectsTheProfile_NamingTheFile(string led)
        {
            var warnings = Load("fb189-nulled-led.json",
                Profile("\"FB189\"", "\"display\": \"none\", \"leds\": [ " + led + " ]"));

            Assert.Null(WheelProfileStore.GetById("FB189"));
            Assert.Contains(warnings, w => w.Contains("fb189-nulled-led.json"));
        }

        [Fact]
        public void LedWithNulledOptionalFields_StillLoads()
        {
            Load("fb189-optional.json", Profile("\"FB189\"", "\"display\": \"none\", \"leds\": [ " +
                "{ \"channel\": \"buttonRgb\", \"hwIndex\": 0, \"role\": \"button\", \"label\": null, " +
                "\"defaultColor\": null, \"inputMapping\": null, \"editorPosition\": null } ]"));

            var profile = WheelProfileStore.GetById("FB189");

            Assert.NotNull(profile);
            Assert.Equal(1, new WheelCapabilities(profile).ButtonLedCount);
        }

        [Theory]
        [InlineData("revRgb", -1)]
        [InlineData("revRgb", 30)]
        [InlineData("buttonRgb", 12)]
        [InlineData("buttonAuxIntensity", 15)]
        [InlineData("legacyRev3Bit", 715827883)]
        [InlineData("buttonRgb", int.MaxValue)]
        public void HwIndexOutOfRange_RejectsTheProfile_NamingTheFileAndEntry(string channel, int hwIndex)
        {
            // Each of these loaded, then threw when an LED frame was built.
            var warnings = Load("fb189-hwindex.json", Profile("\"FB189\"", "\"display\": \"none\", \"leds\": [ " +
                Led + ", { \"channel\": \"" + channel + "\", \"hwIndex\": " + hwIndex + ", \"role\": \"rev\" } ]"));

            Assert.Null(WheelProfileStore.GetById("FB189"));
            Assert.Contains(warnings, w =>
                w.Contains("fb189-hwindex.json") && w.Contains("'leds' entry 2 has hwIndex " + hwIndex));
        }

        [Theory]
        [InlineData("revRgb", 29)]
        [InlineData("buttonRgb", 11)]
        [InlineData("buttonAuxIntensity", 14)]
        public void HwIndexAtTheTopOfItsRange_StillLoads(string channel, int hwIndex)
        {
            Load("fb189-hwindex.json", Profile("\"FB189\"", "\"display\": \"none\", \"leds\": [ " +
                "{ \"channel\": \"" + channel + "\", \"hwIndex\": " + hwIndex + ", \"role\": \"rev\" } ]"));

            Assert.NotNull(WheelProfileStore.GetById("FB189"));
        }

        [Theory]
        [InlineData("\"size\": -0.03")]
        [InlineData("\"size\": 0")]
        [InlineData("\"size\": 1.5")]
        [InlineData("\"size\": \"Infinity\"")]
        [InlineData("\"size\": \"NaN\"")]
        [InlineData("\"size\": 0.03, \"height\": -0.1")]
        [InlineData("\"x\": \"Infinity\"")]
        [InlineData("\"x\": -0.1")]
        [InlineData("\"y\": 1e308")]
        [InlineData("\"y\": 1.05")]
        public void EditorPositionOutOfRange_RejectsTheProfile_NamingTheFileAndEntry(string size)
        {
            // A negative size or an infinite value threw in the Base lighting photo.
            // Later duplicate keys win, so an x or y here replaces the one below.
            var warnings = Load("fb189-marker.json", Profile("\"FB189\"", "\"display\": \"none\", \"leds\": [ " +
                "{ \"channel\": \"buttonRgb\", \"hwIndex\": 0, \"role\": \"button\", " +
                "\"editorPosition\": { \"x\": 0.4, \"y\": 0.4, " + size + " } } ]"));

            Assert.Null(WheelProfileStore.GetById("FB189"));
            Assert.Contains(warnings, w =>
                w.Contains("fb189-marker.json") && w.Contains("'leds' entry 1 has an editorPosition"));
        }

        [Theory]
        [InlineData("")]
        [InlineData(", \"size\": 0.03")]
        [InlineData(", \"size\": 1, \"height\": 0.05")]
        [InlineData(", \"x\": 0, \"y\": 1")]
        public void EditorPositionInRange_StillLoads(string size)
        {
            Load("fb189-marker.json", Profile("\"FB189\"", "\"display\": \"none\", \"leds\": [ " +
                "{ \"channel\": \"buttonRgb\", \"hwIndex\": 0, \"role\": \"button\", " +
                "\"editorPosition\": { \"x\": 0.4, \"y\": 0.4" + size + " } } ]"));

            Assert.NotNull(WheelProfileStore.GetById("FB189"));
        }

        [Fact]
        public void EveryBuiltInProfile_StillLoads()
        {
            var resources = typeof(WheelProfileStore).Assembly.GetManifestResourceNames().Count(n =>
                n.IndexOf(".Profiles.", StringComparison.OrdinalIgnoreCase) >= 0
                && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && !n.EndsWith(".schema.json", StringComparison.OrdinalIgnoreCase));

            Assert.Equal(resources, WheelProfileStore.GetAll().Count(p => p.Source == ProfileSource.BuiltIn));
        }

        [Fact]
        public void ARejectedProfile_DoesNotTakeABuiltInsId()
        {
            // A copy of a built-in that keeps its id would otherwise be the one
            // its wheel resolves to.
            var builtIn = WheelProfileStore.GetAll().First(p => p.Source == ProfileSource.BuiltIn);
            _profiles.WriteJson("fb189-copy.json", "{ \"schemaVersion\": 2, \"id\": \"" + builtIn.Id + "\", " +
                "\"match\": { \"wheelType\": \"" + builtIn.Match.WheelType + "\" }, " +
                "\"leds\": [ " + Led + ",, " + Led + " ] }");
            _profiles.Reload();

            var resolved = WheelProfileStore.GetById(builtIn.Id);

            Assert.NotNull(resolved);
            Assert.Equal(ProfileSource.BuiltIn, resolved.Source);
        }
    }
}
