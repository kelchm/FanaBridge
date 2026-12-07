using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FanaBridge.Core.Leds;
using FanaBridge.Tests.TestDoubles;
using FanaBridge.Core.Transport;
using Xunit;

namespace FanaBridge.Tests.Core.Leds
{
    public class LedEncoderTests
    {
        // ── Test stub ──────────────────────────────────────────────────

        private class StubTransport : IDeviceTransport
        {
            public bool IsConnected { get; set; } = true;
            public List<byte[]> Col03Reports { get; } = new List<byte[]>();
            public int Col03MaxInputReportLength => 64;

            // The next N col03 writes are recorded but report failure.
            public int FailNext { get; set; }

            public List<byte[]> Col01Reports { get; } = new List<byte[]>();

            public bool SendCol01(byte[] data)
            {
                Col01Reports.Add((byte[])data.Clone());
                return true;
            }

            public bool SendCol03(byte[] data)
            {
                Col03Reports.Add((byte[])data.Clone());
                if (FailNext == 0) return true;
                FailNext--;
                return false;
            }

            public IReportStream IdentityReports => FakeReportStream.Empty;
            public IReportStream ItmReports => FakeReportStream.Empty;
            public IReportStream SrmReports => FakeReportStream.Empty;
            public IReportStream TuningReports => FakeReportStream.Empty;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col01MaxInputReportLength => 34;
            public IDisposable BeginBatch() => new NoOpDisposable();

            private class NoOpDisposable : IDisposable
            {
                public void Dispose() { }
            }
        }

        private static byte[] LastReport(StubTransport t, byte subcmd)
            => t.Col03Reports.Last(r => r[2] == subcmd);

        // ── Intensity payload / save-byte layout ───────────────────────

        [Fact]
        public void IntensityPayload_LastByte_ReachesWire_NotClobberedBySaveByte()
        {
            var t = new StubTransport();
            var encoder = new LedEncoder(t);

            // Payload with a distinctive value in the LAST slot: it must land at
            // report offset 3 + (SIZE-1) = 17, with the save flag after it at 18.
            var intensities = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            intensities[intensities.Length - 1] = 5;

            Assert.True(encoder.SetButtonLedState(null, intensities));

            var report = LastReport(t, 0x03);
            Assert.Equal(5, report[3 + LedEncoder.INTENSITY_PAYLOAD_SIZE - 1]);   // offset 17
            Assert.Equal(0, report[3 + LedEncoder.INTENSITY_PAYLOAD_SIZE]);       // save flag at 18 stays 0
        }

        [Fact]
        public void IntensityPayload_LastSlotChange_IsResent_AndVisibleOnWire()
        {
            var t = new StubTransport();
            var encoder = new LedEncoder(t);

            var intensities = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            encoder.SetButtonLedState(null, intensities);
            t.Col03Reports.Clear();

            // Change only the last slot — the resend must carry the change
            // (historically the save byte overwrote this slot, so the change
            // was sent as identical bytes and then latched as delivered).
            intensities[intensities.Length - 1] = 7;
            Assert.True(encoder.SetButtonLedState(null, intensities));

            var report = LastReport(t, 0x03);
            Assert.Equal(7, report[3 + LedEncoder.INTENSITY_PAYLOAD_SIZE - 1]);
        }

        [Fact]
        public void SetButtonLedState_WrongPayloadLength_Rejected()
        {
            var t = new StubTransport();
            var encoder = new LedEncoder(t);

            Assert.False(encoder.SetButtonLedState(null, new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE + 1]));
            Assert.False(encoder.SetButtonLedState(null, new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE - 1]));
            Assert.Empty(t.Col03Reports);
        }

        // ── Save flags: nothing becomes the wheel's power-on state ─────

        [Fact]
        public void ButtonReports_NeverSetTheSaveFlags()
        {
            // Byte 27 (colors) and byte 18 (brightness) make the wheel keep the
            // report as its power-on state. Every combination of changes must
            // leave both at 0: color and brightness together, color only, and
            // brightness only.
            var t = new StubTransport();
            var encoder = new LedEncoder(t);
            var intensities = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            intensities[0] = 7;

            encoder.SetButtonLedState(new ushort[] { 0xF800 }, intensities);
            encoder.SetButtonLedState(new ushort[] { 0x0000 }, intensities);
            intensities[12] = 3;
            encoder.SetButtonLedState(new ushort[] { 0x0000 }, intensities);

            Assert.Equal(2, t.Col03Reports.Count(r => r[2] == 0x02));
            Assert.Equal(2, t.Col03Reports.Count(r => r[2] == 0x03));
            Assert.All(t.Col03Reports.Where(r => r[2] == 0x02), r => Assert.Equal(0, r[27]));
            Assert.All(t.Col03Reports.Where(r => r[2] == 0x03), r => Assert.Equal(0, r[18]));
        }

        [Fact]
        public void ColorOnlyChange_SendsOnlyTheColorReport()
        {
            // Each report applies on its own, so an unchanged brightness is not
            // resent alongside a color change.
            var t = new StubTransport();
            var encoder = new LedEncoder(t);
            var intensities = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            encoder.SetButtonLedState(new ushort[] { 0xF800 }, intensities);
            t.Col03Reports.Clear();

            Assert.True(encoder.SetButtonLedState(new ushort[] { 0x07E0 }, intensities));

            Assert.Single(t.Col03Reports);
            Assert.Equal(0x02, t.Col03Reports[0][2]);
        }

        [Fact]
        public void SaveButtonLedState_SetsBothSaveFlags_EvenWhenNothingChanged()
        {
            var t = new StubTransport();
            var encoder = new LedEncoder(t);
            var colors = new ushort[] { 0xF800 };
            var intensities = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            encoder.SetButtonLedState(colors, intensities);
            t.Col03Reports.Clear();

            Assert.True(encoder.SaveButtonLedState(colors, intensities));

            Assert.Equal(2, t.Col03Reports.Count);
            Assert.Equal(1, LastReport(t, 0x02)[27]);
            Assert.Equal(1, LastReport(t, 0x03)[18]);

            // What was saved is what the wheel shows, so the same frame is unchanged.
            t.Col03Reports.Clear();
            Assert.True(encoder.SetButtonLedState(colors, intensities));
            Assert.Empty(t.Col03Reports);
        }

        [Fact]
        public void SaveButtonLedState_WithoutColors_SavesBrightnessOnly()
        {
            var t = new StubTransport();
            var encoder = new LedEncoder(t);

            Assert.True(encoder.SaveButtonLedState(null, new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE]));

            Assert.Equal(0x03, Assert.Single(t.Col03Reports)[2]);
        }

        // ── Holding colors until brightness has landed ─────────────────

        // A clock that moves only when told, or by each wait (by Oversleep
        // times the wait, so a short sleep can be simulated).
        private sealed class FakeClock
        {
            public long Now;
            public double Oversleep = 1;
            public readonly List<TimeSpan> Waits = new List<TimeSpan>();
            public void Advance(double ms) => Now += Ticks(ms);
            public LedEncoder Encoder(StubTransport t) => new LedEncoder(t)
            {
                Now = () => Now,
                Delay = wait => { Waits.Add(wait); Advance(wait.TotalMilliseconds * Oversleep); },
            };
        }

        private static long Ticks(double ms) => (long)Math.Ceiling(ms / 1000 * System.Diagnostics.Stopwatch.Frequency);

        private static byte[] Levels(byte level = 0)
        {
            var levels = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            for (int i = 0; i < levels.Length; i++) levels[i] = level;
            return levels;
        }

        [Fact]
        public void Colors_WaitOutTheRestOfTheHold_AfterABrightnessReport()
        {
            var t = new StubTransport();
            var clock = new FakeClock();
            var encoder = clock.Encoder(t);

            // The first frame sends colors, then brightness; nothing to wait for yet.
            Assert.True(encoder.SetButtonLedState(new ushort[] { 0xF800 }, Levels()));
            Assert.Empty(clock.Waits);

            // New colors 6 ms later would discard that brightness at the base.
            clock.Advance(6);
            Assert.True(encoder.SetButtonLedState(new ushort[] { 0x07E0 }, Levels()));
            Assert.Equal(10, Assert.Single(clock.Waits).TotalMilliseconds, 3);
        }

        [Fact]
        public void Colors_AreSent_OnlyAfterTheWait()
        {
            var t = new StubTransport();
            var clock = new FakeClock();
            var encoder = clock.Encoder(t);
            encoder.SetButtonLedState(new ushort[] { 0xF800 }, Levels());
            int sentBeforeWait = -1;
            encoder.Delay = wait => { sentBeforeWait = t.Col03Reports.Count; clock.Advance(wait.TotalMilliseconds); };

            clock.Advance(6);
            Assert.True(encoder.SetButtonLedState(new ushort[] { 0x07E0 }, Levels()));

            Assert.Equal(2, sentBeforeWait);                 // only the first frame's pair
            Assert.Equal(3, t.Col03Reports.Count);
        }

        [Fact]
        public void Colors_DontWait_OnceTheHoldHasPassed_OrWhenOnlyBrightnessChanges()
        {
            var t = new StubTransport();
            var clock = new FakeClock();
            var encoder = clock.Encoder(t);
            var levels = Levels();
            encoder.SetButtonLedState(new ushort[] { 0xF800 }, levels);

            // Brightness alone can follow brightness at once.
            levels[12] = 7;
            Assert.True(encoder.SetButtonLedState(new ushort[] { 0xF800 }, levels));

            clock.Advance(LedEncoder.ColorsAfterBrightnessDelay.TotalMilliseconds);
            Assert.True(encoder.SetButtonLedState(new ushort[] { 0x07E0 }, levels));

            Assert.Empty(clock.Waits);
            Assert.Equal(new byte[] { 0x02, 0x03, 0x03, 0x02 }, t.Col03Reports.Select(r => r[2]));
        }

        [Fact]
        public void Colors_WaitLonger_AfterASave()
        {
            var t = new StubTransport();
            var clock = new FakeClock();
            var encoder = clock.Encoder(t);

            Assert.True(encoder.SaveButtonLedState(new ushort[] { 0xF800 }, Levels()));
            clock.Advance(20);
            Assert.True(encoder.SetButtonLedState(new ushort[] { 0x07E0 }, Levels()));

            Assert.Equal(10, Assert.Single(clock.Waits).TotalMilliseconds, 3);
        }

        [Fact]
        public void Brightness_AlsoWaits_AfterASave_AndColorsThenWaitForIt()
        {
            var t = new StubTransport();
            var clock = new FakeClock();
            var encoder = clock.Encoder(t);
            Assert.True(encoder.SaveButtonLedState(new ushort[] { 0xF800 }, Levels(7)));

            // A brightness-only frame right after the save waits it out...
            clock.Advance(1);
            Assert.True(encoder.SetButtonLedState(new ushort[] { 0xF800 }, Levels(3)));
            Assert.Equal(29, Assert.Single(clock.Waits).TotalMilliseconds, 3);

            // ...and its own hold then applies to the next colors in full.
            Assert.True(encoder.SetButtonLedState(new ushort[] { 0x07E0 }, Levels(3)));
            Assert.Equal(16, clock.Waits[1].TotalMilliseconds, 3);
        }

        [Fact]
        public void A_ShortSleep_WaitsAgain_UntilTheHoldHasPassed()
        {
            var t = new StubTransport();
            var clock = new FakeClock { Oversleep = 0 };
            var encoder = clock.Encoder(t);
            encoder.SetButtonLedState(new ushort[] { 0xF800 }, Levels());

            // The first two sleeps return at once; the third lands.
            int sleeps = 0;
            encoder.Delay = wait =>
            {
                clock.Waits.Add(wait);
                if (++sleeps == 3) clock.Advance(wait.TotalMilliseconds);
            };
            clock.Advance(15.5);
            Assert.True(encoder.SetButtonLedState(new ushort[] { 0x07E0 }, Levels()));

            // Under a millisecond left still sleeps a whole one.
            Assert.Equal(3, clock.Waits.Count);
            Assert.All(clock.Waits, w => Assert.Equal(1, w.TotalMilliseconds, 3));
        }

        [Fact]
        public void Save_WaitsForTheFramesBrightness_BeforeItsColors()
        {
            var t = new StubTransport();
            var clock = new FakeClock();
            var encoder = clock.Encoder(t);
            encoder.SetButtonLedState(new ushort[] { 0x0000 }, Levels());

            // The save follows a frame within a millisecond, as on first connect.
            clock.Advance(1);
            Assert.True(encoder.SaveButtonLedState(new ushort[] { 0xF800 }, Levels()));

            Assert.Equal(15, Assert.Single(clock.Waits).TotalMilliseconds, 3);
        }

        // ── Dirty tracking / ForceDirty ────────────────────────────────

        [Fact]
        public void SetRevLedColors_Unchanged_SkipsWire()
        {
            var t = new StubTransport();
            var encoder = new LedEncoder(t);
            var colors = new ushort[] { 0x1234, 0x5678 };

            encoder.SetRevLedColors(colors);
            t.Col03Reports.Clear();

            Assert.True(encoder.SetRevLedColors(colors));
            Assert.Empty(t.Col03Reports);
        }

        [Fact]
        public void ForceDirty_UnchangedColors_AreResent()
        {
            var t = new StubTransport();
            var encoder = new LedEncoder(t);
            var colors = new ushort[] { 0x1234, 0x5678 };

            encoder.SetRevLedColors(colors);
            t.Col03Reports.Clear();

            encoder.ForceDirty();
            Assert.True(encoder.SetRevLedColors(colors));
            Assert.Single(t.Col03Reports);
        }

        [Fact]
        public void ForceDirty_UnchangedButtonState_IsResent()
        {
            var t = new StubTransport();
            var encoder = new LedEncoder(t);
            var colors = new ushort[] { 0x0F0F };
            var intensities = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            intensities[0] = 7;

            encoder.SetButtonLedState(colors, intensities);
            t.Col03Reports.Clear();

            encoder.ForceDirty();
            Assert.True(encoder.SetButtonLedState(colors, intensities));
            Assert.Contains(t.Col03Reports, r => r[2] == 0x02);   // colors resent
            Assert.Contains(t.Col03Reports, r => r[2] == 0x03);   // intensities resent
        }

        [Fact]
        public void ForceDirty_BetweenSends_IsNotLost()
        {
            // ForceDirty sets a flag consumed on the sender's own thread, so state
            // is never mutated concurrently with a send. Two ForceDirty calls with
            // no send in between still yield exactly one forced resend.
            var t = new StubTransport();
            var encoder = new LedEncoder(t);
            var colors = new ushort[] { 0x1234 };

            encoder.SetRevLedColors(colors);
            encoder.ForceDirty();
            encoder.ForceDirty();
            t.Col03Reports.Clear();

            encoder.SetRevLedColors(colors);
            Assert.Single(t.Col03Reports);      // forced resend

            t.Col03Reports.Clear();
            encoder.SetRevLedColors(colors);
            Assert.Empty(t.Col03Reports);       // flag consumed — back to dirty tracking
        }

        // ── Failed button writes ───────────────────────────────────────

        [Fact]
        public void SetButtonLedState_AfterAPartialWrite_ReturningToThePreviousStateResends()
        {
            // The color report fails but the intensity report lands, so the
            // wheel shows B's intensity. Going back to A must rewrite both rather
            // than look unchanged against the last state that fully succeeded.
            var t = new StubTransport();
            var encoder = new LedEncoder(t);
            var colorsA = new ushort[] { 0xF800 };
            var colorsB = new ushort[] { 0x07E0 };
            var intensitiesA = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            var intensitiesB = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            intensitiesA[0] = 2;
            intensitiesB[0] = 5;

            Assert.True(encoder.SetButtonLedState(colorsA, intensitiesA));
            t.FailNext = 1;
            Assert.False(encoder.SetButtonLedState(colorsB, intensitiesB));
            Assert.Equal(5, LastReport(t, 0x03)[3]);   // B's intensity reached the wheel

            t.Col03Reports.Clear();
            Assert.True(encoder.SetButtonLedState(colorsA, intensitiesA));

            Assert.Equal(2, LastReport(t, 0x03)[3]);
            Assert.Contains(t.Col03Reports, r => r[2] == 0x02);
        }

        // ── Concurrent callers (#80) ───────────────────────────────────

        [Fact]
        public async Task ConcurrentClear_CannotRewriteReportWhileRefreshIsBeingSent()
        {
            // The refresh's write blocks inside the transport; a clear arrives
            // meanwhile, as the driver's Clear() does when its wait on the
            // refresh task times out. The clear must wait for the refresh rather
            // than refill the shared report buffer under it.
            var t = new GatedTransport { GateOnWrite = 1 };
            var encoder = new LedEncoder(t);
            var lit = Enumerable.Repeat((ushort)0xF800, 9).ToArray();

            var refresh = Task.Run(() => encoder.SetRevLedColors(lit));
            Assert.True(t.Entered.Wait(TimeSpan.FromSeconds(5)), "refresh never reached the transport");

            // Unguarded, the clear finishes here having rewritten the buffer;
            // guarded, it's blocked on the encoder lock.
            bool cleared = false;
            var clear = ContendedCall.StartAndWaitUntilBlockedOrDone(
                () => cleared = encoder.SetRevLedColors(new ushort[9]), TimeSpan.FromSeconds(5));
            bool clearRanDuringRefresh = !clear.IsAlive;

            t.Release();
            Assert.True(await refresh);
            Assert.True(clear.Join(TimeSpan.FromSeconds(5)), "clear never finished");
            Assert.True(cleared);

            Assert.False(clearRanDuringRefresh, "clear ran while the refresh held the report buffer");

            // The refresh's report reached the wire intact...
            var sent = t.GatedWrite;
            Assert.Equal(0x00, sent[2]);
            for (int i = 0; i < lit.Length; i++)
            {
                Assert.Equal(0xF8, sent[3 + i * 2]);
                Assert.Equal(0x00, sent[4 + i * 2]);
            }

            // ...and the clear still followed it.
            var last = t.Writes.Last();
            Assert.Equal(0x00, last[2]);
            Assert.All(last.Skip(3), b => Assert.Equal(0, b));
        }
    }
}
