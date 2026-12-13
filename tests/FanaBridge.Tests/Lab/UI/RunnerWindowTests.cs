using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.UI;
using FanaBridge.Tests.Lab.Hosting;
using Xunit;

namespace FanaBridge.Tests.Lab.UI
{
    /// <summary>
    /// The runner window is built from a host alone, with no application
    /// behind it, and offers only what that host can run. The window is
    /// constructed here but never shown.
    /// </summary>
    public class RunnerWindowTests
    {
        private static void OnStaThread(Action body) => Sta.Run(body);

        private static string Json(string title, string action) =>
            "{\"id\":\"t\",\"title\":\"" + title + "\",\"mode\":\"standalone\",\"steps\":[{\"type\":\"software\",\"id\":\"s\",\"action\":\"" + action + "\"}]}";

        [Fact]
        public void The_list_shows_every_scenario_and_selects_the_first_one_this_host_can_run()
        {
            OnStaThread(() =>
            {
                var host = new FakeLabHost(Path.GetTempPath(), "labDisconnect");
                host.Listed.Add(ScenarioEntry.FromText("broken.json", "{"));
                host.Listed.Add(ScenarioEntry.FromText("usb.json", Json("Needs a USB restart", "usbRestart")));
                host.Listed.Add(ScenarioEntry.FromText("ok.json", Json("Runs here", "labDisconnect")));

                var window = new RunnerWindow(host, "pr-1");
                var list = (ListBox)window.FindName("ScenarioList");

                Assert.Equal(3, list.Items.Count);
                Assert.Equal(2, list.SelectedIndex);
                Assert.Equal(new[] { "invalid", "not available here" },
                    new[] { Badge(list.Items[0]), Badge(list.Items[1]) });
                Assert.Contains("usbRestart", (string)list.Items[1].GetType().GetProperty("Problem")!.GetValue(list.Items[1])!);
                Assert.Equal("pr-1", ((TextBox)window.FindName("LabelBox")).Text);
                Assert.Equal("start notice", ((TextBlock)window.FindName("EnvironmentText")).Text);
            });
        }

        [Fact]
        public void Nothing_is_selected_when_the_host_can_run_none_of_them()
        {
            OnStaThread(() =>
            {
                var host = new FakeLabHost(Path.GetTempPath());
                host.Listed.Add(ScenarioEntry.FromText("usb.json", Json("Needs a USB restart", "usbRestart")));

                var list = (ListBox)new RunnerWindow(host).FindName("ScenarioList");
                Assert.Single(list.Items);
                Assert.Equal(-1, list.SelectedIndex);
            });
        }

        private const string ForPodium =
            "{\"id\":\"p\",\"title\":\"For a Podium\",\"mode\":\"standalone\",\"wheelbases\":[\"PDD1\",\"PDD2\"],\"steps\":[{\"type\":\"instruct\",\"id\":\"a\",\"text\":\"Do it\"}]}";

        // The developer's host leaves the choice to the developer: the row
        // says which bases the scenario is for and can still be started.
        [Fact]
        public void A_scenario_for_some_wheel_bases_says_which_and_a_host_that_lets_it_run_can_start_it()
        {
            OnStaThread(() =>
            {
                var host = new FakeLabHost(Path.GetTempPath());
                host.Listed.Add(ScenarioEntry.FromText("podium.json", ForPodium));

                var list = (ListBox)new RunnerWindow(host).FindName("ScenarioList");

                Assert.Equal(0, list.SelectedIndex);
                Assert.Equal("For a Podium DD1 or Podium DD2", Property(list.Items[0], "Requirement"));
                Assert.Equal("", Property(list.Items[0], "Problem"));
            });
        }

        // A host that runs on other people's hardware refuses: the row is
        // there, with why, and cannot be started.
        [Fact]
        public void A_scenario_the_host_will_not_start_as_things_stand_is_listed_with_the_reason_and_cannot_be_started()
        {
            string root = Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N"));
            OnStaThread(() =>
            {
                var host = new FakeLabHost(root) { NotNow = s => s.Wheelbases == null ? null : "This test is for a Podium DD1 or Podium DD2." };
                host.Listed.Add(ScenarioEntry.FromText("podium.json", ForPodium));
                host.Listed.Add(ScenarioEntry.FromText("ok.json", OneInstruction));

                var window = new RunnerWindow(host);
                var list = (ListBox)window.FindName("ScenarioList");

                Assert.Equal(1, list.SelectedIndex);
                Assert.Equal("not available", Badge(list.Items[0]));
                Assert.Equal("This test is for a Podium DD1 or Podium DD2.", Property(list.Items[0], "Problem"));

                list.SelectedIndex = 0;
                ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Empty(host.Events);
            });
            Assert.False(Directory.Exists(root));
        }

        // A base can be switched on, or swapped, while the list is showing.
        [Fact]
        public void The_list_follows_what_the_host_says_of_starting_a_scenario_without_asking_for_the_scenarios_again()
        {
            OnStaThread(() =>
            {
                string? why = "No wheelbase is connected.";
                int listed = 0;
                var host = new FakeLabHost(Path.GetTempPath()) { NotNow = s => why };
                host.Listed.Add(ScenarioEntry.FromText("podium.json", ForPodium));
                host.OnScenarios = () => listed++;
                var window = new RunnerWindow(host);
                var list = (ListBox)window.FindName("ScenarioList");
                Assert.Equal(-1, list.SelectedIndex);
                Assert.Equal(1, listed);

                window.RefreshScenarios();
                Assert.Equal("No wheelbase is connected.", Property(list.Items[0], "Problem"));

                why = null;   // the right base is switched on
                window.RefreshScenarios();

                Assert.Equal(0, list.SelectedIndex);
                Assert.Equal("", Property(list.Items[0], "Problem"));
                Assert.Equal(1, listed);
            });
        }

        private static string Property(object item, string name) => (string)item.GetType().GetProperty(name)!.GetValue(item)!;

        private const string OneInstruction =
            "{\"id\":\"t\",\"title\":\"One thing to do\",\"mode\":\"standalone\",\"estimatedMinutes\":3,\"steps\":[{\"type\":\"instruct\",\"id\":\"a\",\"text\":\"Do it\"}]}";

        [Fact]
        public void With_no_words_from_the_host_the_window_says_what_the_developer_exe_always_has()
        {
            OnStaThread(() =>
            {
                var host = new FakeLabHost(Path.GetTempPath());
                host.Listed.Add(ScenarioEntry.FromText("ok.json", OneInstruction));

                var window = new RunnerWindow(host);

                Assert.Equal("FanaBridge Hardware Lab", window.Title);
                Assert.Equal("FanaBridge Hardware Lab", Text(window, "HeadingText"));
                Assert.Equal("Build under test", Text(window, "LabelPrompt"));
                Assert.Equal(Visibility.Visible, ((TextBox)window.FindName("LabelBox")).Visibility);
                Assert.Equal("Standalone · ~3 min · 1 step", Badge(((ListBox)window.FindName("ScenarioList")).Items[0]));
                Assert.Equal("Abort", Text(window, "StopLabel"));
                Assert.Equal("Open session folder", ((Button)window.FindName("OpenFolderButton")).Content);
                Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("ZipButton")).Visibility);
            });
        }

        [Fact]
        public void A_hosts_own_words_replace_the_developer_ones()
        {
            OnStaThread(() =>
            {
                var host = new FakeLabHost(Path.GetTempPath())
                {
                    Wording = new LabWording
                    {
                        WindowTitle = "A test", Heading = "Run a test", Intro = "Pick one.",
                        LabelPrompt = null, ModeName = _ => null, StopButton = "Stop", ZipButton = "Save a zip",
                        OpenFolderButton = "Open the folder", AnotherButton = "Again", SummaryIsProse = true,
                    },
                };
                host.Listed.Add(ScenarioEntry.FromText("ok.json", OneInstruction));

                var window = new RunnerWindow(host);

                Assert.Equal("A test", window.Title);
                Assert.Equal("Run a test", Text(window, "HeadingText"));
                Assert.Equal("Pick one.", Text(window, "IntroText"));
                Assert.Equal(Visibility.Collapsed, ((TextBlock)window.FindName("LabelPrompt")).Visibility);
                Assert.Equal(Visibility.Collapsed, ((TextBox)window.FindName("LabelBox")).Visibility);
                // The scenario's mode is the developer's word for who drives the base; it is left out.
                Assert.Equal("~3 min · 1 step", Badge(((ListBox)window.FindName("ScenarioList")).Items[0]));
                Assert.Equal("Stop", Text(window, "StopLabel"));
                var zip = (Button)window.FindName("ZipButton");
                Assert.Equal(Visibility.Visible, zip.Visibility);
                Assert.Equal("Save a zip", zip.Content);
                Assert.Equal(TextWrapping.Wrap, ((TextBox)window.FindName("SummaryText")).TextWrapping);
            });
        }

        // A host that is going away has nobody to ask, and ends the session
        // with the one call that asks nothing.
        [Fact]
        public void Ending_without_asking_ends_the_session_without_a_question()
        {
            string root = Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                OnStaThread(() =>
                {
                    var host = new FakeLabHost(root);
                    host.Listed.Add(ScenarioEntry.FromText("ok.json", OneInstruction));
                    var window = new RunnerWindow(host);
                    ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(new[] { "open", "session.start", "step.start" }, host.Events.ToArray());

                    // Returns only if nothing was asked: a question would wait here for an answer.
                    window.EndWithoutAsking();

                    Assert.Equal(new[] { "open", "session.start", "step.start", "session.abort", "dispose" }, host.Events.ToArray());
                });
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        }

        // ── A start the host could not finish ────────────────────────────

        private static RunnerWindow Started(FakeLabHost host, List<string> told)
        {
            host.Listed.Add(ScenarioEntry.FromText("ok.json", OneInstruction));
            var window = new RunnerWindow(host)
            {
                TellForTest = (text, caption, error) => told.Add(text),
                AskForTest = (text, caption) => throw new InvalidOperationException("nothing should have been asked: " + text),
            };
            Sta.Do(() => ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
            return window;
        }

        private static Visibility Shown(RunnerWindow window, string panel) => ((FrameworkElement)window.FindName(panel)).Visibility;

        [Fact]
        public void A_host_that_cannot_get_ready_is_a_start_that_did_not_happen()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var ready = new TaskCompletionSource<bool>();
                var host = new FakeLabHost(root) { Ready = ready.Task };
                var told = new List<string>();
                var window = Started(host, told);

                // Opened, but nothing is shown as started while the host gets ready.
                Assert.Equal(new[] { "open" }, host.Events.ToArray());
                Assert.Equal(Visibility.Visible, Shown(window, "StartPanel"));
                // A second press does not open a second session.
                Sta.Do(() => ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                Assert.Equal(new[] { "open" }, host.Events.ToArray());

                ready.SetException(new InvalidOperationException("the wheelbase could not be handed over"));
                Sta.Pump(() => told.Count > 0);

                Assert.Equal("The session couldn't start: the wheelbase could not be handed over", Assert.Single(told));
                Assert.Equal(new[] { "open", "dispose" }, host.Events.ToArray());
                Assert.Equal(Visibility.Visible, Shown(window, "StartPanel"));
                Assert.Equal(Visibility.Collapsed, Shown(window, "RunPanel"));
            }));
        }

        [Fact]
        public void The_first_step_is_shown_only_once_the_host_is_ready()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var ready = new TaskCompletionSource<bool>();
                var host = new FakeLabHost(root) { Ready = ready.Task };
                var window = Started(host, new List<string>());
                Assert.Equal(Visibility.Collapsed, Shown(window, "RunPanel"));

                ready.SetResult(true);
                Sta.Pump(() => host.Events.Contains("step.start"));

                Assert.Equal(new[] { "open", "session.start", "step.start" }, host.Events.ToArray());
                Assert.Equal(Visibility.Visible, Shown(window, "RunPanel"));
                window.EndWithoutAsking();
            }));
        }

        [Fact]
        public void A_window_ended_while_the_host_is_still_getting_ready_ends_that_session_and_starts_nothing_later()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var ready = new TaskCompletionSource<bool>();
                var host = new FakeLabHost(root) { Ready = ready.Task };
                var window = Started(host, new List<string>());

                window.EndWithoutAsking();
                Assert.Contains("dispose", host.Events);
                Assert.True(window.IsClosedForTest);

                ready.SetResult(true);
                Sta.Pump(() => false, TimeSpan.FromMilliseconds(200));
                Assert.DoesNotContain("session.start", host.Events);
            }));
        }

        // While the host gets ready the window says so, Start cannot be
        // pressed again, and the start can be given up: the session is ended
        // at once, and nothing is said of a start that failed when the host's
        // getting ready comes to an end later.
        [Fact]
        public void While_the_host_gets_ready_the_window_says_so_and_the_start_can_be_given_up()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var ready = new TaskCompletionSource<bool>();
                var host = new FakeLabHost(root)
                {
                    Ready = ready.Task,
                    Wording = new LabWording { GettingReady = "Getting the wheelbase ready…", CancelStartButton = "Give up" },
                };
                var told = new List<string>();
                var window = Started(host, told);
                var start = (Button)window.FindName("StartButton");
                var cancel = (Button)window.FindName("CancelStartButton");
                var list = (ListBox)window.FindName("ScenarioList");

                Assert.False(start.IsEnabled);
                Assert.False(list.IsEnabled);
                Assert.Equal(Visibility.Visible, cancel.Visibility);
                Assert.Equal("Give up", cancel.Content);
                Assert.Equal("Getting the wheelbase ready…", Text(window, "EnvironmentText"));
                Assert.Equal(new[] { "open" }, host.Events.ToArray());

                Sta.Do(() => cancel.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));

                Assert.Equal(new[] { "open", "dispose" }, host.Events.ToArray());
                Assert.True(start.IsEnabled);
                Assert.True(list.IsEnabled);
                Assert.Equal(Visibility.Collapsed, cancel.Visibility);
                Assert.Equal("start notice", Text(window, "EnvironmentText"));
                Assert.Equal(Visibility.Visible, Shown(window, "StartPanel"));

                // The host's getting ready ends later, one way or the other: nothing more is said or started.
                ready.SetException(new InvalidOperationException("the wheelbase could not be handed over"));
                Sta.Pump(() => false, TimeSpan.FromMilliseconds(200));
                Assert.Empty(told);
                Assert.Equal(new[] { "open", "dispose" }, host.Events.ToArray());

                // And another can be started.
                host.Ready = Task.CompletedTask;
                Sta.Do(() => start.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                Sta.Pump(() => host.Events.Contains("step.start"));
                Assert.Equal(Visibility.Visible, Shown(window, "RunPanel"));
                window.EndWithoutAsking();
            }));
        }

        // What the host left to say when a start is given up (that it is
        // still letting go of the base, say) is said then.
        [Fact]
        public void Giving_a_start_up_says_what_the_host_left_to_say()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root)
                {
                    Ready = new TaskCompletionSource<bool>().Task,
                    ProblemOnDispose = new LabNotice("Still finishing", "The test is still finishing."),
                };
                var told = new List<string>();
                var window = Started(host, told);

                Sta.Do(() => ((Button)window.FindName("CancelStartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));

                Assert.Equal("The test is still finishing.", Assert.Single(told));
                window.EndWithoutAsking();
            }));
        }

        // A host that is ready at once (the developer EXE) never shows any of it.
        [Fact]
        public void A_host_that_is_ready_at_once_shows_no_getting_ready()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root);
                var window = Started(host, new List<string>());

                Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("CancelStartButton")).Visibility);
                Assert.True(((Button)window.FindName("StartButton")).IsEnabled);
                Assert.Equal(Visibility.Visible, Shown(window, "RunPanel"));
                window.EndWithoutAsking();
            }));
        }

        // ── A host's own words for steps and failures ────────────────────

        private const string OneSoftwareStep =
            "{\"id\":\"t\",\"title\":\"One step\",\"mode\":\"standalone\",\"steps\":[{\"type\":\"software\",\"id\":\"s\",\"action\":\"labDisconnect\"},{\"type\":\"instruct\",\"id\":\"a\",\"text\":\"Do it\"}]}";

        [Fact]
        public void A_failed_step_is_shown_in_the_hosts_words_and_in_the_runners_own_when_the_host_has_none()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                foreach (bool hostHasWords in new[] { false, true })
                {
                    var host = new FakeLabHost(root, "labDisconnect")
                    {
                        Action = _ => StepResult.Failure("The transport did not deliver every report (see the trace).", "found PHUB").As(StepFailureKind.NotDelivered),
                    };
                    if (hostHasWords)
                        host.Wording = new LabWording
                        {
                            FailureText = (step, kind, error) => kind == StepFailureKind.NotDelivered ? "The wheelbase did not take a command. Press R." : error,
                            StepKind = type => "A STEP",
                            StepProgress = step => "Working…",
                            ShowStepResults = false,
                        };
                    host.Listed.Add(ScenarioEntry.FromText("ok.json", OneSoftwareStep));
                    var window = new RunnerWindow(host) { TellForTest = (text, caption, error) => { } };
                    Sta.Do(() => ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                    Sta.Pump(() => Text(window, "ErrorText").Length > 0);

                    Assert.Equal(
                        hostHasWords ? "The wheelbase did not take a command. Press R." : "The transport did not deliver every report (see the trace).",
                        Text(window, "ErrorText"));
                    Assert.Equal(hostHasWords ? "A STEP" : "SOFTWARE EVENT", Text(window, "StepKind"));
                    Assert.Equal(hostHasWords ? "Working…" : "Disconnecting the lab from the wheelbase…", Text(window, "StepText"));
                    Assert.Equal(hostHasWords ? "" : "found PHUB", Text(window, "StepDetail"));
                    window.EndWithoutAsking();
                }
            }));
        }

        // A host can say a failed step is not to be skipped: the Skip button
        // goes, and the S key does nothing. Without that word, Skip is there
        // as it always was.
        [Fact]
        public void A_step_the_host_says_cannot_be_skipped_offers_retry_alone()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                foreach (bool skippable in new[] { true, false })
                {
                    var host = new FakeLabHost(root, "labDisconnect") { Action = _ => StepResult.Failure("it failed") };
                    if (!skippable) host.Wording = new LabWording { CanSkip = step => false };
                    host.Listed.Add(ScenarioEntry.FromText("ok.json", OneSoftwareStep));
                    var window = new RunnerWindow(host) { TellForTest = (text, caption, error) => { } };
                    Sta.Do(() => ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                    Sta.Pump(() => Text(window, "ErrorText").Length > 0);
                    var skip = (Button)window.FindName("SkipButton");

                    Assert.Equal(skippable ? Visibility.Visible : Visibility.Collapsed, skip.Visibility);

                    // The click is what the S key does too.
                    Sta.Do(() => skip.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                    Sta.Pump(() => host.Events.Contains("step.skip"), TimeSpan.FromMilliseconds(skippable ? 10000 : 200));

                    Assert.Equal(skippable, host.Events.Contains("step.skip"));
                    window.EndWithoutAsking();
                }
            }));
        }

        // ── Closing ──────────────────────────────────────────────────────

        // Every close of a window with a session running is answered with the
        // question, whoever closed it and however: a plain Close() here, with
        // nothing to say the person asked for it. It is asked after the
        // Closing event has returned, so the window is not left "closing"
        // behind a dialog.
        [Fact]
        public void Closing_the_window_over_a_session_asks_first_and_no_keeps_the_session_running()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root);
                var window = Started(host, new List<string>());
                int asked = 0;
                window.AskForTest = (text, caption) => { asked++; return false; };

                window.Close();
                Assert.Equal(0, asked);                 // not from inside Closing
                Sta.Pump(() => asked > 0);

                Assert.Equal(1, asked);
                Assert.False(window.IsClosedForTest);
                Assert.DoesNotContain("dispose", host.Events);

                window.AskForTest = (text, caption) => true;
                window.Close();
                Sta.Pump(() => window.IsClosedForTest);

                Assert.True(window.IsClosedForTest);
                Assert.Equal(new[] { "open", "session.start", "step.start", "session.abort", "dispose" }, host.Events.ToArray());
            }));
        }

        // A window can be told to close more than once before the person has
        // answered: a second click on its close button, or a program closing
        // it again. Each close used to put up a question of its own. There
        // is one, and a no to it is a no to all of them.
        [Fact]
        public void Closing_the_window_twice_over_a_session_asks_once()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root);
                var window = Started(host, new List<string>());
                int asked = 0;
                window.AskForTest = (text, caption) => { asked++; return false; };

                window.Close();
                window.Close();
                Sta.Pump(() => asked > 1, TimeSpan.FromMilliseconds(500));

                Assert.Equal(1, asked);
                Assert.False(window.IsClosedForTest);
                Assert.DoesNotContain("dispose", host.Events);

                // Answered: a later close asks again.
                window.Close();
                Sta.Pump(() => asked > 1);
                Assert.Equal(2, asked);
            }));
        }

        // The same while the question is up, whether it was a close or Esc
        // that asked it: the window's thread goes on taking closes and keys
        // behind the dialog.
        [Fact]
        public void A_close_or_esc_while_the_stop_question_is_up_does_not_ask_again()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root);
                var window = Started(host, new List<string>());
                var abort = (Button)window.FindName("AbortButton");
                int asked = 0;
                window.AskForTest = (text, caption) =>
                {
                    // What reaches the window while the dialog is showing.
                    if (++asked == 1)
                    {
                        window.Close();
                        abort.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        Sta.Pump(() => asked > 1, TimeSpan.FromMilliseconds(500));
                    }
                    return false;
                };

                Sta.Do(() => abort.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));   // Esc's question
                Sta.Pump(() => asked > 1, TimeSpan.FromMilliseconds(200));
                Assert.Equal(1, asked);

                asked = 0;
                window.Close();                                                               // a close's question
                Sta.Pump(() => asked > 0);
                Sta.Pump(() => asked > 1, TimeSpan.FromMilliseconds(200));
                Assert.Equal(1, asked);

                Assert.False(window.IsClosedForTest);
                Assert.DoesNotContain("dispose", host.Events);
            }));
        }

        // The host can have to end the session at the very moment the person
        // is being asked whether to stop it. Nothing may throw, the session
        // ends at once, and the window goes whatever the answer.
        [Fact]
        public void Ending_without_asking_while_the_stop_question_is_up_ends_the_session_and_closes_the_window()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root);
                var window = Started(host, new List<string>());
                int asked = 0;
                window.AskForTest = (text, caption) =>
                {
                    asked++;
                    window.EndWithoutAsking();   // arrives while the question is showing
                    return false;                // and the person says no
                };

                window.Close();
                Sta.Pump(() => window.IsClosedForTest);

                Assert.Equal(1, asked);
                Assert.True(window.IsClosedForTest);
                Assert.Equal(new[] { "open", "session.start", "step.start", "session.abort", "dispose" }, host.Events.ToArray());
            }));
        }

        [Fact]
        public void Ending_without_asking_while_the_esc_question_is_up_is_safe_too()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root);
                var window = Started(host, new List<string>());
                window.AskForTest = (text, caption) =>
                {
                    window.EndWithoutAsking();
                    return true;
                };

                Sta.Do(() => ((Button)window.FindName("AbortButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));

                Assert.True(window.IsClosedForTest);
                Assert.Single(host.Events, e => e == "dispose");
                Assert.Single(host.Events, e => e == "session.abort");
            }));
        }

        // What the session left for the person to put right is shown when the
        // window is closed over it, whoever closed the window: a plain
        // Close() used to end the session and say nothing.
        [Fact]
        public void Closing_the_window_over_a_session_shows_what_the_session_left_to_say()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root) { ProblemOnDispose = new LabNotice("Still disabled", "The base is still disabled.") };
                var told = new List<string>();
                var window = Started(host, told);
                window.AskForTest = (text, caption) => true;

                window.Close();
                Sta.Pump(() => window.IsClosedForTest);

                Assert.True(window.IsClosedForTest);
                Assert.Equal("The base is still disabled.", Assert.Single(told));
            }));
        }

        // Ending without asking shows no dialog either: what the session left
        // to say goes to the host that asked for it, and is not lost.
        [Fact]
        public void Ending_without_asking_shows_no_dialog_and_hands_what_was_left_to_say_to_the_host()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root) { ProblemOnDispose = new LabNotice("ITM was left switched off", "ITM is off.") };
                var told = new List<string>();
                var handed = new List<LabNotice>();
                var window = Started(host, told);
                window.ProblemNotTold = handed.Add;

                window.EndWithoutAsking();

                Assert.Empty(told);
                Assert.Equal("ITM is off.", Assert.Single(handed).Message);
                Assert.True(window.IsClosedForTest);
            }));
        }

        [Fact]
        public void Ending_without_asking_is_safe_before_a_session_after_the_window_closed_and_twice()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var idle = new RunnerWindow(new FakeLabHost(root));
                idle.EndWithoutAsking();
                idle.EndWithoutAsking();
                Assert.True(idle.IsClosedForTest);

                var host = new FakeLabHost(root);
                var window = Started(host, new List<string>());
                window.EndWithoutAsking();
                window.EndWithoutAsking();
                Assert.Single(host.Events, e => e == "dispose");
            }));
        }

        // ── The zip waits for the files ──────────────────────────────────

        [Fact]
        public void The_zip_cannot_be_saved_until_the_host_has_closed_the_sessions_files()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root) { Wording = new LabWording { ZipButton = "Save as a zip", ZipNotYet = "not yet" }, FilesClosed = false };
                var window = Started(host, new List<string>());
                var zip = (Button)window.FindName("ZipButton");

                // The one step is done: the session finishes, with a step of the host's still running.
                Sta.Do(() => ((Button)window.FindName("DoneButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                Sta.Pump(() => Shown(window, "DonePanel") == Visibility.Visible);

                Assert.False(zip.IsEnabled);
                Assert.Equal("not yet", ((TextBlock)window.FindName("ZipText")).Text);

                host.FilesClosed = true;
                Sta.Pump(() => zip.IsEnabled);

                Assert.True(zip.IsEnabled);
                Assert.Equal("", ((TextBlock)window.FindName("ZipText")).Text);
                window.EndWithoutAsking();
            }));
        }

        // Saving the zip and showing it in Explorer are two things. A zip
        // that was saved is said to be saved, with where it is, when only
        // Explorer failed; "could not be saved" is for one that was not.
        [Fact]
        public void A_zip_that_was_saved_is_said_to_be_saved_even_when_explorer_cannot_show_it()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root)
                {
                    Wording = new LabWording { ZipButton = "Save as a zip", ZipNotShown = "It is next to the results folder.", ZipFailed = ex => "The zip could not be saved." },
                };
                var window = Started(host, new List<string>());
                Sta.Do(() => ((Button)window.FindName("DoneButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                Sta.Pump(() => Shown(window, "DonePanel") == Visibility.Visible);
                var zip = (Button)window.FindName("ZipButton");
                string directory = host.Opened!.Directory;
                string chosen = Path.Combine(root, "chosen.zip");
                window.ChooseZipForTest = suggested => chosen;

                window.RevealForTest = path => throw new System.ComponentModel.Win32Exception("explorer.exe could not be started");
                Sta.Do(() => zip.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));

                Assert.True(File.Exists(chosen));
                Assert.Equal("Saved to " + chosen + ". It is next to the results folder.", Text(window, "ZipText"));

                // One that really cannot be saved: the folder has gone.
                Directory.Delete(directory, recursive: true);
                string? revealed = null;
                window.RevealForTest = path => revealed = path;
                Sta.Do(() => zip.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));

                Assert.Equal("The zip could not be saved.", Text(window, "ZipText"));
                Assert.Null(revealed);
                window.EndWithoutAsking();
            }));
        }

        // "Save as a zip" asks where, suggesting a name that says what the
        // file is and which session. The zip goes where the person chose and
        // is shown there; a cancel writes nothing and shows nothing.
        [Fact]
        public void The_zip_goes_where_the_person_chooses_and_a_cancel_writes_nothing()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root) { Wording = new LabWording { ZipButton = "Save as a zip" } };
                var window = Started(host, new List<string>());
                Sta.Do(() => ((Button)window.FindName("DoneButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                Sta.Pump(() => Shown(window, "DonePanel") == Visibility.Visible);
                var zip = (Button)window.FindName("ZipButton");
                string directory = host.Opened!.Directory;
                var revealed = new List<string>();
                window.RevealForTest = path => revealed.Add(path);

                // Cancelled: nothing written, beside the folder or anywhere else.
                var suggestions = new List<string>();
                window.ChooseZipForTest = suggested => { suggestions.Add(suggested); return null; };
                Sta.Do(() => zip.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));

                Assert.Equal(new[] { "FanaBridge-hardware-test-" + Path.GetFileName(directory) + ".zip" }, suggestions);
                Assert.Empty(Directory.GetFiles(root, "*.zip", SearchOption.AllDirectories));
                Assert.Empty(revealed);
                Assert.Equal("", Text(window, "ZipText"));

                // Saved: where the person chose, holding the session folder, and shown there.
                string elsewhere = Path.Combine(root, "elsewhere");
                Directory.CreateDirectory(elsewhere);
                string chosen = Path.Combine(elsewhere, suggestions[0]);
                window.ChooseZipForTest = suggested => chosen;
                Sta.Do(() => zip.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));

                Assert.Equal(new[] { chosen }, Directory.GetFiles(root, "*.zip", SearchOption.AllDirectories));
                Assert.Equal(new[] { chosen }, revealed);
                Assert.Equal("Saved to " + chosen, Text(window, "ZipText"));
                using (var archive = System.IO.Compression.ZipFile.OpenRead(chosen))
                    Assert.All(archive.Entries, e => Assert.StartsWith(Path.GetFileName(directory) + "/", e.FullName));
                window.EndWithoutAsking();
            }));
        }

        // A host can learn something about a session after its finished
        // screen was filled, and has the summary filled again. Only while
        // that session's finished screen is what is showing.
        [Fact]
        public void The_finished_screen_can_be_filled_again_when_the_host_knows_more()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new SummarizingHost(root);
                host.Listed.Add(ScenarioEntry.FromText("ok.json", OneInstruction));
                var window = new RunnerWindow(host) { TellForTest = (text, caption, error) => { } };
                Sta.Do(() => ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                string directory = host.Inner.Opened!.Directory;
                Assert.False(window.RefreshFinished(directory));   // still running

                Sta.Do(() => ((Button)window.FindName("DoneButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                Sta.Pump(() => Shown(window, "DonePanel") == Visibility.Visible);
                var summary = (TextBox)window.FindName("SummaryText");
                Assert.Equal("first", summary.Text);

                host.Summary = "ITM was left switched off. first";
                Assert.False(window.RefreshFinished(Path.Combine(root, "some-other-session")));
                Assert.Equal("first", summary.Text);
                Assert.True(window.RefreshFinished(directory));
                Assert.Equal("ITM was left switched off. first", summary.Text);

                // Moved on to the list: there is no finished screen to fill.
                Sta.Do(() => ((Button)window.FindName("AnotherButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                Assert.False(window.RefreshFinished(directory));
                window.EndWithoutAsking();
                Assert.False(window.RefreshFinished(directory));
                Assert.False(window.TellNotice(new LabNotice("t", "m")));
            }));
        }

        // ── Layout ───────────────────────────────────────────────────────

        // Questions stack vertically in one column with only the active question
        // expanded; answers inside the active card align at the same X and width,
        // with "Something else" last.
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void Questions_stack_in_one_column_with_only_the_active_one_expanded(int count)
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var labels = new[] { "\"Yes\",\"No\"", "\"A much longer answer than the others\",\"B\",\"C\",\"D\"", "\"X\",\"Y\",\"Z\"", "\"On\",\"Off\"" };
                var host = new FakeLabHost(root);
                host.Listed.Add(ScenarioEntry.FromText("ok.json",
                    "{\"id\":\"t\",\"title\":\"T\",\"mode\":\"standalone\",\"steps\":[{\"type\":\"observe\",\"id\":\"o\",\"text\":\"Look\",\"questions\":[" +
                    string.Join(",", Enumerable.Range(0, count).Select(i => "{\"id\":\"q" + i + "\",\"prompt\":\"Q\",\"answers\":[" + labels[i] + "]}")) + "]}]}"));
                var window = new RunnerWindow(host) { TellForTest = (text, caption, error) => { } };
                Sta.Do(() => ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                var panel = (Grid)window.FindName("QuestionsPanel");
                Sta.Pump(() => panel.Children.Count == count);

                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1064, 741));
                content.Arrange(new Rect(0, 0, 1064, 741));
                content.UpdateLayout();

                var cards = panel.Children.Cast<Border>().ToList();
                Assert.Equal(Enumerable.Range(0, count).Select(i => (i, 0)), cards.Select(c => (Grid.GetRow(c), Grid.GetColumn(c))));
                Assert.Single(panel.ColumnDefinitions);
                for (int i = 0; i < count; i++)
                {
                    var rows = ((StackPanel)cards[i].Child).Children.OfType<StackPanel>().Single();
                    Assert.Equal(i == 0 ? Visibility.Visible : Visibility.Collapsed, rows.Visibility);
                    var answers = Answers(cards[i]);
                    Assert.Equal("other", answers.Last().Tag);
                    Assert.All(answers.Take(answers.Count - 1), a => Assert.Null(a.Tag));
                }
                var activeAnswers = Answers(cards[0]);
                Assert.Single(activeAnswers.Select(a => a.TranslatePoint(new Point(), cards[0]).X).Distinct());
                Assert.Single(activeAnswers.Select(a => a.ActualWidth).Distinct());
                var tops = activeAnswers.Select(a => a.TranslatePoint(new Point(), cards[0]).Y).ToList();
                Assert.Equal(tops.OrderBy(y => y), tops);
                window.EndWithoutAsking();
            }));
        }

        // Every question screen in the bundled test — plus a dense 4-question
        // developer screen — fits the window at its default size without scrolling.
        [Fact]
        public void The_bundled_tests_question_screens_fit_without_scrolling()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var scenario = FanaBridge.HardwareTest.BundledScenarios.Load().Single().Scenario!;
                var screens = scenario.Steps.Where(s => s.Type == FanaBridge.Lab.Scenarios.StepType.Observe).ToList();
                Assert.NotEmpty(screens);
                var dense = new FanaBridge.Lab.Scenarios.Step
                {
                    Type = FanaBridge.Lab.Scenarios.StepType.Observe,
                    Id = "dense-4q",
                    Text = "Dense four-question screen",
                    Detail = "Verifies four questions of five answers fit in the focused accordion without scrolling.",
                    Questions = Enumerable.Range(1, 4).Select(i => new FanaBridge.Lab.Scenarios.Question
                    {
                        Id = "q" + i,
                        Prompt = "Question " + i,
                        Answers = new List<string> { "Option A", "Option B", "Option C", "Option D" },
                    }).ToList(),
                };
                screens.Add(dense);
                foreach (var screen in screens)
                {
                    var host = new FakeLabHost(root);
                    host.Listed.Add(ScenarioEntry.FromText("ok.json", new Newtonsoft.Json.Linq.JObject
                    {
                        ["id"] = "t", ["title"] = "T", ["mode"] = "standalone",
                        ["steps"] = new Newtonsoft.Json.Linq.JArray(new Newtonsoft.Json.Linq.JObject
                        {
                            ["type"] = "observe", ["id"] = "o", ["text"] = screen.Text, ["detail"] = screen.Detail,
                            ["questions"] = new Newtonsoft.Json.Linq.JArray(screen.Questions.Select(q => new Newtonsoft.Json.Linq.JObject
                            {
                                ["id"] = q.Id, ["prompt"] = q.Prompt, ["answers"] = new Newtonsoft.Json.Linq.JArray(q.Answers), ["allowOther"] = q.AllowOther,
                            })),
                        }),
                    }.ToString()));
                    var window = new RunnerWindow(host) { TellForTest = (text, caption, error) => { } };
                    Sta.Do(() => ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                    var panel = (Grid)window.FindName("QuestionsPanel");
                    Sta.Pump(() => panel.Children.Count == screen.Questions.Count);

                    var content = (FrameworkElement)window.Content;
                    content.Measure(new Size(1064, 741));
                    content.Arrange(new Rect(0, 0, 1064, 741));
                    content.UpdateLayout();

                    double over = ((ScrollViewer)window.FindName("StepScroll")).ScrollableHeight;
                    Assert.True(over == 0, screen.Id + " is " + over + " too tall");
                    window.EndWithoutAsking();
                }
            }));
        }

        private const string TwoQuestions =
            "{\"id\":\"t\",\"title\":\"Two questions\",\"mode\":\"standalone\",\"steps\":[{\"type\":\"observe\",\"id\":\"o\",\"text\":\"Look\",\"questions\":[" +
            "{\"id\":\"a\",\"prompt\":\"First\",\"answers\":[\"Yes\",\"No\"]},{\"id\":\"b\",\"prompt\":\"Second\",\"answers\":[\"Yes\",\"No\",\"Blank\"]}]}]}";

        // Answered, active and still to do are told apart; answered cards collapse
        // to show their chosen answer and can be reopened, and the button at the
        // end says what is missing.
        [Fact]
        public void An_answered_question_is_marked_and_the_next_one_becomes_the_active_one()
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root);
                host.Listed.Add(ScenarioEntry.FromText("ok.json", TwoQuestions));
                var window = new RunnerWindow(host) { TellForTest = (text, caption, error) => { } };
                Sta.Do(() => ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                var cards = ((Grid)window.FindName("QuestionsPanel")).Children;
                Sta.Pump(() => cards.Count == 2);
                var done = (Button)window.FindName("DoneButton");
                object Edge(int card) => ((Border)cards[card]).BorderBrush;
                object Brush(string name) => window.FindResource(name);
                Visibility RowsVis(int card) => ((StackPanel)((Border)cards[card]).Child).Children.OfType<StackPanel>().Single().Visibility;

                Assert.Equal(new[] { Brush("Accent"), Brush("Line") }, new[] { Edge(0), Edge(1) });
                Assert.Equal(new[] { Visibility.Visible, Visibility.Collapsed }, new[] { RowsVis(0), RowsVis(1) });
                Assert.False(done.IsEnabled);
                Assert.Equal("2 left to answer", Text(window, "DoneLabel"));

                Sta.Do(() => Answers(cards[0])[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                Assert.Equal(new[] { Brush("GoodLine"), Brush("Accent") }, new[] { Edge(0), Edge(1) });
                Assert.Equal(new[] { Visibility.Collapsed, Visibility.Visible }, new[] { RowsVis(0), RowsVis(1) });
                Assert.Equal("1 left to answer", Text(window, "DoneLabel"));

                // Answering the final question collapses all rows into a green review checklist.
                Sta.Do(() => Answers(cards[1])[2].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                Assert.Equal(new[] { Brush("GoodLine"), Brush("GoodLine") }, new[] { Edge(0), Edge(1) });
                Assert.Equal(new[] { Visibility.Collapsed, Visibility.Collapsed }, new[] { RowsVis(0), RowsVis(1) });
                Assert.True(done.IsEnabled);
                Assert.Equal("Next", Text(window, "DoneLabel"));
                window.EndWithoutAsking();
            }));
        }

        private static List<ToggleButton> Answers(object card) =>
            ((StackPanel)((Border)card).Child).Children.OfType<StackPanel>().Single().Children.OfType<ToggleButton>().ToList();

        // A row that cannot be started can be selected, to read why; Start is off then.
        [Fact]
        public void Start_is_on_only_for_a_scenario_that_can_be_started()
        {
            OnStaThread(() =>
            {
                var host = new FakeLabHost(Path.GetTempPath());
                host.Listed.Add(ScenarioEntry.FromText("broken.json", "{"));
                var window = new RunnerWindow(host);
                Assert.False(((Button)window.FindName("StartButton")).IsEnabled);

                host.Listed.Add(ScenarioEntry.FromText("ok.json", OneInstruction));
                window = new RunnerWindow(host);
                var start = (Button)window.FindName("StartButton");
                Assert.True(start.IsEnabled);
                ((ListBox)window.FindName("ScenarioList")).SelectedIndex = 0;
                Assert.False(start.IsEnabled);
            });
        }

        // Sentences get a card as tall as they are; a table gets the whole height.
        [Fact]
        public void Only_a_summary_in_prose_is_sized_to_what_it_says()
        {
            OnStaThread(() =>
            {
                foreach (bool prose in new[] { true, false })
                {
                    var window = new RunnerWindow(new FakeLabHost(Path.GetTempPath()) { Wording = new LabWording { SummaryIsProse = prose } });
                    Assert.Equal(prose ? VerticalAlignment.Top : VerticalAlignment.Stretch, ((Border)window.FindName("SummaryCard")).VerticalAlignment);
                    Assert.Equal(prose ? TextWrapping.Wrap : TextWrapping.NoWrap, ((TextBox)window.FindName("SummaryText")).TextWrapping);
                }
            });
        }

        // A host whose summary a test can change. Everything else is the fake's.
        private sealed class SummarizingHost : ILabHost
        {
            public readonly FakeLabHost Inner;
            public string Summary = "first";
            public SummarizingHost(string root) { Inner = new FakeLabHost(root); }
            public List<ScenarioEntry> Listed => Inner.Listed;
            public LabCapabilities Capabilities => Inner.Capabilities;
            public string SessionRoot => Inner.SessionRoot;
            public IReadOnlyList<ScenarioEntry> Scenarios() => Inner.Scenarios();
            public string StartNotice => Inner.StartNotice;
            public string NoScenariosNotice => Inner.NoScenariosNotice;
            public LabWording Wording => Inner.Wording;
            public string? WhyNotNow(FanaBridge.Lab.Scenarios.Scenario scenario) => null;
            public LabNotice? BeforeStart(FanaBridge.Lab.Scenarios.Scenario scenario) => null;
            public ILabHostSession Open(LabSessionInfo session, Action<string> log) => Inner.Open(session, log);
            public string Summarize(string sessionDirectory) => Summary;
        }

        private static void InTempRoot(Action<string> body)
        {
            string root = Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N"));
            try { body(root); }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        }

        private static string Text(RunnerWindow window, string name) => ((TextBlock)window.FindName(name)).Text;

        [Fact]
        public void An_empty_list_says_so_and_the_start_notice_returns_with_the_scenarios()
        {
            OnStaThread(() =>
            {
                var host = new FakeLabHost(Path.GetTempPath(), "labDisconnect");
                var window = new RunnerWindow(host);
                var notice = (TextBlock)window.FindName("EnvironmentText");
                Assert.Equal("no scenarios", notice.Text);

                host.Listed.Add(ScenarioEntry.FromText("ok.json", Json("Runs here", "labDisconnect")));
                Refresh(window);
                Assert.Equal("start notice", notice.Text);

                host.Listed.Clear();
                Refresh(window);
                Assert.Equal("no scenarios", notice.Text);
            });

            void Refresh(RunnerWindow window) =>
                typeof(RunnerWindow).GetMethod("LoadScenarios", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
        }

        // "Not for your wheel": there is no going on from it, only back or out.
        [Fact]
        public void A_step_the_scenario_stops_at_offers_no_Done_and_no_key_goes_past_it()
        {
            string root = Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                OnStaThread(() =>
                {
                    var host = new FakeLabHost(root);
                    host.Listed.Add(ScenarioEntry.FromText("stop.json",
                        "{\"id\":\"t\",\"title\":\"T\",\"mode\":\"standalone\",\"steps\":[" +
                        "{\"type\":\"instruct\",\"id\":\"first\",\"text\":\"First\"}," +
                        "{\"type\":\"instruct\",\"id\":\"end\",\"text\":\"Not for this wheel\",\"stop\":true}," +
                        "{\"type\":\"instruct\",\"id\":\"after\",\"text\":\"After\"}]}"));
                    var window = new RunnerWindow(host);
                    var done = (Button)window.FindName("DoneButton");
                    string Shown() { Settle(); return ((TextBlock)window.FindName("StepText")).Text; }

                    ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal("First", Shown());
                    Assert.Equal(Visibility.Visible, done.Visibility);

                    Press(window, Key.Space);
                    Assert.Equal("Not for this wheel", Shown());
                    Assert.Equal(Visibility.Collapsed, done.Visibility);

                    Press(window, Key.Space);
                    Press(window, Key.Enter);
                    Assert.Equal("Not for this wheel", Shown());

                    Assert.True(((Button)window.FindName("BackButton")).IsEnabled);
                    Press(window, Key.Back);
                    Assert.Equal("First", Shown());
                    Assert.Equal(Visibility.Visible, done.Visibility);

                    Press(window, Key.Space);
                    Assert.Equal("Not for this wheel", Shown());
                    Stop(window);
                    Settle();
                    Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("DonePanel")).Visibility);
                    Assert.Contains("session.abort", host.Events);
                });
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        }

        // The first screen has nothing before it. Backspace there once took
        // the questions away and left the step waiting for answers to them.
        [Theory]
        [InlineData(false, Key.Space)]
        [InlineData(false, Key.Enter)]
        [InlineData(true, Key.Space)]
        [InlineData(true, Key.Enter)]
        public void Backspace_on_the_first_questions_leaves_them_to_be_answered(bool answeredFirst, Key submit)
        {
            InTempRoot(root => OnStaThread(() =>
            {
                var host = new FakeLabHost(root);
                host.Listed.Add(ScenarioEntry.FromText("ask.json",
                    "{\"id\":\"t\",\"title\":\"T\",\"mode\":\"standalone\",\"steps\":[" +
                    "{\"type\":\"observe\",\"id\":\"look\",\"text\":\"Look\",\"questions\":[" +
                    "{\"id\":\"one\",\"prompt\":\"One?\",\"answers\":[\"Dark\",\"Lit\"]}," +
                    "{\"id\":\"two\",\"prompt\":\"Two?\",\"answers\":[\"Dark\",\"Lit\"]}]}," +
                    "{\"type\":\"instruct\",\"id\":\"after\",\"text\":\"After\"}]}"));
                var window = new RunnerWindow(host);
                var questions = (Panel)window.FindName("QuestionsPanel");
                var done = (Button)window.FindName("DoneButton");
                void Answer()
                {
                    Press(window, Key.D1);
                    Press(window, Key.D2);
                    Settle();
                    Assert.True(done.IsEnabled);
                }

                Sta.Do(() => ((Button)window.FindName("StartButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
                Settle();
                Assert.Equal(2, questions.Children.Count);
                Assert.False(((Button)window.FindName("BackButton")).IsEnabled);

                if (answeredFirst) Answer();
                Press(window, Key.Back);
                Settle();
                Assert.Equal(2, questions.Children.Count);
                Assert.Equal(answeredFirst, done.IsEnabled);
                if (!answeredFirst)
                {
                    Press(window, submit);   // nothing is answered yet, so nothing is saved
                    Settle();
                    Assert.Equal("Look", Text(window, "StepText"));
                    Answer();
                }

                Press(window, submit);
                Settle();
                Assert.Equal("After", Text(window, "StepText"));
                Assert.Single(host.Events, e => e == "step.end");
                window.EndWithoutAsking();
            }));
        }

        // Esc, and a yes to the stop question.
        private static void Stop(RunnerWindow window)
        {
            int asked = 0;
            window.AskForTest = (text, caption) => { asked++; return true; };
            Press(window, Key.Escape);
            Assert.Equal(1, asked);
        }

        /// <summary>Presses a key in a window that is not shown.</summary>
        private static void Press(RunnerWindow window, Key key)
        {
            using (var source = new HwndSource(0, 0, 0, 0, 0, "keys", IntPtr.Zero))
                Sta.Do(() => window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent }));
        }

        /// <summary>Runs what the window has queued on its dispatcher.</summary>
        private static void Settle() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

        private static string Badge(object item) => (string)item.GetType().GetProperty("Badge")!.GetValue(item)!;
    }

    /// <summary>
    /// Runs a test on an STA thread with a WPF dispatcher it can pump, so a
    /// window can be built and driven without ever being shown. Work the
    /// window posts to its dispatcher (the rest of an awaited call, a timer)
    /// runs only inside <see cref="Do"/> and <see cref="Pump"/>.
    /// </summary>
    internal static class Sta
    {
        public static void Run(Action body)
        {
            ExceptionDispatchInfo? failure = null;
            var thread = new Thread(() =>
            {
                try { body(); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
                finally
                {
                    try { Dispatcher.CurrentDispatcher.InvokeShutdown(); } catch (Exception) { }
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            failure?.Throw();
        }

        /// <summary>
        /// Runs an action as the dispatcher runs an event handler: what it
        /// awaits comes back to this thread, at the next <see cref="Pump"/>.
        /// </summary>
        public static void Do(Action action) => Dispatcher.CurrentDispatcher.Invoke(action);

        /// <summary>Runs what is queued on this thread's dispatcher until the condition holds or the time is up.</summary>
        public static void Pump(Func<bool> until, TimeSpan? timeout = null)
        {
            var limit = timeout ?? TimeSpan.FromSeconds(10);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(10), DispatcherPriority.Background, (s, e) =>
            {
                if (until() || watch.Elapsed > limit) frame.Continue = false;
            }, Dispatcher.CurrentDispatcher);
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
        }
    }
}
