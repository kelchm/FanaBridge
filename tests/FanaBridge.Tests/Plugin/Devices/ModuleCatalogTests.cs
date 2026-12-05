using System;
using System.Collections.Generic;
using System.Linq;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Devices;
using SimHub.Plugins.Devices;
using Xunit;

namespace FanaBridge.Tests.Plugin.Devices
{
    /// <summary>
    /// SimHub's manual Add-device list shows one card per button module, with
    /// the hub chosen afterwards, while every hub + module stays a device of
    /// its own. A list SimHub would reject costs the user every device of every
    /// brand, so anything doubtful has to fall back to listing each device plainly.
    /// </summary>
    public class ModuleCatalogTests
    {
        private static DeviceConfig Config(string wheel, string? module = null, bool verified = true) =>
            new DeviceConfig
            {
                Profile = new WheelProfile
                {
                    Id = "test",
                    Match = new ProfileMatch { WheelType = wheel, ModuleType = module },
                    VerifiedRaw = verified ? (bool?)null : false,
                },
            };

        /// <summary>Devices as the registry builds them, in the order given.</summary>
        private static List<KeyValuePair<DeviceConfig, DeviceDescriptor>> Devices(
            params (string Wheel, string? Module)[] attachments)
        {
            var devices = new List<KeyValuePair<DeviceConfig, DeviceDescriptor>>();
            foreach (var (wheel, module) in attachments)
            {
                // A hub code ending in '?' is one nobody has verified on hardware.
                var config = Config(wheel.TrimEnd('?'), module, verified: !wheel.EndsWith("?"));
                devices.Add(new KeyValuePair<DeviceConfig, DeviceDescriptor>(
                    config,
                    new FanatecDeviceDescriptor("", config.LogoFileNames)
                    {
                        Name = config.DeviceTypeId + " name",
                        Brand = "Fanatec",
                        DeviceTypeID = config.DeviceTypeId,
                        ParentDeviceTypeID = module == null ? null : config.DeviceTypeId,
                        Factory = () => null,
                        MaximumInstances = 1,
                    }));
            }
            return devices;
        }

        private static IReadOnlyList<DeviceDescriptor> Listed(
            List<KeyValuePair<DeviceConfig, DeviceDescriptor>> devices) =>
            ModuleCatalog.AddTo(devices, "", swapSupported: true, out _);

        [Fact]
        public void TheDevices_AreFollowedByACatalogEntryForEachHubModule()
        {
            var listed = Listed(Devices(
                ("PSWBMW", null), ("PHUB", "PBME"), ("PHUB", "PBMR"), ("CSUHV2", "PBME")));

            Assert.Equal(
                new[]
                {
                    "Fanatec_PSWBMW", "Fanatec_PHUB_PBME", "Fanatec_PHUB_PBMR", "Fanatec_CSUHV2_PBME",
                    "FanatecCatalog_PHUB_PBME", "FanatecCatalog_PHUB_PBMR", "FanatecCatalog_CSUHV2_PBME",
                },
                listed.Select(d => d.DeviceTypeID));
        }

        // SimHub offers a module's hubs in the order they are listed, and the
        // first is the module's card.
        [Fact]
        public void HubsVerifiedOnHardware_ComeFirstInTheirModulesGroup()
        {
            var entries = Listed(Devices(
                    ("CSSWUHX?", "PBME"), ("CSUHV2?", "PBME"), ("CSUHV2?", "PBMR"), ("PHUB", "PBME")))
                .OfType<ModuleCatalogDescriptor>()
                .ToList();

            Assert.Equal(
                new[]
                {
                    "FanatecCatalog_PHUB_PBME", "FanatecCatalog_CSSWUHX_PBME",
                    "FanatecCatalog_CSUHV2_PBME", "FanatecCatalog_CSUHV2_PBMR",
                },
                entries.Select(e => e.DeviceTypeID));
            Assert.Equal(
                new[] { "FanatecCatalog_PHUB_PBME", "FanatecCatalog_CSUHV2_PBMR" },
                entries.Where(e => e.PrimaryVariant).Select(e => e.DeviceTypeID));
        }

        [Fact]
        public void AModulesEntries_FormOneGroup_WithTheFirstHubAsItsCard()
        {
            var entries = Listed(Devices(("PHUB", "PBME"), ("PHUB", "PBMR"), ("CSUHV2", "PBME")))
                .OfType<ModuleCatalogDescriptor>()
                .ToDictionary(e => e.DeviceTypeID);

            var podium = entries["FanatecCatalog_PHUB_PBME"];
            var universal = entries["FanatecCatalog_CSUHV2_PBME"];
            var rally = entries["FanatecCatalog_PHUB_PBMR"];

            Assert.Equal("FanatecCatalog_PBME", podium.VariantGroup);
            Assert.Equal(podium.VariantGroup, universal.VariantGroup);
            Assert.NotEqual(podium.VariantGroup, rally.VariantGroup);
            Assert.True(podium.PrimaryVariant);
            Assert.False(universal.PrimaryVariant);
            Assert.True(rally.PrimaryVariant);

            // The card names the module; the tile says which hub.
            Assert.Equal("Fanatec Button Module Endurance", podium.Name);
            Assert.Equal("on Podium Hub", podium.VariantDescription);
            Assert.Equal("on ClubSport Universal Hub V2", universal.VariantDescription);
        }

        [Fact]
        public void AnEntry_AddsItsDevice_AndSharesItsInstanceLimit()
        {
            var devices = Devices(("PHUB", "PBME"));
            var device = devices[0].Value;
            device.DetectionDescriptor = new USBRequest(0x0EB7, 1, true);
            device.CompatibilityTest = () => true;

            var entry = Assert.Single(Listed(devices).OfType<ModuleCatalogDescriptor>());

            Assert.Same(device, entry.Device);
            Assert.Same(device.Factory, entry.Factory);
            Assert.Equal(1, entry.MaximumInstances);
            // SimHub counts an entry and its parent as one device type.
            Assert.Equal("Fanatec_PHUB_PBME", entry.ParentDeviceTypeID);
            // Never offered as "found on your system": the device itself is.
            Assert.Empty(entry.DetectionDescriptors);
            Assert.Null(entry.CompatibilityTest);
        }

        [Fact]
        public void HubModuleDevices_LeaveTheManualList_WheelsStay()
        {
            var devices = Devices(("PSWBMW", null), ("PHUB", "PBME"));

            Listed(devices);

            Assert.True(devices[0].Value.PrimaryVariant);
            // SimHub's manual list shows primary variants only. No group: a
            // grouped device that is detected gets its group's primary added instead.
            Assert.False(devices[1].Value.PrimaryVariant);
            Assert.Null(devices[1].Value.VariantGroup);
        }

        public static IEnumerable<object[]> DeviceSets() => new[]
        {
            new object[] { new[] { "PSWBMW", "CSSWRS" } },
            new object[] { new[] { "PHUB+PBME" } },
            new object[] { new[] { "PHUB+PBME", "PHUB+PBMR", "CSUHV2+PBME", "CSUHV2+PBMR", "CSSWUHX+PBME" } },
            // Codes FanaBridge doesn't know come through as the user wrote them.
            new object[] { new[] { "PHUB+PBME", "MYHUB+PBME", "PHUB+NEWMODULE", "MY_HUB+MY_MODULE" } },
            // SimHub compares groups exactly, so these are two groups, each needing a primary.
            new object[] { new[] { "PHUB+PBME", "MYHUB+pbme", "OTHERHUB+pbme" } },
            new object[] { new[] { "A+B_C", "A_B+D" } },
        };

        [Theory]
        [MemberData(nameof(DeviceSets))]
        public void WhateverTheProfiles_TheListIsOneSimHubAccepts(string[] attachments)
        {
            var devices = Devices(attachments
                .Select(a => a.Split('+'))
                .Select(parts => (parts[0], parts.Length > 1 ? parts[1] : null))
                .ToArray());

            var listed = ModuleCatalog.AddTo(devices, "", swapSupported: true, out string problem);

            Assert.Null(problem);
            Assert.Null(ModuleCatalog.FindProblem(listed));

            var entries = listed.OfType<ModuleCatalogDescriptor>().ToList();
            var real = listed.Except(entries).ToList();
            Assert.Equal(devices.Count(d => d.Key.ModuleCode != null), entries.Count);

            Assert.All(entries.GroupBy(e => e.VariantGroup, StringComparer.Ordinal),
                group => Assert.Single(group, e => e.PrimaryVariant));
            Assert.All(entries, e => Assert.Contains(e.Device, real));
            Assert.All(entries, e => Assert.False(e.Device.PrimaryVariant));
            Assert.All(real, d => Assert.Null(d.VariantGroup));
            // Devices sharing a parent id would share one instance limit (issue #133).
            var parents = real.Select(d => d.ParentDeviceTypeID).Where(id => id != null).ToList();
            Assert.Equal(parents.Count, parents.Distinct(StringComparer.Ordinal).Count());
        }

        [Fact]
        public void SwapNotSupported_ListsEveryDeviceOnItsOwn()
        {
            var devices = Devices(("PSWBMW", null), ("PHUB", "PBME"));

            var listed = ModuleCatalog.AddTo(devices, "", swapSupported: false, out string problem);

            Assert.NotNull(problem);
            Assert.Equal(devices.Select(d => d.Value), listed);
            Assert.All(listed, d => Assert.True(d.PrimaryVariant));
        }

        [Fact]
        public void AListAlreadyBroken_IsReturnedAsItCame()
        {
            var devices = Devices(("PHUB", "PBME"), ("CSUHV2", "PBME"));
            devices[1].Value.Name = null;

            var listed = ModuleCatalog.AddTo(devices, "", swapSupported: true, out string problem);

            Assert.Equal("Fanatec_CSUHV2_PBME has no name", problem);
            Assert.Equal(devices.Select(d => d.Value), listed);
            Assert.All(listed, d => Assert.True(d.PrimaryVariant));
        }

        [Fact]
        public void AListTheEntriesWouldBreak_IsReturnedAsItCame()
        {
            var devices = Devices(("PHUB", "PBME"));
            devices.Add(new KeyValuePair<DeviceConfig, DeviceDescriptor>(
                Config("OTHER"), Plain("FanatecCatalog_PHUB_PBME")));

            var listed = ModuleCatalog.AddTo(devices, "", swapSupported: true, out string problem);

            Assert.Equal("two devices share the id FanatecCatalog_PHUB_PBME", problem);
            Assert.Equal(devices.Select(d => d.Value), listed);
            Assert.All(listed, d => Assert.True(d.PrimaryVariant));
        }

        [Fact]
        public void BuildingTheEntriesThrows_TheListIsReturnedAsItCame()
        {
            var devices = Devices(("PHUB", "PBME"));
            devices.Add(new KeyValuePair<DeviceConfig, DeviceDescriptor>(null!, Plain("broken")));

            var listed = ModuleCatalog.AddTo(devices, "", swapSupported: true, out string problem);

            Assert.StartsWith("NullReferenceException", problem);
            Assert.Equal(devices.Select(d => d.Value), listed);
            Assert.All(listed, d => Assert.True(d.PrimaryVariant));
        }

        // ── What SimHub rejects ──────────────────────────────────────────

        private static DeviceDescriptor Plain(string id, string? group = null, bool primary = true) =>
            new DeviceDescriptor
            {
                DeviceTypeID = id, Name = id, MaximumInstances = 1,
                VariantGroup = group, PrimaryVariant = primary,
            };

        [Fact]
        public void FindProblem_AcceptsAWellFormedList()
        {
            Assert.Null(ModuleCatalog.FindProblem(new[]
            {
                Plain("a"), Plain("A"), Plain("b", "g"), Plain("c", "g", primary: false),
                Plain("d", "G"),
            }));
        }

        [Fact]
        public void FindProblem_NamesWhatSimHubWouldReject()
        {
            string Problem(params DeviceDescriptor[] list) => ModuleCatalog.FindProblem(list);

            Assert.Equal("two devices share the id a", Problem(Plain("a"), Plain("a")));
            Assert.Equal("a device has no id", Problem(new DeviceDescriptor { Name = "x", MaximumInstances = 1 }));
            Assert.Equal("a has no name",
                Problem(new DeviceDescriptor { DeviceTypeID = "a", MaximumInstances = 1 }));
            Assert.Equal("a allows no instances",
                Problem(new DeviceDescriptor { DeviceTypeID = "a", Name = "a" }));
            Assert.Equal("group g has 2 primary entries", Problem(Plain("a", "g"), Plain("b", "g")));
            // Only a null group means no group.
            Assert.Equal("group  has 2 primary entries", Problem(Plain("a", ""), Plain("b", "")));
            // Legal for SimHub, but the group would have no card to pick it from.
            Assert.Equal("group g has 0 primary entries", Problem(Plain("a", "g", primary: false)));
        }

        [Fact]
        public void FindProblem_AnEntryWhoseDeviceIsNotListed()
        {
            var devices = Devices(("PHUB", "PBME"));
            var entry = Listed(devices).OfType<ModuleCatalogDescriptor>().Single();

            Assert.Equal(
                "FanatecCatalog_PHUB_PBME points at a device that isn't registered",
                ModuleCatalog.FindProblem(new DeviceDescriptor[] { entry }));
        }

        // ── Can a device still replace its descriptor? ───────────────────

        private class NoSuchProperty { }

        private class NotVirtual { public DeviceDescriptor? DeviceDescriptor { get; set; } }

        private class Overridable { public virtual DeviceDescriptor? DeviceDescriptor { get; set; } }

        private class Sealed : Overridable { public sealed override DeviceDescriptor? DeviceDescriptor { get; set; } }

        private class ReadOnly { public virtual DeviceDescriptor? DeviceDescriptor => null; }

        private class AnotherType { public virtual string? DeviceDescriptor { get; set; } }

        [Theory]
        [InlineData(typeof(DeviceInstance), true)]
        [InlineData(typeof(Overridable), true)]
        [InlineData(typeof(NoSuchProperty), false)]
        [InlineData(typeof(NotVirtual), false)]
        [InlineData(typeof(Sealed), false)]
        [InlineData(typeof(ReadOnly), false)]
        [InlineData(typeof(AnotherType), false)]
        public void CanOverrideDescriptor_OnlyAPublicVirtualSetterOfTheRightType(Type type, bool expected)
        {
            Assert.Equal(expected, ModuleCatalog.CanOverrideDescriptor(type));
        }
    }
}
