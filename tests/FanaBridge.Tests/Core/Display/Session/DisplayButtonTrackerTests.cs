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

        [Theory]
        [InlineData("PHUB", "PBMR")]
        [InlineData("PSWBMW", null)]
        [InlineData(null, "PBME")]
        public void For_OnlyWhereTheButtonIsKnown(string wheel, string module)
        {
            Assert.Null(DisplayButtonTracker.For(wheel, module, () => 0));
            Assert.NotNull(DisplayButtonTracker.For("PHUB", "PBME", () => 0));
        }

        [Fact]
        public void TouchedAt_HeldOrJustLetGo()
        {
            var clock = new Clock();
            var b = DisplayButtonTracker.For("PHUB", "PBME", clock.Now);
            Assert.Null(b.TouchedAt(clock.T));   // no report yet

            // Held from 11 000 to 11 300, reports until 13 000.
            Feed(b, clock, 13_000, from: 11_000, to: 11_300);

            Assert.False(b.TouchedAt(10_900));
            Assert.True(b.TouchedAt(10_960));    // pressed just after the push was read
            Assert.True(b.TouchedAt(11_100));
            Assert.True(b.TouchedAt(11_290 + b.TouchWindowMs));
            Assert.False(b.TouchedAt(11_300 + b.TouchWindowMs));
            Assert.False(b.TouchedAt(12_900));
        }

        [Fact]
        public void TouchedAt_JudgedByWhenThePushWasRead_NotWhenAsked()
        {
            var clock = new Clock();
            var b = DisplayButtonTracker.For("PHUB", "PBME", clock.Now);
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
            var b = DisplayButtonTracker.For("PHUB", "PBME", clock.Now);
            Feed(b, clock, 11_000, from: 10_100, to: 10_200);
            for (int i = 0; i < 3; i++)
                Feed(b, clock, clock.T + 200, from: clock.T + 50, to: clock.T + 100);
            Assert.True(b.TouchedAt(10_150));
        }

        [Fact]
        public void TouchedAt_NoReportsSince_MeansUnchanged()
        {
            var clock = new Clock();
            var b = DisplayButtonTracker.For("PHUB", "PBME", clock.Now);
            Feed(b, clock, 10_100);
            clock.T += 60_000;
            Assert.False(b.TouchedAt(clock.T));

            // Pressed and let go, then nothing more is sent.
            Feed(b, clock, clock.T + 100, from: clock.T, to: clock.T + 50);
            Assert.True(b.TouchedAt(clock.T + 400));
            Assert.False(b.TouchedAt(clock.T + 5_000));
        }

        [Fact]
        public void OtherReports_Ignored()
        {
            var clock = new Clock();
            var b = DisplayButtonTracker.For("PHUB", "PBME", clock.Now);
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

        private sealed class FakeTap : IDisposable
        {
            public bool Disposed;
            public void Dispose() => Disposed = true;
        }

        private sealed class Rig
        {
            public readonly Clock Clock = new Clock();
            public readonly List<FakeWatch> Watches = new List<FakeWatch>();
            public readonly List<FakeTap> Taps = new List<FakeTap>();
            public readonly List<object> StartedOn = new List<object>();
            public Action<byte[], int> Input;
            public Action<byte[]> PushRead;
            public bool Fail;
            public readonly DisplayButtonFollower F;

            public Rig()
            {
                F = new DisplayButtonFollower(
                    (transport, cb) =>
                    {
                        if (Fail) return null;
                        StartedOn.Add(transport);
                        Input = cb;
                        var w = new FakeWatch();
                        Watches.Add(w);
                        return w;
                    },
                    (transport, cb) =>
                    {
                        PushRead = cb;
                        var tap = new FakeTap();
                        Taps.Add(tap);
                        return tap;
                    },
                    Clock.Now);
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

        private static byte[] Push(byte tag) => new byte[] { 0xFF, 0x05, 0x01, 0x03, tag };

        [Fact]
        public void NotWanted_OrUnknownWheel_StartsNothing()
        {
            var r = new Rig();
            Assert.False(r.F.Follow(false, TransportA, "PHUB", "PBME"));
            Assert.False(r.F.Follow(true, TransportA, "PHUB", "PBMR"));
            Assert.False(r.F.Follow(true, null, "PHUB", "PBME"));
            Assert.Empty(r.Watches);
            Assert.Null(r.F.Touched());
        }

        [Fact]
        public void Wanted_StartsOneWatchAndTap()
        {
            var r = new Rig();
            for (int i = 0; i < 10; i++)
                Assert.True(r.F.Follow(true, TransportA, "PHUB", "PBME"));
            Assert.Single(r.Watches);
            Assert.Single(r.Taps);
        }

        [Fact]
        public void Touched_AsItWasWhenThePushWasRead()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB", "PBME");
            r.InputFor(200, held: true);
            r.InputFor(100, held: false);
            r.PushRead(Push(1));                  // read just after letting go
            r.InputFor(2_000, held: false);       // handled much later
            r.PushRead(Push(2));

            r.F.OnPushHandling(Push(1));
            Assert.True(r.F.Touched());
            r.F.OnPushHandling(Push(2));
            Assert.False(r.F.Touched());
            r.F.OnPushHandling(Push(3));          // never seen read
            Assert.Null(r.F.Touched());
        }

        [Fact]
        public void Touched_UnknownOnceTheWatchHasStopped()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB", "PBME");
            r.InputFor(200, held: false);
            r.PushRead(Push(1));
            r.Watches[0].IsAlive = false;
            r.F.OnPushHandling(Push(1));
            Assert.Null(r.F.Touched());
        }

        [Fact]
        public void StoppedWatch_RestartedAfterAWhile()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB", "PBME");
            r.Watches[0].IsAlive = false;

            r.Clock.T += DisplayButtonFollower.RetryMs - 1;
            r.F.Follow(true, TransportA, "PHUB", "PBME");
            Assert.Single(r.Watches);
            r.Clock.T += 1;
            r.F.Follow(true, TransportA, "PHUB", "PBME");
            Assert.Equal(2, r.Watches.Count);
            Assert.True(r.Watches[0].Disposed);
            Assert.True(r.Taps[0].Disposed);
        }

        [Fact]
        public void WatchCantStart_RetriedAfterAWhile()
        {
            var r = new Rig { Fail = true };
            Assert.True(r.F.Follow(true, TransportA, "PHUB", "PBME"));
            r.F.Follow(true, TransportA, "PHUB", "PBME");
            Assert.Equal(1, r.Taps.Count);
            r.Clock.T += DisplayButtonFollower.RetryMs;
            r.F.Follow(true, TransportA, "PHUB", "PBME");
            Assert.Equal(2, r.Taps.Count);
            Assert.True(r.Taps[0].Disposed);
        }

        [Fact]
        public void NewTransport_StartsAgainOnIt()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB", "PBME");
            r.InputFor(200, held: true);
            r.F.Follow(true, TransportB, "PHUB", "PBME");
            Assert.True(r.Watches[0].Disposed);
            Assert.Equal(new[] { TransportA, TransportB }, r.StartedOn);

            // What the old transport saw is gone.
            r.InputFor(100, held: false);
            r.PushRead(Push(1));
            r.F.OnPushHandling(Push(1));
            Assert.False(r.F.Touched());
        }

        [Fact]
        public void NoLongerWanted_OrWheelChanged_StopsTheWatch()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB", "PBME");
            Assert.False(r.F.Follow(false, TransportA, "PHUB", "PBME"));
            Assert.True(r.Watches[0].Disposed);
            Assert.True(r.Taps[0].Disposed);

            r.F.Follow(true, TransportA, "PHUB", "PBME");
            Assert.False(r.F.Follow(true, TransportA, "PHUB", "PBMR"));
            Assert.True(r.Watches[1].Disposed);

            r.F.Follow(true, TransportA, "PHUB", "PBME");
            r.F.Stop();
            Assert.True(r.Watches[2].Disposed);
        }
    }
}
