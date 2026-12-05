using System;
using System.Linq;
using System.Reflection;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Devices;
using FanaBridge.Tests.TestDoubles;
using SimHub.Plugins.Devices;
using Xunit;

namespace FanaBridge.Tests.Plugin.Devices
{
    /// <summary>
    /// A device added from a module's catalog entry has to end up as the hub +
    /// module device itself: SimHub saves a device under its descriptor's id,
    /// and a device saved under a catalog id would be a second, separate device.
    /// </summary>
    public class HubModuleDeviceInstanceTests
    {
        static HubModuleDeviceInstanceTests()
        {
            // SimHub's Profile static initializer wants this directory next to
            // the binary (see FanatecWheelDeviceInstanceTests).
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory, "JavascriptExtensions"));
        }

        private static readonly DeviceConfig Config = ConfigFor("PHUB", "PBME");

        private static DeviceConfig ConfigFor(string wheel, string module)
        {
            var profile = WheelProfileStore.Resolve(wheel, module, null, out _);
            Assert.NotNull(profile);
            return new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) };
        }

        private static DeviceDescriptor Device() =>
            new DeviceDescriptor { DeviceTypeID = Config.DeviceTypeId, Name = "device", MaximumInstances = 1 };

        private static ModuleCatalogDescriptor EntryFor(DeviceDescriptor device) =>
            new ModuleCatalogDescriptor("", Config, device, primary: true);

        private static HubModuleDeviceInstance Instance() =>
            new HubModuleDeviceInstance(Config, null, new FakeLedModuleHost()) { PluginResolver = () => null };

        [Fact]
        public void GivenACatalogEntry_HoldsTheDeviceItAdds()
        {
            var device = Device();
            var instance = Instance();

            instance.DeviceDescriptor = EntryFor(device);

            Assert.Same(device, instance.DeviceDescriptor);
        }

        [Fact]
        public void GivenItsOwnDescriptor_KeepsIt()
        {
            var device = Device();
            var instance = Instance();

            instance.DeviceDescriptor = device;

            Assert.Same(device, instance.DeviceDescriptor);
        }

        [Fact]
        public void Init_ReplacesAnEntryThatBypassedTheSetter()
        {
            var device = Device();
            var instance = Instance();
            // As if SimHub had stored the descriptor without the property.
            typeof(DeviceInstance)
                .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single(f => f.FieldType == typeof(DeviceDescriptor))
                .SetValue(instance, EntryFor(device));
            Assert.IsType<ModuleCatalogDescriptor>(instance.DeviceDescriptor);

            instance.Init(null);

            Assert.Same(device, instance.DeviceDescriptor);
        }

        // FanaBridge's "isn't added to SimHub yet" prompt asks this. A device
        // that somehow kept its catalog entry is still that hub + module's
        // device; SimHub's own limit already says so.
        [Fact]
        public void ADeviceStillHoldingAnEntry_CountsAsTheDeviceItAdds()
        {
            var device = Device();
            var plain = new FanatecWheelDeviceInstance(Config, null, new FakeLedModuleHost());
            plain.DeviceDescriptor = EntryFor(device);
            Assert.IsType<ModuleCatalogDescriptor>(plain.DeviceDescriptor);

            Assert.True(SimHubDevicesGateway.IsDeviceOfType(plain, "Fanatec_PHUB_PBME"));
            Assert.False(SimHubDevicesGateway.IsDeviceOfType(plain, "FanatecCatalog_PHUB_PBME"));
            Assert.False(SimHubDevicesGateway.IsDeviceOfType(plain, "Fanatec_PHUB_PBMR"));
            Assert.False(SimHubDevicesGateway.IsDeviceOfType(null, "Fanatec_PHUB_PBME"));
        }
    }
}
