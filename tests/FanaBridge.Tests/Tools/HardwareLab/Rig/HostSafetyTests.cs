using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Core.Devices;
using FanaBridge.HardwareLab.Host;
using FanaBridge.HardwareLab.Rig;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Rig;
using FanaBridge.Lab.Scenarios;
using FanaBridge.Tests.Lab.Hosting;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Tools.HardwareLab.Rig
{
    /// <summary>
    /// What keeps the developer exe from leaving the hardware worse than it
    /// found it, in the parts only it has: a disabled base can always be found
    /// again, an ambiguous device is never picked, and the lab's own
    /// connection is not closed with the ITM gate left off or the base left
    /// lit, however the session ended.
    /// </summary>
    public class HostSafetyTests : IDisposable
    {
        private readonly string _recoveryFile =
            Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N"), "disabled-device.txt");
        private readonly string _savedPath = DeviceRecovery.FilePath;

        public HostSafetyTests() { DeviceRecovery.FilePath = _recoveryFile; }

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
        public void Disconnecting_turns_a_gate_the_lab_left_off_back_on_before_the_handles_close()
        {
            var io = new RigTransport();
            var connection = new StandaloneConnection(_ => { }, new FanatecWheelbase(io, new NoBus(), () => 0));
            Assert.True(connection.LabRig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));   // an interrupted gate cycle

            Assert.True(connection.DisconnectNow().Ok);
            int gateOn = io.Log.IndexOf("FF050201");
            Assert.True(gateOn >= 0, "no gate-on was sent");
            Assert.True(gateOn < io.Log.IndexOf("disconnect"), "the gate-on came after the handles closed");
            Assert.False(connection.LabRig.Gate.GatedOff);
        }

        private const string Json =
            "{\"id\":\"s\",\"title\":\"T\",\"mode\":\"standalone\",\"steps\":[{\"type\":\"instruct\",\"id\":\"end\",\"text\":\"Done\"}]}";

        private static readonly string[] ExitRules = { "FF010000", "01F80901", "FF050201" };

        /// <summary>
        /// A session on the EXE's own connection, with its rig thread running
        /// around a fake transport: rev LEDs lit, the 7-segment taken, and a
        /// gate cycle interrupted, so every exit rule has something to do.
        /// </summary>
        private async Task<(LabSession Session, StandaloneConnection Connection, RigTransport Io)> LitSession(int stopTimeoutMs, Func<long>? clock = null)
        {
            var io = new RigTransport();
            var connection = new StandaloneConnection(_ => { }, () => new FanatecWheelbase(io, new OneBaseBus(), clock ?? (() => 0))) { StopTimeoutMs = stopTimeoutMs };
            string root = Path.GetDirectoryName(_recoveryFile)!;
            var host = new FakeLabHost(root) { Rig = connection.LabRig, OnDispose = connection.Dispose };
            connection.Start();
            var session = LabSession.Start(Scenario.Parse(Json), host, "", _ => { });

            var rig = connection.LabRig;
            Assert.True((await rig.SetAsync(new Step { Type = StepType.Set, Id = "rev", Output = "revLeds", Color = "#FF0000", Count = 9 }, CancellationToken.None)).Ok);
            Assert.True((await rig.SetAsync(new Step { Type = StepType.Set, Id = "own", Output = "displayOwnership", Host = true }, CancellationToken.None)).Ok);
            Assert.True((await rig.RunAsync(_ => rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)) ? StepResult.Success() : StepResult.Failure("not sent"),
                CancellationToken.None, timeoutMs: 60000)).Ok);
            return (session, connection, io);
        }

        private static bool WaitForClose(RigTransport io, int from) =>
            SpinWait.SpinUntil(() => io.Sent().Skip(from).Contains("disconnect"), 10000);

        [Fact]
        public async Task Ending_a_session_runs_the_exit_rules_on_the_rig_thread_and_then_closes_the_base()
        {
            var (session, connection, io) = await LitSession(stopTimeoutMs: 10000);
            await Task.Delay(100);   // the rig thread is idle, between ticks
            int before = io.Sent().Length;

            session.Dispose();

            // Dispose waited for the rig thread, which ran the exit rules and
            // only then closed the base.
            Assert.False(connection.StillStopping);
            Assert.Equal(ExitRules.Concat(new[] { "disconnect" }), io.Sent().Skip(before));
            Assert.Null(ExeHostSession.ProblemFor(null, connection.StillStopping));
        }

        [Fact]
        public async Task A_step_that_outlasts_the_end_of_the_session_is_still_followed_by_the_exit_rules_before_the_base_is_closed()
        {
            // The wheelbase's clock jumps a minute at every reading, so the
            // identity keep-alive is due each time the connection is serviced.
            // Had the rig thread serviced it once more between the stop and
            // the exit rules, a keep-alive would show between them below.
            long now = 0;
            var (session, connection, io) = await LitSession(stopTimeoutMs: 50, clock: () => Interlocked.Add(ref now, 60000));
            using (var started = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                // A step the rig thread cannot be hurried through, as a raw
                // step with waits between its reports is.
                var inFlight = connection.LabRig.RunAsync(_ =>
                {
                    started.Set();
                    release.Wait();
                    return StepResult.Success();
                }, CancellationToken.None, timeoutMs: 60000);
                int before;
                try
                {
                    Assert.True(started.Wait(10000));
                    before = io.Sent().Length;

                    session.Dispose();   // gives up waiting for the rig thread after 50 ms

                    Assert.True(connection.StillStopping);
                    Assert.True(inFlight.IsCanceled, "the step in flight was left waiting");
                    Assert.True(connection.LabRig.BlankAsync("all", CancellationToken.None).IsCanceled, "the rig still took work");
                    Assert.Equal(before, io.Sent().Length);   // not tidied yet, and not closed over the step's head
                    Assert.Equal("The lab is still finishing a step", ExeHostSession.ProblemFor(null, connection.StillStopping)!.Title);

                    // The program cannot exit under the rig thread now, and
                    // another session cannot open the base over it.
                    Assert.True(connection.HoldsProgramOpen, "the program could exit before the rig thread had tidied up");
                    Assert.Throws<InvalidOperationException>(() => ExeHost.WaitForLastSession(connection, timeoutMs: 50));
                }
                finally
                {
                    release.Set();   // the step ends, whatever was found above
                }

                Assert.True(WaitForClose(io, before), "the base was never closed");
                ExeHost.WaitForLastSession(connection, timeoutMs: 10000);   // the next session may start now
                Assert.False(connection.StillStopping);
                Assert.True(SpinWait.SpinUntil(() => !connection.HoldsProgramOpen, 10000), "the program was still held open after the base was closed");
                // Blanked, the 7-segment handed back and the gate turned on,
                // all before the handles closed, and nothing else on the way:
                // the rig thread went straight from the step to the rules.
                Assert.Equal(ExitRules.Concat(new[] { "disconnect" }), io.Sent().Skip(before));
                Assert.False(connection.LabRig.Gate!.GatedOff);
            }
        }

        [Fact]
        public async Task A_step_that_never_ends_does_not_hold_the_program_open_for_ever()
        {
            var (session, connection, io) = await LitSession(stopTimeoutMs: 50);
            connection.HoldOpenMs = 200;
            using (var started = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                // As a write to the base that does not return.
                var stuck = connection.LabRig.RunAsync(_ =>
                {
                    started.Set();
                    release.Wait();
                    return StepResult.Success();
                }, CancellationToken.None, timeoutMs: 60000);
                int before = io.Sent().Length;
                try
                {
                    Assert.True(started.Wait(10000));
                    session.Dispose();
                    Assert.True(connection.HoldsProgramOpen);

                    // Held open for a while, then let go, with the rig thread
                    // still where it was.
                    Assert.True(SpinWait.SpinUntil(() => !connection.HoldsProgramOpen, 10000), "the program would never exit");
                    Assert.True(connection.StillStopping);
                    Assert.True(stuck.IsCanceled);
                }
                finally
                {
                    release.Set();
                }
                Assert.True(WaitForClose(io, before), "the base was never closed");
            }
        }

        [Fact]
        public void A_base_that_is_still_disabled_is_what_the_person_is_told_about_first()
        {
            var both = ExeHostSession.ProblemFor("Run pnputil.", stillStopping: true)!;
            Assert.Equal("The base is still disabled", both.Title);
            Assert.StartsWith("Run pnputil.", both.Message);
            Assert.Contains("still running on the base", both.Message);   // and the step still finishing is said too
            Assert.Equal("Run pnputil.", ExeHostSession.ProblemFor("Run pnputil.", stillStopping: false)!.Message);
        }

        [Fact]
        public void A_rig_thread_that_cannot_start_leaves_no_step_waiting_and_takes_no_more_work()
        {
            var connection = new StandaloneConnection(_ => { }, () => throw new InvalidOperationException("no HID access"));
            var queued = connection.LabRig.BlankAsync("all", CancellationToken.None);
            connection.Start();

            Assert.True(connection.WaitUntilStopped(10000), "the rig thread never ended");
            Assert.True(queued.IsCanceled, "the step queued before the start failed was left waiting");
            Assert.True(connection.LabRig.BlankAsync("all", CancellationToken.None).IsCanceled);
            Assert.Contains("Could not start", connection.Status.Text);
            connection.Dispose();
            Assert.False(connection.StillStopping);
        }

        [Fact]
        public async Task Disconnecting_also_turns_back_on_a_gate_a_raw_step_turned_off()
        {
            var io = new RigTransport();
            var connection = new StandaloneConnection(_ => { }, new FanatecWheelbase(io, new NoBus(), () => 0));
            var off = connection.LabRig.SetAsync(
                new Step { Type = StepType.Set, Id = "off", Output = "raw", Ch = "col03", Hex = "FF 05 02 00", AllowPersistent = true }, CancellationToken.None);
            connection.LabRig.Tick(connected: true);
            Assert.True((await off).Ok);

            // Nothing can send the gate-on once the handles are closed, so it
            // goes out first, even though the scenario turned the gate off itself.
            Assert.True(connection.DisconnectNow().Ok);
            int gateOn = io.Log.IndexOf("FF050201");
            Assert.True(gateOn >= 0, "no gate-on was sent");
            Assert.True(gateOn < io.Log.IndexOf("disconnect"), "the gate-on came after the handles closed");
            Assert.False(connection.LabRig.GateLeftOff);
        }

        [Fact]
        public void A_gate_the_lab_could_not_turn_back_on_is_what_the_person_is_told()
        {
            var notice = ExeHostSession.ProblemFor(null, stillStopping: false, gateLeftOff: true)!;
            Assert.Equal("ITM was left switched off", notice.Title);
            Assert.Contains("until something switches it on again", notice.Message);
            Assert.Null(ExeHostSession.ProblemFor(null, stillStopping: false, gateLeftOff: false));
        }

        private static byte[] Report(params byte[] head)
        {
            var b = new byte[64];
            Array.Copy(head, b, head.Length);
            return b;
        }
    }
}
