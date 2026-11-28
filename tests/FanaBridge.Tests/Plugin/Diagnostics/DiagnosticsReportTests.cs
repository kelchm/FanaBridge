using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Transport;
using FanaBridge.Diagnostics;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Plugin.Diagnostics
{
    public class DiagnosticsReportTests
    {
        private sealed class FakeTransport : IConnectableTransport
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

        private sealed class FakeBus : IHidBusEnumerator
        {
            public IReadOnlyList<HidDeviceInfo> GetDevices(ushort vendorId) =>
                new[] { new HidDeviceInfo(0x0020, 64, 64, "ClubSport DD") };
        }

        private static byte[] Ff08(byte wire, byte module = 0)
        {
            var b = new byte[64];
            b[0] = 0xFF; b[1] = 0x08;
            b[FanatecIdentity.OffBaseType] = 0x0C;
            b[FanatecIdentity.OffWireCode] = wire;
            b[FanatecIdentity.OffModule] = module;
            return b;
        }

        private static byte WheelWire(string code) =>
            FanatecDeviceTables.Wheels.First(kv => kv.Value == code).Key;

        private static byte HubWire(string code) =>
            FanatecDeviceTables.Hubs.First(kv => kv.Value == code).Key;

        [Fact]
        public void AppendSystemReport_UsesCapturedViewSnapshot_AndNotesWhenLatestRawFrameDiffers()
        {
            var transport = new FakeTransport();
            long now = 0;
            var wb = new FanatecWheelbase(transport, new FakeBus(), () => now);
            Assert.True(wb.AutoConnect());

            byte bmwWire = WheelWire("PSWBMW");
            byte formWire = WheelWire("CSSWFORMV2");

            transport.Identity.Enqueue(Ff08(bmwWire));
            now += 10;
            wb.UpdateIdentity();
            now += 250;
            Assert.True(wb.UpdateIdentity());

            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wb, withDisplayEncoder: false);
            var monitor = new ConnectionMonitor(wb, () => true);
            Assert.True(monitor.TryInitialConnect());
            plugin.InstallConnectionMonitorForTest(monitor);
            var viewBmw = plugin.CaptureView();

            // Commit a different wheel (with distinct firmware bytes) on the live
            // wheelbase after viewBmw was captured.
            var formFrame = Ff08(formWire);
            formFrame[2] = 0x0C; // extended SystemConfig
            formFrame[5] = 2; formFrame[6] = 11; // base fw 2.11
            formFrame[0x1A] = 47;                // wheel fw 47
            transport.Identity.Enqueue(formFrame);
            now += 10;
            wb.UpdateIdentity();
            now += 250;
            Assert.True(wb.UpdateIdentity());
            Assert.Equal("CSSWFORMV2", wb.WheelCode);

            var sb = new StringBuilder();
            DiagnosticsReport.AppendSystemReport(sb, viewBmw, statusDetail: null);
            string output = sb.ToString();

            // Committed fields come from viewBmw, never re-reading wb.Snapshot,
            // and do not mix the live raw frame's firmware onto committed rows.
            Assert.Contains("PSWBMW", output);
            Assert.DoesNotContain("CSSWFORMV2", output);
            var wheelLine = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Single(l => l.TrimStart().StartsWith("Steering wheel:", StringComparison.Ordinal));
            Assert.DoesNotContain("fw ", wheelLine);

            // Raw frame + decoded firmware are labelled as an independently sampled live observation.
            Assert.Contains("Live FF 08 (latest reading — live observation):", output);
            Assert.Contains("Raw note:", output);
            Assert.Contains(string.Format("[0x18]=0x{0:X2}", formWire), output);
            Assert.Contains("Firmware:", output);
            Assert.Contains("wheel=47", output);
        }

        [Fact]
        public void AppendConverterProbe_LabelsResultsAsLiveObservation()
        {
            var transport = new FakeTransport();
            long now = 0;
            var wb = new FanatecWheelbase(transport, new FakeBus(), () => now);
            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wb, withDisplayEncoder: false);

            var sb = new StringBuilder();
            DiagnosticsReport.AppendConverterProbe(sb, plugin.CaptureView());

            Assert.Contains("Converter identity probe (live observation", sb.ToString());
        }

        [Fact]
        public void FormatItmDiagnosticsSection_LabelsItmStatusAsLiveObservation()
        {
            var transport = new FakeTransport();
            long now = 0;
            var wb = new FanatecWheelbase(transport, new FakeBus(), () => now);
            Assert.True(wb.AutoConnect());
            transport.Identity.Enqueue(Ff08(WheelWire("GTSWX")));
            now += 10;
            wb.UpdateIdentity();
            now += 250;
            Assert.True(wb.UpdateIdentity());

            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wb, withDisplayEncoder: false);
            var monitor = new ConnectionMonitor(wb, () => true);
            Assert.True(monitor.TryInitialConnect());
            plugin.InstallConnectionMonitorForTest(monitor);

            // Install an ITM-capable device instance with a live status snapshot.
            var gtswxProfile = FanaBridge.Core.Devices.Profiles.WheelProfileStore.FindByWheelType("GTSWX");
            Assert.NotNull(gtswxProfile);
            var inst = new FanaBridge.Devices.FanatecWheelDeviceInstance(
                new FanaBridge.Core.Devices.Profiles.DeviceConfig
                {
                    Profile = gtswxProfile,
                    Capabilities = new FanaBridge.Core.Devices.Profiles.WheelCapabilities(gtswxProfile),
                },
                panels: null,
                ledHost: new FakeLedModuleHost());
            typeof(FanaBridge.Devices.FanatecWheelDeviceInstance)
                .GetField("_itmDisplay", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(inst, new FanaBridge.Display.Drivers.ItmDisplayDriver(
                    new FanaBridge.Core.Display.Protocol.ItmEncoder(transport)));
            typeof(FanaBridge.Devices.FanatecWheelDeviceInstance)
                .GetField("_itmStatusSnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(inst, "Synced — page 1, 6 params");
            plugin.RegisterDeviceInstance(inst);

            string? section = plugin.FormatItmDiagnosticsSection(plugin.CaptureView());

            Assert.NotNull(section);
            Assert.Contains("ITM display (live observation)", section);
            Assert.Contains("Synced — page 1, 6 params", section);
        }

        [Fact]
        public void DescribeRawFrameMismatch_MatchesCommittedWireCodes_AndIgnoresNonHubModuleByte()
        {
            var transport = new FakeTransport();
            long now = 0;
            var wb = new FanatecWheelbase(transport, new FakeBus(), () => now);
            Assert.True(wb.AutoConnect());

            byte bmwWire = WheelWire("PSWBMW");
            transport.Identity.Enqueue(Ff08(bmwWire, module: 0x55));
            now += 10;
            wb.UpdateIdentity();
            now += 250;
            Assert.True(wb.UpdateIdentity());

            // Non-hub wheel with stray 0x1F byte matches committed snapshot (ModuleWireCode == 0).
            Assert.Null(DiagnosticsReport.DescribeRawFrameMismatch(wb.LastRawReport, wb.Snapshot));

            // Hub with PBME committed, then latest reading has PBMR -> mismatch reported.
            byte hubWire = HubWire("PHUB");
            transport.Identity.Enqueue(Ff08(hubWire, module: 0x01));
            now += 10;
            wb.UpdateIdentity();
            now += 250;
            Assert.True(wb.UpdateIdentity());
            Assert.Null(DiagnosticsReport.DescribeRawFrameMismatch(wb.LastRawReport, wb.Snapshot));

            transport.Identity.Enqueue(Ff08(hubWire, module: 0x02));
            now += 10;
            wb.UpdateIdentity(); // settling toward PBMR

            string? note = DiagnosticsReport.DescribeRawFrameMismatch(wb.LastRawReport, wb.Snapshot);
            Assert.NotNull(note);
            Assert.Contains("[0x1F]=0x02", note);
        }
    }
}
