using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Transport;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Rig;
using FanaBridge.Lab.Scenarios;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Lab.Rig
{
    /// <summary>
    /// What keeps the lab's runner from leaving the hardware worse than it
    /// found it, in any host: the persistent ITM gate is never left off by the
    /// lab, raw reports cannot write persistent settings by accident, display
    /// ownership goes back, and the base is left tidy when a session ends.
    /// </summary>
    public class HardwareSafetyTests
    {
        [Fact]
        public void The_gate_guard_remembers_a_gate_off_until_a_gate_on_is_delivered()
        {
            var io = new FlakyTransport();
            var guard = new ItmGateGuard(io);
            Assert.False(guard.GatedOff);

            Assert.True(guard.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));
            Assert.True(guard.GatedOff);

            io.Deliver = false;   // a gate-on that does not arrive leaves the gate off
            Assert.False(guard.SendCol03(Report(0xFF, 0x05, 0x02, 0x01)));
            Assert.True(guard.GatedOff);

            io.Deliver = true;
            guard.SendCol03(Report(0xFF, 0x05, 0x04, 0x01));   // a page set is not the gate
            Assert.True(guard.GatedOff);
            Assert.True(guard.SendCol03(Report(0xFF, 0x05, 0x02, 0x01)));
            Assert.False(guard.GatedOff);
        }

        [Theory]
        [InlineData("col03", "FF0300")]
        [InlineData("col03", "FF0303")]
        [InlineData("col03", "FF0304")]
        [InlineData("col03", "FF050200")]
        [InlineData("col01", "01F8090601000000")]
        [InlineData("col03", "FF010200000000000000000000000000000000000000000000000001")]
        [InlineData("col03", "FF010300000000000000000000000000000001")]
        [InlineData("col01", "01F8090D01000001")]
        public void A_raw_report_that_writes_a_persistent_setting_needs_allowPersistent(string ch, string hex)
        {
            var step = new Step { Type = StepType.Set, Id = "raw", Output = "raw", Ch = ch, Hex = hex };
            var ex = Assert.Throws<ArgumentException>(() => OutputCommands.Validate(step));
            Assert.Contains("allowPersistent", ex.Message);

            step.AllowPersistent = true;
            OutputCommands.Validate(step);

            var io = new GatedTransport();
            step.AllowPersistent = null;
            Assert.Throws<ArgumentException>(() => new OutputCommands(io).Set(step));
            Assert.Empty(io.Writes);
        }

        [Fact]
        public void Ordinary_raw_reports_need_no_flag()
        {
            OutputCommands.Validate(new Step { Type = StepType.Set, Id = "r", Output = "raw", Ch = "col03", Hex = "FF0802" });
            OutputCommands.Validate(new Step { Type = StepType.Set, Id = "r", Output = "raw", Ch = "col03", Hex = "FF050401" });
            // Button LED reports with the save byte at 0, and the reload of saved colors.
            OutputCommands.Validate(new Step { Type = StepType.Set, Id = "r", Output = "raw", Ch = "col03", Hex = "FF010200000000000000000000000000000000000000000000000000" });
            OutputCommands.Validate(new Step { Type = StepType.Set, Id = "r", Output = "raw", Ch = "col03", Hex = "FF010300000000000000000000000000000000" });
            OutputCommands.Validate(new Step { Type = StepType.Set, Id = "r", Output = "raw", Ch = "col01", Hex = "01F8090D02000000" });
        }

        [Fact]
        public void A_scenario_cannot_send_a_persistent_raw_report_by_accident()
        {
            var ex = Assert.Throws<ScenarioException>(() => Scenario.Parse(
                "{\"id\":\"x\",\"title\":\"x\",\"mode\":\"standalone\",\"steps\":[{\"type\":\"set\",\"id\":\"r\",\"output\":\"raw\",\"ch\":\"col03\",\"hex\":\"FF0304\"}]}"));
            Assert.Contains(ex.Errors, e => e.Contains("factory reset"));
        }

        [Fact]
        public void Display_ownership_the_lab_took_is_handed_back()
        {
            var io = new GatedTransport();
            var outputs = new OutputCommands(io);
            Assert.True(outputs.ReleaseDisplay());
            Assert.Empty(io.Writes);   // never taken, nothing to give back

            outputs.Set(new Step { Type = StepType.Set, Id = "own", Output = "displayOwnership", Host = true });
            Assert.True(outputs.HostOwnsDisplay);
            Assert.True(outputs.ReleaseDisplay());
            Assert.False(outputs.HostOwnsDisplay);
            Assert.Equal(new byte[] { 0x01, 0xF8, 0x09, 0x01, 0x18, 0x01, 0x00, 0x00 }, io.Writes.Last());
        }

        [Fact]
        public void A_wheel_change_turns_a_gate_the_lab_left_off_back_on()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));
            rig.OnWheelChanged();
            Assert.Equal("FF050201", io.Log.Last());
        }

        [Fact]
        public void Nothing_is_sent_when_the_gate_was_never_turned_off_or_the_base_is_gone()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            rig.OnWheelChanged();
            Assert.Empty(io.Log);

            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));
            io.Connected = false;
            rig.OnWheelChanged();
            Assert.DoesNotContain("FF050201", io.Log);
        }

        [Fact]
        public async Task Ending_a_session_blanks_what_was_lit_hands_the_display_back_and_turns_the_gate_on()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            var lit = rig.SetAsync(new Step { Type = StepType.Set, Id = "rev", Output = "revLeds", Color = "#FF0000", Count = 9 }, CancellationToken.None);
            var own = rig.SetAsync(new Step { Type = StepType.Set, Id = "own", Output = "displayOwnership", Host = true }, CancellationToken.None);
            rig.Tick(connected: true);
            rig.Tick(connected: true);
            Assert.True((await lit).Ok);
            Assert.True((await own).Ok);
            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));   // an interrupted gate cycle
            io.Log.Clear();

            Assert.True(await EndWhileTicking(rig));

            // Rev LEDs blanked, the 7-segment handed back, then the gate-on.
            Assert.Equal(new[] { "FF010000", "01F80901", "FF050201" }, io.Log);
            Assert.False(rig.Gate.GatedOff);
        }

        [Fact]
        public async Task Ending_lets_go_of_a_lent_connection_and_sends_nothing_more()
        {
            var io = new RigTransport();
            var wheelbase = new FanatecWheelbase(io, new NoBus(), () => 0);
            var rig = new LabRig(_ => { });
            rig.Attach(wheelbase);
            Assert.True(await EndWhileTicking(rig));

            // The owner keeps using the connection: a later gate-off of its
            // own, more ticks. None of it is the lab's business any more.
            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));
            io.Log.Clear();
            rig.Tick(connected: true);
            Assert.True(rig.End());   // ending twice is harmless
            Assert.Empty(io.Log);
            Assert.True(io.Connected);   // the rig never closes what it was lent
        }

        [Fact]
        public void Ending_cancels_steps_still_queued_and_does_not_wait_for_a_rig_that_was_never_attached()
        {
            var rig = new LabRig(_ => { });
            var queued = rig.BlankAsync("all", CancellationToken.None);
            Assert.True(rig.End(timeoutMs: 60000));
            Assert.True(queued.IsCanceled);
        }

        [Fact]
        public void Ending_reports_a_hardware_thread_that_never_answered()
        {
            var rig = Attached(new RigTransport());
            Assert.False(rig.End(timeoutMs: 50));
        }

        [Fact]
        public async Task A_host_job_runs_on_the_hardware_thread_in_turn_until_it_gives_a_result()
        {
            var rig = Attached(new RigTransport());
            var seen = new List<bool>();
            var job = rig.RunAsync(connected =>
            {
                seen.Add(connected);
                return seen.Count < 3 ? null : StepResult.Success("done");
            }, CancellationToken.None, timeoutMs: 60000);

            rig.Tick(connected: false);
            rig.Tick(connected: true);
            Assert.False(job.IsCompleted);
            rig.Tick(connected: true);
            Assert.Equal("done", (await job).Detail);
            Assert.Equal(new[] { false, true, true }, seen);
        }

        [Fact]
        public async Task A_step_in_progress_fails_when_the_owner_reports_an_error()
        {
            var rig = Attached(new RigTransport());
            var job = rig.RunAsync(_ => null, CancellationToken.None, timeoutMs: 60000);
            rig.Tick(connected: true);
            rig.FailCurrent("the connection threw");
            var result = await job;
            Assert.False(result.Ok);
            Assert.Equal("the connection threw", result.Error);
        }

        private static LabRig Attached(RigTransport io)
        {
            var rig = new LabRig(_ => { });
            rig.Attach(new FanatecWheelbase(io, new NoBus(), () => 0));
            return rig;
        }

        /// <summary>Ends the rig from another thread, as a session does, while this one ticks as the hardware thread.</summary>
        private static async Task<bool> EndWhileTicking(LabRig rig)
        {
            var end = Task.Run(() => rig.End(timeoutMs: 60000));
            while (!end.IsCompleted)
            {
                rig.Tick(connected: true);
                await Task.Delay(1);
            }
            return await end;
        }

        private static byte[] Report(params byte[] head)
        {
            var b = new byte[64];
            Array.Copy(head, b, head.Length);
            return b;
        }

        private sealed class FlakyTransport : IDeviceTransport
        {
            public bool Deliver = true;
            public bool IsConnected => true;
            public bool SendCol03(byte[] data) => Deliver;
            public bool SendCol01(byte[] data) => Deliver;
            public IReportStream IdentityReports => FakeReportStream.Empty;
            public IReportStream ItmReports => FakeReportStream.Empty;
            public IReportStream SrmReports => FakeReportStream.Empty;
            public IReportStream TuningReports => FakeReportStream.Empty;
            public int Col03MaxInputReportLength => 64;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col01MaxInputReportLength => 34;
            public IDisposable BeginBatch() => new NoOp();
            private sealed class NoOp : IDisposable { public void Dispose() { } }
        }
    }
}
