using System;
using System.Collections.Generic;
using System.Linq;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.HardwareLab.Rig;
using FanaBridge.HardwareLab.Scenarios;
using FanaBridge.Tests.TestDoubles;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanaBridge.Tests.Tools.HardwareLab.Rig
{
    /// <summary>What the lab puts on the wire for each set and blank step.</summary>
    public class OutputCommandsTests
    {
        private readonly GatedTransport _io = new GatedTransport();
        private readonly OutputCommands _out;

        public OutputCommandsTests() { _out = new OutputCommands(_io); }

        private static Step Set(string output, Action<Step>? configure = null)
        {
            var s = new Step { Type = StepType.Set, Id = "s", Output = output };
            configure?.Invoke(s);
            return s;
        }

        private static string Hex(byte[] b, int n) => BitConverter.ToString(b, 0, n).Replace("-", "");

        [Fact]
        public void Rev_leds_go_out_on_col03_in_big_endian_bgr565()
        {
            Assert.True(_out.Set(Set("revLeds", s => s.Colors = new List<string> { "#FF0000", "#0000FF" })));
            var w = Assert.Single(_io.Writes);
            Assert.Equal("FF0100" + "001F" + "F800", Hex(w, 7));
        }

        [Fact]
        public void Repeating_a_state_still_sends_it()
        {
            var step = Set("flagLeds", s => { s.Color = "#FF00FF"; s.Count = 6; });
            _out.Set(step);
            _out.Set(step);
            Assert.Equal(2, _io.Writes.Length);
        }

        [Fact]
        public void Button_leds_send_colors_then_intensities_in_the_requested_format_without_saving()
        {
            _out.Set(Set("buttonLeds", s => { s.Color = "#00FF00"; s.Count = 12; s.ColorFormat = "rgb555"; s.Intensity = 5; }));
            Assert.Equal(2, _io.Writes.Length);
            var colors = _io.Writes[0];
            Assert.Equal("FF0102", Hex(colors, 3));
            Assert.Equal("03E0", Hex(colors, 5).Substring(6));     // green in 5 bits, bit 10 clear
            Assert.Equal(0x00, colors[27]);                        // no save
            var intensities = _io.Writes[1];
            Assert.Equal("FF0103", Hex(intensities, 3));
            Assert.All(intensities.Skip(3).Take(15), b => Assert.Equal(5, b));
            Assert.Equal(0x00, intensities[18]);                   // no save
        }

        [Fact]
        public void Base_rev_uses_the_0x13_natural_bit_order()
        {
            _out.Set(Set("baseRev", s => s.Leds = new List<bool> { true, false, false, false, false, false, false, false, true }));
            Assert.Equal("01F8130101000000", Hex(_io.Writes[0], 8));
        }

        [Fact]
        public void Legacy_rev_uses_the_0x08_bitmask()
        {
            _out.Set(Set("legacyRev", s => s.Leds = new List<bool> { true, true }));
            var w = _io.Writes.Last();
            Assert.Equal("01F80908", Hex(w, 4));
            Assert.Equal(0x01, w[4]);
            Assert.Equal(0x80, w[5]);
        }

        [Fact]
        public void Display_text_ownership_and_raw_reports()
        {
            _out.Set(Set("display", s => s.Text = "222"));
            _out.Set(Set("displayOwnership", s => s.Host = false));
            _out.Set(Set("raw", s => { s.Ch = "col03"; s.Hex = "FF 08 02"; }));
            Assert.Equal("01F8090102", Hex(_io.Writes[0], 5));
            Assert.Equal("01F8090118010000", Hex(_io.Writes[1], 8));
            Assert.Equal(64, _io.Writes[2].Length);
            Assert.Equal("FF0802", Hex(_io.Writes[2], 3));
        }

        [Fact]
        public void Blank_all_covers_what_was_lit_with_the_last_counts()
        {
            _out.Set(Set("revLeds", s => { s.Color = "#FFFFFF"; s.Count = 3; }));
            _out.Set(Set("display", s => s.Text = "abc"));
            Assert.Equal(new[] { "display", "revLeds" }, _out.Touched.OrderBy(t => t).ToArray());

            foreach (var o in _out.Touched.ToList()) _out.Blank(o);
            var rev = _io.Writes.Single(w => w.Length == 64 && w[2] == 0x00 && w.Skip(3).All(b => b == 0));
            Assert.NotNull(rev);
            Assert.Contains(_io.Writes, w => Hex(w, 8) == "01F8090102000000");
            Assert.Empty(_out.Touched);
        }

        [Fact]
        public void Raw_sends_several_reports_in_order_with_waits_between()
        {
            var step = Set("raw", s => { s.Ch = "col03"; s.Hex = "FF 01 03 | wait 20 | FF 01 02"; });
            OutputCommands.Validate(step);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _out.Set(step);
            Assert.True(clock.ElapsedMilliseconds >= 20, "the wait between the reports was skipped");
            Assert.Equal(new[] { "FF0103", "FF0102" }, _io.Writes.Select(w => Hex(w, 3)).ToArray());
        }

        [Fact]
        public void Raw_checks_each_report_for_a_save()
        {
            // The first report saves the button brightness; the last one doesn't.
            var hex = "FF 01 03  07 07 07 07 07 07 07 07 07 07 07 07  07 07 07  01 | FF 01 03";
            Assert.Throws<ArgumentException>(() => OutputCommands.Validate(Set("raw", s => { s.Ch = "col03"; s.Hex = hex; })));
            OutputCommands.Validate(Set("raw", s => { s.Ch = "col03"; s.Hex = hex; s.AllowPersistent = true; }));
        }

        [Theory]
        [InlineData("raw", "col01", "0102")]
        [InlineData("raw", "col02", "01")]
        [InlineData("raw", "col03", "FF 01 03 | wait 2000")]
        [InlineData("raw", "col03", "FF 01 03 | wait -1")]
        [InlineData("raw", "col03", "wait 5")]
        [InlineData("legacyRev", null, null)]
        [InlineData("display", null, null)]
        public void Bad_parameters_are_rejected(string output, string? ch, string? hex)
        {
            Assert.Throws<ArgumentException>(() => OutputCommands.Validate(Set(output, s => { s.Ch = ch; s.Hex = hex; })));
        }

        [Fact]
        public void Rumble_sets_both_motor_levels_on_col01_and_blanking_stops_them()
        {
            Assert.True(_out.Set(Set("rumble", s => s.Levels = new List<int> { 255, 64 })));
            Assert.Equal("01F8090103FF4000", Hex(_io.Writes[0], 8));
            Assert.Contains("rumble", _out.Touched);

            Assert.True(_out.Blank("rumble"));
            Assert.Equal("01F8090103000000", Hex(_io.Writes[1], 8));
            Assert.DoesNotContain("rumble", _out.Touched);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(new[] { 255 })]
        [InlineData(new[] { 255, 255, 255 })]
        [InlineData(new[] { 256, 0 })]
        [InlineData(new[] { 0, -1 })]
        public void Rumble_needs_two_levels_from_0_to_255(int[]? levels)
        {
            var step = Set("rumble", s => s.Levels = levels?.ToList());
            Assert.Throws<ArgumentException>(() => OutputCommands.Validate(step));
        }

        [Theory]
        [InlineData(99, false)]
        [InlineData(100, true)]
        [InlineData(60000, true)]
        [InlineData(60001, false)]
        public void A_timed_rumble_step_runs_for_a_tenth_of_a_second_to_a_minute(int ms, bool valid)
        {
            var step = Set("rumble", s => { s.Levels = new List<int> { 255, 255 }; s.Ms = ms; });
            if (valid) OutputCommands.Validate(step);
            else Assert.Throws<ArgumentException>(() => OutputCommands.Validate(step));
        }

        [Fact]
        public void A_raw_report_that_starts_a_motor_is_stopped_by_blank_all()
        {
            _out.Set(Set("raw", s => { s.Ch = "col01"; s.Hex = "01 F8 09 01 03 00 00 FF"; }));
            Assert.Equal(new[] { "rumble" }, _out.Touched.ToArray());

            foreach (var o in _out.Touched.ToList()) _out.Blank(o);
            Assert.Equal("01F8090103000000", Hex(_io.Writes.Last(), 8));
        }

        [Fact]
        public void A_rumble_stop_that_was_not_delivered_stays_on_the_list_to_blank()
        {
            var io = new RefusingTransport();
            var outputs = new OutputCommands(io);
            outputs.Set(Set("rumble", s => s.Levels = new List<int> { 255, 255 }));

            io.Refuse = true;
            Assert.False(outputs.Blank("rumble"));
            Assert.Contains("rumble", outputs.Touched);

            io.Refuse = false;
            Assert.True(outputs.Blank("rumble"));
            Assert.DoesNotContain("rumble", outputs.Touched);
        }

        private sealed class RefusingTransport : FanaBridge.Core.Transport.IDeviceTransport
        {
            public bool Refuse;
            public bool IsConnected => true;
            public bool SendCol01(byte[] data) => !Refuse;
            public bool SendCol03(byte[] data) => !Refuse;
            public FanaBridge.Core.Transport.IReportStream IdentityReports => FakeReportStream.Empty;
            public FanaBridge.Core.Transport.IReportStream ItmReports => FakeReportStream.Empty;
            public FanaBridge.Core.Transport.IReportStream SrmReports => FakeReportStream.Empty;
            public FanaBridge.Core.Transport.IReportStream TuningReports => FakeReportStream.Empty;
            public int Col03MaxInputReportLength => 64;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col01MaxInputReportLength => 8;
            public IDisposable BeginBatch() => new NoBatch();
            private sealed class NoBatch : IDisposable { public void Dispose() { } }
        }

        [Fact]
        public void A_raw_stop_report_leaves_nothing_to_blank()
        {
            _out.Set(Set("raw", s => { s.Ch = "col01"; s.Hex = "01 F8 09 01 03 00 00 00"; }));
            Assert.Empty(_out.Touched);
        }

        [Fact]
        public void The_button_animation_is_blanked_with_the_button_leds()
        {
            _out.ButtonAnimationFrame(0);
            Assert.Equal(new[] { "buttonLeds" }, _out.Touched.ToArray());
        }

        [Fact]
        public void Itm_values_follow_the_type_the_firmware_declared()
        {
            Assert.Equal(1, LabItm.ParamId("speed"));
            Assert.Equal(505, LabItm.ParamId("Lap"));
            Assert.Equal(777, LabItm.ParamId("777"));
            Assert.Throws<ArgumentException>(() => LabItm.ParamId("Warp"));

            var u8 = LabItm.Encode(1, new ItmSubscription(1, ItmParam.Gear, 0x12), new JValue(4));
            Assert.Equal(1, u8.Size);
            var text = LabItm.Encode(1, new ItmSubscription(1, ItmParam.Gear, 0x11), new JValue("4"));
            Assert.Equal(1, text.Size);
            Assert.Equal((uint)'4', text.Raw);
            var i32 = LabItm.Encode(0, new ItmSubscription(0, ItmParam.Speed, 0x36), new JValue(123));
            Assert.Equal(4, i32.Size);
            Assert.Equal(123u, i32.Raw);
        }
    }
}
