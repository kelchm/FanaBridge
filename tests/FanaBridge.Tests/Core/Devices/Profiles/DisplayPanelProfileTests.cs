using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanaBridge.Core.Devices.Profiles;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanaBridge.Tests.Core.Devices.Profiles
{
    public class DisplayPanelProfileTests
    {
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

        public static IEnumerable<object[]> BuiltInProfileClassifications() => new[]
        {
            // Basic OLED wheels and hub + Rally module pairs
            new object[] { "CSLESWMCL", DisplayType.Basic, DisplayPanel.Oled, true },
            new object[] { "CSSWFORMV2", DisplayType.Basic, DisplayPanel.Oled, true },
            new object[] { "CSLESWMCLV2", DisplayType.Basic, DisplayPanel.Oled, true },
            new object[] { "GTSWPRO", DisplayType.Basic, DisplayPanel.Oled, true },
            new object[] { "PSWBMW", DisplayType.Basic, DisplayPanel.Oled, true },
            new object[] { "CSSWPVGT", DisplayType.Basic, DisplayPanel.Oled, true },
            new object[] { "CSLSWGT3", DisplayType.Basic, DisplayPanel.Oled, true },
            new object[] { "PHUB_PBMR", DisplayType.Basic, DisplayPanel.Oled, true },
            new object[] { "CSUHV2_PBMR", DisplayType.Basic, DisplayPanel.Oled, true },
            // Basic 7-segment LED wheels and bare hubs with their own display
            new object[] { "CSSWBMW", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSSWFORM", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSSWPORSCHE", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSLESWP1X", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSLESWP1PS4", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSLESWWRC", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSSWBMWV2", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSSWRS", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSSWF1ESV2", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSLSWUH", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSSWUH", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSSWUHX", DisplayType.Basic, DisplayPanel.Segment, false },
            new object[] { "CSUHV2", DisplayType.Basic, DisplayPanel.Segment, false },
            // ITM and no-display profiles leave displayPanel unclassified
            new object[] { "CSSWFORMV3", DisplayType.Itm, DisplayPanel.Unknown, false },
            new object[] { "GTSWX", DisplayType.Itm, DisplayPanel.Unknown, false },
            new object[] { "PSWBENT", DisplayType.Itm, DisplayPanel.Unknown, false },
            new object[] { "PHUB_PBME", DisplayType.Itm, DisplayPanel.Unknown, false },
            new object[] { "CSUHV2_PBME", DisplayType.Itm, DisplayPanel.Unknown, false },
            new object[] { "CSSWUHX_PBME", DisplayType.Itm, DisplayPanel.Unknown, false },
            new object[] { "PHUB", DisplayType.None, DisplayPanel.Unknown, false },
        };

        [Theory]
        [MemberData(nameof(BuiltInProfileClassifications))]
        public void BuiltInProfile_MatchesExpectedDisplayPanelAndLogoRule(
            string profileId, DisplayType expectedDisplay, DisplayPanel expectedPanel, bool expectedLogos)
        {
            var profile = WheelProfileStore.GetAll()
                .Single(p => p.Source == ProfileSource.BuiltIn && p.Id == profileId);
            var caps = new WheelCapabilities(profile);

            Assert.Equal(expectedDisplay, profile.DisplayType);
            Assert.Equal(expectedPanel, profile.DisplayPanel);
            Assert.Equal(expectedPanel, caps.DisplayPanel);
            Assert.Equal(expectedLogos, profile.HasLogoScreens);
            Assert.Equal(expectedLogos, caps.HasLogoScreens);
        }

        [Fact]
        public void EveryBuiltInProfile_IsCoveredByTheClassificationTable()
        {
            var expected = BuiltInProfileClassifications()
                .Select(row => (string)row[0])
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
            var actual = WheelProfileStore.GetAll()
                .Where(p => p.Source == ProfileSource.BuiltIn)
                .Select(p => p.Id)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void Schema_AcceptsDisplayPanelOledAndSegment()
        {
            var schema = JObject.Parse(File.ReadAllText(
                RepoPath("src", "FanaBridge.Core", "Resources", "Profiles", "wheel-profile.schema.json")));

            var properties = schema["properties"] as JObject;
            Assert.NotNull(properties);
            Assert.Null(properties!["screens"]);

            var panelProp = properties["displayPanel"] as JObject;
            Assert.NotNull(panelProp);
            Assert.Equal("string", (string?)panelProp!["type"]);
            var allowed = panelProp["enum"]?.Values<string>().ToList();
            Assert.Equal(new[] { "oled", "segment" }, allowed);
        }

        [Theory]
        [InlineData("basic", "oled", DisplayPanel.Oled, true)]
        [InlineData("basic", "segment", DisplayPanel.Segment, false)]
        [InlineData("basic", null, DisplayPanel.Unknown, false)]
        [InlineData("basic", "unknownPanel", DisplayPanel.Unknown, false)]
        [InlineData("itm", "oled", DisplayPanel.Oled, false)]
        [InlineData("none", "oled", DisplayPanel.Oled, false)]
        public void LogoScreensRule_RequiresBasicAndOled(
            string display, string? panelRaw, DisplayPanel expectedPanel, bool expectedHasLogos)
        {
            string panelField = panelRaw == null ? "" : "\"displayPanel\": \"" + panelRaw + "\", ";
            string json = "{ \"schemaVersion\": 2, \"id\": \"T\", \"name\": \"T\", \"shortName\": \"T\", " +
                "\"match\": { \"wheelType\": \"T\" }, \"display\": \"" + display + "\", " +
                panelField + "\"leds\": [] }";

            var profile = JsonConvert.DeserializeObject<WheelProfile>(json);
            Assert.NotNull(profile);
            var caps = new WheelCapabilities(profile!);

            Assert.Equal(expectedPanel, profile!.DisplayPanel);
            Assert.Equal(expectedPanel, caps.DisplayPanel);
            Assert.Equal(expectedHasLogos, profile.HasLogoScreens);
            Assert.Equal(expectedHasLogos, caps.HasLogoScreens);
        }

        [Fact]
        public void GetRestartReason_ReportsBuiltInScreensComingAndGoing()
        {
            // The Screen tab's choices are built once per session.
            var plain = new WheelCapabilities(new WheelProfile { Display = "basic" });
            var oled = new WheelCapabilities(new WheelProfile { Display = "basic", DisplayPanelRaw = "oled" });

            Assert.NotEqual(plain.HasLogoScreens, oled.HasLogoScreens);
            Assert.Equal("Built-in screens added", oled.GetRestartReason(plain));
            Assert.Equal("Built-in screens removed", plain.GetRestartReason(oled));
            Assert.Null(oled.GetRestartReason(oled));
        }
    }
}
