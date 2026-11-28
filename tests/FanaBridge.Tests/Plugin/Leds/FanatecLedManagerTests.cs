using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Transport;
using FanaBridge.Leds;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Plugin.Leds
{
    /// <summary>
    /// Tests the real <see cref="FanatecLedManager"/> lifecycle (driver creation,
    /// <c>HotSwapIfNeeded</c>, hardware clear on <c>Close</c>, and backoff reset on
    /// recovery) against a real <see cref="FanatecWheelbase"/> and
    /// <see cref="FanatecPlugin"/>.
    /// </summary>
    public class FanatecLedManagerTests
    {
        private sealed class RecordingTransport : IConnectableTransport
        {
            private readonly object _lock = new object();
            private readonly List<byte[]> _col03 = new List<byte[]>();

            public bool Connected;
            public FakeReportStream Identity { get; } = new FakeReportStream();

            public bool Connect(int productId) { Connected = true; return true; }
            public void Disconnect() => Connected = false;
            public void Dispose() => Disconnect();
            public bool IsConnected => Connected;
            public bool IsDevicePresent => Connected;
            public FanatecTransport.TransportConnectStatus LastConnectStatus =>
                FanatecTransport.TransportConnectStatus.Connected;

            public bool SendCol03(byte[] data)
            {
                lock (_lock)
                    _col03.Add((byte[])data.Clone());
                return true;
            }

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

            public byte[][] Col03 { get { lock (_lock) return _col03.ToArray(); } }
            public void ClearRecorded() { lock (_lock) _col03.Clear(); }
        }

        private sealed class FakeBus : IHidBusEnumerator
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

        private static FanatecPlugin PluginWithHub(
            string hubCode, out FanatecWheelbase wheelbase, out RecordingTransport transport)
        {
            var t = new RecordingTransport();
            transport = t;
            var clock = new Clock();
            wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());

            t.Identity.Enqueue(Ff08Hub(hubCode));
            clock.T += 10;
            wheelbase.UpdateIdentity();
            clock.T += 250;
            Assert.True(wheelbase.UpdateIdentity());

            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder: false);
            plugin.InstallEncodersForTest();
            return plugin;
        }

        private static string WriteHubProfile(
            TempUserProfiles profiles, string fileName, string id, int revLeds)
        {
            var leds = new List<string>();
            for (int i = 0; i < revLeds; i++)
                leds.Add("{ \"channel\": \"revRgb\", \"hwIndex\": " + i +
                    ", \"role\": \"rev\", \"label\": \"Rev " + (i + 1) + "\" }");

            return profiles.WriteJson(fileName,
                "{ \"schemaVersion\": 2, \"id\": \"" + id + "\", " +
                "\"name\": \"" + id + "\", " +
                "\"match\": { \"wheelType\": \"WHEELHUB\" }, " +
                "\"display\": \"none\", " +
                "\"leds\": [ " + string.Join(", ", leds) + " ] }");
        }

        private static void AssertSingleRevClearReport(RecordingTransport transport)
        {
            var revClear = Assert.Single(transport.Col03, r => r[2] == 0x00);
            for (int i = 3; i < revClear.Length; i++)
                Assert.Equal(0, revClear[i]);
        }

        [Fact]
        public void HotSwapIfNeeded_DeletedProfileBeforeFirstObservation_ClosesActiveDriverAndClearsHardware()
        {
            // Pins the #137 ordering bug: if a driver was built via EnsureConnected()
            // before HotSwapIfNeeded ever ran, _lastObservedProfile was still null,
            // so HotSwapIfNeeded(WheelCapabilities.None) must still recognise the
            // transition and tear down the active driver.
            using var profiles = new TempUserProfiles();
            string path = WriteHubProfile(profiles, "wh-led-1.json", "WH_LED_1", revLeds: 4);
            profiles.Reload();

            var profile = WheelProfileStore.GetById("WH_LED_1");
            Assert.NotNull(profile);
            var config = new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) };
            var plugin = PluginWithHub("WHEELHUB", out var wheelbase, out var transport);

            var manager = new FanatecLedManager(config, () => plugin);
            try
            {
                manager.EnsureConnected();
                Assert.NotNull(manager.GetDriverInstance());
                Assert.True(manager.IsConnected());

                File.Delete(path);
                profiles.Reload();
                wheelbase.RefreshCapabilities();
                Assert.Same(WheelCapabilities.None, wheelbase.CurrentCapabilities);

                transport.ClearRecorded();
                manager.HotSwapIfNeeded(plugin.ResolveCapsFor(config));

                Assert.Null(manager.GetDriverInstance());
                Assert.False(manager.IsConnected());
                AssertSingleRevClearReport(transport);

                // Subsequent GetDriver/EnsureConnected must not rebuild from stale registration caps.
                Assert.Null(manager.GetDriver());
                manager.EnsureConnected();
                Assert.Null(manager.GetDriverInstance());
                Assert.False(manager.IsConnected());
            }
            finally
            {
                manager.Dispose();
            }
        }

        [Fact]
        public void HotSwapIfNeeded_DeletedProfileAfterNormalObservation_ClosesOnceAndRepeatedCallsNoOp()
        {
            using var profiles = new TempUserProfiles();
            string path = WriteHubProfile(profiles, "wh-led-2.json", "WH_LED_2", revLeds: 4);
            profiles.Reload();

            var profile = WheelProfileStore.GetById("WH_LED_2");
            Assert.NotNull(profile);
            var config = new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) };
            var plugin = PluginWithHub("WHEELHUB", out var wheelbase, out var transport);

            var manager = new FanatecLedManager(config, () => plugin);
            try
            {
                manager.HotSwapIfNeeded(plugin.ResolveCapsFor(config));
                manager.EnsureConnected();
                Assert.NotNull(manager.GetDriverInstance());

                File.Delete(path);
                profiles.Reload();
                wheelbase.RefreshCapabilities();

                transport.ClearRecorded();
                manager.HotSwapIfNeeded(plugin.ResolveCapsFor(config));
                Assert.Null(manager.GetDriverInstance());
                AssertSingleRevClearReport(transport);

                // Repeated empty-caps frames must not keep closing or writing.
                transport.ClearRecorded();
                manager.HotSwapIfNeeded(plugin.ResolveCapsFor(config));
                manager.HotSwapIfNeeded(plugin.ResolveCapsFor(config));
                Assert.Empty(transport.Col03);
            }
            finally
            {
                manager.Dispose();
            }
        }

        [Fact]
        public void HotSwapIfNeeded_BareProfileOverride_ClosesActiveDriverAndRefusesRebuild()
        {
            using var profiles = new TempUserProfiles();
            WriteHubProfile(profiles, "wh-led-3.json", "WH_LED_3", revLeds: 4);
            WriteHubProfile(profiles, "wh-bare.json", "WH_BARE", revLeds: 0);
            profiles.Reload();

            var initial = WheelProfileStore.GetById("WH_LED_3");
            Assert.NotNull(initial);
            var config = new DeviceConfig { Profile = initial, Capabilities = new WheelCapabilities(initial) };
            var plugin = PluginWithHub("WHEELHUB", out var wheelbase, out var transport);
            plugin.SetProfileOverrides(new Dictionary<string, string> { ["WHEELHUB"] = "WH_LED_3" });
            wheelbase.RefreshCapabilities();

            var manager = new FanatecLedManager(config, () => plugin);
            try
            {
                manager.HotSwapIfNeeded(plugin.ResolveCapsFor(config));
                manager.EnsureConnected();
                Assert.NotNull(manager.GetDriverInstance());

                // Switch override to a bare profile (Profile != null, AllLedCount == 0).
                plugin.SetProfileOverrides(new Dictionary<string, string> { ["WHEELHUB"] = "WH_BARE" });
                wheelbase.RefreshCapabilities();
                var bareCaps = plugin.ResolveCapsFor(config);
                Assert.Equal("WH_BARE", bareCaps.Profile?.Id);
                Assert.Equal(0, bareCaps.AllLedCount);

                transport.ClearRecorded();
                manager.HotSwapIfNeeded(bareCaps);

                Assert.Null(manager.GetDriverInstance());
                AssertSingleRevClearReport(transport);
                Assert.Null(manager.GetDriver());
                manager.EnsureConnected();
                Assert.Null(manager.GetDriverInstance());
                Assert.False(manager.IsConnected());
            }
            finally
            {
                manager.Dispose();
            }
        }

        [Fact]
        public void HotSwapIfNeeded_ProfileRestoredAfterEmpty_ResetsBackoffAndRebuildsImmediately()
        {
            using var profiles = new TempUserProfiles();
            string path = WriteHubProfile(profiles, "wh-led-4.json", "WH_LED_4", revLeds: 4);
            profiles.Reload();

            var initial = WheelProfileStore.GetById("WH_LED_4");
            Assert.NotNull(initial);
            var config = new DeviceConfig { Profile = initial, Capabilities = new WheelCapabilities(initial) };
            var plugin = PluginWithHub("WHEELHUB", out var wheelbase, out _);

            // Delete profile first, then trigger EnsureConnected() so base manager
            // enters reconnect backoff after GetDriver() returns null.
            File.Delete(path);
            profiles.Reload();
            wheelbase.RefreshCapabilities();

            var manager = new FanatecLedManager(config, () => plugin);
            try
            {
                manager.HotSwapIfNeeded(plugin.ResolveCapsFor(config));
                manager.EnsureConnected();
                Assert.Null(manager.GetDriverInstance());
                Assert.False(manager.IsConnected());

                // Restore a profile -> HotSwapIfNeeded clears reconnect backoff so the
                // very next EnsureConnected() immediately builds a working driver.
                WriteHubProfile(profiles, "wh-led-4.json", "WH_LED_4_NEW", revLeds: 6);
                profiles.Reload();
                wheelbase.RefreshCapabilities();

                manager.HotSwapIfNeeded(plugin.ResolveCapsFor(config));
                manager.EnsureConnected();
                Assert.NotNull(manager.GetDriverInstance());
                Assert.True(manager.IsConnected());
            }
            finally
            {
                manager.Dispose();
            }
        }
    }
}
