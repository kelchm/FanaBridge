using System;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using FanaBridge.Display;
using FanaBridge.Settings;
using FanaBridge.Tests.TestDoubles;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanaBridge.Tests.Plugin.Settings
{
    /// <summary>
    /// What a device writes to its settings file.
    ///
    /// SimHub rewrites that file wholesale from one call, with no merge against
    /// what is already there, so anything missing is erased. These pin the rules
    /// that keep a save complete: unknown settings survive, channels the module
    /// currently has no driver for are not deleted, identity comes from the
    /// device's profile, and a module that could not take its settings blocks
    /// the save instead of writing a partial one.
    /// </summary>
    public class FanatecDeviceSettingsTests
    {
        private static DeviceConfig ConfigFor(string wheelCode)
        {
            var profile = WheelProfileStore.FindByWheelType(wheelCode);
            Assert.NotNull(profile);
            return new DeviceConfig
            {
                Profile = profile,
                Capabilities = new WheelCapabilities(profile),
            };
        }

        private static FanatecDeviceSettings SettingsWith(
            FakeLedModuleHost host, string wheelCode = "PSWBMW") =>
            new FanatecDeviceSettings(ConfigFor(wheelCode), host);

        private static JObject StoredDocument() => new JObject
        {
            ["ledModuleSettings"] = new JObject { ["Brightness"] = 80.0 },
            ["leds"] = new JObject { ["activeProfileId"] = "profile-abc" },
            ["buttons"] = new JObject { ["activeProfileId"] = "buttons-1" },
            // Channels this wheel has no driver for, but whose stored data must
            // outlive a save that cannot describe them.
            ["encoders"] = new JObject { ["activeProfileId"] = "encoders-kept" },
            ["matrix"] = JValue.CreateNull(),
            ["raw"] = new JObject { ["activeProfileId"] = "raw-1" },
            ["wheelType"] = "PSWBMW",
            ["moduleType"] = "",
            ["displayMode"] = "Speed",
            ["idleDisplayMode"] = "Blank",
            ["idleDisplayMinutes"] = 15,
            ["itmEnabled"] = false,
            ["itmShowLapTotal"] = false,
            ["itmShowPositionTotal"] = true,
            ["itmShowClassPosition"] = true,
            ["itmDefaultPage"] = 3,
            ["itmKeepOnDuringGame"] = true,
            ["encoderMode"] = "mode-b",
            // Written by a build that knows something this one doesn't.
            ["futureExtension"] = new JObject { ["nested"] = "keep-me" },
        };

        [Fact]
        public void SnapshotUpdates_PreserveEveryUnrelatedSetting()
        {
            var stored = StoredDocument();
            stored["itmShowPositionTotal"] = false;
            stored["buttonLighting"] = new JObject { ["onExit"] = ButtonLightingSettings.Off };
            var original = FanatecSettingsSnapshot.FromJson(stored);
            var defaults = FanatecSettingsSnapshot.Defaults();
            var properties = typeof(FanatecSettingsSnapshot).GetProperties();

            foreach (var property in properties)
                Assert.False(Equals(property.GetValue(original), property.GetValue(defaults)),
                    $"Give {property.Name} a non-default fixture value.");

            // A dropped setting reads as false, 0 or null. For every setting, one of
            // these two snapshots holds something else.
            foreach (var source in new[] { original, defaults })
            {
                var display = source.WithDisplay(new DisplaySettings
                {
                    DisplayMode = null, IdleDisplayMode = null, IdleDisplayMinutes = -1,
                });
                var encoder = source.WithEncoderMode(null);
                var lighting = source.WithButtonLighting(null);

                foreach (var property in properties)
                {
                    var value = property.GetValue(source);
                    var fallback = property.GetValue(defaults);
                    bool isDisplay = typeof(DisplaySettings).GetProperty(property.Name) != null;
                    bool isEncoder = property.Name == nameof(original.EncoderMode);
                    bool isLighting = property.Name == nameof(original.ButtonLighting);
                    Assert.True(Equals(isDisplay ? fallback : value, property.GetValue(display)),
                        $"{property.Name} after WithDisplay");
                    Assert.True(Equals(isEncoder ? fallback : value, property.GetValue(encoder)),
                        $"{property.Name} after WithEncoderMode");
                    Assert.True(Equals(isLighting ? fallback : value, property.GetValue(lighting)),
                        $"{property.Name} after WithButtonLighting");
                }
            }
        }

        [Fact]
        public void StoredDocument_SurvivesARoundTrip()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var stored = StoredDocument();

            settings.Apply(stored, isDefault: false);
            var saved = settings.Capture(false, false);

            Assert.True(JToken.DeepEquals(stored, saved),
                "a save must reproduce the stored document, got: " + saved);
        }

        [Fact]
        public void SavingTwice_IsStable()
        {
            var settings = SettingsWith(new FakeLedModuleHost());

            settings.Apply(StoredDocument(), isDefault: false);
            var first = settings.Capture(false, false);

            var reloaded = SettingsWith(new FakeLedModuleHost());
            reloaded.Apply(first, isDefault: false);
            var second = reloaded.Capture(false, false);

            Assert.True(JToken.DeepEquals(first, second),
                "reloading a saved document must produce the same document again");
        }

        [Fact]
        public void UnknownRoots_AreWrittenBackUntouched()
        {
            var settings = SettingsWith(new FakeLedModuleHost());

            settings.Apply(StoredDocument(), isDefault: false);
            var saved = settings.Capture(false, false);

            Assert.Equal("keep-me", (string?)saved["futureExtension"]?["nested"]);
        }

        [Fact]
        public void ChannelsWithNoDriver_KeepTheirStoredData()
        {
            // The module reports "encoders" as null because this wheel has no
            // encoder driver. That must not delete what is stored for it.
            var settings = SettingsWith(new FakeLedModuleHost("leds", "buttons", "raw"));

            settings.Apply(StoredDocument(), isDefault: false);
            var saved = settings.Capture(false, false);

            Assert.Equal("encoders-kept", (string?)saved["encoders"]?["activeProfileId"]);
        }

        [Fact]
        public void ChannelsWithADriver_AreWrittenFromTheModule()
        {
            var host = new FakeLedModuleHost("leds", "buttons", "raw");
            var settings = SettingsWith(host);

            settings.Apply(StoredDocument(), isDefault: false);
            var saved = settings.Capture(false, false);

            Assert.Equal("profile-abc", (string?)saved["leds"]?["activeProfileId"]);
        }

        [Fact]
        public void NeverStoredChannels_StayNull()
        {
            var settings = SettingsWith(new FakeLedModuleHost("leds", "buttons", "raw"));

            settings.Apply(StoredDocument(), isDefault: false);
            var saved = settings.Capture(false, false);

            Assert.Equal(JTokenType.Null, saved["matrix"]?.Type);
        }

        [Fact]
        public void Identity_ComesFromTheProfile_NotTheStoredDocument()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var stored = StoredDocument();
            stored["wheelType"] = "SOMETHING-ELSE";

            settings.Apply(stored, isDefault: false);
            var saved = settings.Capture(false, false);

            Assert.Equal("PSWBMW", (string?)saved["wheelType"]);
        }

        [Fact]
        public void KeepOnDuringGame_DefaultsOff_MissingKeyLoadsOff_AndRoundTrips()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            Assert.False(settings.Current.ItmKeepOnDuringGame);

            var stored = StoredDocument();
            stored.Remove("itmKeepOnDuringGame");
            settings.Apply(stored, isDefault: false);

            Assert.False(settings.Current.ItmKeepOnDuringGame);
            Assert.Equal(false, (bool?)settings.Capture(false, false)["itmKeepOnDuringGame"]);

            settings.UpdateDisplay(new DisplaySettings { ItmKeepOnDuringGame = true });

            Assert.True(settings.Current.ItmKeepOnDuringGame);
            Assert.Equal(true, (bool?)settings.Capture(false, false)["itmKeepOnDuringGame"]);

            settings.LoadDefaults();

            Assert.False(settings.Current.ItmKeepOnDuringGame);
            Assert.Equal(false, (bool?)settings.Capture(false, false)["itmKeepOnDuringGame"]);
        }

        [Fact]
        public void IdleBlank_RoundTrips_AndDefaultsBackToTheItmPage()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            Assert.Equal("ItmPage", settings.Current.IdleDisplayMode);

            settings.UpdateDisplay(new DisplaySettings { IdleDisplayMode = DisplaySettings.IdleModeBlank });

            Assert.Equal("Blank", settings.Current.IdleDisplayMode);
            Assert.Equal("Blank", (string)settings.Capture(false, false)["idleDisplayMode"]);

            settings.LoadDefaults();

            Assert.Equal("ItmPage", settings.Current.IdleDisplayMode);
        }

        [Fact]
        public void AbsentEncoderMode_StaysAbsent()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var stored = StoredDocument();
            stored.Remove("encoderMode");

            settings.Apply(stored, isDefault: false);
            var saved = settings.Capture(false, false);

            Assert.Null(saved["encoderMode"]);
        }

        [Fact]
        public void EncoderMode_RoundTripsAndCanBeChanged()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            settings.Apply(StoredDocument(), isDefault: false);

            Assert.Equal("mode-b", (string?)settings.Capture(false, false)["encoderMode"]);

            settings.UpdateEncoderMode("mode-c");

            Assert.Equal("mode-c", (string?)settings.Capture(false, false)["encoderMode"]);
        }

        [Fact]
        public void ButtonLighting_RoundTrips_KeepingValuesFromALaterBuild()
        {
            var host = new FakeLedModuleHost();
            var settings = SettingsWith(host);
            var stored = StoredDocument();
            stored["buttonLighting"] = new JObject
            {
                ["whileRunning"] = "someFutureMode",
                ["onExit"] = "off",
                ["colors"] = new JArray("#FF0000", "#00FF00"),
                ["brightness"] = new JArray(7, 2, 0),
                ["savedToWheel"] = "PSWBMW:abc",
            };

            settings.Apply(stored, isDefault: false);

            var lighting = settings.Current.ButtonLighting;
            Assert.Same(lighting, host.AppliedButtonLighting);
            Assert.True(lighting.ShowWhileRunning);
            Assert.False(lighting.KeepOnExit);
            Assert.True(JToken.DeepEquals(stored["buttonLighting"], settings.Capture(false, false)["buttonLighting"]));
        }

        [Fact]
        public void Defaults_ResetTheButtonLighting_ButRememberWhatTheWheelHolds()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var stored = StoredDocument();
            stored["buttonLighting"] = new JObject
            {
                ["whileRunning"] = "off",
                ["onExit"] = "off",
                ["colors"] = new JArray("#FF0000"),
                ["brightness"] = new JArray(3),
                ["savedToWheel"] = "PSWBMW:abc",
            };
            settings.Apply(stored, isDefault: false);

            settings.LoadDefaults();

            var lighting = settings.Current.ButtonLighting;
            Assert.Null(lighting.Colors);
            Assert.Null(lighting.Brightness);
            Assert.True(lighting.ShowWhileRunning);
            Assert.True(lighting.KeepOnExit);
            Assert.Equal("PSWBMW:abc", lighting.SavedToWheel);
        }

        [Fact]
        public void RecordingASave_KeepsAnEditMadeWhileItWasSent()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            settings.Apply(StoredDocument(), isDefault: false);

            // The user picks new colors on the UI thread while the frame thread saves.
            settings.UpdateButtonLighting(settings.Current.ButtonLighting.WithOnExit(ButtonLightingSettings.Off));
            settings.RecordSavedToWheel("PSWBMW:abc");

            var lighting = settings.Current.ButtonLighting;
            Assert.False(lighting.KeepOnExit);
            Assert.Equal("PSWBMW:abc", lighting.SavedToWheel);

            settings.RecordSavedToWheel(null);
            Assert.Null(settings.Current.ButtonLighting.SavedToWheel);
            Assert.False(settings.Current.ButtonLighting.KeepOnExit);
        }

        [Fact]
        public void ButtonLighting_KeepsFieldsFromALaterBuild_ThroughAnEdit_AndATemplateLeavesOutTheWheel()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var stored = StoredDocument();
            stored["buttonLighting"] = new JObject
            {
                ["whileRunning"] = "always",
                ["onExit"] = "keep",
                ["futureField"] = new JObject { ["nested"] = 1 },
                ["savedToWheel"] = "PSWBMW:abc",
            };
            settings.Apply(stored, isDefault: false);

            settings.UpdateButtonLighting(settings.Current.ButtonLighting.WithOnExit(ButtonLightingSettings.Off));

            var saved = (JObject)settings.Capture(false, false)["buttonLighting"]!;
            Assert.Equal("off", (string?)saved["onExit"]);
            Assert.Equal(1, (int?)saved["futureField"]?["nested"]);
            Assert.Equal("PSWBMW:abc", (string?)saved["savedToWheel"]);

            // Another device made from a template has its own wheel.
            var template = (JObject)settings.Capture(true, false)["buttonLighting"]!;
            Assert.Null(template["savedToWheel"]);
            Assert.Equal("off", (string?)template["onExit"]);
        }

        [Fact]
        public void ButtonLighting_LevelOutOfRange_ReadsAsMissing()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var stored = StoredDocument();
            stored["buttonLighting"] = JObject.Parse(
                "{ \"whileRunning\": \"always\", \"onExit\": \"keep\", \"brightness\": [99999999999999999999, 4294967296, 3] }");

            settings.Apply(stored, isDefault: false);

            Assert.Equal(new int?[] { null, null, 3 }, settings.Current.ButtonLighting.Brightness);
        }

        [Fact]
        public void Defaults_WithNothingSavedToTheWheel_WriteNoButtonLighting()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            settings.Apply(StoredDocument(), isDefault: false);

            settings.LoadDefaults();

            Assert.Same(ButtonLightingSettings.Default, settings.Current.ButtonLighting);
            Assert.Null(settings.Capture(false, false)["buttonLighting"]);
        }

        [Fact]
        public void SavedDeviceWithoutClassPosition_DefaultsToOff()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var stored = StoredDocument();
            stored.Remove("itmShowClassPosition");

            settings.Apply(stored, isDefault: false);

            Assert.False(settings.Current.ItmShowClassPosition);
            var saved = settings.Capture(false, false);
            Assert.Equal(false, (bool?)saved["itmShowClassPosition"]);
            Assert.Equal("keep-me", (string?)saved["futureExtension"]?["nested"]);
        }

        [Fact]
        public void ClassPosition_UpdatesAndResetsToDefaultOff()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var stored = StoredDocument();
            stored["itmShowClassPosition"] = false;
            settings.Apply(stored, isDefault: false);
            Assert.False(settings.Current.ItmShowClassPosition);

            settings.UpdateDisplay(new DisplaySettings { ItmShowClassPosition = true });
            Assert.True(settings.Current.ItmShowClassPosition);
            Assert.Equal(true, (bool?)settings.Capture(false, false)["itmShowClassPosition"]);

            // Unrelated settings edits must preserve ItmShowClassPosition.
            settings.UpdateEncoderMode("mode-c");
            Assert.True(settings.Current.ItmShowClassPosition);
            Assert.Equal(true, (bool?)settings.Capture(false, false)["itmShowClassPosition"]);

            settings.LoadDefaults();
            Assert.False(settings.Current.ItmShowClassPosition);
            Assert.Equal(false, (bool?)settings.Capture(false, false)["itmShowClassPosition"]);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void EveryFlagCombination_ProducesACompleteDocument(
            bool forTemplate, bool forDefaultSettings)
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            settings.Apply(StoredDocument(), isDefault: false);

            var saved = settings.Capture(forTemplate, forDefaultSettings);

            Assert.NotNull(saved["ledModuleSettings"]);
            Assert.Equal("keep-me", (string?)saved["futureExtension"]?["nested"]);
            Assert.Equal("PSWBMW", (string?)saved["wheelType"]);
        }

        // ── Failure handling ───────────────────────────────────────────────

        [Fact]
        public void RejectedSettings_AreNotCommitted()
        {
            var host = new FakeLedModuleHost();
            var settings = SettingsWith(host);
            settings.Apply(StoredDocument(), isDefault: false);

            var replacement = StoredDocument();
            replacement["displayMode"] = "Gear";
            host.AcceptSettings = false;

            Assert.Throws<InvalidOperationException>(
                () => settings.Apply(replacement, isDefault: false));

            // The rejected values must not have replaced the committed ones.
            Assert.Equal("Speed", settings.Current.DisplayMode);
        }

        [Fact]
        public void AfterARejectedApply_SavingIsRefused()
        {
            var host = new FakeLedModuleHost { AcceptSettings = false };
            var settings = SettingsWith(host);

            Assert.Throws<InvalidOperationException>(
                () => settings.Apply(StoredDocument(), isDefault: false));

            Assert.True(settings.IsFaulted);
            Assert.Throws<InvalidOperationException>(() => settings.Capture(false, false));
        }

        [Fact]
        public void ALaterSuccessfulApply_ClearsTheRefusal()
        {
            var host = new FakeLedModuleHost { AcceptSettings = false };
            var settings = SettingsWith(host);
            Assert.Throws<InvalidOperationException>(
                () => settings.Apply(StoredDocument(), isDefault: false));

            host.AcceptSettings = true;
            settings.Apply(StoredDocument(), isDefault: false);

            Assert.False(settings.IsFaulted);
            Assert.NotNull(settings.Capture(false, false));
        }

        [Fact]
        public void DefaultsAfterARejectedApply_ClearTheRefusal()
        {
            var host = new FakeLedModuleHost { AcceptSettings = false };
            var settings = SettingsWith(host);
            Assert.Throws<InvalidOperationException>(
                () => settings.Apply(StoredDocument(), isDefault: false));

            settings.LoadDefaults();

            Assert.False(settings.IsFaulted);
            Assert.NotNull(settings.Capture(false, false));
        }

        [Fact]
        public void AnApplyThatCannotBeReconciled_BlocksSaving()
        {
            // The module took the settings but cannot describe what it now
            // holds, so there is no way to tell which parts of the document are
            // still ours to keep. Saving either half would persist a mixture.
            var host = new FakeLedModuleHost();
            var settings = SettingsWith(host);
            settings.Apply(StoredDocument(), isDefault: false);

            host.ThrowOnCapture = true;
            Assert.Throws<InvalidOperationException>(
                () => settings.Apply(StoredDocument(), isDefault: false));

            host.ThrowOnCapture = false;
            Assert.True(settings.IsFaulted);
            Assert.Throws<InvalidOperationException>(() => settings.Capture(false, false));
        }

        [Fact]
        public void AFailedCapture_IsNotLatched()
        {
            // Serialization can fail transiently while the editor is mid-edit;
            // latching that would block every later save.
            var host = new FakeLedModuleHost();
            var settings = SettingsWith(host);
            settings.Apply(StoredDocument(), isDefault: false);

            host.ThrowOnCapture = true;
            Assert.Throws<InvalidOperationException>(() => settings.Capture(false, false));

            host.ThrowOnCapture = false;
            Assert.False(settings.IsFaulted);
            Assert.NotNull(settings.Capture(false, false));
        }

        [Fact]
        public void FailedDefaults_LeaveTheCommittedSettingsAlone()
        {
            var host = new FakeLedModuleHost { ThrowOnDefaults = true };
            var settings = SettingsWith(host);
            settings.Apply(StoredDocument(), isDefault: false);

            Assert.Throws<InvalidOperationException>(() => settings.LoadDefaults());

            Assert.Equal("Speed", settings.Current.DisplayMode);
        }

        [Fact]
        public void APartlyAppliedReset_BlocksSaving()
        {
            // A reset that failed part way leaves the module holding neither the
            // old settings nor the defaults; saving that would replace a good
            // file with a state nobody chose.
            var host = new FakeLedModuleHost
            {
                ThrowOnDefaults = true,
                MutateBeforeThrowingOnDefaults = true,
            };
            var settings = SettingsWith(host);
            settings.Apply(StoredDocument(), isDefault: false);

            Assert.Throws<InvalidOperationException>(() => settings.LoadDefaults());

            Assert.True(settings.IsFaulted);
            Assert.Throws<InvalidOperationException>(() => settings.Capture(false, false));
        }

        [Fact]
        public void NonObjectSettings_AreRejected()
        {
            var settings = SettingsWith(new FakeLedModuleHost());

            Assert.Throws<ArgumentException>(
                () => settings.Apply(new JArray(), isDefault: false));
        }

        // ── Defaults ───────────────────────────────────────────────────────

        [Fact]
        public void Defaults_ResetOwnSettingsButKeepUnknownOnes()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            settings.Apply(StoredDocument(), isDefault: false);

            settings.LoadDefaults();
            var saved = settings.Capture(false, false);

            Assert.Equal(DisplaySettings.DefaultMode, (string?)saved["displayMode"]);
            Assert.Null(saved["encoderMode"]);
            // A reset of FanaBridge's options has no business discarding
            // settings that belong to something else.
            Assert.Equal("keep-me", (string?)saved["futureExtension"]?["nested"]);
        }

        [Fact]
        public void Defaults_ClearLedDataForChannelsWithNoDriver()
        {
            // "encoders" is kept through ordinary saves because the module has
            // no driver to describe it — but a reset is explicit, and leaving it
            // would resurrect the old profile if a later profile change gave
            // that channel a driver.
            var settings = SettingsWith(new FakeLedModuleHost("leds", "buttons", "raw"));
            settings.Apply(StoredDocument(), isDefault: false);
            Assert.Equal("encoders-kept",
                (string?)settings.Capture(false, false)["encoders"]?["activeProfileId"]);

            settings.LoadDefaults();
            var saved = settings.Capture(false, false);

            // The module reports the channel as empty, and nothing stored
            // overrides that any more.
            Assert.Equal(JTokenType.Null, saved["encoders"]?.Type);
            // Settings that are nobody's business but their own still survive.
            Assert.Equal("keep-me", (string?)saved["futureExtension"]?["nested"]);
        }

        // ── Notifications ──────────────────────────────────────────────────

        [Fact]
        public void Committing_NotifiesListeners()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var notifications = 0;
            settings.Changed += (_, __) => notifications++;

            settings.Apply(StoredDocument(), isDefault: false);
            settings.LoadDefaults();

            Assert.Equal(2, notifications);
        }

        [Fact]
        public void ARejectedApply_NotifiesNobody()
        {
            var settings = SettingsWith(new FakeLedModuleHost { AcceptSettings = false });
            var notified = false;
            settings.Changed += (_, __) => notified = true;

            Assert.Throws<InvalidOperationException>(
                () => settings.Apply(StoredDocument(), isDefault: false));

            Assert.False(notified);
        }

        [Fact]
        public void AFailingListener_DoesNotBreakTheCommit()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            settings.Changed += (_, __) => throw new InvalidOperationException("panel blew up");
            var reached = false;
            settings.Changed += (_, __) => reached = true;

            settings.Apply(StoredDocument(), isDefault: false);

            Assert.True(reached);
            Assert.NotNull(settings.Capture(false, false));
        }

        // ── Built-in screen / idle display settings ────────────────────────

        [Fact]
        public void IdleDisplaySettings_HaveExpectedDefaults()
        {
            var settings = SettingsWith(new FakeLedModuleHost());

            Assert.Equal(DisplaySettings.IdleModeItmPage, settings.Current.IdleDisplayMode);
            Assert.Equal(DisplaySettings.DefaultIdleMinutes, settings.Current.IdleDisplayMinutes);

            var saved = settings.Capture(false, false);
            Assert.Equal("ItmPage", (string?)saved["idleDisplayMode"]);
            Assert.Equal(0, (int?)saved["idleDisplayMinutes"]);
        }

        [Fact]
        public void MissingIdleDisplayKeys_LoadWithDefaults_AndPreserveUnknownRoots()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var stored = StoredDocument();
            stored.Remove("idleDisplayMode");
            stored.Remove("idleDisplayMinutes");

            settings.Apply(stored, isDefault: false);

            Assert.Equal(DisplaySettings.IdleModeItmPage, settings.Current.IdleDisplayMode);
            Assert.Equal(0, settings.Current.IdleDisplayMinutes);
            var saved = settings.Capture(false, false);
            Assert.Equal("ItmPage", (string?)saved["idleDisplayMode"]);
            Assert.Equal(0, (int?)saved["idleDisplayMinutes"]);
            Assert.Equal("keep-me", (string?)saved["futureExtension"]?["nested"]);
        }

        [Theory]
        [InlineData("Logo", "Logo", 5)]
        [InlineData("LogoInverted", "LogoInverted", 0)]
        [InlineData("None", "Logo", 60)]
        public void BuiltInScreenSettings_RoundTripAndPreserveUnknownRoots(
            string displayMode, string idleMode, int idleMinutes)
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var stored = StoredDocument();
            stored["displayMode"] = displayMode;
            stored["idleDisplayMode"] = idleMode;
            stored["idleDisplayMinutes"] = idleMinutes;

            settings.Apply(stored, isDefault: false);
            var saved = settings.Capture(false, false);

            Assert.Equal(displayMode, settings.Current.DisplayMode);
            Assert.Equal(idleMode, settings.Current.IdleDisplayMode);
            Assert.Equal(idleMinutes, settings.Current.IdleDisplayMinutes);
            Assert.Equal(displayMode, (string?)saved["displayMode"]);
            Assert.Equal(idleMode, (string?)saved["idleDisplayMode"]);
            Assert.Equal(idleMinutes, (int?)saved["idleDisplayMinutes"]);
            Assert.Equal("keep-me", (string?)saved["futureExtension"]?["nested"]);
        }
    }
}
