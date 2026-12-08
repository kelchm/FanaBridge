using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FanaBridge.Core.Display.Catalog;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Core.Display.Session;
using FanaBridge.Core.Transport;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Core.Display.Session
{
    /// <summary>
    /// <see cref="ItmSession"/>: the part of driving an ITM display that belongs to the
    /// connection. The lifecycle suite (<see cref="ItmLifecycleControllerTests"/>) pins what a
    /// display sends, through the one-display constructor; these pin that a display on a
    /// connection's session sends the same, that what one display has asked for is never
    /// sent for another, and what the session adds: one reader of the firmware's replies,
    /// routed by display id, and one lock.
    /// </summary>
    public class ItmSessionTests
    {
        // ── Test doubles ─────────────────────────────────────────────────

        private sealed class Clock { public long T; public long Now() => T; }

        // Records every col03 write with when it was made and whether it was accepted.
        private sealed class Wire : IDeviceTransport
        {
            private readonly Func<long> _now;
            public Wire(Func<long> now) { _now = now; }

            public FakeReportStream Itm { get; } = new FakeReportStream();
            public List<string> Trace { get; } = new List<string>();
            // Every write by name, in order: "page 3:2" is a page set for display 3 to page 2.
            public List<string> Commands { get; } = new List<string>();
            public List<byte[]> Accepted { get; } = new List<byte[]>();
            public Func<byte[], bool>? Decide { get; set; }

            public bool SendCol03(byte[] data)
            {
                var copy = (byte[])data.Clone();
                bool ok = Decide?.Invoke(copy) ?? true;
                Trace.Add(_now() + (ok ? " " : " declined ") + BitConverter.ToString(copy, 0, 8));
                Commands.Add(Name(copy) + (ok ? "" : " (declined)"));
                if (ok) Accepted.Add(copy);
                return ok;
            }

            public bool IsConnected => true;
            public int Col03MaxInputReportLength => 64;
            public bool SendCol01(byte[] data) => true;
            public IReportStream IdentityReports => FakeReportStream.Empty;
            public IReportStream ItmReports => Itm;
            public IReportStream SrmReports => FakeReportStream.Empty;
            public IReportStream TuningReports => FakeReportStream.Empty;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col01MaxInputReportLength => 34;
            public IDisposable BeginBatch() => new NoOp();
            private sealed class NoOp : IDisposable { public void Dispose() { } }
        }

        // ── Wire frame classifiers (col03: [0]=0xFF, [1]=class, [2]=subcmd) ──
        private static bool IsGateOn(byte[] r) => r[1] == 0x05 && r[2] == 0x02 && r[3] == 0x01;
        private static bool IsGateOff(byte[] r) => r[1] == 0x05 && r[2] == 0x02 && r[3] == 0x00;
        private static bool IsEnable(byte[] r) => r[1] == 0x02 && r[2] == 0x02;
        private static bool IsPageSet(byte[] r) => r[1] == 0x05 && r[2] == 0x04;
        private static bool IsReset(byte[] r) => r[1] == 0x05 && r[2] == 0x05 && r[3] == 0x01;
        private static bool IsValueUpdate(byte[] r) => r[1] == 0x05 && r[2] == 0x01;

        private static string Name(byte[] r) =>
            IsGateOn(r) ? "gate-on"
            : IsGateOff(r) ? "gate-off"
            : IsEnable(r) ? "enable"
            : IsReset(r) ? "reset"
            : IsPageSet(r) ? "page " + r[3] + ":" + r[4]
            : BitConverter.ToString(r, 0, 4);

        // ── Push builders ────────────────────────────────────────────────

        private static List<ItmSubscription> PushFor(byte page, byte deviceId = 3)
        {
            var info = ItmDeviceCatalog.PagesFor(deviceId).First(p => p.Number == page);
            var list = new List<ItmSubscription>();
            for (int i = 0; i < info.Params.Count; i++)
                list.Add(new ItmSubscription((byte)i, info.Params[i], 0x12));
            return list;
        }

        private static List<ItmSubscription> UnsubAll(int handles = 16)
        {
            var list = new List<ItmSubscription>();
            for (int i = 0; i < handles; i++)
                list.Add(new ItmSubscription((byte)i, ItmParam.Unsubscribe));
            return list;
        }

        // What the firmware pushes when the display moves to a page: everything dropped,
        // then the page's parameters.
        private static List<ItmSubscription> ChangeTo(byte page, byte deviceId = 3)
            => UnsubAll().Concat(PushFor(page, deviceId)).ToList();

        // One col03-IN subscription report: FF 05 01, then [display id][handle][id lo][id hi][type].
        private static byte[] Report(params (byte DeviceId, ItmSubscription Entry)[] entries)
        {
            Assert.True(entries.Length <= 12, "a 64-byte report holds 12 entries");
            var r = new byte[64];
            r[0] = 0xFF; r[1] = 0x05; r[2] = 0x01;
            int pos = 3;
            foreach (var (deviceId, e) in entries)
            {
                r[pos++] = deviceId;
                r[pos++] = (byte)(0x80 | e.Handle);
                r[pos++] = (byte)(e.ParamId & 0xFF);
                r[pos++] = (byte)(e.ParamId >> 8);
                r[pos++] = e.DataType;
            }
            return r;
        }

        private static byte[] Report(byte deviceId, IEnumerable<ItmSubscription> entries)
            => Report(entries.Select(e => (deviceId, e)).ToArray());

        private static IEnumerable<List<ItmSubscription>> ReportSized(IReadOnlyList<ItmSubscription> entries)
        {
            for (int i = 0; i < entries.Count; i += 12)
                yield return entries.Skip(i).Take(12).ToList();
        }

        // ── One display, two ways of building it ─────────────────────────

        // A display and everything it talks to. Alone: the one-display constructor, pushes
        // handed straight to the display. OnSession: a session over the transport, pushes
        // arriving as reports on the transport's ITM stream and read by the session.
        private sealed class Rig
        {
            public readonly Clock Clock = new Clock();
            public readonly Wire Wire;
            public readonly List<string> Log = new List<string>();
            public readonly ItmLifecycleController C;
            public readonly ItmSession? Session;
            private readonly bool _deaf;

            private Rig(bool onSession, bool deaf, Func<bool>? repliesWithheld)
            {
                Wire = new Wire(Clock.Now);
                _deaf = deaf;
                if (onSession)
                {
                    Session = new ItmSession(Wire, repliesWithheld, Clock.Now);
                    C = new ItmLifecycleController(Session, 3, Log.Add);
                }
                else
                {
                    C = new ItmLifecycleController(new ItmEncoder(Wire), 3, Clock.Now, Log.Add);
                }
            }

            public static Rig Alone(bool deaf = false) => new Rig(false, deaf, null);
            public static Rig OnSession(Func<bool>? repliesWithheld = null) => new Rig(true, false, repliesWithheld);

            public void Push(IReadOnlyList<ItmSubscription> entries)
            {
                foreach (var part in ReportSized(entries))
                {
                    if (Session != null)
                    {
                        Wire.Itm.Enqueue(Report(3, part));
                        C.ReadReplies();
                    }
                    else if (!_deaf)
                    {
                        C.OnPush(part);
                    }
                }
            }

            // A frame every 10 ms, as a device would run it: replies first, then the tick.
            public void Run(int ms, bool live = true)
            {
                for (int t = 0; t < ms; t += 10)
                {
                    Clock.T += 10;
                    if (Session != null)
                        C.ReadReplies();
                    C.Tick(live);
                }
            }

            public void RunUntil(Func<bool> reached, int withinMs, bool live = true)
            {
                for (int t = 0; t < withinMs && !reached(); t += 10)
                    Run(10, live);
                Assert.True(reached(), "not reached within " + withinMs + " ms: " + C.Describe());
            }
        }

        // Every state a single display goes through, with the transport declining writes
        // along the way. Checked as it goes, so it means the same on either rig.
        private static void WholeLife(Rig r)
        {
            var c = r.C;
            c.KeepOnDuringGame = true;
            c.VendorServiceAgeMs = () => long.MaxValue;   // Fanatec's service running, start unknown

            // Cold bring-up, the page set declined once.
            int declines = 0;
            r.Wire.Decide = f => !(IsPageSet(f) && declines++ == 0);
            c.Start();
            r.Run(30);
            r.Wire.Decide = null;
            Assert.Equal(ItmLifecycleState.AwaitPush, c.State);
            r.Push(PushFor(1));
            r.RunUntil(() => c.State == ItmLifecycleState.Synced, 200);
            Assert.Equal(1, c.CurrentPage);

            // A page change, confirmed.
            c.RequestPage(2);
            r.Run(100);
            r.Push(ChangeTo(2));
            r.RunUntil(() => c.State == ItmLifecycleState.Synced, 200);
            Assert.Equal(2, c.CurrentPage);

            // A page change nothing answers: both re-sends, flip away (answered) and back
            // (not), the gate cycle, unavailable, and the retry after the backoff, answered.
            c.RequestPage(3);
            r.RunUntil(() => c.Describe().Contains("flip-away"), 2_000);
            r.Run(20);
            r.Push(ChangeTo(1));
            r.RunUntil(() => c.Describe().Contains("flip-back"), 500);
            r.RunUntil(() => c.Describe().Contains("gate cycle"), 1_000);
            r.RunUntil(() => c.State == ItmLifecycleState.Unavailable, 2_000);
            r.RunUntil(() => c.State == ItmLifecycleState.Recovery, 6_000);
            r.Run(30);
            r.Push(ChangeTo(3));
            r.RunUntil(() => c.State == ItmLifecycleState.Synced, 500);
            Assert.Equal(3, c.CurrentPage);

            // The game ends (fields cleared) and another starts (back to the starting page).
            r.Run(50, live: false);
            r.Run(100, live: true);
            r.Push(ChangeTo(1));
            r.RunUntil(() => c.State == ItmLifecycleState.Synced, 500);
            Assert.Equal(1, c.CurrentPage);

            // The user's own ITM-off, which is not owed back, and on again.
            c.SetUserEnabled(false);
            r.Run(50);
            Assert.Equal(ItmLifecycleState.Disabled, c.State);
            Assert.False(c.ItmRestoreOwed);
            c.SetUserEnabled(true);
            r.Run(50);
            r.Push(PushFor(1));
            r.RunUntil(() => c.State == ItmLifecycleState.Synced, 500);

            // Off until a game starts, which is owed back. A wheel attached meanwhile is
            // told off again, and once more when the service has finished greeting it.
            c.SetUserEnabled(false, waitingForGame: true);
            r.Run(50, live: false);
            Assert.True(c.WaitingForGame);
            Assert.True(c.ItmRestoreOwed);
            r.Run(20_000, live: false);
            c.OnWheelChanged();
            r.Run(13_000, live: false);
            c.SetUserEnabled(true);
            r.Run(50);
            r.Push(PushFor(1));
            r.RunUntil(() => c.State == ItmLifecycleState.Synced, 500);
            Assert.False(c.ItmRestoreOwed);

            // A wheel change while synced: cold again. A drop to the Legacy page while the
            // service may still be at it is put right once its window has passed.
            c.OnWheelChanged();
            r.Run(30);
            r.Push(PushFor(1));
            r.RunUntil(() => c.State == ItmLifecycleState.Synced, 500);
            r.Run(1_000);
            r.Push(UnsubAll());
            r.RunUntil(() => c.Describe().Contains("back shortly"), 500);
            r.RunUntil(() => c.State == ItmLifecycleState.Switching, 15_000);
            r.Run(100);
            r.Push(PushFor(1));
            r.RunUntil(() => c.State == ItmLifecycleState.Synced, 500);
            Assert.Equal(1, c.CurrentPage);

            // Stopped part-way through a bring-up, after its gate-off: a gate-on is owed,
            // declined on the way out, and paid on the next try.
            c.OnWheelChanged();
            r.Wire.Decide = f => !IsPageSet(f);
            r.Run(30);
            Assert.True(c.ItmRestoreOwed);
            r.Wire.Decide = f => false;
            Assert.False(c.RestoreItmIfOwed());
            c.Stop();
            Assert.True(c.ItmRestoreOwed);
            r.Wire.Decide = null;
            Assert.True(c.RestoreItmIfOwed());
            Assert.False(c.ItmRestoreOwed);

            // Reconnect, then shut down while waiting for a game.
            c.Start();
            r.Run(30);
            r.Push(PushFor(1));
            r.RunUntil(() => c.State == ItmLifecycleState.Synced, 500);
            c.SetUserEnabled(false, waitingForGame: true);
            r.Run(30, live: false);
            Assert.True(c.RestoreItmIfOwed());
            c.Stop();
            Assert.Equal(ItmLifecycleState.Idle, c.State);
        }

        // A display nothing ever answers: bring-up, the whole ladder, and the backoff retries.
        private static void NeverAnswered(Rig r)
        {
            var c = r.C;
            c.Start();
            r.Run(30);
            r.Push(PushFor(1));          // pushed, and never delivered
            r.Run(2_000);
            Assert.Equal(ItmLifecycleState.Unavailable, c.State);
            r.Push(PushFor(1));
            r.Run(40_000);               // the 5 s and 30 s retries
            Assert.NotEqual(ItmLifecycleState.Synced, c.State);
            Assert.Equal(0, c.SubscriptionCount);
        }

        // ── One display through a session ────────────────────────────────

        [Fact]
        public void OneDisplayOnASession_SendsWhatTheOneDisplayConstructorSends()
        {
            var alone = Rig.Alone();
            var onSession = Rig.OnSession();

            WholeLife(alone);
            WholeLife(onSession);

            // The same writes, accepted and declined, in the same order at the same times.
            Assert.Equal(alone.Wire.Trace, onSession.Wire.Trace);
            Assert.Equal(alone.Log, onSession.Log);

            // ...and the scenario did go everywhere it says.
            Assert.True(alone.Wire.Trace.Count > 50, "only " + alone.Wire.Trace.Count + " writes");
            Assert.Contains(alone.Wire.Accepted, IsReset);
            Assert.Contains(alone.Wire.Accepted, IsEnable);
            Assert.True(alone.Wire.Accepted.Count(IsGateOff) >= 6);
            Assert.True(alone.Wire.Accepted.Count(IsGateOn) >= 6);
            Assert.True(alone.Wire.Accepted.Count(IsPageSet) >= 12);
            Assert.Contains(alone.Wire.Trace, line => line.Contains(" declined "));
            Assert.Equal(0, onSession.Wire.Itm.PendingCount);
        }

        [Fact]
        public void ASessionThatOnlySends_ReadsNothingFromTheTransport()
        {
            // The one-display constructor's session must leave the transport's replies to
            // whoever feeds the display: reading them here would take them from that reader.
            var r = Rig.Alone();
            r.Wire.Itm.Enqueue(Report(3, PushFor(1)));
            r.C.Start();
            r.C.ReadReplies();
            r.C.Tick(true);

            Assert.Equal(0, r.Wire.Itm.ReadCount);
            Assert.Equal(1, r.Wire.Itm.PendingCount);
            Assert.Equal(0, r.C.SubscriptionCount);
        }

        // ── The gate-on owed at exit ─────────────────────────────────────

        [Fact]
        public void GateOffUntilAGameStarts_IsOwedAGateOn_AndTheUsersOwnOffIsNot()
        {
            var r = Rig.OnSession();
            r.C.SetUserEnabled(false, waitingForGame: true);
            r.Run(10, live: false);
            Assert.Single(r.Wire.Accepted, IsGateOff);
            Assert.True(r.C.ItmRestoreOwed);

            // The same display, now off because the user said so: nothing is sent, and
            // the off already on the wheel is no longer owed back.
            r.C.SetUserEnabled(false);
            Assert.False(r.C.ItmRestoreOwed);
            Assert.False(r.C.RestoreItmIfOwed());
            Assert.DoesNotContain(r.Wire.Accepted, IsGateOn);

            r.C.SetUserEnabled(false, waitingForGame: true);
            Assert.True(r.C.ItmRestoreOwed);
            r.C.Stop();                                  // the device stops: still owed
            Assert.True(r.C.RestoreItmIfOwed());
            Assert.Single(r.Wire.Accepted, IsGateOn);
            Assert.False(r.C.RestoreItmIfOwed());        // paid once
            Assert.Single(r.Wire.Accepted, IsGateOn);
        }

        [Fact]
        public void WhatIsOwed_IsKeptPerDisplay_AcrossAnotherDisplaysGateOn()
        {
            // Two devices on one connection, one wheel at a time. The gate setting lives on
            // the wheel: the device whose wheel was taken off while gated off still owes
            // that wheel a gate-on, whatever the next wheel's bring-up did to its own.
            var clock = new Clock();
            var wire = new Wire(clock.Now);
            var session = new ItmSession(wire, null, clock.Now);
            var first = new ItmLifecycleController(session, 3);
            var second = new ItmLifecycleController(session, 4);

            first.SetUserEnabled(false, waitingForGame: true);
            first.Tick(false);
            first.Stop();
            Assert.True(first.ItmRestoreOwed);

            second.Start();
            second.Tick(true);
            Assert.Single(wire.Accepted, IsGateOn);      // the second display's bring-up
            Assert.False(second.ItmRestoreOwed);
            Assert.True(first.ItmRestoreOwed);

            wire.Accepted.Clear();
            Assert.True(first.RestoreItmIfOwed());
            Assert.Single(wire.Accepted, IsGateOn);
            Assert.False(first.ItmRestoreOwed);
        }

        // ── Replies ──────────────────────────────────────────────────────

        [Fact]
        public void Replies_AreRoutedByDisplayId()
        {
            var clock = new Clock();
            var wire = new Wire(clock.Now);
            var session = new ItmSession(wire, null, clock.Now);
            var wheel = new ItmLifecycleController(session, 3);
            var bentley = new ItmLifecycleController(session, 4);
            var wheelReadAt = new List<long>();
            var bentleyReadAt = new List<long>();
            wheel.PushReadAt = wheelReadAt.Add;
            bentley.PushReadAt = bentleyReadAt.Add;
            wheel.ReadReplies();
            bentley.ReadReplies();

            // One report with entries for three displays, then one for the wheel alone.
            wire.Itm.Enqueue(Report(
                (1, new ItmSubscription(0, ItmParam.Speed, 0x14)),
                (3, new ItmSubscription(0, ItmParam.Gear, 0x12)),
                (4, new ItmSubscription(0, ItmParam.Rpm, 0x16)),
                (3, new ItmSubscription(1, ItmParam.Lap, 0x12))), readAtMs: 1_000);
            wire.Itm.Enqueue(Report(
                (3, new ItmSubscription(2, ItmParam.Position, 0x12))), readAtMs: 1_040);

            wheel.ReadReplies();   // one pass serves every display on the session

            Assert.Equal(
                new[] { ItmParam.Gear, ItmParam.Lap, ItmParam.Position },
                wheel.Subscriptions.Select(kv => kv.Value.ParamId).ToArray());
            Assert.Equal(
                new[] { ItmParam.Rpm },
                bentley.Subscriptions.Select(kv => kv.Value.ParamId).ToArray());
            // Each is told when its own pushes were read, and only those.
            Assert.Equal(new long[] { 1_000, 1_040 }, wheelReadAt);
            Assert.Equal(new long[] { 1_000 }, bentleyReadAt);
            Assert.Equal(0, wire.Itm.PendingCount);
        }

        [Fact]
        public void AStoppedDisplay_GetsNoReplies()
        {
            var clock = new Clock();
            var wire = new Wire(clock.Now);
            var session = new ItmSession(wire, null, clock.Now);
            var driven = new ItmLifecycleController(session, 3);
            var stopped = new ItmLifecycleController(session, 3);
            stopped.ReadReplies();
            stopped.Stop();

            wire.Itm.Enqueue(Report(3, PushFor(1)));
            driven.ReadReplies();

            Assert.True(driven.SubscriptionCount > 0);
            Assert.Equal(0, stopped.SubscriptionCount);
        }

        [Fact]
        public void DiscardReplies_DropsWhatWasPushedBeforeAWheelChange_AndNothingAfter()
        {
            var r = Rig.OnSession();
            r.C.Start();
            r.Run(10);
            Assert.Equal(ItmLifecycleState.AwaitPush, r.C.State);

            // The old wheel's page-1 push is still waiting when the wheel changes. Left
            // there, it would confirm the new wheel's bring-up.
            r.Wire.Itm.Enqueue(Report(3, PushFor(1)));
            r.Session!.DiscardReplies();
            r.C.OnWheelChanged();
            r.Run(100);
            Assert.Equal(0, r.C.SubscriptionCount);
            Assert.NotEqual(ItmLifecycleState.Synced, r.C.State);

            // The new wheel's own push, after the change, is read as usual.
            r.Wire.Itm.Enqueue(Report(3, PushFor(1)));
            r.RunUntil(() => r.C.State == ItmLifecycleState.Synced, 500);
        }

        [Fact]
        public void OnePass_ReadsNoMoreThanTheTransportsQueueHolds()
        {
            var r = Rig.OnSession();
            for (int i = 0; i < 100; i++)
                r.Wire.Itm.Enqueue(Report(3, PushFor(1)));

            r.C.ReadReplies();
            Assert.Equal(36, r.Wire.Itm.PendingCount);
            r.C.ReadReplies();
            Assert.Equal(0, r.Wire.Itm.PendingCount);
        }

        // ── Behind an SRM converter ──────────────────────────────────────

        [Fact]
        public void RepliesWithheld_TheDisplaySendsWhatItSendsWhenNothingAnswers()
        {
            // Behind an SRM converter the firmware's replies have never been collected, so a
            // display there runs its bring-up, the retries and the backoff without ever being
            // confirmed. The session must leave that exactly as it is: the replies stay
            // unread, and the display sends what a display that hears nothing sends.
            var deaf = Rig.Alone(deaf: true);
            var behindConverter = Rig.OnSession(repliesWithheld: () => true);

            NeverAnswered(deaf);
            NeverAnswered(behindConverter);

            Assert.Equal(deaf.Wire.Trace, behindConverter.Wire.Trace);
            Assert.Equal(deaf.Log, behindConverter.Log);
            Assert.Contains(deaf.Wire.Accepted, IsGateOn);
            Assert.Equal(0, behindConverter.Wire.Itm.ReadCount);
            Assert.Equal(2, behindConverter.Wire.Itm.PendingCount);
        }

        [Fact]
        public void RepliesWithheld_IsAskedOnEveryPass()
        {
            bool withheld = true;
            var r = Rig.OnSession(repliesWithheld: () => withheld);
            r.Wire.Itm.Enqueue(Report(3, PushFor(1)));

            r.C.ReadReplies();
            Assert.Equal(0, r.C.SubscriptionCount);

            withheld = false;
            r.C.ReadReplies();
            Assert.True(r.C.SubscriptionCount > 0);
        }

        // ── What the session keeps apart for each display ────────────────

        // Two displays on one connection's session: the wheel's (id 3, starting on page 2)
        // and another (id 4, starting on page 1), so a page set shows whose it is.
        private sealed class Pair
        {
            public readonly Clock Clock = new Clock();
            public readonly Wire Wire;
            public readonly ItmSession Session;
            public readonly ItmLifecycleController First;
            public readonly ItmLifecycleController Second;

            public Pair()
            {
                Wire = new Wire(Clock.Now);
                Session = new ItmSession(Wire, null, Clock.Now);
                First = new ItmLifecycleController(Session, 3) { DefaultPage = 2 };
                Second = new ItmLifecycleController(Session, 4) { DefaultPage = 1 };
            }

            // What one call puts on the wire.
            public string[] Sent(Action call)
            {
                int before = Wire.Commands.Count;
                call();
                return Wire.Commands.Skip(before).ToArray();
            }

            // Starts the first display with FF 02 02 declined: its bring-up stops after the
            // gate-off, with the enable, the page set and the gate-on still queued.
            public void StartFirst_StuckAfterItsGateOff()
            {
                Wire.Decide = f => !IsEnable(f);
                First.Start();
                Assert.Equal(new[] { "reset", "gate-off", "enable (declined)" }, Sent(() => First.Tick(true)));
                Wire.Decide = null;
            }
        }

        private static readonly string[] FirstsBringUp = { "reset", "gate-off", "enable", "page 3:2", "gate-on" };
        private static readonly string[] FirstsRest = { "enable", "page 3:2", "gate-on" };
        private static readonly string[] SecondsBringUp = { "reset", "gate-off", "enable", "page 4:1", "gate-on" };

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ADisplaysCommands_GoOutOnlyOnItsOwnTick_WhicheverIsUpdatedFirst(bool secondFirst)
        {
            var p = new Pair();
            p.StartFirst_StuckAfterItsGateOff();
            p.Second.Start();

            if (secondFirst)
            {
                // The second display's tick sends its own bring-up, whole, and nothing of
                // the three commands the first still has queued.
                Assert.Equal(SecondsBringUp, p.Sent(() => p.Second.Tick(true)));
                Assert.Equal(ItmLifecycleState.AwaitPush, p.Second.State);
                Assert.Equal(ItmLifecycleState.BringUp, p.First.State);
                Assert.Equal(FirstsRest, p.Sent(() => p.First.Tick(true)));
            }
            else
            {
                Assert.Equal(FirstsRest, p.Sent(() => p.First.Tick(true)));
                Assert.Equal(ItmLifecycleState.AwaitPush, p.First.State);
                Assert.Equal(SecondsBringUp, p.Sent(() => p.Second.Tick(true)));
            }

            Assert.Equal(ItmLifecycleState.AwaitPush, p.First.State);
            Assert.Equal(ItmLifecycleState.AwaitPush, p.Second.State);
            Assert.Empty(p.Sent(() => { p.First.Tick(true); p.Second.Tick(true); }));
        }

        [Fact]
        public void ADisplayThatStops_TakesItsQueuedCommandsWithIt()
        {
            var p = new Pair();
            p.StartFirst_StuckAfterItsGateOff();
            p.Second.Start();

            // The device stops its display with three commands still queued. Nobody sends
            // them: not the other display's tick, and not its own once it has stopped.
            Assert.Empty(p.Sent(p.First.Stop));
            Assert.Equal(SecondsBringUp, p.Sent(() => p.Second.Tick(true)));
            Assert.Empty(p.Sent(() => p.First.Tick(true)));

            // Started again, it sends one whole bring-up and nothing left over from before.
            p.First.Start();
            Assert.Equal(FirstsBringUp, p.Sent(() => p.First.Tick(true)));
        }

        [Fact]
        public void ADisplayDroppingWhatItWasDoing_DropsOnlyItsOwnQueuedCommands()
        {
            var p = new Pair();
            p.StartFirst_StuckAfterItsGateOff();
            p.Wire.Decide = f => !IsEnable(f);
            p.Second.Start();
            Assert.Equal(new[] { "reset", "gate-off", "enable (declined)" }, p.Sent(() => p.Second.Tick(true)));
            p.Wire.Decide = null;

            // Told off, the first display drops its three and sends the gate-off alone. The
            // second display's three are still there for its own tick.
            p.First.SetUserEnabled(false);
            Assert.Equal(new[] { "gate-off" }, p.Sent(() => p.First.Tick(false)));
            Assert.Equal(new[] { "enable", "page 4:1", "gate-on" }, p.Sent(() => p.Second.Tick(true)));

            // A wheel change starts the second display over: one whole bring-up, with nothing
            // of the first's mixed in. Its page set waits out its own last one.
            p.Clock.T = 100;
            p.Second.OnWheelChanged();
            Assert.Equal(SecondsBringUp, p.Sent(() => p.Second.Tick(true)));
            Assert.Empty(p.Sent(() => p.First.Tick(false)));
        }

        [Fact]
        public void AnotherDisplaysGateOn_DoesNotSettleWhatADisplayStillOnTheSessionIsOwed()
        {
            // A wheel swap seen first by the arriving wheel's device: the departing device
            // has not been stopped yet, is gated off, and has its own gate-on still queued.
            var p = new Pair();
            p.StartFirst_StuckAfterItsGateOff();
            Assert.True(p.First.ItmRestoreOwed);

            p.Second.Start();
            Assert.Equal(SecondsBringUp, p.Sent(() => p.Second.Tick(true)));
            Assert.False(p.Second.ItmRestoreOwed);
            Assert.True(p.First.ItmRestoreOwed);         // that gate-on was the second's own

            // Stopped, it is still owed, and stopping sends nothing.
            Assert.Empty(p.Sent(p.First.Stop));
            Assert.True(p.First.ItmRestoreOwed);
            Assert.Empty(p.Sent(() => p.Second.Tick(true)));
            Assert.True(p.First.ItmRestoreOwed);

            // Paid only by a gate-on sent for it, once.
            Assert.Equal(new[] { "gate-on" }, p.Sent(() => Assert.True(p.First.RestoreItmIfOwed())));
            Assert.False(p.First.ItmRestoreOwed);
            Assert.Empty(p.Sent(() => Assert.False(p.First.RestoreItmIfOwed())));
        }

        [Fact]
        public void ADisplayThatJoins_KeepsNoDistanceFromAnothersPageSet()
        {
            var p = new Pair();
            p.First.Start();
            Assert.Equal(FirstsBringUp, p.Sent(() => p.First.Tick(true)));     // its page set goes at 0

            // 10 ms later a second display joins. Its page set has none of its own to keep
            // its distance from, so its bring-up goes out whole, as a new controller's did.
            p.Clock.T = 10;
            p.Second.Start();
            Assert.Equal(SecondsBringUp, p.Sent(() => p.Second.Tick(true)));
            Assert.Equal(new[] { "0", "10" },
                p.Wire.Trace.Where(l => l.Contains("FF-05-04")).Select(l => l.Split(' ')[0]).ToArray());
        }

        [Fact]
        public void EachDisplay_KeepsItsDistanceFromItsOwnLastPageSet()
        {
            var p = new Pair();
            p.First.Start();
            p.First.Tick(true);                          // the first's page set at 0
            p.Clock.T = 60;
            p.Second.Start();
            p.Second.Tick(true);                         // the second's at 60

            // The first starts over at 70: its page set waits until 100, 100 ms after its
            // own last one, although the second's went only 40 ms before that.
            p.Clock.T = 70;
            p.First.OnWheelChanged();
            Assert.Equal(new[] { "reset", "gate-off", "enable" }, p.Sent(() => p.First.Tick(true)));
            p.Clock.T = 90;
            Assert.Empty(p.Sent(() => p.First.Tick(true)));
            p.Clock.T = 100;
            Assert.Equal(new[] { "page 3:2", "gate-on" }, p.Sent(() => p.First.Tick(true)));

            // The second starts over at 110: it waits until 160 for its own, although the
            // first's went at 100.
            p.Clock.T = 110;
            p.Second.OnWheelChanged();
            Assert.Equal(new[] { "reset", "gate-off", "enable" }, p.Sent(() => p.Second.Tick(true)));
            p.Clock.T = 150;
            Assert.Empty(p.Sent(() => p.Second.Tick(true)));
            p.Clock.T = 160;
            Assert.Equal(new[] { "page 4:1", "gate-on" }, p.Sent(() => p.Second.Tick(true)));
        }

        [Fact]
        public void ADriverReplacedWithinThePageSetSpacing_SendsItsWholeBringUpAtOnce()
        {
            // A profile override that retargets the display id stops the old driver and
            // builds a new one on the same connection, here 10 ms after a page set.
            var p = new Pair();
            p.First.Start();
            p.First.Tick(true);                          // page set at 0
            p.First.Stop();

            p.Clock.T = 10;
            var replacement = new ItmLifecycleController(p.Session, 1) { DefaultPage = 2 };
            replacement.Start();
            Assert.Equal(new[] { "reset", "gate-off", "enable", "page 1:2", "gate-on" },
                p.Sent(() => replacement.Tick(true)));
            p.Clock.T = 100;
            Assert.Empty(p.Sent(() => replacement.Tick(true)));
        }

        [Fact]
        public void ADisplayThatStopsAndStartsAgain_StillKeepsItsDistanceFromItsOwnLastPageSet()
        {
            // The same driver reconnecting within the spacing, as it always has: a display's
            // distance from its own last page set outlasts a stop.
            var p = new Pair();
            p.First.Start();
            p.First.Tick(true);                          // page set at 0
            p.First.Stop();

            p.Clock.T = 10;
            p.First.Start();
            Assert.Equal(new[] { "reset", "gate-off", "enable" }, p.Sent(() => p.First.Tick(true)));
            p.Clock.T = 90;
            Assert.Empty(p.Sent(() => p.First.Tick(true)));
            p.Clock.T = 100;
            Assert.Equal(new[] { "page 3:2", "gate-on" }, p.Sent(() => p.First.Tick(true)));
        }

        // ── What the session shares between displays ─────────────────────

        [Fact]
        public void ADisplayThatJoins_WaitsOutItsOwnWindow_AndLeavesAnothersOffAgainTimeAlone()
        {
            // The window after Fanatec's service greets the connection is the session's. A
            // display that joins opens its own as it joins, which ends no sooner than one
            // already open: it goes off again when a display alone would, and the display
            // that was there goes off again when it was going to.
            var p = new Pair();
            p.First.VendorServiceAgeMs = () => long.MaxValue;
            int window = p.First.SettleWindowMs;

            p.First.SetUserEnabled(false);               // off at 0, and again at the window's end
            Assert.Equal(new[] { "gate-off" }, p.Sent(() => p.First.Tick(false)));

            p.Clock.T = 5_000;
            p.Second.SetUserEnabled(false);              // joins 5 s in
            Assert.Equal(new[] { "gate-off" }, p.Sent(() => p.Second.Tick(false)));

            var offAgain = new List<string>();
            for (p.Clock.T = 5_010; p.Clock.T <= 5_000 + window + 100; p.Clock.T += 10)
            {
                if (p.Sent(() => p.First.Tick(false)).Length > 0) offAgain.Add("first at " + p.Clock.T);
                if (p.Sent(() => p.Second.Tick(false)).Length > 0) offAgain.Add("second at " + p.Clock.T);
            }
            Assert.Equal(new[] { "first at " + window, "second at " + (5_000 + window) }, offAgain);
        }

        [Fact]
        public void ADisplayNotOnTheSession_StoppingAgain_LeavesAnothersWindowAlone()
        {
            // A device whose wheel is long gone is stopped again when it is torn down. That
            // must not close the window the display now on the session is waiting out.
            var r = Rig.OnSession();
            var gone = new ItmLifecycleController(r.Session!, 3);
            r.C.VendorServiceAgeMs = () => long.MaxValue;

            r.C.SetUserEnabled(false);                   // off, and off again after the window
            r.Run(10);
            Assert.Single(r.Wire.Accepted, IsGateOff);

            gone.Stop();
            r.Run(r.C.SettleWindowMs);
            Assert.Equal(2, r.Wire.Accepted.Count(IsGateOff));
        }

        // ── The lock ─────────────────────────────────────────────────────

        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        public static IEnumerable<object[]> Sends => new[]
        {
            new object[] { "tick" },
            new object[] { "values" },
            new object[] { "suffixes" },
            new object[] { "gate-on owed" },
        };

        [Theory]
        [MemberData(nameof(Sends))]
        public void NothingIsSent_WhileAnotherThreadHoldsTheSession(string send)
        {
            var r = Rig.OnSession();
            // Owing a gate-on, with a bring-up waiting to be sent.
            r.C.SetUserEnabled(false, waitingForGame: true);
            r.C.Tick(false);
            r.C.SetUserEnabled(true);
            r.Wire.Accepted.Clear();

            Action call;
            switch (send)
            {
                case "tick": call = () => r.C.Tick(true); break;
                case "values":
                    call = () => r.Session!.SendValues(new[] { ItmValue.UInt8(0, ItmParam.Gear, 3) }, 3);
                    break;
                case "suffixes":
                    call = () => r.Session!.SetParamDefs(new[] { ItmParamDef.WithSuffix(0x80, "L") }, 3);
                    break;
                default: call = () => r.C.RestoreItmIfOwed(); break;
            }

            ContendedCall contended;
            lock (r.Session!.Sync)
            {
                contended = ContendedCall.StartAndWaitUntilBlockedOrDone(call, Patience);
                Assert.True(contended.IsAlive, send + " did not wait for the session");
                Assert.Empty(r.Wire.Accepted);
            }

            Assert.True(contended.Join(Patience));
            Assert.NotEmpty(r.Wire.Accepted);
        }

        [Fact]
        public void AnotherDevicesSend_WaitsForAWholeProcedure_AndCannotLandInsideIt()
        {
            // The first device's bring-up is five writes. Its second is held inside the
            // transport; a second device then sends values. They must come after all five,
            // and the held write must still be the gate-off it was when it went in.
            var transport = new GatedTransport { GateOnWrite = 2 };
            var session = new ItmSession(transport);
            var first = new ItmLifecycleController(session, 3);
            first.Start();

            var bringUp = ContendedCall.StartAndWaitUntilBlockedOrDone(() => first.Tick(true), Patience);
            Assert.True(transport.Entered.Wait(Patience));
            var values = ContendedCall.StartAndWaitUntilBlockedOrDone(
                () => session.SendValues(new[] { ItmValue.UInt8(0, ItmParam.Gear, 3) }, 4), Patience);
            Assert.True(values.IsAlive, "the second device did not wait for the session");

            transport.Release();
            Assert.True(bringUp.Join(Patience));
            Assert.True(values.Join(Patience));

            var writes = transport.Writes;
            Assert.Equal(6, writes.Length);
            Assert.True(IsReset(writes[0]));
            Assert.True(IsGateOff(writes[1]));
            Assert.True(IsGateOff(transport.GatedWrite));
            Assert.True(IsEnable(writes[2]));
            Assert.True(IsPageSet(writes[3]));
            Assert.True(IsGateOn(writes[4]));
            Assert.True(IsValueUpdate(writes[5]));
            Assert.Equal(4, writes[5][3]);
        }

        // A transport with a write lock of its own, as the real one has: a send waits for
        // whoever holds a batch.
        private sealed class LockedTransport : IDeviceTransport
        {
            private readonly object _writeLock = new object();
            private int _sent;
            public int Sent => Volatile.Read(ref _sent);
            public FakeReportStream Itm { get; } = new FakeReportStream();

            public bool SendCol03(byte[] data)
            {
                lock (_writeLock)
                {
                    Interlocked.Increment(ref _sent);
                    return true;
                }
            }

            public IDisposable BeginBatch()
            {
                Monitor.Enter(_writeLock);
                return new Batch(_writeLock);
            }

            private sealed class Batch : IDisposable
            {
                private readonly object _lock;
                public Batch(object l) { _lock = l; }
                public void Dispose() => Monitor.Exit(_lock);
            }

            public bool IsConnected => true;
            public int Col03MaxInputReportLength => 64;
            public bool SendCol01(byte[] data) => true;
            public IReportStream IdentityReports => FakeReportStream.Empty;
            public IReportStream ItmReports => Itm;
            public IReportStream SrmReports => FakeReportStream.Empty;
            public IReportStream TuningReports => FakeReportStream.Empty;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col01MaxInputReportLength => 34;
        }

        [Fact]
        public void HoldingTheTransport_AndDiscardingReplies_DoesNotDeadlockWithASend()
        {
            // The order is session, then transport. The one call made into the session by a
            // thread that may hold the transport (the identity pass, discarding stale replies)
            // therefore must not wait for the session: here the session is held by a device
            // that is itself waiting for the transport.
            var transport = new LockedTransport();
            var session = new ItmSession(transport);
            var display = new ItmLifecycleController(session, 3);
            display.Start();
            transport.Itm.Enqueue(Report(3, PushFor(1)));

            ContendedCall tick;
            using (transport.BeginBatch())
            {
                tick = ContendedCall.StartAndWaitUntilBlockedOrDone(() => display.Tick(true), Patience);
                Assert.True(tick.IsAlive, "the send did not wait for the transport");
                Assert.Equal(0, transport.Sent);

                session.DiscardReplies();
                Assert.Equal(0, transport.Itm.PendingCount);
            }

            Assert.True(tick.Join(Patience));
            Assert.Equal(5, transport.Sent);
        }

        // Notices two sends inside the transport at once, which is what the session's lock
        // rules out, and keeps every frame as it stood when it was written.
        private sealed class OverlapWatch : IDeviceTransport
        {
            private int _inside;
            public int Overlaps;
            public readonly List<byte[]> Frames = new List<byte[]>();

            public bool SendCol03(byte[] data)
            {
                if (Interlocked.Increment(ref _inside) != 1)
                    Interlocked.Increment(ref Overlaps);
                Thread.Yield();
                var copy = (byte[])data.Clone();
                lock (Frames) Frames.Add(copy);
                Interlocked.Decrement(ref _inside);
                return true;
            }

            public bool IsConnected => true;
            public int Col03MaxInputReportLength => 64;
            public bool SendCol01(byte[] data) => true;
            public IReportStream IdentityReports => FakeReportStream.Empty;
            public IReportStream ItmReports => FakeReportStream.Empty;
            public IReportStream SrmReports => FakeReportStream.Empty;
            public IReportStream TuningReports => FakeReportStream.Empty;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col01MaxInputReportLength => 34;
            public IDisposable BeginBatch() => new NoOp();
            private sealed class NoOp : IDisposable { public void Dispose() { } }
        }

        [Fact]
        public void TwoDeviceThreads_NeverSendAtOnce_NorSpoilEachOthersFrames()
        {
            var transport = new OverlapWatch();
            var session = new ItmSession(transport);
            var displays = new[]
            {
                new ItmLifecycleController(session, 3),
                new ItmLifecycleController(session, 4),
            };
            var start = new ManualResetEventSlim();
            var errors = new List<Exception>();

            Thread Device(int index)
            {
                byte deviceId = (byte)(index == 0 ? 3 : 4);
                int raw = index == 0 ? 0x11111111 : 0x44444444;
                var values = new[] { ItmValue.Int32(0, ItmParam.Rpm, raw), ItmValue.Int32(1, ItmParam.Speed, raw) };
                return new Thread(() =>
                {
                    try
                    {
                        start.Wait();
                        for (int i = 0; i < 2_000; i++)
                        {
                            // A device's frame: its lifecycle, then its values. Every few
                            // frames it stops and starts again, which queues a cold start.
                            displays[index].Start();
                            displays[index].Tick(true);
                            session.SendValues(values, deviceId);
                            if (i % 7 == 0)
                                displays[index].Stop();
                        }
                    }
                    catch (Exception ex) { lock (errors) errors.Add(ex); }
                }) { IsBackground = true };
            }

            var threads = new[] { Device(0), Device(1) };
            foreach (var t in threads) t.Start();
            start.Set();
            foreach (var t in threads) Assert.True(t.Join(TimeSpan.FromSeconds(60)), "a device thread hung");

            Assert.Empty(errors);
            Assert.Equal(0, transport.Overlaps);
            var valueFrames = transport.Frames.Where(IsValueUpdate).ToList();
            Assert.Equal(4_000, valueFrames.Count);
            foreach (var f in valueFrames)
            {
                // Both entries carry the id and the value of the one device that sent them.
                byte id = f[3];
                byte fill = (byte)(id == 3 ? 0x11 : 0x44);
                Assert.True(id == 3 || id == 4);
                Assert.Equal(id, f[12]);
                Assert.Equal(new byte[] { fill, fill, fill, fill }, f.Skip(8).Take(4).ToArray());
                Assert.Equal(new byte[] { fill, fill, fill, fill }, f.Skip(17).Take(4).ToArray());
            }
        }
    }
}
