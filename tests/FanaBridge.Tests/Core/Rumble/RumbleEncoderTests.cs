using System;
using System.Collections.Generic;
using FanaBridge.Core.Rumble;
using FanaBridge.Core.Transport;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Core.Rumble
{
    public class RumbleEncoderTests
    {
        private sealed class Col01Recorder : IDeviceTransport
        {
            public List<string> Sent { get; } = new List<string>();
            public bool FailSends { get; set; }

            public bool SendCol01(byte[] data)
            {
                if (FailSends) return false;
                Sent.Add(BitConverter.ToString(data).Replace("-", " "));
                return true;
            }

            public bool IsConnected => true;
            public bool SendCol03(byte[] data) => true;
            public IReportStream IdentityReports => FakeReportStream.Empty;
            public IReportStream ItmReports => FakeReportStream.Empty;
            public IReportStream SrmReports => FakeReportStream.Empty;
            public IReportStream TuningReports => FakeReportStream.Empty;
            public int Col03MaxInputReportLength => 64;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col01MaxInputReportLength => 8;
            public IDisposable BeginBatch() => new NoBatch();

            private sealed class NoBatch : IDisposable { public void Dispose() { } }
        }

        private readonly Col01Recorder _io = new Col01Recorder();
        private long _now = 1000;
        private readonly RumbleEncoder _rumble;

        public RumbleEncoderTests()
        {
            _rumble = new RumbleEncoder(_io, () => _now);
        }

        [Fact]
        public void A_level_goes_out_as_the_col01_wheel_vibration_report()
        {
            Assert.True(_rumble.Set(0x40, 0xFF));

            Assert.Equal(new[] { "01 F8 09 01 03 40 FF 00" }, _io.Sent);
            Assert.True(_rumble.IsActive);
        }

        [Fact]
        public void The_level_in_force_is_not_sent_again()
        {
            _rumble.Set(0x40, 0x40);
            _now += 500;
            _rumble.Set(0x40, 0x40);

            Assert.Single(_io.Sent);
        }

        [Fact]
        public void A_changed_level_waits_out_the_interval_then_goes()
        {
            _rumble.Set(0x40, 0x40);

            _now += _rumble.MinChangeIntervalMs - 1;
            Assert.True(_rumble.Set(0x50, 0x50));
            Assert.Single(_io.Sent);

            _now += 1;
            _rumble.Set(0x50, 0x50);
            Assert.Equal("01 F8 09 01 03 50 50 00", _io.Sent[1]);
        }

        [Fact]
        public void A_stop_is_never_held_back()
        {
            _rumble.Set(0x40, 0x40);

            Assert.True(_rumble.Stop());

            Assert.Equal("01 F8 09 01 03 00 00 00", _io.Sent[1]);
            Assert.False(_rumble.IsActive);
        }

        [Fact]
        public void Setting_both_motors_to_zero_is_a_stop()
        {
            _rumble.Set(0x40, 0x40);
            _rumble.Set(0, 0);

            Assert.Equal("01 F8 09 01 03 00 00 00", _io.Sent[1]);
            Assert.False(_rumble.IsActive);
        }

        [Fact]
        public void The_first_level_after_a_stop_goes_at_once()
        {
            _rumble.Set(0x40, 0x40);
            _rumble.Stop();
            _rumble.Set(0x60, 0x60);

            Assert.Equal(3, _io.Sent.Count);
        }

        [Fact]
        public void Nothing_is_sent_to_stop_motors_that_were_never_started()
        {
            Assert.True(_rumble.Stop());
            Assert.True(_rumble.Set(0, 0));

            Assert.Empty(_io.Sent);
        }

        [Fact]
        public void A_stop_that_was_not_delivered_stays_owed()
        {
            _rumble.Set(0x40, 0x40);
            _io.FailSends = true;

            Assert.False(_rumble.Stop());
            Assert.True(_rumble.IsActive);

            _io.FailSends = false;
            Assert.True(_rumble.Stop());
            Assert.Equal("01 F8 09 01 03 00 00 00", _io.Sent[1]);
        }

        [Fact]
        public void A_level_that_was_not_delivered_is_tried_again()
        {
            _io.FailSends = true;
            Assert.False(_rumble.Set(0x40, 0x40));
            Assert.False(_rumble.IsActive);

            _io.FailSends = false;
            Assert.True(_rumble.Set(0x40, 0x40));
            Assert.Single(_io.Sent);
        }

        [Theory]
        [InlineData(-5, 0x00)]
        [InlineData(0, 0x00)]
        [InlineData(1, 0x02)]
        [InlineData(50, 0x7F)]
        [InlineData(100, 0xFF)]
        [InlineData(140, 0xFF)]
        public void Percent_maps_onto_the_whole_byte(int percent, byte level)
        {
            Assert.Equal(level, RumbleEncoder.LevelFromPercent(percent));
        }
    }
}
