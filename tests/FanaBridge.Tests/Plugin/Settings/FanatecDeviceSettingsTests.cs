using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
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

            // Every setting, one by one: the display settings are a value of
            // their own inside the snapshot, and each of theirs counts too.
            var settingsOf = new List<(string Name, bool IsDisplay, Func<FanatecSettingsSnapshot, object?> Read)>();
            foreach (var property in typeof(FanatecSettingsSnapshot).GetProperties())
            {
                if (property.Name != nameof(original.Display))
                    settingsOf.Add((property.Name, false, s => property.GetValue(s)));
            }
            foreach (var property in typeof(DisplaySettings).GetProperties())
                settingsOf.Add((property.Name, true, s => property.GetValue(s.Display)));

            foreach (var setting in settingsOf)
                Assert.False(Equals(setting.Read(original), setting.Read(defaults)),
                    $"Give {setting.Name} a non-default fixture value.");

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

                foreach (var setting in settingsOf)
                {
                    var value = setting.Read(source);
                    var fallback = setting.Read(defaults);
                    bool isEncoder = setting.Name == nameof(original.EncoderMode);
                    bool isLighting = setting.Name == nameof(original.ButtonLighting);
                    Assert.True(Equals(setting.IsDisplay ? fallback : value, setting.Read(display)),
                        $"{setting.Name} after WithDisplay");
                    Assert.True(Equals(isEncoder ? fallback : value, setting.Read(encoder)),
                        $"{setting.Name} after WithEncoderMode");
                    Assert.True(Equals(isLighting ? fallback : value, setting.Read(lighting)),
                        $"{setting.Name} after WithButtonLighting");
                }
            }
        }

        [Fact]
        public void EditingOneDisplaySetting_KeepsEveryOtherSetting()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            settings.Apply(StoredDocument(), isDefault: false);
            var before = settings.Capture(false, false);

            var committed = settings.UpdateDisplay(d => d with { IdleDisplayMinutes = 60 });

            Assert.Equal(60, committed.IdleDisplayMinutes);
            Assert.Same(committed, settings.Current.Display);
            before["idleDisplayMinutes"] = 60;
            Assert.True(JToken.DeepEquals(before, settings.Capture(false, false)),
                "only the edited setting may differ, got: " + settings.Capture(false, false));
        }

        [Fact]
        public void AnEditThatChangesNothing_NotifiesNobody_AndKeepsTheSnapshot()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            settings.Apply(StoredDocument(), isDefault: false);
            var before = settings.Current;
            var notifications = 0;
            settings.Changed += (_, __) => notifications++;

            var committed = settings.UpdateDisplay(d => d with { DisplayMode = "Speed" });

            Assert.Same(before, settings.Current);
            Assert.Same(before.Display, committed);
            Assert.Equal(0, notifications);

            settings.UpdateDisplay(d => d with { DisplayMode = "Gear" });
            Assert.Equal(1, notifications);
        }

        [Fact]
        public void AnEditedDisplayValueThatCannotBeStored_BecomesItsDefault()
        {
            var settings = SettingsWith(new FakeLedModuleHost());

            var committed = settings.UpdateDisplay(d => d with
            {
                DisplayMode = null, IdleDisplayMode = null, IdleDisplayMinutes = -3,
            });

            Assert.Equal(new DisplaySettings(), committed);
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
            Assert.False(settings.Current.Display.ItmKeepOnDuringGame);

            var stored = StoredDocument();
            stored.Remove("itmKeepOnDuringGame");
            settings.Apply(stored, isDefault: false);

            Assert.False(settings.Current.Display.ItmKeepOnDuringGame);
            Assert.Equal(false, (bool?)settings.Capture(false, false)["itmKeepOnDuringGame"]);

            settings.UpdateDisplay(d => d with { ItmKeepOnDuringGame = true });

            Assert.True(settings.Current.Display.ItmKeepOnDuringGame);
            Assert.Equal(true, (bool?)settings.Capture(false, false)["itmKeepOnDuringGame"]);

            settings.LoadDefaults();

            Assert.False(settings.Current.Display.ItmKeepOnDuringGame);
            Assert.Equal(false, (bool?)settings.Capture(false, false)["itmKeepOnDuringGame"]);
        }

        [Fact]
        public void IdleBlank_RoundTrips_AndDefaultsBackToTheItmPage()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            Assert.Equal("ItmPage", settings.Current.Display.IdleDisplayMode);

            settings.UpdateDisplay(d => d with { IdleDisplayMode = DisplaySettings.IdleModeBlank });

            Assert.Equal("Blank", settings.Current.Display.IdleDisplayMode);
            Assert.Equal("Blank", (string)settings.Capture(false, false)["idleDisplayMode"]);

            settings.LoadDefaults();

            Assert.Equal("ItmPage", settings.Current.Display.IdleDisplayMode);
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

            Assert.False(settings.Current.Display.ItmShowClassPosition);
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
            Assert.False(settings.Current.Display.ItmShowClassPosition);

            settings.UpdateDisplay(d => d with { ItmShowClassPosition = true });
            Assert.True(settings.Current.Display.ItmShowClassPosition);
            Assert.Equal(true, (bool?)settings.Capture(false, false)["itmShowClassPosition"]);

            // Unrelated settings edits must preserve ItmShowClassPosition.
            settings.UpdateEncoderMode("mode-c");
            Assert.True(settings.Current.Display.ItmShowClassPosition);
            Assert.Equal(true, (bool?)settings.Capture(false, false)["itmShowClassPosition"]);

            settings.LoadDefaults();
            Assert.False(settings.Current.Display.ItmShowClassPosition);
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
            Assert.Equal("Speed", settings.Current.Display.DisplayMode);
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

            Assert.Equal("Speed", settings.Current.Display.DisplayMode);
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

        // ── Edits and applied documents at the same moment ─────────────────

        // A second document that shares no display setting with StoredDocument.
        private static JObject OtherDocument()
        {
            var other = StoredDocument();
            other["displayMode"] = "Gear";
            other["idleDisplayMode"] = "Logo";
            other["idleDisplayMinutes"] = 5;
            other["itmEnabled"] = true;
            other["itmShowLapTotal"] = true;
            other["itmShowPositionTotal"] = false;
            other["itmShowClassPosition"] = false;
            other["itmDefaultPage"] = 2;
            other["itmKeepOnDuringGame"] = false;
            return other;
        }

        [Fact]
        public void AnEditThatArrivesWhileADocumentIsApplied_WaitsForIt_AndChangesOnlyItsOwnSetting()
        {
            var host = new FakeLedModuleHost();
            var settings = SettingsWith(host);
            settings.Apply(StoredDocument(), isDefault: false);

            // The module is given the document while the owner holds its lock,
            // so an edit started here arrives in the middle of the apply.
            var edit = new Thread(
                () => settings.UpdateDisplay(d => d with { IdleDisplayMinutes = 60 }));
            bool? editGotInDuringTheApply = null;
            host.DuringApply = () =>
            {
                host.DuringApply = null;
                edit.Start();
                editGotInDuringTheApply = edit.Join(TimeSpan.FromMilliseconds(300));
            };

            settings.Apply(OtherDocument(), isDefault: false);
            Assert.True(edit.Join(TimeSpan.FromSeconds(10)));

            // It waited, so it was made to the new document: that document
            // whole, with the one setting the edit was about.
            Assert.False(editGotInDuringTheApply);
            var expected = OtherDocument();
            expected["idleDisplayMinutes"] = 60;
            Assert.True(JToken.DeepEquals(expected, settings.Capture(false, false)),
                "expected the applied document with only the edited setting changed, got: " +
                settings.Capture(false, false));
        }

        [Fact]
        public async Task EditsRacingAppliedDocuments_NeverLeaveAMixtureOfTheTwoDocuments()
        {
            var settings = SettingsWith(new FakeLedModuleHost());
            var documents = new[] { StoredDocument(), OtherDocument() };
            settings.Apply(documents[0], isDefault: false);

            // What each document reads as, with the one setting the edits touch set aside.
            var whole = new[]
            {
                FanatecSettingsSnapshot.FromJson(documents[0]).Display with { IdleDisplayMinutes = 0 },
                FanatecSettingsSnapshot.FromJson(documents[1]).Display with { IdleDisplayMinutes = 0 },
            };
            Assert.NotEqual(whole[0], whole[1]);

            const int rounds = 3000;
            DisplaySettings? mixture = null;
            void Check(DisplaySettings seen)
            {
                var rest = seen with { IdleDisplayMinutes = 0 };
                if (!rest.Equals(whole[0]) && !rest.Equals(whole[1]))
                    Volatile.Write(ref mixture, seen);
            }

            var applying = Task.Run(() =>
            {
                for (int i = 0; i < rounds; i++)
                    settings.Apply(documents[i % 2], isDefault: false);
            });
            var editing = Task.Run(() =>
            {
                for (int i = 0; i < rounds; i++)
                    Check(settings.UpdateDisplay(d => d with { IdleDisplayMinutes = 100 + i % 7 }));
            });
            var reading = Task.Run(() =>
            {
                while (!applying.IsCompleted || !editing.IsCompleted)
                    Check(settings.Current.Display);
            });
            await Task.WhenAll(applying, editing, reading);

            Assert.True(mixture == null, "saw display settings that belong to neither document: " + mixture);
            Check(settings.Current.Display);
            Assert.Null(mixture);
        }

        // ── Built-in screen / idle display settings ────────────────────────

        [Fact]
        public void IdleDisplaySettings_HaveExpectedDefaults()
        {
            var settings = SettingsWith(new FakeLedModuleHost());

            Assert.Equal(DisplaySettings.IdleModeItmPage, settings.Current.Display.IdleDisplayMode);
            Assert.Equal(DisplaySettings.DefaultIdleMinutes, settings.Current.Display.IdleDisplayMinutes);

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

            Assert.Equal(DisplaySettings.IdleModeItmPage, settings.Current.Display.IdleDisplayMode);
            Assert.Equal(0, settings.Current.Display.IdleDisplayMinutes);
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

            Assert.Equal(displayMode, settings.Current.Display.DisplayMode);
            Assert.Equal(idleMode, settings.Current.Display.IdleDisplayMode);
            Assert.Equal(idleMinutes, settings.Current.Display.IdleDisplayMinutes);
            Assert.Equal(displayMode, (string?)saved["displayMode"]);
            Assert.Equal(idleMode, (string?)saved["idleDisplayMode"]);
            Assert.Equal(idleMinutes, (int?)saved["idleDisplayMinutes"]);
            Assert.Equal("keep-me", (string?)saved["futureExtension"]?["nested"]);
        }
    }
}
