using System;
using System.Linq;
using SimHub.Plugins;
using SimHub.Plugins.Devices;

namespace FanaBridge.Devices
{
    /// <summary>
    /// Read-and-check access to SimHub's Devices plugin for the settings
    /// page's add-device prompt. FanaBridge registers device descriptors via
    /// <see cref="FanatecDevicesRegistry"/>, but whether the user has actually
    /// ADDED a device is state owned by SimHub's DevicesPlugin: an un-added
    /// device has no DeviceInstance at all, so added-ness is invisible to
    /// FanaBridge's own device instances and must be queried here.
    /// </summary>
    public static class SimHubDevicesGateway
    {
        /// <summary>SimHub's Devices plugin, or null if not (yet) loaded.</summary>
        public static DevicesPlugin Resolve(PluginManager pluginManager)
        {
            return pluginManager?.GetPlugin<DevicesPlugin>();
        }

        /// <summary>
        /// Whether SimHub registered a descriptor with this DeviceTypeID.
        /// SimHub collects descriptors at startup, and SimHub 9.13+ collects
        /// them again whenever its Add device list opens. Until one of those
        /// happens, a profile created this session has a config but no
        /// descriptor, and offering an add for it would silently do nothing.
        /// </summary>
        public static bool HasDescriptor(DevicesPlugin devices, string deviceTypeId)
        {
            var descriptors = devices?.DevicesPluginSettings?.DeviceDescriptors;
            if (descriptors == null || deviceTypeId == null)
                return false;

            // Ordinal: SimHub resolves DeviceTypeIDs with ==, never ignore-case.
            return descriptors.Any(d =>
                string.Equals(d?.DeviceTypeID, deviceTypeId, StringComparison.Ordinal));
        }

        /// <summary>
        /// Whether the user has added a device with this DeviceTypeID.
        /// Flattens composite devices the same way SimHub's own device list
        /// does. An exact-id check matches SimHub's instance limit because no
        /// two FanaBridge devices share a ParentDeviceTypeID, which SimHub
        /// would otherwise use to count several device types as one.
        /// </summary>
        public static bool IsDeviceAdded(DevicesPlugin devices, string deviceTypeId)
        {
            if (devices?.DevicesPluginSettings == null || deviceTypeId == null)
                return false;

            return devices.GetDevices().Any(d => IsDeviceOfType(d, deviceTypeId));
        }

        /// <summary>
        /// A device still holding a catalog entry counts as the device that
        /// entry adds: SimHub's limit already treats the two as one.
        /// </summary>
        internal static bool IsDeviceOfType(DeviceInstance device, string deviceTypeId) =>
            string.Equals(
                ModuleCatalogDescriptor.Unwrap(device?.DeviceDescriptor)?.DeviceTypeID,
                deviceTypeId, StringComparison.Ordinal);
    }
}
