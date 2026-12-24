using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using SimHub.Plugins;
using SimHub.Plugins.Devices;
using Xunit;

namespace FanaBridge.Tests.Contracts
{
    /// <summary>
    /// SimHub collects every brand's devices in one go, and tears down a
    /// disabled plugin without a try of its own. So whatever is wrong with an
    /// installed FanaBridge may cost the user FanaBridge, but nothing else.
    ///
    /// SimHub and .NET both remember what they have loaded, so each case runs in
    /// an AppDomain of its own, in an empty folder that stands in for SimHub's.
    /// </summary>
    public sealed class FailureContainmentTests : IDisposable
    {
        private static readonly string BuildFolder = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string BuiltPlugin = Path.Combine(BuildFolder, "FanaBridge.dll");

        private readonly string _previousDirectory = Environment.CurrentDirectory;
        private readonly string _simHubFolder = Path.Combine(
            Path.GetTempPath(), "fanabridge-containment-" + Guid.NewGuid().ToString("N"));

        public FailureContainmentTests()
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
        /// A library SimHub won't load for FanaBridge, as when FanaBridge was
        /// built against a newer one than SimHub ships, fails wherever the code
        /// that needs it is first compiled.
        /// </summary>
        [Fact]
        public void LibraryThatWontLoad_CostsOnlyFanaBridge()
        {
            Assert.True(DevicesFrom(BuiltPlugin) > 0, "The unbroken plugin should list its devices.");

            var results = new Dictionary<string, int?>();
            foreach (var library in Assembly.ReflectionOnlyLoadFrom(BuiltPlugin).GetReferencedAssemblies())
            {
                // Windows brings its own, and FanaBridge's own are merged into the DLL that ships.
                if (!File.Exists(Path.Combine(BuildFolder, library.Name + ".dll"))
                    || library.Name.StartsWith("FanaBridge."))
                    continue;
                string broken = Path.Combine(_simHubFolder, library.Name, "FanaBridge.dll");
                Directory.CreateDirectory(Path.GetDirectoryName(broken));
                File.WriteAllBytes(broken, AskingForAnother(library.Name));
                results[library.Name] = DevicesFrom(broken);
            }

            Assert.Equal(0, results["log4net"]); // or the libraries aren't really being broken
        }

        /// <summary>
        /// A backup such as "FanaBridge (1).dll" in SimHub's folder is a second
        /// FanaBridge to SimHub, with the same devices.
        /// </summary>
        [Fact]
        public void SecondCopyInSimHubsFolder_CostsOnlyFanaBridgesDevices()
        {
            File.Copy(Path.Combine(BuildFolder, "SimHub.Plugins.dll"), "SimHub.Plugins.dll");
            File.Copy(BuiltPlugin, "FanaBridge.dll");
            var one = InOwnDomain(simHub => simHub.CollectDevices());
            Assert.Contains(one, IsFanaBridges);

            File.Copy(BuiltPlugin, "FanaBridge (1).dll");
            var two = InOwnDomain(simHub => simHub.CollectDevices());

            Assert.Equal(one.Where(id => !IsFanaBridges(id)), two);
            Assert.NotEmpty(two);
        }

        private static bool IsFanaBridges(string deviceTypeId) => deviceTypeId.StartsWith("Fanatec");

        private static int? DevicesFrom(string plugin) => InOwnDomain(simHub => simHub.UsePlugin(plugin));

        /// <summary>The plugin, asking for <paramref name="library"/> by a name nothing has.</summary>
        private static byte[] AskingForAnother(string library)
        {
            // Names in an assembly's metadata are zero-terminated UTF-8.
            byte[] plugin = File.ReadAllBytes(BuiltPlugin);
            byte[] name = Encoding.UTF8.GetBytes("\0" + library + "\0");
            int found = 0;
            for (int i = 0; i <= plugin.Length - name.Length; i++)
            {
                if (!name.Where((b, n) => plugin[i + n] != b).Any())
                {
                    plugin[i + name.Length - 2] = (byte)'!';
                    found++;
                }
            }
            Assert.True(found > 0, "Test setup: " + library + " not found in FanaBridge.dll's metadata.");
            return plugin;
        }

        private static T InOwnDomain<T>(Func<HostSide, T> use)
        {
            var domain = AppDomain.CreateDomain("SimHub", null, new AppDomainSetup
            {
                ApplicationBase = BuildFolder,
                // Or it gets the test runner's, whose library versions change with the .NET SDK.
                ConfigurationFile = AppDomain.CurrentDomain.SetupInformation.ConfigurationFile,
            });
            try
            {
                return use((HostSide)domain.CreateInstanceAndUnwrap(
                    typeof(HostSide).Assembly.FullName, typeof(HostSide).FullName));
            }
            finally
            {
                AppDomain.Unload(domain);
            }
        }

        /// <summary>What SimHub does with a plugin. Knows FanaBridge by name only, so it is not loaded early.</summary>
        internal sealed class HostSide : MarshalByRefObject
        {
            /// <summary>The number of devices listed, or null if SimHub would skip the registry's type.</summary>
            public int? UsePlugin(string path)
            {
                var assembly = Assembly.LoadFrom(path);
                int? devices = null;

                var registry = TypeFrom(assembly, "FanaBridge.Devices.FanatecDevicesRegistry");
                if (registry != null)
                    devices = ((IDeviceDescriptorsRegistry)Activator.CreateInstance(registry)).GetDevices().Count();

                var plugin = TypeFrom(assembly, "FanaBridge.FanatecPlugin");
                if (plugin != null)
                {
                    object instance;
                    try { instance = Activator.CreateInstance(plugin); }
                    catch (Exception) { return devices; } // SimHub leaves such a plugin out
                    ((IReusable)instance).FinalizePlugin();
                }
                return devices;
            }

            public string[] CollectDevices() =>
                SimHubPluginHostContractTests.CollectDevices().Select(d => d.DeviceTypeID).ToArray();

            private static Type? TypeFrom(Assembly assembly, string name)
            {
                try { return assembly.GetType(name); }
                catch (Exception) { return null; }
            }
        }
    }
}
