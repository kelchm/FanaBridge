using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FanaBridge.Lab.Engine;
using Xunit;

namespace FanaBridge.Tests.Lab.Engine
{
    /// <summary>
    /// The zip of a session folder is what a tester attaches to an issue: one
    /// file next to the folder, holding the folder's files and no path above it.
    /// </summary>
    public class SessionArchiveTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }

        private string SessionFolder()
        {
            string dir = Path.Combine(_root, "20261207-101500-probe");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "scenario.json"), "{}");
            File.WriteAllText(Path.Combine(dir, "fanabridge-lab-1.jsonl"), "{\"kind\":\"header\"}\n");
            return dir;
        }

        [Fact]
        public void The_zip_is_written_next_to_the_folder_and_holds_its_files_under_its_name()
        {
            string dir = SessionFolder();

            string zip = SessionArchive.Write(dir);

            Assert.Equal(Path.Combine(_root, "20261207-101500-probe.zip"), zip);
            using (var archive = ZipFile.OpenRead(zip))
            {
                Assert.Equal(
                    new[] { "20261207-101500-probe/fanabridge-lab-1.jsonl", "20261207-101500-probe/scenario.json" },
                    archive.Entries.Select(e => e.FullName.Replace('\\', '/')).OrderBy(n => n, StringComparer.Ordinal).ToArray());
                using (var reader = new StreamReader(archive.Entries.Single(e => e.Name == "scenario.json").Open()))
                    Assert.Equal("{}", reader.ReadToEnd());
            }
            Assert.False(File.Exists(zip + ".partial"));
        }

        [Fact]
        public void Writing_it_again_replaces_the_earlier_zip()
        {
            string dir = SessionFolder();
            SessionArchive.Write(dir);
            File.WriteAllText(Path.Combine(dir, "answers.txt"), "later");

            string zip = SessionArchive.Write(dir);

            using (var archive = ZipFile.OpenRead(zip))
                Assert.Contains(archive.Entries, e => e.Name == "answers.txt");
        }

        [Fact]
        public void A_folder_that_has_gone_says_so_and_leaves_no_zip()
        {
            string dir = Path.Combine(_root, "never-made");

            Assert.Throws<DirectoryNotFoundException>(() => SessionArchive.Write(dir));
            Assert.False(File.Exists(dir + ".zip"));
        }
    }
}
