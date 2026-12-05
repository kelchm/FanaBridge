using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Devices.Profiles;
using SimHub.Plugins.Devices;
using SimHub.Plugins.Devices.UI;
using SimHub.Plugins.UI;

namespace FanaBridge.Devices
{
    /// <summary>
    /// An entry in SimHub's manual Add-device list for one button module on one
    /// hub. A module's entries form a SimHub variant group, so the list shows
    /// one card per module and SimHub then asks which hub.
    ///
    /// It is a list entry only, never a device's descriptor: a device built from
    /// it takes <see cref="Device"/> in its place (see
    /// <see cref="HubModuleDeviceInstance"/>), so it is the same device, saved
    /// under the same id, however it was added.
    /// </summary>
    internal sealed class ModuleCatalogDescriptor : FanatecDeviceDescriptor
    {
        /// <summary>
        /// Starts every catalog id and group. Device ids start "Fanatec_", so
        /// no profile code can make the two collide.
        /// </summary>
        internal const string IdPrefix = "FanatecCatalog_";

        private readonly IReadOnlyList<string> _hubLogoFileNames;

        public ModuleCatalogDescriptor(
            string logosDirectory, DeviceConfig config, DeviceDescriptor device, bool primary)
            : base(logosDirectory, config.ModuleLogoFileNames)
        {
            _hubLogoFileNames = config.HubLogoFileNames.ToList();
            Device = device;

            DeviceTypeID = IdPrefix + config.WheelCode + "_" + config.ModuleCode;
            // SimHub counts an entry and its parent toward one instance limit,
            // which is how it refuses a second device for a hub + module that
            // is already added.
            ParentDeviceTypeID = device.DeviceTypeID;
            VariantGroup = GroupFor(config.ModuleCode);
            PrimaryVariant = primary;

            Brand = device.Brand;
            Name = "Fanatec " + (FanatecIdentity.FriendlyModule(config.ModuleCode) ?? config.ModuleCode);
            VariantDescription = "on " + (FanatecIdentity.FriendlyAttachment(config.WheelCode) ?? config.WheelCode);
            Factory = device.Factory;
            MaximumInstances = device.MaximumInstances;
        }

        /// <summary>The variant group shared by a module's entries, one per hub.</summary>
        internal static string GroupFor(string moduleCode) => IdPrefix + moduleCode;

        /// <summary>The hub + module device this entry adds.</summary>
        internal DeviceDescriptor Device { get; }

        /// <summary>Test seam for <see cref="VariantChooserIsOpen"/>.</summary>
        internal Func<bool> ChooserIsOpen = VariantChooserIsOpen;

        /// <summary>
        /// The module on the list's card, the hub on the chooser's tile. A
        /// group's primary entry is both, and SimHub asks it for one picture, so
        /// it answers by whether the chooser is open. A hub without a logo shows
        /// the module.
        /// </summary>
        public override BitmapImage Icon =>
            (!PrimaryVariant || ChooserIsOpen() ? FirstLogo(_hubLogoFileNames) : null) ?? base.Icon;

        /// <summary>The device descriptor behind a catalog entry; any other descriptor as it is.</summary>
        internal static DeviceDescriptor Unwrap(DeviceDescriptor descriptor) =>
            descriptor is ModuleCatalogDescriptor entry ? entry.Device : descriptor;

        /// <summary>False whenever it can't tell, which only costs one tile its hub picture.</summary>
        private static bool VariantChooserIsOpen()
        {
            var app = Application.Current;
            if (app == null || !app.Dispatcher.CheckAccess())
                return false;

            try { return FindVariantChooser(); }
            catch (Exception) { return false; }
        }

        // On its own so a SimHub without these types fails here, inside the
        // caller's catch, and not while Icon itself is being compiled.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool FindVariantChooser() =>
            SHDialogContentBase.FindDialogWindow<DeviceVariantPicker>() != null;
    }
}
