using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using FanaBridge.Devices;
using FanaBridge.Settings;
using SimHub.Plugins;
using SimHub.Plugins.Devices;
using Xunit;

namespace FanaBridge.Tests.Contracts
{
    /// <summary>
    /// What FanaBridge assumes about SimHub's plugin host, checked against
    /// SimHub's own code: that SimHub accepts the device list FanaBridge
    /// registers, and that it keeps settings where FanaBridge reads them.
    /// SimHub works relative to the current directory, so each test runs in
    /// an empty folder of its own.
    ///
    /// SimHub has no public way in to either, so the entry points are found by
    /// type, not by name. When a SimHub refactor has moved one, the test fails
    /// and says so: skipped, it would stop protecting anything unnoticed. The
    /// rest of the host (Init, adding a device, restarts between games) needs a
    /// running SimHub.
    /// </summary>
    public sealed class SimHubPluginHostContractTests : IDisposable
    {
        private const string SettingsName = "FanaBridgeSettings";

        private readonly string _previousDirectory = Environment.CurrentDirectory;
        private readonly string _simHubFolder = Path.Combine(
            Path.GetTempPath(), "fanabridge-host-" + Guid.NewGuid().ToString("N"));

        public SimHubPluginHostContractTests()
        {
            Directory.CreateDirectory(_simHubFolder);
            Environment.CurrentDirectory = _simHubFolder;
        }

        public void Dispose()
        {
            Environment.CurrentDirectory = _previousDirectory;
            try { Directory.Delete(_simHubFolder, recursive: true); } catch { }
        }

        /// <summary>
        /// SimHub finds FanaBridge's registry, puts its devices in one list with
        /// every other brand's, and checks that list. If the check fails, the
        /// user loses all their devices, not only Fanatec ones.
        /// </summary>
        [Fact]
        public void SimHub_AcceptsTheDevicesFanaBridgeRegisters()
        {
            // SimHub looks for registries in the DLLs of its own folder.
            foreach (var assembly in new[] { typeof(DevicesPlugin).Assembly, typeof(FanatecDevicesRegistry).Assembly })
                File.Copy(assembly.Location, Path.GetFileName(assembly.Location));

            var registered = new FanatecDevicesRegistry().GetDevices().Select(d => d.DeviceTypeID).ToList();

            List<string> accepted;
            try
            {
                accepted = CollectDevices().Select(d => d.DeviceTypeID).ToList();
            }
            catch (TargetInvocationException ex)
            {
                throw new InvalidOperationException(
                    "SimHub rejects the device list with FanaBridge's devices in it. Users would lose every device, " +
                    "of every brand. Compare SimHub's checks with ModuleCatalog.FindProblem and what " +
                    "FanatecDevicesRegistry registers. SimHub said: " + ex.InnerException, ex.InnerException);
            }

            var missing = registered.Except(accepted, StringComparer.Ordinal).ToList();
            Assert.NotEmpty(registered);
            Assert.True(missing.Count == 0,
                "SimHub's device list lacks devices FanaBridge registers: " + string.Join(", ", missing) +
                ". Check how SimHub finds an IDeviceDescriptorsRegistry and whether it now filters the list.");
        }

        /// <summary>Has SimHub collect every registry's devices from the current directory.</summary>
        internal static IEnumerable<DeviceDescriptor> CollectDevices()
        {
            // The parameterless static that does it.
            var collect = typeof(DevicesPlugin)
                .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(m => m.GetParameters().Length == 0 && !m.IsGenericMethod
                    && typeof(IEnumerable<DeviceDescriptor>).IsAssignableFrom(m.ReturnType))
                .ToList();
            Assert.True(collect.Count == 1,
                "Test setup, not necessarily a SimHub problem: SimHub no longer collects devices in one static method of DevicesPlugin. Find where it does now, " +
                "compare its checks with ModuleCatalog.FindProblem, and update this test.");
            return (IEnumerable<DeviceDescriptor>)collect[0].Invoke(null, null);
        }

        /// <summary>
        /// SimHub builds devices whether or not the plugin runs, so
        /// <see cref="PersistedPluginSettings"/> reads the settings file, and
        /// SimHub's backups of it, directly. If SimHub kept them elsewhere, a
        /// user's profile choice would silently stop applying to the device.
        /// </summary>
        [Fact]
        public void SettingsSimHubSaved_AreReadDirectly_FromTheFileOrItsBackup()
        {
            using var simHub = new RunningSimHub();
            var plugin = new FanatecPlugin { Settings = new FanatecPluginSettings { EnableUpdateCheck = false } };

            foreach (string profile in new[] { "older", "newer" })
            {
                plugin.Settings.ProfileOverrides = new Dictionary<string, string> { ["CSLSWGT3"] = profile };
                plugin.SaveSettings();
            }

            AssertBothRead("newer", plugin, "the settings file");
            Assert.False(ReadThroughSimHub(plugin).EnableUpdateCheck,
                "SimHub gave back a default instead of the saved choice. Check how it now stores FanatecPluginSettings.");

            File.WriteAllText(PersistedPluginSettings.DefaultSettingsPath(), "{ cut off");
            AssertBothRead("older", plugin, "SimHub's backup of an unreadable settings file");
        }

        private static FanatecPluginSettings ReadThroughSimHub(FanatecPlugin plugin) =>
            plugin.ReadCommonSettings(SettingsName, () => new FanatecPluginSettings());

        private static void AssertBothRead(string expected, FanatecPlugin plugin, string source)
        {
            // Ours first: SimHub might repair a file it had to read from a backup.
            PersistedPluginSettings.ReadProfileOverrides().TryGetValue("CSLSWGT3", out string? direct);
            ReadThroughSimHub(plugin).ProfileOverrides.TryGetValue("CSLSWGT3", out string? simHubs);

            Assert.True(simHubs == expected && direct == expected,
                $"Reading {source}: expected profile '{expected}', SimHub read '{simHubs}', " +
                $"PersistedPluginSettings read '{direct}'. Compare the paths and fallback in " +
                "PersistedPluginSettings with where SimHub's SaveCommonSettings writes. Files now: " +
                string.Join(", ", Directory.GetFiles(".", "*", SearchOption.AllDirectories)));
        }
    }
}
