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

        private static byte[] TuningReport(byte setup = 0x02, byte ff = 0x64)
        {
            var r = new byte[64];
            r[0] = 0xFF;
            r[1] = 0x03;
            r[2] = setup;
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
        public void LongHold_WithTuningStream_ClosesUnlessModeBitFlipsAfterMinHold()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now)
            {
                HasTuningStream = true,
            };
            var input = t.BeginInputWatch();
            t.OnTuningReport(TuningReport(setup: 0x02)); // Advanced Setup 1 baseline

            // Open via short tap.
            Tap(input, clock);
            Assert.True(t.IsOpen);

            // Mid-length hold (e.g. 2.2 s, shorter than the ~2–3 s firmware trigger)
            // with no FF 03 mode-bit flip closes the menu cleanly — no timer dead zone.
            Tap(input, clock, holdMs: 2_200);
            Assert.False(t.IsOpen);

            // Re-open, then hold past MinModeSwitchHoldMs while non-mode changes arrive:
            // host writes, identical polls, same-mode edits, and volatile bytes 25–27
            // must NOT count as a Standard ↔ Advanced switch, so release still closes.
            Tap(input, clock);
            Assert.True(t.IsOpen);
            input(InputReport(true), 34);
            clock.T += 1_500;
            t.OnTuningReport(TuningReport(setup: 0x82, ff: 0x60), hostOperationActive: true);
            t.OnTuningReport(TuningReport(setup: 0x82, ff: 0x50)); // same mode bit (0x80), different FF
            var volatileOnly = TuningReport(setup: 0x82, ff: 0x50);
            volatileOnly[25] = 0xAA;
            volatileOnly[26] = 0xBB;
            volatileOnly[27] = 0xCC;
            t.OnTuningReport(volatileOnly);
            clock.T += 400;
            input(InputReport(false), 34);
            Assert.False(t.IsOpen);

            // Short closing tap (< MinModeSwitchHoldMs) with a stray bit-7 flip mid-tap
            // still closes the menu cleanly.
            Tap(input, clock);
            Assert.True(t.IsOpen);
            input(InputReport(true), 34);
            clock.T += 100;
            t.OnTuningReport(TuningReport(setup: 0x02)); // flips 0x82 -> 0x02 too early
            clock.T += 50;
            input(InputReport(false), 34);
            Assert.False(t.IsOpen);

            // Early stray bit-7 flip (< MinModeSwitchHoldMs) does not latch even if
            // the user then keeps holding past MinModeSwitchHoldMs.
            Tap(input, clock);
            Assert.True(t.IsOpen);
            input(InputReport(true), 34);
            clock.T += 200;
            t.OnTuningReport(TuningReport(setup: 0x82)); // too early
            clock.T += 1_500;
            input(InputReport(false), 34);
            Assert.False(t.IsOpen);

            // Re-open, then hold past MinModeSwitchHoldMs until firmware flips bit 7
            // (Standard 0x82 -> Advanced 0x02): release must keep the menu open.
            Tap(input, clock);
            Assert.True(t.IsOpen);
            input(InputReport(true), 34);
            clock.T += 2_500;
            t.OnTuningReport(TuningReport(setup: 0x02, ff: 0x60));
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

            // If an FF 03 report arrives during a closed-menu long hold, release still
            // opens the menu once without double-counting.
            int beforeTransitions = t.TransitionCount;
            input(InputReport(true), 34);
            clock.T += 2_000;
            t.OnTuningReport(TuningReport(setup: 0x82, ff: 0x3C));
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

            // Open menu before any FF 03 baseline has been seen.
            Tap(input, clock);
            Assert.True(t.IsOpen);

            // Hold past MinModeSwitchHoldMs until Standard ↔ Advanced emits a report-ID-prefixed FF 03.
            input(InputReport(true), 34);
            clock.T += 2_500;
            var prefixed = new byte[64];
            prefixed[0] = 0x01; // 1-byte report-ID prefix before FF 03
            prefixed[1] = 0xFF;
            prefixed[2] = 0x03;
            prefixed[3] = 0x82;
            t.OnTuningReport(prefixed);
            clock.T += 200;
            input(InputReport(false), 34);
            Assert.True(t.IsOpen);

            // Second mode switch back to Advanced (0x02) on another prefixed frame also confirms.
            input(InputReport(true), 34);
            clock.T += 2_500;
            prefixed[3] = 0x02;
            t.OnTuningReport(prefixed);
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

            // Shorter than fallback LongHoldMs (2.5 s) closes.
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
        public void ExternalTuningReports_NeverOpenClosedMenu_OrInvertButtonTracking()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now)
            {
                HasTuningStream = true,
            };
            var input = t.BeginInputWatch();

            // Connect push, external Fanatec App / FanaLab profile writes, mode toggles,
            // and volatile trailing bytes (25–27) must never mark a closed menu open.
            t.OnTuningReport(TuningReport(setup: 0x02, ff: 0x64));
            clock.T += 10_000;
            t.OnTuningReport(TuningReport(setup: 0x02, ff: 0x50));
            t.OnTuningReport(TuningReport(setup: 0x82, ff: 0x3C));
            var withVolatile = TuningReport(setup: 0x82, ff: 0x3C);
            withVolatile[25] = 0x11;
            withVolatile[26] = 0x22;
            withVolatile[27] = 0x33;
            t.OnTuningReport(withVolatile);

            Assert.False(t.IsOpen);
            Assert.Equal(0, t.TransitionCount);

            // Button 28 tracking stays in sync: tap opens, tap closes.
            Tap(input, clock);
            Assert.True(t.IsOpen);
            Tap(input, clock);
            Assert.False(t.IsOpen);
        }

        [Fact]
        public void ChangedReportDuringOpeningTap_DoesNotToggleBackOnRelease()
        {
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now)
            {
                HasTuningStream = true,
            };
            var input = t.BeginInputWatch();
            t.OnTuningReport(TuningReport(setup: 0x02));

            input(InputReport(true), 34);
            t.OnTuningReport(TuningReport(setup: 0x82, ff: 0x63));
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
            t.OnTuningReport(new byte[] { 0xFF, 0x03 }); // too short to carry byte 2 setup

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
        public void Wanted_StartsWatchAndTuningTap_AndTracksButtonAndModeSwitchHolds()
        {
            var r = new Rig();
            for (int i = 0; i < 5; i++)
                Assert.True(r.F.Follow(true, TransportA, "PHUB/PBMR#1"));

            Assert.Single(r.Watches);
            Assert.Single(r.Taps);
            Assert.False(r.F.IsOpen);

            // Seed Advanced mode baseline; external FF 03 changes while closed never open.
            r.TuningTap!(SampleReport(1, setup: 0x02));
            r.TuningTap!(SampleReport(2, setup: 0x02));
            Assert.False(r.F.IsOpen);

            // Tap opens; holding past MinModeSwitchHoldMs with bit-7 flip stays open.
            r.TapButton28();
            Assert.True(r.F.IsOpen);
            r.Input!(DisplayButtonTrackerTests.Report(true), 34);
            r.Clock.T += 2_500;
            r.TuningTap!(SampleReport(2, setup: 0x82));
            r.Clock.T += 100;
            r.Input!(DisplayButtonTrackerTests.Report(false), 34);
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

        private static byte[] SampleReport(byte encoderMode, byte setup = 0x02)
        {
            var buf = new byte[64];
            buf[0] = 0xFF;
            buf[1] = 0x03;
            buf[2] = setup;
            buf[18] = encoderMode;
            return buf;
        }

        [Fact]
        public void HostModeSwitch_UpdatesSetupBaseline_WithoutConfirmingManualHold()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.TuningTap!(SampleReport(1, setup: 0x02));
            r.TapButton28();
            Assert.True(r.F.IsOpen);

            // Host toggle during an in-menu hold updates baseline to 0x82 without
            // counting as a manual Standard ↔ Advanced switch.
            r.Input!(DisplayButtonTrackerTests.Report(true), 34);
            r.Clock.T += 1_500;
            r.HostTuningActive = true;
            r.TuningTap!(SampleReport(1, setup: 0x82));
            r.HostTuningActive = false;
            r.TuningTap!(SampleReport(1, setup: 0x82)); // same setup byte as updated baseline
            r.Clock.T += 200;
            r.Input!(DisplayButtonTrackerTests.Report(false), 34);
            Assert.False(r.F.IsOpen);
        }

        [Fact]
        public void Restart_PreservesSetupBaseline_AndTracksModeSwitchAfterWatchRecovery()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.TuningTap!(SampleReport(1, setup: 0x02));
            r.TapButton28();
            Assert.True(r.F.IsOpen);

            r.Watches[0].IsAlive = false;
            r.Clock.T += TuningMenuFollower.RetryMs;
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.Equal(2, r.Watches.Count);
            Assert.Single(r.Taps);
            Assert.True(r.F.IsOpen);

            // Baseline 0x02 survived restart: same-mode report during hold still closes.
            r.Input!(DisplayButtonTrackerTests.Report(true), 34);
            r.Clock.T += 1_500;
            r.TuningTap!(SampleReport(2, setup: 0x02));
            r.Clock.T += 100;
            r.Input!(DisplayButtonTrackerTests.Report(false), 34);
            Assert.False(r.F.IsOpen);
            Assert.Equal(2, r.F.TransitionCount);
        }

        [Fact]
        public void FailedRestart_RejectsRetiredButtonCallbacks()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.TapButton28();
            Assert.True(r.F.IsOpen);
            var oldInput = r.Input!;

            r.Watches[0].IsAlive = false;
            r.Clock.T += TuningMenuFollower.RetryMs;
            r.WatchDiesAtOnce = true;
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            Assert.True(r.Watches[1].Disposed);
            var failedInput = r.Input!;
            Assert.False(r.F.IsOpen); // fails open while watch is down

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
        public void Reseat_DiscardsOldCallbacks_ButKeepsTransitionCount()
        {
            var r = new Rig();
            r.F.Follow(true, TransportA, "PHUB/PBMR#1");
            r.TuningTap!(SampleReport(1, setup: 0x02));
            r.TapButton28();
            var oldInput = r.Input!;
            var oldTap = r.TuningTap!;

            r.F.Follow(true, TransportA, "PHUB/PBMR#2");
            oldInput(DisplayButtonTrackerTests.Report(true), 34);
            oldTap(SampleReport(2, setup: 0x82));
            Assert.False(r.F.IsOpen);
            Assert.Equal(1, r.F.TransitionCount);

            r.TapButton28();
            Assert.True(r.F.IsOpen);
            Assert.Equal(2, r.F.TransitionCount);
        }

        [Fact]
        public void ClutchAxis_PausesWhilePulled_HoldsThroughReleaseSettle_AndRepaintsAfter()
        {
            var clutchAxis = new AxisPlace { ReportId = 1, ByteIndex = 23, LogicalMin = 0, LogicalMax = 65535 };
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now, clutchAxis: clutchAxis);
            var input = t.BeginInputWatch();

            byte[] ReportWithClutch(ushort y, bool btn28 = false, byte reportId = 1)
            {
                var buf = DisplayButtonTrackerTests.Report(btn28);
                buf[0] = reportId;
                buf[23] = (byte)(y & 0xFF);
                buf[24] = (byte)(y >> 8);
                return buf;
            }

            // Before rest is observed, a 0 reading must never wedge IsOpen true.
            input(ReportWithClutch(0), 34);
            Assert.False(t.IsOpen);

            // Observe rest (65535), then pull fully (0): pauses logo refreshes.
            input(ReportWithClutch(65535), 34);
            Assert.False(t.IsOpen);
            input(ReportWithClutch(0), 34);
            Assert.True(t.IsOpen);

            // Holding mid-range bite point (~40% pulled) stays paused until released near rest.
            input(ReportWithClutch(39321), 34);
            Assert.True(t.IsOpen);

            // Releasing back near rest bumps TransitionCount and holds IsOpen true
            // through the post-release settle window so firmware finishes exiting CBP.
            int beforeRelease = t.TransitionCount;
            input(ReportWithClutch(65535), 34);
            Assert.Equal(beforeRelease + 1, t.TransitionCount);
            Assert.True(t.IsOpen);

            clock.T += TuningMenuTracker.DefaultClutchReleaseSettleMs - 1;
            Assert.True(t.IsOpen);

            clock.T += 1;
            Assert.False(t.IsOpen);

            // Re-pulling during the settle window restarts a fresh settle on the next release.
            input(ReportWithClutch(0), 34);
            input(ReportWithClutch(65535), 34);
            clock.T += TuningMenuTracker.DefaultClutchReleaseSettleMs / 2;
            Assert.True(t.IsOpen);
            input(ReportWithClutch(0), 34);
            clock.T += TuningMenuTracker.DefaultClutchReleaseSettleMs + 100;
            Assert.True(t.IsOpen);
            input(ReportWithClutch(65535), 34);
            clock.T += TuningMenuTracker.DefaultClutchReleaseSettleMs - 1;
            Assert.True(t.IsOpen);
            clock.T += 1;
            Assert.False(t.IsOpen);

            // Pulling and releasing clutch while the tuning menu is open does not close the menu.
            input(ReportWithClutch(65535, btn28: true), 34);
            clock.T += 120;
            input(ReportWithClutch(65535, btn28: false), 34);
            Assert.True(t.IsOpen);

            input(ReportWithClutch(0), 34);
            input(ReportWithClutch(65535), 34);
            clock.T += TuningMenuTracker.DefaultClutchReleaseSettleMs;
            Assert.True(t.IsOpen);
        }

        [Fact]
        public void ClutchAxis_WorksInSeparateReportId_AndWatchRestartBumpsTransitionCount()
        {
            var clutchAxis = new AxisPlace { ReportId = 2, ByteIndex = 1, LogicalMin = 0, LogicalMax = 65535 };
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now, clutchAxis: clutchAxis);
            var input = t.BeginInputWatch();

            byte[] ClutchReport(ushort y) => new byte[] { 2, (byte)(y & 0xFF), (byte)(y >> 8) };

            input(ClutchReport(65535), 3);
            Assert.False(t.IsOpen);
            input(ClutchReport(0), 3);
            Assert.True(t.IsOpen);

            // Watch restart during an active clutch hold clears it and bumps TransitionCount.
            int beforeRestart = t.TransitionCount;
            t.BeginInputWatch();
            Assert.False(t.IsOpen);
            Assert.Equal(beforeRestart + 1, t.TransitionCount);
        }

        [Fact]
        public void Follower_WiresClutchAxis_AndClearsItOnReseat()
        {
            var clock = new Clock();
            Action<byte[], int>? input = null;
            var clutchAxis = (AxisPlace?)new AxisPlace { ReportId = 1, ByteIndex = 23, LogicalMin = 0, LogicalMax = 65535 };
            int locateClutchCalls = 0;

            var follower = new TuningMenuFollower(
                _ => DisplayButtonTrackerTests.Place,
                (_, cb) => { input = cb; return new FakeWatch(); },
                (_, __) => new FakeTap(),
                clock.Now,
                locateClutchAxis: _ => { locateClutchCalls++; return clutchAxis; });

            Assert.True(follower.Follow(true, TransportA, "PHUB/PBMR#1"));
            Assert.Equal(1, locateClutchCalls);

            byte[] ClutchReport(ushort y)
            {
                var buf = DisplayButtonTrackerTests.Report(false);
                buf[23] = (byte)(y & 0xFF);
                buf[24] = (byte)(y >> 8);
                return buf;
            }

            input!(ClutchReport(65535), 34);
            input!(ClutchReport(0), 34);
            Assert.True(follower.IsOpen);
            input!(ClutchReport(65535), 34);
            clock.T += TuningMenuTracker.DefaultClutchReleaseSettleMs;
            Assert.False(follower.IsOpen);

            // Reseating to a wheel without a clutch axis re-locates and drops clutch tracking.
            clutchAxis = null;
            Assert.True(follower.Follow(true, TransportA, "PHUB/PBMR#2"));
            Assert.Equal(2, locateClutchCalls);
            input!(ClutchReport(65535), 34);
            input!(ClutchReport(0), 34);
            Assert.False(follower.IsOpen);
        }

        [Fact]
        public void ClutchAxis_HoldCapsAtMaxClutchHoldMs_ToProtectReversedAxes()
        {
            var clutchAxis = new AxisPlace { ReportId = 1, ByteIndex = 23, LogicalMin = 0, LogicalMax = 65535 };
            var clock = new Clock();
            var t = new TuningMenuTracker(DisplayButtonTrackerTests.Place, clock.Now, clutchAxis: clutchAxis);
            var input = t.BeginInputWatch();

            byte[] ClutchReport(ushort y)
            {
                var buf = DisplayButtonTrackerTests.Report(false);
                buf[23] = (byte)(y & 0xFF);
                buf[24] = (byte)(y >> 8);
                return buf;
            }

            // Simulate a reversed-polarity base: pulled (65535) then released back to rest (0).
            input(ClutchReport(65535), 34);
            input(ClutchReport(0), 34);
            Assert.True(t.IsOpen);

            clock.T += TuningMenuTracker.DefaultMaxClutchHoldMs - 1;
            Assert.True(t.IsOpen);

            // Reaching MaxClutchHoldMs un-pauses refreshes automatically.
            clock.T += 1;
            Assert.False(t.IsOpen);

            // A later return to 65535 after timeout does not trigger a spurious settle hold or transition.
            int transitionsAfterTimeout = t.TransitionCount;
            input(ClutchReport(65535), 34);
            Assert.False(t.IsOpen);
            Assert.Equal(transitionsAfterTimeout, t.TransitionCount);
        }

        [Fact]
        public void LocateAxis16_FindsUnsignedClutchAxisY_AndRejectsSignedAxes()
        {
            // Captured raw col01 HID report descriptor from ClubSport DD+ (PID 0x0020).
            const string hex =
                "05010904A10185010939150025073500463B016514550075049501810205091901296C2501450165007501956C810295108103" +
                "0501093026FFFF46FFFF75109501810209328102093581020931810209331780FFFFFF257F3780FFFFFF457F7508810209348102" +
                "0936150025FF350045FF810209371780FFFFFF257F3780FFFFFF457F81020600FF090195058102090295079102C100";
            var raw = new byte[hex.Length / 2];
            for (int i = 0; i < raw.Length; i++)
                raw[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);

            var axis = HidButtonLocator.LocateAxis16(
                raw, TuningMenuTracker.GenericDesktopUsagePage, TuningMenuTracker.ClutchAxisUsageY);

            Assert.True(axis.HasValue);
            Assert.Equal((byte)1, axis.Value.ReportId);
            Assert.Equal(23, axis.Value.ByteIndex);
            Assert.Equal(0, axis.Value.LogicalMin);
            Assert.Equal(65535, axis.Value.LogicalMax);

            // Missing axis returns null.
            Assert.Null(HidButtonLocator.LocateAxis16(raw, 0x0001, 0x0039));

            // Signed 16-bit Y axis (-32768..32767) is rejected.
            byte[] signedY =
            {
                0x05, 0x01,       // Usage Page (Generic Desktop)
                0x09, 0x04,       // Usage (Joystick)
                0xA1, 0x01,       // Collection (Application)
                0x09, 0x31,       //   Usage (Y)
                0x16, 0x00, 0x80, //   Logical Minimum (-32768)
                0x26, 0xFF, 0x7F, //   Logical Maximum (32767)
                0x75, 0x10,       //   Report Size (16)
                0x95, 0x01,       //   Report Count (1)
                0x81, 0x02,       //   Input (Data,Var,Abs)
                0xC0,             // End Collection
            };
            Assert.Null(HidButtonLocator.LocateAxis16(
                signedY, TuningMenuTracker.GenericDesktopUsagePage, TuningMenuTracker.ClutchAxisUsageY));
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
