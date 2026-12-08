using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Core.Display.Catalog;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Core.Display.Session;
using FanaBridge.Core.Tracing;
using FanaBridge.Devices;
using FanaBridge.HardwareTest;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Hosting;
using FanaBridge.Tests.Core.Tracing;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Plugin.HardwareTest
{
    /// <summary>
    /// The connection's ITM session and a hardware test's loan of the base,
    /// together. The session's sends are held by the pause like every other
    /// send of FanaBridge's; the hand-over lets ITM go through the session and
    /// the hand-back starts every display cold; while the base is lent the
    /// test is the only reader of ITM replies; a removed device's gate-on,
    /// recorded in the session, is paid through it and once; and the lab's
    /// own ITM lifecycle, which has a session of its own, is never at work at
    /// the same time as the plugin's.
    /// </summary>
    public class ItmSessionLoanTests : IDisposable
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private const string GateOff = "col03 FF050200";
        private const string GateOn = "col03 FF050201";
        // A display's cold start, as it reaches the wire: field reset, gate-off,
        // FF 02 02, the page set for display 3, gate-on.
        private static readonly string[] ColdStart =
            { "col03 FF050501", "col03 FF050200", "col03 FF020200", "col03 FF050403", "col03 FF050201" };

        private readonly string _root = Path.Combine(Path.GetTempPath(), "fanabridge-hwtest-" + Guid.NewGuid().ToString("N"));

        public ItmSessionLoanTests()
        {
            HidTrace.ResetForTest();
            HardwareTestNotices.Take();
            FanaBridge.Settings.PersistedPluginSettings.SettingsPathResolver =
                () => Path.Combine(Path.GetTempPath(), "fanabridge-no-settings-" + Guid.NewGuid() + ".json");
        }

        public void Dispose()
        {
            FanaBridge.Settings.PersistedPluginSettings.SettingsPathResolver = FanaBridge.Settings.PersistedPluginSettings.DefaultSettingsPath;
            HidTrace.ResetForTest();
            HardwareTestNotices.Take();
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // ── A bench with an ITM display on it ────────────────────────────

        private sealed class Clock { public long T = 1_000; }

        // A hub with an ITM display (display id 3), its device, and the
        // session's clock in the test's hands.
        private sealed class ItmBench
        {
            public readonly Bench Bench = Bench.WithHub("PHUB", "PBME");
            public readonly Clock Clock = new Clock();
            public readonly FanatecWheelDeviceInstance Device;

            public ItmBench(bool blankWithoutAGame = false)
            {
                Bench.Wheelbase.ItmSession.UseClockForTest(() => Clock.T);
                Device = Bench.Device("PHUB", "PBME", new FakeLedModuleHost());
                Device.SettingsForTest.UpdateDisplay(d => d with
                {
                    ItmEnabled = true,
                    IdleDisplayMode = blankWithoutAGame ? "Blank" : d.IdleDisplayMode,
                });
            }

            public WireLog Wire => Bench.Wire;
            public FanatecPlugin Plugin => Bench.Plugin;
            public ItmSession Session => Bench.Wheelbase.ItmSession;
            public FanaBridge.Display.Drivers.ItmDisplayDriver Display => Device.ItmDisplayForTest;
            public ItmLifecycleState State => Display.Lifecycle.State;

            /// <summary>One frame of the device with a game running, <paramref name="afterMs"/> later.</summary>
            public void Frame(int afterMs = 10)
            {
                Clock.T += afterMs;
                Bench.Frame(Device);
            }

            /// <summary>One frame with no game running.</summary>
            public void IdleFrame(int afterMs = 10)
            {
                Clock.T += afterMs;
                var idle = new GameReaderCommon.GameData();
                Device.DataUpdate(null, ref idle);
            }

            /// <summary>The firmware says display 3 has moved to this page.</summary>
            public void Push(byte page)
            {
                foreach (var report in MoveTo(page))
                    Wire.Itm.Enqueue(report);
            }

            /// <summary>Brought up, answered, and showing page 1 with a game running.</summary>
            public ItmBench Synced()
            {
                Frame();
                Assert.Equal(ColdStart, Itm(Wire.Since(0)));
                Push(1);
                for (int i = 0; i < 10; i++) Frame();
                Assert.Equal(ItmLifecycleState.Synced, State);
                return this;
            }

            /// <summary>No game, and the display set to go blank without one: ITM is off on the wheel, and a gate-on is owed.</summary>
            public ItmBench SwitchedOffUntilAGame()
            {
                for (int i = 0; i < 3; i++) IdleFrame();
                Assert.True(Display.ItmRestoreOwed, "the device does not owe ITM a gate-on");
                Assert.Equal(new[] { GateOff }, Itm(Wire.Since(0)));
                return this;
            }
        }

        // The ITM commands among reports (col03 FF 05 .., and FF 02 02), without the value updates.
        private static string[] Itm(IEnumerable<string> reports) =>
            reports.Where(r => (r.StartsWith("col03 FF05", StringComparison.Ordinal) && !r.StartsWith("col03 FF0501", StringComparison.Ordinal))
                               || r.StartsWith("col03 FF0202", StringComparison.Ordinal)).ToArray();

        private static bool IsItm(WireLog.Report r) =>
            r.Channel == "col03" && (r.Hex.StartsWith("FF05", StringComparison.Ordinal) || r.Hex.StartsWith("FF0202", StringComparison.Ordinal));

        // What the firmware pushes when display 3 moves to a page: every handle
        // dropped, then the page's parameters, twelve entries to a report.
        private static IEnumerable<byte[]> MoveTo(byte page)
        {
            const byte deviceId = 3;
            var entries = new List<ItmSubscription>();
            for (int i = 0; i < 16; i++)
                entries.Add(new ItmSubscription((byte)i, ItmParam.Unsubscribe));
            var info = ItmDeviceCatalog.PagesFor(deviceId).First(p => p.Number == page);
            for (int i = 0; i < info.Params.Count; i++)
                entries.Add(new ItmSubscription((byte)i, info.Params[i], 0x12));

            for (int at = 0; at < entries.Count; at += 12)
            {
                var r = new byte[64];
                r[0] = 0xFF; r[1] = 0x05; r[2] = 0x01;
                int pos = 3;
                foreach (var e in entries.Skip(at).Take(12))
                {
                    r[pos++] = deviceId;
                    r[pos++] = (byte)(0x80 | e.Handle);
                    r[pos++] = (byte)(e.ParamId & 0xFF);
                    r[pos++] = (byte)(e.ParamId >> 8);
                    r[pos++] = e.DataType;
                }
                yield return r;
            }
        }

        // Whose each report on the wire was, told from how it got there:
        // FanaBridge's own output goes through the pause, and the lab's goes
        // through its gate guard, straight to the wheelbase's transport.
        private sealed class Senders
        {
            private readonly Dictionary<WireLog.Report, string> _who = new Dictionary<WireLog.Report, string>();
            private readonly Dictionary<WireLog.Report, bool> _lent = new Dictionary<WireLog.Report, bool>();

            public Senders(ItmBench bench, Action<WireLog.Report>? also = null)
            {
                bench.Wire.BeforeSend = report =>
                {
                    string stack = Environment.StackTrace;
                    string who = stack.Contains(nameof(PausableTransport)) ? "fanabridge"
                        : stack.Contains("ItmGateGuard") ? "lab"
                        : "other";
                    lock (_who)
                    {
                        _who[report] = who;
                        _lent[report] = bench.Plugin.HardwareTestActive;
                    }
                    also?.Invoke(report);
                };
            }

            // "connection" for what was sent before this was watching: the bench connecting its base.
            public string Of(WireLog.Report report) { lock (_who) return _who.TryGetValue(report, out var who) ? who : "connection"; }
            public bool SentWhileLent(WireLog.Report report) { lock (_who) return _lent.TryGetValue(report, out bool lent) && lent; }
        }

        // ── 1. The session's sends are held by the pause ─────────────────

        [Fact]
        public void A_displays_itm_command_is_refused_while_the_base_is_lent_and_recorded_as_refused()
        {
            var b = new ItmBench().Synced();
            b.Plugin.LendToHardwareTest();
            var output = (PausableTransport)b.Plugin.Transport;
            long refused = output.Refused;
            int mark = b.Wire.Count;

            var writer = new TraceSessionTests.GatedWriter(open: true);
            var trace = new TraceSession("test", () => writer);
            try
            {
                HidTrace.Install(trace);

                // Not through the device, whose frames the flag holds: straight
                // at the display and the session, as something that did not
                // check the flag would. A cold start, a value update, and the
                // gate-on a display that is off until a game would send.
                b.Display.Start();
                b.Clock.T += 10;
                b.Display.Update(Bench.Running("3"));
                Assert.False(b.Session.SendValues(new[] { ItmValue.Int32(0, ItmParam.Speed, 123) }, 3));
                var another = new ItmLifecycleController(b.Session, 3);
                another.SetUserEnabled(false, waitingForGame: true);
                another.Tick(false);
                another.Stop();
            }
            finally
            {
                HidTrace.Install(null);
                Assert.True(trace.Close(Wait));
                HidTrace.ResetForTest();
            }

            Assert.Empty(b.Wire.Since(mark));
            Assert.Equal(refused + 3, output.Refused);
            var outs = TraceSessionTests.Lines(writer.Text).Where(l => (string?)l["kind"] == "out").ToList();
            Assert.Equal(3, outs.Count);
            Assert.All(outs, l =>
            {
                Assert.Equal("col03", (string?)l["ch"]);
                Assert.Equal("refused", (string?)l["result"]);
                Assert.Equal(PausableTransport.RefusedReason, (string?)l["error"]);
            });
            // Which command each was, and none of what it carried.
            Assert.Equal(new[] { "FF0505", "FF0501", "FF0502" }, outs.Select(l => (string?)l["hex"]).ToArray());

            b.Plugin.TakeBackFromHardwareTest();
        }

        [Fact]
        public void With_no_test_running_a_display_sends_through_the_pause_what_it_always_sent()
        {
            var b = new ItmBench();
            var senders = new Senders(b);
            b.Synced();
            for (int i = 0; i < 5; i++) b.Frame(50);

            var itm = b.Wire.Sent().Where(IsItm).ToArray();
            Assert.True(itm.Length > ColdStart.Length, "no value update followed the bring-up");
            Assert.All(itm, r => Assert.Equal("fanabridge", senders.Of(r)));
            Assert.Equal(0, ((PausableTransport)b.Plugin.Transport).Refused);
        }

        // ── 2 and 4. Hand-over and hand-back, through the session ────────

        [Fact]
        public void The_hand_over_lets_itm_go_as_shutdown_does_through_the_session_and_the_pause()
        {
            // What shutting the plugin down sends for this device, on a second bench.
            var reference = new ItmBench(blankWithoutAGame: true).SwitchedOffUntilAGame();
            int before = reference.Wire.Count;
            reference.Device.BlankOutput();
            var shutdown = reference.Wire.Since(before);
            Assert.Contains(GateOn, shutdown);

            var b = new ItmBench(blankWithoutAGame: true).SwitchedOffUntilAGame();
            var senders = new Senders(b);
            int mark = b.Wire.Count;

            var handOver = b.Plugin.LendToHardwareTest();

            var sent = b.Wire.Since(mark);
            Assert.Equal(shutdown, sent.Take(shutdown.Length).ToArray());
            Assert.Single(sent, r => r == GateOn);
            // All of it went through the pause, the gate-on included: it is
            // counted in what the hand-over's blank came to.
            Assert.All(b.Wire.Sent().Skip(mark), r => Assert.Equal("fanabridge", senders.Of(r)));
            Assert.Equal(sent.Length, handOver.BlankReports);
            Assert.True(handOver.Clean);
            // The display is off the session, with nothing owed.
            Assert.Equal(ItmLifecycleState.Idle, b.State);
            Assert.False(b.Display.ItmRestoreOwed);

            b.Plugin.TakeBackFromHardwareTest();
        }

        [Fact]
        public void A_gate_on_the_wheel_did_not_take_at_the_hand_over_is_in_what_the_blank_came_to()
        {
            var b = new ItmBench(blankWithoutAGame: true).SwitchedOffUntilAGame();
            b.Wire.Decline = report => report.Hex.StartsWith("FF050201", StringComparison.Ordinal);

            var handOver = b.Plugin.LendToHardwareTest();
            b.Wire.Decline = null;

            Assert.False(handOver.Clean);
            Assert.Equal(1, handOver.BlankReportsNotDelivered);
            Assert.True(b.Display.ItmRestoreOwed);
            b.Plugin.TakeBackFromHardwareTest();
        }

        private const string ItmThenWait =
            "{\"id\":\"probe\",\"title\":\"A probe\",\"mode\":\"standalone\",\"steps\":[" +
            "{\"type\":\"set\",\"id\":\"itm\",\"output\":\"itm\",\"page\":1,\"values\":{\"Speed\":123}}," +
            "{\"type\":\"observe\",\"id\":\"look\",\"text\":\"Look\",\"questions\":[{\"id\":\"q\",\"prompt\":\"The display\",\"answers\":[\"123\",\"Blank\"]}]}," +
            "{\"type\":\"instruct\",\"id\":\"end\",\"text\":\"Finish\"}]}";

        // A whole test, run by the plugin's own host on its own thread, whose
        // one step brings ITM up with the lab's lifecycle and writes a value.
        // The fake base answers the lab's page set the way a display does.
        // The device's display is brought up first, so the wire holds the
        // plugin's ITM traffic on both sides of the test's. Returns everything on the wire, the thread the session ran on, and
        // what the plugin's display looked like while the person was "looking".
        private async Task<(WireLog.Report[] Sent, Senders Who, int Rig, ItmLifecycleState During, int SubscriptionsDuring)> RunATest(ItmBench b)
        {
            int rigThread = 0;
            bool labAskedForAPage = false, answered = false;
            var senders = new Senders(b, report =>
            {
                // On the rig thread, which is also the one that reads the replies.
                if (Environment.CurrentManagedThreadId != Volatile.Read(ref rigThread)) return;
                if (report.Hex.StartsWith("FF0504", StringComparison.Ordinal)) labAskedForAPage = true;
                if (labAskedForAPage && !answered && report.Hex.StartsWith("FF050201", StringComparison.Ordinal))
                {
                    answered = true;
                    b.Push(1);
                }
            });

            // Before the test: the device has its display up, on page 1, with a game running.
            b.Synced();

            var host = new PluginLabHost(b.Plugin, _root, () => new[] { ScenarioEntry.FromText("probe.json", ItmThenWait) }, anyBase: false);
            b.Plugin.UseHardwareTestHostForTest(host);

            ItmLifecycleState during;
            int subscriptionsDuring;
            using (var session = LabSession.Start(host.Scenarios()[0].Scenario!, host, "", _ => { }))
            {
                Volatile.Write(ref rigThread, ((PluginLabSession)session.Host).RigThreadId);
                await session.Runner.StartAsync();
                Assert.Equal(RunnerState.AwaitingHuman, session.Runner.State);
                Assert.True(b.Plugin.HardwareTestActive);

                // While the person looks, SimHub keeps calling the device, a
                // page action is pressed, and something that does not check
                // the flag goes straight at the display.
                for (int i = 0; i < 20; i++)
                {
                    b.Frame();
                    b.Plugin.RequestItmNextPage();
                    b.Display.ReadReplies();
                    b.Display.Update(Bench.Running("3"));
                }
                during = b.State;
                subscriptionsDuring = b.Display.SubscriptionCount;
                await session.Runner.AnswerAsync(new Dictionary<string, Answer> { ["q"] = new Answer("123", "") });
            }
            Assert.True(SpinWait.SpinUntil(() => !b.Plugin.HardwareTestActive, Wait), "the base was not handed back");

            // Handed back: the device's next frames, as after a fresh connection.
            for (int i = 0; i < 3; i++) b.Frame();
            b.Wire.BeforeSend = null;
            return (b.Wire.Sent(), senders, Volatile.Read(ref rigThread), during, subscriptionsDuring);
        }

        [Fact]
        public async Task Nothing_of_fanabridges_itm_included_falls_between_the_labs_first_and_last_sends()
        {
            var b = new ItmBench();
            var (sent, who, rig, _, _) = await RunATest(b);

            int first = Array.FindIndex(sent, r => who.Of(r) == "lab");
            int last = Array.FindLastIndex(sent, r => who.Of(r) == "lab");
            Assert.True(first > 0 && last > first, "the lab sent nothing");

            // One unbroken run of the lab's own, on the session's thread.
            var run = sent.Skip(first).Take(last - first + 1).ToArray();
            Assert.All(run, r => Assert.Equal("lab", who.Of(r)));
            Assert.All(run, r => Assert.Equal(rig, r.Thread));
            // The lab brought ITM up itself, was answered, and wrote its value.
            var labItm = run.Where(IsItm).Select(r => "col03 " + r.Hex.Substring(0, 8)).ToArray();
            Assert.Equal(ColdStart, labItm.Take(ColdStart.Length).ToArray());
            Assert.Contains(labItm, r => r.StartsWith("col03 FF0501", StringComparison.Ordinal));

            // Everything of FanaBridge's own came before it or after it, and
            // none of it was sent while the base was lent except the
            // hand-over's blank, which came before the lab's first report.
            var own = sent.Select((r, i) => new { r, i }).Where(x => who.Of(x.r) == "fanabridge").ToArray();
            Assert.DoesNotContain(own, x => x.i > first && x.i < last);
            Assert.All(own.Where(x => who.SentWhileLent(x.r)), x => Assert.True(x.i < first));
            Assert.Contains(own, x => x.i < first && IsItm(x.r));
            Assert.Contains(own, x => x.i > last && IsItm(x.r));
            Assert.DoesNotContain(sent, r => who.Of(r) == "other");
        }

        [Fact]
        public async Task After_a_test_the_device_brings_its_display_up_from_cold()
        {
            var b = new ItmBench();
            var (sent, who, _, _, _) = await RunATest(b);

            int last = Array.FindLastIndex(sent, r => who.Of(r) == "lab");
            var after = sent.Skip(last + 1).Where(IsItm).Select(r => "col03 " + r.Hex.Substring(0, 8)).ToArray();
            // The whole cold start, at once, and nothing of before the test:
            // no page set held back, no value for a page it believed it was on.
            Assert.Equal(ColdStart, after);
            Assert.Equal(ItmLifecycleState.AwaitPush, b.State);
            Assert.Equal(0, b.Display.SubscriptionCount);
        }

        // ── 3. The lab is the only reader of ITM replies during a test ───

        [Fact]
        public void No_display_reads_or_acts_on_a_reply_while_the_base_is_lent_on_any_thread()
        {
            var b = new ItmBench().Synced();
            b.Plugin.LendToHardwareTest();
            int mark = b.Wire.Count;
            Assert.Equal(ItmLifecycleState.Idle, b.State);

            // The base pushes a page change during the test.
            b.Push(2);
            int pushed = b.Wire.Itm.PendingCount;
            Assert.True(pushed > 0);

            // The device's own frames, the plugin's update thread, and, on
            // another thread, something that goes straight at the display.
            for (int i = 0; i < 5; i++) { b.Frame(); b.Bench.ServiceConnection(); }
            var stray = new Thread(() =>
            {
                b.Display.ReadReplies();
                b.Display.Lifecycle.ReadReplies();
                b.Display.Update(Bench.Running("3"));
                new ItmLifecycleController(b.Session, 3).ReadReplies();
            });
            stray.Start();
            Assert.True(stray.Join(Wait));

            Assert.Equal(pushed, b.Wire.Itm.PendingCount);          // none read
            Assert.Equal(0, b.Display.SubscriptionCount);           // none acted on
            Assert.Equal(0, b.Display.Lifecycle.CurrentPage);
            Assert.Equal(ItmLifecycleState.Idle, b.State);
            Assert.Empty(b.Wire.Since(mark));

            // The test reads every one of them.
            int forTheTest = 0;
            b.Bench.Wheelbase.DrainItmReports(_ => forTheTest++);
            Assert.Equal(pushed, forTheTest);
            b.Plugin.TakeBackFromHardwareTest();
        }

        [Fact]
        public void A_reply_the_test_left_unread_is_not_fanabridges_either()
        {
            var b = new ItmBench().Synced();
            b.Plugin.LendToHardwareTest();

            // The base answers the test's last page set just before the hand-back.
            b.Push(1);
            b.Plugin.TakeBackFromHardwareTest();
            Assert.Equal(0, b.Wire.Itm.PendingCount);

            // So the device's bring-up is not confirmed by an answer that was
            // the test's: it has sent its cold start and is still waiting.
            for (int i = 0; i < 3; i++) b.Frame();
            Assert.Equal(ItmLifecycleState.AwaitPush, b.State);
            Assert.Equal(0, b.Display.SubscriptionCount);

            // Its own answer confirms it.
            b.Push(1);
            for (int i = 0; i < 10; i++) b.Frame();
            Assert.Equal(ItmLifecycleState.Synced, b.State);
        }

        // ── 4. Every display starts cold after a test ────────────────────

        [Fact]
        public void A_page_set_from_before_the_test_is_not_one_to_keep_a_distance_from_afterwards()
        {
            // Without a test: a device stopped and started again within 100 ms
            // of its page set still holds the next one back.
            var plain = new ItmBench();
            plain.Frame();                                   // the cold start, with its page set
            plain.Device.BlankOutput();
            int mark = plain.Wire.Count;
            plain.Frame();
            Assert.Equal(ColdStart.Take(3), Itm(plain.Wire.Since(mark)));

            // Across a test: it starts cold, and the whole bring-up goes out at once.
            var b = new ItmBench();
            b.Frame();
            b.Plugin.LendToHardwareTest();
            b.Plugin.TakeBackFromHardwareTest();
            mark = b.Wire.Count;
            b.Frame();
            Assert.Equal(ColdStart, Itm(b.Wire.Since(mark)));
        }

        [Fact]
        public void A_display_no_device_stopped_for_the_hand_over_is_stood_down_and_carries_nothing_through_the_test()
        {
            var b = new ItmBench().Synced();
            // Two displays on the session that are no registered device's to blank.
            // One has sent its bring-up and is waiting for the page to be confirmed.
            var waiting = new ItmLifecycleController(b.Session, 3);
            waiting.Start();
            b.Clock.T += 10;
            waiting.Tick(true);
            Assert.Equal(ItmLifecycleState.AwaitPush, waiting.State);
            // The other was told off inside its window, and its gate-off is still queued.
            b.Wire.Decline = report => report.Hex.StartsWith("FF050200", StringComparison.Ordinal);
            var off = new ItmLifecycleController(b.Session, 3);
            off.SetUserEnabled(false);
            off.Tick(false);
            b.Wire.Decline = null;
            Assert.Equal(ItmLifecycleState.Disabled, off.State);

            b.Plugin.LendToHardwareTest();
            Assert.Equal(ItmLifecycleState.Idle, waiting.State);
            Assert.Equal(ItmLifecycleState.Idle, off.State);
            b.Plugin.TakeBackFromHardwareTest();

            // Ticked on afterwards as if nothing had happened: past the push
            // deadline and its retries, and past the end of the window. No
            // queued gate-off, no retry, no second gate-off.
            int mark = b.Wire.Count;
            for (int t = 0; t < 14_000; t += 50)
            {
                b.Clock.T += 50;
                waiting.Tick(true);
                off.Tick(false);
            }
            Assert.Empty(b.Wire.Since(mark));
        }

        [Fact]
        public void A_gate_on_still_owed_and_unpaid_is_the_one_thing_a_display_carries_through_a_test()
        {
            var b = new ItmBench(blankWithoutAGame: true).SwitchedOffUntilAGame();
            // The wheel does not take the gate-on the hand-over sends.
            b.Wire.Decline = report => report.Hex.StartsWith("FF050201", StringComparison.Ordinal);
            b.Plugin.LendToHardwareTest();
            b.Wire.Decline = null;
            Assert.True(b.Display.ItmRestoreOwed);

            b.Plugin.TakeBackFromHardwareTest();
            Assert.True(b.Display.ItmRestoreOwed);            // still owed: nothing has paid it

            // The device stops being driven: it sends the gate-on itself, once.
            int mark = b.Wire.Count;
            b.Device.End();
            Assert.Equal(new[] { GateOn }, Itm(b.Wire.Since(mark)));
            Assert.False(b.Display.ItmRestoreOwed);
        }

        // ── 5. A removed device's gate-on ────────────────────────────────

        [Fact]
        public void A_removed_devices_gate_on_stays_recorded_in_the_session_and_is_paid_through_it_once()
        {
            var b = new ItmBench(blankWithoutAGame: true).SwitchedOffUntilAGame();
            var senders = new Senders(b);
            var display = b.Display;
            b.Wire.Decline = report => report.Hex.StartsWith("FF050201", StringComparison.Ordinal);
            b.Plugin.LendToHardwareTest();
            b.Wire.Decline = null;
            int mark = b.Wire.Count;

            // SimHub removes the device during the test. It may send nothing,
            // and its display is off the session, but the session still has
            // the gate-on as owed.
            b.Device.End();
            Assert.Empty(b.Wire.Since(mark));
            Assert.Equal(ItmLifecycleState.Idle, display.Lifecycle.State);
            Assert.True(display.ItmRestoreOwed);

            b.Plugin.TakeBackFromHardwareTest();

            var paid = Assert.Single(b.Wire.Sent().Skip(mark));
            Assert.StartsWith("FF050201", paid.Hex);
            Assert.Equal("fanabridge", senders.Of(paid));      // through the pause, like the rest
            Assert.True(senders.SentWhileLent(paid));          // ahead of anything FanaBridge sends of its own
            Assert.False(display.ItmRestoreOwed);              // and the session has it as paid

            // Once: not at the next hand-over, the next hand-back, or teardown.
            b.Plugin.LendToHardwareTest();
            b.Plugin.TakeBackFromHardwareTest();
            b.Plugin.FinalizePlugin();
            Assert.Single(Itm(b.Wire.Since(mark)));
        }

        [Fact]
        public void A_gate_on_left_with_the_plugin_twice_or_already_sent_is_sent_no_second_time()
        {
            var b = new ItmBench(blankWithoutAGame: true).SwitchedOffUntilAGame();
            var display = b.Display;
            b.Wire.Decline = report => report.Hex.StartsWith("FF050201", StringComparison.Ordinal);
            b.Plugin.LendToHardwareTest();
            b.Wire.Decline = null;
            int mark = b.Wire.Count;

            // The same display's gate-on, left with the plugin twice over.
            Assert.True(b.Plugin.TakeItmRestoreDebt(BaseIdentity.Of(b.Bench.Wheelbase), () => display.ItmRestoreOwed, display.RestoreItmIfOwed));
            Assert.True(b.Plugin.TakeItmRestoreDebt(BaseIdentity.Of(b.Bench.Wheelbase), () => display.ItmRestoreOwed, display.RestoreItmIfOwed));
            b.Plugin.TakeBackFromHardwareTest();
            Assert.Equal(new[] { GateOn }, b.Wire.Since(mark));

            // And one the display has sent for itself by the time the plugin comes to pay.
            var again = new ItmBench(blankWithoutAGame: true).SwitchedOffUntilAGame();
            again.Wire.Decline = report => report.Hex.StartsWith("FF050201", StringComparison.Ordinal);
            again.Plugin.LendToHardwareTest();
            again.Wire.Decline = null;
            var itsDisplay = again.Display;
            Assert.True(again.Plugin.TakeItmRestoreDebt(BaseIdentity.Of(again.Bench.Wheelbase), () => itsDisplay.ItmRestoreOwed, itsDisplay.RestoreItmIfOwed));
            mark = again.Wire.Count;
            using (((PausableTransport)again.Plugin.Transport).LetThisThreadThrough())
                Assert.True(itsDisplay.RestoreItmIfOwed());
            again.Plugin.TakeBackFromHardwareTest();
            Assert.Equal(new[] { GateOn }, again.Wire.Since(mark));
        }

        // ── A session something else is in ───────────────────────────────

        // Another thread in the session and staying there until disposed, as
        // a frame of a device held up inside its ITM work would be.
        private sealed class HeldSession : IDisposable
        {
            private readonly ManualResetEventSlim _release = new ManualResetEventSlim();
            private readonly Thread _holder;

            public HeldSession(ItmSession session)
            {
                using (var held = new ManualResetEventSlim())
                {
                    _holder = new Thread(() =>
                    {
                        lock (session.Sync)
                        {
                            held.Set();
                            _release.Wait(Wait);
                        }
                    });
                    _holder.Start();
                    Assert.True(held.Wait(Wait));
                }
            }

            public void Dispose()
            {
                _release.Set();
                _holder.Join();
                _release.Dispose();
            }
        }

        // SimHub can remove a device a moment before the hand-over, with a
        // frame of its still in the session. The hand-over no longer waits
        // for that device, so its own wait for the session has a limit too:
        // the start fails in time, and FanaBridge is not left paused.
        [Fact]
        public void A_hand_over_that_cannot_get_into_the_session_fails_in_bounded_time_and_leaves_nothing_paused()
        {
            var b = new ItmBench().Synced();
            // Removed: the hand-over neither waits for this device nor blanks it.
            b.Plugin.UnregisterDeviceInstance(b.Device);
            b.Plugin.HandOverWaitMs = 200;
            int failures = 0;

            using (new HeldSession(b.Session))
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.Throws<TimeoutException>(() => b.Plugin.LendToHardwareTest(null, () => failures++));
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "the hand-over waited " + watch.Elapsed);
            }

            Assert.Equal(1, failures);
            Assert.False(b.Plugin.HardwareTestActive);
            Assert.False(((PausableTransport)b.Plugin.Transport).IsPaused);
        }

        // The hand-back has the same limit, so nothing in the session can
        // keep FanaBridge paused. A removed device's gate-on is sent through
        // the session, so it is not attempted then either: it stays owed,
        // and is paid the next time.
        [Fact]
        public void A_hand_back_that_cannot_get_into_the_session_still_ends_the_loan_and_keeps_a_removed_devices_gate_on_for_later()
        {
            var b = new ItmBench(blankWithoutAGame: true).SwitchedOffUntilAGame();
            var display = b.Display;
            b.Wire.Decline = report => report.Hex.StartsWith("FF050201", StringComparison.Ordinal);
            b.Plugin.LendToHardwareTest();
            b.Wire.Decline = null;
            b.Device.End();
            Assert.True(display.ItmRestoreOwed);
            b.Plugin.HandOverWaitMs = 200;
            int mark = b.Wire.Count;

            using (new HeldSession(b.Session))
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                b.Plugin.TakeBackFromHardwareTest();
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "the hand-back waited " + watch.Elapsed);
                Assert.False(b.Plugin.HardwareTestActive);
                Assert.False(((PausableTransport)b.Plugin.Transport).IsPaused);
                Assert.Empty(b.Wire.Since(mark));
            }
            Assert.True(display.ItmRestoreOwed);

            // Paid with the next hand-over's blank, and once.
            b.Plugin.LendToHardwareTest();
            Assert.Equal(new[] { GateOn }, Itm(b.Wire.Since(mark)));
            b.Plugin.TakeBackFromHardwareTest();
            Assert.Single(Itm(b.Wire.Since(mark)));
        }

        // ── 6. The lab's own session and the plugin's ────────────────────

        // The lab's ITM lifecycle is built the old way, on an encoder, which
        // gives it a session of its own that sends through the lab's gate
        // guard and reads nothing. The replies it acts on are read for it,
        // off the connection, and handed to it alone.
        [Fact]
        public async Task The_labs_own_itm_session_and_the_plugins_are_never_at_work_at_the_same_time()
        {
            var b = new ItmBench();
            var (sent, who, rig, during, subscriptionsDuring) = await RunATest(b);

            // Every ITM command on the wire, by whose it was: the plugin's
            // session, then the lab's, then the plugin's again. Never mixed.
            var order = sent.Where(IsItm).Select(who.Of).ToArray();
            var runs = order.Where((w, i) => i == 0 || order[i - 1] != w).ToArray();
            Assert.Equal(new[] { "fanabridge", "lab", "fanabridge" }, runs);

            // Sending. The lab's were all sent while the base was lent, from
            // the session's thread; the plugin's were all sent while it was
            // not, from the device's.
            var itm = sent.Where(IsItm).ToArray();
            Assert.All(itm.Where(r => who.Of(r) == "lab"), r => { Assert.True(who.SentWhileLent(r)); Assert.Equal(rig, r.Thread); });
            Assert.All(itm.Where(r => who.Of(r) == "fanabridge"), r => { Assert.False(who.SentWhileLent(r)); Assert.NotEqual(rig, r.Thread); });

            // Reading. The base's answer to the lab's page set reached the
            // lab, which then wrote its value...
            Assert.Contains(itm, r => who.Of(r) == "lab" && r.Hex.StartsWith("FF0501", StringComparison.Ordinal));
            // ...and never the plugin's display, which stood idle, holding
            // nothing, however often it was driven or asked to read.
            Assert.Equal(ItmLifecycleState.Idle, during);
            Assert.Equal(0, subscriptionsDuring);
        }

        [Fact]
        public void A_display_built_the_labs_way_has_a_session_of_its_own_that_reads_nothing()
        {
            var b = new ItmBench();
            var labs = new ItmLifecycleController(new ItmEncoder(b.Bench.Wheelbase.Transport), 3, () => b.Clock.T);

            Assert.NotSame(b.Session, labs.Session);
            b.Push(1);
            int pushed = b.Wire.Itm.PendingCount;
            labs.Start();
            labs.ReadReplies();
            labs.Tick(true);
            Assert.Equal(pushed, b.Wire.Itm.PendingCount);
            Assert.Equal(0, labs.SubscriptionCount);
        }

        // ── The pause keeps what the session needs of a reply ────────────

        [Fact]
        public void A_reply_read_through_the_pause_keeps_the_time_it_was_read_off_the_device()
        {
            var wire = new WireLog();
            var output = new PausableTransport(wire);
            var stamped = Assert.IsAssignableFrom<FanaBridge.Core.Transport.IStampedReportStream>(output.ItmReports);
            wire.Itm.Enqueue(new byte[64].With(0xFF, 0x05, 0x01), readAtMs: 4_321);
            wire.Itm.Enqueue(new byte[64].With(0xFF, 0x05, 0x01), readAtMs: 4_400);

            Assert.Equal(64, stamped.TryRead(new byte[64], 0, out long readAt));
            Assert.Equal(4_321, readAt);

            output.Pause();
            Assert.Equal(-1, stamped.TryRead(new byte[64], 0, out _));
            Assert.Equal(1, wire.Itm.PendingCount);
        }
    }
}
