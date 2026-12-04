using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media.Imaging;
using SimHub.Plugins.Devices;

namespace FanaBridge.Devices
{
    /// <summary>
    /// A device descriptor whose logo is the first existing file in
    /// <c>logoPaths</c>, else SimHub's default. Supplies the logo itself rather
    /// than through ParentDeviceTypeID, which SimHub also uses to group devices
    /// under one instance limit.
    /// </summary>
    internal sealed class FanatecDeviceDescriptor : DeviceDescriptor
    {
        private readonly IReadOnlyList<string> _logoPaths;

        public FanatecDeviceDescriptor(IEnumerable<string> logoPaths)
        {
            _logoPaths = logoPaths.ToList();
        }

        public override BitmapImage Icon => LoadLogo(FindLogo(_logoPaths)) ?? base.Icon;

        internal static string FindLogo(IEnumerable<string> paths) => paths.FirstOrDefault(File.Exists);

        /// <summary>
        /// Decodes the whole file up front so it isn't left open: the updater
        /// replaces logo files while SimHub runs. Null if missing or unreadable.
        /// </summary>
        internal static BitmapImage LoadLogo(string path)
        {
            if (path == null)
                return null;

            try
            {
                var image = new BitmapImage();
                using (var stream = new MemoryStream(File.ReadAllBytes(path)))
                {
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.StreamSource = stream;
                    image.EndInit();
                }
                image.Freeze();
                return image;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
