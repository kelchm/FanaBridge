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
            HardwareTestNotices.Take();
        }

        public void Dispose()
        {
            HidTrace.ResetForTest();
            HardwareTestNotices.Take();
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

        // Holds the session's own thread in a step that is not a send: a job
        // of the host's, queued on the rig, that does not come back until
        // released. Where a rig thread is when it is "still in a step" and
        // nothing of its is on its way to the connection.
        private static Task<StepResult> HoldInAStep(PluginLabSession hosted, ManualResetEventSlim held, ManualResetEventSlim release) =>
            hosted.Rig.RunAsync(connected =>
            {
                held.Set();
                release.Wait(Wait);
                return StepResult.Success();
            }, CancellationToken.None, 60000);

        private static void Click(System.Windows.Window window, string button) =>
            FanaBridge.Tests.Lab.UI.Sta.Do(() => ((System.Windows.Controls.Button)window.FindName(button)).RaiseEvent(
                new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)));

        private static bool Showing(System.Windows.Window window, string panel) =>
            ((System.Windows.FrameworkElement)window.FindName(panel)).Visibility == System.Windows.Visibility.Visible;

        private static string SummaryOf(System.Windows.Window window) =>
            ((System.Windows.Controls.TextBox)window.FindName("SummaryText")).Text;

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
            // The Podium DD's own display, and the rim's white LED. Adding another is a deliberate edit here.
            Assert.Equal(new[] { "probe-podium-dd-base-display.json", "probe-rim-white-led.json" }, bundled.Select(e => e.Name).ToArray());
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

        // ── Which wheelbase a test is for ───────────────────────────────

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

            Assert.Equal("This test requires a Podium DD1 or Podium DD2. Connected: ClubSport DD+.", why);
            // Refused again at Start, whatever the list showed, and before anything is lent.
            var refused = Assert.Throws<LabRefusal>(() => Start(host));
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

            Assert.StartsWith("This test requires a Podium DD1 or Podium DD2. No wheelbase detected", why);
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
            var scenario = Bundled("probe-podium-dd-base-display");

            Assert.Equal(new[] { "PDD1", "PDD1_PS4", "PDD2" }, scenario.Wheelbases);
            var host = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root, anyBase: false);
            Assert.Equal(
                "This test requires a Podium DD1, Podium DD1 (PS4), or Podium DD2. Connected: ClubSport DD+.",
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
            Assert.Contains("FanaBridge pauses its wheel LED and display output", host.StartNotice);
            Assert.Contains("Don't run while driving", host.StartNotice);
            // Where the raw results are kept is shown at the end; the zip goes where the tester chooses.
            Assert.DoesNotContain(_root, host.StartNotice);
            foreach (string text in new[] { words.WindowTitle, words.Heading, words.Intro, words.StopQuestion, words.CompleteTitle, words.StoppedTitle, host.StartNotice })
            {
                Assert.DoesNotContain("Standalone", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("SimHub is closed", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Hardware Lab", text, StringComparison.OrdinalIgnoreCase);
            }
        }

        // ── What a tester reads ──────────────────────────────────────────

        // What FanaBridge does to the wheel around a test is said as it is:
        // it pauses its output and resumes it. Not that lights go out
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
                words.GettingReady, words.ZipNotShown,
                PluginLabHost.GateLeftOff, PluginLabHost.GateLeftOffAtShutdown, PluginLabHost.StillFinishing, PluginLabHost.StillFinishingBeforeStart,
                PluginLabHost.WhatTheFolderHolds, PluginLabHost.WhatTheFolderHoldsWithoutItsTrace, PluginLabHost.RetryThenStop, idle, busy,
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
                // The wheel is not back "when the test ends": the test can
                // still be tidying up, or closing its files, after that.
                Assert.DoesNotContain("when the test ends", text);
                // What is still going on is not known, so it is not named.
                Assert.DoesNotContain("A step was still running", text);
                Assert.DoesNotContain("finishing a step", text);
            }
            Assert.Contains("pauses its wheel LED and display output while the test runs, then resumes", host.StartNotice);
            Assert.Equal("FanaBridge resumes its wheel output once the test finishes with the wheelbase.", PluginLabHost.ResumesOnceFinished);
            Assert.Contains(PluginLabHost.ResumesOnceFinished, words.StopQuestion);
            Assert.Contains(PluginLabHost.ResumesOnceFinished, PluginLabHost.StillFinishing);
            Assert.Contains(PluginLabHost.ResumesOnceFinished,
                FanaBridge.UI.Settings.SettingsControl.HardwareTestWindowFailed);
            Assert.StartsWith("Next steps:\n1. Click \"" + words.ZipButton + "\"", idle);
            Assert.Contains("FanaBridge has resumed its wheel output.", idle);
            Assert.DoesNotContain(PluginLabHost.ResumesOnceFinished, idle);
            Assert.Contains(PluginLabHost.ResumesOnceFinished, busy);
            Assert.DoesNotContain("has resumed", busy);
            Assert.Contains(PluginLabHost.WhatTheFolderHolds, idle);

            // A plugin that is shutting down takes nothing back, and says nothing of the kind.
            bench.Plugin.LendToHardwareTest();
            host.EndForTeardown();
            string goingAway = host.Summarize(_root);
            Assert.DoesNotContain("resume", goingAway);
            Assert.StartsWith("Next steps:", goingAway);
        }

        // What went wrong when a start fails, or a zip cannot be saved, is
        // the system's own text: a developer's, and it can hold a path on
        // this PC. The tester is told what to do; the text goes to the log.
        [Fact]
        public void An_errors_own_text_is_kept_for_the_log()
        {
            var host = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root, anyBase: false);
            var words = host.Wording;
            var error = new UnauthorizedAccessException(@"Access to the path 'C:\Users\someone\Documents\FanaBridge' is denied.");

            Assert.Equal("The test couldn't start. This test is for a Podium DD2.", words.StartFailure(new LabRefusal("This test is for a Podium DD2.")));
            foreach (string told in new[] { words.StartFailure(error), words.ZipFailed(error) })
            {
                Assert.DoesNotContain("someone", told);
                Assert.DoesNotContain("Access to the path", told);
                Assert.Contains("SimHub's log", told);
            }
            Assert.StartsWith("The test couldn't start. ", words.StartFailure(error));
            Assert.StartsWith("Couldn't save the zip.", words.ZipFailed(error));
        }

        // An automated step in a bundled test has no words of its own, so the
        // window makes some. They are a tester's: no output names, no "raw".
        [Fact]
        public void Steps_that_run_by_themselves_are_described_in_a_testers_words()
        {
            var words = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root, anyBase: false).Wording;
            foreach (var step in BundledScenarios.Load().SelectMany(e => e.Scenario!.Steps).Where(s => !s.IsHuman))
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
            Assert.Equal("Sending command to your wheelbase…", words.StepProgress(new Step { Type = StepType.Set, Output = "raw" }));
            Assert.False(words.ShowStepResults);
        }

        private static readonly Step Sending = new Step { Type = StepType.Set, Id = "send", Output = "raw" };
        private static readonly Step OnlyWaiting = new Step { Type = StepType.Wait, Id = "wait", Ms = 10 };

        [Theory]
        [InlineData(StepFailureKind.BaseNotConnected, "The base is not connected.")]
        [InlineData(StepFailureKind.AnotherBase, "The base is not connected: the one on the connection is not the one the session started on.")]
        [InlineData(StepFailureKind.BaseNotIdentified, "The base is not connected: the one on the connection has not yet said which it is.")]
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

            string told = host.Wording.FailureText(Sending, kind, runnersOwn);

            Assert.True(told.Contains("press R") || told.Contains("Press R"), "it does not say what to do next: " + told);
            Assert.DoesNotContain("transport", told, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("see the trace", told);
            Assert.DoesNotContain("rung", told);
            // The runner's own message is a developer's, whatever the failure: it is in the trace.
            Assert.DoesNotContain(runnersOwn, told);
            Assert.DoesNotContain("(", told);
        }

        // The test's first instruction says what to do when a step fails:
        // Retry once, then stop and send what there is. The failure says the
        // same, and Skip is not on offer for a step that sends a command:
        // the question after it begins "Turned ITM off", and a tester
        // who skipped the command would be answering about nothing.
        [Fact]
        public void A_failed_step_that_sends_a_command_offers_retry_then_stopping_and_never_skip()
        {
            var words = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root, anyBase: false).Wording;
            var sends = new[]
            {
                Sending,
                new Step { Type = StepType.Set, Id = "page", Output = "itm" },
                new Step { Type = StepType.Blank, Id = "blank", Output = "all" },
                new Step { Type = StepType.ReadIdentity, Id = "who" },
            };
            var kinds = new[] { StepFailureKind.NotDelivered, StepFailureKind.TimedOut, StepFailureKind.ItmNotConfirmed, StepFailureKind.Other };

            foreach (var step in sends)
            {
                Assert.False(words.CanSkip(step), step.Id + " can be skipped");
                foreach (var kind in kinds)
                {
                    string told = words.FailureText(step, kind, "x");
                    Assert.DoesNotContain("S to skip", told);
                    Assert.DoesNotContain("skip it", told);
                    Assert.Contains("Press R to retry. If it fails again, press Esc to stop and send what you have", told);
                    Assert.Contains("can't be skipped", told);
                }
            }

            // A step that only waits changes nothing the next question asks about.
            Assert.True(words.CanSkip(OnlyWaiting));
            Assert.Contains("S to skip it", words.FailureText(OnlyWaiting, StepFailureKind.TimedOut, "x"));

            // Every step of a bundled test that can fail is one that sends, and
            // the start screen says what to do then, before the first of them.
            // The Podium DD test has two versions of that screen: for a person
            // who had ITM on before the test, and for one who had it off.
            foreach (var entry in BundledScenarios.Load())
            {
                var steps = entry.Scenario!.Steps;
                bool Sends(Step st) => st.Type == StepType.Set || st.Type == StepType.Blank || st.Type == StepType.ReadIdentity;
                var starts = steps.TakeWhile(st => !Sends(st)).Where(st => st.Type == StepType.Instruct && st.Id.StartsWith("start", StringComparison.Ordinal)).ToList();
                Assert.Equal(entry.Name == "probe-podium-dd-base-display.json" ? 2 : 1, starts.Count);
                Assert.All(starts, st => Assert.Contains("If a step fails, press Retry once. If it still fails, press Stop (Esc) and send what you have.", st.Detail));
                Assert.All(steps.Where(Sends), st => Assert.False(words.CanSkip(st)));
            }
        }

        // The waits inside a raw step hold the rig's thread and cannot be
        // cancelled, and stopping a test waits three seconds for that thread.
        [Fact]
        public void No_bundled_step_holds_the_rig_for_long()
        {
            foreach (var step in BundledScenarios.Load().SelectMany(e => e.Scenario!.Steps).Where(s => s.Output == "raw"))
            {
                int waits = step.Hex!.Split('|').Select(p => p.Trim()).Where(p => p.StartsWith("wait ", StringComparison.Ordinal)).Sum(p => int.Parse(p.Substring(5)));
                Assert.True(waits <= 1000, step.Id + " waits " + waits + " ms");
            }
        }

        private static Scenario Bundled(string name) =>
            BundledScenarios.Load().Single(e => e.Name == name + ".json").Scenario!;

        // The white LED test ends by putting the light back to how the wheel
        // powers on, then on if the tester saw it on before the test: a wheel
        // that saves the light's state would otherwise have lost it.
        [Fact]
        public void The_white_light_test_puts_the_light_back()
        {
            var steps = Bundled("probe-rim-white-led").Steps;
            string LastSent(string rest, string before) => steps.Skip(steps.FindIndex(s => s.Id == "saved") + 1)
                .Where(s => s.When == null || (s.When.Is != null) == ((s.When.Is ?? s.When.Not) == (s.When.Answer == "rest.white" ? rest : before)))
                .Last().Hex!;

            // What is sent depends on this answer, so it is one or the other.
            Assert.Equal(new[] { "On", "Off" }, steps.Single(s => s.Id == "rest").Questions.Single().AllAnswers);
            Assert.Equal("01 F8 09 02 01 00 00 00", LastSent(rest: "On", before: "No"));
            Assert.Equal("01 F8 09 02 00 00 00 00", LastSent(rest: "Off", before: "No"));
            Assert.Equal("01 F8 09 02 00 00 00 00", LastSent(rest: "Off", before: "Didn't notice"));
            Assert.Equal("01 F8 09 02 01 00 00 00", LastSent(rest: "Off", before: "Yes"));
            Assert.DoesNotContain(steps, s => s.AllowPersistent == true);
        }

        // The Podium DD test leaves ITM on. A tester who had it off is told before the
        // first command and again at the end, with where to turn it off.
        [Fact]
        public void A_tester_who_had_ITM_off_is_told_twice_that_the_test_leaves_it_on()
        {
            var steps = Bundled("probe-podium-dd-base-display").Steps;
            var start = steps.Single(s => s.Id == "startWasOff");
            var end = steps.Last();

            Assert.Equal("wasOff", end.Id);
            Assert.True(steps.IndexOf(start) < steps.FindIndex(s => s.Type == StepType.Set));
            Assert.StartsWith("Heads up: this test leaves ITM turned on — even if you stop early or power-cycle the wheelbase.", start.Detail);
            Assert.StartsWith("Remember to turn ITM back off", end.Text);
            foreach (var step in new[] { start, end })
            {
                Assert.Equal("setup.itm", step.When!.Answer);
                Assert.Equal("Off", step.When.Is);
                Assert.Contains("the ITM switch in the Fanatec App or the Screen tab in FanaBridge", step.Detail);
            }
            Assert.Contains("It leaves ITM turned on even if you stop early.", steps.Single(s => s.Id == "start").Detail);
        }

        // What is known is what is said: that part of a command did not
        // arrive, not that the wheelbase "did not take a command"; that the
        // page could not be confirmed, not that the display "did not answer".
        [Fact]
        public void A_failure_says_what_is_known_and_no_more()
        {
            var words = new PluginLabHost(Bench.WithWheel(Gt3).Plugin, _root, anyBase: false).Wording;

            string notDelivered = words.FailureText(Sending, StepFailureKind.NotDelivered, "x");
            string notConfirmed = words.FailureText(Sending, StepFailureKind.ItmNotConfirmed, "x");

            Assert.StartsWith("Part of this command didn't reach the wheelbase.", notDelivered);
            Assert.DoesNotContain("take a command", notDelivered);
            Assert.StartsWith("Couldn't confirm that the display updated as requested.", notConfirmed);
            Assert.DoesNotContain("answer", notConfirmed);
        }

        // Why a step failed is what the step found when it came to send, not
        // how things stand when the failure is read: by then the base it
        // could not send to may be back, or another may have turned up.
        [Fact]
        public async Task A_step_that_fails_because_another_base_is_connected_says_so_even_once_its_own_is_back()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            using (var session = Start(host))
            {
                await session.Runner.StartAsync();
                Until(() => session.Host.Status.Ok == true, "the session never saw the base");
                string home = bench.Wire.Path!;
                bench.Wire.Path = "another port";
                Until(() => session.Host.Status.Ok == false, "the session never noticed the base had changed");
                await session.Runner.DoneAsync();
                Assert.Equal(RunnerState.Failed, session.Runner.State);
                Assert.Equal(StepFailureKind.AnotherBase, session.Runner.LastFailure);

                bench.Wire.Path = home;
                Until(() => session.Host.Status.Ok == true, "the session never saw its base come back");
                string told = host.Wording.FailureText(session.Runner.Current!, session.Runner.LastFailure, session.Runner.LastError!);

                Assert.StartsWith("A different wheelbase was detected — this test only sends commands to the one it started on.", told);
                Assert.Contains("press R", told);
                session.Runner.Abort();
            }
        }

        [Fact]
        public async Task A_step_that_fails_because_the_base_had_gone_says_so_even_once_another_has_turned_up()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            using (var session = Start(host))
            {
                await session.Runner.StartAsync();
                Until(() => session.Host.Status.Ok == true, "the session never saw the base");
                bench.Wire.Connected = false;
                Until(() => session.Host.Status.Text == "Wheelbase not connected", "the session never noticed the base had gone");
                await session.Runner.DoneAsync();
                Assert.Equal(RunnerState.Failed, session.Runner.State);
                Assert.Equal(StepFailureKind.BaseNotConnected, session.Runner.LastFailure);

                bench.Wire.Path = "another port";
                bench.Wire.Connected = true;
                Until(() => session.Host.Status.Text.StartsWith("Different wheelbase", StringComparison.Ordinal), "the session never saw the other base");
                string told = host.Wording.FailureText(session.Runner.Current!, session.Runner.LastFailure, session.Runner.LastError!);

                Assert.StartsWith("The wheelbase wasn't connected when this step ran.", told);
                Assert.DoesNotContain("different wheelbase", told);
                session.Runner.Abort();
            }
        }

        // Asks the base which steering wheel is fitted, and gives up after
        // two seconds without an answer.
        private const string AskWhichWheelThenWait =
            "{\"id\":\"probe\",\"title\":\"A probe\",\"mode\":\"standalone\",\"steps\":[" +
            "{\"type\":\"readIdentity\",\"id\":\"who\",\"timeoutMs\":2000}," +
            "{\"type\":\"instruct\",\"id\":\"end\",\"text\":\"Finish\"}]}";

        // A step can send its command and lose the base before the answer.
        // It then runs out of time with the base away, and was told the
        // base "was not connected when this step came to send to it",
        // which it was. What is said is what is known: the base was not
        // there when the step ran out of time.
        [Fact]
        public async Task A_step_that_sent_its_command_and_then_lost_the_base_is_not_told_the_base_was_away_when_it_came_to_send()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, AskWhichWheelThenWait);
            using (var session = Start(host))
            {
                int rig = Hosted(session).RigThreadId;
                var start = session.Runner.StartAsync();
                Until(() => bench.Wire.Sent().Any(r => r.Thread == rig && r.Hex.StartsWith("FF0802", StringComparison.Ordinal)),
                    "the step never asked the base");
                bench.Wire.Connected = false;   // asked, and the base goes before it answers
                await start;
                Assert.Equal(RunnerState.Failed, session.Runner.State);
                Assert.Equal(StepFailureKind.TimedOutWaitingForBase, session.Runner.LastFailure);

                string told = host.Wording.FailureText(session.Runner.Current!, session.Runner.LastFailure, session.Runner.LastError!);

                Assert.StartsWith("The wheelbase wasn't connected when this step timed out.", told);
                Assert.DoesNotContain("when this step ran", told);
                Assert.Contains("press R", told);
                session.Runner.Abort();
            }
        }

        [Fact]
        public async Task The_connection_line_names_a_converter_and_not_the_product_string_it_borrows()
        {
            var bench = Bench.WithWheel(Gt3);
            bench.Wire.Srm.Enqueue(new byte[] { 0xFF, 0xDD, 0x07, 0x20, 0x0F, 0x0B, 0x00, 0x00 });
            Assert.True(bench.Wheelbase.UpdateIdentity());
            var host = new PluginLabHost(bench.Plugin, _root, anyBase: true, scenarios: () => Host(bench, GateOffThenShow).Scenarios());
            using (var session = Start(host))
            {
                await session.Runner.StartAsync();
                Until(() => session.Host.Status.Ok == true, "the session never saw the kit");
                Assert.StartsWith("SRM Conversion Kit · ", session.Host.Status.Text);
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
                Assert.Equal("Wheelbase not connected", session.Host.Status.Text);
                session.Runner.Abort();
            }

            // The rig's remarks ("sending gate-on (FF 05 02 01)") are for SimHub's log, not for the window.
            Assert.Empty(logged);
        }

        // ── Where results go ─────────────────────────────────────────────

        [Fact]
        public void Results_go_under_simhubs_plugins_data_when_it_can_be_written_to()
        {
            string simHub = Path.Combine(_root, "SimHub"), local = Path.Combine(_root, "Local");

            string root = PluginLabHost.ResolveSessionRoot(simHub, local, PluginLabHost.CanKeepFilesIn);

            Assert.Equal(Path.Combine(simHub, "PluginsData", "FanaBridge", "Hardware tests"), root);
            Assert.True(Directory.Exists(root));
            Assert.Empty(Directory.GetFiles(root));   // the write test leaves nothing
            Assert.False(Directory.Exists(local));
        }

        // SimHub's folder is where SimHub's own assembly was loaded from: an
        // absolute path, whatever the working directory is.
        [Fact]
        public void Simhubs_folder_is_where_its_assemblies_load_from_not_the_working_directory()
        {
            string? folder = PluginLabHost.SimHubFolder();

            Assert.NotNull(folder);
            Assert.True(Path.IsPathRooted(folder));
            Assert.True(File.Exists(Path.Combine(folder!, "SimHub.Plugins.dll")));
        }

        // No SimHub folder, or one given as a relative path, would put the
        // results under wherever SimHub was started from.
        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("SimHub")]
        [InlineData("C:SimHub")]
        public void Without_a_real_simhub_folder_results_go_under_local_application_data_and_never_to_a_relative_path(string? simHub)
        {
            string local = Path.Combine(_root, "Local");

            string root = PluginLabHost.ResolveSessionRoot(simHub, local, PluginLabHost.CanKeepFilesIn);

            Assert.Equal(Path.Combine(local, "FanaBridge", "Hardware tests"), root);
            Assert.True(Path.IsPathRooted(root));
        }

        [Fact]
        public void When_simhubs_folder_cannot_be_written_to_results_go_under_local_application_data()
        {
            // A file where PluginsData should be: nothing can be made inside it.
            string simHub = Path.Combine(_root, "SimHub");
            Directory.CreateDirectory(simHub);
            File.WriteAllText(Path.Combine(simHub, "PluginsData"), "not a folder");
            string local = Path.Combine(_root, "Local");

            Assert.False(PluginLabHost.CanKeepFilesIn(Path.Combine(simHub, "PluginsData", "FanaBridge", "Hardware tests")));
            string root = PluginLabHost.ResolveSessionRoot(simHub, local, PluginLabHost.CanKeepFilesIn);

            Assert.Equal(Path.Combine(local, "FanaBridge", "Hardware tests"), root);
        }

        [Fact]
        public void With_neither_folder_usable_results_still_have_somewhere_real_to_go()
        {
            var asked = new List<string>();
            string root = PluginLabHost.ResolveSessionRoot(Path.Combine(_root, "SimHub"), Path.Combine(_root, "Local"), r => { asked.Add(r); return false; });

            Assert.Equal(new[]
            {
                Path.Combine(_root, "SimHub", "PluginsData", "FanaBridge", "Hardware tests"),
                Path.Combine(_root, "Local", "FanaBridge", "Hardware tests"),
            }, asked);
            Assert.True(Path.IsPathRooted(root));
            Assert.Equal(Path.Combine(Path.GetTempPath(), "FanaBridge", "Hardware tests"), root);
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
            Assert.Contains("Wheelbase:  Test base · CSLSWGT3", answers);
            // The window was closed on the last step without pressing Done.
            // The tester's steps counted as the window counts them, then all of them.
            Assert.Contains("stopped before the end, 2 of 2 tester steps and 4 of 4 steps in all started", answers);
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
            Assert.Throws<LabRefusal>(() => Start(host));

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
        // its step ends, can send nothing more. The rig thread is held in a
        // step that is not a send, so nothing of its is on its way.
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

            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var step = HoldInAStep(hosted, held, release);
                Assert.True(held.Wait(Wait));
                int mark = bench.Wire.Count;

                Assert.False(host.EndForTeardown());

                // The gate-on, from the thread that is tearing down, while the connection is open.
                var settled = bench.Wire.Sent().Skip(mark).ToArray();
                Assert.Equal(new[] { GateOn }, bench.Wire.Since(mark));
                Assert.Equal(Environment.CurrentManagedThreadId, settled[0].Thread);
                Assert.False(hosted.Rig.GateLeftOff);
                Assert.False(hosted.Ended);
                Assert.Equal(0, HardwareTestNotices.Count);

                // The step ends. The exit rules behind it reach nothing, and
                // the gate-on is not sent again.
                release.Set();
                Until(() => hosted.Ended, "the rig thread never finished");
                try { await step; } catch (OperationCanceledException) { }

                Assert.Empty(bench.Wire.Since(mark + 1));
                Assert.Single(bench.Wire.Since(0), r => r == GateOn);
            }
        }

        // The rig thread can be stopped with a gate-off already let in and
        // not yet written: between the guard's check and the connection.
        // Teardown's wait for it runs out. A gate-on sent now would land
        // ahead of the gate-off and leave ITM off with everything saying it
        // is on, so none is sent, ITM is not said to be on, the log and the
        // settings page say what happened, and teardown goes on.
        [Fact]
        public async Task Teardown_with_a_gate_off_let_in_and_not_yet_written_sends_no_gate_on_ahead_of_it_and_does_not_say_itm_is_on()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            var hosted = Hosted(session);
            hosted.TeardownTimeoutMs = 200;

            using (var sending = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                bench.Wire.BeforeSend = report =>
                {
                    if (Environment.CurrentManagedThreadId != hosted.RigThreadId) return;
                    if (!report.Hex.StartsWith("FF050200", StringComparison.Ordinal)) return;   // not the hand-over's blank
                    sending.Set();
                    release.Wait(Wait);
                };
                var start = session.Runner.StartAsync();   // the first step is the gate-off: let in, and held before it is written
                Assert.True(sending.Wait(Wait));
                int mark = bench.Wire.Count;

                var watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.False(host.EndForTeardown());
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "teardown waited " + watch.Elapsed);

                Assert.Empty(bench.Wire.Since(mark));        // no gate-on ahead of the gate-off
                Assert.True(hosted.Rig.GateLeftOff);          // and ITM is not said to be on
                var notice = Assert.Single(HardwareTestNotices.Take());
                Assert.Equal(PluginLabHost.GateLeftOffTitle, notice.Title);
                Assert.Equal(PluginLabHost.GateLeftOffAtShutdown, notice.Message);

                release.Set();
                Until(() => hosted.Ended, "the rig thread never finished");
                bench.Wire.BeforeSend = null;
                await start;

                // The gate-off landed, and nothing follows it: the rig is sealed.
                Assert.Equal(new[] { GateOff }, bench.Wire.Since(mark));
                Assert.True(hosted.Rig.GateLeftOff);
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

            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var step = HoldInAStep(hosted, held, release);
                Assert.True(held.Wait(Wait));

                bench.Plugin.FinalizePlugin();

                // A closed transport records nothing, so this is what the base saw last.
                Assert.False(bench.Wire.Connected);
                Assert.Equal(GateOn, bench.Wire.Since(0).Last());

                release.Set();
                Until(() => hosted.Ended, "the rig thread never finished");
                try { await step; } catch (OperationCanceledException) { }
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
            Assert.Equal("ITM was left off", session.Problem!.Title);

            bench.Wire.Connected = true;
            int mark = bench.Wire.Count;
            Assert.True(host.EndForTeardown());

            Assert.Empty(bench.Wire.Since(mark));
        }

        // Teardown marks the session as its own, tells the window to close,
        // and then ends the session itself. The window's close can get to
        // the session first and end it. That close says nothing and hands
        // nothing back, because teardown owns the session; and teardown,
        // finding the session over, used to leave it alone. Nobody then
        // switched ITM back on, and nobody said it was off. The base is
        // gone while the session ends here, so its own exit rules cannot
        // switch ITM back on, and is back by the time teardown gets to it.
        [Fact]
        public async Task A_session_the_window_ended_after_teardown_began_still_has_its_itm_switched_back_on_by_teardown()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            var hosted = Hosted(session);
            await session.Runner.StartAsync();
            Until(() => session.Host.Status.Ok == true, "the session never saw the base");
            bench.Wire.Connected = false;
            Until(() => session.Host.Status.Ok == false, "the session never noticed the base had gone");

            hosted.MarkForTeardown();   // teardown has begun,
            session.Runner.Abort();     // and the close it posted to the window gets to the session first
            session.Dispose();
            Until(() => hosted.Ended, "the rig thread never finished");
            Assert.Null(session.Problem);
            Assert.True(hosted.Rig.GateLeftOff);

            bench.Wire.Connected = true;
            int mark = bench.Wire.Count;
            Assert.True(host.EndForTeardown());

            Assert.Equal(new[] { GateOn }, bench.Wire.Since(mark));
            Assert.False(hosted.Rig.GateLeftOff);
            Assert.Equal(0, HardwareTestNotices.Count);
        }

        // The same with the base still gone when teardown gets to it: ITM
        // stays off, and the person is told by the settings page.
        [Fact]
        public async Task A_session_the_window_ended_after_teardown_began_that_left_itm_off_leaves_the_notice_for_the_settings_page()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            var hosted = Hosted(session);
            await session.Runner.StartAsync();
            Until(() => session.Host.Status.Ok == true, "the session never saw the base");
            bench.Wire.Connected = false;
            Until(() => session.Host.Status.Ok == false, "the session never noticed the base had gone");

            hosted.MarkForTeardown();
            session.Runner.Abort();
            session.Dispose();
            Until(() => hosted.Ended, "the rig thread never finished");
            Assert.Null(session.Problem);
            Assert.Equal(0, HardwareTestNotices.Count);

            Assert.True(host.EndForTeardown());

            var notice = Assert.Single(HardwareTestNotices.Take());
            Assert.Equal(PluginLabHost.GateLeftOffTitle, notice.Title);
            Assert.Equal(PluginLabHost.GateLeftOffAtShutdown, notice.Message);
        }

        // ── ITM left off, and when the person hears of it ────────────────

        // Runs the test in its window (built, never shown) to the point where
        // the person has stopped it with its "show" step still being sent:
        // the finished screen is up, saying only that the test is still
        // finishing, and the session's thread is held until released.
        private void StoppedInTheMiddleOfAStep(Bench bench, PluginLabHost host, ManualResetEventSlim release, List<string> told,
            Action<FanaBridge.Lab.UI.RunnerWindow, PluginLabSession> then)
        {
            FanaBridge.Tests.Lab.UI.Sta.Run(() =>
            {
                host.Show(null, window =>
                {
                    window.TellForTest = (text, caption, error) => { lock (told) told.Add(caption); };
                    window.AskForTest = (text, caption) => true;
                    Click(window, "StartButton");
                    var done = (System.Windows.Controls.Button)window.FindName("DoneButton");
                    FanaBridge.Tests.Lab.UI.Sta.Pump(() =>
                        Showing(window, "RunPanel") && done.Visibility == System.Windows.Visibility.Visible && done.IsEnabled
                        && bench.Wire.Since(0).Contains(GateOff));
                    var hosted = host.LastSession!;
                    hosted.StopTimeoutMs = 200;

                    // Not disposed: the session's thread signals it again on its way out.
                    var sending = new ManualResetEventSlim();
                    bench.Wire.BeforeSend = _ =>
                    {
                        if (Environment.CurrentManagedThreadId != hosted.RigThreadId) return;
                        sending.Set();
                        release.Wait(Wait);
                    };
                    Click(window, "DoneButton");   // the instruction is done: the next step's send hangs
                    Assert.True(sending.Wait(Wait));
                    Click(window, "AbortButton");      // stopped, and yes
                    FanaBridge.Tests.Lab.UI.Sta.Pump(() => Showing(window, "DonePanel"));

                    Assert.True(Showing(window, "DonePanel"));
                    lock (told) Assert.Equal(new[] { "The test is still finishing" }, told.ToArray());
                    Assert.False(hosted.Ended);
                    Assert.DoesNotContain(PluginLabHost.GateLeftOffTitle, SummaryOf(window));
                    then(window, hosted);
                    return null;
                });
            });
        }

        // A test stopped in the middle of a step says only that it is still
        // finishing, and its finished screen is filled then, and again when
        // its files are closed and the zip can be saved. Whether ITM was left
        // off is known only after that, once the base has been handed back.
        // The session's thread is held there, with the screen already filled
        // twice: the finished screen says it when it becomes known all the
        // same, with the window still on it.
        [Fact]
        public void A_test_that_ends_late_with_itm_off_says_so_on_the_finished_screen_as_soon_as_it_is_known()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var told = new List<string>();
            using (var release = new ManualResetEventSlim())
            {
                StoppedInTheMiddleOfAStep(bench, host, release, told, (window, hosted) =>
                {
                    // Not disposed: the plugin can raise the event again after the test.
                    var handedBack = new ManualResetEventSlim();
                    var carryOn = new ManualResetEventSlim();
                    bench.Plugin.StateChanged += () =>
                    {
                        if (Environment.CurrentManagedThreadId != hosted.RigThreadId || bench.Plugin.HardwareTestActive) return;
                        handedBack.Set();
                        carryOn.Wait(Wait);
                    };

                    bench.Wire.Connected = false;   // the base goes before the step ends
                    release.Set();
                    Assert.True(handedBack.Wait(Wait));
                    bench.Wire.BeforeSend = null;

                    // The files are closed and the screen says so. What became of ITM is not known yet.
                    var zip = (System.Windows.Controls.Button)window.FindName("ZipButton");
                    FanaBridge.Tests.Lab.UI.Sta.Pump(() => zip.IsEnabled);
                    Assert.True(zip.IsEnabled);
                    Assert.True(hosted.FilesClosed);
                    Assert.False(hosted.Ended);
                    Assert.DoesNotContain(PluginLabHost.GateLeftOffTitle, SummaryOf(window));

                    carryOn.Set();
                    FanaBridge.Tests.Lab.UI.Sta.Pump(() => SummaryOf(window).StartsWith(PluginLabHost.GateLeftOffTitle, StringComparison.Ordinal));

                    Assert.True(hosted.Ended);
                    Assert.StartsWith(PluginLabHost.GateLeftOffTitle + ". " + PluginLabHost.GateLeftOff, SummaryOf(window));
                });
            }
            // Said where the person was looking, and nowhere else besides.
            Assert.Equal(new[] { "The test is still finishing" }, told.ToArray());
            Assert.Equal(0, HardwareTestNotices.Count);
        }

        // With the window on another screen by then, it is said in a dialog over the window.
        [Fact]
        public void A_test_that_ends_late_with_itm_off_after_the_window_moved_on_says_so_in_a_dialog()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var told = new List<string>();
            var said = new List<string>();
            DateTime started = default;
            using (var release = new ManualResetEventSlim())
            {
                StoppedInTheMiddleOfAStep(bench, host, release, told, (window, hosted) =>
                {
                    started = hosted.StartedAt;
                    window.TellForTest = (text, caption, error) => { lock (told) { told.Add(caption); said.Add(text); } };
                    Click(window, "AnotherButton");   // back to the list
                    bench.Wire.Connected = false;
                    release.Set();
                    FanaBridge.Tests.Lab.UI.Sta.Pump(() => { lock (told) return told.Count > 1; });
                    bench.Wire.BeforeSend = null;
                });
            }
            Assert.Equal(new[] { "The test is still finishing", PluginLabHost.GateLeftOffTitle }, told.ToArray());
            Assert.Equal(0, HardwareTestNotices.Count);

            // The person is back at the list and can have started another
            // test by now: the dialog says which test it is about.
            string text = Assert.Single(said);
            Assert.StartsWith("This is about the hardware test you started at " + started.ToString("t") + ".", text);
            Assert.EndsWith(PluginLabHost.GateLeftOff, text);
        }

        // The window's dispatcher can take the late notice and shut down
        // before it gets to it, as when SimHub is closing. Taken is not
        // told: the notice is kept for the settings page, and for the log.
        [Fact]
        public void A_late_itm_notice_the_window_took_and_never_got_to_is_kept_for_the_settings_page()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var told = new List<string>();
            DateTime started = default;
            using (var release = new ManualResetEventSlim())
            using (var taken = new ManualResetEventSlim())
            {
                StoppedInTheMiddleOfAStep(bench, host, release, told, (window, hosted) =>
                {
                    started = hosted.StartedAt;
                    window.Dispatcher.Hooks.OperationPosted += (s, e) =>
                    {
                        if (Environment.CurrentManagedThreadId == hosted.RigThreadId) taken.Set();
                    };
                    bench.Wire.Connected = false;
                    release.Set();
                    // The window's thread is busy here, so nothing it is handed runs.
                    Assert.True(taken.Wait(Wait));
                    bench.Wire.BeforeSend = null;

                    window.Dispatcher.InvokeShutdown();
                });
            }

            Until(() => HardwareTestNotices.Count == 1, "the notice was lost");
            var notice = Assert.Single(HardwareTestNotices.Take());
            Assert.Equal(PluginLabHost.GateLeftOffTitle, notice.Title);
            Assert.Equal(PluginLabHost.GateLeftOffLateFor(started), notice.Message);
            Assert.Equal(new[] { "The test is still finishing" }, told.ToArray());
        }

        // With the window closed by then, it is kept for the settings page,
        // which shows it as a message as soon as it is able to.
        [Fact]
        public void A_test_that_ends_late_with_itm_off_after_its_window_closed_leaves_the_notice_for_the_settings_page()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var told = new List<string>();
            int raised = 0;
            Action added = () => Interlocked.Increment(ref raised);
            HardwareTestNotices.Added += added;
            try
            {
                using (var release = new ManualResetEventSlim())
                {
                    PluginLabSession? session = null;
                    StoppedInTheMiddleOfAStep(bench, host, release, told, (window, hosted) => session = hosted);
                    // The window has closed, with the test still finishing.
                    Assert.False(session!.Ended);
                    Assert.Equal(0, HardwareTestNotices.Count);

                    bench.Wire.Connected = false;
                    release.Set();
                    Until(() => session.Ended, "the rig thread never finished");
                    bench.Wire.BeforeSend = null;
                    Until(() => HardwareTestNotices.Count == 1, "the notice was lost");
                }
                Assert.Equal(1, Volatile.Read(ref raised));
                var notice = Assert.Single(HardwareTestNotices.Take());
                Assert.Equal(PluginLabHost.GateLeftOffTitle, notice.Title);
                // Read some time later, when another test may have been run: it says which test it is about.
                Assert.Equal(PluginLabHost.GateLeftOffLateFor(host.LastSession!.StartedAt), notice.Message);
                Assert.StartsWith("This is about the hardware test you started at ", notice.Message);
                Assert.Equal(new[] { "The test is still finishing" }, told.ToArray());
            }
            finally
            {
                HardwareTestNotices.Added -= added;
            }
        }

        // A test that ended in good time with ITM back on leaves nothing to say later.
        [Fact]
        public void A_test_that_ends_late_with_itm_back_on_says_nothing_more()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var told = new List<string>();
            using (var release = new ManualResetEventSlim())
            {
                PluginLabSession? session = null;
                StoppedInTheMiddleOfAStep(bench, host, release, told, (window, hosted) => session = hosted);
                release.Set();
                Until(() => session!.Ended, "the rig thread never finished");
                bench.Wire.BeforeSend = null;
                Assert.Equal(GateOn, bench.Wire.Since(0).Last());
            }
            Assert.Equal(0, HardwareTestNotices.Count);
            Assert.Equal(new[] { "The test is still finishing" }, told.ToArray());
        }

        // The host can end a test without asking: its dialog came back with
        // the test still running. Nothing is asked and no dialog is shown,
        // but a test that left ITM off is not passed over in silence.
        [Fact]
        public void A_test_the_host_ended_without_asking_that_left_itm_off_leaves_the_notice_for_the_settings_page()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var told = new List<string>();

            FanaBridge.Tests.Lab.UI.Sta.Run(() =>
            {
                host.Show(null, window =>
                {
                    window.TellForTest = (text, caption, error) => told.Add(caption);
                    window.AskForTest = (text, caption) => throw new InvalidOperationException("nothing should have been asked");
                    Click(window, "StartButton");
                    FanaBridge.Tests.Lab.UI.Sta.Pump(() => Showing(window, "RunPanel") && bench.Wire.Since(0).Contains(GateOff)
                                                           && host.LastSession?.Status.Ok == true);
                    bench.Wire.Connected = false;   // the base goes, with ITM switched off on it
                    FanaBridge.Tests.Lab.UI.Sta.Pump(() => host.LastSession!.Status.Ok == false);
                    return null;                    // the dialog is gone; the test is still running
                });
            });

            Assert.Empty(told);
            Assert.True(host.LastSession!.Ended);
            var notice = Assert.Single(HardwareTestNotices.Take());
            Assert.Equal(PluginLabHost.GateLeftOffTitle, notice.Title);
            Assert.Equal(PluginLabHost.GateLeftOff, notice.Message);
        }

        // Teardown asks nothing and shows nothing. When it cannot switch ITM
        // back on, the log says so, and so does the settings page the next
        // time it is able to: the notices outlive the plugin that left them.
        [Fact]
        public async Task Teardown_that_cannot_switch_itm_back_on_leaves_the_notice_for_the_settings_page()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            await session.Runner.StartAsync();
            Until(() => session.Host.Status.Ok == true, "the session never saw the base");
            bench.Wire.Connected = false;
            Until(() => session.Host.Status.Ok == false, "the session never noticed the base had gone");

            bench.Plugin.FinalizePlugin();

            var notice = Assert.Single(HardwareTestNotices.Take());
            Assert.Equal(PluginLabHost.GateLeftOffTitle, notice.Title);
            Assert.Equal(PluginLabHost.GateLeftOffAtShutdown, notice.Message);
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
                Assert.Throws<LabRefusal>(() => Start(host));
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
            Assert.Contains("Different wheelbase", session.Host.Status.Text);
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
            Assert.Equal("ITM was left off", session.Problem!.Title);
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

        // After any reconnect the base has, for a moment, not yet said which
        // base type it is: the plugin's snapshot is a connected one with no
        // base type. It is the same product in the same place, so it is still
        // the session's base, and a test stopped in that moment switches ITM
        // back on. Treated as a different base, it would be left off on a
        // base that is plugged in.
        [Fact]
        public async Task The_sessions_own_base_reconnecting_and_not_yet_identified_is_still_its_base_and_a_stop_then_switches_itm_back_on()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            var hosted = Hosted(session);
            await session.Runner.StartAsync();
            Until(() => session.Host.Status.Ok == true, "the session never saw the base");
            Assert.True(hosted.Rig.GateLeftOff);

            // The cable is pulled and put back. The plugin's update thread
            // connects again, and the base has not yet reported itself.
            bench.Reconnect();
            Assert.Equal(0, bench.Wheelbase.Snapshot.BaseType);
            Assert.True(hosted.OnTheBaseItStartedOn());
            Until(() => session.Host.Status.Ok == true, "the session did not take its own base back");

            // Stopped in that moment.
            session.Runner.Abort();
            session.Dispose();

            Assert.Equal(GateOn, bench.Wire.Since(0).Last());
            Assert.Null(session.Problem);
            Assert.False(hosted.Rig.GateLeftOff);
        }

        // The same moment at teardown: the gate-on is sent before the connection is closed.
        [Fact]
        public async Task Teardown_while_the_sessions_base_is_reconnected_and_not_yet_identified_switches_itm_back_on()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, GateOffThenShow);
            var session = Start(host);
            await session.Runner.StartAsync();
            Until(() => session.Host.Status.Ok == true, "the session never saw the base");

            bench.Reconnect();
            Assert.True(host.EndForTeardown());

            Assert.Equal(GateOn, bench.Wire.Since(0).Last());
            Assert.False(Hosted(session).Rig.GateLeftOff);
            Assert.Equal(0, HardwareTestNotices.Count);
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
            Assert.Equal(PluginLabHost.GateLeftOffAtShutdown, Assert.Single(HardwareTestNotices.Take()).Message);
        }

        [Fact]
        public void A_base_is_the_same_one_by_product_place_and_type_and_what_was_unknown_at_the_start_is_learned()
        {
            var bench = Bench.WithWheel(Gt3);
            var identity = BaseIdentity.Of(bench.Wheelbase);
            Assert.True(identity.Reachable);
            Assert.Equal("CSDDPlus", identity.StartedOn.BaseCode);
            Assert.True(identity.IsStill(bench.Wheelbase));

            bench.Wire.Path = "elsewhere";
            Assert.Equal(BaseMatch.Different, identity.Compare(bench.Wheelbase));
            bench.Wire.Path = @"\\?\hid#vid_0eb7&pid_0020&mi_00&col03#port-1";
            Assert.True(identity.IsStill(bench.Wheelbase));

            // Gone is not "a different base", but nothing can be sent to it either.
            bench.Wire.Connected = false;
            Assert.Equal(BaseMatch.NotConnected, identity.Compare(bench.Wheelbase));
            Assert.False(identity.IsStill(bench.Wheelbase));
        }

        [Fact]
        public void A_reconnected_base_that_has_not_yet_said_its_type_is_the_same_one_in_the_same_place_and_a_settled_other_type_never_is()
        {
            var bench = Bench.WithWheel(Gt3);
            var identity = BaseIdentity.Of(bench.Wheelbase);

            bench.Reconnect();
            Assert.Equal(BaseMatch.Same, identity.Compare(bench.Wheelbase));

            // Not yet identified, and somewhere else: another base.
            bench.Wire.Path = "elsewhere";
            Assert.Equal(BaseMatch.Different, identity.Compare(bench.Wheelbase));

            // With no place to go by, it is not known to be the same until it says.
            bench.Wire.Path = null;
            Assert.Equal(BaseMatch.NotYetIdentified, identity.Compare(bench.Wheelbase));
            Assert.False(identity.IsStill(bench.Wheelbase));
            bench.Wire.Path = @"\\?\hid#vid_0eb7&pid_0020&mi_00&col03#port-1";

            // It reports itself, and it is a Podium DD2: a settled, different identity, in the same place or not.
            var other = Bench.Ff08(FanatecDeviceTables.Wheels.First(kv => kv.Value == Gt3).Key);
            other[FanatecIdentity.OffBaseType] = FanatecDeviceTables.Wheelbases.First(kv => kv.Value == "PDD2").Key;
            bench.Attach(other);
            Assert.Equal(BaseMatch.Different, identity.Compare(bench.Wheelbase));
            Assert.False(identity.IsStill(bench.Wheelbase));
        }

        // ── The settings page ────────────────────────────────────────────

        // The link has its own section, under Display Test, and still opens
        // the test window over the settings page, with the plugin's host.
        [Fact]
        public void The_settings_pages_link_opens_the_hardware_test()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, ShowThenWait);
            var opened = new List<string>();
            host.ShowDialogForTest = window =>
            {
                opened.Add(window.Title);
                return false;
            };

            bench.Plugin.Settings = new FanaBridge.Settings.FanatecPluginSettings();   // as Init leaves it

            FanaBridge.Tests.Lab.UI.Sta.Run(() =>
            {
                var page = new FanaBridge.UI.Settings.SettingsControl(bench.Plugin);
                var link = (System.Windows.Documents.Hyperlink)page.FindName("lnkHardwareTest");
                Assert.Contains("pauses its wheel LED and display output", (string)link.ToolTip);
                Assert.Contains("while driving", (string)link.ToolTip);

                link.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
            });

            Assert.Equal(new[] { host.Wording.WindowTitle }, opened);
            Assert.False(bench.Plugin.HardwareTestActive);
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
        // refused before the wheelbase is touched.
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

            var refused = Assert.Throws<LabRefusal>(() => Start(host));

            // Why is the system's own text, for the log.
            Assert.DoesNotContain("the disk is full", refused.Message);
            Assert.Contains("couldn't be created in the results folder", refused.Message);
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
                var failure = await Assert.ThrowsAsync<LabRefusal>(() => Hosted(session).Ready);
                Assert.StartsWith("Something went wrong while preparing your wheelbase for the test.", failure.Message);
                // It failed before anything was blanked, and says so. The error's own text is not shown.
                Assert.EndsWith("Nothing was sent to your wheelbase for the test, and FanaBridge is running as before.", failure.Message);
                Assert.DoesNotContain("trace session", failure.Message);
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

        // A hand-over can fail once FanaBridge has stopped driving the wheel
        // and its blank has begun. "Nothing has changed" would not be true
        // then, and is not said.
        [Fact]
        public async Task A_hand_over_that_fails_once_blanking_had_begun_does_not_say_nothing_has_changed()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, ShowThenWait);

            // Another thread is already let through the pause, so the hand-over's blank cannot be.
            using (((PausableTransport)bench.Plugin.Transport).LetThisThreadThrough())
            {
                var session = Start(host);
                var failure = await Assert.ThrowsAsync<LabRefusal>(() => Hosted(session).Ready);

                Assert.StartsWith("Something went wrong while preparing your wheelbase for the test.", failure.Message);
                Assert.EndsWith("FanaBridge had already paused its wheel output for the test and has now resumed it.", failure.Message);
                Assert.DoesNotContain("Nothing", failure.Message);
                Assert.DoesNotContain("as before", failure.Message);
                Until(() => Hosted(session).Ended, "the rig thread never finished");
                Assert.False(bench.Plugin.HardwareTestActive);
                session.Dispose();
            }
            Assert.StartsWith("The test couldn't start. Something went wrong", host.Wording.StartFailure(new LabRefusal("Something went wrong")));
        }

        // ── Which base the session is for ────────────────────────────────

        private const string ForPodiumThatSends =
            "{\"id\":\"probe\",\"title\":\"For a Podium\",\"mode\":\"standalone\",\"wheelbases\":[\"PDD1\",\"PDD2\"],\"steps\":[" +
            "{\"type\":\"set\",\"id\":\"gate\",\"output\":\"raw\",\"ch\":\"col03\",\"hex\":\"FF 05 02 00\",\"allowPersistent\":true}," +
            "{\"type\":\"instruct\",\"id\":\"first\",\"text\":\"Go\"}]}";

        // The requirement is checked once, against the base the session is
        // for, and the session then sends to that base and no other. A base
        // swapped in while the folder and the trace are being made ready is
        // not the one that was checked: the start is refused before anything
        // is sent to it, FanaBridge's own blank included.
        [Fact]
        public async Task A_base_swapped_in_while_the_test_is_being_set_up_is_never_sent_to()
        {
            var bench = Bench.WithWheel(Gt3, "PDD2");
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, ForPodiumThatSends);
            var prepare = host.PrepareTrace;
            int mark = 0;
            host.PrepareTrace = (directory, header) =>
            {
                // After the requirement was checked, and before the trace is
                // ready: a ClubSport DD+ on another port is what is connected now.
                bench.Wire.Path = @"\\?\hid#vid_0eb7&pid_0020&mi_00&col03#port-2";
                var other = Bench.Ff08(FanatecDeviceTables.Wheels.First(kv => kv.Value == Gt3).Key);
                other[FanatecIdentity.OffBaseType] = FanatecDeviceTables.Wheelbases.First(kv => kv.Value == "CSDDPlus").Key;
                bench.Reconnect();
                bench.Attach(other);
                mark = bench.Wire.Count;
                return prepare(directory, header);
            };

            var session = Start(host);
            var start = session.Runner.StartAsync();
            var failure = await Assert.ThrowsAsync<LabRefusal>(() => Hosted(session).Ready);

            Assert.StartsWith("The connected wheelbase isn't the one that was connected when you pressed Start.", failure.Message);
            Assert.EndsWith("Nothing was sent to your wheelbase for the test, and FanaBridge is running as before.", failure.Message);
            Until(() => Hosted(session).Ended, "the rig thread never finished");
            Assert.False(bench.Plugin.HardwareTestActive);
            // Nothing went to the other base: not the test's gate-off, and not FanaBridge's blank for the test.
            Assert.Empty(bench.Wire.Since(mark));
            session.Dispose();
            await start;
            Assert.Empty(bench.Wire.Since(mark));
        }

        // The requirement is asked of the same look at the connection the
        // session's identity is taken from, at the moment the session opens.
        [Fact]
        public void A_base_that_is_not_one_the_test_is_for_when_the_session_opens_is_refused_there_too()
        {
            var bench = Bench.WithWheel(Gt3, "PDD2");
            var host = Host(bench, ForPodiumThatSends);
            var scenario = host.Scenarios()[0].Scenario!;
            Assert.Null(host.WhyNotNow(scenario));
            string directory = Path.Combine(_root, "opened-by-hand");
            Directory.CreateDirectory(directory);
            var info = new LabSessionInfo(scenario, directory, "", new List<KeyValuePair<string, object?>>());

            // Swapped since the list was shown and Start was pressed.
            var other = Bench.Ff08(FanatecDeviceTables.Wheels.First(kv => kv.Value == Gt3).Key);
            other[FanatecIdentity.OffBaseType] = FanatecDeviceTables.Wheelbases.First(kv => kv.Value == "CSDDPlus").Key;
            bench.Reconnect();
            bench.Attach(other);
            int mark = bench.Wire.Count;

            var refused = Assert.Throws<LabRefusal>(() => host.Open(info, _ => { }));

            Assert.Equal("This test requires a Podium DD1 or Podium DD2. Connected: ClubSport DD+.", refused.Message);
            Assert.Null(host.LastSession);
            Assert.False(bench.Plugin.HardwareTestActive);
            Assert.Empty(bench.Wire.Since(mark));
        }

        // ── A start that is slow, and one that is given up ───────────────

        // A device frame that will not end holds the hand-over. Not for
        // ever: the wait is bounded, and then the start fails, with nothing
        // sent for the test and FanaBridge carrying on.
        [Fact]
        public async Task A_start_held_up_by_a_frame_that_does_not_end_fails_in_bounded_time_with_the_loan_undone()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            bench.Plugin.HandOverWaitMs = 200;
            var host = Host(bench, ShowThenWait);

            using (var drawing = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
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

                var session = Start(host);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var failure = await Assert.ThrowsAsync<LabRefusal>(() => Hosted(session).Ready);

                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "the start waited " + watch.Elapsed);
                Assert.Equal(
                    "FanaBridge was still sending to your wheel and didn't finish in time. " +
                    "Nothing was sent to your wheelbase for the test, and FanaBridge is running as before.", failure.Message);
                Until(() => Hosted(session).Ended, "the rig thread never finished");
                Assert.False(bench.Plugin.HardwareTestActive);
                Assert.DoesNotContain(bench.Wire.Sent(), r => r.Thread == Hosted(session).RigThreadId);

                release.Set();
                frame.Join();
                bench.Wire.BeforeSend = null;
                session.Dispose();
                Assert.Null(session.Problem);
            }
            Assert.Null(host.BeforeStart(host.Scenarios()[0].Scenario!));
        }

        // A start can be given up while the hand-over is still waiting. The
        // session is ended at once as far as the person goes; the base goes
        // back when the hand-over lets go, and nothing of the test's is sent.
        [Fact]
        public async Task A_start_given_up_during_the_hand_over_sends_nothing_of_the_tests_and_gives_the_base_back_when_the_hand_over_lets_go()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, GateOffThenShow);

            using (var drawing = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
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

                var session = Start(host);
                var hosted = Hosted(session);
                hosted.StopTimeoutMs = 200;
                Assert.False(hosted.Ready.IsCompleted);
                Assert.Equal("Preparing wheelbase…", hosted.Status.Text);

                // Given up, as the window's Cancel does it.
                session.Dispose();
                Assert.Equal("The test is still finishing", session.Problem!.Title);
                Assert.False(hosted.Ended);

                release.Set();
                frame.Join();
                bench.Wire.BeforeSend = null;
                Until(() => hosted.Ended, "the rig thread never finished");

                var refused = await Assert.ThrowsAsync<LabRefusal>(() => hosted.Ready);
                Assert.StartsWith("The test was stopped before it began.", refused.Message);
                Assert.False(bench.Plugin.HardwareTestActive);
                // The scenario's first step is a gate-off: it was never sent.
                Assert.DoesNotContain(GateOff, bench.Wire.Since(0));
                Until(() => hosted.FilesClosed, "the session's files were never closed");
                var marks = Trace(session.Directory).Where(l => (string?)l["kind"] == "mark").Select(l => (string?)l["name"]).ToList();
                Assert.Contains("lab.start-cancelled", marks);
                Assert.DoesNotContain("lab.lent", marks);
                Assert.False(File.Exists(Path.Combine(session.Directory, "answers.txt")));
            }
            // FanaBridge has the wheel again, and another test can start.
            int mark = bench.Wire.Count;
            Bench.Frame(device, "5");
            Assert.NotEmpty(Bench.Segments(bench.Wire.Sent().Skip(mark)));
            Assert.Null(host.BeforeStart(host.Scenarios()[0].Scenario!));
        }

        // The hand-over's blank is the state the test starts from. When it
        // did not all arrive, the test did not start clean, and its trace and
        // its record say so: whoever reads the answers has to know.
        [Fact]
        public async Task A_hand_over_whose_blank_did_not_arrive_is_not_recorded_as_a_clean_start()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, ShowThenWait);
            int declining = 1;
            bench.Wire.Decline = _ => Volatile.Read(ref declining) != 0;   // the base takes nothing of the blank

            string directory;
            using (var session = Start(host))
            {
                directory = session.Directory;
                await Hosted(session).Ready;
                Volatile.Write(ref declining, 0);
                await session.Runner.StartAsync();
            }
            Until(() => host.LastSession!.FilesClosed, "the session's files were never closed");

            var lent = Assert.Single(Trace(directory).Where(l => (string?)l["name"] == "lab.lent"));
            Assert.True((bool?)lent["fields"]!["blanked"]);
            Assert.True((int?)lent["fields"]!["blankReports"] > 0);
            Assert.Equal((int?)lent["fields"]!["blankReports"], (int?)lent["fields"]!["blankNotDelivered"]);
            string answers = File.ReadAllText(Path.Combine(directory, "answers.txt"));
            Assert.Contains("Start:", answers);
            Assert.Contains("not clean: FanaBridge's own blank before the test did not all reach the wheelbase", answers);
            Assert.Contains(answers, host.Summarize(directory));
        }

        [Fact]
        public async Task A_clean_start_is_recorded_as_one()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var host = Host(bench, ShowThenWait);

            string directory;
            using (var session = Start(host))
            {
                directory = session.Directory;
                await session.Runner.StartAsync();
            }
            Until(() => host.LastSession!.FilesClosed, "the session's files were never closed");

            var lent = Assert.Single(Trace(directory).Where(l => (string?)l["name"] == "lab.lent"));
            Assert.True((int?)lent["fields"]!["blankReports"] > 0);
            Assert.Equal(0, (int?)lent["fields"]!["blankNotDelivered"]);
            Assert.DoesNotContain("Start:", File.ReadAllText(Path.Combine(directory, "answers.txt")));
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

            Assert.NotNull(host.LastSession!.RecordProblem);
            string summary = host.Summarize(directory);
            Assert.Contains("The record of this test is incomplete", summary);
            Assert.Contains("incomplete", File.ReadAllText(Path.Combine(directory, "answers.txt")));
        }

        // A writer whose file can stall, as a full or slow disk does.
        private sealed class StallingWriter : TextWriter
        {
            private readonly ManualResetEventSlim _go = new ManualResetEventSlim(true);
            public volatile bool Disposed;
            public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
            public void Stall() => _go.Reset();
            public void Carry() => _go.Set();
            public override void Write(char value) => _go.Wait();
            public override void Write(string? value) => _go.Wait();
            public override void Write(char[] buffer, int index, int count) => _go.Wait();
            public override void Flush() => _go.Wait();
            protected override void Dispose(bool disposing)
            {
                _go.Wait();
                Disposed = true;
                base.Dispose(disposing);
            }
        }

        // The zip is made from the folder, so the folder is offered only
        // once the trace file in it is really closed. A file that is slow to
        // close does not keep the wheel from FanaBridge meanwhile.
        [Fact]
        public async Task The_results_are_not_offered_while_the_trace_file_is_still_being_written_and_the_wheel_is_not_kept_for_it()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, ShowThenWait);
            var writer = new StallingWriter();
            host.PrepareTrace = (directory, header) => new TraceSession("lab", () => writer);
            var session = Start(host);
            var hosted = Hosted(session);
            hosted.TraceCloseWaitMs = 100;
            hosted.TraceCloseBoundMs = 60000;
            await session.Runner.StartAsync();

            writer.Stall();
            session.Runner.Abort();
            session.Dispose();

            // The test has finished with the wheelbase, and FanaBridge has it back.
            Assert.True(hosted.Ended);
            Assert.Null(session.Problem);
            Assert.False(bench.Plugin.HardwareTestActive);
            // The file is still open: the folder is not ready to be packed.
            Assert.False(writer.Disposed);
            Assert.False(hosted.FilesClosed);
            Assert.False(File.Exists(Path.Combine(session.Directory, "answers.txt")));

            writer.Carry();
            Until(() => hosted.FilesClosed, "the session's files were never closed");

            Assert.True(writer.Disposed);
            Assert.Null(hosted.RecordProblem);
            Assert.True(File.Exists(Path.Combine(session.Directory, "answers.txt")));
            Assert.DoesNotContain("incomplete", host.Summarize(session.Directory));
        }

        // A file that never closes does not hold the results back for ever.
        // After a bound they are offered as they are, and the record is said
        // to be incomplete, on the finished screen and in the answers.
        [Fact]
        public async Task A_trace_file_that_never_closes_is_offered_after_a_bound_as_an_incomplete_record()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, ShowThenWait);
            var writer = new StallingWriter();
            host.PrepareTrace = (directory, header) => new TraceSession("lab", () => writer);
            var session = Start(host);
            var hosted = Hosted(session);
            hosted.TraceCloseWaitMs = 100;
            hosted.TraceCloseBoundMs = 300;
            await session.Runner.StartAsync();

            try
            {
                writer.Stall();
                session.Runner.Abort();
                session.Dispose();
                Assert.False(hosted.FilesClosed);

                Until(() => hosted.FilesClosed, "the results were held back for ever");

                Assert.False(writer.Disposed);
                Assert.Contains("still being written", hosted.RecordProblem);
                Assert.Contains("The record of this test is incomplete: the trace file was still being written", host.Summarize(session.Directory));
                Assert.Contains("Record:     incomplete", File.ReadAllText(Path.Combine(session.Directory, "answers.txt")));
            }
            finally
            {
                writer.Carry();
            }
        }

        // The answers are what the person saw. A folder without them is not
        // a whole record, and is not offered as one.
        [Fact]
        public async Task Answers_that_could_not_be_saved_make_the_record_incomplete()
        {
            var bench = Bench.WithWheel(Gt3);
            var host = Host(bench, ShowThenWait);
            string directory;
            using (var session = Start(host))
            {
                directory = session.Directory;
                Hosted(session).WriteAnswers = (path, text) => throw new IOException("the disk is full");
                await session.Runner.StartAsync();
                await session.Runner.AnswerAsync(new Dictionary<string, Answer> { ["q"] = new Answer("ABC") });
            }
            Until(() => host.LastSession!.FilesClosed, "the session's files were never closed");

            Assert.Equal("your answers couldn't be saved to answers.txt", host.LastSession!.RecordProblem);
            string summary = host.Summarize(directory);
            Assert.StartsWith("The record of this test is incomplete: your answers couldn't be saved to answers.txt. ", summary);
            Assert.DoesNotContain("the disk is full", summary);
            Assert.False(File.Exists(Path.Combine(directory, "answers.txt")));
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

            Assert.Null(host.LastSession!.RecordProblem);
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

                // The zip of this folder holds a note and not the reports,
                // and the person is told so, and what to send with it.
                Assert.Contains("attach that trace file alongside this zip", note);
                string summary = host.Summarize(directory);
                Assert.Contains(PluginLabHost.WhatTheFolderHoldsWithoutItsTrace, summary);
                Assert.DoesNotContain(PluginLabHost.WhatTheFolderHolds, summary);
                Assert.Contains("3. Also attach the trace file named in trace-location.txt", summary);
                Assert.Contains("but not the USB traffic", summary);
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
