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
