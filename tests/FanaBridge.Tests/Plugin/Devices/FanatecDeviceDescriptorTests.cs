using System;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FanaBridge.Devices;
using Xunit;

namespace FanaBridge.Tests.Plugin.Devices
{
    /// <summary>
    /// Hub + module devices must not share a ParentDeviceTypeID (SimHub caps
    /// instances across devices that do, issue #133), so the descriptor
    /// supplies the shared module logo itself.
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
        public void Registration_SetsNoParentDeviceTypeId()
        {
            var descriptors = new FanatecDevicesRegistry().GetDevices(() => null).ToList();

            Assert.Contains(descriptors, d => d.DeviceTypeID == "Fanatec_PHUB_PBME");
            Assert.All(descriptors, d => Assert.Null(d.ParentDeviceTypeID));
            // The logo the parent id used to provide now comes from the descriptor.
            Assert.All(descriptors, d => Assert.IsType<FanatecDeviceDescriptor>(d));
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
    }
}
