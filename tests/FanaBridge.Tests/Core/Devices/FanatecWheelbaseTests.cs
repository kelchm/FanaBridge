using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Tests.TestDoubles;
using FanaBridge.Core.Transport;
using Xunit;

namespace FanaBridge.Tests.Core.Devices
{
    /// <summary>
    /// Tests for the wheelbase identity state machine — the layer where field
    /// bugs have historically lived (settle/commit ordering, SRM precedence,
    /// the full disconnect reset). Runs against injected fakes: a connectable
    /// transport with scriptable family streams, a scripted HID bus, and a
    /// manual clock.
    /// </summary>
    public class FanatecWheelbaseTests
    {
        // ── Test doubles ─────────────────────────────────────────────────

        private sealed class FakeTransport : IConnectableTransport
        {
            public bool ConnectResult = true;
            public int ConnectedPid;
            public int DisconnectCount;
            public bool Connected;

            public FakeReportStream Identity { get; } = new FakeReportStream();
            public FakeReportStream Itm { get; } = new FakeReportStream();
            public FakeReportStream Srm { get; } = new FakeReportStream();
            public List<byte[]> Sent { get; } = new List<byte[]>();

            public bool Connect(int productId)
            {
                ConnectedPid = productId;
                Connected = ConnectResult;
                return ConnectResult;
            }

            public void Disconnect() { DisconnectCount++; Connected = false; }
            public void Dispose() => Disconnect();

            public bool IsConnected => Connected;
            public bool IsDevicePresent => Connected;
            public FanatecTransport.TransportConnectStatus LastConnectStatus =>
                Connected ? FanatecTransport.TransportConnectStatus.Connected
                          : FanatecTransport.TransportConnectStatus.NoDeviceForPid;

            // When set, the replies to an FF 08 frame are enqueued onto the
            // Identity stream — models the device responding to the connect-time
            // enable/trigger elicit (ReadInitial flushes the stream first, so
            // pre-seeding cannot reach that path).
            public Queue<byte[]> RespondOnSend { get; } = new Queue<byte[]>();

            // What a conversion kit answers each DE FA query with; null for a
            // genuine base, which does not answer.
            public byte[]? KitReply;

            public Action? OnFf08Sent;

            public bool SendCol03(byte[] data)
            {
                Sent.Add((byte[])data.Clone());
                if (ContainsDeFa(data))
                {
                    if (KitReply != null) Srm.Enqueue(KitReply);
                    return true;
                }
                OnFf08Sent?.Invoke();
                while (RespondOnSend.Count > 0)
                    Identity.Enqueue(RespondOnSend.Dequeue());
                return true;
            }

            public bool SendCol01(byte[] data) => true;
            public IReportStream IdentityReports => Identity;
            public IReportStream ItmReports => Itm;
            public IReportStream SrmReports => Srm;
            public IReportStream TuningReports => FakeReportStream.Empty;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col03MaxInputReportLength => 64;
            public int Col01MaxInputReportLength => 34;
            public IDisposable BeginBatch() => new NoOp();
            private sealed class NoOp : IDisposable { public void Dispose() { } }
        }

        private sealed class FakeBus : IHidBusEnumerator
        {
            public List<HidDeviceInfo> Devices = new List<HidDeviceInfo>();
            public IReadOnlyList<HidDeviceInfo> GetDevices(ushort vendorId) => Devices;
        }

        private sealed class Clock { public long T; public long Now() => T; }

        private static FanatecWheelbase Make(out FakeTransport t, out FakeBus bus, out Clock clock)
        {
            t = new FakeTransport();
            bus = new FakeBus();
            clock = new Clock();
            return new FanatecWheelbase(t, bus, clock.Now);
        }

        // Wire codes resolved from the decode tables rather than hardcoded, so a
        // table correction can't silently strand these tests on stale bytes.
        private static byte WheelWire(string code) =>
            FanatecDeviceTables.Wheels.First(kv => kv.Value == code).Key;
        private static byte HubWire(string code) =>
            FanatecDeviceTables.Hubs.First(kv => kv.Value == code).Key;

        // A pushed FF 08 system report: signature at offset 0, identity bytes at
        // the FanatecIdentity offsets.
        private static byte[] Ff08(byte baseType, byte wire, byte module = 0)
        {
            var b = new byte[64];
            b[0] = 0xFF; b[1] = 0x08;
            b[FanatecIdentity.OffBaseType] = baseType;
            b[FanatecIdentity.OffWireCode] = wire;
            b[FanatecIdentity.OffModule] = module;
            return b;
        }

        // Real 0xDD capture (kit fw 6.12, CSSWFORMV2) — same bytes pinned in
        // SrmConverterIdentityTests.
        private static byte[] SrmReply() =>
            new byte[] { 0xFF, 0xDD, 0x06, 0x12, 0x0A, 0x2F, 0x00, 0x00 };

        private static bool ContainsDeFa(byte[] frame)
        {
            for (int i = 0; i + 1 < frame.Length; i++)
                if (frame[i] == 0xDE && frame[i + 1] == 0xFA) return true;
            return false;
        }

        // Connects and commits a settled identity: enqueue → drain → settle → commit.
        private static void CommitIdentity(FanatecWheelbase wb, FakeTransport t, Clock clock, byte[] frame)
        {
            t.Identity.Enqueue(frame);
            clock.T += 10;
            wb.UpdateIdentity();               // drained + offered to the settler
            clock.T += 250;                    // ride out the 200 ms settle window
            Assert.True(wb.UpdateIdentity());  // committed
        }

        // ── Discovery / base-PID selection ────────────────────────────────

        [Fact]
        public void AutoConnect_NoDevices_FailsWithReason()
        {
            var wb = Make(out var t, out _, out _);

            Assert.False(wb.AutoConnect());
            Assert.Contains("No Fanatec devices", wb.LastConnectError);
            Assert.Equal(0, t.ConnectedPid);
        }

        [Fact]
        public void AutoConnect_PicksTheCol03CapableDevice()
        {
            var wb = Make(out var t, out var bus, out _);
            bus.Devices.Add(new HidDeviceInfo(0x1839, 8, 8, "Pedals"));          // accessory
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "ClubSport DD"));  // the base

            Assert.True(wb.AutoConnect());
            Assert.Equal(0x0020, t.ConnectedPid);
            Assert.Equal(0x0020, wb.ConnectedProductId);
            Assert.Equal("ClubSport DD", wb.ProductName);
            Assert.Null(wb.LastConnectError);
        }

        [Fact]
        public void AutoConnect_InputOnly64ByteInterface_StillAdopted()
        {
            // Looser than the transport's col03 check on purpose: a 64-byte INPUT
            // qualifies, so an input-only base is adopted here and the transport
            // reports NoCol03Interface instead of the base silently vanishing.
            var wb = Make(out var t, out var bus, out _);
            bus.Devices.Add(new HidDeviceInfo(0x0E03, 8, 64, "CSL Elite"));

            Assert.True(wb.AutoConnect());
            Assert.Equal(0x0E03, t.ConnectedPid);
        }

        [Fact]
        public void PickBasePid_AllDescriptorQueriesFailed_FallsBackToFirstPid()
        {
            // -1 = descriptor query threw on a busy handle; unknown, not a mismatch.
            var devices = new List<HidDeviceInfo>
            {
                new HidDeviceInfo(0x1111, -1, -1, null),
                new HidDeviceInfo(0x2222, -1, -1, null),
            };

            Assert.Equal(0x1111, FanatecWheelbase.PickBasePid(devices));
        }

        [Fact]
        public void Connect_TransportFailure_SurfacesCategorisedReason()
        {
            var wb = Make(out var t, out var bus, out _);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "ClubSport DD"));
            t.ConnectResult = false;

            Assert.False(wb.AutoConnect());
            Assert.Contains("powered off, unplugged", wb.LastConnectError);
        }

        // ── FF 08 identity: drain → settle → commit ───────────────────────

        [Theory]
        [InlineData("\"leds\": null")]
        [InlineData("\"leds\": [ { \"channel\": \"revRgb\", \"hwIndex\": 0, \"role\": \"rev\" },, " +
            "{ \"channel\": \"revRgb\", \"hwIndex\": 1, \"role\": \"rev\" } ]")]
        public void Identity_Commits_WhenTheWheelsUserProfileIsMalformed(string leds)
        {
            // Issue #189: resolving such a profile threw out of UpdateIdentity,
            // which the connection monitor answers by reconnecting.
            using var profiles = new TempUserProfiles();
            profiles.WriteJson("fb189-attached.json", "{ \"schemaVersion\": 2, \"id\": \"PSWBMW\", " +
                "\"match\": { \"wheelType\": \"PSWBMW\" }, \"display\": \"basic\", " + leds + " }");
            profiles.Reload();

            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));

            Assert.True(wb.WheelDetected);
            Assert.NotNull(wb.CurrentCapabilities.Profile);
        }

        [Fact]
        public void Identity_CommitsOnlyAfterSettling()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;

            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 10;
            Assert.False(wb.UpdateIdentity());   // offered, still settling
            Assert.False(wb.IdentityStable);
            Assert.False(wb.WheelDetected);      // nothing committed yet
            Assert.Equal(0, wheelChanged);

            clock.T += 250;                      // quiet past the 200 ms window
            Assert.True(wb.UpdateIdentity());    // committed

            Assert.True(wb.IdentityStable);
            Assert.True(wb.WheelDetected);
            Assert.True(wb.WheelIdentified);
            Assert.True(wb.HasIdentity);
            Assert.Equal("PSWBMW", wb.WheelCode);
            Assert.Equal(0x0C, wb.BaseType);
            Assert.False(wb.IsHub);
            Assert.Null(wb.ModuleCode);
            Assert.Equal(1, wheelChanged);
        }

        [Fact]
        public void Identity_HubWithModule_DecodesBoth()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            CommitIdentity(wb, t, clock, Ff08(0x0C, HubWire("PHUB"), module: 0x02));

            Assert.True(wb.IsHub);
            Assert.Equal("PHUB", wb.WheelCode);
            Assert.Equal("PBMR", wb.ModuleCode);
            Assert.Equal(0x02, wb.ModuleWireCode);
        }

        [Fact]
        public void Identity_UnchangedRepush_DoesNotRecommit()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));

            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;

            // The firmware re-pushing the same identity (reconnect flap) must not
            // re-fire WheelChanged — that's what the settler's change detection is for.
            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 10;
            Assert.False(wb.UpdateIdentity());
            clock.T += 250;
            Assert.False(wb.UpdateIdentity());
            Assert.Equal(0, wheelChanged);
            Assert.True(wb.IdentityStable);
        }

        [Fact]
        public void Identity_ReEnableCadence_KeepsPushSubscriptionAlive()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            t.Sent.Clear();

            clock.T += 9_000;
            wb.UpdateIdentity();
            Assert.DoesNotContain(t.Sent, f => f[0] == 0xFF && f[1] == 0x08 && f[2] == 0x01); // not yet

            clock.T += 1_100;                    // past the 10 s re-enable cadence
            wb.UpdateIdentity();
            Assert.Contains(t.Sent, f => f[0] == 0xFF && f[1] == 0x08 && f[2] == 0x01);       // FF 08 enable
        }

        // ── SRM converter identity ────────────────────────────────────────

        // What a kit on firmware 6.12 sent as its FF 08 system report: a CSL
        // Elite+ (PS4), base type 5, with the wheel its 0xDD reply also names.
        private static byte[] KitFf08()
        {
            var b = Ff08(0x05, WheelWire("CSSWFORMV2"));
            b[4] = 0x01; b[5] = 0xB5; b[6] = 0x02;
            return b;
        }

        // The same kit's reply with nothing attached to it.
        private static byte[] SrmReplyNoWheel() =>
            new byte[] { 0xFF, 0xDD, 0x06, 0x12, 0x00, 0x00, 0x00, 0x00 };

        [Theory]
        [InlineData(0x0005, 0xFF)]
        [InlineData(0x0020, 0xFF)]
        [InlineData(0x0E03, 0x00)]   // older kits: unnumbered reports
        public void Srm_WhereAKitMayBe_IsAskedAfterTheFf08Read(int productId, byte reportId)
        {
            var wb = Make(out var t, out var bus, out _);
            bus.Devices.Add(new HidDeviceInfo(productId, 64, 64, "Base"));
            t.RespondOnSend.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            Assert.True(wb.AutoConnect());

            Assert.True(t.Sent[0][0] == 0xFF && t.Sent[0][1] == 0x08);
            Assert.Equal(new byte[] { reportId, 0x00, 0xDE, 0xFA, 0xAD }, t.Sent.Last().Take(5));
            Assert.Single(t.Sent, ContainsDeFa);
        }

        [Theory]
        [InlineData(0x0004)]
        [InlineData(0x0006)]
        [InlineData(0x0007)]
        public void Srm_WhereNoKitIsKnown_IsNeitherAskedNorBelieved_OnceFf08Answers(int productId)
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(productId, 64, 64, "Base"));
            t.RespondOnSend.Enqueue(Ff08(0x06, WheelWire("PSWBMW")));
            Assert.True(wb.AutoConnect());
            for (int i = 0; i < 10; i++)
            {
                t.Srm.Enqueue(SrmReply());
                clock.T += 1_000;
                wb.UpdateIdentity();
            }

            Assert.DoesNotContain(t.Sent, ContainsDeFa);
            Assert.False(wb.IsSrmConverter);
            Assert.Equal(0x06, wb.BaseType);
            Assert.Equal("PSWBMW", wb.WheelCode);
        }

        [Fact]
        public void Srm_WhereNoKitIsKnown_IsAskedAndBelieved_WhileFf08IsSilent()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0006, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            clock.T += 1_000;
            wb.UpdateIdentity();
            Assert.Equal(2, t.Sent.Count(ContainsDeFa));

            t.Srm.Enqueue(SrmReply());
            clock.T += 10;
            Assert.True(wb.UpdateIdentity());
            Assert.True(wb.IsSrmConverter);
            Assert.Equal("CSSWFORMV2", wb.WheelCode);
        }

        [Fact]
        public void Srm_KeepsAskingWhileUnidentified()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());
            t.Sent.Clear();

            for (int i = 0; i < 10; i++)
            {
                clock.T += 1_000;
                wb.UpdateIdentity();
            }

            Assert.Equal(10, t.Sent.Count(ContainsDeFa));
        }

        [Fact]
        public void Srm_ABaseFf08Identified_IsAskedThreeTimesPerConnection()
        {
            // A genuine base never answers. Pulling its wheel must not start the
            // queries again; reconnecting does.
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));

            void RunFor(int seconds)
            {
                for (int i = 0; i < seconds; i++)
                {
                    clock.T += 1_000;
                    wb.UpdateIdentity();
                }
            }

            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));
            RunFor(10);
            Assert.Equal(3, t.Sent.Count(ContainsDeFa));

            CommitIdentity(wb, t, clock, Ff08(0x0C, 0x00));   // wheel pulled
            Assert.False(wb.WheelDetected);
            RunFor(10);
            Assert.Equal(3, t.Sent.Count(ContainsDeFa));
            Assert.False(wb.IsSrmConverter);
            Assert.Equal(0x0C, wb.BaseType);

            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));
            RunFor(10);
            Assert.Equal(6, t.Sent.Count(ContainsDeFa));
        }

        [Fact]
        public void Srm_CommitsWhenFf08Silent()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());

            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;

            t.Srm.Enqueue(SrmReply());
            clock.T += 10;
            wb.UpdateIdentity();

            Assert.True(wb.IsSrmConverter);
            Assert.Equal("CSSWFORMV2", wb.WheelCode);
            Assert.Equal("6.12", wb.SrmKitFirmware);
            Assert.True(wb.WheelDetected);
            Assert.True(wb.HasIdentity);         // BaseType stays 0; SRM flag carries it
            Assert.Equal(0, wb.BaseType);
            Assert.True(wb.IdentityStable);      // fixed identity — always settled
            Assert.Equal(1, wheelChanged);
        }

        [Fact]
        public void Srm_KitThatAnswersFf08OnConnect_IsNeverTakenForTheBaseItEmulates()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            t.RespondOnSend.Enqueue(KitFf08());
            t.KitReply = SrmReply();

            var seen = new List<WheelbaseSnapshot>();
            wb.WheelChanged += () => seen.Add(wb.Snapshot);

            Assert.True(wb.AutoConnect());
            for (int i = 0; i < 100; i++)        // well past the FF 08 settle window
            {
                clock.T += 16;
                wb.UpdateIdentity();
            }

            // One announcement: the kit and its wheel together.
            var announced = Assert.Single(seen);
            Assert.True(announced.IsSrmConverter && announced.BaseCode == null);
            Assert.True(announced.IdentityStable && announced.WheelDetected);
            Assert.Equal("6.12", wb.SrmKitFirmware);
            Assert.Equal("CSSWFORMV2", wb.WheelCode);
            Assert.True(wb.IdentityStable);
            Assert.Equal(1, wb.WheelChangeCount);
            Assert.Single(t.Sent, ContainsDeFa);
        }

        [Fact]
        public void Srm_KitThatAnswersFf08_StillFollowsWheelSwaps()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            t.KitReply = SrmReply();
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, KitFf08());
            Assert.True(wb.IsSrmConverter);
            Assert.Equal("CSSWFORMV2", wb.WheelCode);

            CommitIdentity(wb, t, clock, Ff08(0x05, 0x00));
            Assert.False(wb.WheelDetected);
            CommitIdentity(wb, t, clock, Ff08(0x05, WheelWire("PSWBMW")));
            Assert.Equal("PSWBMW", wb.WheelCode);

            Assert.True(wb.IsSrmConverter);
            Assert.Equal("6.12", wb.SrmKitFirmware);
            Assert.Null(wb.BaseCode);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Srm_LateReply_CorrectsTheHostAndKeepsTheWheel(bool wheelPulled)
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, KitFf08());
            if (wheelPulled)
                CommitIdentity(wb, t, clock, Ff08(0x05, 0x00));
            Assert.Equal("CSLEPS4", wb.BaseCode);
            var before = wb.Snapshot;

            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;
            t.Srm.Enqueue(SrmReply());
            clock.T += 10;
            Assert.True(wb.UpdateIdentity());

            Assert.True(wb.IsSrmConverter);
            Assert.Equal("6.12", wb.SrmKitFirmware);
            Assert.Null(wb.BaseCode);
            Assert.True(wb.HasIdentity);
            Assert.True(wb.IdentityStable);
            Assert.Equal(before.WheelCode, wb.WheelCode);
            Assert.Same(before.Capabilities, wb.CurrentCapabilities);
            Assert.Equal(before.WheelChangeCount, wb.WheelChangeCount);
            Assert.Equal(1, wheelChanged);       // readers are told, displays are not restarted

            // And once: the same reply again is no news.
            t.Srm.Enqueue(SrmReply());
            clock.T += 10;
            Assert.False(wb.UpdateIdentity());
            Assert.Equal(1, wheelChanged);
        }

        [Fact]
        public void Srm_KitWithNothingAttached_IsAskedUntilItNamesAWheel()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            t.KitReply = SrmReplyNoWheel();
            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;

            Assert.True(wb.AutoConnect());
            for (int i = 0; i < 10; i++)
            {
                clock.T += 1_000;
                wb.UpdateIdentity();
            }
            Assert.True(wb.IsSrmConverter);
            Assert.False(wb.WheelDetected);
            Assert.Equal(1, wheelChanged);       // the same answer again is no change
            Assert.Equal(11, t.Sent.Count(ContainsDeFa));

            t.KitReply = SrmReply();
            clock.T += 1_000;
            Assert.False(wb.UpdateIdentity());   // asks
            Assert.True(wb.UpdateIdentity());    // reads the reply
            Assert.True(wb.WheelDetected);
            Assert.Equal("CSSWFORMV2", wb.WheelCode);
            Assert.Equal(2, wheelChanged);

            t.Sent.Clear();
            clock.T += 5_000;
            wb.UpdateIdentity();
            Assert.DoesNotContain(t.Sent, ContainsDeFa);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Srm_OfTwoRepliesReadTogether_TheOneNamingAWheelStands(bool wheelFirst)
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());

            t.Srm.Enqueue(wheelFirst ? SrmReply() : SrmReplyNoWheel());
            t.Srm.Enqueue(wheelFirst ? SrmReplyNoWheel() : SrmReply());
            clock.T += 10;
            Assert.True(wb.UpdateIdentity());

            Assert.True(wb.IsSrmConverter);
            Assert.Equal("CSSWFORMV2", wb.WheelCode);
        }

        [Fact]
        public void Srm_ReplyReadWithAWheelRemoval_IsAnnouncedWithIt()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, KitFf08());

            var seen = new List<WheelbaseSnapshot>();
            wb.WheelChanged += () => seen.Add(wb.Snapshot);
            t.Identity.Enqueue(Ff08(0x05, 0x00));
            t.Srm.Enqueue(SrmReply());
            clock.T += 10;
            Assert.False(wb.UpdateIdentity());
            Assert.False(wb.IdentityStable);
            Assert.Empty(seen);

            clock.T += 250;
            Assert.True(wb.UpdateIdentity());
            Assert.Same(wb.Snapshot, Assert.Single(seen));
            Assert.True(wb.IdentityStable);
            Assert.False(wb.WheelDetected);
            Assert.True(wb.IsSrmConverter);
        }

        [Fact]
        public void Srm_ReplyReadWithAReadingThatSettlesBack_StillNamesTheHost()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, KitFf08());
            var before = wb.Snapshot;
            Assert.False(before.IsSrmConverter);

            var seen = new List<WheelbaseSnapshot>();
            wb.WheelChanged += () => seen.Add(wb.Snapshot);
            t.Identity.Enqueue(Ff08(0x05, 0x00));   // a flap: gone,
            t.Identity.Enqueue(KitFf08());          // and back
            t.Srm.Enqueue(SrmReply());
            clock.T += 10;
            Assert.False(wb.UpdateIdentity());
            Assert.False(wb.IsSrmConverter);
            clock.T += 250;
            Assert.True(wb.UpdateIdentity());

            var after = Assert.Single(seen);
            Assert.True(after.IsSrmConverter && after.IdentityStable && after.BaseCode == null);
            Assert.Equal("6.12", after.SrmKitFirmware);
            Assert.Equal("CSSWFORMV2", after.WheelCode);
            Assert.Equal(before.WheelChangeCount, after.WheelChangeCount);
        }

        [Fact]
        public void Srm_ASlowConnectRead_LeavesAKitTheWholeSettleWindowToReplyIn()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            t.RespondOnSend.Enqueue(KitFf08());
            t.OnFf08Sent = () => clock.T += 200;    // each of the read's two sends
            var seen = new List<WheelbaseSnapshot>();
            wb.WheelChanged += () => seen.Add(wb.Snapshot);

            Assert.True(wb.AutoConnect());
            clock.T += 199;
            Assert.False(wb.UpdateIdentity());      // the reply is not in yet
            Assert.Empty(seen);
            t.Srm.Enqueue(SrmReply());
            clock.T += 1;
            Assert.True(wb.UpdateIdentity());
            Assert.True(Assert.Single(seen).IsSrmConverter);
        }

        [Fact]
        public void Srm_Ff08ThatCameInAheadOfTheReply_IsNotLeftBehind()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());

            // Both come in while the streams are being read, after the first of them.
            t.Identity.OnEmptyRead = t.Srm.OnEmptyRead = () =>
            {
                t.Identity.OnEmptyRead = t.Srm.OnEmptyRead = null;
                t.Identity.Enqueue(KitFf08());
                t.Srm.Enqueue(SrmReply());
            };
            for (int i = 0; i < 20; i++)
            {
                clock.T += 16;
                wb.UpdateIdentity();
            }
            Assert.True(wb.IsSrmConverter);
            Assert.Equal("CSSWFORMV2", wb.WheelCode);

            CommitIdentity(wb, t, clock, Ff08(0x05, WheelWire("PSWBMW")));
            Assert.Equal("PSWBMW", wb.WheelCode);
        }

        [Fact]
        public void Srm_NoWheelFromBothChannels_IsOneChange_AndFf08TakesOver()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());
            t.Srm.Enqueue(SrmReplyNoWheel());
            clock.T += 10;
            Assert.True(wb.UpdateIdentity());
            Assert.Equal(1, wb.WheelChangeCount);

            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;
            t.Identity.Enqueue(Ff08(0x05, 0x00));
            clock.T += 10;
            Assert.False(wb.UpdateIdentity());
            clock.T += 250;
            Assert.False(wb.UpdateIdentity());
            Assert.Equal(1, wb.WheelChangeCount);
            Assert.Equal(0, wheelChanged);
            Assert.True(wb.IdentityStable);

            CommitIdentity(wb, t, clock, KitFf08());
            Assert.Equal("CSSWFORMV2", wb.WheelCode);
            Assert.True(wb.IsSrmConverter);
        }

        [Fact]
        public void Srm_IsStillAsked_WhileFf08KeepsChanging()
        {
            // Reports closer together than the settle window hold FF 08's own
            // identity back; they must not hold back the question.
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());

            for (int i = 0; i < 30; i++)
            {
                t.Identity.Enqueue(Ff08(0x05, WheelWire(i % 2 == 0 ? "CSSWFORMV2" : "PSWBMW")));
                clock.T += 100;
                wb.UpdateIdentity();
            }

            Assert.False(wb.IdentityStable);
            Assert.Equal(3, t.Sent.Count(ContainsDeFa));   // all three tries, on time
        }

        [Fact]
        public void Srm_WithFf08Silent_IsFixedOnceItHasNamedAWheel()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());

            t.Srm.Enqueue(SrmReply());
            clock.T += 10;
            wb.UpdateIdentity();
            Assert.True(wb.IsSrmConverter);

            // Later FF 08 frames, replies and ticks change nothing.
            t.Identity.Enqueue(Ff08(0x05, WheelWire("PSWBMW")));
            t.Srm.Enqueue(SrmReplyNoWheel());
            clock.T += 500;
            Assert.False(wb.UpdateIdentity());
            clock.T += 500;
            Assert.False(wb.UpdateIdentity());
            Assert.True(wb.IsSrmConverter);
            Assert.Equal("CSSWFORMV2", wb.WheelCode);

            // The next connection starts from nothing.
            t.Srm.Flush();
            t.Identity.Flush();
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));
            Assert.False(wb.IsSrmConverter);
            Assert.Equal("CSDDPlus", wb.BaseCode);
        }

        // ── Disconnect: the full state reset ─────────────────────────────

        [Fact]
        public void Disconnect_ResetsEveryIdentityProperty()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, HubWire("PHUB"), module: 0x02));
            Assert.NotNull(wb.LastRawReport);

            wb.Disconnect();

            // One missed field here is exactly a #37-class stale-state bug, so
            // every public identity property is pinned.
            Assert.False(wb.IsConnected);
            Assert.Equal(0, wb.ConnectedProductId);
            Assert.Null(wb.ProductName);
            Assert.False(wb.WheelDetected);
            Assert.False(wb.WheelIdentified);
            Assert.Null(wb.WheelCode);
            Assert.Equal(0, wb.WheelWireCode);
            Assert.False(wb.IsHub);
            Assert.Null(wb.ModuleCode);
            Assert.Equal(0, wb.ModuleWireCode);
            Assert.Equal(0, wb.BaseType);
            Assert.Null(wb.BaseCode);
            Assert.False(wb.IsSrmConverter);
            Assert.Null(wb.SrmKitFirmware);
            Assert.False(wb.HasIdentity);
            Assert.True(wb.IdentityStable);
            Assert.Same(WheelCapabilities.None, wb.CurrentCapabilities);
            Assert.Null(wb.LastRawReport);
            Assert.Equal("No wheel attached", wb.DisplayName);
        }

        // ── Rim swap ───────────────────────────────────────────────────────

        [Fact]
        public void RimSwap_CommitsTheNewWheel_AndFiresWheelChangedAgain()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));

            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;

            string other = FanatecDeviceTables.Wheels.Values.First(v => v != "PSWBMW");
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire(other)));

            Assert.Equal(other, wb.WheelCode);
            Assert.Equal(1, wheelChanged);
        }

        [Fact]
        public void RimSwapFlap_RevertingWithinTheSettleWindow_CommitsNothing()
        {
            // The firmware's transient reconnect flap: A → B → A inside the settle
            // window must ride out silently — no commit, no WheelChanged, and the
            // identity must still read as A once stable again.
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));

            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;

            string other = FanatecDeviceTables.Wheels.Values.First(v => v != "PSWBMW");
            t.Identity.Enqueue(Ff08(0x0C, WheelWire(other)));      // flap out...
            clock.T += 50;
            wb.UpdateIdentity();
            Assert.False(wb.IdentityStable);

            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));   // ...and back
            clock.T += 50;
            wb.UpdateIdentity();

            clock.T += 250;                                        // quiet again
            wb.UpdateIdentity();

            Assert.True(wb.IdentityStable);
            Assert.Equal("PSWBMW", wb.WheelCode);
            Assert.Equal(0, wheelChanged);
        }

        // ── Unrecognized hardware / diagnostics contract ──────────────────

        [Fact]
        public void UnrecognizedWire_DetectedButNotIdentified_WithReportableName()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            byte unknown = (byte)Enumerable.Range(1, 254)
                .First(i => !FanatecDeviceTables.Wheels.ContainsKey((byte)i)
                         && !FanatecDeviceTables.Hubs.ContainsKey((byte)i)
                         && i != 0xFF);
            CommitIdentity(wb, t, clock, Ff08(0x0C, unknown));

            Assert.True(wb.WheelDetected);       // something IS attached...
            Assert.False(wb.WheelIdentified);    // ...but we can't name it
            Assert.Null(wb.WheelCode);
            Assert.Equal(unknown, wb.WheelWireCode);
            Assert.Contains("Unknown (0x" + unknown.ToString("X2"), wb.DisplayName);
            Assert.Same(WheelCapabilities.None, wb.CurrentCapabilities);
        }

        // ── A hub, with and without a module ─────────────────────────────

        public enum IdentityFrom { TheBase, AConversionKit }

        // The same hub and module byte, as a base reports them and as a
        // conversion kit does.
        private static FanatecWheelbase WithHub(IdentityFrom source, string hub, byte module)
        {
            var wb = Make(out var t, out var bus, out var clock);
            if (source == IdentityFrom.TheBase)
            {
                bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
                Assert.True(wb.AutoConnect());
                CommitIdentity(wb, t, clock, Ff08(0x0C, HubWire(hub), module));
            }
            else
            {
                bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
                Assert.True(wb.AutoConnect());
                t.Srm.Enqueue(new byte[] { 0xFF, 0xDD, 0x06, 0x12, HubWire(hub), 0x00, module, 0x00 });
                clock.T += 10;
                wb.UpdateIdentity();
            }

            Assert.Equal(source == IdentityFrom.AConversionKit, wb.IsSrmConverter);
            Assert.True(wb.IsHub);
            Assert.Equal(hub, wb.WheelCode);
            Assert.Equal(module, wb.ModuleWireCode);
            return wb;
        }

        [Theory]
        [InlineData(IdentityFrom.TheBase)]
        [InlineData(IdentityFrom.AConversionKit)]
        public void AHubWithNoModule_GetsTheHubsOwnProfile(IdentityFrom source)
        {
            var wb = WithHub(source, "CSUHV2", module: 0);

            Assert.Null(wb.ModuleCode);
            Assert.Equal("CSUHV2", wb.CurrentCapabilities.Profile?.Id);
            Assert.Equal(DisplayType.Basic, wb.CurrentCapabilities.Display);
        }

        [Theory]
        [InlineData(IdentityFrom.TheBase)]
        [InlineData(IdentityFrom.AConversionKit)]
        public void AHubWithAModuleThatHasNoProfile_GetsNothing(IdentityFrom source)
        {
            var wb = WithHub(source, "CSSWUHX", module: 0x02);

            Assert.Equal("PBMR", wb.ModuleCode);
            Assert.Same(WheelCapabilities.None, wb.CurrentCapabilities);
        }

        // Before the hubs had profiles of their own this hub was taken for one
        // with no module, which would now write to its display.
        [Theory]
        [InlineData(IdentityFrom.TheBase)]
        [InlineData(IdentityFrom.AConversionKit)]
        public void AHubWithAModuleNobodyKnows_IsNotTakenForTheHubAlone(IdentityFrom source)
        {
            var wb = WithHub(source, "CSUHV2", module: 0x03);

            Assert.Equal("UNKNOWN03", wb.ModuleCode);
            Assert.Same(WheelCapabilities.None, wb.CurrentCapabilities);
            Assert.Equal("CSUHV2 + Module 0x03 (please report)", wb.DisplayName);
            Assert.Equal("Unknown module (0x03)", wb.ModuleFriendlyName);
        }

        [Fact]
        public void ExtInfoWire_0xFF_GetsTheDedicatedReportMarker()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            CommitIdentity(wb, t, clock, Ff08(0x0C, 0xFF));

            Assert.Contains("EXT_INFO", wb.DisplayName);
        }

        [Fact]
        public void LastRawReport_UpdatesPerReading_EvenBeforeAnyCommit()
        {
            // Diagnostics contract: a capture taken on a sitting-still
            // unrecognized wheel must reflect the live frame — retention happens
            // on every drained reading, not only on settled commits.
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            Assert.Null(wb.LastRawReport);

            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 10;
            wb.UpdateIdentity();                 // offered — NOT yet committed

            Assert.False(wb.WheelDetected);
            Assert.NotNull(wb.LastRawReport);
            Assert.Equal(0xFF, wb.LastRawReport[0]);
        }

        // ── Connect-time initial read ──────────────────────────────────────

        [Fact]
        public void ConnectTimeInitialRead_SeedsIdentity_FromTheEnableTriggerReply()
        {
            // ReadInitial elicits with enable+trigger and flushes stale frames
            // first, so the reply arrives via respond-on-send, as from hardware.
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            t.RespondOnSend.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));

            Assert.True(wb.AutoConnect());       // reply consumed at connect

            clock.T += 250;                      // settle the connect-time reading
            Assert.True(wb.UpdateIdentity());
            Assert.Equal("PSWBMW", wb.WheelCode);
        }

        // ── Capability resolution hooks ────────────────────────────────────

        [Fact]
        public void SetProfileOverrides_RedirectsCapabilityResolution()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            // A second profile for the same wheel, so the override has something
            // to choose that auto-resolution would not.
            using var profiles = new TempUserProfiles();
            profiles.Write("fb81-wheelbase-override.json", "PSWBMW_OVERRIDE", "PSWBMW");
            profiles.Reload();

            wb.SetProfileOverrides(new Dictionary<string, string> { { "PSWBMW", "PSWBMW_OVERRIDE:User" } });

            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));

            Assert.Equal("PSWBMW_OVERRIDE", wb.CurrentCapabilities.Profile?.Id);   // override won
        }

        [Fact]
        public void SetProfileOverrides_ForADifferentWheel_IsIgnored()
        {
            // Registration ignores an override whose match differs from the
            // attachment; runtime must too, or the active profile would differ
            // from the one the device's LED editor was sized from.
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            wb.SetProfileOverrides(new Dictionary<string, string> { { "PSWBMW", "PHUB:BuiltIn" } });

            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));

            Assert.Equal("PSWBMW", wb.CurrentCapabilities.Profile?.Id);
        }

        [Fact]
        public void CommittedIdentity_ResolvesTheMatchingProfileCapabilities()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));

            Assert.Equal("PSWBMW", wb.CurrentCapabilities.Profile?.Id);
            Assert.Equal(wb.CurrentCapabilities.Name, wb.DisplayName);
        }

        // ── ITM replies ────────────────────────────────────────────────────
        // The connection's ITM session reads them; the identity pass only says
        // when what is waiting has gone stale.

        [Fact]
        public void ItmReplies_AreLeftForTheSession_ByTheIdentityPass()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x11 });
            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x22 });
            clock.T += 10;
            wb.UpdateIdentity();
            Assert.Equal(2, t.Itm.PendingCount);   // the identity pass reads none of them

            var drained = new List<byte[]>();
            wb.DrainItmReports(drained.Add);
            Assert.Equal(2, drained.Count);
            Assert.Equal(0x11, drained[0][3]);
            Assert.Equal(0x22, drained[1][3]);

            wb.DrainItmReports(drained.Add);     // each is handed on once
            Assert.Equal(2, drained.Count);
        }

        [Fact]
        public void ItmReplies_HandedOnWithWhenTheyWereRead()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x11 }, readAtMs: 1_000);
            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x22 }, readAtMs: 1_040);
            clock.T += 10;
            wb.UpdateIdentity();

            var drained = new List<KeyValuePair<byte, long>>();
            wb.ItmSession.ReadReplies((report, readAtMs) => drained.Add(new KeyValuePair<byte, long>(report[3], readAtMs)));
            Assert.Equal(new[]
            {
                new KeyValuePair<byte, long>(0x11, 1_000),
                new KeyValuePair<byte, long>(0x22, 1_040),
            }, drained);
        }

        [Fact]
        public void WheelChange_DiscardsItmRepliesNotYetRead()
        {
            // A wheel/hub change makes the ITM replies still waiting stale: they were
            // pushed by the PREVIOUS attachment, and feeding them to the restarted ITM
            // lifecycle could falsely confirm the new wheel's bring-up against the old page.
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("GTSWX")));   // an ITM wheel

            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x11 });   // old wheel's push
            clock.T += 10;
            wb.UpdateIdentity();

            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("CSSWFORMV3")));   // rim swap

            var drained = new List<byte[]>();
            wb.DrainItmReports(drained.Add);
            Assert.Empty(drained);   // the stale pre-swap reply was discarded

            // What the new wheel pushes after the change is read as usual.
            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x22 });
            wb.DrainItmReports(drained.Add);
            Assert.Equal(0x22, Assert.Single(drained)[3]);
        }

        [Fact]
        public void Disconnect_DiscardsItmRepliesNotYetRead()
        {
            var wb = Make(out var t, out var bus, out _);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x11 });
            wb.Disconnect();

            Assert.Equal(0, t.Itm.PendingCount);
        }

        [Fact]
        public void IdentityPass_AndDisconnect_NeverWaitForTheItmSession()
        {
            // The identity pass runs on the plugin update thread, which every SimHub
            // plugin shares. A device does its ITM work, HID writes included, inside the
            // session's lock. A committed wheel change and a disconnect both discard the
            // stale replies, and neither may wait for that lock to do it.
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("GTSWX")));
            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x11 });

            lock (wb.ItmSession.Sync)
            {
                var pass = ContendedCall.StartAndWaitUntilBlockedOrDone(() =>
                {
                    CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("CSSWFORMV3")));
                    Assert.Equal(0, t.Itm.PendingCount);
                    t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x22 });
                    wb.Disconnect();
                }, TimeSpan.FromSeconds(10));

                Assert.False(pass.IsAlive, "the identity pass waited for the ITM session");
                Assert.True(pass.Join(TimeSpan.FromSeconds(10)));
            }

            Assert.Equal(0, t.Itm.PendingCount);
            Assert.False(wb.IsConnected);
        }

        [Fact]
        public void Host_SaysWhatThePcIsTalkingTo_AndWhetherItCarriesItm()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());
            Assert.Null(wb.Snapshot.Host.Name);
            Assert.Equal(HostKind.Unknown, wb.Snapshot.Host.Kind);
            Assert.True(wb.Snapshot.Host.CarriesItm);

            CommitIdentity(wb, t, clock, Ff08(0x05, WheelWire("GTSWX")));
            var genuine = wb.Snapshot;
            Assert.Equal("CSL Elite+ (PS4)", genuine.Host.Name);
            Assert.Equal(HostKind.Wheelbase, genuine.Host.Kind);
            Assert.True(genuine.Host.CarriesItm);
            Assert.False(genuine.ItmHeldBack);

            t.Srm.Enqueue(SrmReply());
            clock.T += 10;
            wb.UpdateIdentity();
            var kit = wb.Snapshot;
            Assert.Equal("SRM Conversion Kit", kit.Host.Name);
            Assert.Equal(HostKind.Converter, kit.Host.Kind);
            Assert.False(kit.Host.CarriesItm);
            Assert.True(kit.ItmHeldBack);

            // Only an ITM display is held back, and the wheel's own capabilities stay as they are.
            Assert.Same(genuine.Capabilities, kit.Capabilities);
            CommitIdentity(wb, t, clock, Ff08(0x05, WheelWire("PSWBMW")));
            Assert.False(wb.Snapshot.Host.CarriesItm);
            Assert.False(wb.Snapshot.ItmHeldBack);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ConvertersCarryItm_HoldsHoweverTheKitWasRecognised(bool answersFf08)
        {
            var wb = Make(out var t, out var bus, out var clock);
            wb.ConvertersCarryItm = true;
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());
            if (answersFf08)
                CommitIdentity(wb, t, clock, KitFf08());
            t.Srm.Enqueue(SrmReply());
            clock.T += 10;
            wb.UpdateIdentity();
            Assert.True(wb.IsSrmConverter && wb.Snapshot.Host.CarriesItm);

            wb.RefreshCapabilities();
            Assert.True(wb.Snapshot.Host.CarriesItm);

            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x22 });
            var drained = new List<byte[]>();
            wb.DrainItmReports(drained.Add);
            Assert.Single(drained);
        }

        [Fact]
        public void BehindAnSrmConverter_ItmRepliesAreLeftUnread()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            // Pushed before the converter is identified: stale once it is.
            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x11 });
            clock.T += 10;
            wb.UpdateIdentity();
            t.Srm.Enqueue(SrmReply());
            clock.T += 10;
            wb.UpdateIdentity();
            Assert.True(wb.IsSrmConverter);
            Assert.Equal(0, t.Itm.PendingCount);

            // Pushed afterwards: left where it is, read by nobody.
            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x22 });
            clock.T += 10;
            wb.UpdateIdentity();
            int readsBefore = t.Itm.ReadCount;

            var drained = new List<byte[]>();
            wb.DrainItmReports(drained.Add);
            wb.ItmSession.ReadReplies((report, readAtMs) => drained.Add(report));

            Assert.Empty(drained);
            Assert.Equal(readsBefore, t.Itm.ReadCount);
            Assert.Equal(1, t.Itm.PendingCount);
        }

        [Fact]
        public void RefreshCapabilities_DoesNotCountAsAWheelChange()
        {
            // WheelChangeCount drives the ITM lifecycle's cold-restart. A profile-store
            // re-resolution (override save, profile delete) fires WheelChanged too, but the
            // physical attachment is unchanged — bumping the count would needlessly cold-
            // restart the ITM display because the user saved an unrelated setting.
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("GTSWX")));

            int afterIdentity = wb.WheelChangeCount;
            Assert.True(afterIdentity > 0);   // the identity commit counted

            wb.RefreshCapabilities();
            Assert.Equal(afterIdentity, wb.WheelChangeCount);   // the re-resolution did not

            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("CSSWFORMV3")));   // a real swap
            Assert.Equal(afterIdentity + 1, wb.WheelChangeCount);
        }

        // ── Guard rails ────────────────────────────────────────────────────

        [Fact]
        public void UpdateIdentity_WhileDisconnected_IsANoOp()
        {
            var wb = Make(out var t, out var bus, out var clock);
            Assert.False(wb.UpdateIdentity());
            Assert.Empty(t.Sent);
        }

        [Fact]
        public void Disconnect_ThenReconnect_SameWheelCommitsAgain()
        {
            // The settler is reset on disconnect, so the SAME rim must re-commit
            // (and re-fire WheelChanged) on the next connection — encoders rely
            // on that event to force a full resend after firmware reset the LEDs.
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));

            wb.Disconnect();
            Assert.True(wb.AutoConnect());

            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));
            Assert.Equal(1, wheelChanged);
        }

        // ── Snapshot atomicity, overrides, and unchanged settle ───────────

        [Fact]
        public void Snapshot_IsImmutableAcrossTransitions_AndPublishesFieldsTogether()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "ClubSport DD"));

            var initial = wb.Snapshot;
            Assert.False(initial.Connected);
            Assert.Equal(0, initial.ProductId);
            Assert.Null(initial.ProductName);
            Assert.True(initial.IdentityStable);
            Assert.False(initial.WheelDetected);
            Assert.Null(initial.Capabilities.Profile);

            Assert.True(wb.AutoConnect());
            var connected = wb.Snapshot;
            Assert.True(connected.Connected);
            Assert.Equal(0x0020, connected.ProductId);
            Assert.Equal("ClubSport DD", connected.ProductName);
            Assert.False(connected.WheelDetected);
            Assert.False(connected.HasIdentity);

            // Mid-settle: stability drops while previous identity remains intact.
            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 10;
            Assert.False(wb.UpdateIdentity());
            var settling = wb.Snapshot;
            Assert.False(settling.IdentityStable);
            Assert.False(settling.WheelDetected);

            // Commit: identity, stability, capabilities, and WheelChangeCount publish together.
            clock.T += 250;
            Assert.True(wb.UpdateIdentity());
            var bmw = wb.Snapshot;
            Assert.True(bmw.Connected);
            Assert.True(bmw.IdentityStable);
            Assert.True(bmw.WheelDetected);
            Assert.Equal("PSWBMW", bmw.WheelCode);
            Assert.Equal("PSWBMW", bmw.Capabilities.Profile?.Match?.WheelType);
            Assert.Equal(1, bmw.WheelChangeCount);

            // Rim swap to hub + module: new snapshot reflects PHUB + PBMR; old snapshot stays intact.
            CommitIdentity(wb, t, clock, Ff08(0x0C, HubWire("PHUB"), module: 0x02));
            var hub = wb.Snapshot;
            Assert.Equal("PHUB", hub.WheelCode);
            Assert.Equal("PBMR", hub.ModuleCode);
            Assert.True(hub.IsHub);
            Assert.Equal("PHUB", hub.Capabilities.Profile?.Match?.WheelType);
            Assert.Equal("PBMR", hub.Capabilities.Profile?.Match?.ModuleType);
            Assert.Equal(2, hub.WheelChangeCount);

            // Earlier snapshots were never mutated.
            Assert.Equal("PSWBMW", bmw.WheelCode);
            Assert.Null(bmw.ModuleCode);
            Assert.Equal("PSWBMW", bmw.Capabilities.Profile?.Match?.WheelType);
            Assert.Equal(1, bmw.WheelChangeCount);

            // Disconnect publishes a clean disconnected snapshot while preserving WheelChangeCount.
            wb.Disconnect();
            var disconnected = wb.Snapshot;
            Assert.False(disconnected.Connected);
            Assert.Equal(0, disconnected.ProductId);
            Assert.Null(disconnected.ProductName);
            Assert.False(disconnected.WheelDetected);
            Assert.Null(disconnected.Capabilities.Profile);
            Assert.Equal(2, disconnected.WheelChangeCount);
            Assert.True(hub.Connected);
        }

        [Fact]
        public void FailedConnect_DoesNotPublishProductNameOrConnectedSnapshot()
        {
            var wb = Make(out var t, out var bus, out _);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "ClubSport DD"));
            t.ConnectResult = false;

            Assert.False(wb.AutoConnect());
            Assert.False(wb.Snapshot.Connected);
            Assert.Equal(0, wb.Snapshot.ProductId);
            Assert.Null(wb.Snapshot.ProductName);
            Assert.NotNull(wb.LastConnectError);
        }

        [Fact]
        public void SrmReply_WithFf08InTheSameDrain_WaitsForFf08ToSettle()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0005, 64, 64, "CSL Elite"));
            Assert.True(wb.AutoConnect());

            t.Identity.Enqueue(KitFf08());
            t.Srm.Enqueue(SrmReply());
            clock.T += 10;
            Assert.False(wb.UpdateIdentity());
            Assert.False(wb.Snapshot.IsSrmConverter);
            Assert.False(wb.Snapshot.IdentityStable);

            clock.T += 250;
            Assert.True(wb.UpdateIdentity());
            var snap = wb.Snapshot;
            Assert.True(snap.IsSrmConverter);
            Assert.True(snap.IdentityStable);
            Assert.Equal(1, snap.WheelChangeCount);
            Assert.Equal("CSSWFORMV2", snap.WheelCode);
            Assert.Equal("CSSWFORMV2", snap.Capabilities.Profile?.Match?.WheelType);
        }

        [Fact]
        public void UnchangedSettle_RestoresStabilityWithoutReResolvingDiscardingItmOrFiringWheelChanged()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("GTSWX")));

            var before = wb.Snapshot;
            t.Itm.Enqueue(new byte[] { 0xFF, 0x05, 0x01, 0x42 });
            clock.T += 10;
            wb.UpdateIdentity();

            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;

            // Flap out to another wheel, then back to GTSWX before the settle window expires.
            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 50;
            wb.UpdateIdentity();
            Assert.False(wb.Snapshot.IdentityStable);

            t.Identity.Enqueue(Ff08(0x0C, WheelWire("GTSWX")));
            clock.T += 50;
            wb.UpdateIdentity();

            clock.T += 250;
            Assert.False(wb.UpdateIdentity());

            var after = wb.Snapshot;
            Assert.True(after.IdentityStable);
            Assert.Equal(before.WheelChangeCount, after.WheelChangeCount);
            Assert.Same(before.Capabilities, after.Capabilities);
            Assert.Equal(0, wheelChanged);

            var drained = new List<byte[]>();
            wb.DrainItmReports(drained.Add);
            Assert.Single(drained);
            Assert.Equal(0x42, drained[0][3]);
        }

        [Fact]
        public void SetProfileOverrides_CopiesInputMap_AndRefreshPreservesStabilityAndChangeCount()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));

            using var profiles = new TempUserProfiles();
            profiles.Write("fb137-cow-override.json", "PSWBMW_COW", "PSWBMW");
            profiles.Reload();

            // Set an override before connecting, then mutate the caller's dictionary.
            var callerMap = new Dictionary<string, string> { { "pswbmw", "PSWBMW_COW:User" } };
            wb.SetProfileOverrides(callerMap);
            callerMap["pswbmw"] = "PSWBMW:BuiltIn";
            callerMap.Clear();

            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));
            Assert.Equal("PSWBMW_COW", wb.Snapshot.Capabilities.Profile?.Id);

            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;
            int beforeCount = wb.Snapshot.WheelChangeCount;

            wb.SetProfileOverrides(new Dictionary<string, string> { { "PSWBMW", "PSWBMW:BuiltIn" } });
            wb.RefreshCapabilities();

            var refreshed = wb.Snapshot;
            Assert.Equal(1, wheelChanged);
            Assert.Equal(beforeCount, refreshed.WheelChangeCount);
            Assert.True(refreshed.IdentityStable);
            Assert.Equal("PSWBMW", refreshed.Capabilities.Profile?.Id);
        }

        [Fact]
        public void RefreshCapabilities_WhileDisconnectedOrWithoutWheel_IsNoOp()
        {
            var wb = Make(out var t, out var bus, out _);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));

            int wheelChanged = 0;
            wb.WheelChanged += () => wheelChanged++;

            wb.RefreshCapabilities();
            Assert.Equal(0, wheelChanged);

            Assert.True(wb.AutoConnect());
            wb.RefreshCapabilities();
            Assert.Equal(0, wheelChanged);
        }

        [Fact]
        public void WheelChanged_FiresOutsideStateLock_AndSeesPublishedSnapshot()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());

            string? observedWheel = null;
            bool otherThreadCouldUpdateOverrides = false;
            wb.WheelChanged += () =>
            {
                observedWheel = wb.Snapshot.WheelCode;
                // If _stateLock were still held when WheelChanged fires, a different
                // thread calling SetProfileOverrides would block until this handler returns.
                var task = Task.Run(() => wb.SetProfileOverrides(new Dictionary<string, string>()));
                otherThreadCouldUpdateOverrides = task.Wait(TimeSpan.FromSeconds(2));
            };

            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));

            Assert.Equal("PSWBMW", observedWheel);
            Assert.True(otherThreadCouldUpdateOverrides);
        }

        [Fact]
        public async Task ConcurrentCommitsAndRefreshes_NeverPublishMismatchedIdentityAndCapabilities()
        {
            var wb = Make(out var t, out var bus, out var clock);
            bus.Devices.Add(new HidDeviceInfo(0x0020, 64, 64, "Base"));
            Assert.True(wb.AutoConnect());
            CommitIdentity(wb, t, clock, Ff08(0x0C, WheelWire("PSWBMW")));

            using var cts = new CancellationTokenSource();
            var refresherReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readerReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int refreshCount = 0;
            int readCount = 0;
            string? mismatch = null;

            var refresher = Task.Run(() =>
            {
                var altA = new Dictionary<string, string> { { "PSWBMW", "PSWBMW:BuiltIn" } };
                var altB = new Dictionary<string, string> { { "PHUB_PBMR", "PHUB_PBMR:BuiltIn" } };
                int i = 0;
                while (!cts.IsCancellationRequested)
                {
                    wb.SetProfileOverrides((i++ & 1) == 0 ? altA : altB);
                    wb.RefreshCapabilities();
                    if (Interlocked.Increment(ref refreshCount) == 1)
                        refresherReady.TrySetResult(true);
                }
            });

            var reader = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var snap = wb.Snapshot;
                    if (Interlocked.Increment(ref readCount) == 1)
                        readerReady.TrySetResult(true);

                    if (!snap.WheelDetected)
                    {
                        if (snap.Capabilities.Profile != null)
                            Volatile.Write(ref mismatch, "Capabilities present without WheelDetected");
                        continue;
                    }

                    var match = snap.Capabilities.Profile?.Match;
                    if (match != null)
                    {
                        string snapKey = WheelProfileStore.MakeMatchKey(snap.WheelCode, snap.ModuleCode);
                        string capsKey = WheelProfileStore.MakeMatchKey(match.WheelType, match.ModuleType);
                        if (!string.Equals(snapKey, capsKey, StringComparison.OrdinalIgnoreCase))
                            Volatile.Write(ref mismatch, $"Snapshot identity '{snapKey}' paired with capabilities '{capsKey}'");
                    }
                }
            });

            try
            {
                var bothReady = Task.WhenAll(refresherReady.Task, readerReady.Task);
                var completed = await Task.WhenAny(bothReady, Task.Delay(TimeSpan.FromSeconds(5)));
                Assert.Same(bothReady, completed);

                var frameA = Ff08(0x0C, WheelWire("PSWBMW"));
                var frameB = Ff08(0x0C, HubWire("PHUB"), module: 0x02);
                for (int i = 0; i < 80; i++)
                    CommitIdentity(wb, t, clock, (i & 1) == 0 ? frameB : frameA);
            }
            finally
            {
                cts.Cancel();
                await Task.WhenAll(refresher, reader);
            }

            Assert.True(Volatile.Read(ref refreshCount) > 0);
            Assert.True(Volatile.Read(ref readCount) > 0);
            Assert.Null(Volatile.Read(ref mismatch));
        }
    }
}
