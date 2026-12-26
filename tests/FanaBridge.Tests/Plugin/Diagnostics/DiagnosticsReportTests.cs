using System.Text;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Diagnostics;
using Xunit;

namespace FanaBridge.Tests.Plugin.Diagnostics
{
    public class DiagnosticsReportTests
    {
        private static byte[] RawFf08(byte baseType, byte wire, byte module = 0)
        {
            var r = new byte[64];
            r[0] = 0xFF;
            r[1] = 0x08;
            r[FanatecIdentity.OffBaseType] = baseType;
            r[FanatecIdentity.OffWireCode] = wire;
            r[FanatecIdentity.OffModule] = module;
            return r;
        }

        [Fact]
        public void AppendSystemReport_RendersSnapshotIdentityAndSettlingMarker()
        {
            var caps = new WheelCapabilities(new WheelProfile
            {
                Id = "PHUB_PBMR",
                Name = "Podium Hub + Rally",
            });
            var snap = new WheelbaseSnapshot(
                connected: true, productId: 0x0020, productName: "ClubSport DD+", wheelChangeCount: 1,
                identityStable: false, baseType: 0x0C, baseCode: "CSDDPlus",
                wheelDetected: true, wheelCode: "PHUB", wheelWireCode: 0x0B,
                isHub: true, moduleCode: "PBMR", moduleWireCode: 0x02,
                isSrmConverter: false, srmKitFirmware: null, capabilities: caps);

            var sb = new StringBuilder();
            DiagnosticsReport.AppendSystemReport(
                sb, snap, RawFf08(0x0C, 0x0B, 0x02), connected: true, statusDetail: null);
            string text = sb.ToString();

            Assert.Contains("Connected:      True", text);
            Assert.Contains("CSDDPlus", text);
            Assert.Contains("PHUB [hub]", text);
            Assert.Contains("PBMR", text);
            Assert.Contains("PHUB_PBMR  (settling)", text);
            Assert.Contains("\"Podium Hub + Rally\"", text);
        }

        [Fact]
        public void AppendSystemReport_RendersSrmConverterSnapshotWithoutRawFf08()
        {
            var snap = new WheelbaseSnapshot(
                connected: true, productId: 0x0005, productName: "SRM", wheelChangeCount: 1,
                identityStable: true, baseType: 0, baseCode: null,
                wheelDetected: true, wheelCode: "CSSWFORMV2", wheelWireCode: 0x0A,
                isHub: false, moduleCode: null, moduleWireCode: 0,
                isSrmConverter: true, srmKitFirmware: "6.12", capabilities: WheelCapabilities.None);

            var sb = new StringBuilder();
            DiagnosticsReport.AppendSystemReport(sb, snap, raw: null, connected: true, statusDetail: null);
            string text = sb.ToString();

            Assert.Contains("SRM Conversion Kit", text);
            Assert.Contains("CSSWFORMV2", text);
            Assert.Contains("6.12", text);
        }

        [Fact]
        public void AppendSystemReport_ForAKitThatAlsoSentFf08_DoesNotNameTheBaseItEmulates()
        {
            var snap = new WheelbaseSnapshot(
                connected: true, productId: 0x0005, productName: "SRM", wheelChangeCount: 1,
                identityStable: true, baseType: 0, baseCode: null,
                wheelDetected: true, wheelCode: "PHUB", wheelWireCode: 0x0C,
                isHub: true, moduleCode: "PBMR", moduleWireCode: 0x02,
                isSrmConverter: true, srmKitFirmware: "6.12", capabilities: WheelCapabilities.None);

            var sb = new StringBuilder();
            DiagnosticsReport.AppendSystemReport(
                sb, snap, RawFf08(0x05, 0x0C, 0x02), connected: true, statusDetail: null);
            string text = sb.ToString();

            Assert.Contains("SRM Conversion Kit", text);
            Assert.Contains("6.12", text);
            Assert.Contains("FF 08 05", text);          // the raw report is still there to read
            Assert.DoesNotContain("Wheelbase:", text);
            Assert.Contains("PBMR", text);
            Assert.DoesNotContain("UNVALIDATED", text); // the module came from FF 08, not the kit's reply
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AppendSystemReport_NamesAModuleNobodyKnowsByItsByte(bool conversionKit)
        {
            var snap = new WheelbaseSnapshot(
                connected: true, productId: 0x0020, productName: "ClubSport DD+", wheelChangeCount: 1,
                identityStable: true, baseType: (byte)(conversionKit ? 0 : 0x0C),
                baseCode: conversionKit ? null : "CSDDPlus",
                wheelDetected: true, wheelCode: "CSUHV2", wheelWireCode: 0x15,
                isHub: true, moduleCode: FanatecIdentity.DecodeModule(0x03), moduleWireCode: 0x03,
                isSrmConverter: conversionKit, srmKitFirmware: conversionKit ? "6.12" : null,
                capabilities: WheelCapabilities.None);

            var sb = new StringBuilder();
            DiagnosticsReport.AppendSystemReport(
                sb, snap, conversionKit ? null : RawFf08(0x0C, 0x15, 0x03), connected: true, statusDetail: null);
            string text = sb.ToString();

            Assert.Contains("CSUHV2 [hub]", text);
            // The module's own row, not the identifier that also carries the code.
            Assert.Contains(text.Split('\n'), line => line.Contains("Button module:") && line.Contains("UNKNOWN03"));
            Assert.DoesNotContain("(none)", text);
        }

        [Fact]
        public void AppendSystemReport_WhenDisconnected_IncludesStatusDetail()
        {
            var sb = new StringBuilder();
            DiagnosticsReport.AppendSystemReport(
                sb, WheelbaseSnapshot.Empty, raw: null, connected: false, statusDetail: "col03 interface held");
            string text = sb.ToString();

            Assert.Contains("Connected:      False", text);
            Assert.Contains("col03 interface held", text);
            Assert.Contains("no FF 08 captured", text);
        }
    }
}
