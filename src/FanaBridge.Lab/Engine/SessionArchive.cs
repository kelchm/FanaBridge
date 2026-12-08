using System;
using System.IO;
using System.IO.Compression;

namespace FanaBridge.Lab.Engine
{
    /// <summary>
    /// Packs a session folder into one file a person can attach to an issue.
    /// </summary>
    public static class SessionArchive
    {
        /// <summary>Where <see cref="Write"/> puts the zip of a session folder: next to it, under the same name.</summary>
        public static string PathFor(string sessionDirectory)
        {
            if (string.IsNullOrWhiteSpace(sessionDirectory)) throw new ArgumentException("A session folder is required.", nameof(sessionDirectory));
            return Path.GetFullPath(sessionDirectory).TrimEnd('\\', '/') + ".zip";
        }

        /// <summary>
        /// Writes the zip and returns its path. It holds the folder's files
        /// under the folder's own name and nothing else: no path above the
        /// folder is stored. An earlier zip of the same session is replaced,
        /// and a zip that could not be finished is not left behind.
        /// </summary>
        public static string Write(string sessionDirectory)
        {
            string zip = PathFor(sessionDirectory);
            if (!Directory.Exists(sessionDirectory))
                throw new DirectoryNotFoundException("The session folder is no longer there: " + sessionDirectory);

            string partial = zip + ".partial";
            File.Delete(partial);
            try
            {
                ZipFile.CreateFromDirectory(sessionDirectory, partial, CompressionLevel.Optimal, includeBaseDirectory: true);
                File.Delete(zip);
                File.Move(partial, zip);
            }
            catch
            {
                try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            return zip;
        }
    }
}
