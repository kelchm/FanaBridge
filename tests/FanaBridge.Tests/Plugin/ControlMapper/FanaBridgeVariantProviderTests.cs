using FanaBridge.ControlMapper;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Profiles;
using Xunit;

namespace FanaBridge.Tests.Plugin.ControlMapper
{
    /// <summary>
    /// Covers the pure variant-string logic of <see cref="FanaBridgeVariantProvider"/>:
    /// the stock-compatible id (<see cref="FanaBridgeVariantProvider.FormatStockVariant"/>),
    /// the friendly display name (<see cref="FanaBridgeVariantProvider.FormatFriendlyName"/>),
    /// and the claim gate (vendor id + connected-base product id) on
    /// <see cref="FanaBridgeVariantProvider.GetVariant"/>. No hardware / no live plugin required.
    /// </summary>
    public class FanaBridgeVariantProviderTests
    {
        [Fact]
        public void VendorId_MatchesFanatec()
            => Assert.Equal(0x0EB7, FanaBridgeVariantProvider.FanatecVendorId);

        // ── stock-compatible variant id (the match key) ──────────────────
        [Theory]
        [InlineData("PSWBMW", null, "FS_WHEEL_SWTYPE_PSWBMW")]
        [InlineData("PSWBMW", "", "FS_WHEEL_SWTYPE_PSWBMW")]
        [InlineData("PHUB", "PBME", "FS_WHEEL_SWTYPE_PHUB_PBME")]
        [InlineData("PHUB", "PBMR", "FS_WHEEL_SWTYPE_PHUB_PBMR")]
        [InlineData("CSSWFORMV3", null, "FS_WHEEL_SWTYPE_CSSWFORMV3")] // newer wheel stock never knew, emitted as-is
        [InlineData("CSUHV2", "UNKNOWN03", "FS_WHEEL_SWTYPE_CSUHV2_UNKNOWN03")] // not the hub's own variant
        public void FormatStockVariant_BuildsStockCompatibleId(string wheel, string? module, string expected)
            => Assert.Equal(expected, FanaBridgeVariantProvider.FormatStockVariant(wheel, module));

        [Fact]
        public void FormatStockVariant_MapsKnownCodeDivergence_PswbentToBentley()
            => Assert.Equal("FS_WHEEL_SWTYPE_BENTLEY",
                FanaBridgeVariantProvider.FormatStockVariant("PSWBENT", null));

        [Theory]
        [InlineData(null, null)]
        [InlineData("", "PBMR")]
        public void FormatStockVariant_NoWheelCode_ReturnsNull(string? wheel, string? module)
            => Assert.Null(FanaBridgeVariantProvider.FormatStockVariant(wheel, module));

        // ── friendly display name (applied as CustomName) ────────────────
        [Theory]
        [InlineData("PHUB", "PBMR", "Podium Hub + Button Module Rally")]
        [InlineData("PHUB", "PBME", "Podium Hub + Button Module Endurance")]
        [InlineData("PSWBMW", null, "Podium BMW M4 GT3")]
        [InlineData("CSUHV2", "UNKNOWN03", "ClubSport Universal Hub V2 + Unknown module (0x03)")]
        public void FormatFriendlyName_UsesTableNames(string wheel, string? module, string expected)
            => Assert.Equal(expected, FanaBridgeVariantProvider.FormatFriendlyName(wheel, module));

        [Theory]
        [InlineData("ZZWHEEL", null, "ZZWHEEL")]
        [InlineData("ZZWHEEL", "ZZMOD", "ZZWHEEL + ZZMOD")]
        public void FormatFriendlyName_UnknownCodes_FallBackToRawCode(string wheel, string? module, string expected)
            => Assert.Equal(expected, FanaBridgeVariantProvider.FormatFriendlyName(wheel, module));

        [Fact]
        public void FormatFriendlyName_NoWheelCode_ReturnsNull()
            => Assert.Null(FanaBridgeVariantProvider.FormatFriendlyName(null, "PBMR"));

        // ── GetVariant claim gate (VID + connected-base PID) ─────────────
        [Fact]
        public void GetVariant_NonFanatecVendor_ReturnsNull()
            => Assert.Null(new FanaBridgeVariantProvider().GetVariant(0x1234, 0x0001));

        [Fact]
        public void GetVariant_FanatecVendor_NoLiveWheel_ReturnsNull()
            // No FanatecPlugin.Instance in a unit-test context, so the gate sees no
            // connected base and resolves to null without throwing.
            => Assert.Null(new FanaBridgeVariantProvider()
                .GetVariant(FanaBridgeVariantProvider.FanatecVendorId, 0x0020));

        [Fact]
        public void ShouldClaim_MatchingVendorAndConnectedPid_True()
            => Assert.True(FanaBridgeVariantProvider.ShouldClaim(
                FanaBridgeVariantProvider.FanatecVendorId, 0x0020, baseConnected: true, connectedProductId: 0x0020));

        [Fact]
        public void ShouldClaim_NonFanatecVendor_False()
            => Assert.False(FanaBridgeVariantProvider.ShouldClaim(
                0x1234, 0x0020, baseConnected: true, connectedProductId: 0x0020));

        [Fact] // standalone Fanatec pedals/handbrake, or a base we aren't driving
        public void ShouldClaim_DifferentFanatecPid_False()
            => Assert.False(FanaBridgeVariantProvider.ShouldClaim(
                FanaBridgeVariantProvider.FanatecVendorId, 0x0005, baseConnected: true, connectedProductId: 0x0020));

        [Fact]
        public void ShouldClaim_NoBaseConnected_False()
            => Assert.False(FanaBridgeVariantProvider.ShouldClaim(
                FanaBridgeVariantProvider.FanatecVendorId, 0x0020, baseConnected: false, connectedProductId: 0));

        [Fact]
        public void ShouldClaim_ConnectedPidZero_False()
            => Assert.False(FanaBridgeVariantProvider.ShouldClaim(
                FanaBridgeVariantProvider.FanatecVendorId, 0x0020, baseConnected: true, connectedProductId: 0));

        [Fact]
        public void Poll_WithNoLiveWheel_DoesNotThrow()
            => new FanaBridgeVariantProvider().Poll();

        // ── Snapshot-based resolution ────────────────────────────────────

        private static WheelbaseSnapshot Snapshot(
            bool connected, int pid, string? wheelCode, string? moduleCode = null, WheelCapabilities? caps = null) =>
            new WheelbaseSnapshot(
                connected: connected,
                productId: pid,
                productName: connected ? "ClubSport DD" : null,
                wheelChangeCount: 1,
                identityStable: true,
                baseType: 0x0C,
                baseCode: "CSDDPlus",
                wheelDetected: wheelCode != null,
                wheelCode: wheelCode,
                wheelWireCode: wheelCode != null ? (byte)0x0B : (byte)0,
                isHub: moduleCode != null,
                moduleCode: moduleCode,
                moduleWireCode: moduleCode != null ? (byte)0x02 : (byte)0,
                isSrmConverter: false,
                srmKitFirmware: null,
                capabilities: caps ?? WheelCapabilities.None);

        [Fact]
        public void ResolveForSnapshot_UsesSingleSnapshotForPidGateAndVariant()
        {
            var hub = Snapshot(connected: true, pid: 0x0020, wheelCode: "PHUB", moduleCode: "PBMR");

            Assert.Equal("FS_WHEEL_SWTYPE_PHUB_PBMR",
                FanaBridgeVariantProvider.ResolveForSnapshot(hub, FanaBridgeVariantProvider.FanatecVendorId, 0x0020));
            Assert.Null(
                FanaBridgeVariantProvider.ResolveForSnapshot(hub, FanaBridgeVariantProvider.FanatecVendorId, 0x0005));
            Assert.Null(
                FanaBridgeVariantProvider.ResolveForSnapshot(
                    Snapshot(connected: false, pid: 0x0020, wheelCode: "PHUB", moduleCode: "PBMR"),
                    FanaBridgeVariantProvider.FanatecVendorId, 0x0020));
        }

        [Fact]
        public void ComputeFriendlyName_And_IsDefaultName_UseSnapshotCapabilitiesAndIdentity()
        {
            var caps = new WheelCapabilities(new WheelProfile
            {
                Id = "PHUB_PBMR",
                Name = "Podium Hub + Rally Full",
                ShortName = "Podium Rally",
            });
            var snap = Snapshot(connected: true, pid: 0x0020, wheelCode: "PHUB", moduleCode: "PBMR", caps: caps);

            Assert.Equal("Podium Rally", FanaBridgeVariantProvider.ComputeFriendlyName(snap));
            Assert.True(FanaBridgeVariantProvider.IsFanaBridgeDefaultName(snap, "Podium Rally"));
            Assert.True(FanaBridgeVariantProvider.IsFanaBridgeDefaultName(snap, "Podium Hub + Rally Full"));
            Assert.True(FanaBridgeVariantProvider.IsFanaBridgeDefaultName(snap, "Podium Hub + Button Module Rally"));
            Assert.False(FanaBridgeVariantProvider.IsFanaBridgeDefaultName(snap, "My Custom Name"));
            Assert.Null(FanaBridgeVariantProvider.ComputeFriendlyName(WheelbaseSnapshot.Empty));
        }

        [Fact]
        public void GetVariantForSnapshot_RespectsIsActiveGate()
        {
            var snap = Snapshot(connected: true, pid: 0x0020, wheelCode: "PSWBMW");
            var provider = new FanaBridgeVariantProvider();

            Assert.Equal("FS_WHEEL_SWTYPE_PSWBMW",
                provider.GetVariantForSnapshot(snap, FanaBridgeVariantProvider.FanatecVendorId, 0x0020));

            provider.IsActive = false;
            Assert.Null(provider.GetVariantForSnapshot(snap, FanaBridgeVariantProvider.FanatecVendorId, 0x0020));
        }
    }
}
