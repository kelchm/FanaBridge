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
            rig.Tick(connected: true);
            Assert.Equal("FF050201", io.Log.Last());
        }

        [Fact]
        public async Task A_gate_off_a_raw_step_sent_is_left_alone_until_the_session_ends_and_undone_then()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            var off = rig.SetAsync(RawGate(on: false), CancellationToken.None);
            rig.Tick(connected: true);
            Assert.True((await off).Ok);
            Assert.Equal(new[] { "FF050200" }, io.Sent());
            Assert.True(rig.Gate!.GatedOff);

            // The scenario turned it off on purpose, so a wheel change does not undo it.
            rig.OnWheelChanged();
            rig.Tick(connected: true);
            Assert.Equal(new[] { "FF050200" }, io.Sent());

            // The end of the session does, however the session ends.
            rig.RunExitRules();
            Assert.Equal(new[] { "FF050200", "FF050201" }, io.Sent());
            Assert.False(rig.Gate.GatedOff);
        }

        [Fact]
        public async Task A_gate_a_raw_step_turned_back_on_is_not_sent_again_when_the_session_ends()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            var off = rig.SetAsync(RawGate(on: false), CancellationToken.None);
            rig.Tick(connected: true);
            await off;
            var on = rig.SetAsync(RawGate(on: true), CancellationToken.None);
            rig.Tick(connected: true);
            await on;

            rig.RunExitRules();
            Assert.Equal(new[] { "FF050200", "FF050201" }, io.Sent());
        }

        [Fact]
        public async Task A_gate_off_from_the_lifecycle_after_a_raw_one_is_undone_by_a_wheel_change_as_before()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            var off = rig.SetAsync(RawGate(on: false), CancellationToken.None);
            rig.Tick(connected: true);
            await off;

            // An interrupted gate cycle is not the scenario's doing, whatever a raw step sent earlier.
            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));
            rig.OnWheelChanged();
            rig.Tick(connected: true);
            Assert.Equal("FF050201", io.Sent().Last());
        }

        [Fact]
        public void The_ITM_step_starts_the_lifecycle_which_sends_its_cold_start()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            var page = rig.SetAsync(new Step { Type = StepType.Set, Id = "itm", Output = "itm", Page = 1 }, CancellationToken.None);

            // The step begins, and the cold start goes out over the ticks that follow.
            Assert.True(SpinWait.SpinUntil(() => { rig.Tick(connected: true); return io.Sent().Length >= 5; }, 5000),
                "the ITM step sent: " + string.Join(" ", io.Sent()));
            Assert.Equal(new[] { "FF050501", "FF050200", "FF020200", "FF050403", "FF050201" }, io.Sent().Take(5));
            Assert.False(page.IsCompleted);   // the fake base never answers, so the page is not confirmed
            rig.RunExitRules();
        }

        [Fact]
        public async Task An_ITM_step_stopped_twice_while_the_base_is_away_still_fails_when_it_returns()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            var page = rig.SetAsync(new Step { Type = StepType.Set, Id = "itm", Output = "itm", Page = 1 }, CancellationToken.None);
            rig.Tick(connected: true);   // the step begins and waits for its page

            // The wheel changes, then the base goes, before the step looks again.
            rig.OnWheelChanged();
            io.Connected = false;
            rig.ConnectionLost();
            rig.Tick(connected: false);
            Assert.False(page.IsCompleted);

            io.Connected = true;
            rig.Tick(connected: true);
            Assert.True(page.IsCompleted);
            var result = await page;
            Assert.False(result.Ok);
            Assert.Contains("stopped before the page was confirmed", result.Error);
        }

        [Fact]
        public async Task A_gate_on_from_a_raw_step_settles_a_gate_off_the_lifecycle_left()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));   // an interrupted gate cycle
            var on = rig.SetAsync(RawGate(on: true), CancellationToken.None);
            rig.Tick(connected: true);
            await on;

            rig.RunExitRules();
            Assert.Equal(new[] { "FF050200", "FF050201" }, io.Sent());   // one gate-on: the scenario's
        }

        [Fact]
        public async Task A_gate_report_with_a_value_nothing_documents_neither_settles_a_gate_off_nor_makes_one()
        {
            // A scenario cannot send one at all.
            var odd = new Step { Type = StepType.Set, Id = "odd", Output = "raw", Ch = "col03", Hex = "FF 05 02 02", AllowPersistent = true };
            Assert.Contains("neither 00", Assert.Throws<ArgumentException>(() => OutputCommands.Validate(odd)).Message);

            // And if one went out by another road, the guard would take it for neither.
            var io = new RigTransport();
            var rig = Attached(io);
            rig.Gate!.ForOutputs().SendCol03(Report(0xFF, 0x05, 0x02, 0x02));
            Assert.False(rig.Gate.GatedOff);   // no gate-on is owed for a gate-off that was never sent

            var off = rig.SetAsync(RawGate(on: false), CancellationToken.None);
            rig.Tick(connected: true);
            await off;
            rig.Gate.ForOutputs().SendCol03(Report(0xFF, 0x05, 0x02, 0x02));
            Assert.True(rig.Gate.GatedOff);    // and the one that is owed stays owed

            rig.RunExitRules();
            Assert.Equal("FF050201", io.Sent().Last());
        }

        [Fact]
        public async Task A_step_that_fails_under_the_rig_takes_its_ITM_lifecycle_with_it()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            var page = rig.SetAsync(new Step { Type = StepType.Set, Id = "itm", Output = "itm", Page = 1 }, CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => { rig.Tick(connected: true); return io.Sent().Length >= 5; }, 5000));

            rig.FailCurrent("the connection threw");
            Assert.False((await page).Ok);

            // Nothing more from a lifecycle that would otherwise keep retrying.
            int after = io.Sent().Length;
            Thread.Sleep(300);
            for (int i = 0; i < 20; i++) rig.Tick(connected: true);
            Assert.Equal(after, io.Sent().Length);
        }

        [Fact]
        public async Task Before_the_owner_closes_the_connection_a_gate_off_a_raw_step_sent_is_undone_too()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            var off = rig.SetAsync(RawGate(on: false), CancellationToken.None);
            rig.Tick(connected: true);
            await off;

            rig.ReleaseItm(connected: true);   // an ordinary release leaves it, as a wheel change does
            Assert.Equal(new[] { "FF050200" }, io.Sent());

            rig.ReleaseItmBeforeClosing(connected: true);   // the last moment it can be sent
            Assert.Equal(new[] { "FF050200", "FF050201" }, io.Sent());
            Assert.False(rig.GateLeftOff);
        }

        [Fact]
        public async Task A_gate_that_could_not_be_turned_back_on_is_reported()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            Assert.False(rig.GateLeftOff);
            var off = rig.SetAsync(RawGate(on: false), CancellationToken.None);
            rig.Tick(connected: true);
            await off;

            io.Connected = false;   // the base is gone when the session ends
            rig.RunExitRules();
            Assert.Equal(new[] { "FF050200" }, io.Sent());
            Assert.True(rig.GateLeftOff);
        }

        // ── An owner that has to close the connection without waiting ────

        [Fact]
        public async Task An_owner_that_cannot_wait_seals_the_rig_and_pays_the_gate_itself_once()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            var off = rig.SetAsync(RawGate(on: false), CancellationToken.None);
            rig.Tick(connected: true);
            await off;

            Assert.Equal(GateSettlement.TurnedBackOn, rig.SealAndSettleGate(waitMs: 0));
            Assert.Equal(new[] { "FF050200", "FF050201" }, io.Sent());
            Assert.False(rig.GateLeftOff);

            // The hardware thread gets to its exit rules later. The debt is
            // paid, and a sealed rig could not send it again if it were not.
            var late = rig.SetAsync(new Step { Type = StepType.Set, Id = "t", Output = "display", Text = "ABC" }, CancellationToken.None);
            rig.Tick(connected: true);
            rig.RunExitRules();
            Assert.True(late.IsCanceled);
            Assert.Equal(GateSettlement.TurnedBackOn, rig.SealAndSettleGate(waitMs: 0));
            Assert.Equal(new[] { "FF050200", "FF050201" }, io.Sent());
        }

        [Fact]
        public void A_sealed_rig_sends_nothing_from_any_of_its_paths()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            Assert.Equal(GateSettlement.NothingOwed, rig.SealAndSettleGate(waitMs: 0));

            Assert.False(rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));
            Assert.False(rig.Gate.SendCol01(new byte[8]));
            Assert.False(rig.Gate.ForOutputs().SendCol03(Report(0xFF, 0x01, 0x00)));
            Assert.False(rig.Gate.ForOutputs().SendCol01(new byte[8]));
            rig.OnWheelChanged();
            rig.Tick(connected: true);
            rig.RunExitRules();

            Assert.Empty(io.Sent());
            Assert.False(rig.GateLeftOff);
        }

        [Fact]
        public void A_rig_sealed_before_it_had_a_connection_never_sends_through_the_one_it_gets()
        {
            var io = new RigTransport();
            var rig = new LabRig(_ => { });
            Assert.Equal(GateSettlement.NothingOwed, rig.SealAndSettleGate(waitMs: 0));

            rig.Attach(new FanatecWheelbase(io, new NoBus(), () => 0));
            Assert.False(rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));
            rig.RunExitRules();

            Assert.Empty(io.Sent());
        }

        [Fact]
        public async Task Sealing_with_the_base_gone_leaves_the_gate_off_and_says_so()
        {
            var io = new RigTransport();
            var said = new List<string>();
            var rig = new LabRig(said.Add);
            rig.Attach(new FanatecWheelbase(io, new NoBus(), () => 0));
            var off = rig.SetAsync(RawGate(on: false), CancellationToken.None);
            rig.Tick(connected: true);
            await off;

            io.Connected = false;
            Assert.Equal(GateSettlement.LeftOff, rig.SealAndSettleGate(waitMs: 0));

            Assert.Equal(new[] { "FF050200" }, io.Sent());
            Assert.True(rig.GateLeftOff);
            Assert.Contains(said, line => line.Contains("could not be reached"));
        }

        // The hardware thread can have been let in with a gate-off and not
        // yet have reached the connection when the owner seals the rig: it
        // is stopped here before the connection's write lock, where nothing
        // but the guard itself orders the two. The owner's wait runs out. It
        // must not send its gate-on now, since the gate-off would land after
        // it and leave ITM off with the guard saying it is on.
        [Fact]
        public void A_gate_off_let_in_and_not_yet_written_when_the_seal_gives_up_is_not_overtaken_by_a_gate_on()
        {
            var io = new SlowTransport();
            var guard = new ItmGateGuard(io);
            var hardware = new Thread(() => guard.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));
            hardware.Start();
            Assert.True(io.Arrived.Wait(TimeSpan.FromSeconds(10)));

            Assert.Equal(SealOutcome.WriteStuck, guard.Seal(waitMs: 50));
            Assert.False(guard.SendGateOnAfterSeal());
            Assert.Empty(io.Sent());
            // Not said to be on while the gate-off can still land.
            Assert.True(guard.GatedOff);
            Assert.True(guard.IsSealed);

            io.Finish.Set();
            hardware.Join();

            Assert.Equal(new[] { "FF050200" }, io.Sent());
            Assert.True(guard.GatedOff);
            // Sealed all the same: nothing more goes through, the gate-on included.
            Assert.False(guard.SendCol03(Report(0xFF, 0x05, 0x02, 0x01)));
            Assert.Equal(new[] { "FF050200" }, io.Sent());
        }

        // The owner's word on the base is asked for with the guard's lock
        // held, after the check that a seal would have refused the report
        // at, and it can take time. A gate-off held there is past that
        // check and will be written. A seal that gives up waiting for the
        // lock must not find that nothing is owed.
        [Fact]
        public void A_gate_off_held_at_the_owners_word_on_the_base_when_the_seal_gives_up_is_already_on_its_way()
        {
            var io = new RigTransport();
            using (var asked = new ManualResetEventSlim())
            using (var answered = new ManualResetEventSlim())
            {
                var guard = new ItmGateGuard(io, () =>
                {
                    asked.Set();
                    answered.Wait(TimeSpan.FromSeconds(10));
                    return true;
                });
                var hardware = new Thread(() => guard.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));
                hardware.Start();
                Assert.True(asked.Wait(TimeSpan.FromSeconds(10)));

                Assert.Equal(SealOutcome.WriteStuck, guard.Seal(waitMs: 50));
                Assert.True(guard.GatedOff, "a gate-off that is about to be written was said not to be owed");
                Assert.Empty(io.Sent());

                answered.Set();
                hardware.Join();

                Assert.Equal(new[] { "FF050200" }, io.Sent());
                Assert.True(guard.GatedOff);
            }
        }

        // A gate-off that is then refused, by the owner's word on the base
        // or by a seal, was never sent: it is not left marked as on its way.
        [Fact]
        public void A_gate_off_that_is_refused_is_not_left_as_on_its_way()
        {
            var io = new RigTransport();
            using (var asked = new ManualResetEventSlim())
            using (var answered = new ManualResetEventSlim())
            {
                var guard = new ItmGateGuard(io, () =>
                {
                    asked.Set();
                    answered.Wait(TimeSpan.FromSeconds(10));
                    return false;   // not the session's base
                });
                var hardware = new Thread(() => guard.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));
                hardware.Start();
                Assert.True(asked.Wait(TimeSpan.FromSeconds(10)));
                Assert.True(guard.GatedOff);   // while it could still be let through

                answered.Set();
                hardware.Join();
                Assert.False(guard.GatedOff);

                Assert.Equal(SealOutcome.NothingOwed, guard.Seal(waitMs: 0));
                Assert.False(guard.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));
                Assert.False(guard.GatedOff);
                Assert.Empty(io.Sent());
            }
        }

        // With time to wait, the seal waits for the report that was let in,
        // and the owner's gate-on goes out behind it.
        [Fact]
        public void A_seal_that_outwaits_a_gate_off_being_written_turns_the_gate_back_on_behind_it()
        {
            var io = new SlowTransport();
            var guard = new ItmGateGuard(io);
            using (var settled = new ManualResetEventSlim())
            {
                var outcome = SealOutcome.NothingOwed;
                bool paid = false;
                var hardware = new Thread(() => guard.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));
                hardware.Start();
                Assert.True(io.Arrived.Wait(TimeSpan.FromSeconds(10)));

                var owner = new Thread(() =>
                {
                    outcome = guard.Seal(waitMs: 10000);
                    paid = outcome == SealOutcome.GateOwed && guard.SendGateOnAfterSeal();
                    settled.Set();
                });
                owner.Start();
                Assert.False(settled.Wait(300), "the seal did not wait for the report that had been let in");
                Assert.Empty(io.Sent());

                io.Finish.Set();
                Assert.True(settled.Wait(TimeSpan.FromSeconds(10)));
                hardware.Join();
                owner.Join();

                Assert.Equal(SealOutcome.GateOwed, outcome);
                Assert.True(paid);
                Assert.Equal(new[] { "FF050200", "FF050201" }, io.Sent());
                Assert.False(guard.GatedOff);
                Assert.False(guard.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));
            }
        }

        // The same through the rig, as an owner uses it: a wait that runs
        // out settles nothing and says so, and the gate is still the rig's
        // to report as off.
        [Fact]
        public void An_owner_whose_wait_runs_out_on_a_report_being_written_sends_nothing_and_says_what_that_means()
        {
            var io = new SlowTransport();
            var said = new List<string>();
            var rig = new LabRig(line => { lock (said) said.Add(line); });
            rig.Attach(new FanatecWheelbase(io, new NoBus(), () => 0));
            var off = rig.SetAsync(RawGate(on: false), CancellationToken.None);
            var hardware = new Thread(() => rig.Tick(connected: true));
            hardware.Start();
            Assert.True(io.Arrived.Wait(TimeSpan.FromSeconds(10)));

            Assert.Equal(GateSettlement.WriteStuck, rig.SealAndSettleGate(waitMs: 50));

            Assert.Empty(io.Sent());
            Assert.True(rig.GateLeftOff);
            lock (said) Assert.Contains(said, line => line.Contains("still being written") && line.Contains("no gate-on was sent"));

            io.Finish.Set();
            hardware.Join();
            Assert.True(off.IsCanceled);   // closed to work: the step's result was dropped
            // The hardware thread's exit rules reach nothing through a sealed rig.
            rig.RunExitRules();
            Assert.Equal(new[] { "FF050200" }, io.Sent());
            Assert.True(rig.GateLeftOff);

            // An owner that asks again once the report has landed can still settle it.
            Assert.Equal(GateSettlement.TurnedBackOn, rig.SealAndSettleGate(waitMs: 0));
            Assert.Equal(new[] { "FF050200", "FF050201" }, io.Sent());
            Assert.False(rig.GateLeftOff);
        }

        // A connection with a write lock, as the real one has. Its first send
        // is stopped before it takes that lock, until released: where a
        // report is once the guard has let it in and before the connection
        // has it.
        private sealed class SlowTransport : IConnectableTransport
        {
            private readonly object _writeLock = new object();
            private int _sends;
            private readonly List<string> _landed = new List<string>();
            public readonly ManualResetEventSlim Arrived = new ManualResetEventSlim();
            public readonly ManualResetEventSlim Finish = new ManualResetEventSlim();

            /// <summary>What has been written, in order.</summary>
            public string[] Sent()
            {
                lock (_landed) return _landed.ToArray();
            }

            public bool Connect(int productId) => true;
            public void Disconnect() { }
            public void Dispose() { }
            public bool IsConnected => true;
            public bool IsDevicePresent => true;
            public FanatecTransport.TransportConnectStatus LastConnectStatus => FanatecTransport.TransportConnectStatus.Connected;

            public bool SendCol03(byte[] data)
            {
                if (Interlocked.Increment(ref _sends) == 1)
                {
                    Arrived.Set();
                    Finish.Wait(TimeSpan.FromSeconds(10));
                }
                lock (_writeLock)
                {
                    lock (_landed) _landed.Add(BitConverter.ToString(data, 0, 4).Replace("-", ""));
                    return true;
                }
            }

            public bool SendCol01(byte[] data) => SendCol03(data);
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

        // ── Why the base could not be sent to ────────────────────────────

        // An owner that can say why its connection is not on the session's
        // base is asked when a step comes to send, and the step carries that
        // answer: the reason it failed for, not how things stand later.
        [Fact]
        public async Task A_step_that_cannot_reach_the_base_carries_the_reason_it_failed_for()
        {
            var io = new RigTransport();
            StepFailureKind? problem = null;
            var rig = new LabRig(_ => { });
            rig.Attach(new FanatecWheelbase(io, new NoBus(), () => 0), () => problem);

            problem = StepFailureKind.AnotherBase;
            var show = rig.SetAsync(new Step { Type = StepType.Set, Id = "t", Output = "display", Text = "ABC" }, CancellationToken.None);
            rig.Tick(connected: true);
            var another = await show;
            problem = null;   // its own base is back by the time anyone reads the result

            Assert.False(another.Ok);
            Assert.Equal(StepFailureKind.AnotherBase, another.Kind);
            Assert.Contains("not connected", another.Error);

            problem = StepFailureKind.BaseNotIdentified;
            var blank = rig.BlankAsync("all", CancellationToken.None);
            rig.Tick(connected: true);
            Assert.Equal(StepFailureKind.BaseNotIdentified, (await blank).Kind);

            // Not connected at all is the connection's own word, whatever the owner says.
            problem = null;
            io.Connected = false;
            var gone = rig.SetAsync(new Step { Type = StepType.Set, Id = "u", Output = "display", Text = "ABC" }, CancellationToken.None);
            rig.Tick(connected: false);
            Assert.Equal(StepFailureKind.BaseNotConnected, (await gone).Kind);
            Assert.Empty(io.Sent());
        }

        // ── A connection that comes back as a different base ─────────────

        [Fact]
        public async Task While_the_owner_says_the_base_is_not_the_sessions_nothing_is_sent_to_it()
        {
            var io = new RigTransport();
            bool sameBase = true;
            var rig = new LabRig(_ => { });
            rig.Attach(new FanatecWheelbase(io, new NoBus(), () => 0), () => sameBase);
            var off = rig.SetAsync(RawGate(on: false), CancellationToken.None);
            rig.Tick(connected: true);
            Assert.True((await off).Ok);

            // The owner's connection is now on another base.
            sameBase = false;
            var show = rig.SetAsync(new Step { Type = StepType.Set, Id = "t", Output = "display", Text = "ABC" }, CancellationToken.None);
            rig.Tick(connected: true);
            var failed = await show;
            Assert.False(failed.Ok);
            Assert.Contains("not connected", failed.Error);

            var blank = rig.BlankAsync("all", CancellationToken.None);
            rig.Tick(connected: true);
            Assert.False((await blank).Ok);
            rig.OnWheelChanged();
            rig.Tick(connected: true);
            Assert.False(rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x01)));

            // Not even the exit rules: the gate-off is on the other base, and stays the person's to hear about.
            rig.RunExitRules();
            Assert.Equal(new[] { "FF050200" }, io.Sent());
            Assert.True(rig.GateLeftOff);
        }

        [Fact]
        public async Task When_the_sessions_own_base_is_back_the_session_carries_on_and_tidies_up_on_it()
        {
            var io = new RigTransport();
            bool sameBase = true;
            var rig = new LabRig(_ => { });
            rig.Attach(new FanatecWheelbase(io, new NoBus(), () => 0), () => sameBase);
            var off = rig.SetAsync(RawGate(on: false), CancellationToken.None);
            rig.Tick(connected: true);
            await off;

            sameBase = false;
            rig.Tick(connected: true);
            sameBase = true;
            rig.RunExitRules();

            Assert.Equal("FF050201", io.Sent().Last());
            Assert.False(rig.GateLeftOff);
        }

        private static Step RawGate(bool on) => new Step
        {
            Type = StepType.Set,
            Id = on ? "gate-on" : "gate-off",
            Output = "raw",
            Ch = "col03",
            Hex = on ? "FF 05 02 01" : "FF 05 02 00",
            AllowPersistent = true,
        };

        [Fact]
        public void Nothing_is_sent_when_the_gate_was_never_turned_off_or_the_base_is_gone()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            rig.OnWheelChanged();
            rig.Tick(connected: true);
            Assert.Empty(io.Log);

            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));
            io.Connected = false;
            rig.OnWheelChanged();
            rig.Tick(connected: true);   // the owner has not noticed yet; the connection itself says it is gone
            Assert.DoesNotContain("FF050201", io.Log);

            // Raised from another thread it waits for the tick, and there the
            // owner's word counts: it says the base cannot be reached.
            io.Connected = true;
            var elsewhere = new Thread(() => rig.OnWheelChanged());   // a thread of its own: waiting on a task can run it right here
            elsewhere.Start();
            elsewhere.Join();
            rig.Tick(connected: false);
            Assert.DoesNotContain("FF050201", io.Log);
        }

        [Fact]
        public void A_wheel_change_on_the_hardware_thread_is_acted_on_at_once_ahead_of_whatever_is_sent_next()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));

            // As an owner servicing its own connection raises it: on the thread
            // that ticks the rig, in the middle of that servicing.
            rig.OnWheelChanged();
            Assert.Equal("FF050201", io.Log.Last());   // before the tick, so before the owner's next send

            int after = io.Log.Count;
            rig.Tick(connected: true);
            Assert.Equal(after, io.Log.Count);   // and not again at the tick
        }

        [Fact]
        public void A_step_whose_token_is_already_cancelled_is_never_run()
        {
            var rig = Attached(new RigTransport());
            bool ran = false;
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                var step = rig.RunAsync(_ => { ran = true; return StepResult.Success(); }, cts.Token, timeoutMs: 60000);
                Assert.True(step.IsCanceled);
                rig.Tick(connected: true);
                rig.Tick(connected: true);
                Assert.False(ran);
            }
        }

        [Fact]
        public async Task A_wheel_change_raised_from_another_thread_during_an_ITM_step_is_acted_on_only_at_the_tick()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            var page = rig.SetAsync(new Step { Type = StepType.Set, Id = "itm", Output = "itm", Page = 1 }, CancellationToken.None);
            rig.Tick(connected: true);   // the step begins: the ITM lifecycle starts
            rig.Tick(connected: true);
            Assert.False(page.IsCompleted, "the ITM step should still be waiting for the page");
            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));   // mid gate cycle
            var before = io.Sent();

            // As a settings window saving a profile raises it: on its own
            // thread, while the hardware thread is between ticks of the step.
            // A thread of its own: a pool task could land on the very thread
            // that last ticked the rig.
            var elsewhere = new Thread(() => rig.OnWheelChanged());
            elsewhere.Start();
            elsewhere.Join();

            Assert.Equal(before, io.Sent());   // nothing sent from that thread
            Assert.True(rig.Gate.GatedOff);
            Assert.False(page.IsCompleted, "the ITM step was stopped from the thread that raised the change");

            rig.Tick(connected: true);

            // The tick acts on it before anything else: the gate-on, and
            // nothing more from a lifecycle that has been stopped.
            Assert.Equal(new[] { "FF050201" }, io.Sent().Skip(before.Length));
            Assert.False(rig.Gate.GatedOff);
            // The step ends, and says its page never went out.
            var ended = await page;
            Assert.False(ended.Ok);
            Assert.Contains("stopped before the page was confirmed", ended.Error);

            // Acted on once: a gate-off after it is not undone by a change
            // that was already dealt with.
            rig.Gate.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));
            int after = io.Sent().Length;
            rig.Tick(connected: true);
            Assert.Equal(after, io.Sent().Length);
            Assert.True(rig.Gate.GatedOff);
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

            rig.RunExitRules();

            // Rev LEDs blanked, the 7-segment handed back, then the gate-on.
            Assert.Equal(new[] { "FF010000", "01F80901", "FF050201" }, io.Log);
            Assert.False(rig.Gate.GatedOff);
        }

        [Fact]
        public void The_exit_rules_let_go_of_a_lent_connection_and_send_nothing_more()
        {
            var io = new RigTransport();
            var wheelbase = new FanatecWheelbase(io, new NoBus(), () => 0);
            var rig = new LabRig(_ => { });
            rig.Attach(wheelbase);
            rig.RunExitRules();

            // The owner keeps using the connection: a later gate-off of its
            // own, a wheel change, more ticks. None of it is the lab's
            // business any more.
            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));
            io.Log.Clear();
            rig.OnWheelChanged();
            rig.Tick(connected: true);
            rig.RunExitRules();   // running them twice is harmless
            Assert.Empty(io.Log);
            Assert.True(io.Connected);   // the rig never closes what it was lent
        }

        [Fact]
        public void The_exit_rules_do_nothing_for_a_rig_that_was_never_attached()
        {
            var rig = new LabRig(_ => { });
            var queued = rig.BlankAsync("all", CancellationToken.None);
            rig.RunExitRules();
            rig.RunExitRules();
            Assert.True(queued.IsCanceled);
            Assert.Throws<InvalidOperationException>(() => rig.Attach(new FanatecWheelbase(new RigTransport(), new NoBus(), () => 0)));
        }

        [Fact]
        public void The_exit_rules_run_only_when_the_owner_calls_them_and_not_on_a_tick_after_the_rig_is_closed_to_work()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            rig.SetAsync(new Step { Type = StepType.Set, Id = "rev", Output = "revLeds", Color = "#FF0000", Count = 9 }, CancellationToken.None);
            rig.Tick(connected: true);
            rig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00));
            io.Log.Clear();

            rig.CloseToWork();
            rig.Tick(connected: true);   // the owner has not stopped yet
            Assert.Empty(io.Log);

            rig.RunExitRules();
            Assert.Equal(new[] { "FF010000", "FF050201" }, io.Log);
        }

        [Fact]
        public async Task Closing_to_work_settles_the_step_in_progress_and_the_steps_queued_from_any_thread_without_a_tick()
        {
            var rig = Attached(new RigTransport());
            int runs = 0;
            var inProgress = rig.RunAsync(_ => { runs++; return null; }, CancellationToken.None, timeoutMs: 60000);
            var queued = rig.BlankAsync("all", CancellationToken.None);
            rig.Tick(connected: true);
            Assert.Equal(1, runs);
            Assert.False(inProgress.IsCompleted);

            // From the thread closing the session, with the hardware thread
            // not ticking at all: nothing may be left waiting on it.
            await Task.Run(() => rig.CloseToWork());

            Assert.True(inProgress.IsCanceled, "the step in progress was left waiting");
            Assert.True(queued.IsCanceled, "a queued step was left waiting");

            rig.Tick(connected: true);
            rig.Tick(connected: true);
            Assert.Equal(1, runs);   // a settled step is not run again
        }

        [Fact]
        public void New_work_is_refused_once_the_rig_is_closed_to_work()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            rig.CloseToWork();
            rig.CloseToWork();   // closing twice is harmless

            int runs = 0;
            var late = new[]
            {
                rig.SetAsync(new Step { Type = StepType.Set, Id = "rev", Output = "revLeds", Color = "#FF0000", Count = 9 }, CancellationToken.None),
                rig.BlankAsync("all", CancellationToken.None),
                rig.ReadIdentityAsync(new Step { Type = StepType.ReadIdentity, Id = "id" }, CancellationToken.None),
                rig.RunAsync(_ => { runs++; return StepResult.Success(); }, CancellationToken.None, timeoutMs: 60000),
            };
            Assert.All(late, t => Assert.True(t.IsCanceled, "work queued after closing must complete at once as cancelled"));

            rig.Tick(connected: true);
            Assert.Equal(0, runs);
            Assert.Empty(io.Log);
        }

        [Fact]
        public async Task A_step_the_hardware_thread_is_in_the_middle_of_when_the_rig_closes_runs_to_its_end_and_its_result_is_dropped()
        {
            var io = new RigTransport();
            var rig = Attached(io);
            using (var started = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var step = rig.RunAsync(_ =>
                {
                    started.Set();
                    release.Wait();
                    io.SendCol03(Report(0xAA, 0xBB, 0xCC, 0xDD));
                    return StepResult.Success("finished");
                }, CancellationToken.None, timeoutMs: 60000);
                var hardwareThread = Task.Run(() => rig.Tick(connected: true));
                try
                {
                    Assert.True(started.Wait(10000));

                    rig.CloseToWork();   // does not wait for the step
                    Assert.True(step.IsCanceled);
                    Assert.Empty(io.Sent());
                }
                finally
                {
                    release.Set();   // the step ends, whatever was found above
                }
                await hardwareThread;
                Assert.Equal(new[] { "AABBCCDD" }, io.Sent());   // the step still finished what it was sending
                Assert.True(step.IsCanceled);
            }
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
