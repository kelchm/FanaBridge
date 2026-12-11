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
            public int Attempts { get; private set; }
            public Action? OnSend { get; set; }

            public bool SendCol01(byte[] data)
            {
                Attempts++;
                OnSend?.Invoke();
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

        private static readonly object Me = new object();
        private static readonly object SomeoneElse = new object();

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
            Assert.True(_rumble.Set(Me, 0x40, 0xFF));

            Assert.Equal(new[] { "01 F8 09 01 03 40 FF 00" }, _io.Sent);
            Assert.True(_rumble.IsActive);
        }

        [Fact]
        public void The_level_in_force_is_not_sent_again()
        {
            _rumble.Set(Me, 0x40, 0x40);
            _now += 500;
            _rumble.Set(Me, 0x40, 0x40);

            Assert.Single(_io.Sent);
        }

        [Fact]
        public void A_changed_level_waits_out_the_interval_then_goes()
        {
            _rumble.Set(Me, 0x40, 0x40);

            _now += _rumble.MinChangeIntervalMs - 1;
            Assert.True(_rumble.Set(Me, 0x50, 0x50));
            Assert.Single(_io.Sent);

            _now += 1;
            _rumble.Set(Me, 0x50, 0x50);
            Assert.Equal("01 F8 09 01 03 50 50 00", _io.Sent[1]);
        }

        [Fact]
        public void A_stop_is_never_held_back()
        {
            _rumble.Set(Me, 0x40, 0x40);

            Assert.True(_rumble.Stop(Me));

            Assert.Equal("01 F8 09 01 03 00 00 00", _io.Sent[1]);
            Assert.False(_rumble.IsActive);
        }

        [Fact]
        public void Setting_both_motors_to_zero_is_a_stop()
        {
            _rumble.Set(Me, 0x40, 0x40);
            _rumble.Set(Me, 0, 0);

            Assert.Equal("01 F8 09 01 03 00 00 00", _io.Sent[1]);
            Assert.False(_rumble.IsActive);
        }

        [Fact]
        public void The_first_level_after_a_stop_goes_at_once()
        {
            _rumble.Set(Me, 0x40, 0x40);
            _rumble.Stop(Me);
            _rumble.Set(Me, 0x60, 0x60);

            Assert.Equal(3, _io.Sent.Count);
        }

        [Fact]
        public void Nothing_is_sent_to_stop_motors_that_were_never_started()
        {
            Assert.True(_rumble.Stop(Me));
            Assert.True(_rumble.Set(Me, 0, 0));

            Assert.Empty(_io.Sent);
        }

        [Fact]
        public void A_stop_that_was_not_delivered_stays_owed()
        {
            _rumble.Set(Me, 0x40, 0x40);
            _io.FailSends = true;

            Assert.False(_rumble.Stop(Me));
            Assert.True(_rumble.IsActive);

            _io.FailSends = false;
            Assert.True(_rumble.Stop(Me));
            Assert.Equal("01 F8 09 01 03 00 00 00", _io.Sent[1]);
        }

        [Fact]
        public void A_level_that_was_not_delivered_is_tried_again()
        {
            _io.FailSends = true;
            Assert.False(_rumble.Set(Me, 0x40, 0x40));
            Assert.False(_rumble.IsActive);

            _io.FailSends = false;
            Assert.True(_rumble.Set(Me, 0x40, 0x40));
            Assert.Single(_io.Sent);
        }

        [Fact]
        public void A_stop_from_someone_who_is_not_driving_is_ignored()
        {
            _rumble.Set(Me, 0x40, 0x40);

            Assert.True(_rumble.Stop(SomeoneElse));
            Assert.True(_rumble.Set(SomeoneElse, 0, 0));

            Assert.Single(_io.Sent);
            Assert.True(_rumble.IsActive);
        }

        [Fact]
        public void Whoever_set_the_motors_last_is_the_one_who_can_stop_them()
        {
            _rumble.Set(Me, 0x40, 0x40);
            _now += 100;
            _rumble.Set(SomeoneElse, 0x60, 0x60);

            _rumble.Stop(Me);
            Assert.True(_rumble.IsActive);

            _rumble.Stop(SomeoneElse);
            Assert.False(_rumble.IsActive);
        }

        [Fact]
        public void A_level_nobody_renews_is_stopped_once_it_is_stale()
        {
            _rumble.Set(Me, 0x40, 0x40);

            _now += 400;
            _rumble.Set(Me, 0x40, 0x40);          // renewed, nothing sent
            _now += 400;
            Assert.True(_rumble.StopIfStale(500));
            Assert.Single(_io.Sent);

            _now += 101;
            Assert.True(_rumble.StopIfStale(500));
            Assert.Equal("01 F8 09 01 03 00 00 00", _io.Sent[1]);
            Assert.False(_rumble.IsActive);
        }

        [Fact]
        public void A_level_held_back_by_the_interval_still_counts_as_renewed()
        {
            _rumble.Set(Me, 0x40, 0x40);
            _now += 10;
            _rumble.Set(Me, 0x50, 0x50);          // held back

            _now += 495;
            Assert.True(_rumble.StopIfStale(500));

            Assert.Single(_io.Sent);
        }

        [Fact]
        public void A_stale_stop_that_was_not_delivered_is_tried_again_but_not_on_every_tick()
        {
            _rumble.Set(Me, 0x40, 0x40);
            _now += 600;
            _io.FailSends = true;
            Assert.False(_rumble.StopIfStale(500));
            int attempts = _io.Attempts;

            _now += _rumble.StopRetryIntervalMs - 1;
            Assert.False(_rumble.StopIfStale(500));   // still owed, not tried
            Assert.Equal(attempts, _io.Attempts);

            _io.FailSends = false;
            _now += 1;
            Assert.True(_rumble.StopIfStale(500));
            Assert.Equal("01 F8 09 01 03 00 00 00", _io.Sent[1]);
        }

        [Fact]
        public void A_slow_write_does_not_make_the_level_it_delivered_look_stale()
        {
            _io.OnSend = () => _now += 700;   // the write itself took 700 ms
            _rumble.Set(Me, 0x40, 0x40);
            _io.OnSend = null;

            Assert.True(_rumble.StopIfStale(500));

            Assert.Single(_io.Sent);
            Assert.True(_rumble.IsActive);
        }

        [Fact]
        public void A_stop_the_owner_could_not_deliver_is_finished_by_the_stale_check()
        {
            _rumble.Set(Me, 0x40, 0x40);
            _now += 100;
            _io.FailSends = true;
            Assert.False(_rumble.Stop(Me));

            _io.FailSends = false;
            _now += 401;   // stale, and past the retry interval
            Assert.True(_rumble.StopIfStale(500));
            Assert.False(_rumble.IsActive);
        }

        [Fact]
        public void Retiring_stops_the_motors_and_refuses_every_later_level()
        {
            _rumble.Set(Me, 0x40, 0x40);

            Assert.True(_rumble.Retire());
            Assert.False(_rumble.Set(Me, 0x60, 0x60));
            Assert.False(_rumble.Set(SomeoneElse, 0x60, 0x60));

            Assert.Equal(new[] { "01 F8 09 01 03 40 40 00", "01 F8 09 01 03 00 00 00" }, _io.Sent);
            Assert.False(_rumble.IsActive);
        }

        [Fact]
        public void Retiring_stops_motors_whoever_set_them_and_a_failed_stop_stays_owed()
        {
            _rumble.Set(SomeoneElse, 0x40, 0x40);
            _io.FailSends = true;
            Assert.False(_rumble.Retire());
            Assert.Equal(1 + 3, _io.Attempts);   // the level, then three tries at the stop
            Assert.True(_rumble.IsActive);

            _io.FailSends = false;
            _now += 501;
            Assert.True(_rumble.StopIfStale(500));
            Assert.False(_rumble.IsActive);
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
