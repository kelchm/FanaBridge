using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using FanaBridge.Core.Devices.Profiles;
using SimHub.Plugins.Devices;

namespace FanaBridge.Devices
{
    /// <summary>
    /// Turns the device list into the one SimHub's manual Add-device list
    /// should show: each hub + module device hidden behind a
    /// <see cref="ModuleCatalogDescriptor"/>, one card per module.
    ///
    /// This leans on SimHub behaviour that is public but not a documented
    /// contract. Whenever something about it looks off, the list is returned
    /// as it came, with every hub + module device listed on its own.
    /// </summary>
    internal static class ModuleCatalog
    {
        /// <summary>
        /// Whether a device can still replace the descriptor SimHub hands it,
        /// which is what turns a catalog entry into the real device.
        /// </summary>
        internal static readonly bool SwapSupported = CanOverrideDescriptor(typeof(DeviceInstance));

        internal static bool CanOverrideDescriptor(Type deviceInstanceType)
        {
            try
            {
                var property = deviceInstanceType.GetProperty(
                    nameof(DeviceInstance.DeviceDescriptor), BindingFlags.Public | BindingFlags.Instance);
                var setter = property?.GetSetMethod();
                return setter != null
                    && property.PropertyType == typeof(DeviceDescriptor)
                    && setter.IsVirtual && !setter.IsFinal;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// <paramref name="devices"/> followed by a catalog entry for each hub +
        /// module device, and those devices hidden from the manual list. On any
        /// <paramref name="problem"/> the devices come back unchanged.
        /// </summary>
        internal static IReadOnlyList<DeviceDescriptor> AddTo(
            IReadOnlyList<KeyValuePair<DeviceConfig, DeviceDescriptor>> devices,
            string logosDirectory, bool swapSupported, out string problem)
        {
            var plain = devices.Select(d => d.Value).ToList();
            if (!swapSupported)
            {
                problem = "this SimHub version doesn't let a device replace its descriptor";
                return plain;
            }

            try
            {
                var withCatalog = Build(devices, plain, logosDirectory, out problem);
                return withCatalog ?? plain;
            }
            catch (Exception ex)
            {
                problem = ex.GetType().Name + ": " + ex.Message;
                return plain;
            }
        }

        // On its own so a SimHub missing a member this uses fails inside
        // AddTo's catch, before anything has been changed.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static List<DeviceDescriptor> Build(
            IReadOnlyList<KeyValuePair<DeviceConfig, DeviceDescriptor>> devices,
            List<DeviceDescriptor> plain, string logosDirectory, out string problem)
        {
            // A list that is already broken is not this class's to fix.
            problem = FindProblem(plain);
            if (problem != null)
                return null;

            var withCatalog = new List<DeviceDescriptor>(plain);
            var entries = new List<ModuleCatalogDescriptor>();
            // Ordinal, the way SimHub compares groups: it accepts one primary per group.
            var groups = new HashSet<string>(StringComparer.Ordinal);

            // SimHub offers a group's hubs in the order they are listed, and the
            // first is its card. Hubs verified on hardware go first.
            foreach (var device in devices
                .Where(d => d.Key.ModuleCode != null)
                .OrderByDescending(d => d.Key.Profile?.Verified ?? true))
            {
                var entry = new ModuleCatalogDescriptor(
                    logosDirectory, device.Key, device.Value,
                    primary: groups.Add(ModuleCatalogDescriptor.GroupFor(device.Key.ModuleCode)));
                withCatalog.Add(entry);
                entries.Add(entry);
            }

            problem = FindProblem(withCatalog);
            if (problem != null)
                return null;

            // SimHub's manual list only shows primary variants, grouped or not.
            foreach (var entry in entries)
                entry.Device.PrimaryVariant = false;
            return withCatalog;
        }

        /// <summary>
        /// What would make SimHub reject <paramref name="descriptors"/>, or null.
        /// SimHub loads no devices at all, of any brand, when two descriptors
        /// share an id, one has no name or allows no instances, or a variant
        /// group has two primaries. A group with no primary is legal but never
        /// listed. Ids and groups are compared exactly, as SimHub compares them.
        /// </summary>
        internal static string FindProblem(IReadOnlyCollection<DeviceDescriptor> descriptors)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var primaries = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var descriptor in descriptors)
            {
                string id = descriptor.DeviceTypeID;
                if (string.IsNullOrEmpty(id))
                    return "a device has no id";
                if (!ids.Add(id))
                    return "two devices share the id " + id;
                if (string.IsNullOrEmpty(descriptor.Name))
                    return id + " has no name";
                if (descriptor.MaximumInstances <= 0)
                    return id + " allows no instances";

                string group = descriptor.VariantGroup;
                if (group == null)
                    continue;
                primaries.TryGetValue(group, out int count);
                primaries[group] = count + (descriptor.PrimaryVariant ? 1 : 0);
            }

            foreach (var group in primaries)
            {
                if (group.Value != 1)
                    return "group " + group.Key + " has " + group.Value + " primary entries";
            }

            foreach (var entry in descriptors.OfType<ModuleCatalogDescriptor>())
            {
                if (!descriptors.Contains(entry.Device))
                    return entry.DeviceTypeID + " points at a device that isn't registered";
            }

            return null;
        }
    }
}
