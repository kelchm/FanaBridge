using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FanaBridge.Core.Tracing;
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
            Assert.Empty(Directory.GetFiles(_root, "*.partial"));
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

        // The earlier zip is the tester's only copy until the new one is
        // whole and in its place. It was deleted first, so a zip that then
        // could not be moved into place left them with none.
        [Fact]
        public void An_earlier_zip_that_something_has_open_is_still_there_whatever_becomes_of_the_new_one()
        {
            string dir = SessionFolder();
            string zip = SessionArchive.Write(dir);
            File.WriteAllText(Path.Combine(dir, "answers.txt"), "later");

            // Open in something that lets the file be deleted under it, as a
            // preview pane or a sync client does.
            using (new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                try { SessionArchive.Write(dir); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            Assert.True(File.Exists(zip), "the tester was left with no zip at all");
            using (var archive = ZipFile.OpenRead(zip))
                Assert.Contains(archive.Entries, e => e.Name == "scenario.json");
            Assert.Empty(Directory.GetFiles(_root, "*.partial"));
        }

        [Fact]
        public void Nothing_touches_the_earlier_zip_before_the_new_one_is_finished_and_being_put_in_its_place()
        {
            string dir = SessionFolder();
            string zip = SessionArchive.Write(dir);
            byte[] before = File.ReadAllBytes(zip);
            File.WriteAllText(Path.Combine(dir, "answers.txt"), "later");

            bool earlierStillThere = false, newOneWhole = false;
            Assert.Throws<IOException>(() => SessionArchive.Write(dir, (finished, target) =>
            {
                earlierStillThere = File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(before);
                using (var archive = ZipFile.OpenRead(finished))
                    newOneWhole = archive.Entries.Any(e => e.Name == "answers.txt");
                throw new IOException("it could not be put in place");
            }));

            Assert.True(earlierStillThere, "the earlier zip was gone before the new one was in place");
            Assert.True(newOneWhole);
            Assert.Equal(before, File.ReadAllBytes(zip));
            Assert.Empty(Directory.GetFiles(_root, "*.partial"));
        }

        [Fact]
        public void An_earlier_zip_that_cannot_be_replaced_is_left_as_it_was()
        {
            string dir = SessionFolder();
            string zip = SessionArchive.Write(dir);
            byte[] before = File.ReadAllBytes(zip);
            File.WriteAllText(Path.Combine(dir, "answers.txt"), "later");

            using (new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read))   // held: it cannot be replaced
                Assert.ThrowsAny<Exception>(() => SessionArchive.Write(dir));

            Assert.Equal(before, File.ReadAllBytes(zip));
            Assert.Empty(Directory.GetFiles(_root, "*.partial"));
        }

        // A session's folder can be offered with its trace still open, as an
        // incomplete record, when the file would not close in time. The zip
        // has to be writable then: here the trace is a real one, with its
        // file held by its own writer.
        [Fact]
        public void A_folder_whose_trace_is_still_open_can_be_zipped_all_the_same()
        {
            string dir = Path.Combine(_root, "20261207-101500-probe");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "scenario.json"), "{}");
            var trace = HidTrace.Prepare(dir, "lab");
            try
            {
                Assert.True(trace.WaitUntilOpen(TimeSpan.FromSeconds(10)), trace.FaultReason);
                string file = Path.GetFileName(Assert.Single(Directory.GetFiles(dir, "*.jsonl")));
                // The writer has it, and lets nobody else write to it: opened
                // the way a zip of a whole folder opens its files, it is refused.
                Assert.Throws<IOException>(() => new FileStream(trace.Path!, FileMode.Open, FileAccess.Read, FileShare.Read).Dispose());

                string zip = SessionArchive.Write(dir);

                using (var archive = ZipFile.OpenRead(zip))
                    Assert.Equal(
                        new[] { "20261207-101500-probe/" + file, "20261207-101500-probe/scenario.json" }.OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                        archive.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal).ToArray());
                Assert.Empty(Directory.GetFiles(_root, "*.partial"));
            }
            finally
            {
                trace.Close(TimeSpan.FromSeconds(10));
            }

            // Zipped again once the trace is closed, it holds the whole file.
            string again = SessionArchive.Write(dir);
            using (var archive = ZipFile.OpenRead(again))
            using (var reader = new StreamReader(archive.Entries.Single(e => e.Name.EndsWith(".jsonl", StringComparison.Ordinal)).Open()))
                Assert.Contains("\"footer\"", reader.ReadToEnd());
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
