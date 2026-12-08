using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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

        private static string Badge(object item) => (string)item.GetType().GetProperty("Badge")!.GetValue(item)!;
    }
}
