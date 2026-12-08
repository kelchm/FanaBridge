using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Rig;
using FanaBridge.Lab.Scenarios;
using FanaBridge.Tests.Lab.Hosting;
using Xunit;

namespace FanaBridge.Tests.Lab.Engine
{
    /// <summary>
    /// What a session does the same way in every host: it makes the folder,
    /// saves the scenario into it, hands the host what identifies the session,
    /// and closes the rig to work before the host closes its side.
    /// </summary>
    public class LabSessionTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private const string Json =
            "{\"id\":\"my scenario\",\"title\":\"T\",\"mode\":\"standalone\",\"steps\":[\r\n" +
            "  {\"type\":\"software\",\"id\":\"usb\",\"action\":\"usbRestart\"},\r\n" +
            "  {\"type\":\"instruct\",\"id\":\"end\",\"text\":\"Done\"}\r\n]}";

        [Fact]
        public void A_scenario_from_text_is_saved_into_the_session_folder()
        {
            var host = new FakeLabHost(_root, "usbRestart");
            using (var session = LabSession.Start(Scenario.Parse(Json), host, "pr 147", _ => { }))
            {
                Assert.Equal(_root, Path.GetDirectoryName(session.Directory));
                Assert.EndsWith("-my-scenario-pr-147", session.Directory);
                Assert.Equal(Json, File.ReadAllText(Path.Combine(session.Directory, "scenario.json")));
            }
        }

        // Folders are named to the second. Two sessions in one second, or a
        // folder or zip left under that name, must not end up sharing one:
        // each would be sent with the other's files in it.
        [Fact]
        public void Two_sessions_started_in_the_same_second_get_folders_of_their_own()
        {
            var host = new FakeLabHost(_root, "usbRestart");
            var at = new DateTime(2026, 12, 7, 10, 15, 0);

            using (var first = LabSession.Start(Scenario.Parse(Json), host, "a", _ => { }, () => at))
            using (var second = LabSession.Start(Scenario.Parse(Json), host, "a", _ => { }, () => at))
            using (var third = LabSession.Start(Scenario.Parse(Json), host, "a", _ => { }, () => at))
            {
                Assert.Equal(Path.Combine(_root, "20261207-101500-my-scenario-a"), first.Directory);
                Assert.Equal(Path.Combine(_root, "20261207-101500-my-scenario-a-2"), second.Directory);
                Assert.Equal(Path.Combine(_root, "20261207-101500-my-scenario-a-3"), third.Directory);
                Assert.All(new[] { first, second, third }, s => Assert.Single(Directory.GetFiles(s.Directory)));
            }
        }

        // Looking for a free name and making the folder are two steps, and
        // another program can take the name between them. Making a folder
        // succeeds whether or not it was already there, so the name has to
        // be claimed in one step that fails when it is taken.
        [Fact]
        public void A_name_taken_between_the_look_and_the_claim_is_not_shared()
        {
            string? taken = null;

            string mine = LabSession.NewDirectory(_root, "20260102-030405-s", candidate =>
            {
                if (taken != null) return;
                taken = candidate;
                Directory.CreateDirectory(candidate);
                File.WriteAllText(Path.Combine(candidate, "theirs.txt"), "someone else's session");
            });

            Assert.Equal(Path.Combine(_root, "20260102-030405-s"), taken);
            Assert.Equal(Path.Combine(_root, "20260102-030405-s-2"), mine);
            Assert.Empty(Directory.GetFileSystemEntries(mine));
            Assert.Equal(new[] { "theirs.txt" }, Directory.GetFiles(taken!).Select(Path.GetFileName).ToArray());
            // Nothing is left behind from the claim.
            Assert.Equal(2, Directory.GetDirectories(_root).Length);
        }

        [Fact]
        public void Sessions_started_at_the_same_moment_each_get_a_folder_of_their_own()
        {
            const int starters = 16;
            var folders = new string[starters];
            using (var together = new Barrier(starters))
            {
                var threads = Enumerable.Range(0, starters).Select(i => new Thread(() =>
                {
                    together.SignalAndWait();
                    folders[i] = LabSession.NewDirectory(_root, "20260102-030405-s");
                })).ToList();
                threads.ForEach(t => t.Start());
                threads.ForEach(t => t.Join());
            }

            Assert.Equal(starters, folders.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(folders, f => Assert.True(Directory.Exists(f)));
            Assert.Equal(starters, Directory.GetDirectories(_root).Length);
        }

        [Fact]
        public void A_name_whose_zip_is_already_there_is_not_used_again()
        {
            var host = new FakeLabHost(_root, "usbRestart");
            var at = new DateTime(2026, 12, 7, 10, 15, 0);
            Directory.CreateDirectory(_root);
            // The folder was deleted; its zip was kept.
            File.WriteAllText(Path.Combine(_root, "20261207-101500-my-scenario-a.zip"), "an earlier session");

            using (var session = LabSession.Start(Scenario.Parse(Json), host, "a", _ => { }, () => at))
                Assert.Equal(Path.Combine(_root, "20261207-101500-my-scenario-a-2"), session.Directory);
        }

        [Fact]
        public void A_scenario_from_a_file_is_copied_as_it_is_on_disk()
        {
            Directory.CreateDirectory(_root);
            string source = Path.Combine(_root, "source.json");
            // A byte order mark and a trailing blank line: the copy keeps both.
            var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes(Json + "\r\n")).ToArray();
            File.WriteAllBytes(source, bytes);

            var host = new FakeLabHost(_root, "usbRestart");
            using (var session = LabSession.Start(Scenario.Load(source), host, "", _ => { }))
            {
                Assert.EndsWith("-my-scenario-unlabelled", session.Directory);
                Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(session.Directory, "scenario.json")));
            }
        }

        [Fact]
        public void A_host_that_asks_for_no_label_names_the_folder_by_time_and_scenario()
        {
            var host = new FakeLabHost(_root, "usbRestart") { Wording = new LabWording { LabelPrompt = null } };
            using (var session = LabSession.Start(Scenario.Parse(Json), host, "", _ => { }))
            {
                Assert.EndsWith("-my-scenario", session.Directory);
                // No label in the trace header either, so a reader falls back to the folder's name.
                Assert.Null(host.Opened!.Header.Single(h => h.Key == "label").Value);
            }
        }

        [Fact]
        public void The_host_is_handed_the_folder_and_what_identifies_the_session()
        {
            var host = new FakeLabHost(_root, "usbRestart");
            using (var session = LabSession.Start(Scenario.Parse(Json), host, "main", _ => { }))
            {
                var opened = host.Opened!;
                Assert.Equal(session.Directory, opened.Directory);
                Assert.True(Directory.Exists(opened.Directory), "the folder must exist before the host starts its trace in it");
                Assert.Equal("main", opened.Label);
                Assert.Equal(new[] { "scenario", "scenarioTitle", "scenarioHash", "mode", "label" }, opened.Header.Select(h => h.Key).ToArray());
                var header = opened.Header.ToDictionary(h => h.Key, h => h.Value);
                Assert.Equal("my scenario", header["scenario"]);
                Assert.Equal("Standalone", header["mode"]);
                Assert.Equal("main", header["label"]);
            }
        }

        [Fact]
        public void The_scenario_hash_is_the_same_from_text_as_from_a_file_and_ignores_line_endings()
        {
            Directory.CreateDirectory(_root);
            string source = Path.Combine(_root, "source.json");
            File.WriteAllText(source, Json.Replace("\r\n", "\n"));

            var fromText = new FakeLabHost(_root, "usbRestart");
            LabSession.Start(Scenario.Parse(Json), fromText, "a", _ => { }).Dispose();
            var fromFile = new FakeLabHost(_root, "usbRestart");
            LabSession.Start(Scenario.Load(source), fromFile, "b", _ => { }).Dispose();

            string? Hash(FakeLabHost h) => (string?)h.Opened!.Header.Single(x => x.Key == "scenarioHash").Value;
            Assert.Equal(16, Hash(fromText)!.Length);
            Assert.Equal(Hash(fromFile), Hash(fromText));
        }

        [Fact]
        public void A_scenario_the_host_cannot_run_is_refused_before_anything_is_opened()
        {
            var host = new FakeLabHost(_root /* no software actions */);
            var ex = Assert.Throws<InvalidOperationException>(() => LabSession.Start(Scenario.Parse(Json), host, "", _ => { }));
            Assert.Contains("usbRestart", ex.Message);
            Assert.Null(host.Opened);
            Assert.False(Directory.Exists(_root), "no session folder for a session that never started");
        }

        [Fact]
        public async Task Software_steps_go_to_the_host_and_step_events_to_its_log()
        {
            var host = new FakeLabHost(_root, "usbRestart");
            using (var session = LabSession.Start(Scenario.Parse(Json), host, "", _ => { }))
            {
                await session.Runner.StartAsync();
                Assert.Equal(new[] { "usbRestart" }, host.Actions);
                Assert.Equal(RunnerState.AwaitingHuman, session.Runner.State);
                Assert.Contains("session.start", host.Events);
                Assert.Contains("step.start", host.Events);
            }
        }

        [Fact]
        public void A_scenario_in_a_mode_the_host_does_not_offer_is_refused_before_anything_is_opened()
        {
            var host = new FakeLabHost(_root, new[] { ScenarioMode.Standalone }, "usbRestart");
            var manual = Scenario.Parse("{\"id\":\"m\",\"title\":\"T\",\"mode\":\"simHub\",\"steps\":[{\"type\":\"instruct\",\"text\":\"Look\"}]}");

            var ex = Assert.Throws<InvalidOperationException>(() => LabSession.Start(manual, host, "", _ => { }));
            Assert.Contains("SimHub mode", ex.Message);
            Assert.Null(host.Opened);
        }

        [Fact]
        public void Ending_a_session_closes_the_rig_to_work_before_the_host_closes_its_side()
        {
            var rig = new LabRig(_ => { });
            var host = new FakeLabHost(_root, "usbRestart") { Rig = rig };
            var queued = rig.BlankAsync("all", default);
            var session = LabSession.Start(Scenario.Parse(Json), host, "", _ => { });
            host.ProblemOnDispose = new LabNotice("Still disabled", "Run this by hand.");

            // What the host finds when it comes to close its side. A step
            // queued then is refused only if the rig was closed first, so this
            // fails if the session closes the host before the rig.
            bool? queuedWasSettled = null, newWorkWasRefused = null;
            host.OnDispose = () =>
            {
                queuedWasSettled = queued.IsCanceled;
                newWorkWasRefused = rig.BlankAsync("all", default).IsCanceled;
            };

            Assert.False(queued.IsCanceled);
            session.Dispose();

            Assert.True(queuedWasSettled, "the host closed its side with a step still waiting on the rig");
            Assert.True(newWorkWasRefused, "the host closed its side while the rig still took work");
            Assert.Equal("dispose", host.Events.Last());
            Assert.Equal("Still disabled", session.Problem!.Title);
        }

        [Fact]
        public void A_host_that_fails_to_close_still_leaves_no_step_waiting()
        {
            var rig = new LabRig(_ => { });
            var host = new FakeLabHost(_root, "usbRestart") { Rig = rig, OnDispose = () => throw new InvalidOperationException("the trace would not close") };
            var queued = rig.BlankAsync("all", default);
            var session = LabSession.Start(Scenario.Parse(Json), host, "", _ => { });

            Assert.Throws<InvalidOperationException>(() => session.Dispose());
            Assert.True(queued.IsCanceled);
        }
    }
}
