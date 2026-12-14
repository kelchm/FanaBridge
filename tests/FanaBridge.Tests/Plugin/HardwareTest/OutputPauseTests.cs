using System;
using System.Linq;
using System.Threading;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Core.Tuning;
using FanaBridge.Diagnostics;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Plugin.HardwareTest
{
    /// <summary>
    /// While the base is lent to a hardware test, nothing of FanaBridge's own
    /// reaches it. One test per writer: the device frames (display, ITM, LEDs),
    /// the shared encoders that the settings page, the wizard, the tuning tab
    /// and SimHub's LED editor send through, the ITM page actions, and the
    /// debug report's probe.
    /// </summary>
    public class OutputPauseTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

        // CSLSWGT3 has a 7-segment display and no LEDs, so its frames put
        // display reports on col01 and nothing else.
        private const string Gt3 = "CSLSWGT3";

        [Fact]
        public void Lending_blanks_the_devices_as_plugin_shutdown_does_and_taking_back_repaints()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            string gear = Bench.Segments(bench.Wire.Sent()).Last();
            Assert.NotEqual(Bench.BlankSegments, gear);

            // What shutting the plugin down sends for this device, on a second bench.
            var reference = Bench.WithWheel(Gt3);
            var referenceDevice = reference.Device(Gt3);
            Bench.Frame(referenceDevice, "3");
            int before = reference.Wire.Count;
            referenceDevice.BlankOutput();
            var shutdown = reference.Wire.Since(before, bytes: 8);

            int mark = bench.Wire.Count;
            bench.Plugin.LendToHardwareTest();
            Assert.True(bench.Plugin.HardwareTestActive);
            Assert.Equal(shutdown, bench.Wire.Since(mark, bytes: 8).Take(shutdown.Length).ToArray());
            Assert.Equal(Bench.BlankSegments, Bench.Segments(bench.Wire.Sent()).Last());

            // Lent: frames come and go, the gear changes, and nothing is sent.
            mark = bench.Wire.Count;
            Bench.Frame(device, "4");
            Bench.Frame(device, "5");
            Assert.Empty(bench.Wire.Since(mark));

            bench.Plugin.TakeBackFromHardwareTest();
            Assert.False(bench.Plugin.HardwareTestActive);
            // The same gear as before the test is drawn again: nothing is assumed to still be showing.
            Bench.Frame(device, "3");
            Assert.Equal(gear, Bench.Segments(bench.Wire.Sent().Skip(mark)).Last());
        }

        [Fact]
        public void A_device_whose_wheel_goes_while_lent_does_not_send_its_stop()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            bench.Plugin.LendToHardwareTest();
            int mark = bench.Wire.Count;

            // The wheel comes off: outside a test this frame would blank the device.
            bench.Attach(Bench.Ff08(0x00));
            Bench.Frame(device, "3");

            Assert.Empty(bench.Wire.Since(mark));
        }

        [Fact]
        public void An_itm_device_stops_and_leaves_the_firmwares_replies_for_the_test()
        {
            var bench = Bench.WithHub("PHUB", "PBME");
            var device = bench.Device("PHUB", "PBME", new FakeLedModuleHost());
            for (int i = 0; i < 5; i++) Bench.Frame(device);
            Assert.Contains(bench.Wire.Sent(), r => r.Channel == "col03" && r.Hex.StartsWith("FF05", StringComparison.Ordinal));

            bench.Plugin.LendToHardwareTest();
            int mark = bench.Wire.Count;

            // The firmware pushes an ITM report during the test. FanaBridge's
            // device must not take it: the test reads it.
            bench.Wire.Itm.Enqueue(new byte[64].With(0xFF, 0x05, 0x01));
            bench.ServiceConnection();
            for (int i = 0; i < 5; i++) Bench.Frame(device);
            bench.Plugin.RequestItmNextPage();
            bench.Plugin.RequestItmPage(ItmPage.LapTimes);

            Assert.Empty(bench.Wire.Since(mark));
            int forTheTest = 0;
            bench.Wheelbase.DrainItmReports(_ => forTheTest++);
            Assert.Equal(1, forTheTest);
        }

        [Fact]
        public void Replies_to_fanabridges_own_itm_traffic_do_not_reach_the_test_and_the_tests_do_not_reach_fanabridge()
        {
            var bench = Bench.WithHub("PHUB", "PBME");

            // Read off the wire before the hand-over, not yet taken by a device.
            bench.Wire.Itm.Enqueue(new byte[64].With(0xFF, 0x05, 0x01));
            bench.ServiceConnection();
            bench.Plugin.LendToHardwareTest();
            int seen = 0;
            bench.Wheelbase.DrainItmReports(_ => seen++);
            Assert.Equal(0, seen);

            // Pushed in answer to the test, never read by it.
            bench.Wire.Itm.Enqueue(new byte[64].With(0xFF, 0x05, 0x02));
            bench.ServiceConnection();
            bench.Plugin.TakeBackFromHardwareTest();
            bench.Wheelbase.DrainItmReports(_ => seen++);
            Assert.Equal(0, seen);
        }

        // The hand-offs empty the wheelbase's buffer, but a reply can still
        // be in the transport's own queue, not yet read by the plugin's update
        // thread. Its next pass would buffer it for the new owner.
        [Fact]
        public void A_reply_still_queued_in_the_transport_at_either_hand_off_reaches_neither_side()
        {
            var bench = Bench.WithHub("PHUB", "PBME");
            int seen = 0;

            // The base answered FanaBridge just before the hand-over.
            bench.Wire.Itm.Enqueue(new byte[64].With(0xFF, 0x05, 0x01));
            bench.Plugin.LendToHardwareTest();
            bench.ServiceConnection();
            bench.Wheelbase.DrainItmReports(_ => seen++);
            Assert.Equal(0, seen);

            // The base answered the test just before the hand-back.
            bench.Wire.Itm.Enqueue(new byte[64].With(0xFF, 0x05, 0x02));
            bench.Plugin.TakeBackFromHardwareTest();
            bench.ServiceConnection();
            bench.Wheelbase.DrainItmReports(_ => seen++);
            Assert.Equal(0, seen);

            // What arrives afterwards is the new owner's, as before.
            bench.Wire.Itm.Enqueue(new byte[64].With(0xFF, 0x05, 0x03));
            bench.ServiceConnection();
            bench.Wheelbase.DrainItmReports(_ => seen++);
            Assert.Equal(1, seen);
        }

        // ── A hand-over that fails ───────────────────────────────────────

        [Fact]
        public void A_hand_over_that_fails_is_undone_and_fanabridge_goes_on_driving_the_wheel()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");

            var failure = Assert.Throws<InvalidOperationException>(
                () => bench.Plugin.LendToHardwareTest(() => throw new InvalidOperationException("the test could not start recording")));

            Assert.Equal("the test could not start recording", failure.Message);
            Assert.False(bench.Plugin.HardwareTestActive);
            // Not left paused: the next frame draws, and the settings page can send.
            int mark = bench.Wire.Count;
            Bench.Frame(device, "4");
            Assert.NotEmpty(Bench.Segments(bench.Wire.Sent().Skip(mark)));
            Assert.True(bench.Plugin.Display.DisplayText("123"));
        }

        // A start the test refuses before anything was blanked has changed
        // nothing of FanaBridge's. An ITM reply the base had already sent is
        // still the answer one of its displays is waiting for.
        [Fact]
        public void A_hand_over_refused_before_the_blank_leaves_fanabridges_itm_replies_where_they_were()
        {
            var bench = Bench.WithHub("PHUB", "PBME");
            bench.Wire.Itm.Enqueue(new byte[64].With(0xFF, 0x05, 0x01));

            Assert.Throws<InvalidOperationException>(
                () => bench.Plugin.LendToHardwareTest(() => throw new InvalidOperationException("the test could not start recording")));

            int seen = 0;
            bench.ServiceConnection();
            bench.Wheelbase.DrainItmReports(_ => seen++);
            Assert.Equal(1, seen);
        }

        [Fact]
        public void A_listener_that_throws_does_not_leave_the_base_half_lent()
        {
            var bench = Bench.WithWheel(Gt3);
            bench.Plugin.StateChanged += () => throw new InvalidOperationException("a page that has gone");

            bench.Plugin.LendToHardwareTest();
            Assert.True(bench.Plugin.HardwareTestActive);
            Assert.False(bench.Plugin.Display.DisplayText("123"));

            bench.Plugin.TakeBackFromHardwareTest();
            Assert.False(bench.Plugin.HardwareTestActive);
            Assert.True(bench.Plugin.Display.DisplayText("123"));
        }

        // ── Nothing after the blank ──────────────────────────────────────

        // An LED write handed to the thread pool, or a timer's tick, can be
        // past its own check when the base is lent. It must not land after
        // its device was blanked: the blank is the last thing of FanaBridge's
        // the base sees.
        [Fact]
        public void A_write_already_on_its_way_when_the_base_is_lent_cannot_land_after_the_blank()
        {
            var bench = Bench.WithHub("PHUB", "PBME");
            var leds = new FakeLedModuleHost();
            var device = bench.Device("PHUB", "PBME", leds);
            for (int i = 0; i < 5; i++) Bench.Frame(device);

            var lit = Enumerable.Repeat((ushort)0xF800, 9).ToArray();
            var dark = new ushort[9];
            Assert.True(bench.Plugin.Leds.SetRevLedColors(lit));

            using (var go = new ManualResetEventSlim())
            using (var tried = new ManualResetEventSlim())
            {
                bool? landed = null;
                int workerThread = 0;
                // The write that is late: it waits on a pool thread until its
                // device has been blanked, then sends.
                var worker = new Thread(() =>
                {
                    workerThread = Environment.CurrentManagedThreadId;
                    go.Wait(Wait);
                    landed = bench.Plugin.Leds.SetRevLedColors(lit);
                    tried.Set();
                });
                worker.Start();

                // The device's stop: its blank, as the LED driver sends it,
                // and then the late write gets its turn before anything else.
                leds.OnStopDriving = () =>
                {
                    bench.Plugin.Leds.ForceDirty();
                    bench.Plugin.Leds.SetRevLedColors(dark);
                    go.Set();
                    Assert.True(tried.Wait(Wait), "the late write never ran");
                };

                int mark = bench.Wire.Count;
                bench.Plugin.LendToHardwareTest();
                worker.Join();

                Assert.Equal(1, leds.StopDrivingCount);
                Assert.False(landed, "a write that was on its way landed after the hand-over's blank");
                var after = bench.Wire.Sent().Skip(mark).ToArray();
                Assert.DoesNotContain(after, r => r.Thread == workerThread);
                // The rev LED report the base saw last is the blank.
                var rev = after.Last(r => r.Channel == "col03" && r.Hex.StartsWith("FF0100", StringComparison.Ordinal));
                Assert.Equal(new string('0', 18 * 2), rev.Hex.Substring(6, 18 * 2));
            }
        }

        // SimHub can remove a device at any time. During a test its stop
        // sends nothing, and does not try to.
        [Fact]
        public void A_device_removed_during_a_test_tries_to_send_nothing()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            // A display test seen running leaves its text to be cleared when the device ends.
            bench.Plugin.DisplayTestActive = true;
            Bench.Frame(device, "3");
            bench.Plugin.LendToHardwareTest();
            var output = (FanaBridge.HardwareTest.PausableTransport)bench.Plugin.Transport;
            long refused = output.Refused;
            int mark = bench.Wire.Count;

            device.End();

            Assert.Empty(bench.Wire.Since(mark));
            Assert.Equal(refused, output.Refused);
        }

        // ── The ITM gate-on a removed device owed ────────────────────────

        private const string GateOff = "col03 FF050200";
        private const string GateOn = "col03 FF050201";

        // A hub with an ITM display, no game running, and the display set to
        // go blank without one: FanaBridge has switched ITM off on the wheel,
        // and owes it the gate-on when it stops driving it.
        private static FanaBridge.Devices.FanatecWheelDeviceInstance ItmSwitchedOffUntilAGame(Bench bench)
        {
            var device = bench.Device("PHUB", "PBME", new FakeLedModuleHost());
            device.SettingsForTest.UpdateDisplay(d => d with { ItmEnabled = true, IdleDisplayMode = "Blank" });
            var idle = new GameReaderCommon.GameData();
            for (int i = 0; i < 3; i++) device.DataUpdate(null, ref idle);
            Assert.True(device.ItmDisplayForTest.ItmRestoreOwed, "the device does not owe ITM a gate-on");
            Assert.Contains(GateOff, bench.Wire.Since(0));
            Assert.DoesNotContain(GateOn, bench.Wire.Since(0));
            return device;
        }

        // SimHub can remove a device in the middle of the hand-over: after
        // the base is marked as lent, so the device may send nothing, and
        // before the hand-over has listed the devices it is going to blank,
        // so nobody blanks it either. The gate-on it owed is not lost.
        [Fact]
        public void A_device_removed_while_the_base_is_being_handed_over_still_gets_its_itm_gate_on_sent()
        {
            using var noSettings = NoPersistedSettings();
            var bench = Bench.WithHub("PHUB", "PBME");
            var device = ItmSwitchedOffUntilAGame(bench);
            int mark = bench.Wire.Count;

            int removals = 0;
            bench.Plugin.HandOverBegunForTest = () =>
            {
                removals++;
                device.End();
                // Not from the device: the base is lent, and it may send nothing.
                Assert.Empty(bench.Wire.Since(mark));
            };
            bench.Plugin.LendToHardwareTest();

            Assert.Equal(1, removals);
            // Paid by the hand-over, with its blank: the last thing of FanaBridge's before the test.
            Assert.Single(bench.Wire.Since(mark), r => r == GateOn);
            int afterHandOver = bench.Wire.Count;

            // And once only.
            bench.Plugin.TakeBackFromHardwareTest();
            Assert.DoesNotContain(GateOn, bench.Wire.Since(afterHandOver));
        }

        // SimHub can also remove a device a moment before the hand-over.
        // The device's stop has looked and found the base not lent, and the
        // test takes the base before the stop sends its gate-on. That send
        // is refused, and the hand-over neither waits for nor blanks a
        // device that is already unregistered. The stop leaves the gate-on
        // with the plugin after all.
        [Fact]
        public void A_device_whose_stop_is_overtaken_by_the_hand_over_still_gets_its_itm_gate_on_sent()
        {
            using var noSettings = NoPersistedSettings();
            var bench = Bench.WithHub("PHUB", "PBME");
            var device = ItmSwitchedOffUntilAGame(bench);
            int mark = bench.Wire.Count;

            int loans = 0;
            device.EndLookedForALoanForTest = () =>
            {
                loans++;
                bench.Plugin.LendToHardwareTest();
            };
            device.End();

            Assert.Equal(1, loans);
            Assert.True(bench.Plugin.HardwareTestActive);
            // Not from the device: the base was lent by the time it sent.
            Assert.DoesNotContain(GateOn, bench.Wire.Since(mark));
            int afterStop = bench.Wire.Count;

            bench.Plugin.TakeBackFromHardwareTest();
            Assert.Single(bench.Wire.Since(afterStop), r => r == GateOn);
            int afterHandBack = bench.Wire.Count;

            // And once only.
            bench.Plugin.LendToHardwareTest();
            bench.Plugin.TakeBackFromHardwareTest();
            Assert.DoesNotContain(GateOn, bench.Wire.Since(afterHandBack));
        }

        // A device removed later in the test can still owe the gate-on, when
        // the wheel declined it during the hand-over. It is paid as the base
        // is handed back, ahead of anything else FanaBridge sends.
        [Fact]
        public void A_device_removed_during_a_test_has_its_itm_gate_on_sent_as_the_base_is_handed_back()
        {
            using var noSettings = NoPersistedSettings();
            var bench = Bench.WithHub("PHUB", "PBME");
            var device = ItmSwitchedOffUntilAGame(bench);

            // The wheel declines the gate-on the hand-over's blank sends.
            bench.Wire.Decline = report => report.Hex.StartsWith("FF050201", StringComparison.Ordinal);
            bench.Plugin.LendToHardwareTest();
            bench.Wire.Decline = null;
            Assert.DoesNotContain(GateOn, bench.Wire.Since(0));
            Assert.True(device.ItmDisplayForTest.ItmRestoreOwed);

            int mark = bench.Wire.Count;
            device.End();
            Assert.Empty(bench.Wire.Since(mark));

            bench.Plugin.TakeBackFromHardwareTest();

            Assert.Equal(new[] { GateOn }, bench.Wire.Since(mark));
            Assert.False(bench.Plugin.HardwareTestActive);
        }

        // The plugin can be torn down with the test still holding the base.
        // The debt is paid then, while the connection is still open.
        [Fact]
        public void A_removed_devices_itm_gate_on_is_sent_at_teardown_when_the_base_was_never_handed_back()
        {
            using var noSettings = NoPersistedSettings();
            var bench = Bench.WithHub("PHUB", "PBME");
            var device = ItmSwitchedOffUntilAGame(bench);
            bench.Wire.Decline = report => report.Hex.StartsWith("FF050201", StringComparison.Ordinal);
            bench.Plugin.LendToHardwareTest();
            bench.Wire.Decline = null;
            device.End();
            int mark = bench.Wire.Count;

            bench.Plugin.FinalizePlugin();

            Assert.Contains(GateOn, bench.Wire.Since(mark));
        }

        // The gate-on is for the wheel the device switched ITM off on. If
        // that wheel has gone by the time the debt can be paid, the switch
        // there is another wheel's, and it is not sent.
        [Fact]
        public void A_removed_devices_itm_gate_on_is_not_sent_once_its_wheel_has_gone()
        {
            using var noSettings = NoPersistedSettings();
            var bench = Bench.WithHub("PHUB", "PBME");
            var device = ItmSwitchedOffUntilAGame(bench);
            bench.Wire.Decline = report => report.Hex.StartsWith("FF050201", StringComparison.Ordinal);
            bench.Plugin.LendToHardwareTest();
            bench.Wire.Decline = null;
            device.End();

            bench.Attach(Bench.Ff08(FanaBridge.Core.Devices.Identity.FanatecDeviceTables.Wheels.First(kv => kv.Value == Gt3).Key));
            int mark = bench.Wire.Count;
            bench.Plugin.TakeBackFromHardwareTest();

            Assert.DoesNotContain(GateOn, bench.Wire.Since(mark));
        }

        // The same wheel can be on another base: one wheelbase is switched
        // off during the test and another, with the same hub and module on
        // it, connects. The gate is that base's own setting, kept for good,
        // and FanaBridge never switched it off there.
        [Theory]
        [InlineData("removed, then the other base")]
        [InlineData("the other base, then removed")]
        [InlineData("removed while no base is connected")]
        [InlineData("removed after the base is back")]
        [InlineData("removed after an intervening wizard frame on the other base")]
        [InlineData("intervening wizard frame then blanked on the other base")]
        public void A_removed_devices_itm_gate_on_is_not_sent_to_another_base_with_the_same_wheel(string order)
        {
            using var noSettings = NoPersistedSettings();
            var bench = Bench.WithHub("PHUB", "PBME");
            var device = ItmSwitchedOffUntilAGame(bench);
            LendWithTheGateOnDeclined(bench);

            if (order == "removed, then the other base") device.End();
            bench.Wire.Disconnect();
            if (order == "removed while no base is connected") device.End();
            bench.Wire.Path = @"\\?\hid#vid_0eb7&pid_0020&mi_00&col03#port-2";
            bench.Reconnect();
            bench.Attach(Bench.HubFrame("PHUB", "PBME"));
            if (order == "the other base, then removed") device.End();

            bench.Plugin.TakeBackFromHardwareTest();
            if (order == "removed after the base is back") device.End();
            if (order == "removed after an intervening wizard frame on the other base"
                || order == "intervening wizard frame then blanked on the other base")
            {
                bench.Plugin.WizardActive = true;
                Bench.Frame(device);
                bench.Plugin.WizardActive = false;
                if (order == "removed after an intervening wizard frame on the other base")
                    device.End();
            }
            Assert.DoesNotContain(GateOn, bench.Wire.Since(0));

            // Not at a later chance on that base either.
            bench.Plugin.LendToHardwareTest();
            bench.Plugin.TakeBackFromHardwareTest();
            bench.Plugin.FinalizePlugin();
            Assert.DoesNotContain(GateOn, bench.Wire.Since(0));
        }

        [Fact]
        public void A_device_switched_off_after_another_base_replaces_ours_does_not_send_gate_on_to_the_new_base()
        {
            using var noSettings = NoPersistedSettings();
            var bench = Bench.WithHub("PHUB", "PBME");
            var device = ItmSwitchedOffUntilAGame(bench);

            // Base B with the same wheel replaces Base A between frames, and the
            // device is switched off before the next frame runs.
            bench.Wire.Disconnect();
            bench.Wire.Path = @"\\?\hid#vid_0eb7&pid_0020&mi_00&col03#port-2";
            bench.Reconnect();
            bench.Attach(Bench.HubFrame("PHUB", "PBME"));
            device.Enabled = false;
            int mark = bench.Wire.Count;

            Bench.Frame(device);

            Assert.DoesNotContain(GateOn, bench.Wire.Since(mark));
        }

        // The base the gate-on is owed to can be away when the test stops,
        // or only just back and not yet saying what wheel is on it. The
        // gate-on waits for it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_removed_devices_itm_gate_on_waits_for_its_own_base(bool reconnectedButNotIdentified)
        {
            using var noSettings = NoPersistedSettings();
            var bench = Bench.WithHub("PHUB", "PBME");
            var device = ItmSwitchedOffUntilAGame(bench);
            LendWithTheGateOnDeclined(bench);

            bench.Wire.Disconnect();
            if (reconnectedButNotIdentified) bench.Reconnect();
            device.End();
            bench.Plugin.TakeBackFromHardwareTest();
            Assert.DoesNotContain(GateOn, bench.Wire.Since(0));

            if (!reconnectedButNotIdentified) bench.Reconnect();
            bench.Attach(Bench.HubFrame("PHUB", "PBME"));
            bench.Plugin.LendToHardwareTest();
            Assert.Single(bench.Wire.Since(0), r => r == GateOn);
            bench.Plugin.TakeBackFromHardwareTest();
            Assert.Single(bench.Wire.Since(0), r => r == GateOn);
        }

        // The wheel declines the gate-on the hand-over's blank sends, so the device still owes it.
        private static void LendWithTheGateOnDeclined(Bench bench)
        {
            bench.Wire.Decline = report => report.Hex.StartsWith("FF050201", StringComparison.Ordinal);
            bench.Plugin.LendToHardwareTest();
            bench.Wire.Decline = null;
        }

        // A device removed just after the base went back finds it no longer
        // lent, and sends its gate-on itself, as it does outside a test.
        [Fact]
        public void A_device_removed_after_the_base_is_back_sends_its_own_itm_gate_on()
        {
            using var noSettings = NoPersistedSettings();
            var bench = Bench.WithHub("PHUB", "PBME");
            var device = ItmSwitchedOffUntilAGame(bench);
            var owedTo = FanaBridge.HardwareTest.BaseIdentity.Of(bench.Wheelbase);
            Assert.False(bench.Plugin.TakeItmRestoreDebt(owedTo, () => true, () => true));   // not lent: nothing is taken
            int mark = bench.Wire.Count;

            device.End();

            Assert.Contains(GateOn, bench.Wire.Since(mark));
        }

        private static IDisposable NoPersistedSettings()
        {
            FanaBridge.Settings.PersistedPluginSettings.SettingsPathResolver =
                () => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fanabridge-no-settings-" + Guid.NewGuid() + ".json");
            return new RestoreSettingsPath();
        }

        private sealed class RestoreSettingsPath : IDisposable
        {
            public void Dispose() =>
                FanaBridge.Settings.PersistedPluginSettings.SettingsPathResolver = FanaBridge.Settings.PersistedPluginSettings.DefaultSettingsPath;
        }

        // ── A hand-over that cannot get the base ─────────────────────────

        // A device frame that will not end must not hold a test's start for
        // ever. The wait is bounded; when it runs out the start fails, and
        // nothing is left paused.
        [Fact]
        public void A_frame_that_does_not_end_fails_the_hand_over_in_bounded_time_and_leaves_nothing_paused()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            bench.Plugin.HandOverWaitMs = 200;

            using (var drawing = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                int frameThread = 0;
                bench.Wire.BeforeSend = report =>
                {
                    if (Environment.CurrentManagedThreadId != Volatile.Read(ref frameThread)) return;
                    drawing.Set();
                    release.Wait(Wait);
                };
                var frame = new Thread(() =>
                {
                    Volatile.Write(ref frameThread, Environment.CurrentManagedThreadId);
                    Bench.Frame(device, "4");
                });
                frame.Start();
                Assert.True(drawing.Wait(Wait));
                int quiet = 0;

                var watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.Throws<TimeoutException>(() => bench.Plugin.LendToHardwareTest(() => quiet++));

                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "the hand-over waited " + watch.Elapsed);
                Assert.Equal(0, quiet);   // it never got as far as blanking
                Assert.False(bench.Plugin.HardwareTestActive);
                release.Set();
                frame.Join();
                bench.Wire.BeforeSend = null;
            }

            // FanaBridge carries on: the next frame draws, and the settings page can send.
            int mark = bench.Wire.Count;
            Bench.Frame(device, "5");
            Assert.NotEmpty(Bench.Segments(bench.Wire.Sent().Skip(mark)));
            Assert.True(bench.Plugin.Display.DisplayText("123"));
        }

        // The same for a send of FanaBridge's own that is not a frame: a
        // batch that holds the output and does not end.
        [Fact]
        public void A_batch_that_does_not_end_fails_the_hand_over_in_bounded_time_and_leaves_nothing_paused()
        {
            var bench = Bench.WithWheel(Gt3);
            bench.Plugin.HandOverWaitMs = 200;

            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var batch = new Thread(() =>
                {
                    using (bench.Plugin.Transport.BeginBatch())
                    {
                        held.Set();
                        release.Wait(Wait);
                    }
                });
                batch.Start();
                Assert.True(held.Wait(Wait));

                var watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.Throws<TimeoutException>(() => bench.Plugin.LendToHardwareTest());

                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "the hand-over waited " + watch.Elapsed);
                Assert.False(bench.Plugin.HardwareTestActive);
                release.Set();
                batch.Join();
            }
            Assert.True(bench.Plugin.Display.DisplayText("123"));
        }

        // A device removed during the hand-over leaves its ITM gate-on with
        // the plugin. When the hand-over then gives up on a batch that does
        // not end, that gate-on cannot be sent either: it would wait behind
        // the same batch. Waiting for it there kept the base marked as lent
        // and the start pending for as long as the batch lasted. The loan
        // is undone at once, and the gate-on is sent at the next chance.
        [Fact]
        public void A_hand_over_that_gives_up_on_a_batch_is_undone_at_once_even_with_a_removed_devices_itm_gate_on_owed()
        {
            using var noSettings = NoPersistedSettings();
            var bench = Bench.WithHub("PHUB", "PBME");
            var device = ItmSwitchedOffUntilAGame(bench);
            bench.Plugin.HandOverWaitMs = 200;
            bench.Plugin.HandOverBegunForTest = () => device.End();
            int mark = bench.Wire.Count;

            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var batch = new Thread(() =>
                {
                    using (bench.Plugin.Transport.BeginBatch())
                    {
                        held.Set();
                        release.Wait(Wait);
                    }
                });
                batch.Start();
                Assert.True(held.Wait(Wait));

                Exception? failure = null;
                var handOver = new Thread(() =>
                {
                    try { bench.Plugin.LendToHardwareTest(); }
                    catch (Exception ex) { failure = ex; }
                });
                handOver.Start();
                bool inTime = handOver.Join(TimeSpan.FromSeconds(3));
                bool stillLent = bench.Plugin.HardwareTestActive;
                release.Set();
                batch.Join();
                handOver.Join();

                Assert.True(inTime, "the failed hand-over waited for the batch it had given up on");
                Assert.False(stillLent);
                Assert.IsType<TimeoutException>(failure);
            }
            bench.Plugin.HandOverBegunForTest = null;
            Assert.DoesNotContain(GateOn, bench.Wire.Since(mark));

            // Still owed, and paid by the next hand-over, with its blank.
            bench.Plugin.LendToHardwareTest();
            Assert.Single(bench.Wire.Since(mark), r => r == GateOn);
            bench.Plugin.TakeBackFromHardwareTest();
            Assert.Single(bench.Wire.Since(mark), r => r == GateOn);
        }

        // What the hand-over's blank came to is the caller's to know: a test
        // that started with something still showing did not start clean.
        [Fact]
        public void The_hand_over_says_whether_its_blank_reached_the_base()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            var clean = bench.Plugin.LendToHardwareTest();
            Assert.True(clean.Blanked);
            Assert.True(clean.BlankReports > 0);
            Assert.True(clean.Clean);
            bench.Plugin.TakeBackFromHardwareTest();

            Bench.Frame(device, "4");
            bench.Wire.Decline = report => true;
            var failed = bench.Plugin.LendToHardwareTest();
            bench.Wire.Decline = null;

            Assert.True(failed.Blanked);
            Assert.False(failed.Clean);
            Assert.Equal(failed.BlankReports, failed.BlankReportsNotDelivered);
            bench.Plugin.TakeBackFromHardwareTest();
        }

        // The settings page's display test, the profile wizard, the Tuning
        // tab, the button lighting save and an LED write still on a pool
        // thread all send through these shared encoders, and every ITM
        // display through the connection's ITM session.
        [Fact]
        public void The_shared_encoders_send_nothing_while_lent()
        {
            var bench = Bench.WithWheel(Gt3);
            var plugin = bench.Plugin;
            var tuning = new FanatecTuningController(plugin.Transport, _ => { }, _ => { });
            plugin.LendToHardwareTest();
            int mark = bench.Wire.Count;

            Assert.False(plugin.Display.DisplayText("123"));
            Assert.False(plugin.Display.ClearDisplay());
            Assert.False(plugin.Leds.SetRevLedColors(new ushort[9]));
            Assert.False(plugin.Leds.SetButtonLedState(new ushort[12], new byte[15]));
            Assert.False(plugin.LegacyLeds.SetLegacyRevOnOff(new bool[9]));
            Assert.False(plugin.ItmSession.SendValues(new[] { ItmValue.Int32(0, ItmParam.Speed, 123) }, 3));
            Assert.Null(tuning.ReadTuningStateRaw());
            Assert.Equal(EncoderModeWriteStatus.ReadFailed, tuning.SetEncoderMode(EncoderMode.Encoder).Status);

            Assert.Empty(bench.Wire.Since(mark));

            plugin.TakeBackFromHardwareTest();
            Assert.True(plugin.Display.DisplayText("123"));
            Assert.True(plugin.Leds.SetRevLedColors(new ushort[9]));
        }

        [Fact]
        public void A_display_test_showing_when_the_base_is_lent_is_blanked_and_over()
        {
            var bench = Bench.WithWheel(Gt3);
            bench.Plugin.DisplayTestActive = true;
            Assert.True(bench.Plugin.Display.DisplayText("123"));

            bench.Plugin.LendToHardwareTest();

            Assert.Equal(Bench.BlankSegments, Bench.Segments(bench.Wire.Sent()).Last());
            Assert.False(bench.Plugin.DisplayTestActive);
        }

        [Fact]
        public void The_debug_reports_probe_is_left_out_while_lent()
        {
            var bench = Bench.WithWheel(Gt3);
            bench.Plugin.LendToHardwareTest();
            int mark = bench.Wire.Count;

            string fromPlugin = bench.Plugin.BuildDiagnosticsReport();
            // With the connection up, the probe is the part of the report that sends.
            string connected = DiagnosticsReport.Build(
                bench.Wheelbase, bench.Wheelbase.Snapshot, bench.Wheelbase.LastRawReport,
                connected: true, statusDetail: null, buildInfo: "test", probeHeld: "a hardware test is running");

            Assert.Contains("not run: a hardware test is running", fromPlugin);
            Assert.Contains("not run: a hardware test is running", connected);
            Assert.Empty(bench.Wire.Since(mark));
        }

        // A frame can be stopping its device (the wheel has just come off) at
        // the moment the base is lent. The hand-over waits for that stop too,
        // so its tail cannot land after the test's first report.
        [Fact]
        public void A_frame_already_stopping_its_device_finishes_before_the_hand_over()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");
            bench.Attach(Bench.Ff08(0x00));   // the wheel comes off: the next frame blanks the device

            using (var stopping = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var lent = new ManualResetEventSlim())
            {
                int frameThread = 0, sentWhenLent = -1;
                bench.Wire.BeforeSend = report =>
                {
                    if (Environment.CurrentManagedThreadId != Volatile.Read(ref frameThread)) return;
                    stopping.Set();
                    release.Wait(Wait);
                };
                var frame = new Thread(() =>
                {
                    Volatile.Write(ref frameThread, Environment.CurrentManagedThreadId);
                    Bench.Frame(device, "3");
                });
                frame.Start();
                Assert.True(stopping.Wait(Wait), "the frame never started blanking the device");

                var lender = new Thread(() =>
                {
                    bench.Plugin.LendToHardwareTest();
                    Volatile.Write(ref sentWhenLent, bench.Wire.Count);
                    lent.Set();
                });
                lender.Start();
                Assert.False(lent.Wait(200), "the hand-over returned while a device was still stopping itself");

                release.Set();
                Assert.True(lent.Wait(Wait));
                frame.Join();
                lender.Join();
                bench.Wire.BeforeSend = null;

                Assert.Equal(Bench.BlankSegments, Bench.Segments(bench.Wire.Sent()).Last());
                Assert.Equal(Volatile.Read(ref sentWhenLent), bench.Wire.Count);
            }
        }

        // The frame's output gate is what orders a frame already drawing
        // against the hand-over: the hand-over waits for it, blanks after it,
        // and nothing of that device's follows.
        [Fact]
        public void A_frame_already_drawing_finishes_before_the_hand_over_and_nothing_follows_it()
        {
            var bench = Bench.WithWheel(Gt3);
            var device = bench.Device(Gt3);
            Bench.Frame(device, "3");

            using (var drawing = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var lent = new ManualResetEventSlim())
            {
                int frameThread = 0;
                bench.Wire.BeforeSend = report =>
                {
                    if (Environment.CurrentManagedThreadId != Volatile.Read(ref frameThread)) return;
                    drawing.Set();
                    release.Wait(Wait);
                };
                var frame = new Thread(() =>
                {
                    Volatile.Write(ref frameThread, Environment.CurrentManagedThreadId);
                    Bench.Frame(device, "4");
                    Bench.Frame(device, "5");   // starts after the base was lent
                });
                frame.Start();
                Assert.True(drawing.Wait(Wait));

                var lender = new Thread(() => { bench.Plugin.LendToHardwareTest(); lent.Set(); });
                lender.Start();
                Assert.False(lent.Wait(200), "the hand-over returned while a frame was still drawing");

                release.Set();
                Assert.True(lent.Wait(Wait));
                frame.Join();
                lender.Join();
                bench.Wire.BeforeSend = null;

                var sent = bench.Wire.Sent();
                var segments = Bench.Segments(sent);
                Assert.Equal(Bench.BlankSegments, segments.Last());
                // Gear 4 was drawn before the blank; gear 5 never was.
                int lastFromFrame = Array.FindLastIndex(sent, r => r.Thread == frameThread);
                int blank = Array.FindLastIndex(sent, r => r.Hex.StartsWith("01F8090102000000", StringComparison.Ordinal));
                Assert.True(lastFromFrame < blank, "a report from the frame followed the hand-over's blank");
            }
        }
    }
}
