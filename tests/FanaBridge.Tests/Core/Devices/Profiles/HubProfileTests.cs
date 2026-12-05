using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Tests.TestDoubles;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanaBridge.Tests.Core.Devices.Profiles
{
    /// <summary>
    /// A button module brings the same LEDs and display to every hub it fits,
    /// so the profiles for a hub, alone and with each module it takes, are
    /// written by scripts/build-hub-profiles.ps1 from the parts in
    /// Resources/ProfileParts. These check what ships, the parts it came from,
    /// and the profiles owners posted before a built-in existed.
    /// </summary>
    public class HubProfileTests : IDisposable
    {
        private readonly TempUserProfiles _profiles = new TempUserProfiles();

        public void Dispose() => _profiles.Dispose();

        private static string RepoPath(params string[] parts)
        {
            for (string? dir = AppDomain.CurrentDomain.BaseDirectory; !string.IsNullOrEmpty(dir);
                dir = Path.GetDirectoryName(dir))
            {
                if (File.Exists(Path.Combine(dir, "FanaBridge.sln")))
                    return Path.Combine(new[] { dir! }.Concat(parts).ToArray());
            }
            throw new InvalidOperationException("Could not locate FanaBridge.sln.");
        }

        private static readonly string Resources = RepoPath("src", "FanaBridge.Core", "Resources");

        // ── What ships ───────────────────────────────────────────────────

        [Theory]
        //          hub        module  display             rev flag button verified
        [InlineData("PHUB",    "PBME", DisplayType.Itm,    9,  6,   0,     true)]
        [InlineData("PHUB",    "PBMR", DisplayType.Basic,  0,  0,   12,    true)]
        [InlineData("CSUHV2",  "PBME", DisplayType.Itm,    9,  6,   0,     false)]
        [InlineData("CSUHV2",  "PBMR", DisplayType.Basic,  0,  0,   12,    false)]
        [InlineData("CSSWUHX", "PBME", DisplayType.Itm,    9,  6,   0,     false)]
        public void AnAttachedHubAndModule_ResolveToTheirBuiltIn(
            string hub, string module, DisplayType display, int rev, int flag, int button, bool verified)
        {
            var profile = WheelProfileStore.Resolve(hub, module, null, out _);

            Assert.NotNull(profile);
            Assert.Equal(ProfileSource.BuiltIn, profile.Source);
            Assert.Equal(hub + "_" + module, profile.Id);
            Assert.Equal(display, profile.DisplayType);
            Assert.Equal(rev, profile.RevRgbCount);
            Assert.Equal(flag, profile.FlagRgbCount);
            Assert.Equal(button, profile.ButtonRgbCount);
            Assert.Equal(rev + flag + button, profile.TotalLedCount);
            Assert.Equal(verified, profile.Verified);
        }

        [Theory]
        // A hub that takes modules, with a module it has no profile for.
        [InlineData("CSSWUHX", "PBMR")]
        // Hubs with no module profiles at all.
        [InlineData("CSLSWUH", "PBME")]
        [InlineData("CSSWUH", "PBME")]
        // A module FanaBridge can't name: the hub's own profile is not for it.
        [InlineData("CSUHV2", "UNKNOWN03")]
        [InlineData("CSLSWUH", "UNKNOWN03")]
        [InlineData("PHUB", "UNKNOWN03")]
        public void APairNobodyListed_HasNoBuiltIn(string hub, string module)
        {
            Assert.Null(WheelProfileStore.Resolve(hub, module, null, out _));
        }

        [Theory]
        [InlineData("CSUHV2")]
        [InlineData("CSLSWUH")]
        [InlineData("CSSWUH")]
        [InlineData("CSSWUHX")]
        public void AHubWithADisplayOfItsOwn_ResolvesToItsBuiltIn(string hub)
        {
            var profile = WheelProfileStore.Resolve(hub, null, null, out _);

            Assert.NotNull(profile);
            Assert.Equal(ProfileSource.BuiltIn, profile.Source);
            Assert.Equal(hub, profile.Id);
            Assert.Equal(DisplayType.Basic, profile.DisplayType);
            Assert.Equal(0, profile.TotalLedCount);
            Assert.False(profile.Verified);
        }

        [Fact]
        public void ThePodiumHub_HasNothingOfItsOwnToDrive()
        {
            Assert.True(BuiltIn("PHUB").IsBare);
        }

        // ── The parts ────────────────────────────────────────────────────

        /// <summary>Every pair a hub lists; with <paramref name="written"/>, only those the script writes.</summary>
        private static IEnumerable<object[]> Pairs(bool written)
        {
            foreach (string hubFile in Directory.GetFiles(Path.Combine(Resources, "ProfileParts", "hubs"), "*.json"))
            {
                var hub = JObject.Parse(File.ReadAllText(hubFile));
                foreach (var entry in (JArray)hub["modules"]!)
                {
                    if (!written || (bool?)entry["handWritten"] != true)
                        yield return new object[] { (string)hub["code"]!, (string)entry["code"]! };
                }
            }
        }

        public static IEnumerable<object[]> WrittenPairs() => Pairs(written: true);

        public static IEnumerable<object[]> Hubs() =>
            Directory.GetFiles(Path.Combine(Resources, "ProfileParts", "hubs"), "*.json")
                .Select(file => new object[] { Path.GetFileNameWithoutExtension(file) });

        [Theory]
        [MemberData(nameof(Hubs))]
        public void EveryHub_HasTheProfileItsPartDescribes(string hubCode)
        {
            var hub = JObject.Parse(File.ReadAllText(
                Path.Combine(Resources, "ProfileParts", "hubs", hubCode + ".json")));

            var expected = new JObject
            {
                ["$schema"] = "wheel-profile.schema.json",
                ["schemaVersion"] = 2,
                ["id"] = hubCode,
                ["name"] = hub["name"],
                ["shortName"] = hub["shortName"],
                ["match"] = new JObject { ["wheelType"] = hubCode },
                ["display"] = hub["display"],
            };
            if (hub["displayPanel"] != null)
                expected["displayPanel"] = hub["displayPanel"];
            if ((bool?)hub["verified"] == false)
                expected["verified"] = false;
            expected["leds"] = new JArray();

            var actual = JObject.Parse(File.ReadAllText(Path.Combine(Resources, "Profiles", hubCode + ".json")));

            Assert.Equal(hubCode, (string)hub["code"]!);
            Assert.True(JToken.DeepEquals(expected, actual),
                "Run scripts\\build-hub-profiles.ps1.\nExpected:\n" + expected + "\nActual:\n" + actual);
        }

        [Fact]
        public void TheShippedHubs_AreTheHubsWithAPart()
        {
            var parts = Hubs().Select(h => (string)h[0]).OrderBy(code => code, StringComparer.Ordinal);
            var shipped = WheelProfileStore.GetAll()
                .Where(p => p.Source == ProfileSource.BuiltIn && string.IsNullOrEmpty(p.Match?.ModuleType)
                    && FanatecDeviceTables.Hubs.Values.Contains(p.Match?.WheelType))
                .Select(p => p.Id)
                .OrderBy(id => id, StringComparer.Ordinal);

            Assert.Equal(parts, shipped);
        }

        /// <summary>
        /// CI fails a profile that differs from what the script writes. This
        /// says the same about its content, where it runs with the other tests.
        /// </summary>
        [Theory]
        [MemberData(nameof(WrittenPairs))]
        public void EveryWrittenPair_HasTheProfileItsPartsDescribe(string hubCode, string moduleCode)
        {
            var parts = Path.Combine(Resources, "ProfileParts");
            var hub = JObject.Parse(File.ReadAllText(Path.Combine(parts, "hubs", hubCode + ".json")));
            var module = JObject.Parse(File.ReadAllText(Path.Combine(parts, "modules", moduleCode + ".json")));
            var entry = hub["modules"]!.Single(m => (string)m["code"]! == moduleCode);

            var expected = new JObject
            {
                ["$schema"] = "wheel-profile.schema.json",
                ["schemaVersion"] = 2,
                ["id"] = hubCode + "_" + moduleCode,
                ["name"] = hub["name"] + " + " + module["name"],
                ["shortName"] = hub["shortName"] + " + " + module["shortName"],
                ["match"] = new JObject { ["wheelType"] = hubCode, ["moduleType"] = moduleCode },
                ["display"] = module["display"],
            };
            var panelSource = (string?)module["display"] != "none" ? module : hub;
            if (panelSource["displayPanel"] != null)
                expected["displayPanel"] = panelSource["displayPanel"];
            foreach (string optional in new[] { "itmDeviceId", "colorFormat" })
            {
                if (module[optional] != null)
                    expected[optional] = module[optional];
            }
            if ((bool?)entry["verified"] == false)
                expected["verified"] = false;
            expected["leds"] = module["leds"];

            var actual = JObject.Parse(File.ReadAllText(
                Path.Combine(Resources, "Profiles", hubCode + "_" + moduleCode + ".json")));

            Assert.True(JToken.DeepEquals(expected, actual),
                "Run scripts\\build-hub-profiles.ps1.\nExpected:\n" + expected + "\nActual:\n" + actual);
        }

        [Fact]
        public void TheShippedPairs_AreTheListedPairs()
        {
            var listed = Pairs(written: false)
                .Select(p => p[0] + "_" + p[1]).OrderBy(id => id, StringComparer.Ordinal);
            var shipped = WheelProfileStore.GetAll()
                .Where(p => p.Source == ProfileSource.BuiltIn && !string.IsNullOrEmpty(p.Match?.ModuleType))
                .Select(p => p.Id)
                .OrderBy(id => id, StringComparer.Ordinal);

            Assert.Equal(listed, shipped);
        }

        // ── What owners posted before there was a built-in ───────────────

        private WheelProfile LoadReported(string fileName)
        {
            string path = _profiles.WriteJson(fileName, File.ReadAllText(RepoPath(
                "tests", "FanaBridge.Tests", "Fixtures", "ReportedProfiles", fileName)));
            _profiles.Reload();
            return WheelProfileStore.GetAll().Single(p =>
                p.Source == ProfileSource.User &&
                string.Equals(p.SourcePath, path, StringComparison.OrdinalIgnoreCase));
        }

        private static IEnumerable<string> Outputs(WheelProfile profile) =>
            profile.Leds.Select(l => l.Channel + " " + l.HwIndex);

        private static WheelProfile BuiltIn(string id) =>
            WheelProfileStore.GetAll().Single(p => p.Source == ProfileSource.BuiltIn && p.Id == id);

        [Fact]
        public void UniversalHubV2Endurance_DrivesWhatItsOwnersWorkingProfileDrives()
        {
            var reported = LoadReported("issue-129-csuhv2-pbme-adjusted.json");
            var builtIn = BuiltIn("CSUHV2_PBME");

            Assert.Equal(Outputs(reported), Outputs(builtIn));
            Assert.Equal(reported.DisplayType, builtIn.DisplayType);
            Assert.Equal(reported.ItmDeviceId, builtIn.ItmDeviceId);
            Assert.Equal(reported.ColorFormat, builtIn.ColorFormat);
        }

        [Fact]
        public void UniversalHubV2Rally_DrivesWhatItsOwnersProfileDrives()
        {
            var reported = LoadReported("issue-38-csuhv2-pbmr.json");
            var builtIn = BuiltIn("CSUHV2_PBMR");

            Assert.Equal(Outputs(reported), Outputs(builtIn));
            Assert.Equal(reported.DisplayType, builtIn.DisplayType);
            Assert.Equal(reported.ColorFormat, builtIn.ColorFormat);
            // The owner's file calls every LED a button. Which three sit on the
            // encoders is taken from the Podium Hub and still to be confirmed,
            // but it fits: those three are the ones they mapped to the three
            // highest-numbered inputs.
            Assert.All(reported.Leds, l => Assert.Equal(LedRole.Button, l.Role));
            int InputNumber(LedDefinition led) => int.Parse(led.Input.Substring(led.Input.LastIndexOf('B') + 1));
            var highestInputs = reported.Leds.OrderByDescending(InputNumber).Take(3).Select(l => l.HwIndex);
            var encoders = builtIn.Leds.Where(l => l.Role == LedRole.Encoder).Select(l => l.HwIndex);
            Assert.Equal(encoders.OrderBy(i => i), highestInputs.OrderBy(i => i));
        }

        [Theory]
        [InlineData("issue-109-cslswuh.json", "CSLSWUH")]
        [InlineData("pr-14-csuhv2.json", "CSUHV2")]
        public void AHubAlone_DrivesWhatItsOwnersProfileDrives(string fileName, string hub)
        {
            var reported = LoadReported(fileName);
            var builtIn = BuiltIn(hub);

            Assert.Equal(reported.DisplayType, builtIn.DisplayType);
            Assert.Empty(reported.Leds);
            Assert.Empty(builtIn.Leds);
        }

        // Resolution prefers the profile named after what is attached, and the
        // owner's over the built-in. Both drive the same thing.
        [Fact]
        public void AnOwnersProfileNamedAfterItsHub_StaysInUse()
        {
            var reported = LoadReported("pr-14-csuhv2.json");

            Assert.Same(reported, WheelProfileStore.Resolve("CSUHV2", null, null, out _));
        }

        // What the wizard saves for such a module. Its code is spelled as it is
        // decoded, since the device id is built from it.
        [Fact]
        public void AnOwnersProfileForAModuleNobodyKnows_IsUsedForThatModuleOnly()
        {
            _profiles.WriteJson("mine.json", @"{
                ""schemaVersion"": 2, ""id"": ""mine"", ""name"": ""Mine"", ""shortName"": ""Mine"",
                ""match"": { ""wheelType"": ""CSUHV2"", ""moduleType"": ""unknown03"" },
                ""display"": ""basic"", ""leds"": [] }");
            _profiles.Reload();

            var profile = WheelProfileStore.Resolve("CSUHV2", "UNKNOWN03", null, out _);

            Assert.Equal("mine", profile?.Id);
            Assert.Equal("UNKNOWN03", profile!.Match.ModuleType);
            Assert.Equal("Fanatec_CSUHV2_UNKNOWN03", new DeviceConfig { Profile = profile }.DeviceTypeId);
            Assert.Equal("CSUHV2", WheelProfileStore.Resolve("CSUHV2", null, null, out _)?.Id);
            Assert.Null(WheelProfileStore.Resolve("CSUHV2", "UNKNOWN04", null, out _));
        }

        [Theory]
        [InlineData("issue-129-csuhv2-pbme-first.json", "CSUHV2", "PBME")]
        [InlineData("issue-129-csuhv2-pbme-adjusted.json", "CSUHV2", "PBME")]
        [InlineData("issue-38-csuhv2-pbmr.json", "CSUHV2", "PBMR")]
        [InlineData("issue-109-cslswuh.json", "CSLSWUH", null)]
        public void AnOwnersOwnProfile_GivesWayToTheBuiltIn_UnlessTheyChoseIt(
            string fileName, string hub, string? module)
        {
            var reported = LoadReported(fileName);

            // Copied into the profiles folder and never selected.
            Assert.Equal(ProfileSource.BuiltIn, WheelProfileStore.Resolve(hub, module, null, out _).Source);

            // Selected in Settings, as the wizard does for a profile it creates.
            Assert.Same(reported, WheelProfileStore.Resolve(
                hub, module, WheelProfileStore.MakeOverrideKey(reported), out _));
        }
    }
}
