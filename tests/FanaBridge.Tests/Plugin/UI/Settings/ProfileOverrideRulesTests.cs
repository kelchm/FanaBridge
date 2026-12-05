using System;
using System.Collections.Generic;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Tests.TestDoubles;
using FanaBridge.UI.Settings;
using Xunit;

namespace FanaBridge.Tests.Plugin.UI.Settings
{
    public class ProfileOverrideRulesTests
    {
        private static WheelProfile Profile(string id, ProfileSource source) =>
            new WheelProfile { Id = id, Source = source };

        private static Dictionary<string, string> Overrides(params (string key, string value)[] entries)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in entries)
                d[key] = value;
            return d;
        }

        // ── Picking a profile ─────────────────────────────────────────────

        [Fact]
        public void PickingTheAutomaticChoice_RemovesTheOverride_WithoutMutatingInput()
        {
            var overrides = Overrides(("PSWBMW", "my-bmw:User"));

            var next = ProfileOverrideRules.ApplySelection(
                overrides, "PSWBMW", "PSWBMW:BuiltIn", Profile("PSWBMW", ProfileSource.BuiltIn));

            Assert.False(next.ContainsKey("PSWBMW"));
            Assert.Equal("my-bmw:User", overrides["PSWBMW"]);
        }

        [Fact]
        public void PickingSomethingElse_StoresTheOverride_WithoutMutatingInput()
        {
            var overrides = Overrides();

            var next = ProfileOverrideRules.ApplySelection(
                overrides, "PSWBMW", "my-bmw:User", Profile("PSWBMW", ProfileSource.BuiltIn));

            Assert.Equal("my-bmw:User", next["PSWBMW"]);
            Assert.Empty(overrides);
        }

        [Fact]
        public void PickingTheBareBuiltIn_OverAnAutomaticLedProfile_StoresTheOverride()
        {
            // The resolver picks a user LED profile over the bare built-in hub
            // profile automatically, so choosing the bare one is an explicit pin
            // that must persist (it used to be dropped as "the default").
            var overrides = Overrides(("PHUB", "my-hub-leds:User"));

            var next = ProfileOverrideRules.ApplySelection(
                overrides, "PHUB", "PHUB:BuiltIn", Profile("my-hub-leds", ProfileSource.User));

            Assert.Equal("PHUB:BuiltIn", next["PHUB"]);
        }

        [Fact]
        public void Selection_WithoutAMatchKey_ChangesNothing()
        {
            var overrides = Overrides(("PSWBMW", "my-bmw:User"));

            var next = ProfileOverrideRules.ApplySelection(overrides, null!, "x:User", null!);

            Assert.Equal("my-bmw:User", next["PSWBMW"]);
            Assert.NotSame(overrides, next);
        }

        [Fact]
        public void ApplyPickerChoice_SavesUnderRenderedAttachment_NotOtherWheels()
        {
            // Picker was rendered for PHUB + PBMR before a hot-swap to PSWBMW:
            // selection must target PHUB_PBMR and leave PSWBMW's override alone.
            var overrides = Overrides(("PSWBMW", "my-bmw:User"));
            var choice = new ProfilePickerChoice("PHUB", "PBMR", "custom-rally:User");

            var next = ProfileOverrideRules.ApplyPickerChoice(
                overrides, choice, Profile("PHUB_PBMR", ProfileSource.BuiltIn));

            Assert.Equal("custom-rally:User", next["PHUB_PBMR"]);
            Assert.Equal("my-bmw:User", next["PSWBMW"]);
            Assert.False(overrides.ContainsKey("PHUB_PBMR"));
        }

        [Fact]
        public void WithOverride_PinsMatchKey_WithoutMutatingInput()
        {
            var overrides = Overrides(("PSWBMW", "my-bmw:User"));

            var next = ProfileOverrideRules.WithOverride(overrides, "PHUB_PBMR", "custom:User");

            Assert.Equal("custom:User", next["PHUB_PBMR"]);
            Assert.Equal("my-bmw:User", next["PSWBMW"]);
            Assert.False(overrides.ContainsKey("PHUB_PBMR"));
        }

        // ── Deleting a profile ────────────────────────────────────────────

        [Fact]
        public void Delete_ClearsTheOverrideThatNamedTheDeletedProfile_WithoutMutatingInput()
        {
            var overrides = Overrides(("PSWBMW", "my-bmw:User"));

            var next = ProfileOverrideRules.ClearAfterDelete(overrides, "PSWBMW", "my-bmw:User", out bool removed);

            Assert.True(removed);
            Assert.False(next.ContainsKey("PSWBMW"));
            Assert.Equal("my-bmw:User", overrides["PSWBMW"]);
        }

        [Fact]
        public void Delete_KeepsAPinToAnotherProfile()
        {
            var overrides = Overrides(("PSWBMW", "PSWBMW:BuiltIn"));

            var next = ProfileOverrideRules.ClearAfterDelete(overrides, "PSWBMW", "my-bmw:User", out bool removed);

            Assert.False(removed);
            Assert.Equal("PSWBMW:BuiltIn", next["PSWBMW"]);
        }

        [Fact]
        public void Delete_OnlyTouchesTheDeletedProfilesOwnAttachment()
        {
            // The wheel can change while the confirmation dialog is open; the
            // other attachment's pin must survive.
            var overrides = Overrides(("PSWBMW", "my-bmw:User"), ("CSSWFORMV3", "my-v3:User"));

            var next = ProfileOverrideRules.ClearAfterDelete(overrides, "PSWBMW", "my-bmw:User", out bool removed);

            Assert.True(removed);
            Assert.Equal("my-v3:User", next["CSSWFORMV3"]);
            Assert.False(next.ContainsKey("PSWBMW"));
        }

        [Fact]
        public void Delete_WithoutAMatchKey_ChangesNothing()
        {
            var overrides = Overrides(("PSWBMW", "my-bmw:User"));

            var next = ProfileOverrideRules.ClearAfterDelete(overrides, null!, "my-bmw:User", out bool removed);

            Assert.False(removed);
            Assert.Equal("my-bmw:User", next["PSWBMW"]);
        }

        // ── Subject-bound restart prompt ──────────────────────────────────

        [Fact]
        public void SubjectRestartPrompt_PromptsOnlyWhenEditedSubjectsRegisteredTabsDiffer()
        {
            WheelProfileStore.EnsureLoaded();
            var builtInBmw = WheelProfileStore.FindByWheelType("PSWBMW");
            Assert.NotNull(builtInBmw);

            var matchingRegistered = new WheelCapabilities(builtInBmw);
            bool awaitingCalled = false;
            bool shouldPromptSame = ProfileOverrideRules.TryEvaluateSubjectRestartPrompt(
                "PSWBMW", null, Overrides(), matchingRegistered,
                (_, _) => { awaitingCalled = true; return true; },
                out _, out _);

            Assert.False(shouldPromptSame);
            Assert.False(awaitingCalled);

            // Registered device built from a profile with different capabilities requires restart.
            var differentRegistered = new WheelCapabilities(new WheelProfile
            {
                Id = "different-bmw",
                Name = "Different BMW",
                Match = new ProfileMatch { WheelType = "PSWBMW" },
            });
            bool shouldPromptDiff = ProfileOverrideRules.TryEvaluateSubjectRestartPrompt(
                "PSWBMW", null, Overrides(), differentRegistered,
                (_, _) => false,
                out string reason, out string detail);

            Assert.True(shouldPromptDiff);
            Assert.False(string.IsNullOrEmpty(reason));
            Assert.False(string.IsNullOrEmpty(detail));
        }

        [Fact]
        public void SubjectRestartPrompt_WhenNotAdded_PromptsOnlyIfDeviceAwaitsRestart()
        {
            WheelProfileStore.EnsureLoaded();

            bool silent = ProfileOverrideRules.TryEvaluateSubjectRestartPrompt(
                "PSWBMW", null, Overrides(), registeredCapabilities: null,
                (_, _) => false, out _, out _);
            Assert.False(silent);

            bool prompted = ProfileOverrideRules.TryEvaluateSubjectRestartPrompt(
                "PSWBMW", null, Overrides(), registeredCapabilities: null,
                (w, m) => w == "PSWBMW" && m == null, out string reason, out _);
            Assert.True(prompted);
            Assert.Contains("new SimHub device", reason);
        }

        // Whether a profile matched is not whether it has a name.
        [Fact]
        public void SubjectRestartPrompt_AProfileWithABlankName_StillCounts()
        {
            using var profiles = new TempUserProfiles();
            profiles.WriteJson("blank.json", @"{
                ""schemaVersion"": 2, ""id"": ""blank"", ""name"": "" "", ""shortName"": ""Mine"",
                ""match"": { ""wheelType"": ""MYWHEEL"" }, ""display"": ""basic"", ""leds"": [] }");
            profiles.Reload();

            Assert.True(ProfileOverrideRules.TryEvaluateSubjectRestartPrompt(
                "MYWHEEL", null, Overrides(), registeredCapabilities: null,
                (_, _) => true, out _, out _));
        }
    }
}
