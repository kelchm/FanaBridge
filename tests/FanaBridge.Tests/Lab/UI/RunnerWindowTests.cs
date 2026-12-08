using System;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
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
        private static void OnStaThread(Action body)
        {
            ExceptionDispatchInfo? failure = null;
            var thread = new Thread(() =>
            {
                try { body(); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            failure?.Throw();
        }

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
                Assert.Equal("Standalone · ~3 min · 1 of 1 steps for you", Badge(((ListBox)window.FindName("ScenarioList")).Items[0]));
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
                Assert.Equal("~3 min · 1 of 1 steps for you", Badge(((ListBox)window.FindName("ScenarioList")).Items[0]));
                Assert.Equal("Stop", Text(window, "StopLabel"));
                var zip = (Button)window.FindName("ZipButton");
                Assert.Equal(Visibility.Visible, zip.Visibility);
                Assert.Equal("Save a zip", zip.Content);
                Assert.Equal(TextWrapping.Wrap, ((TextBox)window.FindName("SummaryText")).TextWrapping);
            });
        }

        // The person closing the window is asked first. Any other close must
        // not be: there may be nobody to answer, and the base has to be left
        // tidy before whoever is closing the window carries on.
        [Fact]
        public void A_close_the_person_did_not_ask_for_ends_the_session_without_a_question()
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

        // What a yes to the stop question does; the question itself is a dialog.
        private static void Stop(RunnerWindow window)
        {
            Assert.True(((Button)window.FindName("AbortButton")).IsEnabled);
            var runner = (ScenarioRunner)typeof(RunnerWindow)
                .GetProperty("Runner", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            runner.Abort();
        }

        /// <summary>Presses a key in a window that is not shown.</summary>
        private static void Press(RunnerWindow window, Key key)
        {
            using (var source = new HwndSource(0, 0, 0, 0, 0, "keys", IntPtr.Zero))
                window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        }

        /// <summary>Runs what the window has queued on its dispatcher.</summary>
        private static void Settle() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

        private static string Badge(object item) => (string)item.GetType().GetProperty("Badge")!.GetValue(item)!;
    }
}
