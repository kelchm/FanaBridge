using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Transport;
using FanaBridge.HardwareLab.Rig;
using FanaBridge.HardwareLab.Scenarios;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Tools.HardwareLab.Rig
{
    /// <summary>
    /// What keeps the lab from leaving the hardware worse than it found it: a
    /// disabled base can always be found again, the persistent ITM gate is
    /// never left off by the lab, raw reports cannot write persistent settings
    /// by accident, display ownership goes back, and an ambiguous device is
    /// never picked.
    /// </summary>
    public class HardwareSafetyTests : IDisposable
    {
        private readonly string _recoveryFile =
            Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N"), "disabled-device.txt");
        private readonly string _savedPath = DeviceRecovery.FilePath;

        public HardwareSafetyTests() { DeviceRecovery.FilePath = _recoveryFile; }

        public void Dispose()
        {
            DeviceRecovery.FilePath = _savedPath;
            try { Directory.Delete(Path.GetDirectoryName(_recoveryFile)!, recursive: true); } catch { }
        }

        private const string Base = @"USB\VID_0EB7&PID_0020";

        [Fact]
        public void A_disabled_device_is_remembered_outside_the_session_until_it_is_enabled()
        {
            Assert.Null(DeviceRecovery.Pending());
            DeviceRecovery.Record(Base + @"\ABC123");
            Assert.Equal(Base + @"\ABC123", DeviceRecovery.Pending());

            string text = DeviceRecovery.FailureText(Base + @"\ABC123", "pnputil exited with 5");
            Assert.Contains("pnputil /enable-device \"" + Base + "\\ABC123\"", text);

            DeviceRecovery.Clear();
            Assert.Null(DeviceRecovery.Pending());
        }

        [Fact]
        public void The_base_is_picked_only_when_exactly_one_working_device_matches()
        {
            var one = new List<(string, int)> { (Base + @"\A1", 0), (Base + @"&MI_00\7&1", 0), (@"USB\VID_0EB7&PID_0E03\X", 0) };
            Assert.Equal(Base + @"\A1", SoftwareActions.PickInstanceId(one, Base, requireWorking: true, out _));

            var two = new List<(string, int)> { (Base + @"\A1", 0), (Base + @"\B2", 0) };
            Assert.Null(SoftwareActions.PickInstanceId(two, Base, requireWorking: true, out string why));
            Assert.Contains("more than one", why);

            var broken = new List<(string, int)> { (Base + @"\A1", 22) };
            Assert.Null(SoftwareActions.PickInstanceId(broken, Base, requireWorking: true, out why));
            Assert.Contains("not working", why);
            // Enabling is exactly for a device that is not working.
            Assert.Equal(Base + @"\A1", SoftwareActions.PickInstanceId(broken, Base, requireWorking: false, out _));
        }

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
        public void Disconnecting_turns_a_gate_the_lab_left_off_back_on_before_the_handles_close()
        {
            var io = new RigTransport();
            var rig = new StandaloneRig(_ => { }, new FanatecWheelbase(io, new NoBus(), () => 0));
            Assert.True(rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));   // an interrupted gate cycle

            Assert.True(rig.DisconnectNow().Ok);
            int gateOn = io.Log.IndexOf("FF050201");
            Assert.True(gateOn >= 0, "no gate-on was sent");
            Assert.True(gateOn < io.Log.IndexOf("disconnect"), "the gate-on came after the handles closed");
            Assert.False(rig.Gate.GatedOff);
        }

        [Fact]
        public void A_wheel_change_turns_a_gate_the_lab_left_off_back_on()
        {
            var io = new RigTransport();
            var rig = new StandaloneRig(_ => { }, new FanatecWheelbase(io, new NoBus(), () => 0));
            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));
            rig.OnWheelChanged();
            Assert.Equal("FF050201", io.Log.Last());
        }

        [Fact]
        public void Nothing_is_sent_when_the_gate_was_never_turned_off_or_the_base_is_gone()
        {
            var io = new RigTransport();
            var rig = new StandaloneRig(_ => { }, new FanatecWheelbase(io, new NoBus(), () => 0));
            rig.OnWheelChanged();
            Assert.Empty(io.Log);

            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));
            io.Connected = false;
            rig.OnWheelChanged();
            Assert.DoesNotContain("FF050201", io.Log);
        }

        private static Step Rumble(int level) =>
            new Step { Type = StepType.Set, Id = "on", Output = "rumble", Levels = new List<int> { level, level } };

        private const string RumbleOn = "01F8090103FFFF00";
        private const string RumbleOff = "01F8090103000000";

        [Fact]
        public void A_motor_left_running_behind_closed_handles_is_stopped_on_the_way_out()
        {
            var io = new RigTransport();
            var rig = new StandaloneRig(_ => { }, new FanatecWheelbase(io, new OneBase(), () => 0));
            Assert.True(rig.DoSet(Rumble(255)).Ok);
            Assert.True(rig.DisconnectNow().Ok);

            rig.Cleanup();

            Assert.Equal(RumbleOff, io.Col01.Last());
            Assert.True(io.Log.LastIndexOf("01F80901") > io.Log.LastIndexOf("disconnect"), "the stop came before the handles reopened");
        }

        [Fact]
        public void A_motor_left_running_when_the_link_dropped_is_stopped_on_the_way_out()
        {
            var io = new RigTransport();
            var rig = new StandaloneRig(_ => { }, new FanatecWheelbase(io, new OneBase(), () => 0));
            Assert.True(rig.DoSet(Rumble(255)).Ok);
            io.Connected = false;   // not the lab's doing

            rig.Cleanup();

            Assert.Equal(RumbleOff, io.Col01.Last());
        }

        [Fact]
        public void A_stop_that_was_not_delivered_is_tried_again_on_the_way_out_and_reported_if_it_never_lands()
        {
            var io = new RigTransport();
            var log = new List<string>();
            var rig = new StandaloneRig(log.Add, new FanatecWheelbase(io, new OneBase(), () => 0));
            Assert.True(rig.DoSet(Rumble(255)).Ok);

            io.RefuseCol01 = true;
            Assert.False(rig.DoBlank("rumble").Ok);   // the motor is still running
            rig.Cleanup();
            Assert.Contains(log, line => line.Contains("MAY STILL BE RUNNING"));

            io.RefuseCol01 = false;
            log.Clear();
            rig.Cleanup();
            Assert.Equal(RumbleOff, io.Col01.Last());
            Assert.DoesNotContain(log, line => line.Contains("MAY STILL BE RUNNING"));
        }

        [Fact]
        public void A_timed_rumble_step_starts_and_stops_the_motors_within_the_one_step()
        {
            var io = new RigTransport();
            var rig = new StandaloneRig(_ => { }, new FanatecWheelbase(io, new OneBase(), () => 0));
            var step = Rumble(255);
            step.Ms = 100;
            var job = new StandaloneRig.RumblePulseJob(step);

            Assert.Null(job.Tick(rig, connected: true));
            Assert.Equal(RumbleOn, io.Col01.Last());
            System.Threading.Thread.Sleep(150);
            Assert.True(job.Tick(rig, connected: true)!.Ok);

            Assert.Equal(RumbleOff, io.Col01.Last());
            Assert.False(rig.MotorMayBeRunning);
        }

        [Fact]
        public void A_timed_rumble_step_that_is_cancelled_stops_the_motors()
        {
            var io = new RigTransport();
            var rig = new StandaloneRig(_ => { }, new FanatecWheelbase(io, new OneBase(), () => 0));
            var step = Rumble(255);
            step.Ms = 60000;
            var job = new StandaloneRig.RumblePulseJob(step);
            job.Tick(rig, connected: true);

            job.Abandon(rig, connected: true);

            Assert.Equal(RumbleOff, io.Col01.Last());
        }

        [Fact]
        public void A_stop_that_never_lands_is_still_known_after_the_session_ends()
        {
            var io = new RigTransport();
            var rig = new StandaloneRig(_ => { }, new FanatecWheelbase(io, new OneBase(), () => 0));
            rig.DoSet(Rumble(255));
            io.RefuseCol01 = true;

            var failed = rig.DoBlank("rumble");
            rig.Cleanup();

            Assert.Contains("switch the base off", failed.Error);
            Assert.True(rig.MotorMayBeRunning);
        }

        [Fact]
        public void Closed_handles_stay_closed_on_the_way_out_when_no_motor_was_started()
        {
            var io = new RigTransport();
            var rig = new StandaloneRig(_ => { }, new FanatecWheelbase(io, new OneBase(), () => 0));
            Assert.True(rig.DisconnectNow().Ok);

            rig.Cleanup();

            Assert.Equal("disconnect", io.Log.Last());
            Assert.Empty(io.Col01);
        }

        private sealed class NoBus : IHidBusEnumerator
        {
            public IReadOnlyList<HidDeviceInfo> GetDevices(ushort vendorId) => Array.Empty<HidDeviceInfo>();
        }

        private sealed class OneBase : IHidBusEnumerator
        {
            public IReadOnlyList<HidDeviceInfo> GetDevices(ushort vendorId) =>
                new[] { new HidDeviceInfo(0x0020, 64, 64, "Base") };
        }

        /// <summary>A connected transport that logs each send (its first four bytes) and each disconnect, in order.</summary>
        private sealed class RigTransport : IConnectableTransport
        {
            public bool Connected = true;
            public readonly List<string> Log = new List<string>();

            public bool Connect(int productId) => Connected = true;
            public void Disconnect() { Log.Add("disconnect"); Connected = false; }
            public void Dispose() { }
            public bool IsConnected => Connected;
            public bool IsDevicePresent => Connected;
            public FanatecTransport.TransportConnectStatus LastConnectStatus => FanatecTransport.TransportConnectStatus.Connected;

            public bool SendCol03(byte[] data)
            {
                Log.Add(BitConverter.ToString(data, 0, 4).Replace("-", ""));
                return Connected;
            }

            /// <summary>Every col01 report that was delivered, whole.</summary>
            public readonly List<string> Col01 = new List<string>();
            public bool RefuseCol01;

            public bool SendCol01(byte[] data)
            {
                Log.Add(BitConverter.ToString(data, 0, 4).Replace("-", ""));
                if (!Connected || RefuseCol01) return false;
                Col01.Add(BitConverter.ToString(data).Replace("-", ""));
                return true;
            }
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
