using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media.Imaging;
using SimHub.Plugins.Devices;

namespace FanaBridge.Devices
{
    /// <summary>
    /// A device descriptor whose logo is the first of <c>logoFileNames</c> that
    /// loads from <c>logosDirectory</c>, else SimHub's default. Supplies the logo
    /// itself rather than through ParentDeviceTypeID, which SimHub also uses to
    /// group devices under one instance limit.
    /// </summary>
    internal class FanatecDeviceDescriptor : DeviceDescriptor
    {
        private readonly string _logosDirectory;
        private readonly IReadOnlyList<string> _logoFileNames;

        public FanatecDeviceDescriptor(string logosDirectory, IEnumerable<string> logoFileNames)
        {
            _logosDirectory = logosDirectory;
            _logoFileNames = logoFileNames.ToList();
        }

        public override BitmapImage Icon => FirstLogo(_logoFileNames) ?? base.Icon;

        /// <summary>The first of <paramref name="fileNames"/> that loads, or null.</summary>
        protected BitmapImage FirstLogo(IEnumerable<string> fileNames) =>
            fileNames
                .Select(name => LoadLogo(_logosDirectory, name))
                .FirstOrDefault(logo => logo != null);

        /// <summary>
        /// Decodes the whole file up front so it isn't left open: the updater
        /// replaces logo files while SimHub runs. Null if the file is missing or
        /// unreadable, or the name isn't a usable path (names come from profile codes).
        /// </summary>
        internal static BitmapImage LoadLogo(string directory, string fileName)
        {
            try
            {
                string path = Path.Combine(directory, fileName);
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
