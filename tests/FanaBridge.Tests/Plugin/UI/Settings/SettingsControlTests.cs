using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using FanaBridge.Devices;
using FanaBridge.Settings;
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

        /// <summary>
        /// The base's settings can't depend on a device page: a bare hub is
        /// not a SimHub device, and a wheel without encoders has no Tuning tab.
        /// </summary>
        [Theory]
        [InlineData(true, true, true)]
        [InlineData(true, false, false)]
        [InlineData(false, true, false)]
        public void ForceFeedback_IsOnThisPage_WhileTuningIsEnabledAndItIsNotHidden(bool enabled, bool show, bool expected) => OnStaThread(() =>
        {
            var plugin = new FanatecPlugin { Settings = new FanatecPluginSettings { EnableTuning = enabled, ShowForceFeedback = show } };
            var page = new SettingsControl(plugin);

            Assert.Equal(expected ? Visibility.Visible : Visibility.Collapsed, page.secForceFeedback.Visibility);
            Assert.Equal(Visibility.Collapsed, page.tuningPanel.secEncoderMode.Visibility);
            Assert.IsNotType<ScrollViewer>(page.tuningPanel.Content);
        });

        [Fact]
        public void TheCheckboxes_ShowAndHideForceFeedbackAtOnce() => OnStaThread(() =>
        {
            var settings = new FanatecPluginSettings { EnableUpdateCheck = false, EnableControlMapperIntegration = false };
            var page = new SettingsControl(new FanatecPlugin { Settings = settings });
            void Settle() => page.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            // Saving has no SimHub to go to here, so it throws once the page is up to date.
            void Set(CheckBox box, bool on)
            {
                box.IsChecked = on;
                Record.Exception(Settle);
            }
            // Lets the checkboxes take up their bindings, as on a page that is showing.
            Record.Exception(Settle);

            Set(page.chkEnableTuning, true);
            Assert.Equal(Visibility.Visible, page.secForceFeedback.Visibility);
            Assert.True(page.chkShowForceFeedback.IsEnabled);

            Set(page.chkShowForceFeedback, false);
            Assert.False(settings.ShowForceFeedback);
            Assert.True(settings.EnableTuning);
            Assert.Equal(Visibility.Collapsed, page.secForceFeedback.Visibility);

            Set(page.chkShowForceFeedback, true);
            Assert.Equal(Visibility.Visible, page.secForceFeedback.Visibility);

            Set(page.chkEnableTuning, false);
            Assert.Equal(Visibility.Collapsed, page.secForceFeedback.Visibility);
            Assert.False(page.chkShowForceFeedback.IsEnabled);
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
