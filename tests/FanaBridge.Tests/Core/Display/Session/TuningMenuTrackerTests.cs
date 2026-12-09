using System;
using System.Collections.Generic;
using FanaBridge.Core.Display.Session;
using FanaBridge.Core.Transport;
using Xunit;

namespace FanaBridge.Tests.Core.Display.Session
{
    public class TuningMenuTrackerTests
    {
        private sealed class Clock { public long T = 10_000; public long Now() => T; }

        private static byte[] InputReport(bool held) => DisplayButtonTrackerTests.Report(held);

        private static byte[] TuningReport(byte ff = 0x64)
        {
            var r = new byte[64];
            r[0] = 0xFF;
            r[1] = 0x03;
            r[2] = 0x02;
            r[4] = ff;
            return r;
        }

        private static void Tap(TuningMenuTracker t, Clock clock, int holdMs = 120)
        {
            t.OnInputReport(InputReport(true), 34);
            clock.T += holdMs;
            t.OnInputReport(InputReport(false), 34);
        }

        [Fact]
        public void ShortTap_OpensAndCloses_AndStaysOpenIndefinitelyWithNoAutoClose()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);
            Assert.False(t.IsOpen);

            // Opening press immediately marks open while held, and stays open on release.
            t.OnInputReport(InputReport(true), 34);
            Assert.True(t.IsOpen);
            clock.T += 120;
            t.OnInputReport(InputReport(false), 34);
            Assert.True(t.IsOpen);

            // PBMR does not auto-close: still open 5 minutes later with no input.
            clock.T += 300_000;
            Assert.True(t.IsOpen);

            // Closing press keeps IsOpen true while held, clears on short release.
            t.OnInputReport(InputReport(true), 34);
            Assert.True(t.IsOpen);
            clock.T += 130;
            t.OnInputReport(InputReport(false), 34);
            Assert.False(t.IsOpen);
        }

        [Fact]
        public void LongHold_StandardAdvancedSwitch_DoesNotInvertToggle()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);

            // Open via short tap.
            Tap(t, clock);
            Assert.True(t.IsOpen);

            // Hold 3 s (Standard ↔ Advanced): must stay open on release.
            Tap(t, clock, holdMs: 3_000);
            Assert.True(t.IsOpen);

            // Next short tap closes cleanly.
            Tap(t, clock);
            Assert.False(t.IsOpen);

            // Long hold from closed leaves latched state closed (so a closed-menu hold
            // that does not open the menu never wedges logo resends paused).
            Tap(t, clock, holdMs: 2_500);
            Assert.False(t.IsOpen);

            // If a closed-menu long hold DOES switch Standard ↔ Advanced on hardware,
            // the base emits a changed FF 03 report, which marks the menu open.
            clock.T += TuningMenuTracker.DefaultConnectGraceMs;
            t.OnTuningReport(TuningReport(ff: 0x3C));
            Assert.True(t.IsOpen);

            // Short tap closes again.
            Tap(t, clock);
            Assert.False(t.IsOpen);
        }

        [Fact]
        public void UnsolicitedTuningReport_IgnoredDuringConnectGrace_AndIdenticalPollsIgnored()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);

            // Connect-time FF 03 push (~100 ms to <2 s after start) is ignored,
            // and seeds the baseline payload for read-poll deduplication.
            clock.T += 100;
            t.OnTuningReport(TuningReport(ff: 0x64));
            Assert.False(t.IsOpen);

            clock.T += TuningMenuTracker.DefaultConnectGraceMs - 101;
            t.OnTuningReport(TuningReport(ff: 0x64));
            Assert.False(t.IsOpen);

            // Once past connect grace, an identical report (e.g. an external FF 03 02 read poll)
            // must not falsely mark the tuning menu open.
            clock.T += 1;
            t.OnTuningReport(TuningReport(ff: 0x64));
            Assert.False(t.IsOpen);

            // A changed payload recovers from desync (e.g. tuning menu was already open
            // before watching began and the user nudged a setting).
            t.OnTuningReport(TuningReport(ff: 0x63));
            Assert.True(t.IsOpen);

            // Closing via Button 28 clears it cleanly.
            Tap(t, clock);
            Assert.False(t.IsOpen);
        }

        [Fact]
        public void Reset_ClearsOpenAndHeldState_WithoutRestartingConnectGrace()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);

            clock.T += TuningMenuTracker.DefaultConnectGraceMs;
            t.OnInputReport(InputReport(true), 34);
            Assert.True(t.IsOpen);

            t.Reset();
            Assert.False(t.IsOpen);

            // Connect grace is still elapsed, so a subsequent FF 03 still catches desync.
            t.OnTuningReport(TuningReport());
            Assert.True(t.IsOpen);
        }

        [Fact]
        public void OtherReports_ShortOrWrongId_Ignored()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);

            var wrongId = InputReport(true);
            wrongId[0] = 2;
            t.OnInputReport(wrongId, 34);
            t.OnInputReport(InputReport(true), 4);
            t.OnInputReport(null, 0);
            t.OnTuningReport(null);
            t.OnTuningReport(Array.Empty<byte>());

            Assert.False(t.IsOpen);
        }
    }

    public class TuningMenuFollowerTests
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
            public void Dispose() { Disposed = true; }
        }

        private sealed class Rig
        {
            public readonly Clock Clock = new Clock();
            public readonly List<FakeWatch> Watches = new List<FakeWatch>();
            public readonly List<FakeTap> Taps = new List<FakeTap>();
            public readonly List<string> Logs = new List<string>();
            public Action<byte[], int>? Input;
            public Action<byte[]>? TuningTap;
            public bool FailWatch;
            public bool WatchDiesAtOnce;
            public bool NoButton;
            public bool HostTuningActive;
            public int Located;
            public int WatchStarts;
            public readonly TuningMenuFollower F;

            public Rig()
            {
                F = new TuningMenuFollower(
                    transport =>
                    {
                        Located++;
                        return NoButton ? (ButtonPlace?)null : DisplayButtonTrackerTests.Place;
                    },
                    (transport, cb) =>
                    {
                        WatchStarts++;
                        if (FailWatch) return null;
                        Input = cb;
                        var w = new FakeWatch { IsAlive = !WatchDiesAtOnce };
                        Watches.Add(w);
                        return w;
                    },
                    (transport, cb) =>
                    {
                        TuningTap = cb;
                        var tap = new FakeTap();
                        Taps.Add(tap);
                        return tap;
                    },
                    Clock.Now,
                    () => HostTuningActive,
                    Logs.Add);
            }

            public void TapButton28(int holdMs = 120)
            {
                Input!(DisplayButtonTrackerTests.Report(true), 34);
                Clock.T += holdMs;
                Input!(DisplayButtonTrackerTests.Report(false), 34);
            }
        }

        private static readonly object TransportA = new object();
        private static readonly object TransportB = new object();

        [Fact]
        public void NotWanted_OrNoButton_StartsNothing()
        {
            var r = new Rig();
            Assert.False(r.F.Follow(false, TransportA, "PHUB/PBMR#1"));
            Assert.False(r.F.Follow(true, null, "PHUB/PBMR#1"));

            r.NoButton = true;
            Assert.False(r.F.Follow(true, TransportA, "PHUB/PBMR#1"));
            Assert.False(r.F.Follow(true, TransportA, "PHUB/PBMR#1"));
            Assert.Equal(1, r.Located);
            Assert.Empty(r.Watches);
            Assert.Empty(r.Taps);
            Assert.False(r.F.IsOpen);
        }

        [Fact]
        public void Wanted_StartsWatchAndTuningTap_AndTracksButtonAndUnsolicitedTuning()
        {
            var r = new Rig();
            for (int i = 0; i < 5; i++)
                Assert.True(r.F.Follow(true, TransportA, "PHUB/PBMR#1"));

            Assert.Single(r.Watches);
            Assert.Single(r.Taps);
            Assert.False(r.F.IsOpen);

            // Tap opens, tap closes.
            r.TapButton28();
            Assert.True(r.F.IsOpen);
            r.TapButton28();
            Assert.False(r.F.IsOpen);

            // Past connect grace: host-elicited FF 03 is ignored, unsolicited FF 03 marks open.
            r.Clock.T += TuningMenuTracker.DefaultConnectGraceMs;
            r.HostTuningActive = true;
            r.TuningTap!(new byte[] { 0xFF, 0x03, 0x02 });
            Assert.False(r.F.IsOpen);

            r.HostTuningActive = false;
            r.TuningTap!(new byte[] { 0xFF, 0x03, 0x02 });
            Assert.True(r.F.IsOpen);

            // Closing via Button 28 clears it.
            r.TapButton28();
            Assert.False(r.F.IsOpen);
        }

        [Fact]
        public void DeadWatch_FailsOpenWhileDown_AndPreservesOpenStateOnSameAttachmentRestart()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.TapButton28();
            Assert.True(r.F.IsOpen);
            int transitionsBeforeDrop = r.F.TransitionCount;
            Assert.True(transitionsBeforeDrop > 0);

            // While the watch is dead, IsOpen fails open (never stuck paused if recovery fails).
            r.Watches[0].IsAlive = false;
            Assert.False(r.F.IsOpen);

            // Retry is measured from the last start attempt (T=10_000; tap advanced +120 ms).
            r.Clock.T = 10_000 + TuningMenuFollower.RetryMs - 1;
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.Single(r.Watches);

            // Same transport + same attachment restart preserves the latched open state and
            // keeps TransitionCount monotonic, so the user's closing tap closes cleanly
            // instead of inverting the toggle.
            r.Clock.T += 1;
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.Equal(2, r.Watches.Count);
            Assert.Equal(2, r.Taps.Count);
            Assert.True(r.Watches[0].Disposed);
            Assert.True(r.Taps[0].Disposed);
            Assert.True(r.F.IsOpen);
            Assert.True(r.F.TransitionCount >= transitionsBeforeDrop);

            r.TapButton28();
            Assert.False(r.F.IsOpen);
            Assert.True(r.F.TransitionCount > transitionsBeforeDrop);
        }

        [Fact]
        public void FailedOrDeadAtOnceWatch_DoesNotRegisterTuningTap_AndLogsOnce()
        {
            var r = new Rig { WatchDiesAtOnce = true };
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.Clock.T += TuningMenuFollower.RetryMs;
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");

            Assert.Empty(r.Taps);
            Assert.All(r.Watches, w => Assert.True(w.Disposed));
            Assert.Equal(2, r.Logs.Count); // 1 button located + 1 failed-once log

            var r2 = new Rig { FailWatch = true };
            r2.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r2.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.Equal(1, r2.WatchStarts);
            Assert.Empty(r2.Taps);
            r2.Clock.T += TuningMenuFollower.RetryMs;
            r2.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.Equal(2, r2.WatchStarts);
            Assert.Equal(2, r2.Logs.Count);
        }

        [Fact]
        public void AttachmentChange_TransportChange_OrStop_DisposesWatchAndTapAndResetsState()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.TapButton28();
            Assert.True(r.F.IsOpen);

            // Reseat of the same wheel (WheelChangeCount bumped): resets cleanly.
            r.F.Follow(true, TransportA, "PHUB/PBMR#2");
            Assert.True(r.Watches[0].Disposed);
            Assert.True(r.Taps[0].Disposed);
            Assert.False(r.F.IsOpen);

            // New transport: disposes and restarts on TransportB.
            r.TapButton28();
            r.F.Follow(true, TransportB, "PHUB/PBMR#2");
            Assert.True(r.Watches[1].Disposed);
            Assert.True(r.Taps[1].Disposed);
            Assert.False(r.F.IsOpen);

            // Stop / not wanted: disposes everything.
            r.F.Follow(false, TransportB, "PHUB/PBMR#2");
            Assert.True(r.Watches[2].Disposed);
            Assert.True(r.Taps[2].Disposed);
            Assert.False(r.F.IsOpen);
        }
    }
}
