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
        /// A file that something is still writing to is read as far as it
        /// has got: the folder can be offered with its trace still open
        /// (the record is then said to be incomplete), and that file must
        /// not be what keeps the zip from being made.
        ///
        /// The new zip is written beside its final name and swapped in when it
        /// is complete. An earlier zip of the same session is replaced only
        /// then, and is still there, untouched, if the new one could not be
        /// written or put in its place. A zip that could not be finished is
        /// not left behind.
        /// </summary>
        public static string Write(string sessionDirectory) => Write(sessionDirectory, PathFor(sessionDirectory), PutInPlace);

        /// <summary>As <see cref="Write(string)"/>, to the zip file <paramref name="zipPath"/>, such as one a person chose.</summary>
        public static string Write(string sessionDirectory, string zipPath) => Write(sessionDirectory, zipPath, PutInPlace);

        /// <summary>As <see cref="Write(string)"/>, with the step that puts the finished zip in its place given (tests).</summary>
        internal static string Write(string sessionDirectory, Action<string, string> putInPlace) =>
            Write(sessionDirectory, PathFor(sessionDirectory), putInPlace);

        private static string Write(string sessionDirectory, string zipPath, Action<string, string> putInPlace)
        {
            if (string.IsNullOrWhiteSpace(zipPath)) throw new ArgumentException("A zip file is required.", nameof(zipPath));
            string zip = Path.GetFullPath(zipPath);
            if (!Directory.Exists(sessionDirectory))
                throw new DirectoryNotFoundException("The session folder is no longer there: " + sessionDirectory);

            string partial = zip + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".partial";
            try
            {
                Pack(Path.GetFullPath(sessionDirectory).TrimEnd('\\', '/'), partial, zip);
                putInPlace(partial, zip);
            }
            catch
            {
                try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            return zip;
        }

        // The folder's files, under the folder's name. Each is opened so that
        // a program still writing to it, or about to rename or delete it,
        // is not in the way. A zip saved into the folder itself is not packed
        // into itself.
        private static void Pack(string directory, string zip, string finalZip)
        {
            string name = Path.GetFileName(directory);
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                {
                    if (string.Equals(file, zip, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(file, finalZip, StringComparison.OrdinalIgnoreCase)) continue;
                    string inFolder = file.Substring(directory.Length + 1).Replace('\\', '/');
                    var entry = archive.CreateEntry(name + "/" + inFolder, CompressionLevel.Optimal);
                    entry.LastWriteTime = File.GetLastWriteTime(file);
                    using (var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var to = entry.Open())
                        from.CopyTo(to);
                }
            }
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
