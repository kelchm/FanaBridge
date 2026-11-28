using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Transport;
using FanaBridge.Tests.TestDoubles;
using FanaBridge.UI.Devices;
using Xunit;

namespace FanaBridge.Tests.Plugin.UI.Devices
{
    public class LedColorLimitationNoticeTests
    {
        private sealed class StubTransport : IConnectableTransport
        {
            public bool Connected;
            public FakeReportStream Identity { get; } = new FakeReportStream();
            public bool Connect(int productId) { Connected = true; return true; }
            public void Disconnect() => Connected = false;
            public void Dispose() => Disconnect();
            public bool IsConnected => Connected;
            public bool IsDevicePresent => Connected;
            public FanatecTransport.TransportConnectStatus LastConnectStatus =>
                FanatecTransport.TransportConnectStatus.Connected;
            public bool SendCol03(byte[] data) => true;
            public bool SendCol01(byte[] data) => true;
            public IReportStream IdentityReports => Identity;
            public IReportStream ItmReports => FakeReportStream.Empty;
            public IReportStream SrmReports => FakeReportStream.Empty;
            public IReportStream TuningReports => FakeReportStream.Empty;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col03MaxInputReportLength => 64;
            public int Col01MaxInputReportLength => 34;
            public IDisposable BeginBatch() => new NoOp();
            private sealed class NoOp : IDisposable { public void Dispose() { } }
        }

        private sealed class StubBus : IHidBusEnumerator
        {
            public IReadOnlyList<HidDeviceInfo> GetDevices(ushort vendorId) =>
                new[] { new HidDeviceInfo(0x0020, 64, 64, "Base") };
        }

        private sealed class Clock { public long T; public long Now() => T; }

        private static byte[] Ff08Hub(string hubCode)
        {
            var b = new byte[64];
            b[0] = 0xFF; b[1] = 0x08;
            b[FanatecIdentity.OffBaseType] = 0x0C;
            b[FanatecIdentity.OffWireCode] = FanatecDeviceTables.Hubs.First(kv => kv.Value == hubCode).Key;
            return b;
        }

        private static FanatecPlugin PluginWithHub(string hubCode, out FanatecWheelbase wheelbase)
        {
            var t = new StubTransport();
            var clock = new Clock();
            wheelbase = new FanatecWheelbase(t, new StubBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());
            t.Identity.Enqueue(Ff08Hub(hubCode));
            clock.T += 10;
            wheelbase.UpdateIdentity();
            clock.T += 250;
            Assert.True(wheelbase.UpdateIdentity());

            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder: false);
            return plugin;
        }

        private static string WriteHubProfile(
            TempUserProfiles profiles, string fileName, string id, string channel, int count)
        {
            var leds = new List<string>();
            for (int i = 0; i < count; i++)
                leds.Add("{ \"channel\": \"" + channel + "\", \"hwIndex\": " + i +
                    ", \"role\": \"rev\", \"label\": \"LED " + (i + 1) + "\" }");

            return profiles.WriteJson(fileName,
                "{ \"schemaVersion\": 2, \"id\": \"" + id + "\", " +
                "\"name\": \"" + id + "\", " +
                "\"match\": { \"wheelType\": \"WHEELHUB\" }, " +
                "\"display\": \"none\", " +
                "\"leds\": [ " + string.Join(", ", leds) + " ] }");
        }

        private static void OnStaThread(Action body)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
            var thread = new Thread(() =>
            {
                try { body(); }
                catch (Exception ex)
                {
                    failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            failure?.Throw();
        }

        private static void PumpDispatcher()
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        [Fact]
        public void Constructor_ReflectsInitialCapabilities()
        {
            OnStaThread(() =>
            {
                var limited = new WheelCapabilities(new WheelProfile
                {
                    Id = "LIM",
                    Leds = new List<LedDefinition>
                    {
                        new LedDefinition { Channel = LedChannel.LegacyRevOnOff, HwIndex = 0, Role = LedRole.Rev, Label = "Rev 1" },
                    },
                });
                var noticeLimited = new LedColorLimitationNotice(() => limited, () => null!);
                Assert.Equal(Visibility.Visible, noticeLimited.root.Visibility);
                Assert.NotNull(noticeLimited.listLimitations.ItemsSource);

                var noticeEmpty = new LedColorLimitationNotice(() => WheelCapabilities.None, () => null!);
                Assert.Equal(Visibility.Collapsed, noticeEmpty.root.Visibility);
                Assert.Null(noticeEmpty.listLimitations.ItemsSource);

                var rgbOnly = new WheelCapabilities(new WheelProfile
                {
                    Id = "RGB",
                    Leds = new List<LedDefinition>
                    {
                        new LedDefinition { Channel = LedChannel.RevRgb, HwIndex = 0, Role = LedRole.Rev, Label = "Rev 1" },
                    },
                });
                var noticeRgb = new LedColorLimitationNotice(() => rgbOnly, () => null!);
                Assert.Equal(Visibility.Collapsed, noticeRgb.root.Visibility);
                Assert.Null(noticeRgb.listLimitations.ItemsSource);
            });
        }

        [Fact]
        public void LoadedNotice_TracksLiveCapabilityChanges_AcrossProfileDeletionAndReplacement()
        {
            OnStaThread(() =>
            {
                using var profiles = new TempUserProfiles();
                string path = WriteHubProfile(profiles, "wh-notice.json", "WH_NOTICE", "legacyRevOnOff", 3);
                profiles.Reload();

                var initial = WheelProfileStore.GetById("WH_NOTICE");
                Assert.NotNull(initial);
                var config = new DeviceConfig
                {
                    Profile = initial,
                    Capabilities = new WheelCapabilities(initial),
                };
                var plugin = PluginWithHub("WHEELHUB", out var wheelbase);

                var notice = new LedColorLimitationNotice(
                    () => plugin.ResolveCapsFor(config),
                    () => plugin);
                Assert.Equal(Visibility.Visible, notice.root.Visibility);

                notice.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

                // Delete the last profile -> capabilities go empty -> notice collapses.
                File.Delete(path);
                profiles.Reload();
                wheelbase.RefreshCapabilities();
                Assert.Equal(Visibility.Collapsed, notice.root.Visibility);
                Assert.Null(notice.listLimitations.ItemsSource);

                // Add a new limited profile -> notice reappears.
                WriteHubProfile(profiles, "wh-notice.json", "WH_NOTICE_2", "legacyRev3Bit", 3);
                profiles.Reload();
                wheelbase.RefreshCapabilities();
                Assert.Equal(Visibility.Visible, notice.root.Visibility);
                Assert.NotNull(notice.listLimitations.ItemsSource);

                // Replace with an RGB565-only profile -> notice collapses again.
                WriteHubProfile(profiles, "wh-notice.json", "WH_NOTICE_3", "revRgb", 3);
                profiles.Reload();
                wheelbase.RefreshCapabilities();
                Assert.Equal(Visibility.Collapsed, notice.root.Visibility);
                Assert.Null(notice.listLimitations.ItemsSource);

                notice.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            });
        }

        [Fact]
        public void LoadedNotice_OffThreadStateChanged_MarshalsRefreshOntoUiDispatcher()
        {
            OnStaThread(() =>
            {
                using var profiles = new TempUserProfiles();
                string path = WriteHubProfile(profiles, "wh-notice-bg.json", "WH_NOTICE_BG", "legacyRevOnOff", 3);
                profiles.Reload();

                var initial = WheelProfileStore.GetById("WH_NOTICE_BG");
                Assert.NotNull(initial);
                var config = new DeviceConfig
                {
                    Profile = initial,
                    Capabilities = new WheelCapabilities(initial),
                };
                var plugin = PluginWithHub("WHEELHUB", out var wheelbase);

                var notice = new LedColorLimitationNotice(
                    () => plugin.ResolveCapsFor(config),
                    () => plugin);
                notice.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Assert.Equal(Visibility.Visible, notice.root.Visibility);

                // Trigger RefreshCapabilities (and thus plugin.StateChanged) from a worker thread.
                File.Delete(path);
                profiles.Reload();
                Task.Run(() => wheelbase.RefreshCapabilities()).GetAwaiter().GetResult();

                PumpDispatcher();

                Assert.Equal(Visibility.Collapsed, notice.root.Visibility);
                Assert.Null(notice.listLimitations.ItemsSource);

                notice.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            });
        }

        [Fact]
        public void UnloadedNotice_StopsListening_AndResyncsOnNextLoad()
        {
            OnStaThread(() =>
            {
                using var profiles = new TempUserProfiles();
                string path = WriteHubProfile(profiles, "wh-notice-ul.json", "WH_NOTICE_UL", "legacyRevOnOff", 3);
                profiles.Reload();

                var initial = WheelProfileStore.GetById("WH_NOTICE_UL");
                Assert.NotNull(initial);
                var config = new DeviceConfig
                {
                    Profile = initial,
                    Capabilities = new WheelCapabilities(initial),
                };
                var plugin = PluginWithHub("WHEELHUB", out var wheelbase);

                var notice = new LedColorLimitationNotice(
                    () => plugin.ResolveCapsFor(config),
                    () => plugin);
                notice.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                notice.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));

                // Capability change while unloaded must not be handled by the old subscription.
                File.Delete(path);
                profiles.Reload();
                wheelbase.RefreshCapabilities();
                PumpDispatcher();
                Assert.Equal(Visibility.Visible, notice.root.Visibility);

                // Re-loading refreshes immediately to the current empty capabilities.
                notice.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Assert.Equal(Visibility.Collapsed, notice.root.Visibility);
                Assert.Null(notice.listLimitations.ItemsSource);

                notice.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            });
        }

        [Fact]
        public void LoadedNotice_PluginReplacedWhileOpen_ResubscribesToNewPluginAndRefreshes()
        {
            OnStaThread(() =>
            {
                using var profiles = new TempUserProfiles();
                string path = WriteHubProfile(profiles, "wh-notice-swap.json", "WH_SWAP", "legacyRevOnOff", 3);
                profiles.Reload();

                var initial = WheelProfileStore.GetById("WH_SWAP");
                Assert.NotNull(initial);
                var config = new DeviceConfig
                {
                    Profile = initial,
                    Capabilities = new WheelCapabilities(initial),
                };

                var pluginA = PluginWithHub("WHEELHUB", out var wheelbaseA);
                var pluginB = PluginWithHub("WHEELHUB", out var wheelbaseB);
                var current = pluginA;

                var notice = new LedColorLimitationNotice(
                    () => current.ResolveCapsFor(config),
                    () => current);
                notice.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Assert.Equal(Visibility.Visible, notice.root.Visibility);

                // Replace the active plugin while the notice stays loaded and visible,
                // simulating disable/re-enable behind an open LEDs tab.
                current = pluginB;
                Task.Run(() => FanatecPlugin.NotifyInstanceChanged()).GetAwaiter().GetResult();
                PumpDispatcher();

                // Changes on the new plugin must reach the notice.
                File.Delete(path);
                profiles.Reload();
                wheelbaseB.RefreshCapabilities();
                Assert.Equal(Visibility.Collapsed, notice.root.Visibility);
                Assert.Null(notice.listLimitations.ItemsSource);

                // Changes on the retired plugin must no longer drive the notice.
                WriteHubProfile(profiles, "wh-notice-swap.json", "WH_SWAP_2", "legacyRevOnOff", 3);
                profiles.Reload();
                wheelbaseA.RefreshCapabilities();
                Assert.Equal(Visibility.Collapsed, notice.root.Visibility);

                // Refreshing the new plugin brings the notice back.
                wheelbaseB.RefreshCapabilities();
                Assert.Equal(Visibility.Visible, notice.root.Visibility);

                notice.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            });
        }
    }
}
