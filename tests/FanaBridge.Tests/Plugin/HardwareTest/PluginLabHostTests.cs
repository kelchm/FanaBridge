using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Tracing;
using FanaBridge.Core.Transport;
using FanaBridge.Devices;
using FanaBridge.HardwareTest;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Scenarios;
using FanaBridge.Tests.Core.Tracing;
using FanaBridge.Tests.Lab.Scenarios;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanaBridge.Tests.Plugin.HardwareTest
{
    /// <summary>
    /// The plugin as a host of the hardware lab's runner: what it offers, the
    /// order in which the base changes hands around a session, how a session
    /// ends when the plugin goes away or the base does, and what is left in
    /// the session folder. Everything runs against a fake transport; the
    /// runner's window is not involved.
    /// </summary>
    public class PluginLabHostTests : IDisposable
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private const string Gt3 = "CSLSWGT3";
        private const string GateOff = "col03 FF050200";
        private const string GateOn = "col03 FF050201";

        private readonly string _root = Path.Combine(Path.GetTempPath(), "fanabridge-hwtest-" + Guid.NewGuid().ToString("N"));

        public PluginLabHostTests()
        {
            HidTrace.ResetForTest();
        }

        public void Dispose()
        {
            HidTrace.ResetForTest();
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // Shows text on the 7-segment, switches ITM off with a raw report (so
        // the exit rules owe a gate-on), then waits for the person.
        private const string ShowThenWait =
            "{\"id\":\"probe\",\"title\":\"A probe\",\"mode\":\"standalone\",\"steps\":[" +
            "{\"type\":\"set\",\"id\":\"show\",\"output\":\"display\",\"text\":\"ABC\"}," +
            "{\"type\":\"set\",\"id\":\"gate\",\"output\":\"raw\",\"ch\":\"col03\",\"hex\":\"FF 05 02 00\",\"allowPersistent\":true}," +
            "{\"type\":\"observe\",\"id\":\"look\",\"text\":\"Look\",\"questions\":[{\"id\":\"q\",\"prompt\":\"The display\",\"answers\":[\"ABC\",\"Blank\"]}]}," +
            "{\"type\":\"instruct\",\"id\":\"end\",\"text\":\"Finish\"}]}";

        private const string WaitThenShow =
            "{\"id\":\"probe\",\"title\":\"A probe\",\"mode\":\"standalone\",\"steps\":[" +
            "{\"type\":\"instruct\",\"id\":\"first\",\"text\":\"Go\"}," +
            "{\"type\":\"set\",\"id\":\"show\",\"output\":\"display\",\"text\":\"ABC\"}," +
            "{\"type\":\"instruct\",\"id\":\"end\",\"text\":\"Finish\"}]}";

        // Switches ITM off, waits for the person, then shows text: a step
        // that can be held in flight after the gate-off.
        private const string GateOffThenShow =
            "{\"id\":\"probe\",\"title\":\"A probe\",\"mode\":\"standalone\",\"steps\":[" +
            "{\"type\":\"set\",\"id\":\"gate\",\"output\":\"raw\",\"ch\":\"col03\",\"hex\":\"FF 05 02 00\",\"allowPersistent\":true}," +
            "{\"type\":\"instruct\",\"id\":\"first\",\"text\":\"Go\"}," +
            "{\"type\":\"set\",\"id\":\"show\",\"output\":\"display\",\"text\":\"ABC\"}," +
            "{\"type\":\"instruct\",\"id\":\"end\",\"text\":\"Finish\"}]}";

        private PluginLabHost Host(Bench bench, string json)
        {
            var host = new PluginLabHost(bench.Plugin, _root, () => new[] { ScenarioEntry.FromText("probe.json", json) }, anyBase: false);
            bench.Plugin.UseHardwareTestHostForTest(host);
            return host;
        }

        private static LabSession Start(PluginLabHost host) =>
            LabSession.Start(host.Scenarios()[0].Scenario!, host, "", _ => { });

        private static PluginLabSession Hosted(LabSession session) => (PluginLabSession)session.Host;

        private static void Until(Func<bool> condition, string what) =>
            Assert.True(SpinWait.SpinUntil(condition, Wait), what);

        private static List<JObject> Trace(string directory)
        {
            string file = Assert.Single(Directory.GetFiles(directory, "*.jsonl"));
            return TraceSessionTests.Lines(File.ReadAllText(file));
        }

        // ── What the host offers ─────────────────────────────────────────

        [Fact]
        public void It_offers_the_mode_where_the_lab_drives_the_base_and_no_software_step()
        {
            var host = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root);

            Assert.Equal(new[] { ScenarioMode.Standalone }, host.Capabilities.Modes.ToArray());
            Assert.Empty(host.Capabilities.SoftwareActions);
        }

        [Fact]
        public void Every_bundled_scenario_parses_and_can_be_run_from_the_plugin()
        {
            var host = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root);

            var bundled = host.Scenarios();

            Assert.NotEmpty(bundled);
            foreach (var entry in bundled)
            {
                Assert.True(entry.Scenario != null, entry.Name + " did not parse: " + entry.Problem);
                Assert.Empty(host.Capabilities.Missing(entry.Scenario!));
            }
            // One for now: the Podium DD's own display. Adding another is a deliberate edit here.
            Assert.Equal(new[] { "probe-podium-dd-base-display.json" }, bundled.Select(e => e.Name).ToArray());
        }

        [Fact]
        public void A_bundled_scenario_is_the_developer_labs_own_file()
        {
            string scenarios = Path.Combine(ScenarioTests.RepoRoot(), "tools", "FanaBridge.HardwareLab", "Scenarios");
            foreach (var entry in BundledScenarios.Load())
            {
                string file = Path.Combine(scenarios, entry.Name);
                Assert.True(File.Exists(file), entry.Name + " is bundled but is not in " + scenarios);
                Assert.Equal(File.ReadAllText(file), entry.Scenario!.SourceText);
            }
        }

        [Fact]
        public void The_developer_scenarios_that_need_simhub_or_usb_steps_cannot_be_run_from_the_plugin()
        {
            var host = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root);
            string scenarios = Path.Combine(ScenarioTests.RepoRoot(), "tools", "FanaBridge.HardwareLab", "Scenarios");

            Assert.NotEmpty(host.Capabilities.Missing(Scenario.Load(Path.Combine(scenarios, "parity-simhub.json"))));
            Assert.NotEmpty(host.Capabilities.Missing(Scenario.Load(Path.Combine(scenarios, "facts-2-usb-and-power.json"))));
        }

        // ── Which wheel base a test is for ───────────────────────────────

        private const string ForPodium =
            "{\"id\":\"probe\",\"title\":\"A probe\",\"mode\":\"standalone\",\"wheelbases\":[\"PDD1\",\"PDD2\"],\"steps\":[" +
            "{\"type\":\"instruct\",\"id\":\"first\",\"text\":\"Go\"}]}";

        [Fact]
        public void A_test_for_other_wheel_bases_is_refused_with_the_reason_in_plain_words()
        {
            var bench = Bench.WithWheel(Gt3);   // a ClubSport DD+
            var host = Host(bench, ForPodium);
            var scenario = host.Scenarios()[0].Scenario!;

            string? why = host.WhyNotNow(scenario);

            Assert.Equal("This test is for a Podium DD1 or Podium DD2. The wheel base connected is a ClubSport DD+.", why);
            // Refused again at Start, whatever the list showed, and before anything is lent.
            var refused = Assert.Throws<InvalidOperationException>(() => Start(host));
            Assert.Equal(why, refused.Message);
            Assert.False(bench.Plugin.HardwareTestActive);
        }

        [Fact]
        public async Task A_test_for_the_connected_wheel_base_runs()
        {
            var bench = Bench.WithWheel(Gt3, "PDD2");
            var host = Host(bench, ForPodium);
            Assert.Null(host.WhyNotNow(host.Scenarios()[0].Scenario!));

            using (var session = Start(host))
            {
                await session.Runner.StartAsync();
                Assert.Equal(RunnerState.AwaitingHuman, session.Runner.State);
            }
        }

        [Fact]
        public void With_no_wheel_base_connected_a_test_for_some_bases_says_what_to_do()
        {
            var bench = Bench.WithWheel(Gt3, "PDD1");
            var host = Host(bench, ForPodium);
            bench.Wire.Connected = false;

            string? why = host.WhyNotNow(host.Scenarios()[0].Scenario!);

            Assert.StartsWith("This test is for a Podium DD1 or Podium DD2. No wheel base is connected", why);
        }

        [Fact]
        public void A_test_that_names_no_wheel_base_runs_on_any()
        {
            var host = Host(Bench.WithWheel(Gt3), WaitThenShow);
            Assert.Null(host.WhyNotNow(host.Scenarios()[0].Scenario!));
        }

        // The maintainer's way to try a scenario's flow on a base it is not
        // for: an environment variable, set before SimHub starts.
        [Fact]
        public async Task The_override_lets_a_test_run_on_another_base_and_the_trace_says_it_did()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = new PluginLabHost(bench.Plugin, _root, () => new[] { ScenarioEntry.FromText("probe.json", ForPodium) }, anyBase: true);
            bench.Plugin.UseHardwareTestHostForTest(host);
            Assert.Null(host.WhyNotNow(host.Scenarios()[0].Scenario!));

            string directory;
            using (var session = Start(host))
            {
                directory = session.Directory;
                await session.Runner.StartAsync();
            }
            Until(() => !bench.Plugin.HardwareTestActive, "the base was not handed back");

            Assert.True((bool?)Trace(directory)[0]["onAnotherBase"]);
        }

        [Fact]
        public void The_override_is_off_unless_the_variable_says_so_when_the_host_is_built()
        {
            Assert.Equal("FANABRIDGE_HARDWARE_TEST_ANY_BASE", PluginLabHost.AnyBaseVariable);
            var bench = Bench.WithWheel(Gt3);
            PluginLabHost Built() => new PluginLabHost(bench.Plugin, _root, () => new[] { ScenarioEntry.FromText("probe.json", ForPodium) });

            string? before = Environment.GetEnvironmentVariable(PluginLabHost.AnyBaseVariable);
            try
            {
                Environment.SetEnvironmentVariable(PluginLabHost.AnyBaseVariable, null);
                var refusing = Built();
                Assert.NotNull(refusing.WhyNotNow(refusing.Scenarios()[0].Scenario!));

                Environment.SetEnvironmentVariable(PluginLabHost.AnyBaseVariable, "0");
                Assert.NotNull(Built().WhyNotNow(refusing.Scenarios()[0].Scenario!));

                Environment.SetEnvironmentVariable(PluginLabHost.AnyBaseVariable, "1");
                Assert.Null(Built().WhyNotNow(refusing.Scenarios()[0].Scenario!));
                // Set after SimHub started, it changes nothing for a host already built.
                Assert.NotNull(refusing.WhyNotNow(refusing.Scenarios()[0].Scenario!));
            }
            finally
            {
                Environment.SetEnvironmentVariable(PluginLabHost.AnyBaseVariable, before);
            }
        }

        [Fact]
        public void The_podium_dd_test_is_for_a_podium_dd1_or_dd2_and_nothing_else()
        {
            var scenario = BundledScenarios.Load().Single(e => e.Name == "probe-podium-dd-base-display.json").Scenario!;

            Assert.Equal(new[] { "PDD1", "PDD1_PS4", "PDD2" }, scenario.Wheelbases);
            var host = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root, anyBase: false);
            Assert.Equal(
                "This test is for a Podium DD1, Podium DD1 (PS4) or Podium DD2. The wheel base connected is a ClubSport DD+.",
                host.WhyNotNow(scenario));
            Assert.Null(new PluginLabHost(Bench.WithWheel(Gt3, "PDD1_PS4").Plugin, _root, anyBase: false).WhyNotNow(scenario));
        }

        [Fact]
        public void Its_words_are_a_testers_not_the_developer_labs()
        {
            var host = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root);
            var words = host.Wording;

            Assert.Null(words.LabelPrompt);
            Assert.Null(words.ModeName(ScenarioMode.Standalone));
            Assert.NotNull(words.ZipButton);
            Assert.True(words.SummaryIsProse);
            Assert.Contains("stops driving your wheel", host.StartNotice);
            Assert.Contains("during a race", host.StartNotice);
            Assert.Contains(_root, host.StartNotice);
            foreach (string text in new[] { words.WindowTitle, words.Heading, words.Intro, words.StopQuestion, words.CompleteTitle, words.StoppedTitle, host.StartNotice })
            {
                Assert.DoesNotContain("Standalone", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("SimHub is closed", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Hardware Lab", text, StringComparison.OrdinalIgnoreCase);
            }
        }

        // ── What a tester reads ──────────────────────────────────────────

        // What FanaBridge does to the wheel around a test is said as it is:
        // it stops driving it and takes it back. Not that lights go out
        // (buttons keep the colours the wheel powers on with) or come back
        // (there may be no device switched on to drive), and not how long
        // anything takes.
        [Fact]
        public void Nothing_a_tester_reads_promises_what_the_code_cannot_keep()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = new PluginLabHost(bench.Plugin, _root, anyBase: false);
            var words = host.Wording;
            string idle = host.Summarize(_root);
            bench.Plugin.LendToHardwareTest();
            string busy = host.Summarize(_root);
            bench.Plugin.TakeBackFromHardwareTest();

            var everything = new[]
            {
                host.StartNotice, host.NoScenariosNotice, words.Intro, words.StopQuestion, words.PausedHint, words.ZipNotYet,
                PluginLabHost.GateLeftOff, PluginLabHost.StillFinishing, PluginLabHost.StillFinishingBeforeStart,
                PluginLabHost.WhatTheFolderHolds, idle, busy,
                FanaBridge.UI.Settings.SettingsControl.HardwareTestWindowFailed,
            };
            foreach (string text in everything)
            {
                Assert.DoesNotContain("go blank", text);
                Assert.DoesNotContain("come back", text);
                Assert.DoesNotContain("driving your wheel again", text);
                Assert.DoesNotContain("goes back to driving", text);
                Assert.DoesNotContain("few seconds", text);
                Assert.DoesNotContain("a moment", text);
            }
            Assert.Contains("stops driving your wheel, and takes it back when the test ends", host.StartNotice);
            Assert.Contains("FanaBridge takes your wheel back", words.StopQuestion);
            Assert.StartsWith("FanaBridge has taken your wheel back.", idle);
            Assert.StartsWith("FanaBridge takes your wheel back as soon as the test has finished with the wheel base.", busy);
            Assert.Contains(PluginLabHost.WhatTheFolderHolds, idle);
        }

        // An automated step in a bundled test has no words of its own, so the
        // window makes some. They are a tester's: no output names, no "raw".
        [Fact]
        public void Steps_that_run_by_themselves_are_described_in_a_testers_words()
        {
            var words = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root, anyBase: false).Wording;
            var scenario = BundledScenarios.Load().Single().Scenario!;

            foreach (var step in scenario.Steps.Where(s => !s.IsHuman))
            {
                string shown = step.Text ?? words.StepProgress(step);
                string kind = words.StepKind(step.Type);
                Assert.False(string.IsNullOrWhiteSpace(shown), step.Id + " shows nothing while it runs");
                Assert.False(string.IsNullOrWhiteSpace(kind), step.Id + " has no heading");
                foreach (string developers in new[] { "raw", "itm", "identity", "Setting ", "Blanking", "KNOWN STATE" })
                {
                    Assert.DoesNotContain(developers, shown, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(developers, kind, StringComparison.OrdinalIgnoreCase);
                }
            }
            Assert.Equal("Sending a command to the wheel base…", words.StepProgress(new Step { Type = StepType.Set, Output = "raw" }));
            Assert.False(words.ShowStepResults);
        }

        [Theory]
        [InlineData(StepFailureKind.BaseNotConnected, "The base is not connected.")]
        [InlineData(StepFailureKind.NotDelivered, "The transport did not deliver every report (see the trace).")]
        [InlineData(StepFailureKind.TimedOut, "Timed out.")]
        [InlineData(StepFailureKind.TimedOutWaitingForBase, "Timed out waiting for the base to connect.")]
        [InlineData(StepFailureKind.ItmInterrupted, "ITM was stopped before the page was confirmed: the wheel changed or the base went away.")]
        [InlineData(StepFailureKind.ItmNotConfirmed, "ITM did not confirm the page: Bringup rung 2 [h1:0x0101]")]
        [InlineData(StepFailureKind.WrongAttachment, "Expected PHUB + PBME, but the base reports PSWBMW.")]
        [InlineData(StepFailureKind.Other, "Object reference not set to an instance of an object.")]
        public void A_failed_step_is_told_plainly_with_what_to_do_next(StepFailureKind kind, string runnersOwn)
        {
            var host = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root, anyBase: false);

            string told = host.Wording.FailureText(kind, runnersOwn);

            Assert.True(told.Contains("press R") || told.Contains("Press R"), "it does not say what to do next: " + told);
            Assert.DoesNotContain("transport", told, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("see the trace", told);
            Assert.DoesNotContain("rung", told);
            if (kind != StepFailureKind.WrongAttachment && kind != StepFailureKind.Other)
                Assert.DoesNotContain(runnersOwn, told);
        }

        [Fact]
        public async Task A_step_that_fails_because_another_base_is_connected_says_so()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            using (var session = Start(host))
            {
                await session.Runner.StartAsync();
                Until(() => session.Host.Status.Ok == true, "the session never saw the base");
                bench.Wire.Path = "another port";
                Until(() => session.Host.Status.Ok == false, "the session never noticed the base had changed");
                await session.Runner.DoneAsync();
                Assert.Equal(RunnerState.Failed, session.Runner.State);
                Assert.Equal(StepFailureKind.BaseNotConnected, session.Runner.LastFailure);

                string told = host.Wording.FailureText(session.Runner.LastFailure, session.Runner.LastError!);

                Assert.StartsWith("A different wheel base is connected from the one this test started on", told);
                Assert.Contains("press R", told);
                session.Runner.Abort();
            }
        }

        // The line at the top right, and the log line at the bottom, are read
        // by the tester too.
        [Fact]
        public async Task The_connection_line_names_the_hardware_and_the_runners_log_line_stays_empty()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var logged = new List<string>();

            using (var session = LabSession.Start(host.Scenarios()[0].Scenario!, host, "", logged.Add))
            {
                await session.Runner.StartAsync();
                Until(() => session.Host.Status.Ok == true, "the session never saw the base");
                Assert.StartsWith("ClubSport DD+ · ", session.Host.Status.Text);
                Assert.DoesNotContain(Gt3, session.Host.Status.Text);

                bench.Wire.Connected = false;
                Until(() => session.Host.Status.Ok == false, "the session never noticed the base had gone");
                Assert.Equal("Wheel base not connected", session.Host.Status.Text);
                session.Runner.Abort();
            }

            // The rig's remarks ("sending gate-on (FF 05 02 01)") are for SimHub's log, not for the window.
            Assert.Empty(logged);
        }

        // ── Where results go ─────────────────────────────────────────────

        [Fact]
        public void Results_go_under_documents_when_it_can_be_written_to()
        {
            string documents = Path.Combine(_root, "Documents"), local = Path.Combine(_root, "Local");

            string root = PluginLabHost.ResolveSessionRoot(documents, local, PluginLabHost.CanKeepFilesIn);

            Assert.Equal(Path.Combine(documents, "FanaBridge", "Hardware tests"), root);
            Assert.True(Directory.Exists(root));
            Assert.Empty(Directory.GetFiles(root));   // the write test leaves nothing
            Assert.False(Directory.Exists(local));
        }

        // An account with no Documents folder gives an empty path, and a
        // folder built on it would be relative to wherever SimHub was started.
        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("Documents")]
        [InlineData("C:Documents")]
        public void With_no_documents_folder_results_go_under_local_application_data_and_never_to_a_relative_path(string? documents)
        {
            string local = Path.Combine(_root, "Local");

            string root = PluginLabHost.ResolveSessionRoot(documents, local, PluginLabHost.CanKeepFilesIn);

            Assert.Equal(Path.Combine(local, "FanaBridge", "Hardware tests"), root);
            Assert.True(Path.IsPathRooted(root));
        }

        [Fact]
        public void When_documents_cannot_be_written_to_results_go_under_local_application_data()
        {
            Directory.CreateDirectory(_root);
            // A file where the Documents folder should be: nothing can be made inside it.
            string documents = Path.Combine(_root, "Documents");
            File.WriteAllText(documents, "not a folder");
            string local = Path.Combine(_root, "Local");

            Assert.False(PluginLabHost.CanKeepFilesIn(Path.Combine(documents, "FanaBridge", "Hardware tests")));
            string root = PluginLabHost.ResolveSessionRoot(documents, local, PluginLabHost.CanKeepFilesIn);

            Assert.Equal(Path.Combine(local, "FanaBridge", "Hardware tests"), root);
        }

        [Fact]
        public void With_neither_folder_usable_results_still_have_somewhere_real_to_go()
        {
            string root = PluginLabHost.ResolveSessionRoot("", "", _ => false);

            Assert.True(Path.IsPathRooted(root));
            Assert.StartsWith(Path.GetTempPath().TrimEnd('\\'), root);
        }

        // ── The order around a session ───────────────────────────────────

        [Fact]
        public async Task Devices_go_quiet_then_the_lab_sends_then_its_exit_rules_then_devices_restart()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            string gear = Bench.Segments(bench.Wire.Sent()).Last();
            var host = Host(bench, ShowThenWait);

            string directory;
            int rig;
            using (var session = Start(host))
            {
                directory = session.Directory;
                rig = Hosted(session).RigThreadId;
                await session.Runner.StartAsync();
                Assert.Equal(RunnerState.AwaitingHuman, session.Runner.State);
                Assert.True(bench.Plugin.HardwareTestActive);

                // While the person looks, SimHub keeps calling the device, and
                // the settings page is poked at: none of it may reach the base.
                for (int i = 0; i < 20; i++)
                {
                    Bench.Frame(device, (i % 5 + 1).ToString());
                    bench.Plugin.Display.DisplayText("XYZ");
                }
                await session.Runner.AnswerAsync(new Dictionary<string, Answer> { ["q"] = new Answer("ABC", "bright") });
            }
            Until(() => !bench.Plugin.HardwareTestActive, "the base was not handed back");
            Bench.Frame(device, "3");

            var sent = bench.Wire.Sent();
            int first = Array.FindIndex(sent, r => r.Thread == rig);
            int last = Array.FindLastIndex(sent, r => r.Thread == rig);
            Assert.True(first > 0 && last > first);

            // One unbroken run from the session's thread: nothing of FanaBridge's own inside it.
            Assert.All(sent.Skip(first).Take(last - first + 1), r => Assert.Equal(rig, r.Thread));

            var block = sent.Skip(first).Take(last - first + 1).ToList();
            var run = bench.Wire.Since(first).Take(last - first + 1).ToList();
            var segments = Bench.Segments(block);
            // Hand-over: the device's gear is blanked before anything of the lab's.
            Assert.Equal(Bench.BlankSegments, segments[0]);
            // The lab's steps, in order: text on the 7-segment, then the raw gate-off.
            int text = block.FindIndex(r => r.Hex.StartsWith("01F8090102", StringComparison.Ordinal)
                                            && !r.Hex.StartsWith("01F8090102" + Bench.BlankSegments, StringComparison.Ordinal));
            int gateOff = run.IndexOf(GateOff);
            Assert.True(text > 0, "the lab's text never reached the display");
            Assert.True(gateOff > text);
            // Exit rules: what the lab lit is blanked, and the gate it left off is turned back on.
            Assert.Equal(Bench.BlankSegments, segments.Last());
            Assert.True(block.FindLastIndex(r => r.Hex.StartsWith("01F8090102" + Bench.BlankSegments, StringComparison.Ordinal)) > gateOff);
            Assert.Equal(GateOn, run.Last());

            // Hand-back: the device draws the same gear again, as after a fresh connection.
            var after = sent.Skip(last + 1).ToArray();
            Assert.NotEmpty(after);
            Assert.Equal(gear, Bench.Segments(after).Last());

            // The folder is complete in itself.
            Assert.Equal(
                new[] { "answers.txt", "scenario.json" },
                Directory.GetFiles(directory).Select(Path.GetFileName).Where(n => !n!.EndsWith(".jsonl", StringComparison.Ordinal)).OrderBy(n => n).ToArray());
            Assert.EndsWith("-probe", directory);
            var trace = Trace(directory);
            Assert.Equal("lab", (string?)trace[0]["source"]);
            Assert.Equal("plugin", (string?)trace[0]["labHost"]);
            Assert.Equal("probe", (string?)trace[0]["scenario"]);
            Assert.Equal("footer", (string?)trace.Last()["kind"]);
            var marks = trace.Where(l => (string?)l["kind"] == "mark").Select(l => (string?)l["name"]).ToList();
            Assert.True(marks.IndexOf("lab.lent") < marks.IndexOf("session.start") || marks.IndexOf("lab.lent") < marks.IndexOf("step.end"));
            Assert.Contains("lab.connection", marks);
            Assert.Equal("lab.done", marks.Last());
            // The fake transport records nothing itself (the real one's reports
            // are covered in HidTraceTests). What was poked at during the test
            // went through the pause, and is in the session's trace as refused.
            var outs = trace.Where(l => (string?)l["kind"] == "out").ToList();
            Assert.Contains(outs, l => (string?)l["result"] == "refused" && (string?)l["error"] == PausableTransport.RefusedReason);
            Assert.Null(HidTrace.Session);

            // A tester's folder is read with the developer EXE, as any session is.
            var loaded = FanaBridge.HardwareLab.Traces.TraceSet.Load(directory);
            string summary = FanaBridge.HardwareLab.Traces.SessionSummary.ToText(loaded);
            Assert.Empty(loaded.Problems);
            Assert.Equal("probe", loaded.ScenarioId);
            Assert.Contains("look", summary);
            Assert.Contains("ABC", summary);

            string answers = File.ReadAllText(Path.Combine(directory, "answers.txt"));
            Assert.Contains("A probe (probe)", answers);
            Assert.Contains("The display: ABC  (note: bright)", answers);
            Assert.Contains("Wheel base: Test base · CSLSWGT3", answers);
            // The window was closed on the last step without pressing Done.
            Assert.Contains("stopped before the end, 4 of 4 steps started", answers);
            Assert.Contains(answers, host.Summarize(directory));
        }

        [Fact]
        public async Task A_wheel_swap_or_a_saved_profile_during_a_session_restarts_nothing_of_fanabridges()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, WaitThenShow);

            using (var session = Start(host))
            {
                int rig = Hosted(session).RigThreadId;
                await session.Runner.StartAsync();
                Until(() => bench.Plugin.HardwareTestActive, "the base was not lent");
                int mark = bench.Wire.Count;

                // The plugin's update thread commits a wheel change, and a
                // profile save refreshes capabilities; both raise WheelChanged.
                bench.Attach(Bench.Ff08(0x00));
                bench.Attach(Bench.Ff08(FanatecDeviceTables.Wheels.First(kv => kv.Value == Gt3).Key));
                bench.Wheelbase.RefreshCapabilities();
                for (int i = 0; i < 10; i++) Bench.Frame(device, "4");

                await session.Runner.DoneAsync();
                Assert.Equal(RunnerState.AwaitingHuman, session.Runner.State);   // the set step ran

                Assert.All(bench.Wire.Sent().Skip(mark), r => Assert.Equal(rig, r.Thread));
            }
        }

        // ── Ending when the plugin goes away ─────────────────────────────

        [Fact]
        public async Task Plugin_teardown_ends_the_session_first_and_its_exit_rules_go_out_while_the_connection_is_open()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, ShowThenWait);
            var session = Start(host);
            int rig = Hosted(session).RigThreadId;
            await session.Runner.StartAsync();
            Assert.Equal(RunnerState.AwaitingHuman, session.Runner.State);

            // The plugin is disabled, or SimHub exits. Nobody is asked anything.
            bench.Plugin.FinalizePlugin();

            Assert.True(Hosted(session).Ended);
            var sent = bench.Wire.Sent();
            // The lab's last word is its exit rules, sent before the transport was closed
            // (a closed transport records nothing), and nothing of FanaBridge's follows.
            Assert.Equal(GateOn, bench.Wire.Since(0).Last());
            Assert.Equal(rig, sent.Last().Thread);
            Assert.False(bench.Wire.Connected);
            // The devices are not started up again on the way out.
            Assert.True(bench.Plugin.HardwareTestActive);
            Bench.Frame(device, "3");
            Assert.Equal(sent.Length, bench.Wire.Count);

            // The folder is still complete, and the trace it started is closed.
            Assert.True(File.Exists(Path.Combine(session.Directory, "answers.txt")));
            Assert.Equal("footer", (string?)Trace(session.Directory).Last()["kind"]);
            Assert.Null(HidTrace.Session);

            // No new session starts on a plugin that has gone.
            Assert.NotNull(host.BeforeStart(host.Scenarios()[0].Scenario!));
            Assert.Throws<InvalidOperationException>(() => Start(host));

            // The window gets round to closing later: ending twice is harmless.
            session.Dispose();
            Assert.Null(session.Problem);
        }

        [Fact]
        public async Task Teardown_waits_for_a_step_in_flight_but_not_for_ever()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, WaitThenShow);
            var session = Start(host);
            var hosted = Hosted(session);
            hosted.TeardownTimeoutMs = 200;
            await session.Runner.StartAsync();
            Until(() => bench.Plugin.HardwareTestActive, "the base was not lent");

            using (var sending = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                bench.Wire.BeforeSend = _ =>
                {
                    if (Environment.CurrentManagedThreadId != hosted.RigThreadId) return;
                    sending.Set();
                    release.Wait(Wait);
                };
                var step = session.Runner.DoneAsync();   // the set step: its send hangs
                Assert.True(sending.Wait(Wait));

                var watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.False(host.EndForTeardown());
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "teardown waited " + watch.Elapsed);
                Assert.False(hosted.Ended);

                release.Set();
                Until(() => hosted.Ended, "the rig thread never finished");
                bench.Wire.BeforeSend = null;
                await step;
            }
            Assert.True(bench.Plugin.HardwareTestActive);
        }

        // The wait for the rig thread can run out with ITM still switched
        // off: the gate is kept by the base, and the connection is about to
        // be closed. Teardown pays that debt itself, and the rig thread, when
        // its step ends, can send nothing more.
        [Fact]
        public async Task Teardown_with_the_rig_thread_stuck_after_a_gate_off_switches_itm_back_on_itself_once()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            var hosted = Hosted(session);
            hosted.TeardownTimeoutMs = 200;
            await session.Runner.StartAsync();
            Assert.Equal(RunnerState.AwaitingHuman, session.Runner.State);
            Assert.Equal(GateOff, bench.Wire.Since(0).Last());

            using (var sending = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                bench.Wire.BeforeSend = _ =>
                {
                    if (Environment.CurrentManagedThreadId != hosted.RigThreadId) return;
                    sending.Set();
                    release.Wait(Wait);
                };
                var step = session.Runner.DoneAsync();   // the set step: its send hangs
                Assert.True(sending.Wait(Wait));
                int mark = bench.Wire.Count;

                Assert.False(host.EndForTeardown());

                // The gate-on, from the thread that is tearing down, while the connection is open.
                var settled = bench.Wire.Sent().Skip(mark).ToArray();
                Assert.Equal(new[] { GateOn }, bench.Wire.Since(mark));
                Assert.Equal(Environment.CurrentManagedThreadId, settled[0].Thread);
                Assert.False(hosted.Rig.GateLeftOff);
                Assert.False(hosted.Ended);

                // The step ends. Its report was already on its way; the exit
                // rules behind it reach nothing, and the gate-on is not sent again.
                release.Set();
                Until(() => hosted.Ended, "the rig thread never finished");
                bench.Wire.BeforeSend = null;
                await step;

                var after = bench.Wire.Sent().Skip(mark + 1).ToArray();
                Assert.True(after.Length <= 1, "the rig sent after it was sealed: " + string.Join(", ", after.Select(r => r.ToString())));
                Assert.DoesNotContain(GateOn, bench.Wire.Since(mark + 1));
                Assert.Single(bench.Wire.Since(0), r => r == GateOn);
            }
        }

        [Fact]
        public async Task Plugin_teardown_with_the_rig_thread_stuck_does_not_close_the_connection_with_itm_off()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            var hosted = Hosted(session);
            hosted.TeardownTimeoutMs = 200;
            await session.Runner.StartAsync();

            using (var sending = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                bench.Wire.BeforeSend = _ =>
                {
                    if (Environment.CurrentManagedThreadId != hosted.RigThreadId) return;
                    sending.Set();
                    release.Wait(Wait);
                };
                var step = session.Runner.DoneAsync();
                Assert.True(sending.Wait(Wait));

                bench.Plugin.FinalizePlugin();

                // A closed transport records nothing, so this is what the base saw last.
                Assert.False(bench.Wire.Connected);
                Assert.Equal(GateOn, bench.Wire.Since(0).Last());

                release.Set();
                Until(() => hosted.Ended, "the rig thread never finished");
                bench.Wire.BeforeSend = null;
                await step;
                Assert.Equal(GateOn, bench.Wire.Since(0).Last());
            }
        }

        [Fact]
        public async Task Teardown_after_the_exit_rules_paid_the_gate_does_not_send_it_again()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            await session.Runner.StartAsync();

            Assert.True(host.EndForTeardown());

            Assert.Single(bench.Wire.Since(0), r => r == GateOn);
            Assert.Equal(Hosted(session).RigThreadId, bench.Wire.Sent().Last().Thread);
        }

        // A test that ended by itself with ITM off told the person so, and
        // FanaBridge has had the base back since. What ITM is set to by the
        // time SimHub exits is no longer that test's to change.
        [Fact]
        public async Task Teardown_long_after_a_test_ended_does_not_send_that_tests_gate_on()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            await session.Runner.StartAsync();
            bench.Wire.Connected = false;
            Until(() => session.Host.Status.Ok == false, "the session never noticed the base had gone");
            session.Runner.Abort();
            session.Dispose();
            Until(() => Hosted(session).Ended, "the rig thread never finished");
            Assert.Equal("ITM was left switched off", session.Problem!.Title);

            bench.Wire.Connected = true;
            int mark = bench.Wire.Count;
            Assert.True(host.EndForTeardown());

            Assert.Empty(bench.Wire.Since(mark));
        }

        // A test stopped in the middle of a step says only that it is still
        // finishing. If that step then ends with ITM off, the finished
        // screen, which follows the session, is where the person is told.
        [Fact]
        public async Task A_test_that_ends_late_with_itm_off_says_so_on_the_finished_screen()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            var hosted = Hosted(session);
            hosted.StopTimeoutMs = 200;
            await session.Runner.StartAsync();

            using (var sending = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                bench.Wire.BeforeSend = _ =>
                {
                    if (Environment.CurrentManagedThreadId != hosted.RigThreadId) return;
                    sending.Set();
                    release.Wait(Wait);
                };
                var step = session.Runner.DoneAsync();
                Assert.True(sending.Wait(Wait));
                session.Runner.Abort();
                session.Dispose();
                Assert.Equal("The test is still finishing", session.Problem!.Title);
                Assert.False(hosted.FilesClosed);
                Assert.DoesNotContain("ITM was left switched off", host.Summarize(session.Directory));

                bench.Wire.Connected = false;   // the base goes before the step ends
                release.Set();
                Until(() => hosted.Ended, "the rig thread never finished");
                bench.Wire.BeforeSend = null;
                await step;
            }

            Assert.True(hosted.FilesClosed);
            Assert.StartsWith("ITM was left switched off. " + PluginLabHost.GateLeftOff, host.Summarize(session.Directory));
        }

        [Fact]
        public async Task A_session_closed_in_the_middle_of_a_step_keeps_fanabridge_paused_until_the_step_ends()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            var host = Host(bench, WaitThenShow);
            var session = Start(host);
            var hosted = Hosted(session);
            hosted.StopTimeoutMs = 200;
            await session.Runner.StartAsync();
            Until(() => bench.Plugin.HardwareTestActive, "the base was not lent");

            using (var sending = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                bench.Wire.BeforeSend = _ =>
                {
                    if (Environment.CurrentManagedThreadId != hosted.RigThreadId) return;
                    sending.Set();
                    release.Wait(Wait);
                };
                var step = session.Runner.DoneAsync();
                Assert.True(sending.Wait(Wait));

                session.Runner.Abort();
                session.Dispose();

                Assert.NotNull(session.Problem);
                Assert.True(bench.Plugin.HardwareTestActive);
                // Another test cannot start over it.
                Assert.NotNull(host.BeforeStart(host.Scenarios()[0].Scenario!));
                Assert.Throws<InvalidOperationException>(() => Start(host));
                int mark = bench.Wire.Count;
                Bench.Frame(device, "3");
                Assert.Equal(mark, bench.Wire.Count);

                release.Set();
                Until(() => hosted.Ended, "the rig thread never finished");
                bench.Wire.BeforeSend = null;
                await step;
            }
            Assert.False(bench.Plugin.HardwareTestActive);
            Assert.Null(host.BeforeStart(host.Scenarios()[0].Scenario!));
        }

        // ── The base going away ──────────────────────────────────────────

        [Fact]
        public async Task The_base_disconnecting_mid_session_fails_the_step_and_the_session_carries_on_when_it_is_back()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, WaitThenShow);

            using (var session = Start(host))
            {
                await session.Runner.StartAsync();
                Until(() => session.Host.Status.Ok == true, "the session never saw the base");

                bench.Wire.Connected = false;   // power off, or the cable
                Until(() => session.Host.Status.Ok == false, "the session never noticed the base had gone");
                await session.Runner.DoneAsync();
                Assert.Equal(RunnerState.Failed, session.Runner.State);
                Assert.Contains("not connected", session.Runner.LastError);
                // FanaBridge is still paused: the session is not over.
                Assert.True(bench.Plugin.HardwareTestActive);

                bench.Wire.Connected = true;    // the plugin's update thread reconnects it
                Until(() => session.Host.Status.Ok == true, "the session never saw the base come back");
                int mark = bench.Wire.Count;
                await session.Runner.RetryAsync();
                Assert.Equal(RunnerState.AwaitingHuman, session.Runner.State);
                Assert.NotEmpty(bench.Wire.Since(mark));
            }
            Until(() => !bench.Plugin.HardwareTestActive, "the base was not handed back");
        }

        [Fact]
        public async Task A_session_that_ends_with_the_base_gone_still_hands_back()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, ShowThenWait);

            using (var session = Start(host))
            {
                await session.Runner.StartAsync();
                bench.Wire.Connected = false;
                Until(() => session.Host.Status.Ok == false, "the session never noticed the base had gone");
            }

            Until(() => !bench.Plugin.HardwareTestActive, "the base was not handed back");
        }

        // ── A different base on the connection ───────────────────────────

        // The plugin's connection reconnects to whatever Fanatec base it
        // finds. A session that switched ITM off on one base must not carry
        // on, or send its gate-on, to another.
        [Fact]
        public async Task A_different_base_turning_up_mid_session_is_sent_nothing_and_the_person_is_told_itm_was_left_off()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            var hosted = Hosted(session);
            await session.Runner.StartAsync();
            Assert.Equal(RunnerState.AwaitingHuman, session.Runner.State);
            Until(() => session.Host.Status.Ok == true, "the session never saw the base");
            Assert.True(hosted.Rig.GateLeftOff);

            // The base is unplugged and another of the same model is plugged in elsewhere.
            bench.Wire.Path = @"\\?\hid#vid_0eb7&pid_0020&mi_00&col03#port-2";
            Until(() => session.Host.Status.Ok == false, "the session never noticed the base had changed");
            Assert.Contains("different wheel base", session.Host.Status.Text);
            Assert.False(hosted.OnTheBaseItStartedOn());
            int mark = bench.Wire.Count;

            await session.Runner.DoneAsync();   // the set step
            Assert.Equal(RunnerState.Failed, session.Runner.State);
            Assert.Contains("not connected", session.Runner.LastError);

            session.Runner.Abort();
            session.Dispose();
            Until(() => !bench.Plugin.HardwareTestActive, "the base was not handed back");

            // Nothing of the session's went to the other base: no step, no blank, no gate-on.
            Assert.Empty(bench.Wire.Since(mark));
            Assert.NotNull(session.Problem);
            Assert.Equal("ITM was left switched off", session.Problem!.Title);
        }

        [Fact]
        public async Task The_sessions_own_base_coming_back_lets_it_finish_and_tidy_up()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            await session.Runner.StartAsync();
            Until(() => session.Host.Status.Ok == true, "the session never saw the base");
            string home = bench.Wire.Path!;

            bench.Wire.Path = @"\\?\hid#vid_0eb7&pid_0020&mi_00&col03#port-2";
            Until(() => session.Host.Status.Ok == false, "the session never noticed the base had changed");
            bench.Wire.Path = home;
            Until(() => session.Host.Status.Ok == true, "the session never saw its base come back");

            session.Runner.Abort();
            session.Dispose();

            Assert.Equal(GateOn, bench.Wire.Since(0).Last());
            Assert.Null(session.Problem);
        }

        [Fact]
        public async Task Teardown_does_not_send_the_gate_on_to_a_different_base()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            await session.Runner.StartAsync();
            Until(() => session.Host.Status.Ok == true, "the session never saw the base");

            bench.Wire.Path = @"\\?\hid#vid_0eb7&pid_0020&mi_00&col03#port-2";
            Until(() => session.Host.Status.Ok == false, "the session never noticed the base had changed");
            int mark = bench.Wire.Count;

            host.EndForTeardown();

            Assert.Empty(bench.Wire.Since(mark));
            Assert.True(Hosted(session).Rig.GateLeftOff);
        }

        [Fact]
        public void A_base_is_the_same_one_by_product_place_and_type_and_what_was_unknown_at_the_start_is_learned()
        {
            var bench = Bench.WithWheel(Gt3);
            var identity = BaseIdentity.Of(bench.Wheelbase);
            Assert.True(identity.IsStill(bench.Wheelbase));

            bench.Wire.Path = "elsewhere";
            Assert.False(identity.IsStill(bench.Wheelbase));
            bench.Wire.Path = @"\\?\hid#vid_0eb7&pid_0020&mi_00&col03#port-1";
            Assert.True(identity.IsStill(bench.Wheelbase));

            // Gone is not "a different base", but nothing can be sent to it either.
            bench.Wire.Connected = false;
            Assert.False(identity.IsStill(bench.Wheelbase));
        }

        // ── The window going away ────────────────────────────────────────

        // The window is the only way to stop a test. If its dialog comes back
        // without the window ever having been told it was closing, the test
        // would run on with FanaBridge paused and nobody able to end it.
        [Fact]
        public void When_the_dialog_comes_back_with_a_test_still_running_the_test_is_ended()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, ShowThenWait);
            PluginLabSession? hosted = null;
            var told = new List<string>();

            FanaBridge.Tests.Lab.UI.Sta.Run(() =>
            {
                host.Show(null, window =>
                {
                    window.TellForTest = (text, caption, error) => told.Add(text);
                    window.AskForTest = (text, caption) => throw new InvalidOperationException("nothing should have been asked");
                    var start = (System.Windows.Controls.Button)window.FindName("StartButton");
                    FanaBridge.Tests.Lab.UI.Sta.Do(() => start.RaiseEvent(
                        new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)));
                    // Until the test is at its question, with ITM switched off by its second step.
                    FanaBridge.Tests.Lab.UI.Sta.Pump(() =>
                        ((System.Windows.FrameworkElement)window.FindName("RunPanel")).Visibility == System.Windows.Visibility.Visible
                        && bench.Wire.Since(0).Contains(GateOff));
                    hosted = host.LastSession;
                    Assert.True(bench.Plugin.HardwareTestActive);
                    Assert.False(window.IsClosedForTest);
                    return null;   // the dialog is gone; Closing never ran
                });
            });

            Assert.Empty(told);
            Assert.NotNull(hosted);
            Until(() => hosted!.Ended, "the test was left running after its window had gone");
            Assert.False(bench.Plugin.HardwareTestActive);
            // Ended as any test is: what it lit blanked, the gate it turned off back on.
            Assert.Equal(GateOn, bench.Wire.Since(0).Last());
            var marks = Trace(hosted!.Directory).Where(l => (string?)l["kind"] == "mark").Select(l => (string?)l["name"]).ToList();
            Assert.Contains("session.abort", marks);
        }

        [Fact]
        public void A_dialog_that_throws_still_ends_the_test()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, ShowThenWait);

            FanaBridge.Tests.Lab.UI.Sta.Run(() =>
            {
                Assert.Throws<InvalidOperationException>(() => host.Show(null, window =>
                {
                    window.TellForTest = (text, caption, error) => { };
                    var start = (System.Windows.Controls.Button)window.FindName("StartButton");
                    FanaBridge.Tests.Lab.UI.Sta.Do(() => start.RaiseEvent(
                        new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)));
                    FanaBridge.Tests.Lab.UI.Sta.Pump(() => host.LastSession?.Status.Ok == true);
                    throw new InvalidOperationException("the dialog could not be shown");
                }));
            });

            Until(() => host.LastSession!.Ended, "the test was left running");
            Assert.False(bench.Plugin.HardwareTestActive);
        }

        // ── A start that does not happen ─────────────────────────────────

        // Without its trace a test records nothing worth sending. It is
        // refused before the wheel base is touched.
        [Fact]
        public void A_test_whose_trace_file_cannot_be_opened_does_not_start_and_nothing_is_lent()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, ShowThenWait);
            host.PrepareTrace = (directory, header) =>
                new TraceSession("lab", () => throw new IOException("the disk is full"));
            int mark = bench.Wire.Count;

            var refused = Assert.Throws<InvalidOperationException>(() => Start(host));

            Assert.Contains("the disk is full", refused.Message);
            Assert.Contains("Nothing was sent", refused.Message);
            Assert.False(bench.Plugin.HardwareTestActive);
            Assert.Empty(bench.Wire.Since(mark));   // not even the blank
            Assert.Null(HidTrace.Session);
            Assert.Null(host.LastSession);
            // The next attempt is not held up by one that never began.
            Assert.Null(host.BeforeStart(host.Scenarios()[0].Scenario!));
            Bench.Frame(device, "4");
            Assert.NotEmpty(bench.Wire.Since(mark));
        }

        // A hand-over that fails on the rig thread, after Open has returned:
        // here, because something else switched a trace on meanwhile. The
        // loan is undone and the runner is told the start did not happen.
        [Fact]
        public async Task A_hand_over_that_fails_is_undone_and_reported_as_a_start_that_did_not_happen()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, ShowThenWait);
            var other = new TraceSession("test", () => new StringWriter());

            LabSession session;
            using (var drawing = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                // A frame in flight holds the hand-over at its first step.
                int frameThread = 0;
                bench.Wire.BeforeSend = _ =>
                {
                    if (Environment.CurrentManagedThreadId != Volatile.Read(ref frameThread)) return;
                    drawing.Set();
                    release.Wait(Wait);
                };
                var frame = new Thread(() =>
                {
                    Volatile.Write(ref frameThread, Environment.CurrentManagedThreadId);
                    Bench.Frame(device, "4");
                });
                frame.Start();
                Assert.True(drawing.Wait(Wait));

                session = Start(host);
                Assert.False(Hosted(session).Ready.IsCompleted);
                HidTrace.Install(other);
                release.Set();
                frame.Join();
                bench.Wire.BeforeSend = null;
            }

            try
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Hosted(session).Ready);
                Assert.Contains("could not hand the wheel base over", failure.Message);
                Until(() => Hosted(session).Ended, "the rig thread never finished");

                Assert.False(bench.Plugin.HardwareTestActive);
                int mark = bench.Wire.Count;
                Bench.Frame(device, "5");
                Assert.NotEmpty(Bench.Segments(bench.Wire.Sent().Skip(mark)));
                Assert.True(bench.Plugin.Display.DisplayText("123"));

                // What the runner does with a start that did not happen.
                session.Dispose();
                Assert.Null(session.Problem);
                Assert.False(File.Exists(Path.Combine(session.Directory, "answers.txt")));
                Assert.Same(other, HidTrace.Session);
            }
            finally
            {
                HidTrace.Install(null);
                other.Close(Wait);
            }
            Assert.Null(host.BeforeStart(host.Scenarios()[0].Scenario!));
        }

        // ── What the session's trace records ─────────────────────────────

        // The trace starts recording only once FanaBridge's own output is
        // stopped: the blank is in it, a frame drawn from a game is not.
        [Fact]
        public async Task The_sessions_trace_is_not_recording_while_a_frame_of_fanabridges_is_still_being_sent()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, WaitThenShow);

            var recordingAt = new List<KeyValuePair<int, bool>>();   // thread, whether a trace was recording
            using (var drawing = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                int frameThread = 0;
                bench.Wire.BeforeSend = _ =>
                {
                    int thread = Environment.CurrentManagedThreadId;
                    if (thread == Volatile.Read(ref frameThread))
                    {
                        drawing.Set();
                        release.Wait(Wait);
                    }
                    lock (recordingAt) recordingAt.Add(new KeyValuePair<int, bool>(thread, HidTrace.Session != null));
                };
                var frame = new Thread(() =>
                {
                    Volatile.Write(ref frameThread, Environment.CurrentManagedThreadId);
                    Bench.Frame(device, "4");
                });
                frame.Start();
                Assert.True(drawing.Wait(Wait));

                using (var session = Start(host))
                {
                    int rig = Hosted(session).RigThreadId;
                    release.Set();
                    frame.Join();
                    await Hosted(session).Ready;
                    bench.Wire.BeforeSend = null;

                    KeyValuePair<int, bool>[] seen;
                    lock (recordingAt) seen = recordingAt.ToArray();
                    Assert.Contains(seen, s => s.Key == frameThread);
                    Assert.All(seen.Where(s => s.Key == frameThread), s => Assert.False(s.Value, "a live frame was sent while the session's trace was recording"));
                    // The hand-over's blank is recorded.
                    Assert.Contains(seen, s => s.Key == rig);
                    Assert.All(seen.Where(s => s.Key == rig), s => Assert.True(s.Value));
                }
            }
            Until(() => !bench.Plugin.HardwareTestActive, "the base was not handed back");
            Assert.Null(HidTrace.Session);
        }

        private sealed class FailingWriter : TextWriter
        {
            public volatile bool Fail;
            public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
            public override void Write(char value) { if (Fail) throw new IOException("the disk is full"); }
            public override void Write(string? value) { if (Fail) throw new IOException("the disk is full"); }
            public override void Write(char[] buffer, int index, int count) { if (Fail) throw new IOException("the disk is full"); }
        }

        [Fact]
        public async Task A_trace_that_stopped_being_written_is_said_on_the_finished_screen_and_in_the_answers()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, ShowThenWait);
            var writer = new FailingWriter();
            host.PrepareTrace = (directory, header) => new TraceSession("lab", () => writer);

            string directory;
            using (var session = Start(host))
            {
                directory = session.Directory;
                await session.Runner.StartAsync();
                writer.Fail = true;
                await session.Runner.AnswerAsync(new Dictionary<string, Answer> { ["q"] = new Answer("ABC") });
            }
            Until(() => host.LastSession!.FilesClosed, "the session's files were never closed");

            Assert.NotNull(host.LastSession!.TraceProblem);
            string summary = host.Summarize(directory);
            Assert.Contains("The record of this test is incomplete", summary);
            Assert.Contains("incomplete", File.ReadAllText(Path.Combine(directory, "answers.txt")));
        }

        [Fact]
        public async Task A_whole_trace_is_not_remarked_on()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, ShowThenWait);
            string directory;
            using (var session = Start(host))
            {
                directory = session.Directory;
                await session.Runner.StartAsync();
            }
            Until(() => host.LastSession!.FilesClosed, "the session's files were never closed");

            Assert.Null(host.LastSession!.TraceProblem);
            Assert.DoesNotContain("incomplete", host.Summarize(directory));
            Assert.DoesNotContain("Record:", File.ReadAllText(Path.Combine(directory, "answers.txt")));
        }

        // ── A trace that was already running ─────────────────────────────

        [Fact]
        public async Task With_a_trace_already_running_the_session_is_recorded_into_it_and_the_folder_says_where()
        {
            string developer = Path.Combine(_root, "developer-trace");
            HidTrace.StartFromEnvironment(developer);
            var running = HidTrace.Session;
            Assert.NotNull(running);
            // The plugin's own transport, built while the trace was on, is what opens its file.
            using (var transport = new FanatecTransport())
            {
                Until(() => running!.Path != null, "the developer's trace never opened its file");

                var bench = Bench.WithWheel(Gt3);
                var host = Host(bench, ShowThenWait);
                string directory;
                using (var session = Start(host))
                {
                    directory = session.Directory;
                    await session.Runner.StartAsync();
                }
                Until(() => !bench.Plugin.HardwareTestActive, "the base was not handed back");

                // No second trace was started, and the one running was left running.
                Assert.Empty(Directory.GetFiles(directory, "*.jsonl"));
                Assert.Same(running, HidTrace.Session);
                // The note names the file and not where it is: a path on this
                // PC can hold an account name, and the folder is sent on.
                string note = File.ReadAllText(Path.Combine(directory, "trace-location.txt"));
                Assert.Contains(Path.GetFileName(running!.Path!), note);
                Assert.DoesNotContain(Path.GetDirectoryName(running.Path!)!, note);
                Assert.DoesNotContain(Path.GetTempPath().TrimEnd('\\'), note);
                Assert.DoesNotContain(Environment.UserName, note, StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(Path.Combine(directory, "answers.txt")));
            }

            Assert.True(HidTrace.Stop(Wait));
            var lines = TraceSessionTests.Lines(File.ReadAllText(running!.Path!));
            var session1 = Assert.Single(lines.Where(l => (string?)l["name"] == "lab.session"));
            Assert.Equal("probe", (string?)session1["fields"]!["scenario"]);
            Assert.Equal("plugin", (string?)session1["fields"]!["labHost"]);
            Assert.Contains(lines, l => (string?)l["name"] == "step.start");
            Assert.Contains(lines, l => (string?)l["name"] == "lab.done");
        }
    }
}
