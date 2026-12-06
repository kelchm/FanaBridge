using System;
using System.Collections.Generic;
using FanaBridge.Core.Display.Session;
using FanaBridge.Core.Transport;
using Xunit;

namespace FanaBridge.Tests.Core.Display.Session
{
    public class DisplayButtonTrackerTests
    {
        private sealed class Clock { public long T = 10_000; public long Now() => T; }

        internal static byte[] Report(bool held)
        {
            var r = new byte[34];
            r[0] = 1;
            r[1] = 8;
            if (held) r[4] = 0x80;
            return r;
        }

        // Feeds a report every 10 ms from now until `until`, with the button held over [from, to).
        private static void Feed(DisplayButtonTracker b, Clock clock, long until, long from = -1, long to = -1)
        {
            while (clock.T < until)
            {
                b.OnReport(Report(clock.T >= from && clock.T < to), 34);
                clock.T += 10;
            }
        }

        internal static readonly ButtonPlace Place = new ButtonPlace { ReportId = 1, ByteIndex = 4, Mask = 0x80 };

        private static DisplayButtonTracker Make(Clock clock) => new DisplayButtonTracker(Place, clock.Now);

        [Fact]
        public void TouchedAt_HeldOrJustLetGo()
        {
            var clock = new Clock();
            var b = Make(clock);
            Assert.Null(b.TouchedAt(clock.T));   // no report yet

            // Reports from 9 000 to 13 000, held from 11 000 to 11 300.
            clock.T = 9_000;
            Feed(b, clock, 13_000, from: 11_000, to: 11_300);

            Assert.False(b.TouchedAt(10_900));
            Assert.True(b.TouchedAt(10_960));    // pressed just after the push was read
            Assert.True(b.TouchedAt(11_100));
            Assert.True(b.TouchedAt(11_300 + b.TouchWindowMs));   // let go when reported so
            Assert.False(b.TouchedAt(11_310 + b.TouchWindowMs));
            Assert.False(b.TouchedAt(12_900));
        }

        [Fact]
        public void TouchedAt_JudgedByWhenThePushWasRead_NotWhenAsked()
        {
            var clock = new Clock();
            var b = Make(clock);
            Feed(b, clock, 11_000, from: 10_500, to: 10_800);
            long readAt = 10_900;
            // Asked well after the touch window, as after a stalled frame.
            Feed(b, clock, 12_500);
            Assert.True(b.TouchedAt(readAt));
        }

        [Fact]
        public void TouchedAt_RemembersEarlierPresses()
        {
            var clock = new Clock();
            var b = Make(clock);
            Feed(b, clock, 11_000, from: 10_100, to: 10_200);
            for (int i = 0; i < 3; i++)
                Feed(b, clock, clock.T + 200, from: clock.T + 50, to: clock.T + 100);
            Assert.True(b.TouchedAt(10_150));
        }

        [Fact]
        public void TouchedAt_NoReportsSince_MeansUnchanged()
        {
            var clock = new Clock();
            var b = Make(clock);
            Feed(b, clock, 10_100);
            clock.T += 60_000;
            Assert.False(b.TouchedAt(clock.T));

            // Pressed and let go, then nothing more is sent.
            Feed(b, clock, clock.T + 100, from: clock.T, to: clock.T + 50);
            Assert.True(b.TouchedAt(clock.T + 400));
            Assert.False(b.TouchedAt(clock.T + 5_000));
        }

        [Fact]
        public void TouchedAt_LongHoldOnAStillWheel()
        {
            var clock = new Clock();
            var b = Make(clock);
            Feed(b, clock, 10_100);
            // Pressed, then nothing else changes for 5 s: no reports until it is let go.
            clock.T = 11_000;
            b.OnReport(Report(true), 34);
            Assert.True(b.TouchedAt(15_500));
            clock.T = 16_000;
            b.OnReport(Report(false), 34);
            Assert.True(b.TouchedAt(15_500));
            Assert.True(b.TouchedAt(16_000 + b.TouchWindowMs));
            Assert.False(b.TouchedAt(16_010 + b.TouchWindowMs));
        }

        [Fact]
        public void TouchedAt_BeforeItCouldSee_CantTell()
        {
            var clock = new Clock();
            var b = Make(clock);
            // The first report shows the button up: it may just have been let go.
            Feed(b, clock, 12_000);
            Assert.Null(b.TouchedAt(9_000));
            Assert.Null(b.TouchedAt(10_000 + b.TouchWindowMs - 10));
            Assert.False(b.TouchedAt(10_000 + b.TouchWindowMs));
        }

        [Fact]
        public void OtherReports_Ignored()
        {
            var clock = new Clock();
            var b = Make(clock);
            var other = Report(true);
            other[0] = 2;
            b.OnReport(other, 34);
            b.OnReport(Report(true), 4);   // too short to hold the button
            b.OnReport(null, 0);
            Assert.Null(b.TouchedAt(clock.T));
        }
    }

    public class DisplayButtonFollowerTests
    {
        private sealed class Clock { public long T = 10_000; public long Now() => T; }

        private sealed class FakeWatch : IInputWatch
        {
            public bool IsAlive { get; set; } = true;
            public bool Disposed;
            public void Dispose() { Disposed = true; IsAlive = false; }
        }

        private sealed class Rig
        {
            public readonly Clock Clock = new Clock();
            public readonly List<FakeWatch> Watches = new List<FakeWatch>();
            public readonly List<object> StartedOn = new List<object>();
            public Action<byte[], int> Input;
            public bool Fail;
            public bool DiesAtOnce;
            public bool NoButton;
            public int Located;
            public int Starts;
            public readonly List<string> Logs = new List<string>();
            public readonly DisplayButtonFollower F;

            public Rig()
            {
                F = new DisplayButtonFollower(
                    transport =>
                    {
                        Located++;
                        return NoButton ? (ButtonPlace?)null : DisplayButtonTrackerTests.Place;
                    },
                    (transport, cb) =>
                    {
                        Starts++;
                        if (Fail) return null;
                        StartedOn.Add(transport);
                        Input = cb;
                        var w = new FakeWatch { IsAlive = !DiesAtOnce };
                        Watches.Add(w);
                        return w;
                    },
                    Clock.Now,
                    Logs.Add);
            }

            public void InputFor(long ms, bool held)
            {
                long until = Clock.T + ms;
                while (Clock.T < until)
                {
                    Input(DisplayButtonTrackerTests.Report(held), 34);
                    Clock.T += 10;
                }
            }
        }

        private static readonly object TransportA = new object();
        private static readonly object TransportB = new object();

        [Fact]
        public void NotWanted_OrNoButton_StartsNothing()
        {
            var r = new Rig();
            Assert.False(r.F.Follow(false, TransportA, "PHUB/PBME"));
            Assert.False(r.F.Follow(true, null, "PHUB/PBME"));
            r.NoButton = true;
            Assert.False(r.F.Follow(true, TransportA, "PHUB/PBME"));
            Assert.False(r.F.Follow(true, TransportA, "PHUB/PBME"));
            Assert.Equal(1, r.Located);   // looked up once per attachment
            Assert.Empty(r.Watches);
            Assert.Null(r.F.Touched());
        }

        [Fact]
        public void Wanted_StartsOneWatch()
        {
            var r = new Rig();
            for (int i = 0; i < 10; i++)
                Assert.True(r.F.Follow(true, TransportA, "PHUB/PBME"));
            Assert.Single(r.Watches);
        }

        [Fact]
        public void Touched_AsItWasWhenThePushWasRead()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBME");
            r.InputFor(200, held: true);
            r.InputFor(100, held: false);
            long firstRead = r.Clock.T;           // read just after letting go
            r.InputFor(2_000, held: false);       // handled much later
            long secondRead = r.Clock.T;

            r.F.OnPushHandling(firstRead);
            Assert.True(r.F.Touched());
            r.F.OnPushHandling(secondRead);
            Assert.False(r.F.Touched());
        }

        [Fact]
        public void Touched_UnknownOnceTheWatchHasStopped()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBME");
            r.InputFor(200, held: false);
            r.Watches[0].IsAlive = false;
            r.F.OnPushHandling(r.Clock.T);
            Assert.Null(r.F.Touched());
        }

        [Fact]
        public void StoppedWatch_RestartedAfterAWhile()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBME");
            r.Watches[0].IsAlive = false;

            r.Clock.T += DisplayButtonFollower.RetryMs - 1;
            r.F.Follow(true, TransportA, "PHUB/PBME");
            Assert.Single(r.Watches);
            r.Clock.T += 1;
            r.F.Follow(true, TransportA, "PHUB/PBME");
            Assert.Equal(2, r.Watches.Count);
            Assert.True(r.Watches[0].Disposed);
        }

        [Fact]
        public void RestartedWatch_ForgetsWhatTheLastOneSaw()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBME");
            r.InputFor(100, held: true);
            r.Watches[0].IsAlive = false;   // stops with the button held; it is let go unseen
            r.Clock.T += DisplayButtonFollower.RetryMs;
            r.F.Follow(true, TransportA, "PHUB/PBME");

            // The base reports nothing more: the new watch can't tell.
            r.F.OnPushHandling(r.Clock.T + 10_000);
            Assert.Null(r.F.Touched());
        }

        [Fact]
        public void PushReadWhileTheWatchWasDown_CantTell()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBME");
            r.InputFor(2_000, held: false);
            r.Watches[0].IsAlive = false;
            long readWhileDown = r.Clock.T + 1_000;
            r.Clock.T += DisplayButtonFollower.RetryMs;
            r.F.Follow(true, TransportA, "PHUB/PBME");
            r.InputFor(2_000, held: false);

            r.F.OnPushHandling(readWhileDown);
            Assert.Null(r.F.Touched());
        }

        [Fact]
        public void SaysOncePerAttachment_WhetherTheButtonCanBeFollowed()
        {
            var r = new Rig { Fail = true };
            for (int i = 0; i < 3; i++)
            {
                r.F.Follow(true, TransportA, "PHUB/PBME");
                r.Clock.T += DisplayButtonFollower.RetryMs;
            }
            Assert.Equal(2, r.Logs.Count);
            Assert.Contains("report 1, byte 4, mask 0x80", r.Logs[0]);
            Assert.Contains("can't read the wheelbase's input reports", r.Logs[1]);

            r.Logs.Clear();
            r.NoButton = true;
            r.F.Follow(true, TransportA, "GTSWX/");
            r.F.Follow(true, TransportA, "GTSWX/");
            Assert.Single(r.Logs);
            Assert.Contains("reports no tuning-menu button", r.Logs[0]);
        }

        [Fact]
        public void WatchThatDiesAtOnce_SaysItCantRead()
        {
            var r = new Rig { DiesAtOnce = true };
            r.F.Follow(true, TransportA, "PHUB/PBME");
            Assert.Contains(r.Logs, m => m.Contains("can't read the wheelbase's input reports"));
            r.F.OnPushHandling(r.Clock.T);
            Assert.Null(r.F.Touched());
        }

        [Fact]
        public void WatchCantStart_RetriedAfterAWhile()
        {
            var r = new Rig { Fail = true };
            Assert.True(r.F.Follow(true, TransportA, "PHUB/PBME"));
            r.F.Follow(true, TransportA, "PHUB/PBME");
            Assert.Equal(1, r.Starts);
            r.Clock.T += DisplayButtonFollower.RetryMs;
            r.F.Follow(true, TransportA, "PHUB/PBME");
            Assert.Equal(2, r.Starts);
            r.F.OnPushHandling(r.Clock.T);
            Assert.Null(r.F.Touched());
        }

        [Fact]
        public void NewTransport_StartsAgainOnIt()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBME");
            r.InputFor(200, held: true);
            r.F.Follow(true, TransportB, "PHUB/PBME");
            Assert.True(r.Watches[0].Disposed);
            Assert.Equal(new[] { TransportA, TransportB }, r.StartedOn);

            // What the old transport saw is gone: the new watch can't tell yet.
            r.InputFor(100, held: false);
            r.F.OnPushHandling(r.Clock.T);
            Assert.Null(r.F.Touched());
        }

        [Fact]
        public void NoLongerWanted_OrWheelChanged_StopsTheWatch()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBME");
            Assert.False(r.F.Follow(false, TransportA, "PHUB/PBME"));
            Assert.True(r.Watches[0].Disposed);

            r.F.Follow(true, TransportA, "PHUB/PBME");
            Assert.True(r.F.Follow(true, TransportA, "GTSWX/"));
            Assert.True(r.Watches[1].Disposed);
            Assert.Equal(3, r.Located);   // looked up again for the new attachment

            r.F.Stop();
            Assert.True(r.Watches[2].Disposed);
        }
    }

    public class HidButtonLocatorTests
    {
        // The col01 report descriptor of a Podium DD+ (0EB7:0020): report 1 is a hat switch,
        // 108 buttons from byte 1 bit 4, then axes and a vendor-defined tail.
        private static readonly byte[] PodiumDdPlusCol01 = Hex(
            "05 01 09 04 A1 01 85 01 09 39 15 00 25 07 35 00 46 3B 01 65 14 55 00 75 04 95 01 81 02 " +
            "05 09 19 01 29 6C 25 01 45 01 65 00 75 01 95 6C 81 02 95 10 81 03 05 01 09 30 26 FF FF " +
            "46 FF FF 75 10 95 01 81 02 09 32 81 02 09 35 81 02 09 31 81 02 09 33 17 80 FF FF FF 25 " +
            "7F 37 80 FF FF FF 45 7F 75 08 81 02 09 34 81 02 09 36 15 00 25 FF 35 00 45 FF 81 02 09 " +
            "37 17 80 FF FF FF 25 7F 37 80 FF FF FF 45 7F 81 02 06 00 FF 09 01 95 05 81 02 09 02 95 " +
            "07 91 02 C1 00");

        private static byte[] Hex(string s)
        {
            var parts = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var bytes = new byte[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                bytes[i] = Convert.ToByte(parts[i], 16);
            return bytes;
        }

        [Fact]
        public void TuningMenuButton_OnAPodiumDdPlus_IsByte4Bit7()
        {
            var place = HidButtonLocator.Locate(PodiumDdPlusCol01, DisplayButtonTracker.TuningMenuButton);
            Assert.NotNull(place);
            Assert.Equal(1, place.Value.ReportId);
            Assert.Equal(4, place.Value.ByteIndex);
            Assert.Equal(0x80, place.Value.Mask);
        }

        [Theory]
        [InlineData(1, 1, 0x10)]
        [InlineData(108, 14, 0x80)]
        public void Buttons_FollowTheHatSwitch(int button, int byteIndex, int mask)
        {
            var place = HidButtonLocator.Locate(PodiumDdPlusCol01, button);
            Assert.Equal(byteIndex, place.Value.ByteIndex);
            Assert.Equal((byte)mask, place.Value.Mask);
        }

        [Fact]
        public void NoSuchButton_OrNoDescriptor_IsNull()
        {
            Assert.Null(HidButtonLocator.Locate(PodiumDdPlusCol01, 109));
            Assert.Null(HidButtonLocator.Locate(null, 28));
            Assert.Null(HidButtonLocator.Locate(new byte[] { 0x05 }, 28));
        }
    }
}
