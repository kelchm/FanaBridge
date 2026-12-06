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

        private static byte[] Report(bool held)
        {
            var r = new byte[34];
            r[0] = 1;
            r[1] = 8;
            if (held) r[4] = 0x80;
            return r;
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
        public void Touched_WhileHeldAndJustAfter()
        {
            var clock = new Clock();
            var b = DisplayButtonTracker.For("PHUB", "PBME", clock.Now);
            Assert.Null(b.Touched());   // no report yet

            b.OnReport(Report(false), 34);
            Assert.False(b.Touched());

            b.OnReport(Report(true), 34);
            Assert.True(b.Touched());

            // Let go; reports keep coming.
            for (int i = 0; i < 60; i++)
            {
                clock.T += 10;
                b.OnReport(Report(false), 34);
                Assert.Equal((i + 1) * 10 <= b.TouchWindowMs, b.Touched());
            }
            Assert.False(b.Touched());
        }

        [Fact]
        public void Touched_UnknownWhenReportsStop()
        {
            var clock = new Clock();
            var b = DisplayButtonTracker.For("PHUB", "PBME", clock.Now);
            b.OnReport(Report(false), 34);
            clock.T += 1_001;
            Assert.Null(b.Touched());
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
            Assert.Null(b.Touched());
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

        private static DisplayButtonFollower Make(Clock clock, List<FakeWatch> started,
            List<Action<byte[], int>> callbacks = null, bool fail = false)
            => new DisplayButtonFollower(cb =>
            {
                if (fail) return null;
                var w = new FakeWatch();
                started.Add(w);
                callbacks?.Add(cb);
                return w;
            }, clock.Now);

        [Fact]
        public void NotWanted_OrUnknownWheel_StartsNothing()
        {
            var clock = new Clock();
            var started = new List<FakeWatch>();
            var f = Make(clock, started);
            Assert.Null(f.Follow(false, "PHUB", "PBME"));
            Assert.Null(f.Follow(true, "PHUB", "PBMR"));
            Assert.Empty(started);
        }

        [Fact]
        public void Wanted_StartsOneWatch_FedIntoTheAnswer()
        {
            var clock = new Clock();
            var started = new List<FakeWatch>();
            var callbacks = new List<Action<byte[], int>>();
            var f = Make(clock, started, callbacks);

            var touched = f.Follow(true, "PHUB", "PBME");
            Assert.NotNull(touched);
            Assert.Null(touched());
            for (int i = 0; i < 10; i++)
                Assert.Same(touched, f.Follow(true, "PHUB", "PBME"));
            Assert.Single(started);

            var held = new byte[34];
            held[0] = 1;
            held[4] = 0x80;
            callbacks[0](held, held.Length);
            Assert.True(touched());
        }

        [Fact]
        public void StoppedWatch_RestartedAfterAWhile()
        {
            var clock = new Clock();
            var started = new List<FakeWatch>();
            var f = Make(clock, started);
            f.Follow(true, "PHUB", "PBME");
            started[0].IsAlive = false;

            clock.T += DisplayButtonFollower.RetryMs - 1;
            f.Follow(true, "PHUB", "PBME");
            Assert.Single(started);
            clock.T += 1;
            f.Follow(true, "PHUB", "PBME");
            Assert.Equal(2, started.Count);
            Assert.True(started[0].Disposed);
        }

        [Fact]
        public void WatchCantStart_RetriedAfterAWhile()
        {
            var clock = new Clock();
            int tries = 0;
            var f = new DisplayButtonFollower(cb => { tries++; return null; }, clock.Now);
            Assert.NotNull(f.Follow(true, "PHUB", "PBME"));
            f.Follow(true, "PHUB", "PBME");
            Assert.Equal(1, tries);
            clock.T += DisplayButtonFollower.RetryMs;
            f.Follow(true, "PHUB", "PBME");
            Assert.Equal(2, tries);
        }

        [Fact]
        public void NoLongerWanted_OrWheelChanged_StopsTheWatch()
        {
            var clock = new Clock();
            var started = new List<FakeWatch>();
            var f = Make(clock, started);
            f.Follow(true, "PHUB", "PBME");
            Assert.Null(f.Follow(false, "PHUB", "PBME"));
            Assert.True(started[0].Disposed);

            f.Follow(true, "PHUB", "PBME");
            Assert.Null(f.Follow(true, "PHUB", "PBMR"));
            Assert.True(started[1].Disposed);

            f.Follow(true, "PHUB", "PBME");
            f.Stop();
            Assert.True(started[2].Disposed);
        }
    }
}
