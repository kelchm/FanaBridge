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

        private static void Tap(Action<byte[], int> input, Clock clock, int holdMs = 120)
        {
            input(InputReport(true), 34);
            clock.T += holdMs;
            input(InputReport(false), 34);
        }

        [Fact]
        public void ShortTap_OpensAndCloses_AndStaysOpenIndefinitelyWithNoAutoClose()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);
            var input = t.BeginInputWatch();
            Assert.False(t.IsOpen);

            // Opening press immediately marks open while held, and stays open on release.
            input(InputReport(true), 34);
            Assert.True(t.IsOpen);
            clock.T += 120;
            input(InputReport(false), 34);
            Assert.True(t.IsOpen);

            // PBMR does not auto-close: still open 5 minutes later with no input.
            clock.T += 300_000;
            Assert.True(t.IsOpen);

            // Closing press keeps IsOpen true while held, clears on short release.
            input(InputReport(true), 34);
            Assert.True(t.IsOpen);
            clock.T += 130;
            input(InputReport(false), 34);
            Assert.False(t.IsOpen);
        }

        [Fact]
        public void LongHold_WithTuningStream_ClosesUnlessFirmwareEmitsModeSwitch()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now)
            {
                HasTuningStream = true,
            };
            var input = t.BeginInputWatch();
            t.OnTuningReport(TuningReport());
            clock.T += TuningMenuTracker.DefaultConnectGraceMs;

            // Open via short tap.
            Tap(input, clock);
            Assert.True(t.IsOpen);

            // Mid-length hold (e.g. 2.2 s, shorter than the ~3 s firmware trigger)
            // with no FF 03 change closes the menu cleanly — no timer dead zone.
            Tap(input, clock, holdMs: 2_200);
            Assert.False(t.IsOpen);

            // Re-open, then hold while a host tuning read or identical poll arrives:
            // neither counts as a Standard ↔ Advanced switch, so release still closes.
            Tap(input, clock);
            Assert.True(t.IsOpen);
            input(InputReport(true), 34);
            clock.T += 1_800;
            t.OnTuningReport(TuningReport(ff: 0x60), hostOperationActive: true);
            t.OnTuningReport(TuningReport(ff: 0x60)); // identical to baseline
            clock.T += 400;
            input(InputReport(false), 34);
            Assert.False(t.IsOpen);

            // Re-open, then hold until firmware pushes a changed FF 03 (Standard ↔ Advanced):
            // release must keep the menu open.
            Tap(input, clock);
            Assert.True(t.IsOpen);
            input(InputReport(true), 34);
            clock.T += 3_000;
            var switched = TuningReport(ff: 0x60);
            switched[2] = 0x82; // Standard mode
            t.OnTuningReport(switched);
            clock.T += 200;
            input(InputReport(false), 34);
            Assert.True(t.IsOpen);

            // Next short tap closes cleanly.
            Tap(input, clock);
            Assert.False(t.IsOpen);

            // Long hold from closed opens the menu without switching modes on hardware,
            // so release must mark it open even with no FF 03 change.
            Tap(input, clock, holdMs: 2_500);
            Assert.True(t.IsOpen);

            // Short tap closes again.
            Tap(input, clock);
            Assert.False(t.IsOpen);

            // If an FF 03 change also arrives during a closed-menu long hold, release
            // keeps it open without double-counting or toggling back to closed.
            int beforeTransitions = t.TransitionCount;
            input(InputReport(true), 34);
            clock.T += 2_000;
            t.OnTuningReport(TuningReport(ff: 0x3C));
            clock.T += 500;
            input(InputReport(false), 34);
            Assert.True(t.IsOpen);
            Assert.Equal(beforeTransitions + 1, t.TransitionCount);

            // Short tap closes again.
            Tap(input, clock);
            Assert.False(t.IsOpen);
        }

        [Fact]
        public void LongHold_WithTuningStreamAndNoPriorBaseline_StillDetectsModeSwitch()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now)
            {
                HasTuningStream = true,
            };
            var input = t.BeginInputWatch();
            clock.T += TuningMenuTracker.DefaultConnectGraceMs;

            // Open menu before any FF 03 baseline has been seen.
            Tap(input, clock);
            Assert.True(t.IsOpen);

            // Hold until Standard ↔ Advanced emits the session's first FF 03 report.
            input(InputReport(true), 34);
            clock.T += 3_000;
            var switched = TuningReport();
            switched[2] = 0x82;
            t.OnTuningReport(switched);
            clock.T += 200;
            input(InputReport(false), 34);
            Assert.True(t.IsOpen);

            // Next tap closes cleanly.
            Tap(input, clock);
            Assert.False(t.IsOpen);
        }

        [Fact]
        public void LongHold_WithoutTuningStream_FallsBackToLongHoldMs()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);
            Assert.False(t.HasTuningStream);
            var input = t.BeginInputWatch();

            Tap(input, clock);
            Assert.True(t.IsOpen);

            // Shorter than fallback LongHoldMs (3 s) closes.
            Tap(input, clock, holdMs: TuningMenuTracker.DefaultLongHoldMs - 500);
            Assert.False(t.IsOpen);

            Tap(input, clock);
            Assert.True(t.IsOpen);

            // At or above fallback LongHoldMs stays open.
            Tap(input, clock, holdMs: TuningMenuTracker.DefaultLongHoldMs);
            Assert.True(t.IsOpen);

            Tap(input, clock);
            Assert.False(t.IsOpen);
        }

        [Fact]
        public void UnsolicitedTuningReport_IgnoredDuringConnectGrace_AndIdenticalPollsIgnored()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);
            var input = t.BeginInputWatch();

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
            Tap(input, clock);
            Assert.False(t.IsOpen);
        }

        [Fact]
        public void Reset_ClearsOpenAndHeldState_WithoutRestartingConnectGrace()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);
            var input = t.BeginInputWatch();
            t.OnTuningReport(TuningReport(ff: 0x63));
            clock.T += TuningMenuTracker.DefaultConnectGraceMs;
            input(InputReport(true), 34);
            Assert.True(t.IsOpen);

            t.Reset();
            Assert.False(t.IsOpen);

            // Reset retains the comparison baseline and elapsed grace.
            t.OnTuningReport(TuningReport(ff: 0x63));
            Assert.False(t.IsOpen);
            t.OnTuningReport(TuningReport());
            Assert.True(t.IsOpen);
        }

        [Fact]
        public void FirstReportAfterGrace_SeedsBaseline_ThenAnEditRecoversTheMenu()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);
            clock.T += TuningMenuTracker.DefaultConnectGraceMs;

            var poll = TuningReport();
            t.OnTuningReport(poll);
            t.OnTuningReport(TuningReport());
            Assert.False(t.IsOpen);
            Assert.Equal(0, t.TransitionCount);

            // The reader can reuse its buffer without changing the saved baseline.
            poll[4]--;
            t.OnTuningReport(poll);
            Assert.True(t.IsOpen);
            Assert.Equal(1, t.TransitionCount);
        }

        [Fact]
        public void ChangedReportDuringOpeningTap_DoesNotToggleBackOnRelease()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);
            var input = t.BeginInputWatch();
            t.OnTuningReport(TuningReport());
            clock.T += TuningMenuTracker.DefaultConnectGraceMs;

            input(InputReport(true), 34);
            t.OnTuningReport(TuningReport(ff: 0x63));
            clock.T += 120;
            input(InputReport(false), 34);
            Assert.True(t.IsOpen);
            Assert.Equal(1, t.TransitionCount);

            Tap(input, clock);
            Assert.False(t.IsOpen);
        }

        [Fact]
        public void OtherReports_ShortOrWrongId_Ignored()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now);
            var input = t.BeginInputWatch();

            var wrongId = InputReport(true);
            wrongId[0] = 2;
            input(wrongId, 34);
            input(InputReport(true), 4);
            input(null!, 0);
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

            // A host read can supply the first baseline even after connect grace.
            r.Clock.T += TuningMenuTracker.DefaultConnectGraceMs;
            r.HostTuningActive = true;
            r.TuningTap!(SampleReport(1));
            Assert.False(r.F.IsOpen);

            r.HostTuningActive = false;
            r.TuningTap!(SampleReport(1));
            Assert.False(r.F.IsOpen);
            r.TuningTap!(SampleReport(2));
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
            Assert.True(r.Watches[0].Disposed);
            r.TapButton28(); // A late callback during the retry delay.
            Assert.Equal(transitionsBeforeDrop, r.F.TransitionCount);

            // Same transport + same attachment restart preserves the latched open state and
            // keeps TransitionCount monotonic, so the user's closing tap closes cleanly
            // instead of inverting the toggle.
            r.Clock.T += 1;
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.Equal(2, r.Watches.Count);
            Assert.Single(r.Taps);
            Assert.True(r.Watches[0].Disposed);
            Assert.False(r.Taps[0].Disposed);
            Assert.True(r.F.IsOpen);
            Assert.Equal(transitionsBeforeDrop, r.F.TransitionCount);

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

        private static byte[] SampleReport(byte encoderMode)
        {
            var buf = new byte[64];
            buf[0] = 0xFF;
            buf[1] = 0x03;
            buf[2] = 0x02;
            buf[18] = encoderMode;
            return buf;
        }

        [Fact]
        public void HostWrite_UpdatesBaseline_WithoutLatchingOnWriteOrLaterPoll()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.TuningTap!(SampleReport(1));
            r.Clock.T += TuningMenuTracker.DefaultConnectGraceMs;
            r.HostTuningActive = true;
            r.TuningTap!(SampleReport(2));
            Assert.False(r.F.IsOpen);

            r.HostTuningActive = false;
            r.TuningTap!(SampleReport(2));
            Assert.False(r.F.IsOpen);
            Assert.Equal(0, r.F.TransitionCount);

            r.TuningTap!(SampleReport(1));
            Assert.True(r.F.IsOpen);
            Assert.Equal(1, r.F.TransitionCount);
        }

        [Fact]
        public void Restart_PreservesBaseline_AndDoesNotRestartConnectGrace()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.TuningTap!(SampleReport(1));
            r.Watches[0].IsAlive = false;
            r.Clock.T += TuningMenuFollower.RetryMs;
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.Equal(2, r.Watches.Count);
            r.TuningTap!(SampleReport(1));
            Assert.False(r.F.IsOpen);
            Assert.Equal(0, r.F.TransitionCount);

            r.TuningTap!(SampleReport(2));
            Assert.True(r.F.IsOpen);
            r.TapButton28();
            Assert.False(r.F.IsOpen);
            Assert.Equal(2, r.F.TransitionCount);
        }

        [Fact]
        public void Restart_DeliversInFlightEdit_AndNextTapClosesMenu()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.TuningTap!(SampleReport(1));
            r.Clock.T += TuningMenuFollower.RetryMs;
            var captured = r.TuningTap!;
            r.Watches[0].IsAlive = false;
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.Equal(2, r.Watches.Count);
            captured(SampleReport(2));
            Assert.True(r.F.IsOpen);
            Assert.Equal(1, r.F.TransitionCount);

            r.TapButton28();
            r.TuningTap!(SampleReport(2));
            Assert.False(r.F.IsOpen);
            Assert.Equal(2, r.F.TransitionCount);
        }

        [Fact]
        public void FailedRestart_KeepsEditsWhileDown_AndRejectsRetiredButtonCallbacks()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.TuningTap!(SampleReport(1));
            var oldInput = r.Input!;
            r.Watches[0].IsAlive = false;
            r.Clock.T += TuningMenuFollower.RetryMs;
            r.WatchDiesAtOnce = true;
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.True(r.Watches[1].Disposed);
            var failedInput = r.Input!;
            r.TuningTap!(SampleReport(2));
            Assert.False(r.F.IsOpen);

            r.WatchDiesAtOnce = false;
            r.Clock.T += TuningMenuFollower.RetryMs;
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.True(r.F.IsOpen);
            Assert.Single(r.Taps);
            r.TapButton28();
            oldInput(DisplayButtonTrackerTests.Report(true), 34);
            Assert.False(r.F.IsOpen);
            failedInput(DisplayButtonTrackerTests.Report(true), 34);
            Assert.False(r.F.IsOpen);
            Assert.Equal(2, r.F.TransitionCount);
        }

        [Fact]
        public void Restart_DropsInterruptedPress_AndIgnoresLateReleaseDuringNewPress()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.Clock.T += TuningMenuFollower.RetryMs;
            var oldInput = r.Input!;
            oldInput(DisplayButtonTrackerTests.Report(true), 34);
            Assert.True(r.F.IsOpen);
            r.Watches[0].IsAlive = false;
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.False(r.F.IsOpen);
            r.Input!(DisplayButtonTrackerTests.Report(false), 34);
            Assert.False(r.F.IsOpen);

            r.Input!(DisplayButtonTrackerTests.Report(true), 34);
            oldInput(DisplayButtonTrackerTests.Report(false), 34);
            Assert.Equal(0, r.F.TransitionCount);
            r.Input!(DisplayButtonTrackerTests.Report(false), 34);
            Assert.True(r.F.IsOpen);
            Assert.Equal(1, r.F.TransitionCount);
        }

        [Fact]
        public void Reseat_DiscardsBaselineAndLateCallbacks_ButKeepsTransitionCount()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.TuningTap!(SampleReport(1));
            r.TapButton28();
            var oldInput = r.Input!;
            var oldTap = r.TuningTap!;

            r.F.Follow(true, TransportA, "PHUB/PBMR#2");
            r.Clock.T += TuningMenuTracker.DefaultConnectGraceMs;
            r.TuningTap!(SampleReport(2));
            oldInput(DisplayButtonTrackerTests.Report(true), 34);
            oldTap(SampleReport(3));
            Assert.False(r.F.IsOpen);
            Assert.Equal(1, r.F.TransitionCount);

            r.TuningTap!(SampleReport(3));
            Assert.True(r.F.IsOpen);
            Assert.Equal(2, r.F.TransitionCount);
        }

        [Fact]
        public void TapLiveTuningReports_ReturnsNullWhenDisconnected_AndLiveTokenWhenQueueExists()
        {
            using (var transport = new FanatecTransport())
            {
                Assert.Null(transport.TapLiveTuningReports(_ => { }));

                var queues = new Col03QueueSet();
                transport.BeginReaderSessionForTest(queues);

                byte[]? observed = null;
                using (var token = transport.TapLiveTuningReports(r => observed = r))
                {
                    Assert.NotNull(token);
                    var frame = SampleReport(0x42);
                    queues.Route(frame, frame.Length);
                    Assert.NotNull(observed);
                }
            }
        }
    }
}
