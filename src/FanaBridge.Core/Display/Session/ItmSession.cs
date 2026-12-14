using System;
using System.Collections.Generic;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Display.Session
{
    /// <summary>
    /// The ITM channel of one wheelbase connection: the part of driving an ITM display that
    /// belongs to the connection rather than to a display, because the commands carry no
    /// display id or because every display on the connection shares their effect.
    ///
    /// - It is the only place ITM commands are sent from. The ITM gate (<c>FF 05 02</c>), the
    ///   display reset (<c>FF 05 05</c>) and <c>FF 02 02</c> carry no display id. A display
    ///   (<see cref="ItmLifecycleController"/>) asks for a cold start, a page set, a gate
    ///   cycle, a field reset, or to be off; the commands queue here and go out in order, each
    ///   kept until the transport accepts it.
    /// - What a display has asked for is kept for that display alone (its <see cref="Seat"/>):
    ///   its queued commands, the distance its page sets keep from each other, what it is
    ///   owed at exit, and the window it is waiting out. A display's commands go out only
    ///   when that display is pumped, so nothing one display queued is ever sent on behalf of
    ///   another, whichever is updated first. A display that stops takes its queued commands
    ///   and its window with it, and one that joins starts with none and with no page set to
    ///   keep its distance from.
    /// - It keeps what is owed at exit. The gate setting persists on the wheel, so a gate-off
    ///   that was not the user's own choice is owed a gate-on before leaving. Only a gate
    ///   command sent for a display changes what that display is owed: a device whose wheel
    ///   has been taken off keeps its own debt until that wheel is back, as it always has,
    ///   whatever the next wheel's bring-up sends.
    /// - It times the windows in which Fanatec's background service may still be resetting a
    ///   display, one window per display: opening or extending one display's never moves
    ///   another's. Only the question of how long the service has been running is shared.
    ///   What a display does once its window has passed (bring a page back, or go off again)
    ///   stays with the display.
    /// - It reads the firmware's ITM replies from the transport and hands the entries that
    ///   carry a display id to one display: the one that joined last among those now on the
    ///   session with that id. While a wheel is swapped for another, two displays with the
    ///   same id are briefly on the session, the departing wheel's and the arriving wheel's.
    ///   The replies are the arriving wheel's, so the departing display is handed none, and
    ///   its own pass reads nothing, until its device stops it.
    /// - Its owner can put something between the displays and the connection
    ///   (<see cref="SendThrough"/>): what holds the owner's other output then holds the
    ///   displays' commands and their replies too. And when the connection's ITM channel is
    ///   someone else's for a while, the owner stands the displays down
    ///   (<see cref="StandDown"/>), so each starts again from cold afterwards.
    ///
    /// <b>Threading.</b> The session is a monitor: one lock (<see cref="Sync"/>), entered by
    /// each device's update thread for its ITM work, by whichever thread stops a device, and
    /// by an owner standing the displays down.
    /// Every send happens under it, so two devices never share the encoder's buffer
    /// mid-report, and one device's frame of ITM work is never split by another's. It sits
    /// below a device's output gate and above the transport: nothing that holds the
    /// transport's write lock calls in here. The plugin update thread never enters it;
    /// <see cref="DiscardReplies"/>, the one call made from there, takes only the reply
    /// queue's own lock.
    /// </summary>
    public sealed class ItmSession
    {
        private readonly object _lock = new object();
        // Sends through _output. Replaced, under the lock, when the output is.
        private ItmEncoder _encoder;
        // The connection's own transport: where a host reads the replies for a display it
        // feeds itself, and what DiscardReplies empties. Null when the caller hands replies
        // to its display itself.
        private readonly IDeviceTransport _transport;
        // What the displays on the session send through and read their replies through: the
        // connection's transport, unless the owner has put something in front of it
        // (SendThrough). Null when the session only sends, through an encoder it was given.
        private IDeviceTransport _output;
        private readonly Func<bool> _repliesWithheld;
        private Func<long> _now;

        /// <summary>
        /// A session over <paramref name="transport"/>, which it sends on and reads the
        /// firmware's ITM replies from.
        /// </summary>
        /// <param name="repliesWithheld">While this says true, replies are left unread.</param>
        /// <param name="nowMs">The clock every display on the session runs on.</param>
        public ItmSession(IDeviceTransport transport, Func<bool> repliesWithheld = null, Func<long> nowMs = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _output = transport;
            _encoder = new ItmEncoder(transport);
            _repliesWithheld = repliesWithheld;
            _now = nowMs ?? DefaultClock();
            _route = Route;
        }

        /// <summary>
        /// A session that only sends, through <paramref name="encoder"/>. Nothing is read: the
        /// caller hands its display the firmware's pushes
        /// (<see cref="ItmLifecycleController.OnPush"/>).
        /// </summary>
        public ItmSession(ItmEncoder encoder, Func<long> nowMs = null)
        {
            _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
            _now = nowMs ?? DefaultClock();
            _route = Route;
        }

        private static Func<long> DefaultClock()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            return () => sw.ElapsedMilliseconds;
        }

        /// <summary>
        /// Has the displays on the session send, and read their replies, through
        /// <paramref name="output"/> in place of the connection's transport. For an owner that
        /// puts something between its own output and the connection, such as a pause that holds
        /// everything it sends while the connection is lent to someone else: the session's
        /// traffic is then held with the rest. A command the output declines is treated as any
        /// declined write is (kept, and tried again when its display is next pumped), and a
        /// reply the output does not hand over is not read, routed or acted on.
        ///
        /// What stays on the connection's transport, whatever the output is doing: the replies
        /// a host reads for a display it feeds itself (<see cref="ReadReplies(Action{byte[], long})"/>),
        /// and <see cref="DiscardReplies"/>.
        ///
        /// Call it once, before any display is on the session.
        /// </summary>
        public void SendThrough(IDeviceTransport output)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            if (_transport == null)
                throw new InvalidOperationException("This session only sends, through the encoder it was given.");
            lock (_lock)
            {
                _output = output;
                _encoder = new ItmEncoder(output);
            }
        }

        /// <summary>
        /// The session's one lock. A display takes it for each call into the session, and a
        /// driver for the whole of its ITM work in a frame. Hold a device's output gate first
        /// if both are held; never take it while holding the transport's write lock.
        /// </summary>
        public object Sync => _lock;

        /// <summary>The time, in ms, on the clock every display on this session runs on.</summary>
        public long NowMs() => _now();

        /// <summary>Test seam: replaces the session's clock.</summary>
        internal void UseClockForTest(Func<long> nowMs)
        {
            _now = nowMs ?? throw new ArgumentNullException(nameof(nowMs));
        }

        // ── Tunables (ms). Session settings: every display on the session shares them. ──

        /// <summary>Minimum spacing between one display's PageSet commands (firmware
        /// reconfiguration time). The length is a setting of the session; each display keeps
        /// its distance from its own last page set only.</summary>
        public int PageSetSpacingMs { get; set; } = 100;

        /// <summary>How long after the wheelbase connects, a wheel is attached, or Fanatec's
        /// background service starts, the service may still be resetting the display. Its
        /// bursts have been seen to end within 4 s of a wheel attach and 9 s of its start.</summary>
        public int SettleWindowMs { get; set; } = 12_000;

        /// <summary>How long ago Fanatec's background service started, in ms; long.MaxValue
        /// when it is running but that cannot be told; null when it is not running. Unset means
        /// unknown. Asked only when the display drops to legacy or goes off, since asking means
        /// listing processes.</summary>
        public Func<long?> VendorServiceAgeMs { get; set; }

        // ── What the session keeps ───────────────────────────────────────

        internal enum Cmd { GateOn, GateOff, Enable, PageSet, Reset }

        internal sealed class Step
        {
            public Cmd Cmd;
            public byte Page;   // PageSet only
        }

        /// <summary>
        /// A display's place on the session: what the session keeps for that display. Written
        /// only by the session, under its lock.
        /// </summary>
        internal sealed class Seat
        {
            internal readonly ItmLifecycleController Display;
            internal readonly byte DeviceId;
            // On the session: has started, gone off or asked for replies since it last stopped.
            internal bool Present;
            // Wanted on by the user, now or as soon as a game starts. An off made while it is
            // wanted is owed a gate-on before leaving.
            internal bool Wanted = true;
            // The last gate command the transport accepted for this display was a gate-off.
            // Kept after the display stops, so the way out can still put right an off that
            // was never meant to last.
            internal bool GatedOff;
            // When to gate off again, once the window has passed (0 = not to).
            internal long OffAgainAt;
            // The commands this display has asked for and that are still to go out, oldest
            // first. Each is sent in order and removed only when the transport accepts it (a
            // declined write is retried on this display's next pump). A PageSet also waits
            // out PageSetSpacingMs. Emptied when the display stops.
            internal readonly List<Step> Queue = new List<Step>();
            // When the last PageSet for this display was accepted (its spacing floor). A new
            // display has none. Kept while the display is stopped, as its controller always
            // kept it: one that stops and starts again within the spacing still waits.
            internal long LastPageSetMs = NoPageSet;
            // Which stretch of the session LastPageSetMs was recorded in (see StandDown): a
            // page set from before the displays were stood down is not one to keep a
            // distance from.
            internal int Era;
            // Until when Fanatec's background service may still be resetting this display
            // (0 = no window), and what opened that window. The wheelbase connecting, a wheel
            // being attached and the service starting are each noticed by a display on its
            // own update, so each display times its own window from when it noticed. Closed
            // when the display stops.
            internal long SettleUntil;
            internal string SettleWhy;

            internal Seat(ItmLifecycleController display, byte deviceId)
            {
                Display = display;
                DeviceId = deviceId;
            }
        }

        // "No page set yet": far enough back that no spacing is ever waited out against it.
        private const long NoPageSet = -1_000_000_000;

        // Counts the times the displays have been stood down (StandDown).
        private int _era;

        // The displays now on the session, in the order they joined. The order decides who is
        // handed the replies for a display id that more than one of them has (see Superseded).
        private readonly List<Seat> _present = new List<Seat>();

        private byte[] _replyBuf;
        private readonly ReplyHandler _route;   // cached: replies are read every frame

        // Most replies read in one pass: what the transport's reply queue holds.
        private const int MaxRepliesPerPass = 64;

        // ── Displays coming and going ────────────────────────────────────
        // Everything from here to the reply section is for a display to call, holding Sync.

        internal Seat SeatFor(ItmLifecycleController display, byte deviceId) => new Seat(display, deviceId);

        /// <summary>
        /// The display is on the session: it has started, gone off, or asked for replies. It
        /// joins behind every display already there, so from now on the replies for its
        /// display id are its own. Nothing changes for a display that is already on.
        /// </summary>
        internal void Join(Seat seat)
        {
            if (seat.Present)
                return;
            seat.Present = true;
            _present.Add(seat);
        }

        /// <summary>
        /// The display has stopped: what it had queued is dropped, never to be sent, its
        /// window is closed, and it gets no more replies. A display with the same id that
        /// joined before it, and is still on, is handed that id's replies again. What it is
        /// owed at exit stays, and so does its distance from its own last page set.
        /// </summary>
        internal void Leave(Seat seat)
        {
            Abandon(seat);
            seat.OffAgainAt = 0;
            seat.SettleUntil = 0;
            if (!seat.Present)
                return;
            seat.Present = false;
            _present.Remove(seat);
        }

        /// <summary>
        /// Whether a display that joined later, with the same display id, is on the session.
        /// The firmware's replies name a display id and nothing else, so they cannot be told
        /// apart between two displays that share one; they go to the later of the two. That
        /// is the arriving wheel's display in a wheel swap, where the departing wheel's device
        /// may run one more frame before it is stopped. Outgoing sends are intentionally not
        /// suppressed here: a departing device already sends during the identity settle window
        /// before its next frame stops it, and the arriving display's cold start and recovery
        /// ladder handle any stray frame. A display that is not on the session is not
        /// superseded: it is handed nothing either way.
        /// </summary>
        internal bool Superseded(Seat seat)
        {
            for (int i = _present.Count - 1; i >= 0; i--)
            {
                var other = _present[i];
                if (ReferenceEquals(other, seat))
                    return false;
                if (other.DeviceId == seat.DeviceId)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Stands every display down. Each one on the session is stopped, as by its own
        /// <see cref="ItmLifecycleController.Stop"/>: nothing is sent, what it had queued is
        /// dropped, its window is closed, what it was waiting for is forgotten, and it is off
        /// the session. And no display, on the session or stopped earlier, keeps its distance
        /// from a page set it sent before this.
        ///
        /// For the owner, when the connection's ITM channel passes to someone else for a
        /// while and when it comes back: nothing a display knew about its display still
        /// holds, so each starts again from cold, as on a fresh connection, the next time its
        /// device drives it. The one thing kept is a gate-on a display is still owed: only a
        /// gate-on sent for that display settles it. Safe from any thread that does not hold
        /// the transport's write lock.
        ///
        /// Whoever is in the session is waited for, for <paramref name="timeoutMs"/> at most
        /// (without limit by default). An owner whose own wait is bounded passes what it has
        /// left: a display's frame that will not end must not hold it up for good.
        /// </summary>
        /// <returns>False when the wait ran out. Nothing was stood down.</returns>
        public bool StandDown(int timeoutMs = System.Threading.Timeout.Infinite)
        {
            if (!System.Threading.Monitor.TryEnter(_lock, timeoutMs < 0 ? System.Threading.Timeout.Infinite : timeoutMs))
                return false;
            try
            {
                _era++;
                // Stop takes each display off the session, so the list is walked from its end.
                for (int i = _present.Count - 1; i >= 0; i--)
                    _present[i].Display.Stop();
                return true;
            }
            finally { System.Threading.Monitor.Exit(_lock); }
        }

        // ── What a display asks for ──────────────────────────────────────

        /// <summary>
        /// The whole cold start: reset, gate-off, <c>FF 02 02</c>, the page set, gate-on. A
        /// page set sent while gated off is applied by the gate-on, and that is the one
        /// sequence a freshly seated or powered display answers every time.
        /// </summary>
        internal void RequestColdStart(Seat seat, byte page)
        {
            Enqueue(seat, Cmd.Reset);     // clear the firmware's stale field cache first, so the
                                          // page comes up showing placeholders, not a previous
                                          // session's values (gate-independent: safe before gate-on)
            Enqueue(seat, Cmd.GateOff);
            Enqueue(seat, Cmd.Enable);
            Enqueue(seat, Cmd.PageSet, page);
            Enqueue(seat, Cmd.GateOn);
        }

        /// <summary>One page set for the display.</summary>
        internal void RequestPageSet(Seat seat, byte page) => Enqueue(seat, Cmd.PageSet, page);

        /// <summary>Gate-off, the page set while off, gate-on: the display blanks briefly.</summary>
        internal void RequestGateCycle(Seat seat, byte page)
        {
            Enqueue(seat, Cmd.GateOff);
            Enqueue(seat, Cmd.PageSet, page);
            Enqueue(seat, Cmd.GateOn);
        }

        /// <summary>Clears every field to its placeholder (<c>FF 05 05</c>).</summary>
        internal void RequestFieldReset(Seat seat) => Enqueue(seat, Cmd.Reset);

        /// <summary>
        /// The display is to be off: whatever it had queued is dropped and the gate goes off.
        /// </summary>
        internal void TurnOff(Seat seat)
        {
            Abandon(seat);
            Enqueue(seat, Cmd.GateOff);
        }

        /// <summary>Drops what the display has queued and not yet sent.</summary>
        internal void Abandon(Seat seat) => seat.Queue.Clear();

        /// <summary>Whether any command the display asked for is still waiting to go out.</summary>
        internal bool Busy(Seat seat) => seat.Queue.Count > 0;

        private static void Enqueue(Seat seat, Cmd cmd, byte page = 0)
        {
            seat.Queue.Add(new Step { Cmd = cmd, Page = page });
        }

        /// <summary>
        /// Sends what this display has queued, in order, until nothing of its is left, a write
        /// is declined, or a page set has to wait for its distance from this display's last
        /// one. The only place a queued command is sent from, and only ever this display's:
        /// what another display has queued waits for that display's own pump.
        /// </summary>
        internal void Pump(Seat seat, long now)
        {
            if (seat.Era != _era)
            {
                // Stood down since its last page set: that one is not kept a distance from.
                seat.Era = _era;
                seat.LastPageSetMs = NoPageSet;
            }
            var queue = seat.Queue;
            while (queue.Count > 0)
            {
                var step = queue[0];
                bool ok;
                switch (step.Cmd)
                {
                    case Cmd.GateOn:
                        ok = _encoder.SetItmMode(true);
                        if (ok) seat.GatedOff = false;
                        break;
                    case Cmd.GateOff:
                        ok = _encoder.SetItmMode(false);
                        if (ok) seat.GatedOff = true;
                        break;
                    case Cmd.Enable:
                        ok = _encoder.EnableItm();
                        break;
                    case Cmd.Reset:
                        ok = _encoder.ResetDisplay();   // FF 05 05 01 — clear cached field values
                        break;
                    default:   // PageSet
                        if (now - seat.LastPageSetMs < PageSetSpacingMs)
                            return;   // spacing floor — resume on the next pump
                        ok = _encoder.SetPage(seat.DeviceId, step.Page);
                        if (ok)
                            seat.LastPageSetMs = now;
                        break;
                }
                if (!ok)
                    return;   // declined — retry this step on the next pump
                // Still the head unless the queue was dropped while it was being sent.
                if (queue.Count > 0 && ReferenceEquals(queue[0], step))
                    queue.RemoveAt(0);
            }
        }

        // ── The gate-on owed at exit ─────────────────────────────────────

        /// <summary>Says whether the display is wanted on, now or as soon as a game starts.</summary>
        internal void SetWanted(Seat seat, bool wanted) => seat.Wanted = wanted;

        /// <summary>
        /// True while ITM is gated off for this display for any reason but the user's own
        /// ITM-off: until a gate-on is accepted, leaving would leave it off on the wheel.
        /// </summary>
        internal bool GateOnOwed(Seat seat) => seat.GatedOff && seat.Wanted;

        /// <summary>
        /// Gates ITM back on, at once, if that is owed for this display. Returns whether a
        /// gate-on was accepted; a declined one stays owed, after the display has stopped too.
        /// </summary>
        internal bool RestoreGateIfOwed(Seat seat)
        {
            if (!GateOnOwed(seat) || !_encoder.SetItmMode(true))
                return false;
            seat.GatedOff = false;
            return true;
        }

        // ── Windows after Fanatec's service resets the display ───────────

        // Each display has its own window (on its seat). Two displays with the same id are on
        // the session together while a wheel is swapped, and the departing one may still open
        // a window on its last frame; that must not move the deadline the arriving one waits
        // out. Only how long the service has been running is asked for the whole connection.

        /// <summary>Until when the service may still be resetting this display (0 = no window).</summary>
        internal long SettleUntil(Seat seat) => seat.SettleUntil;

        /// <summary>What opened the window that <see cref="SettleUntil"/> ends for this display.</summary>
        internal string SettleWhy(Seat seat) => seat.SettleWhy;

        /// <summary>
        /// Records that the service may be resetting this display until
        /// <see cref="SettleWindowMs"/> after <paramref name="start"/>. A later window extends
        /// this display's earlier one, and no other display's.
        /// </summary>
        internal void OpenSettleWindow(Seat seat, long start, string why)
        {
            long until = start + SettleWindowMs;
            if (until > seat.SettleUntil)
            {
                seat.SettleUntil = until;
                seat.SettleWhy = why;
            }
        }

        /// <summary>
        /// What the service may have been doing to this display at <paramref name="at"/>, or
        /// null when it is not known to be doing anything. With the service known not to be
        /// running, nothing is waited out. A service found to have started lately opens a
        /// window for the display that asked.
        /// </summary>
        internal string OutsideCause(Seat seat, long at)
        {
            if (VendorServiceAgeMs != null)
            {
                long? age;
                try { age = VendorServiceAgeMs(); }
                catch { age = long.MaxValue; }   // can't tell: the other windows still apply
                if (age == null)
                    return null;
                if (age.Value >= 0 && age.Value < SettleWindowMs)
                    OpenSettleWindow(seat, _now() - age.Value, "Fanatec's background service started");
            }
            return at < seat.SettleUntil ? seat.SettleWhy : null;
        }

        /// <summary>
        /// The service may switch ITM back on while it greets a wheel, without a push to show
        /// it: has the display told (<see cref="OffAgainDue"/>) once its window has passed, so
        /// it can say off again.
        /// </summary>
        internal void TurnOffAgainAfterTheWindow(Seat seat, long now)
        {
            OutsideCause(seat, now);
            seat.OffAgainAt = seat.SettleUntil > now ? seat.SettleUntil : 0;
        }

        /// <summary>Whether the window the display was waiting out before going off again has
        /// passed. True once.</summary>
        internal bool OffAgainDue(Seat seat, long now)
        {
            if (seat.OffAgainAt == 0 || now < seat.OffAgainAt)
                return false;
            seat.OffAgainAt = 0;
            return true;
        }

        // ── Replies ──────────────────────────────────────────────────────

        /// <summary>
        /// Reads what the firmware has sent since the last pass and hands the entries that
        /// carry a display id to the one display that receives for that id (see
        /// <see cref="Superseded"/>). <paramref name="asking"/> joins the session if it is not
        /// on it yet. A superseded display's pass reads nothing, so replies for a shared
        /// display id wait in the transport's queue for the live display's pass; if displays
        /// with different ids are active on the same connection, any active display's pass
        /// routes each report's entries to their target display while holding <see cref="Sync"/>.
        /// The caller holds <see cref="Sync"/>.
        /// </summary>
        internal void ReadReplies(Seat asking)
        {
            Join(asking);
            if (Superseded(asking))
                return;
            ReadEach(_route, _output);
        }

        // Routing by display id: a report can carry entries for more than one display, and
        // each id's entries go to one display only.
        private void Route(byte[] report, int length, long readAtMs)
        {
            for (int i = 0; i < _present.Count; i++)
            {
                var seat = _present[i];
                if (Superseded(seat))
                    continue;
                var entries = ItmTelemetry.ParseSubscriptionReport(report, length, seat.DeviceId);
                if (entries.Count > 0)
                    seat.Display.OnReply(entries, readAtMs);
            }
        }

        /// <summary>
        /// Reads what the firmware has sent since the last pass and hands each report, whole,
        /// to <paramref name="handler"/> with when it was read off the device (on
        /// <see cref="ReportClock"/>). For a host that feeds a display itself; a display that
        /// is on the session gets its replies from the session. Read from the connection's
        /// transport, not through what the displays send through (<see cref="SendThrough"/>),
        /// and handed to <paramref name="handler"/> alone: no display on the session sees them.
        /// </summary>
        public void ReadReplies(Action<byte[], long> handler)
        {
            if (handler == null)
                return;
            lock (_lock)
            {
                ReadEach((report, length, readAtMs) =>
                {
                    var copy = new byte[length];
                    Array.Copy(report, copy, length);
                    handler(copy, readAtMs);
                }, _transport);
            }
        }

        /// <summary>
        /// Drops every reply read off the device and not yet handed on. The explicit step for
        /// a wheel change: what the wheel that has gone had pushed must not be taken as the new
        /// wheel's answer, and for when the channel changes hands. Safe from any thread, and
        /// does not enter the session: the replies wait in the transport's queue until a pass
        /// reads them, so emptying that is all of it. It is the connection's queue that is
        /// emptied, whatever the displays send through (<see cref="SendThrough"/>).
        /// </summary>
        public void DiscardReplies()
        {
            _transport?.ItmReports.Flush();
        }

        private delegate void ReplyHandler(byte[] report, int length, long readAtMs);

        // One bounded, non-blocking pass over the ITM replies waiting in a transport, oldest first.
        private void ReadEach(ReplyHandler handler, IDeviceTransport from)
        {
            if (from == null)
                return;
            // See the wheelbase, which supplies this: replies behind an SRM converter have
            // never been read, and are not until the host model says what is there.
            if (_repliesWithheld != null && _repliesWithheld())
                return;

            var stream = from.ItmReports;
            if (stream == null)
                return;
            int bufLen = from.Col03MaxInputReportLength;
            if (bufLen < 64) bufLen = 64;
            if (_replyBuf == null || _replyBuf.Length < bufLen)
                _replyBuf = new byte[bufLen];
            // A stream that can't tell when a report was read is taken to have read it now.
            var stamped = stream as IStampedReportStream;

            for (int i = 0; i < MaxRepliesPerPass; i++)
            {
                long readAt = 0;
                int n = stamped != null
                    ? stamped.TryRead(_replyBuf, 0, out readAt)
                    : stream.TryRead(_replyBuf, 0);
                if (n <= 0) break;
                if (stamped == null) readAt = ReportClock.NowMs;
                handler(_replyBuf, n, readAt);
            }
        }

        // ── Values and suffixes ──────────────────────────────────────────

        /// <summary>
        /// Sends one display's telemetry values (<c>FF 05 01</c>). The display's driver decides
        /// when; the send is made here so it cannot interleave with another device's commands.
        /// </summary>
        public bool SendValues(IReadOnlyList<ItmValue> values, byte deviceId)
        {
            lock (_lock)
                return _encoder.SendValues(values, deviceId);
        }

        /// <summary>Sends one display's field suffixes (<c>FF 05 03</c>). As <see cref="SendValues"/>.</summary>
        public bool SetParamDefs(IReadOnlyList<ItmParamDef> defs, byte deviceId)
        {
            lock (_lock)
                return _encoder.SetParamDefs(defs, deviceId);
        }
    }
}
