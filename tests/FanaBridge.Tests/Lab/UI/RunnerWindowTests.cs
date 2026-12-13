using System;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Controls;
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

        private static string Badge(object item) => (string)item.GetType().GetProperty("Badge")!.GetValue(item)!;
    }
}
