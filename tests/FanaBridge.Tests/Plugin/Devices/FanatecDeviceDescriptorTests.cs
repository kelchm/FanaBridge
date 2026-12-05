using System;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Devices;
using FanaBridge.Tests.TestDoubles;
using SimHub.Plugins.Devices;
using Xunit;

namespace FanaBridge.Tests.Plugin.Devices
{
    /// <summary>
    /// No two devices may share a ParentDeviceTypeID (SimHub caps instances
    /// across devices that do, issue #133), so the descriptor supplies the
    /// shared module logo itself.
    /// </summary>
    public class FanatecDeviceDescriptorTests : IDisposable
    {
        private readonly string _dir = Path.Combine(
            Path.GetTempPath(), "fanabridge-logos-" + Guid.NewGuid().ToString("N"));

        public FanatecDeviceDescriptorTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        private string WritePng(string name, int size)
        {
            var bitmap = BitmapSource.Create(
                size, size, 96, 96, PixelFormats.Bgra32, null, new byte[size * size * 4], size * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            string path = Path.Combine(_dir, name);
            using (var file = File.Create(path))
                encoder.Save(file);
            return path;
        }

        [Fact]
        public void Registration_NoTwoDevicesShareAParentId()
        {
            var devices = new FanatecDevicesRegistry().GetDevices(() => null)
                .Where(d => !(d is ModuleCatalogDescriptor))
                .ToList();

            Assert.Contains(devices, d => d.DeviceTypeID == "Fanatec_PHUB_PBME");
            Assert.All(devices, d => Assert.True(
                d.ParentDeviceTypeID == null || d.ParentDeviceTypeID == d.DeviceTypeID,
                d.DeviceTypeID + " has parent " + d.ParentDeviceTypeID));
            // The logo a shared parent id used to provide comes from the descriptor.
            Assert.All(devices, d => Assert.IsType<FanatecDeviceDescriptor>(d));
        }

        [Fact]
        public void Registration_ListsHubModuleDevicesUnderTheirModule()
        {
            var listed = new FanatecDevicesRegistry().GetDevices(() => null).ToList();

            Assert.Null(ModuleCatalog.FindProblem(listed));
            foreach (string module in new[] { "PBME", "PBMR" })
            {
                var device = listed.Single(d => d.DeviceTypeID == "Fanatec_PHUB_" + module);
                var entry = Assert.IsType<ModuleCatalogDescriptor>(
                    listed.Single(d => d.DeviceTypeID == "FanatecCatalog_PHUB_" + module));

                Assert.False(device.PrimaryVariant);
                Assert.True(entry.PrimaryVariant);
                Assert.Same(device, entry.Device);
                Assert.IsType<HubModuleDeviceInstance>(device.Factory());
                // Both name the device as parent: SimHub then refuses a second
                // add of it whichever of the two it is attempted through.
                Assert.Equal(device.DeviceTypeID, device.ParentDeviceTypeID);
                Assert.Equal(device.DeviceTypeID, entry.ParentDeviceTypeID);
            }
            // Wheels are listed and built as before.
            var wheel = listed.Single(d => d.DeviceTypeID == "Fanatec_PSWBMW");
            Assert.Null(wheel.ParentDeviceTypeID);
            Assert.True(wheel.PrimaryVariant);
            Assert.IsType<FanatecWheelDeviceInstance>(wheel.Factory());
        }

        [Theory]
        [InlineData("CSUHV2")]
        [InlineData("CSLSWUH")]
        [InlineData("CSSWUH")]
        [InlineData("CSSWUHX")]
        public void Registration_ListsAHubWithADisplayOfItsOwn_LikeAWheel(string hub)
        {
            var device = new FanatecDevicesRegistry().GetDevices(() => null)
                .Single(d => d.DeviceTypeID == "Fanatec_" + hub);

            Assert.True(device.PrimaryVariant);
            Assert.Null(device.VariantGroup);
            Assert.Null(device.ParentDeviceTypeID);
            Assert.IsType<FanatecWheelDeviceInstance>(device.Factory());
        }

        [Theory]
        // Nothing to drive without a module.
        [InlineData("PHUB")]
        [InlineData("WHEELHUB")]
        public void Registration_AHubWithNothingOfItsOwn_HasNoDevice(string hub)
        {
            Assert.DoesNotContain(new FanatecDevicesRegistry().GetDevices(() => null),
                d => d.DeviceTypeID == "Fanatec_" + hub);
        }

        // What Settings offers to add, and what a device reports Connected for.
        [Theory]
        [InlineData("CSUHV2", null, "Fanatec_CSUHV2")]
        [InlineData("CSUHV2", "PBME", "Fanatec_CSUHV2_PBME")]
        // A module with no profile on this hub.
        [InlineData("CSSWUHX", "PBMR", null)]
        // A module FanaBridge can't name: not the hub alone.
        [InlineData("CSUHV2", "UNKNOWN03", null)]
        [InlineData("CSLSWUH", "UNKNOWN03", null)]
        public void AnAttachedHub_IsOfferedTheDeviceForExactlyWhatIsOnIt(
            string hub, string? module, string? expected)
        {
            Assert.Equal(expected,
                FanatecDevicesRegistry.FindConfigForAttachment(true, hub, module)?.DeviceTypeId);
        }

        [Fact]
        public void Registration_WithoutTheSwap_ListsEveryDeviceOnItsOwn()
        {
            var listed = new FanatecDevicesRegistry().GetDevices(() => null, swapSupported: false).ToList();

            Assert.Contains(listed, d => d.DeviceTypeID == "Fanatec_PHUB_PBME");
            Assert.All(listed, d => Assert.IsType<FanatecDeviceDescriptor>(d));
            Assert.All(listed, d => Assert.True(d.PrimaryVariant));
            // The class that overrides SimHub's property must not even be loaded.
            Assert.All(listed, d => Assert.IsType<FanatecWheelDeviceInstance>(d.Factory()));
        }

        [Fact]
        public void Registration_AUsersOwnHubModuleProfile_JoinsItsModulesGroup()
        {
            using (var profiles = new TempUserProfiles())
            {
                profiles.Write("test-catalog-user-pair.json", "MYHUB_PBME", "MYHUB", "PBME");
                profiles.Reload();

                var entries = new FanatecDevicesRegistry().GetDevices(() => null)
                    .OfType<ModuleCatalogDescriptor>()
                    .Where(e => e.VariantGroup == "FanatecCatalog_PBME")
                    .ToList();

                Assert.Contains(entries, e => e.DeviceTypeID == "FanatecCatalog_MYHUB_PBME");
                Assert.Equal("FanatecCatalog_PHUB_PBME", Assert.Single(entries, e => e.PrimaryVariant).DeviceTypeID);
            }
        }

        // The hub nobody has verified sorts first by code; the card and the
        // first choice should still be the one that has been run on hardware.
        [Fact]
        public void Registration_OffersTheVerifiedHubFirst()
        {
            var endurance = new FanatecDevicesRegistry().GetDevices(() => null)
                .OfType<ModuleCatalogDescriptor>()
                .Where(e => e.VariantGroup == "FanatecCatalog_PBME")
                .Select(e => e.DeviceTypeID);

            Assert.Equal(
                new[] { "FanatecCatalog_PHUB_PBME", "FanatecCatalog_CSSWUHX_PBME", "FanatecCatalog_CSUHV2_PBME" },
                endurance);
        }

        // SimHub loads no devices at all, of any brand, if one has no name, and
        // a blank one would cost every hub + module device its catalog entry.
        [Theory]
        [InlineData("", "Fanatec_NAMELESSWHEEL")]
        [InlineData(@"""shortName"": """", ""name"": "" "",", "Fanatec_NAMELESSWHEEL")]
        [InlineData(@"""shortName"": """", ""name"": ""Full name"",", "Full name")]
        public void Registration_AProfileWithoutAName_IsNamedByWhatItHas(string names, string expected)
        {
            using (var profiles = new TempUserProfiles())
            {
                profiles.WriteJson("test-nameless.json", @"{
                  ""schemaVersion"": 2, ""id"": ""NAMELESS"", " + names + @"
                  ""match"": { ""wheelType"": ""NAMELESSWHEEL"" }, ""display"": ""none"",
                  ""leds"": [ { ""channel"": ""revRgb"", ""hwIndex"": 0, ""role"": ""rev"", ""label"": ""Rev 1"" } ]
                }");
                profiles.Reload();

                var listed = new FanatecDevicesRegistry().GetDevices(() => null).ToList();

                Assert.Equal(expected, listed.Single(d => d.DeviceTypeID == "Fanatec_NAMELESSWHEEL").Name);
                Assert.Contains(listed, d => d is ModuleCatalogDescriptor);
            }
        }

        [Fact]
        public void LogosDirectory_AssemblyWithoutALocation_IsRelative()
        {
            Assert.Equal("DevicesLogos", FanatecDevicesRegistry.LogosDirectoryFor(""));
            Assert.Equal(
                Path.Combine(_dir, "DevicesLogos"),
                FanatecDevicesRegistry.LogosDirectoryFor(Path.Combine(_dir, "FanaBridge.dll")));
        }

        [Fact]
        public void Icon_PrefersTheDeviceLogo_ThenTheModuleLogo()
        {
            string device = WritePng("Fanatec_PHUB_PBME.png", 1);
            WritePng("Fanatec_Module_PBME.png", 2);
            var descriptor = new FanatecDeviceDescriptor(
                _dir, new[] { "Fanatec_PHUB_PBME.png", "Fanatec_Module_PBME.png" });

            Assert.Equal(1, descriptor.Icon.PixelWidth);

            File.Delete(device);
            Assert.Equal(2, descriptor.Icon.PixelWidth);
        }

        [Fact]
        public void Icon_UnreadableDeviceLogo_UsesTheModuleLogo()
        {
            File.WriteAllBytes(Path.Combine(_dir, "Fanatec_PHUB_PBME.png"), new byte[] { 1, 2, 3 });
            WritePng("Fanatec_Module_PBME.png", 2);
            var descriptor = new FanatecDeviceDescriptor(
                _dir, new[] { "Fanatec_PHUB_PBME.png", "Fanatec_Module_PBME.png" });

            Assert.Equal(2, descriptor.Icon.PixelWidth);
        }

        [Fact]
        public void LoadLogo_LeavesTheFileReplaceable()
        {
            string path = WritePng("Fanatec_Module_PBMR.png", 1);

            var image = FanatecDeviceDescriptor.LoadLogo(_dir, "Fanatec_Module_PBMR.png");

            Assert.NotNull(image);
            File.Delete(path);
            Assert.False(File.Exists(path));
        }

        [Theory]
        [InlineData("missing.png")]
        [InlineData("corrupt.png")]
        // A profile code can hold characters a path can't.
        [InlineData("Fanatec_A|B.png")]
        [InlineData(null)]
        public void LoadLogo_NothingUsable_ReturnsNull(string? fileName)
        {
            File.WriteAllBytes(Path.Combine(_dir, "corrupt.png"), new byte[] { 1, 2, 3 });

            Assert.Null(FanatecDeviceDescriptor.LoadLogo(_dir, fileName));
        }

        // ── Catalog entries: the module on the card, the hub on the tile ──

        /// <summary>With <paramref name="chooserOpen"/> null, the entry asks SimHub itself.</summary>
        private ModuleCatalogDescriptor CatalogEntry(bool primary, bool? chooserOpen)
        {
            var config = new DeviceConfig
            {
                Profile = new WheelProfile
                {
                    Id = "test",
                    Match = new ProfileMatch { WheelType = "PHUB", ModuleType = "PBME" },
                },
            };
            var device = new DeviceDescriptor { DeviceTypeID = config.DeviceTypeId, MaximumInstances = 1 };
            var entry = new ModuleCatalogDescriptor(_dir, config, device, primary);
            if (chooserOpen.HasValue)
                entry.ChooserIsOpen = () => chooserOpen.Value;
            return entry;
        }

        [Theory]
        // The primary entry is the list's card until the chooser opens, then a tile.
        [InlineData(true, false, 1)]
        [InlineData(true, true, 2)]
        // Any other entry is only ever a tile.
        [InlineData(false, false, 2)]
        [InlineData(false, true, 2)]
        public void CatalogIcon_ShowsTheModuleOnTheCard_TheHubOnATile(bool primary, bool chooserOpen, int expected)
        {
            WritePng("Fanatec_Module_PBME.png", 1);
            WritePng("Fanatec_PHUB.png", 2);
            // The device's own picture is for the device, never for the list.
            WritePng("Fanatec_PHUB_PBME.png", 3);

            Assert.Equal(expected, CatalogEntry(primary, chooserOpen).Icon.PixelWidth);
        }

        [Fact]
        public void CatalogIcon_HubWithoutALogo_ShowsTheModule()
        {
            WritePng("Fanatec_Module_PBME.png", 1);

            Assert.Equal(1, CatalogEntry(primary: false, chooserOpen: true).Icon.PixelWidth);
        }

        // No SimHub to ask (or a SimHub that no longer answers): the card.
        [Fact]
        public void CatalogIcon_WhenItCannotTellWhetherTheChooserIsOpen_IsTheCard()
        {
            WritePng("Fanatec_Module_PBME.png", 1);
            WritePng("Fanatec_PHUB.png", 2);

            Assert.Equal(1, CatalogEntry(primary: true, chooserOpen: null).Icon.PixelWidth);
        }

        // Every device gets its wheel's or hub's picture. A hub without one
        // would also show its module on its tile in SimHub's hub chooser, the
        // same picture as every other tile.
        [Fact]
        public void EveryBuiltInDevice_ShipsALogoForItsWheelOrHub_AndItsModule()
        {
            string logos = Path.Combine(RepoRoot(), "src", "FanaBridge", "Resources", "DeviceLogos");
            var needed = WheelProfileStore.GetAll()
                .Where(p => p.Source == ProfileSource.BuiltIn && !p.IsBare)
                .SelectMany(p => string.IsNullOrEmpty(p.Match.ModuleType)
                    ? new[] { "Fanatec_" + p.Match.WheelType + ".png" }
                    : new[]
                    {
                        "Fanatec_" + p.Match.WheelType + ".png",
                        "Fanatec_Module_" + p.Match.ModuleType + ".png",
                    })
                .Distinct()
                .ToList();

            Assert.NotEmpty(needed);
            var missing = needed
                // Discontinued, and Fanatec no longer publishes their pictures.
                .Where(file => file != "Fanatec_CSSWUH.png" && file != "Fanatec_CSSWUHX.png")
                .Where(file => !File.Exists(Path.Combine(logos, file)))
                .ToList();
            Assert.Empty(missing);
        }

        private static string RepoRoot()
        {
            for (string? dir = AppDomain.CurrentDomain.BaseDirectory; !string.IsNullOrEmpty(dir);
                dir = Path.GetDirectoryName(dir))
            {
                if (File.Exists(Path.Combine(dir, "FanaBridge.sln")))
                    return dir!;
            }
            throw new InvalidOperationException("Could not locate FanaBridge.sln.");
        }
    }
}
