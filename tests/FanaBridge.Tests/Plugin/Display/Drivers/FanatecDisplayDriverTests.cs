using System;
using System.Collections.Generic;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Display;
using FanaBridge.Display.Drivers;
using FanaBridge.Tests.TestDoubles;
using FanaBridge.Core.Transport;
using GameReaderCommon;
using Xunit;

namespace FanaBridge.Tests.Plugin.Display.Drivers
{
    public class FanatecDisplayDriverTests
    {
        // ── Test stub ────────────────────────────────────────────────────

        /// <summary>
        /// Records every col01 report the driver emits through DisplayEncoder.
        /// Only SendCol01 is exercised by the display path.
        /// </summary>
        private class RecordingTransport : IDeviceTransport
        {
            public bool IsConnected { get; set; } = true;
            public int Col03MaxInputReportLength { get; set; } = 64;

            public List<byte[]> SentCol01Reports { get; } = new List<byte[]>();

            // Simulate a transport-level send failure (SendCol01 returns false).
            public bool SendReturns { get; set; } = true;

            public bool SendCol01(byte[] data)
            {
                var copy = new byte[data.Length];
                Array.Copy(data, copy, data.Length);
                SentCol01Reports.Add(copy);
                return SendReturns;
            }

            public bool SendCol03(byte[] data) => true;
            public IReportStream IdentityReports => FakeReportStream.Empty;
            public IReportStream ItmReports => FakeReportStream.Empty;
            public IReportStream SrmReports => FakeReportStream.Empty;
            public IReportStream TuningReports => FakeReportStream.Empty;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col01MaxInputReportLength => 34;
            public IDisposable BeginBatch() => new NoOpDisposable();

            private sealed class NoOpDisposable : IDisposable
            {
                public void Dispose() { }
            }

            /// <summary>The 3 segment bytes (positions 5-7) of the most recent report.</summary>
            public (byte, byte, byte) LastSegments
            {
                get
                {
                    var r = SentCol01Reports[SentCol01Reports.Count - 1];
                    return (r[5], r[6], r[7]);
                }
            }
        }

        // ── Helpers ──────────────────────────────────────────────────────

        private static FanatecDisplayDriver MakeDriver(RecordingTransport transport, string mode)
        {
            var encoder = new DisplayEncoder(transport);
            var settings = new DisplaySettings { DisplayMode = mode };
            return new FanatecDisplayDriver(encoder, settings);
        }

        // StatusDataBase is abstract with internal setters, so it can't be
        // constructed or populated directly from the test assembly. Its only
        // concrete subclass is the generic StatusData<T>; we close it over
        // object, create an instance, and drive the internal setters via
        // reflection.
        private static readonly Type StatusDataType =
            typeof(GameData).Assembly
                .GetType("GameReaderCommon.StatusData`1")
                .MakeGenericType(typeof(object));

        private static void Set(object statusData, string property, object value)
        {
            statusData.GetType().GetProperty(property).GetSetMethod(true)
                .Invoke(statusData, new[] { value });
        }

        private static GameData MakeData(
            string gear = "1",
            double speedLocal = 0,
            double speedKmh = 0,
            double rpms = 0,
            double redLineReached = 0)
        {
            var status = System.Runtime.Serialization.FormatterServices
                .GetUninitializedObject(StatusDataType);
            Set(status, "Gear", gear);
            Set(status, "SpeedLocal", speedLocal);
            Set(status, "SpeedKmh", speedKmh);
            Set(status, "Rpms", rpms);
            Set(status, "CarSettings_RPMRedLineReached", redLineReached);

            // The driver only renders while a game is feeding telemetry, so test
            // frames are game-running (GameRunning has an internal setter).
            var d = new GameData { NewData = (StatusDataBase)status };
            typeof(GameData).GetProperty("GameRunning").GetSetMethod(true)
                .Invoke(d, new object[] { true });
            return d;
        }

        /// <summary>A frame after game exit: GameRunning false, but NewData still
        /// holding the last values — SimHub keeps them around after a game ends.</summary>
        private static GameData NotRunningData(string gear = "3")
        {
            var d = MakeData(gear: gear);
            typeof(GameData).GetProperty("GameRunning").GetSetMethod(true)
                .Invoke(d, new object[] { false });
            return d;
        }

        /// <summary>A game that is running but has not supplied a sample.</summary>
        private static GameData RunningWithoutSample()
        {
            var d = new GameData();
            typeof(GameData).GetProperty("GameRunning").GetSetMethod(true)
                .Invoke(d, new object[] { true });
            return d;
        }

        // ── DisplayMode / construction ───────────────────────────────────

        [Fact]
        public void DisplayMode_DefaultsToGear_WhenSettingsNull()
        {
            var driver = new FanatecDisplayDriver(new DisplayEncoder(new RecordingTransport()), null);
            Assert.Equal("Gear", driver.DisplayMode);
        }

        [Fact]
        public void DisplayMode_ReflectsSettings()
        {
            var driver = MakeDriver(new RecordingTransport(), "Speed");
            Assert.Equal("Speed", driver.DisplayMode);
        }

        [Fact]
        public void UpdateSettings_NullResetsToDefault()
        {
            var driver = MakeDriver(new RecordingTransport(), "Speed");
            driver.UpdateSettings(null);
            Assert.Equal("Gear", driver.DisplayMode);
        }

        // ── Update guards ────────────────────────────────────────────────

        [Fact]
        public void Update_NullNewData_DoesNothing()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Speed");

            driver.Update(new GameData()); // NewData is null by default

            Assert.Empty(transport.SentCol01Reports);
        }

        [Fact]
        public void Update_ModeNone_NeverWrites()
        {
            // "None" must not fall through to the unknown-mode → Gear default, and
            // must not arm the exit blank either — the display belongs to the
            // firmware or another application.
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, DisplaySettings.ModeNone);

            driver.Update(MakeData(gear: "4"));   // live telemetry
            driver.Update(NotRunningData());      // game exit

            Assert.Empty(transport.SentCol01Reports);
        }

        [Fact]
        public void EncoderHasWritten_LatchesOnFirstAcceptedWrite()
        {
            // Shutdown cleanup uses HasWritten to skip its exit blank when
            // FanaBridge never touched the display (mode "None").
            var transport = new RecordingTransport();
            var encoder = new DisplayEncoder(transport);
            Assert.False(encoder.HasWritten);

            transport.SendReturns = false;
            encoder.DisplayGear(3);
            Assert.False(encoder.HasWritten);     // declined sends don't count

            transport.SendReturns = true;
            encoder.DisplayGear(3);
            Assert.True(encoder.HasWritten);

            encoder.Release();                    // handoff into mode "None"
            Assert.False(encoder.HasWritten);

            encoder.DisplayGear(4);
            Assert.True(encoder.HasWritten);      // a later write re-latches
        }

        [Fact]
        public void Update_UnknownMode_FallsBackToGear()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "TotallyBogusMode");

            driver.Update(MakeData(gear: "4"));

            // Gear 4 rendered as blank / digit-4 / blank
            Assert.Equal((SevenSegment.Blank, SevenSegment.Digit4, SevenSegment.Blank), transport.LastSegments);
            Assert.Equal("4", driver.CurrentGear);
        }

        // ── Gear mode ────────────────────────────────────────────────────

        [Theory]
        [InlineData("R", -1, SevenSegment.R)]
        [InlineData("N", 0, SevenSegment.N)]
        [InlineData("3", 3, SevenSegment.Digit3)]
        [InlineData("reverse", -1, SevenSegment.R)]
        [InlineData("", 0, SevenSegment.N)]      // empty -> neutral
        [InlineData("garbage", 0, SevenSegment.N)] // unparseable -> neutral
        public void Gear_RendersExpectedSegment(string gearStr, int _, byte expectedMiddle)
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(MakeData(gear: gearStr));

            Assert.Equal((SevenSegment.Blank, expectedMiddle, SevenSegment.Blank), transport.LastSegments);
        }

        [Fact]
        public void Gear_SetsCurrentTextAndGear()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(MakeData(gear: "R"));

            Assert.Equal("R", driver.CurrentGear);
            Assert.Equal("R", driver.CurrentText);
        }

        [Fact]
        public void Gear_RateLimits_UnchangedValue()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(MakeData(gear: "2"));
            driver.Update(MakeData(gear: "2"));
            driver.Update(MakeData(gear: "2"));

            Assert.Single(transport.SentCol01Reports);
        }

        [Fact]
        public void Gear_WritesAgain_WhenValueChanges()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(MakeData(gear: "2"));
            driver.Update(MakeData(gear: "3"));

            Assert.Equal(2, transport.SentCol01Reports.Count);
        }

        // ── Speed mode (the SpeedLocal fix, issue #27) ───────────────────

        [Fact]
        public void Speed_UsesSpeedLocal_NotSpeedKmh()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Speed");

            // 88 mph would read as 141 km/h; the display must follow SpeedLocal.
            driver.Update(MakeData(speedLocal: 88, speedKmh: 141));

            Assert.Equal("88", driver.CurrentText);
            Assert.Equal(
                (SevenSegment.Digit0, SevenSegment.Digit8, SevenSegment.Digit8),
                transport.LastSegments);
        }

        [Fact]
        public void Speed_RoundsToNearestInt()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Speed");

            driver.Update(MakeData(speedLocal: 99.6));

            Assert.Equal("100", driver.CurrentText);
        }

        [Theory]
        [InlineData(-5, "0")]
        [InlineData(1234, "999")]
        public void Speed_ClampsToRange(double speedLocal, string expected)
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Speed");

            driver.Update(MakeData(speedLocal: speedLocal));

            Assert.Equal(expected, driver.CurrentText);
        }

        [Fact]
        public void Speed_RateLimits_UnchangedValue()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Speed");

            driver.Update(MakeData(speedLocal: 120));
            driver.Update(MakeData(speedLocal: 120.2)); // rounds to same int

            Assert.Single(transport.SentCol01Reports);
        }

        // ── GearAndSpeed mode ────────────────────────────────────────────
        // NOTE: the gear/speed switch is gated on DateTime.UtcNow (a 2s overlay
        // after each gear change) which isn't injectable, so only the gear-
        // overlay branch is deterministically reachable. A fresh driver always
        // starts inside the overlay window on the first gear it sees.

        [Fact]
        public void GearAndSpeed_ShowsGearOverlay_OnFirstFrame()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "GearAndSpeed");

            driver.Update(MakeData(gear: "5", speedLocal: 200));

            Assert.Equal("5", driver.CurrentText);
            Assert.Equal((SevenSegment.Blank, SevenSegment.Digit5, SevenSegment.Blank), transport.LastSegments);
        }

        // ── GearUpshiftBrackets mode ─────────────────────────────────────

        [Fact]
        public void UpshiftBrackets_NoBrackets_BelowRedline()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "GearUpshiftBrackets");

            driver.Update(MakeData(gear: "3", rpms: 6000, redLineReached: 0));

            Assert.Equal((SevenSegment.Blank, SevenSegment.Digit3, SevenSegment.Blank), transport.LastSegments);
            Assert.Equal("3", driver.CurrentText);
        }

        [Fact]
        public void UpshiftBrackets_ShowsBrackets_AtRedline()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "GearUpshiftBrackets");

            driver.Update(MakeData(gear: "3", rpms: 8000, redLineReached: 1));

            Assert.Equal((SevenSegment.BracketLeft, SevenSegment.Digit3, SevenSegment.BracketRight), transport.LastSegments);
            Assert.Equal("[3]", driver.CurrentText);
        }

        [Fact]
        public void UpshiftBrackets_NoBrackets_WhenRpmsZero()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "GearUpshiftBrackets");

            // redline flag set but no rpms -> brackets require both
            driver.Update(MakeData(gear: "3", rpms: 0, redLineReached: 1));

            Assert.Equal("3", driver.CurrentText);
        }

        [Fact]
        public void UpshiftBrackets_RewritesWhenBracketStateChanges()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "GearUpshiftBrackets");

            driver.Update(MakeData(gear: "3", rpms: 8000, redLineReached: 0)); // no brackets
            driver.Update(MakeData(gear: "3", rpms: 8000, redLineReached: 1)); // brackets on

            Assert.Equal(2, transport.SentCol01Reports.Count);
        }

        [Fact]
        public void UpshiftBrackets_RateLimits_UnchangedState()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "GearUpshiftBrackets");

            driver.Update(MakeData(gear: "3", rpms: 8000, redLineReached: 1));
            driver.Update(MakeData(gear: "3", rpms: 8100, redLineReached: 1));

            Assert.Single(transport.SentCol01Reports);
        }

        // ── Game gating (issue #54) ──────────────────────────────────────

        [Fact]
        public void Idle_BeforeAnyGame_WritesNothing()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(NotRunningData());
            driver.Update(NotRunningData());

            // Nothing of FanaBridge's is showing, so there is nothing to blank.
            Assert.Empty(transport.SentCol01Reports);
        }

        [Fact]
        public void GameExit_BlanksDisplayOnce()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(MakeData(gear: "3"));
            transport.SentCol01Reports.Clear();

            // Game exits; SimHub still reports the stale gear in NewData.
            driver.Update(NotRunningData(gear: "3"));
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(
                (SevenSegment.Blank, SevenSegment.Blank, SevenSegment.Blank),
                transport.LastSegments);

            transport.SentCol01Reports.Clear();
            driver.Update(NotRunningData(gear: "3"));   // no repeated writes while idle
            Assert.Empty(transport.SentCol01Reports);
        }

        [Fact]
        public void GameExit_BlankRetriedUntilAccepted()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(MakeData(gear: "3"));

            transport.SendReturns = false;              // blanking write declined
            driver.Update(NotRunningData());
            transport.SentCol01Reports.Clear();

            transport.SendReturns = true;
            driver.Update(NotRunningData());            // retried and accepted
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(
                (SevenSegment.Blank, SevenSegment.Blank, SevenSegment.Blank),
                transport.LastSegments);

            transport.SentCol01Reports.Clear();
            driver.Update(NotRunningData());            // silent after success
            Assert.Empty(transport.SentCol01Reports);
        }

        [Fact]
        public void GameRestart_AfterExit_ShowsSameGearAgain()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(MakeData(gear: "3"));
            driver.Update(NotRunningData());            // exit — blanked
            transport.SentCol01Reports.Clear();

            driver.Update(MakeData(gear: "3"));         // same gear as before the exit

            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(
                (SevenSegment.Blank, SevenSegment.Digit3, SevenSegment.Blank),
                transport.LastSegments);
        }

        // ── Failed-send retry (rate limiter must not latch on failure) ───

        [Fact]
        public void FailedGearWrite_RetriedNextFrame()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            transport.SendReturns = false;
            driver.Update(MakeData(gear: "3"));         // write fails — must not latch
            transport.SentCol01Reports.Clear();

            transport.SendReturns = true;
            driver.Update(MakeData(gear: "3"));         // unchanged gear is retried

            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(
                (SevenSegment.Blank, SevenSegment.Digit3, SevenSegment.Blank),
                transport.LastSegments);
        }

        // ── Clear ────────────────────────────────────────────────────────

        [Fact]
        public void Clear_BlanksDisplayAndResetsState()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(MakeData(gear: "4"));
            driver.Clear();

            Assert.Equal((SevenSegment.Blank, SevenSegment.Blank, SevenSegment.Blank), transport.LastSegments);
            Assert.Equal("", driver.CurrentText);
            Assert.Equal("", driver.CurrentGear);
        }

        [Fact]
        public void Clear_ResetsRateLimiter_SoSameValueWritesAgain()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(MakeData(gear: "4"));
            int afterFirst = transport.SentCol01Reports.Count;

            driver.Clear();
            driver.Update(MakeData(gear: "4")); // same gear, but cache was reset

            // first write + clear write + second write
            Assert.Equal(afterFirst + 2, transport.SentCol01Reports.Count);
        }

        // ── Sharing the display ──────────────────────────────────────────

        // A module goes onto a hub: the hub's own device blanks on its way out,
        // possibly after the hub + module device has drawn its first frame.
        [Theory]
        [InlineData("Gear")]
        [InlineData("Speed")]
        [InlineData("GearAndSpeed")]
        [InlineData("GearUpshiftBrackets")]
        public void AnotherDevicesBlank_IsDrawnOverOnTheNextFrame(string mode)
        {
            var transport = new RecordingTransport();
            var encoder = new DisplayEncoder(transport);
            var arriving = new FanatecDisplayDriver(encoder, new DisplaySettings { DisplayMode = mode });
            var leaving = new FanatecDisplayDriver(encoder, new DisplaySettings { DisplayMode = mode });
            var frame = MakeData(gear: "3", speedLocal: 120);

            leaving.Update(frame);
            arriving.Update(frame);
            var shown = transport.LastSegments;
            leaving.Clear();
            Assert.NotEqual(shown, transport.LastSegments);

            arriving.Update(frame);

            Assert.Equal(shown, transport.LastSegments);
        }

        [Fact]
        public void ItsOwnWrites_DoNotMakeItSendTheSameValueAgain()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(MakeData(gear: "3"));
            driver.Update(MakeData(gear: "4"));
            driver.Update(MakeData(gear: "4"));
            driver.Update(MakeData(gear: "4"));

            Assert.Equal(2, transport.SentCol01Reports.Count);
        }

        [Fact]
        public void AWriteTheDisplayRefused_IsNotCountedAsSomeoneElses()
        {
            var transport = new RecordingTransport();
            var driver = MakeDriver(transport, "Gear");

            driver.Update(MakeData(gear: "3"));
            transport.SendReturns = false;
            driver.Update(MakeData(gear: "4"));
            transport.SendReturns = true;
            driver.Update(MakeData(gear: "4"));
            driver.Update(MakeData(gear: "4"));

            // 3, the refused 4, the accepted 4, and nothing for the repeat.
            Assert.Equal(3, transport.SentCol01Reports.Count);
        }

        // ── Built-in screens (col01 op 0x50) ─────────────────────────────

        private sealed class FakeClock
        {
            public DateTime Now { get; set; } = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            public void Advance(TimeSpan delta) => Now += delta;
        }

        private static byte[] ScreenFrame(byte screen) =>
            new byte[] { 0x01, 0xF8, 0x09, 0x01, 0x50, screen, 0x00, 0x00 };

        private static byte[] BlankFrame() =>
            new byte[] { 0x01, 0xF8, 0x09, 0x01, 0x02, 0x00, 0x00, 0x00 };

        [Theory]
        [InlineData(DisplayEncoder.ScreenLogo)]
        [InlineData(DisplayEncoder.ScreenLogoInverted)]
        public void Encoder_ShowBuiltInScreen_SendsExactFrameAndTracksWrites(byte screen)
        {
            var transport = new RecordingTransport();
            var encoder = new DisplayEncoder(transport);
            int initialWrites = encoder.WriteCount;

            transport.SendReturns = false;
            Assert.False(encoder.ShowBuiltInScreen(screen));
            Assert.False(encoder.HasWritten);
            Assert.Equal(initialWrites, encoder.WriteCount);

            transport.SendReturns = true;
            Assert.True(encoder.ShowBuiltInScreen(screen));
            Assert.True(encoder.HasWritten);
            Assert.Equal(initialWrites + 1, encoder.WriteCount);
            Assert.Equal(ScreenFrame(screen), transport.SentCol01Reports[transport.SentCol01Reports.Count - 1]);
        }

        [Theory]
        [InlineData("Logo", DisplayEncoder.ScreenLogo)]
        [InlineData("LogoInverted", DisplayEncoder.ScreenLogoInverted)]
        public void BuiltInScreen_InGame_SendsExactFrameAndResendsAt15Seconds(string mode, byte expectedScreen)
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport),
                new DisplaySettings { DisplayMode = mode },
                hasLogoScreens: true,
                () => clock.Now);

            driver.Update(MakeData(gear: "3"));
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(ScreenFrame(expectedScreen), transport.SentCol01Reports[0]);

            // Just before 15 s: no resend.
            clock.Advance(TimeSpan.FromSeconds(14.9));
            driver.Update(MakeData(gear: "3"));
            Assert.Single(transport.SentCol01Reports);

            // At 15 s: resend.
            clock.Advance(TimeSpan.FromSeconds(0.1));
            driver.Update(MakeData(gear: "3"));
            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(ScreenFrame(expectedScreen), transport.SentCol01Reports[1]);
        }

        [Fact]
        public void BuiltInScreen_SwitchingBetweenLogoAndInverted_SendsImmediately()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var settings = new DisplaySettings { DisplayMode = DisplaySettings.ModeLogo };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true, () => clock.Now);

            driver.Update(MakeData(gear: "2"));
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[0]);

            // 2 s later (well inside the 15 s resend window): switch to inverted.
            clock.Advance(TimeSpan.FromSeconds(2));
            settings = settings with { DisplayMode = DisplaySettings.ModeLogoInverted };
            driver.UpdateSettings(settings);
            driver.Update(MakeData(gear: "2"));

            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogoInverted), transport.SentCol01Reports[1]);

            // 2 s later: switch back to normal logo.
            clock.Advance(TimeSpan.FromSeconds(2));
            settings = settings with { DisplayMode = DisplaySettings.ModeLogo };
            driver.UpdateSettings(settings);
            driver.Update(MakeData(gear: "2"));

            Assert.Equal(3, transport.SentCol01Reports.Count);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[2]);
        }

        [Theory]
        [InlineData(DisplaySettings.ModeLogo)]
        [InlineData(DisplaySettings.ModeLogoInverted)]
        public void BuiltInScreen_LeavingForSameGear_ForcesNormalWrite(string logoMode)
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var settings = new DisplaySettings { DisplayMode = "Gear" };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true, () => clock.Now);

            driver.Update(MakeData(gear: "4"));
            Assert.Single(transport.SentCol01Reports);

            settings = settings with { DisplayMode = logoMode };
            driver.UpdateSettings(settings);
            driver.Update(MakeData(gear: "4"));
            Assert.Equal(2, transport.SentCol01Reports.Count);

            // Returning to Gear with the exact same value must still send.
            settings = settings with { DisplayMode = "Gear" };
            driver.UpdateSettings(settings);
            driver.Update(MakeData(gear: "4"));
            Assert.Equal(3, transport.SentCol01Reports.Count);
            Assert.Equal((SevenSegment.Blank, SevenSegment.Digit4, SevenSegment.Blank), transport.LastSegments);
        }

        [Fact]
        public void BuiltInScreen_IdleLimit_BlanksOnceThenStaysSilent()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var settings = new DisplaySettings
            {
                DisplayMode = "Gear",
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
                IdleDisplayMinutes = 5,
            };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true, () => clock.Now);

            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[0]);

            // Just before 5 minutes: still showing logo (resends).
            clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
            driver.Update(NotRunningData());
            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[1]);

            // At 5 minutes: blanks once with a normal blank frame.
            transport.SentCol01Reports.Clear();
            clock.Advance(TimeSpan.FromSeconds(1));
            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(BlankFrame(), transport.SentCol01Reports[0]);

            // Afterwards: stays silent.
            transport.SentCol01Reports.Clear();
            clock.Advance(TimeSpan.FromMinutes(10));
            driver.Update(NotRunningData());
            Assert.Empty(transport.SentCol01Reports);
        }

        [Fact]
        public void BuiltInScreen_IdleLimitZero_NeverExpires()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var settings = new DisplaySettings
            {
                DisplayMode = "Gear",
                IdleDisplayMode = DisplaySettings.IdleModeLogoInverted,
                IdleDisplayMinutes = 0,
            };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true, () => clock.Now);

            driver.Update(NotRunningData());
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogoInverted), transport.SentCol01Reports[0]);

            clock.Advance(TimeSpan.FromHours(12));
            driver.Update(NotRunningData());
            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogoInverted), transport.SentCol01Reports[1]);
        }

        [Fact]
        public void BuiltInScreen_IdleLimit_RestartsAfterGameAndOnIdleSettingChange()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var settings = new DisplaySettings
            {
                DisplayMode = "Gear",
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
                IdleDisplayMinutes = 5,
            };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true, () => clock.Now);

            driver.Update(NotRunningData());
            clock.Advance(TimeSpan.FromMinutes(5));
            driver.Update(NotRunningData()); // expired and blanked

            // Start and stop a game: idle limit must start again.
            driver.Update(MakeData(gear: "2"));
            transport.SentCol01Reports.Clear();
            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[0]);

            // Expire again.
            clock.Advance(TimeSpan.FromMinutes(5));
            driver.Update(NotRunningData()); // blanked

            // Changing idle timeout restarts the limit immediately.
            transport.SentCol01Reports.Clear();
            settings = settings with { IdleDisplayMinutes = 15 };
            driver.UpdateSettings(settings);
            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[0]);

            // Expire again, then switch idle mode to LogoInverted: restarts immediately.
            clock.Advance(TimeSpan.FromMinutes(15));
            driver.Update(NotRunningData()); // blanked
            transport.SentCol01Reports.Clear();
            settings = settings with { IdleDisplayMode = DisplaySettings.IdleModeLogoInverted };
            driver.UpdateSettings(settings);
            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogoInverted), transport.SentCol01Reports[0]);
        }

        [Fact]
        public void BuiltInScreen_DeclinedWrite_IsRetriedNextFrame()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport),
                new DisplaySettings { DisplayMode = DisplaySettings.ModeLogo },
                hasLogoScreens: true,
                () => clock.Now);

            // Initial send declined -> retried next frame.
            transport.SendReturns = false;
            driver.Update(MakeData(gear: "1"));
            Assert.Single(transport.SentCol01Reports);

            transport.SendReturns = true;
            driver.Update(MakeData(gear: "1"));
            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[1]);

            // 15 s resend declined -> retried next frame without waiting another 15 s.
            clock.Advance(TimeSpan.FromSeconds(15));
            transport.SendReturns = false;
            driver.Update(MakeData(gear: "1"));
            Assert.Equal(3, transport.SentCol01Reports.Count);

            transport.SendReturns = true;
            clock.Advance(TimeSpan.FromMilliseconds(50));
            driver.Update(MakeData(gear: "1"));
            Assert.Equal(4, transport.SentCol01Reports.Count);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[3]);
        }

        [Fact]
        public void BuiltInScreen_ExternalWriteCountMove_ResendsLogoAtOnce()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var encoder = new DisplayEncoder(transport);
            var driver = new FanatecDisplayDriver(
                encoder,
                new DisplaySettings { IdleDisplayMode = DisplaySettings.IdleModeLogo },
                hasLogoScreens: true,
                () => clock.Now);

            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);

            // Another device blanks the shared encoder 2 s later.
            clock.Advance(TimeSpan.FromSeconds(2));
            encoder.ClearDisplay();
            transport.SentCol01Reports.Clear();

            // Driver notices WriteCount moved and resends the logo immediately.
            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[0]);
        }

        [Fact]
        public void BuiltInScreen_InGameNonePlusIdleLogo_BlanksAndReleasesOnGameStart_ReturnsOnGameStop()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var encoder = new DisplayEncoder(transport);
            var settings = new DisplaySettings
            {
                DisplayMode = DisplaySettings.ModeNone,
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
                IdleDisplayMinutes = 15,
            };
            var driver = new FanatecDisplayDriver(encoder, settings, hasLogoScreens: true, () => clock.Now);

            // Idle: shows logo and owns display.
            driver.Update(NotRunningData());
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[0]);
            Assert.True(encoder.HasWritten);

            // Game starts, blank declined -> retries and keeps ownership.
            transport.SentCol01Reports.Clear();
            transport.SendReturns = false;
            driver.Update(MakeData(gear: "1"));
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(BlankFrame(), transport.SentCol01Reports[0]);
            Assert.True(encoder.HasWritten);

            // Next frame: blank accepted -> display released, then silence during game.
            transport.SendReturns = true;
            driver.Update(MakeData(gear: "1"));
            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(BlankFrame(), transport.SentCol01Reports[1]);
            Assert.False(encoder.HasWritten);

            transport.SentCol01Reports.Clear();
            driver.Update(MakeData(gear: "2"));
            driver.Update(MakeData(gear: "3"));
            Assert.Empty(transport.SentCol01Reports);
            Assert.False(encoder.HasWritten);

            // Game stops -> logo returns at once.
            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[0]);
            Assert.True(encoder.HasWritten);
        }

        [Theory]
        [InlineData(DisplaySettings.ModeLogo, DisplaySettings.IdleModeLogo)]
        [InlineData(DisplaySettings.ModeLogoInverted, DisplaySettings.IdleModeLogoInverted)]
        public void BuiltInScreen_WithoutOledCapability_FallsBackToGearAndIdleOff(string inGameMode, string idleMode)
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var settings = new DisplaySettings
            {
                DisplayMode = inGameMode,
                IdleDisplayMode = idleMode,
            };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: false, () => clock.Now);

            // Idle: stays silent (behaves as Off).
            driver.Update(NotRunningData());
            Assert.Empty(transport.SentCol01Reports);

            // In game: falls back to Gear.
            driver.Update(MakeData(gear: "5"));
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal((SevenSegment.Blank, SevenSegment.Digit5, SevenSegment.Blank), transport.LastSegments);
        }

        // ── Giving the display up ────────────────────────────────────────

        [Fact]
        public void SwitchingToNone_AfterTheExitBlank_GivesTheDisplayUp()
        {
            var transport = new RecordingTransport();
            var encoder = new DisplayEncoder(transport);
            var settings = new DisplaySettings { DisplayMode = "Gear" };
            var driver = new FanatecDisplayDriver(encoder, settings);

            driver.Update(MakeData(gear: "3"));
            driver.Update(NotRunningData());            // exit blank; still holds the display
            Assert.True(encoder.HasWritten);
            transport.SentCol01Reports.Clear();

            settings = settings with { DisplayMode = DisplaySettings.ModeNone };
            driver.UpdateSettings(settings);
            driver.Update(NotRunningData());

            // Already blank, so nothing more is written, and shutdown must not
            // blank what another application draws from here on.
            Assert.Empty(transport.SentCol01Reports);
            Assert.False(encoder.HasWritten);
        }

        [Fact]
        public void IdleLogoThatRanOut_ThenInGameNone_GivesTheDisplayUp()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var encoder = new DisplayEncoder(transport);
            var settings = new DisplaySettings
            {
                DisplayMode = DisplaySettings.ModeNone,
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
                IdleDisplayMinutes = 1,
            };
            var driver = new FanatecDisplayDriver(encoder, settings, hasLogoScreens: true, () => clock.Now);

            driver.Update(NotRunningData());            // logo
            clock.Advance(TimeSpan.FromMinutes(1));
            driver.Update(NotRunningData());            // limit reached: blank

            Assert.Equal(BlankFrame(), transport.SentCol01Reports[transport.SentCol01Reports.Count - 1]);
            Assert.False(encoder.HasWritten);

            transport.SentCol01Reports.Clear();
            driver.Update(MakeData(gear: "2"));
            Assert.Empty(transport.SentCol01Reports);
            Assert.False(encoder.HasWritten);
        }

        [Fact]
        public void DisabledWithBlank_NeverWrites()
        {
            var transport = new RecordingTransport();
            var encoder = new DisplayEncoder(transport);
            var settings = new DisplaySettings
            {
                DisplayMode = DisplaySettings.ModeNone,
                IdleDisplayMode = DisplaySettings.IdleModeBlank,
            };
            var driver = new FanatecDisplayDriver(encoder, settings, hasLogoScreens: true);

            driver.Update(NotRunningData());
            driver.Update(MakeData(gear: "1"));
            driver.Update(NotRunningData());

            Assert.Empty(transport.SentCol01Reports);
            Assert.False(encoder.HasWritten);
        }

        [Fact]
        public void InGameScreenWithBlank_ShowsOnlyInAGame_AndIsClearedWhenItEnds()
        {
            var transport = new RecordingTransport();
            var settings = new DisplaySettings
            {
                DisplayMode = DisplaySettings.ModeLogo,
                IdleDisplayMode = DisplaySettings.IdleModeBlank,
            };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true);

            driver.Update(NotRunningData());
            Assert.Empty(transport.SentCol01Reports);

            driver.Update(MakeData(gear: "3"));
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), Assert.Single(transport.SentCol01Reports));

            transport.SentCol01Reports.Clear();
            driver.Update(NotRunningData());
            driver.Update(NotRunningData());
            Assert.Equal(BlankFrame(), Assert.Single(transport.SentCol01Reports));
        }

        [Fact]
        public void HandBack_BlankDeclined_KeepsTheDisplayUntilItIsAccepted()
        {
            var transport = new RecordingTransport();
            var encoder = new DisplayEncoder(transport);
            var driver = new FanatecDisplayDriver(encoder, new DisplaySettings { DisplayMode = "Gear" });
            driver.Update(MakeData(gear: "3"));

            transport.SendReturns = false;
            Assert.False(driver.HandBack());
            Assert.True(encoder.HasWritten);

            transport.SendReturns = true;
            Assert.True(driver.HandBack());
            Assert.False(encoder.HasWritten);
            Assert.False(driver.HasActiveContent);
        }

        // ── A running game without a sample ──────────────────────────────

        [Fact]
        public void GameRunningWithoutASample_InGameNone_DoesNotShowTheIdleLogo()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var settings = new DisplaySettings
            {
                DisplayMode = DisplaySettings.ModeNone,
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
            };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true, () => clock.Now);

            driver.Update(RunningWithoutSample());

            Assert.Empty(transport.SentCol01Reports);
        }

        [Fact]
        public void GameRunningWithoutASample_InGameLogo_KeepsTheLogo()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var settings = new DisplaySettings { DisplayMode = DisplaySettings.ModeLogo };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true, () => clock.Now);

            driver.Update(MakeData(gear: "3"));
            clock.Advance(TimeSpan.FromSeconds(15));
            driver.Update(RunningWithoutSample());

            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[1]);
        }

        [Fact]
        public void GameRunningWithoutASample_DoesNotStartTheIdleLimit()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var settings = new DisplaySettings
            {
                DisplayMode = "Gear",
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
                IdleDisplayMinutes = 1,
            };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true, () => clock.Now);

            driver.Update(MakeData(gear: "3"));
            driver.Update(RunningWithoutSample());      // blanks the stale gear, as before
            Assert.Equal(BlankFrame(), transport.SentCol01Reports[transport.SentCol01Reports.Count - 1]);

            clock.Advance(TimeSpan.FromMinutes(5));
            driver.Update(RunningWithoutSample());
            transport.SentCol01Reports.Clear();

            driver.Update(NotRunningData());            // the limit starts here
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[0]);
        }

        // ── Clock set backwards ──────────────────────────────────────────

        [Fact]
        public void BuiltInScreen_ClockSetBackwards_StillResends()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            var settings = new DisplaySettings { DisplayMode = DisplaySettings.ModeLogo };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true, () => clock.Now);

            driver.Update(MakeData(gear: "3"));
            clock.Advance(TimeSpan.FromHours(-1));
            driver.Update(MakeData(gear: "3"));         // resent at once rather than an hour late

            Assert.Equal(2, transport.SentCol01Reports.Count);

            clock.Advance(TimeSpan.FromSeconds(14));
            driver.Update(MakeData(gear: "3"));
            Assert.Equal(2, transport.SentCol01Reports.Count);

            clock.Advance(TimeSpan.FromSeconds(1));
            driver.Update(MakeData(gear: "3"));
            Assert.Equal(3, transport.SentCol01Reports.Count);
        }

        // ── Tuning menu suppression (issue #214) ─────────────────────────

        [Fact]
        public void BuiltInScreen_PausesWhileTuningMenuOpen_AndRepaintsImmediatelyOnClose()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            bool menuOpen = false;
            var settings = new DisplaySettings
            {
                DisplayMode = "Gear",
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
            };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true,
                clock: () => clock.Now,
                isTuningMenuOpen: () => menuOpen);

            // Initial logo sent when idle.
            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[0]);

            // User opens tuning menu 5 s later and leaves it open >60 s (PBMR has no auto-close).
            clock.Advance(TimeSpan.FromSeconds(5));
            menuOpen = true;
            for (int i = 0; i < 6; i++)
            {
                driver.Update(NotRunningData());
                clock.Advance(TimeSpan.FromSeconds(15));
            }
            // Zero 0x50 resends while menu is open.
            Assert.Single(transport.SentCol01Reports);

            // User closes tuning menu via Button 28 (leaves PBMR OLED blank):
            // next frame must immediately repaint 0x50 rather than waiting 15 s.
            menuOpen = false;
            driver.Update(NotRunningData());
            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[1]);

            // Normal 15 s keepalive cadence resumes from the repaint.
            clock.Advance(TimeSpan.FromSeconds(14));
            driver.Update(NotRunningData());
            Assert.Equal(2, transport.SentCol01Reports.Count);
            clock.Advance(TimeSpan.FromSeconds(1));
            driver.Update(NotRunningData());
            Assert.Equal(3, transport.SentCol01Reports.Count);
        }

        [Fact]
        public void BuiltInScreen_OpenedAndClosedWithinResendInterval_StillRepaintsImmediately()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            bool menuOpen = false;
            var settings = new DisplaySettings { DisplayMode = DisplaySettings.ModeLogoInverted };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true,
                clock: () => clock.Now,
                isTuningMenuOpen: () => menuOpen);

            driver.Update(MakeData(gear: "1"));
            Assert.Single(transport.SentCol01Reports);

            // Open menu at +2 s, close at +4 s (still well inside the 15 s interval).
            clock.Advance(TimeSpan.FromSeconds(2));
            menuOpen = true;
            driver.Update(MakeData(gear: "1"));
            Assert.Single(transport.SentCol01Reports);

            clock.Advance(TimeSpan.FromSeconds(2));
            menuOpen = false;
            driver.Update(MakeData(gear: "1"));
            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogoInverted), transport.SentCol01Reports[1]);
        }

        [Fact]
        public void IdleLogoExpiry_WhileTuningMenuOpen_DefersBlankUntilMenuCloses()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            bool menuOpen = false;
            var settings = new DisplaySettings
            {
                DisplayMode = "Gear",
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
                IdleDisplayMinutes = 1,
            };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true,
                clock: () => clock.Now,
                isTuningMenuOpen: () => menuOpen);

            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);

            // Open menu before expiry, then let the 1-minute idle timer expire while menu is open.
            clock.Advance(TimeSpan.FromSeconds(50));
            menuOpen = true;
            driver.Update(NotRunningData());
            clock.Advance(TimeSpan.FromSeconds(20));
            driver.Update(NotRunningData());
            // Must not send a blanking 0x02 over the open tuning menu.
            Assert.Single(transport.SentCol01Reports);

            // Once menu closes, blank goes out cleanly.
            menuOpen = false;
            driver.Update(NotRunningData());
            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(BlankFrame(), transport.SentCol01Reports[1]);
        }

        [Fact]
        public void ModeNoneHandBack_WhileTuningMenuOpen_DefersBlankUntilMenuCloses()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            bool menuOpen = false;
            var settings = new DisplaySettings
            {
                DisplayMode = DisplaySettings.ModeNone,
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
                IdleDisplayMinutes = 1,
            };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true,
                clock: () => clock.Now,
                isTuningMenuOpen: () => menuOpen);

            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);

            menuOpen = true;
            clock.Advance(TimeSpan.FromMinutes(2));
            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);

            menuOpen = false;
            driver.Update(NotRunningData());
            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(BlankFrame(), transport.SentCol01Reports[1]);
        }

        [Fact]
        public void BuiltInScreen_OpenAndCloseBetweenFrames_StillRepaintsOnNextFrame()
        {
            var transport = new RecordingTransport();
            var clock = new FakeClock();
            bool menuOpen = false;
            int transitions = 0;
            var settings = new DisplaySettings
            {
                DisplayMode = "Gear",
                IdleDisplayMode = DisplaySettings.IdleModeLogo,
                IdleDisplayMinutes = 0,
            };
            var driver = new FanatecDisplayDriver(
                new DisplayEncoder(transport), settings, hasLogoScreens: true,
                clock: () => clock.Now,
                isTuningMenuOpen: () => menuOpen,
                tuningMenuTransitionCount: () => transitions);

            driver.Update(NotRunningData());
            Assert.Single(transport.SentCol01Reports);

            // Menu opens and closes completely between two display frames (driver never
            // observes menuOpen == true), well inside the 15 s resend interval.
            clock.Advance(TimeSpan.FromSeconds(1));
            transitions += 2;

            driver.Update(NotRunningData());
            Assert.Equal(2, transport.SentCol01Reports.Count);
            Assert.Equal(ScreenFrame(DisplayEncoder.ScreenLogo), transport.SentCol01Reports[1]);

            // Normal 15 s throttling holds when no further transitions occur.
            clock.Advance(TimeSpan.FromSeconds(14));
            driver.Update(NotRunningData());
            Assert.Equal(2, transport.SentCol01Reports.Count);
            clock.Advance(TimeSpan.FromSeconds(1));
            driver.Update(NotRunningData());
            Assert.Equal(3, transport.SentCol01Reports.Count);
        }
    }
}
