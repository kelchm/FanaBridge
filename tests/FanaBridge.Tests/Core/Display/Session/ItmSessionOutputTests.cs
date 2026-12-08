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
    /// What an owner of an <see cref="ItmSession"/> can do to it from outside: have its
    /// displays send and read through something of the owner's
    /// (<see cref="ItmSession.SendThrough"/>), and stand the displays down when the
    /// connection's ITM channel is someone else's for a while
    /// (<see cref="ItmSession.StandDown"/>). The plugin uses both to lend the wheel base to a
    /// hardware test; these pin them on the session alone.
    /// </summary>
    public class ItmSessionOutputTests
    {
        private sealed class Clock { public long T; public long Now() => T; }

        // The connection: every col03 write, by name, with when it was made.
        private sealed class Wire : IDeviceTransport
        {
            private readonly Func<long> _now;
            public Wire(Func<long> now) { _now = now; }

            public FakeReportStream Itm { get; } = new FakeReportStream();
            public List<string> Trace { get; } = new List<string>();
            public List<string> Commands { get; } = new List<string>();
            public Func<byte[], bool>? Decide { get; set; }

            public bool SendCol03(byte[] data)
            {
                var copy = (byte[])data.Clone();
                bool ok = Decide?.Invoke(copy) ?? true;
                Trace.Add(_now() + (ok ? " " : " declined ") + BitConverter.ToString(copy, 0, 8));
                Commands.Add(Name(copy) + (ok ? "" : " (declined)"));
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

        // What an owner puts between its displays and the connection. Open, everything
        // passes. Shut, every send is declined and no reply is handed over.
        private sealed class Door : IDeviceTransport
        {
            private readonly IDeviceTransport _inner;
            public Door(IDeviceTransport inner)
            {
                _inner = inner;
                ItmReports = new Replies(this, (IStampedReportStream)inner.ItmReports);
            }

            public bool Shut;
            public List<string> Declined { get; } = new List<string>();

            public bool SendCol03(byte[] data)
            {
                if (!Shut) return _inner.SendCol03(data);
                Declined.Add(Name(data));
                return false;
            }

            public bool IsConnected => _inner.IsConnected;
            public int Col03MaxInputReportLength => _inner.Col03MaxInputReportLength;
            public bool SendCol01(byte[] data) => !Shut && _inner.SendCol01(data);
            public IReportStream IdentityReports => _inner.IdentityReports;
            public IReportStream ItmReports { get; }
            public IReportStream SrmReports => _inner.SrmReports;
            public IReportStream TuningReports => _inner.TuningReports;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col01MaxInputReportLength => _inner.Col01MaxInputReportLength;
            public IDisposable BeginBatch() => _inner.BeginBatch();

            private sealed class Replies : IStampedReportStream
            {
                private readonly Door _door;
                private readonly IStampedReportStream _inner;
                public Replies(Door door, IStampedReportStream inner) { _door = door; _inner = inner; }
                public int TryRead(byte[] destination, int timeoutMs) => TryRead(destination, timeoutMs, out _);
                public int TryRead(byte[] destination, int timeoutMs, out long readAtMs)
                {
                    readAtMs = 0;
                    return _door.Shut ? -1 : _inner.TryRead(destination, timeoutMs, out readAtMs);
                }
                public void Flush() { if (!_door.Shut) _inner.Flush(); }
                public IDisposable Tap(Action<byte[]> observer) => _inner.Tap(observer);
            }
        }

        private static string Name(byte[] r) =>
            r[1] == 0x05 && r[2] == 0x02 ? (r[3] == 0x01 ? "gate-on" : "gate-off")
            : r[1] == 0x02 && r[2] == 0x02 ? "enable"
            : r[1] == 0x05 && r[2] == 0x05 ? "reset"
            : r[1] == 0x05 && r[2] == 0x04 ? "page " + r[3] + ":" + r[4]
            : r[1] == 0x05 && r[2] == 0x01 ? "values"
            : BitConverter.ToString(r, 0, 4);

        private static readonly string[] ColdStart = { "reset", "gate-off", "enable", "page 3:1", "gate-on" };

        // The reports the firmware pushes when display 3 moves to a page: every handle
        // dropped, then the page's parameters, twelve entries to a report.
        private static IEnumerable<byte[]> MoveTo(byte page, byte deviceId = 3)
        {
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

        // A connection, a session on it, and (unless told not to) a door the session's
        // displays send and read through.
        private sealed class Rig
        {
            public readonly Clock Clock = new Clock();
            public readonly Wire Wire;
            public readonly Door? Door;
            public readonly ItmSession Session;

            public Rig(bool throughADoor = true)
            {
                Wire = new Wire(Clock.Now);
                Session = new ItmSession(Wire, null, Clock.Now);
                if (throughADoor)
                {
                    Door = new Door(Wire);
                    Session.SendThrough(Door);
                }
            }

            public ItmLifecycleController Display(byte deviceId = 3) =>
                new ItmLifecycleController(Session, deviceId);

            // One frame of a device: its display reads its replies, then ticks.
            public void Frame(params ItmLifecycleController[] displays)
            {
                foreach (var d in displays)
                {
                    d.ReadReplies();
                    d.Tick(telemetryLive: true);
                }
            }

            public void Run(int ms, params ItmLifecycleController[] displays)
            {
                for (int t = 0; t < ms; t += 10)
                {
                    Clock.T += 10;
                    Frame(displays);
                }
            }

            public void Push(byte page, byte deviceId = 3)
            {
                foreach (var report in MoveTo(page, deviceId))
                    Wire.Itm.Enqueue(report);
            }

            // Started, answered, and showing page 1.
            public ItmLifecycleController Synced(byte deviceId = 3)
            {
                var d = Display(deviceId);
                d.Start();
                Run(20, d);
                Push(1, deviceId);
                Run(100, d);
                Assert.Equal(ItmLifecycleState.Synced, d.State);
                Assert.Equal(1, d.CurrentPage);
                return d;
            }
        }

        // ── Sending and reading through the owner's output ───────────────

        private static void ALife(Rig r)
        {
            var d = r.Display();
            d.Start();
            r.Run(20, d);
            r.Push(1);
            r.Run(200, d);
            d.RequestPage(2);
            r.Run(100, d);
            r.Push(2);
            r.Run(200, d);
            d.SetUserEnabled(false);
            r.Run(50, d);
            d.SetUserEnabled(true);
            r.Run(600, d);     // never answered: through its retries
            d.Stop();
        }

        [Fact]
        public void ThroughAnOutputThatPassesEverything_ADisplaySendsExactlyWhatItSendsWithoutOne()
        {
            var plain = new Rig(throughADoor: false);
            var behind = new Rig();
            ALife(plain);
            ALife(behind);

            Assert.True(plain.Wire.Trace.Count > 10, "the life sent too little to compare");
            Assert.Equal(plain.Wire.Trace, behind.Wire.Trace);
            Assert.Empty(behind.Door!.Declined);
        }

        [Fact]
        public void WhatTheOutputDeclines_IsNotSent_StaysQueued_AndGoesOutWhenItPasses()
        {
            var r = new Rig();
            var d = r.Display();
            r.Door!.Shut = true;

            d.Start();
            r.Run(50, d);

            Assert.Empty(r.Wire.Commands);                    // nothing reached the connection
            Assert.All(r.Door.Declined, c => Assert.Equal("reset", c));   // the head of the queue, tried each frame
            Assert.NotEmpty(r.Door.Declined);
            Assert.Equal(ItmLifecycleState.BringUp, d.State);  // and it has not moved on as if it had

            r.Door.Shut = false;
            r.Run(10, d);
            Assert.Equal(ColdStart, r.Wire.Commands);
        }

        [Fact]
        public void Values_GoThroughTheOutputToo()
        {
            var r = new Rig();
            var values = new[] { ItmValue.Int32(0, ItmParam.Speed, 123) };
            Assert.True(r.Session.SendValues(values, 3));
            Assert.Equal(new[] { "values" }, r.Wire.Commands);

            r.Door!.Shut = true;
            Assert.False(r.Session.SendValues(values, 3));
            Assert.Single(r.Wire.Commands);
            Assert.Equal(new[] { "values" }, r.Door.Declined);
        }

        [Fact]
        public void ARestoreOfTheGate_GoesThroughTheOutput_AndStaysOwedWhileItDeclines()
        {
            var r = new Rig();
            var d = r.Display();
            d.SetUserEnabled(false, waitingForGame: true);   // off until a game: owed a gate-on
            r.Run(10, d);
            Assert.Equal(new[] { "gate-off" }, r.Wire.Commands);
            Assert.True(d.ItmRestoreOwed);

            r.Door!.Shut = true;
            Assert.False(d.RestoreItmIfOwed());
            Assert.True(d.ItmRestoreOwed);
            Assert.Equal(new[] { "gate-off" }, r.Wire.Commands);

            r.Door.Shut = false;
            Assert.True(d.RestoreItmIfOwed());
            Assert.False(d.ItmRestoreOwed);
            Assert.Equal(new[] { "gate-off", "gate-on" }, r.Wire.Commands);
        }

        [Fact]
        public void WhileTheOutputHandsOverNoReplies_NoDisplayReadsRoutesOrActsOnOne()
        {
            var r = new Rig();
            var d = r.Synced();
            int generation = d.SyncGeneration;
            var readAt = new List<long>();
            d.PushReadAt = readAt.Add;
            int sent = r.Wire.Commands.Count;

            r.Door!.Shut = true;
            r.Push(2);                       // the display is moved while the output is shut
            int waiting = r.Wire.Itm.PendingCount;
            r.Run(500, d);

            Assert.Equal(waiting, r.Wire.Itm.PendingCount);   // not read
            Assert.Empty(readAt);                              // not routed
            Assert.Equal(1, d.CurrentPage);                    // not acted on
            Assert.Equal(generation, d.SyncGeneration);
            Assert.Equal(ItmLifecycleState.Synced, d.State);
            Assert.Equal(sent, r.Wire.Commands.Count);
        }

        [Fact]
        public void AHostsOwnRead_AndADiscard_UseTheConnection_WhateverTheOutputIsDoing()
        {
            var r = new Rig();
            var d = r.Synced();
            r.Door!.Shut = true;
            r.Push(2);
            int waiting = r.Wire.Itm.PendingCount;
            Assert.True(waiting > 0);

            // A host that feeds a display of its own reads them all, off the connection...
            int seen = 0;
            r.Session.ReadReplies((report, readAtMs) => seen++);
            Assert.Equal(waiting, seen);
            Assert.Equal(0, r.Wire.Itm.PendingCount);
            // ...and no display on the session was handed any of it.
            Assert.Equal(1, d.CurrentPage);

            // A discard empties the connection's queue with the output still shut.
            r.Push(2);
            r.Session.DiscardReplies();
            Assert.Equal(0, r.Wire.Itm.PendingCount);
        }

        [Fact]
        public void AReplyReadThroughTheOutput_KeepsTheTimeItWasReadOffTheDevice()
        {
            var r = new Rig();
            var d = r.Synced();
            var readAt = new List<long>();
            d.PushReadAt = readAt.Add;

            foreach (var report in MoveTo(2))
                r.Wire.Itm.Enqueue(report, readAtMs: 4_321);
            r.Run(10, d);

            Assert.NotEmpty(readAt);
            Assert.All(readAt, t => Assert.Equal(4_321, t));
        }

        [Fact]
        public void ASessionThatOnlySends_HasNoOutputToChange()
        {
            var clock = new Clock();
            var wire = new Wire(clock.Now);
            var session = new ItmSession(new ItmEncoder(wire), clock.Now);

            Assert.Throws<InvalidOperationException>(() => session.SendThrough(new Door(wire)));
            Assert.Throws<ArgumentNullException>(() => new ItmSession(wire).SendThrough(null!));
        }

        // ── Standing the displays down ───────────────────────────────────

        [Fact]
        public void StandDown_StopsEveryDisplayOnTheSession_AndSendsNothing()
        {
            var r = new Rig();
            var synced = r.Synced(3);
            // A second display, stuck part-way through its bring-up: its gate-on is declined.
            r.Wire.Decide = report => Name(report) != "gate-on";
            var stuck = r.Display(4);
            stuck.Start();
            r.Run(30, stuck);
            Assert.Equal(ItmLifecycleState.BringUp, stuck.State);
            r.Wire.Decide = null;
            int sent = r.Wire.Commands.Count;

            r.Session.StandDown();

            Assert.Equal(sent, r.Wire.Commands.Count);
            Assert.Equal(ItmLifecycleState.Idle, synced.State);
            Assert.Equal(ItmLifecycleState.Idle, stuck.State);
            Assert.Equal(0, synced.SubscriptionCount);
            Assert.Equal(0, synced.CurrentPage);

            // What the stuck one had queued is gone: ticked again, with the connection
            // taking everything, neither sends anything it had been about to.
            r.Clock.T += 10;
            synced.Tick(true);
            stuck.Tick(true);
            Assert.Equal(sent, r.Wire.Commands.Count);
        }

        // An owner that may not wait for good says how long it can. While another thread
        // is in the session and staying there, it is told so, and nothing is stood down.
        [Fact]
        public void StandDown_GivenATimeLimit_GivesUpWhileAnotherThreadIsInTheSession_AndStandsNothingDown()
        {
            var r = new Rig();
            var synced = r.Synced(3);
            var wait = TimeSpan.FromSeconds(10);

            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var holder = new Thread(() =>
                {
                    lock (r.Session.Sync)
                    {
                        held.Set();
                        release.Wait(wait);
                    }
                });
                holder.Start();
                Assert.True(held.Wait(wait));

                var watch = System.Diagnostics.Stopwatch.StartNew();
                bool stoodDown = r.Session.StandDown(50);
                watch.Stop();

                release.Set();
                holder.Join();
                Assert.False(stoodDown);
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "it waited " + watch.Elapsed);
            }
            Assert.Equal(ItmLifecycleState.Synced, synced.State);

            // With the session free again it is done at once, limit or no limit.
            Assert.True(r.Session.StandDown(50));
            Assert.Equal(ItmLifecycleState.Idle, synced.State);
        }

        [Fact]
        public void AfterStandDown_NoDisplayIsWaitingForAnything()
        {
            var r = new Rig();

            // One waiting for its page to be confirmed, which would retry when that ran out.
            var awaiting = r.Display(3);
            awaiting.Start();
            r.Run(20, awaiting);
            Assert.Equal(ItmLifecycleState.AwaitPush, awaiting.State);

            // One told to be off inside its window, which would say off again once it passed.
            var off = r.Display(4);
            off.SetUserEnabled(false);
            r.Run(20, off);
            Assert.Equal(ItmLifecycleState.Disabled, off.State);
            int sent = r.Wire.Commands.Count;

            r.Session.StandDown();
            // Ticked on, as a device that had not noticed would: past the push deadline,
            // through what would have been the retries, and past the end of the window.
            for (int t = 0; t < 14_000; t += 50)
            {
                r.Clock.T += 50;
                awaiting.Tick(true);
                off.Tick(true);
            }

            Assert.Equal(sent, r.Wire.Commands.Count);
            Assert.Equal(ItmLifecycleState.Idle, awaiting.State);
            Assert.Equal(ItmLifecycleState.Idle, off.State);
        }

        [Fact]
        public void ADisplayStoodDown_StartsFromCold_KeepingNoDistanceFromAPageSetItSentBefore()
        {
            // Stopped by its own device and started again inside the spacing: it still
            // waits, as it always has.
            var stopped = new Rig();
            var a = stopped.Display();
            a.Start();
            stopped.Run(10, a);
            Assert.Equal(ColdStart, stopped.Wire.Commands);
            a.Stop();
            a.Start();
            stopped.Run(10, a);
            Assert.Equal(ColdStart.Concat(new[] { "reset", "gate-off", "enable" }), stopped.Wire.Commands);

            // Stood down: the whole cold start goes out at once.
            var stoodDown = new Rig();
            var b = stoodDown.Display();
            b.Start();
            stoodDown.Run(10, b);
            stoodDown.Session.StandDown();
            b.Start();
            stoodDown.Run(10, b);
            Assert.Equal(ColdStart.Concat(ColdStart), stoodDown.Wire.Commands);

            // And from then on it keeps its distance from the page sets it sends, as ever.
            b.Stop();
            b.Start();
            stoodDown.Run(10, b);
            Assert.Equal(13, stoodDown.Wire.Commands.Count);   // reset, gate-off, enable: the page set waits
            stoodDown.Run(100, b);
            Assert.Equal(ColdStart.Concat(ColdStart).Concat(ColdStart), stoodDown.Wire.Commands);
        }

        [Fact]
        public void ADisplayStoppedBeforeTheStandDown_KeepsNoDistanceEither()
        {
            var r = new Rig();
            var d = r.Display();
            d.Start();
            r.Run(10, d);
            d.Stop();                       // its own device stopped it, as a hand-over's blank does

            r.Session.StandDown();
            d.Start();
            r.Run(10, d);

            Assert.Equal(ColdStart.Concat(ColdStart), r.Wire.Commands);
        }

        [Fact]
        public void StandDown_KeepsAGateOnADisplayIsStillOwed_AndTheGateOnSentForItSettlesIt()
        {
            var r = new Rig();
            var onSession = r.Display(3);
            onSession.SetUserEnabled(false, waitingForGame: true);
            var stoppedEarlier = r.Display(4);
            stoppedEarlier.SetUserEnabled(false, waitingForGame: true);
            var usersOwnOff = r.Display(1);
            usersOwnOff.SetUserEnabled(false);
            r.Run(10, onSession, stoppedEarlier, usersOwnOff);
            stoppedEarlier.Stop();

            r.Session.StandDown();

            Assert.True(onSession.ItmRestoreOwed);
            Assert.True(stoppedEarlier.ItmRestoreOwed);
            Assert.False(usersOwnOff.ItmRestoreOwed);

            int sent = r.Wire.Commands.Count;
            Assert.True(onSession.RestoreItmIfOwed());
            Assert.False(onSession.ItmRestoreOwed);
            Assert.False(onSession.RestoreItmIfOwed());        // once
            Assert.Equal(new[] { "gate-on" }, r.Wire.Commands.Skip(sent));
            Assert.True(stoppedEarlier.ItmRestoreOwed);         // another display's gate-on is not this one's
        }

        [Fact]
        public void AfterStandDown_TheNextDisplayToAsk_IsHandedItsReplies_AndAnEarlierOneIsNot()
        {
            var r = new Rig();
            var before = r.Synced(3);
            r.Session.StandDown();

            var after = r.Display(3);
            after.Start();
            r.Run(20, after);
            r.Push(1);
            r.Run(100, after);

            Assert.Equal(ItmLifecycleState.Synced, after.State);
            Assert.Equal(ItmLifecycleState.Idle, before.State);
            Assert.Equal(0, before.SubscriptionCount);
        }
    }
}
