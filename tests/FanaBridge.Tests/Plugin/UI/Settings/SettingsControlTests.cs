using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using FanaBridge.Devices;
using FanaBridge.UI.Settings;
using Xunit;

namespace FanaBridge.Tests.Plugin.UI.Settings
{
    public class SettingsControlTests
    {
        /// <summary>
        /// SimHub still shows the page of a plugin whose Init failed, and that is
        /// where the user has to find out why their devices are missing.
        /// </summary>
        [Fact]
        public void PluginThatNeverStarted_StillSaysWhyDevicesAreMissing() => OnStaThread(() =>
        {
            FanatecDevicesRegistry.Problem = "why";
            try
            {
                var page = new SettingsControl(new FanatecPlugin());
                page.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                page.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));

                Assert.Equal(Visibility.Visible, page.borderSimHubAlert.Visibility);
                Assert.Equal("why", page.txtSimHubAlertDetail.Text);
            }
            finally
            {
                FanatecDevicesRegistry.Problem = null;
            }
        });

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
    }
}
