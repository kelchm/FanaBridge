using System;
using System.Linq;
using System.Runtime.CompilerServices;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Leds;
using FanaBridge.Settings;
using Newtonsoft.Json.Linq;
using SimHub.Plugins.DataPlugins.RGBDriver.LedsContainers;
using SimHub.Plugins.DataPlugins.RGBDriver.Settings;
using SimHub.Plugins.OutputPlugins.GraphicalDash.LedModules;
using Xunit;

namespace FanaBridge.Tests.Contracts
{
    /// <summary>
    /// What saving a device's settings assumes of SimHub's own LED module
    /// (docs/device-settings-lifecycle.md). The rest of the suite uses
    /// FakeLedModuleHost; only these run the real one, so a SimHub release that
    /// would lose a user's LED profiles fails here.
    /// </summary>
    public sealed class SimHubLedModuleContractTests : IDisposable
    {
        private const string HasRevAndButtonLeds = "GTSWX";
        private const string HasButtonLedsOnly = "PSWBMW";

        private readonly RunningSimHub _simHub = new RunningSimHub();

        public void Dispose() => _simHub.Dispose();

        [Fact]
        public void StoredLedProfilesAndBrightness_SurviveLoadAndSave()
        {
            var saved = StoredDocument();

            // Twice: the first load reads a file an earlier SimHub wrote, the
            // second one what this SimHub made of it.
            for (int restart = 1; restart <= 2; restart++)
            {
                saved = LoadAndSave(HasRevAndButtonLeds, saved, out var module);

                // The module's own answer first: FanatecDeviceSettings keeps the
                // stored data for a channel the module reports as null, which
                // would hide a module that no longer loads profiles at all.
                foreach (string channel in new[] { "leds", "buttons", "raw" })
                {
                    AssertUsersProfiles(channel, module, "by SimHub's module in load #" + restart);
                    AssertUsersProfiles(channel, saved, "after load and save #" + restart);
                }

                AssertBrightness(saved["ledModuleSettings"], "after load and save #" + restart);
            }
        }

        [Fact]
        public void ChannelsTheWheelHasNoLedsFor_KeepTheirStoredData()
        {
            var stored = StoredDocument();
            stored["encoders"] = Channel("encoders");
            stored["matrix"] = new JObject { ["kept"] = "matrix" };

            var saved = LoadAndSave(HasButtonLedsOnly, stored, out _);

            foreach (string channel in new[] { "encoders", "matrix" })
            {
                Assert.True(JToken.DeepEquals(stored[channel], saved[channel]),
                    $"Stored '{channel}' data was changed on a wheel with no LEDs for it. FanatecDeviceSettings keeps " +
                    "it only while LedModuleSettings.GetSettings reports a channel without a driver as null; check " +
                    "what it reports now. Saved: " + saved[channel]);
            }

            // SimHub gives stored "leds" a driver even on a wheel without them.
            AssertUsersProfiles("leds", saved, "on a wheel with no rev or flag LEDs");
        }

        [Fact]
        public void AProfileSimHubCannotRead_IsRejected_AndChangesNoBrightness()
        {
            using var host = HostFor(HasRevAndButtonLeds);
            var settings = new FanatecDeviceSettings(ConfigFor(HasRevAndButtonLeds), host);
            settings.Apply(StoredDocument(), isDefault: false);

            var unreadable = StoredDocument();
            unreadable["ledModuleSettings"] = new JObject { ["ButtonsBrightness"] = 5.0, ["LEDsBrightness"] = 6.0 };
            unreadable["raw"]!["Profiles"] = new JArray("not a profile");

            var error = Record.Exception(() => settings.Apply(unreadable, isDefault: false));

            Assert.True(error != null && settings.IsFaulted,
                "SimHub's LED module accepted a profile it cannot read, so the next save would replace the user's " +
                "profiles with whatever it made of them. FanatecLedModuleHost.Apply relies on SetSettings throwing.");
            AssertBrightness(host.Capture(false, false)["ledModuleSettings"], "after a rejected document");
        }

        /// <summary>
        /// SimHub's static events hold each channel driver and the LED manager,
        /// and through them everything the host was given. So something only
        /// the host refers to can be collected once all of them have let go.
        /// </summary>
        [Fact]
        public void ADisposedHost_LeavesNothingSubscribedToSimHub()
        {
            var heldByHost = UseAndDisposeAHost();

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.False(heldByHost.IsAlive,
                "Something still refers to a disposed LED module host. Most likely a SimHub static event does, and " +
                "would keep calling it on every LED update. Check that FanatecLedModuleHost.ChannelDrivers lists every " +
                "driver LedModuleSettings creates, and that disposing a driver and the manager still unsubscribes them.");
        }

        // Not inlined, so no local of this method is still a root when it returns.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference UseAndDisposeAHost()
        {
            var held = new object();
            using var host = HostFor(HasRevAndButtonLeds, held);

            // Every way the module replaces its channel drivers.
            Assert.True(host.Apply(StoredDocument(), isDefault: false));
            Assert.True(host.Apply(StoredDocument(), isDefault: false));
            host.LoadDefaults();
            var unreadable = StoredDocument();
            unreadable["raw"]!["Profiles"] = new JArray("not a profile");
            host.Apply(unreadable, isDefault: false);

            return new WeakReference(held);
        }

        // ── Stored settings ────────────────────────────────────────────────

        /// <summary>
        /// The parts of a device's settings file that a user made, as SimHub
        /// 9.13.11 writes them. Written out rather than captured from the
        /// module, because files from earlier versions are what a new SimHub
        /// has to read. Values differ from SimHub's defaults, so losing one shows.
        /// </summary>
        private static JObject StoredDocument() => new JObject
        {
            ["ledModuleSettings"] = JObject.Parse(@"{
                '_LEDsBrightness': 80.0, '_ButtonsBrightness': 65.0,
                'GlobalBrightnessPreset': { 'CurrentMode': 0, 'Brightness': 40.0, 'BrightnessSettings': {} },
                'LEDsBrightness': 80.0, 'ButtonsBrightness': 65.0,
                'IndividualLEDsMode': 1 }"),
            ["leds"] = Channel("leds"),
            ["buttons"] = Channel("buttons"),
            ["raw"] = Channel("raw"),
        };

        private static readonly Guid ActiveProfile = new Guid("5b0f6c1e-0d0b-4a57-9a53-1f1f6a3f2c11");

        /// <summary>Two profiles, the second one active and holding an effect.</summary>
        private static JObject Channel(string name) => JObject.Parse($@"{{
            'activeProfileId': '{ActiveProfile}',
            'Profiles': [
                {{ 'Name': '{name} sprint', 'ProfileId': '0c7d2a54-3a7e-4f0c-8a0e-6f3f0d8b7e01', 'LedContainers': [] }},
                {{ 'Name': '{name} endurance', 'ProfileId': '{ActiveProfile}', 'LedContainers': [
                    {{ 'ContainerType': 'StaticColor', 'StartPosition': 3, 'LedCount': 2, 'Color': 'Lime', 'IsEnabled': true }}
                ] }}
            ] }}");

        private static void AssertUsersProfiles(string channel, JObject saved, string when)
        {
            // Read with SimHub's own types, so a new file format is fine as
            // long as SimHub still finds the user's profiles in it.
            var settings = saved[channel]?.ToObject<LedsSettings>();
            var active = settings?.CurrentProfile;
            var effect = active?.LedContainers.OfType<StaticColorContainer>().SingleOrDefault();

            Assert.True(
                settings != null
                && settings.Profiles.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal)
                    .SequenceEqual(new[] { channel + " endurance", channel + " sprint" })
                && active!.ProfileId == ActiveProfile
                && effect != null && effect.IsEnabled && effect.StartPosition == 3 && effect.LedCount == 2
                && effect.Color.ToArgb() == System.Drawing.Color.Lime.ToArgb(),
                $"The user's '{channel}' LED profiles, active profile or effect were lost {when}. Check how SimHub's " +
                "LedModuleSettings.SetSettings and GetSettings now read and write that channel. Saved: " + saved[channel]);
        }

        private static void AssertBrightness(JToken? module, string when)
        {
            Assert.True(
                (double?)module?[nameof(LedModuleSettings.LEDsBrightness)] == 80.0
                && (double?)module[nameof(LedModuleSettings.ButtonsBrightness)] == 65.0
                && (double?)module[nameof(LedModuleSettings.GlobalBrightnessPreset)]?["Brightness"] == 40.0
                && module[nameof(LedModuleSettings.IndividualLEDsMode)]?.ToObject<IndividualLEDsMode>() == IndividualLEDsMode.Combined,
                $"The user's brightness or individual LEDs mode was not kept {when}. FanatecLedModuleHost reads and " +
                "writes these by serializing the LedModuleSettings object; check what that contains now: " + module);
        }

        // ── The real module ────────────────────────────────────────────────

        private static DeviceConfig ConfigFor(string wheelCode)
        {
            var profile = WheelProfileStore.FindByWheelType(wheelCode);
            Assert.NotNull(profile);
            return new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) };
        }

        private static FanatecLedModuleHost HostFor(string wheelCode, object? held = null)
        {
            var config = ConfigFor(wheelCode);
            return new FanatecLedModuleHost(
                config,
                pluginResolver: () => { GC.KeepAlive(held); return null; },
                currentCapabilities: () => config.Capabilities);
        }

        /// <summary>
        /// One SimHub session: a new device loads the document and saves it.
        /// <paramref name="module"/> is what SimHub's LED module alone reports.
        /// </summary>
        private static JObject LoadAndSave(string wheelCode, JObject document, out JObject module)
        {
            using var host = HostFor(wheelCode);
            var settings = new FanatecDeviceSettings(ConfigFor(wheelCode), host);
            settings.Apply(document, isDefault: false);
            module = host.Capture(false, false);

            // Through text, as a settings file is.
            return JObject.Parse(settings.Capture(false, false).ToString());
        }
    }
}
