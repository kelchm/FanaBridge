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
        /// folder is stored.
        ///
        /// The new zip is written beside its final name and swapped in when it
        /// is complete. An earlier zip of the same session is replaced only
        /// then, and is still there, untouched, if the new one could not be
        /// written or put in its place. A zip that could not be finished is
        /// not left behind.
        /// </summary>
        public static string Write(string sessionDirectory) => Write(sessionDirectory, PutInPlace);

        /// <summary>As <see cref="Write(string)"/>, with the step that puts the finished zip in its place given (tests).</summary>
        internal static string Write(string sessionDirectory, Action<string, string> putInPlace)
        {
            string zip = PathFor(sessionDirectory);
            if (!Directory.Exists(sessionDirectory))
                throw new DirectoryNotFoundException("The session folder is no longer there: " + sessionDirectory);

            string partial = zip + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".partial";
            try
            {
                ZipFile.CreateFromDirectory(sessionDirectory, partial, CompressionLevel.Optimal, includeBaseDirectory: true);
                putInPlace(partial, zip);
            }
            catch
            {
                try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            return zip;
        }

        // The one step that touches an earlier zip: it is replaced by the
        // finished one in a single operation, or left as it was.
        private static void PutInPlace(string finished, string zip)
        {
            if (File.Exists(zip))
                File.Replace(finished, zip, null);
            else
                File.Move(finished, zip);
        }
    }
}
