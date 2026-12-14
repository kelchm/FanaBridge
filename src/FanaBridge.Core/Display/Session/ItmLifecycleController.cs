using System;
using System.Collections.Generic;
using FanaBridge.Core.Display.Catalog;
using FanaBridge.Core.Display.Protocol;

namespace FanaBridge.Core.Display.Session
{
    /// <summary>The ITM lifecycle states. See <see cref="ItmLifecycleController"/>.</summary>
    public enum ItmLifecycleState
    {
        /// <summary>Not started (no connection, or never started). Nothing on the wire.</summary>
        Idle,
        /// <summary>User turned ITM off. Gate-off sent once; dormant until re-enabled.</summary>
        Disabled,
        /// <summary>Cold entry: gate-off → enable → PageSet → gate-on, each latched on transport accept.</summary>
        BringUp,
        /// <summary>Commands sent (bring-up or resume); waiting for the confirming subscription push.</summary>
        AwaitPush,
        /// <summary>Host page change in flight: values suspended, quiet window, PageSet, await push.</summary>
        Switching,
        /// <summary>Push confirmed; handles adopted from the firmware. Values may flow.</summary>
        Synced,
        /// <summary>Expected push missing — running the recovery ladder (values stay suspended).</summary>
        Recovery,
        /// <summary>Recovery ladder exhausted. Exponential backoff, then retry the gate-cycle rung.</summary>
        Unavailable,
    }

    /// <summary>
    /// The ITM display lifecycle state machine. Hardware truth this encodes (all verified on
    /// hardware or in official-software captures — see docs/reference/protocol.md, "ITM Display"):
    ///
    /// - The firmware's subscription push is the protocol's <b>only acknowledgment</b>. Every
    ///   state that has asked for a page change knows what push it expects and by when; a missing
    ///   push is a first-class failure with a recovery ladder, not silence.
    /// - Value traffic concurrent with a page switch is the identified cause of dropped switches,
    ///   and a handle can be re-bound to a different parameter on any change — so values and
    ///   ParamDefs are <b>fully suspended</b> from the moment a switch begins until its push
    ///   confirms, and for the whole recovery ladder.
    /// - Push confirmation matches on the <b>parameter set</b>, never on handles; handles and
    ///   declared data types are adopted from the push. No page→handle map is ever cached.
    /// - A PageSet to the already-displayed page yields no push, so "no push" after one PageSet
    ///   is ambiguous; the ladder's flip-away-and-back forces a genuine change to convert
    ///   silence into signal.
    /// - The <c>FF 05 02</c> gate is the real screen control. Gate-off is sent in four places:
    ///   the user's explicit ITM-off; while no game is running, when asked to blank then (see
    ///   <see cref="SetUserEnabled"/>); at the head of every cold entry, whose PageSet is sent
    ///   while gated off and applied by the gate-on that follows; and in the retry ladder's
    ///   last-resort gate-cycle rung (its brief drop to legacy is the escape hatch that
    ///   re-establishes a wedged display). Otherwise a game exit clears the fields to
    ///   placeholders (DisplayReset) and keeps the ITM page visible. Cold entries also
    ///   DisplayReset so the page comes up showing placeholders, never a previous session's
    ///   cached values.
    /// - The gate setting persists on the wheel, so every gate-off but the user's own is owed
    ///   a gate-on before leaving (<see cref="ItmRestoreOwed"/>).
    /// - The runtime session does not survive a power cycle or wheel re-seat even though the
    ///   gate <i>setting</i> persists — every cold entry re-runs the full bring-up, and a
    ///   wheel-change event (from the identity layer) is treated as a cold start.
    /// - Unexpected pushes are adopted in every state (wheel-button page changes, late pushes
    ///   from a boot-cold base): the firmware is the source of truth and is never fought, with
    ///   one opt-in exception — when <see cref="KeepOnDuringGame"/> is on, an unexpected drop to
    ///   legacy switches back to the previous telemetry page, up to
    ///   <see cref="KeepOnMaxRestores"/> times per <see cref="KeepOnWindowMs"/> window. A
    ///   restore that the recovery ladder cannot complete settles on legacy; it never retries.
    /// - Fanatec's background service resets the display and moves it to legacy, several
    ///   times over a few seconds, when it starts and when a wheel is attached. While it runs, a
    ///   drop within <see cref="SettleWindowMs"/> of either, or of the wheelbase connecting, is
    ///   restored once, after the window
    ///   and <see cref="SettleQuietMs"/> without a push, whether or not a game is running;
    ///   anything sent sooner, a game's starting page included, loses to the rest of the burst.
    ///   A page asked for meanwhile cancels the restore. Outside those windows a drop is restored
    ///   only during a game, and a restore answered before its gate cycle found ITM still on,
    ///   so the legacy page was picked at the wheel: the display goes back to it, and the
    ///   restore is not counted.
    /// - Where the wheel's tuning-menu button, which also changes pages, can be followed
    ///   (<see cref="DisplayButtonTouched"/>), it settles whose drop it was: with the button touched it is the user's and is never
    ///   restored, even inside a window; with it untouched it is restored the same way as a
    ///   drop inside a window, during a game or not.
    ///
    /// This class is the per-display part: which page is wanted, the subscriptions the firmware
    /// has pushed, the push it is waiting for, and the retries when a page change isn't
    /// confirmed. What belongs to the connection is in <see cref="ItmSession"/>: the gate and
    /// the gate-on owed at exit, the display reset, <c>FF 02 02</c>, the one place a command is
    /// sent from, the timing of the service's windows, and reading the firmware's replies.
    /// A display sends nothing itself. It says whether it is wanted, and asks its session for a
    /// cold start, a page set, a gate cycle, a field reset, or to be off; the session queues
    /// the commands for this display, apart from any other display's, and sends each when this
    /// display is ticked, until the transport accepts it. The window this display waits out
    /// is timed for it alone, and the replies for its display id reach it only while no
    /// display with the same id has joined the session after it.
    ///
    /// It is a pure state machine: the session's clock, no HID reads, no threads of its own. It
    /// consumes parsed pushes (<see cref="OnPush"/>), telemetry-liveness edges
    /// (<see cref="Tick"/>), user page requests and enable state, and wheel-change events. Every
    /// call that changes it takes the session's lock. The value/ParamDefs pipeline lives in the
    /// driver above, gated by <see cref="ValuesAllowed"/> and repainted on
    /// <see cref="SyncGeneration"/> changes.
    /// </summary>
    public class ItmLifecycleController
    {
        private readonly ItmSession _session;
        private readonly ItmSession.Seat _seat;
        private readonly byte _deviceId;
        private readonly Func<long> _now;
        private readonly Action<string> _log;

        // ── Tunables (ms). Defaults are conservative multiples of the measured
        //    behavior; single-rig timing constants, compensated by the ladder and
        //    loud escalation logging until field data arrives. ─────────────────
        /// <summary>Deadline for the expected push after a page-changing command completes.
        /// Pushes follow a genuine change in 20–70 ms; 250 ms is a comfortable budget.</summary>
        public int PushDeadlineMs { get; set; } = 250;

        /// <summary>How long a push accumulates across reports before it is judged. One tested
        /// setup consolidates a push into 1–2 reports; another sends one entry per report over
        /// ~15 ms — the matcher must never treat a single report as the complete set.</summary>
        public int AccumulateWindowMs { get; set; } = 50;

        /// <summary>Grace window after an unsubscribe-only push in Synced: subscriptions arriving
        /// within it are a page change (host- or button-driven); nothing arriving means the
        /// firmware dropped our subscriptions → Recovery.</summary>
        public int UnsubGraceMs { get; set; } = 100;

        /// <summary>Quiet time between suspending values and sending a host PageSet. Suspension
        /// is load-bearing: switches with values streaming alongside fail a substantial fraction
        /// of the time, and mid-switch values can land on re-bound handles.</summary>
        public int SwitchQuietMs { get; set; } = 50;

        /// <summary>Minimum spacing between this display's PageSet commands (firmware
        /// reconfiguration time). The length is a setting of the session, shared by every
        /// display on it; each display keeps its distance from its own last page set.</summary>
        public int PageSetSpacingMs
        {
            get => _session.PageSetSpacingMs;
            set => _session.PageSetSpacingMs = value;
        }

        /// <summary>Backoff steps for <see cref="ItmLifecycleState.Unavailable"/> retries.</summary>
        public IReadOnlyList<int> UnavailableBackoffMs { get; set; } =
            new int[] { 5_000, 30_000, 300_000 };

        /// <summary>Maximum times to restore from an unexpected legacy drop within <see cref="KeepOnWindowMs"/>.</summary>
        public int KeepOnMaxRestores { get; set; } = DefaultKeepOnMaxRestores;
        public const int DefaultKeepOnMaxRestores = 3;

        /// <summary>Sliding window (ms) for <see cref="KeepOnMaxRestores"/>.</summary>
        public int KeepOnWindowMs { get; set; } = DefaultKeepOnWindowMs;
        public const int DefaultKeepOnWindowMs = 30_000;

        /// <summary>How long after the wheelbase connects, a wheel is attached, or Fanatec's
        /// background service starts, the service may still be resetting the display. Its
        /// bursts have been seen to end within 4 s of a wheel attach and 9 s of its start.
        /// The length is a setting of the session, shared by every display on it; each
        /// display's window is timed for it alone.</summary>
        public int SettleWindowMs
        {
            get => _session.SettleWindowMs;
            set => _session.SettleWindowMs = value;
        }

        /// <summary>How long without a push a restore waits for, once the settle window has
        /// passed. Moving to a page the display is already on pushes nothing, so quiet alone
        /// cannot show a burst has ended; the window covers that.</summary>
        public int SettleQuietMs { get; set; } = 2_000;

        /// <summary>How long ago Fanatec's background service started, in ms; long.MaxValue
        /// when it is running but that cannot be told; null when it is not running. Unset means
        /// unknown. Asked only when the display drops to legacy, since asking means listing
        /// processes. A setting of the session: every display on it shares it.</summary>
        public Func<long?> VendorServiceAgeMs
        {
            get => _session.VendorServiceAgeMs;
            set => _session.VendorServiceAgeMs = value;
        }

        /// <summary>Whether the wheel's tuning-menu button was held or just let go when the push
        /// being handled arrived: true, false, or null when that can't be told. Unset where it
        /// isn't followed. Asked as each push arrives.</summary>
        public Func<bool?> DisplayButtonTouched { get; set; }

        /// <summary>Told when each push the session routes here was read off the device (on
        /// <see cref="FanaBridge.Core.Transport.ReportClock"/>), just before it is handled, so
        /// <see cref="DisplayButtonTouched"/> can answer for that moment. Unset where the
        /// button isn't followed.</summary>
        public Action<long> PushReadAt { get; set; }

        /// <summary>The page the display starts on: targeted by cold entries (connect / wheel
        /// change / power cycle) and re-established at each game start. The wheel button
        /// navigates from there within a session. Read live.</summary>
        public byte DefaultPage { get; set; } = 1;

        /// <summary>ITM Recovery: when true, a drop to legacy made by other software switches back
        /// to the page that was showing rather than adopting legacy; see the class remarks for
        /// when. Read live.</summary>
        public bool KeepOnDuringGame { get; set; }

        // ── Observable state ─────────────────────────────────────────────
        public ItmLifecycleState State { get; private set; } = ItmLifecycleState.Idle;

        /// <summary>The wire page number the display is known to be on (0 = unknown). Adopted
        /// from pushes by matching the subscribed parameter set against the device's page
        /// catalog — never assumed from a sent PageSet.</summary>
        public byte CurrentPage { get; private set; }

        /// <summary>Increments every time a push is adopted (sync, re-sync, wheel-button page
        /// change). The driver repaints — immediate values, double-tap, then ParamDefs — on
        /// every change: after any resync the display shows stale firmware-cached values until
        /// the first fresh send.</summary>
        public int SyncGeneration { get; private set; }

        /// <summary>Values (and ParamDefs) may only be sent while this is true: Synced, with no
        /// push currently accumulating and no grace window open — either means the page may be
        /// changing under us, and mid-change values can land on re-bound handles.</summary>
        public bool ValuesAllowed => State == ItmLifecycleState.Synced
            && _accumCloseAt == 0 && _graceUntil == 0;

        // Lazily-rebuilt snapshot of the handle map, so per-frame consumers don't pay a
        // SortedDictionary enumerator allocation ~85 times a second for a map that only
        // changes when a push arrives.
        private KeyValuePair<byte, ItmSubscription>[] _subsSnapshot;

        /// <summary>The adopted handle map: host handle → subscription (param + declared type),
        /// ordered by handle. Built exclusively from firmware pushes.</summary>
        public IReadOnlyList<KeyValuePair<byte, ItmSubscription>> Subscriptions
        {
            get
            {
                if (_subsSnapshot == null)
                {
                    _subsSnapshot = new KeyValuePair<byte, ItmSubscription>[_subs.Count];
                    int i = 0;
                    foreach (var kv in _subs)
                        _subsSnapshot[i++] = kv;
                }
                return _subsSnapshot;
            }
        }

        /// <summary>Number of parameters the firmware currently has subscribed.</summary>
        public int SubscriptionCount => _subs.Count;

        // ── Internal state ───────────────────────────────────────────────
        // The in-flight procedure. Its commands are queued on the session, which sends them;
        // what stays here is what to do once the last of them has been accepted.
        private bool _armOnDrain;    // arm the push expectation when the commands have all gone
        private byte _armPage;       // the page whose push the armed expectation matches
        private bool _judgeAtDrain;  // an accumulation closed mid-procedure — judge it once they have all gone
        private bool _startPending;  // Start() was called; the cold entry runs on the next Tick

        // Push expectation (armed once the triggering command sequence is fully accepted).
        private byte _armedPage;     // page whose param set is expected (0 = not armed)
        private long _deadlineAt;    // 0 = no deadline

        // Push accumulation across fragmented reports.
        private long _accumCloseAt;  // 0 = no accumulation open

        // Unsubscribe-grace (Synced only).
        private long _graceUntil;    // 0 = none

        // Adopted handle map (from pushes only — cold entries clear it; there is no seeding).
        private readonly SortedDictionary<byte, ItmSubscription> _subs =
            new SortedDictionary<byte, ItmSubscription>();

        // Switching.
        private byte _targetPage;      // the page a procedure is driving toward
        private long _quietUntil;      // Switching: when the quiet window ends (0 = sent already)
        private byte _pendingRequest;  // host request queued behind an in-flight procedure

        // Recovery ladder.
        private enum Rung { None, PageSet1, PageSet2, FlipAway, FlipBack, GateCycle }
        private Rung _rung = Rung.None;
        private byte _flipPage;

        // Unavailable backoff.
        private int _backoffIdx;
        private long _retryAt;

        // Telemetry-liveness edge tracking (game exit clears fields; game return repaints).
        private bool _wasLive;

        // Sliding-window cap for KeepOnDuringGame restores (prevents a tug of war).
        private readonly Queue<long> _keepOnRestoreTimes = new Queue<long>();
        private bool _keepOnLimitLogged;
        private long _liveSince;           // when the game now running started
        // Why ITM Recovery left the display on legacy, shown in the status line until
        // the page next changes (SyncGeneration moves on).
        private string _keepOnNote;
        private int _keepOnNoteGeneration;
        // The switch in flight is a KeepOnDuringGame restore, not a host request.
        private bool _keepOnRestore;
        // ...of a drop made by the vendor service, so its page coming straight back is not
        // a legacy page picked at the wheel.
        private bool _restoringOutsideDrop;

        // A restore waiting for the vendor service to finish: the page, and the earliest
        // time it may be sent (0 = none waiting).
        private byte _settlePage;
        private long _settleRestoreAt;
        // When the last push arrived: a drop is put down to the vendor service by when it
        // happened, not by when the wait for a following push ran out.
        private long _lastPushAt;
        // Whether the tuning-menu button was touched as the pushes of the change being judged
        // arrived (null: can't be told).
        private bool? _pushTouched;
        // Stands for "the tuning-menu button was not touched" where a cause is named.
        private const string ButtonUntouched = "the tuning-menu button untouched";

        // The user's on/off setting, and whether it has been enforced since the last
        // Stop(). Un-applied after every Stop so a reconnect re-asserts "off" — the
        // re-appearing device (power cycle, re-seat) comes up with whatever gate setting
        // persisted, not necessarily the user's.
        private bool _userEnabled = true;
        private bool _enabledApplied;
        // ITM is off only until a game starts, not because the user turned it off.
        private bool _waitingForGame;

        /// <summary>
        /// One display on a session of its own: the session sends through
        /// <paramref name="encoder"/> and reads nothing, so the caller hands over the
        /// firmware's pushes (<see cref="OnPush"/>). For a host with a single ITM display that
        /// drives the lifecycle itself.
        /// </summary>
        public ItmLifecycleController(ItmEncoder encoder, byte deviceId = ItmEncoder.DefaultDeviceId,
            Func<long> nowMs = null, Action<string> log = null)
            : this(new ItmSession(encoder ?? throw new ArgumentNullException(nameof(encoder)), nowMs),
                  deviceId, log)
        {
        }

        /// <summary>A display on <paramref name="session"/>, the connection's ITM channel.</summary>
        public ItmLifecycleController(ItmSession session, byte deviceId = ItmEncoder.DefaultDeviceId,
            Action<string> log = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _deviceId = deviceId;
            _now = session.NowMs;
            _log = log ?? (_ => { });
            _seat = session.SeatFor(this, deviceId);
        }

        /// <summary>The session this display is on.</summary>
        public ItmSession Session => _session;

        /// <summary>A short human-readable state line for logs and the Device Status panel.</summary>
        public string Describe()
        {
            lock (_session.Sync)
                return DescribeCore();
        }

        private string DescribeCore()
        {
            switch (State)
            {
                case ItmLifecycleState.Synced:
                    return "Synced — page " + (CurrentPage == 0 ? "?" : CurrentPage.ToString())
                        + ", " + _subs.Count + " params"
                        + (_settlePage != 0 ? " — bringing page " + _settlePage + " back shortly"
                           : _keepOnNote != null && _keepOnNoteGeneration == SyncGeneration ? " — " + _keepOnNote : "");
                case ItmLifecycleState.Recovery:
                    return "Retrying (" + RungName(_rung) + ", target page " + _targetPage + ")";
                case ItmLifecycleState.Unavailable:
                    long wait = _retryAt - _now();
                    return "Unavailable — retry in " + Math.Max(0, (wait + 999) / 1000) + " s";
                case ItmLifecycleState.AwaitPush:
                    return "Waiting for page " + _targetPage + " confirmation";
                case ItmLifecycleState.Switching:
                    return "Switching to page " + _targetPage;
                case ItmLifecycleState.Disabled:
                    return _waitingForGame ? "Off until a game starts" : "Disabled";
                default:
                    return State.ToString();
            }
        }

        /// <summary>The adopted handle map as a log-friendly line, e.g. <c>h0=p1:t34 h1=p4:t12</c>.</summary>
        public string DescribeMap()
        {
            lock (_session.Sync)
                return DescribeMapCore();
        }

        private string DescribeMapCore()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _subs)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append('h').Append(kv.Key).Append("=p").Append(kv.Value.ParamId);
                if (kv.Value.DataType != 0)
                    sb.Append(":t").Append(kv.Value.DataType.ToString("X2"));
            }
            return sb.Length == 0 ? "(no subscriptions)" : sb.ToString();
        }

        private static string RungName(Rung r)
        {
            switch (r)
            {
                case Rung.PageSet1: return "re-PageSet 1/2";
                case Rung.PageSet2: return "re-PageSet 2/2";
                case Rung.FlipAway: return "flip-away";
                case Rung.FlipBack: return "flip-back";
                case Rung.GateCycle: return "gate cycle";
                default: return r.ToString();
            }
        }

        // ── Inputs ───────────────────────────────────────────────────────

        /// <summary>
        /// Begins the lifecycle with a full cold bring-up on the next <see cref="Tick"/> —
        /// deferred one tick so the caller's per-frame settings sync (notably
        /// <see cref="DefaultPage"/>) lands before the bring-up target is chosen. Idempotent —
        /// a no-op unless Idle, so it is safe to call every frame while connected.
        /// </summary>
        public void Start()
        {
            lock (_session.Sync)
            {
                if (State != ItmLifecycleState.Idle || _startPending || !_userEnabled)
                    return;
                _startPending = true;
                _session.Join(_seat);
                // The vendor service greets a newly connected wheelbase the way it greets a wheel.
                _session.OpenSettleWindow(_seat, _now(), "the wheelbase connected");
            }
        }

        /// <summary>
        /// Stops the lifecycle (connection lost): back to Idle, everything this display knew
        /// about the display dropped, nothing sent, and the display off its session. A later
        /// <see cref="Start"/> re-runs the cold bring-up, and the user's on/off setting is
        /// re-enforced on the next <see cref="SetUserEnabled"/>.
        /// </summary>
        public void Stop()
        {
            lock (_session.Sync)
            {
                State = ItmLifecycleState.Idle;
                AbandonInFlight();
                _subs.Clear();
                _subsSnapshot = null;
                CurrentPage = 0;
                _pendingRequest = 0;
                _backoffIdx = 0;
                _wasLive = false;
                _keepOnRestoreTimes.Clear();
                _keepOnLimitLogged = false;
                _startPending = false;
                _enabledApplied = false;
                _settlePage = 0;
                // Off the session: its window closes with it, and nothing more is routed
                // here.
                _session.Leave(_seat);
            }
        }

        /// <summary>
        /// Applies the user's ITM on/off setting (safe to call every frame; edges are detected
        /// internally, and the setting is re-enforced once after every <see cref="Stop"/>).
        /// Off sends a single gate-off — the same persistent state the vendor software's ITM
        /// switch sets — and goes dormant. On re-arms the cold bring-up.
        /// <paramref name="waitingForGame"/> says an "off" lasts only until a game starts.
        /// </summary>
        public void SetUserEnabled(bool enabled, bool waitingForGame = false)
        {
            lock (_session.Sync)
                SetUserEnabledCore(enabled, waitingForGame);
        }

        private void SetUserEnabledCore(bool enabled, bool waitingForGame)
        {
            _waitingForGame = !enabled && waitingForGame;
            // Wanted on now, or as soon as a game starts: an off made meanwhile is owed back.
            _session.SetWanted(_seat, enabled || _waitingForGame);
            if (_enabledApplied && enabled == _userEnabled)
                return;
            _userEnabled = enabled;
            _enabledApplied = true;

            if (!enabled)
            {
                // Enforce "off" from any state, including Idle (user may have ITM disabled
                // from the start, or the device may have just reconnected with the gate
                // setting persisted on — the display must be gated off either way).
                long now = _now();
                _session.Join(_seat);
                if (State == ItmLifecycleState.Idle)
                    _session.OpenSettleWindow(_seat, now, "the wheelbase connected");
                AbandonInFlight();
                _startPending = false;
                _settlePage = 0;
                State = ItmLifecycleState.Disabled;
                TurnOff();
                _session.TurnOffAgainAfterTheWindow(_seat, now);
                _log(_waitingForGame
                    ? "ITM: no game running — gating off until one starts"
                    : "ITM: disabled by user — gating off (setting persists until re-enabled here or in vendor software)");
            }
            else if (State == ItmLifecycleState.Disabled)
            {
                // Re-enable: arm a cold bring-up (runs on this same Tick). The driver's
                // Update applies the setting just before Tick, so re-enabling in settings
                // brings the display up in the same frame, as the old driver did.
                State = ItmLifecycleState.Idle;
                AbandonInFlight();
                _startPending = true;
            }
        }

        /// <summary>
        /// Gates ITM back on, at once, if a restore is owed (see <see cref="ItmRestoreOwed"/>).
        /// For the way out: the gate setting persists on the wheel, and nothing would turn it
        /// back on. Returns whether a gate-on was accepted; a declined one stays owed, across
        /// <see cref="Stop"/> too, so a later call can try again.
        /// </summary>
        public bool RestoreItmIfOwed()
        {
            lock (_session.Sync)
                return _session.RestoreGateIfOwed(_seat);
        }

        /// <summary>
        /// True while ITM is gated off from here for any reason but the user's own ITM-off:
        /// waiting for a game, or part-way through a bring-up or a gate cycle. Until a
        /// gate-on is accepted, leaving would leave it off on the wheel.
        /// </summary>
        public bool ItmRestoreOwed
        {
            get
            {
                lock (_session.Sync)
                    return _session.GateOnOwed(_seat);
            }
        }

        /// <summary>True while ITM is gated off only until a game starts.</summary>
        public bool WaitingForGame => State == ItmLifecycleState.Disabled && _waitingForGame;

        /// <summary>
        /// Host page request (e.g. the default-page setting changed). In Synced this starts the
        /// switch procedure — which works whether or not a game is running (the page previews on
        /// the wheel either way). While another procedure is in flight it is queued and applied
        /// after the next sync, unless a wheel-button change supersedes it (adopt, never fight).
        /// </summary>
        public void RequestPage(byte page)
        {
            lock (_session.Sync)
                RequestPageCore(page);
        }

        private void RequestPageCore(byte page)
        {
            if (page == 0)
                return;
            // Asked for a page: a restore waiting on the vendor service is no longer wanted.
            _settlePage = 0;
            switch (State)
            {
                case ItmLifecycleState.Synced:
                    if (page == CurrentPage)
                        return;   // same-page PageSet pushes nothing — never ask for one
                    BeginSwitch(page);
                    break;
                case ItmLifecycleState.BringUp:
                case ItmLifecycleState.AwaitPush:
                case ItmLifecycleState.Switching:
                case ItmLifecycleState.Recovery:
                case ItmLifecycleState.Unavailable:
                    _pendingRequest = page;
                    break;
                    // Idle/Disabled: cold entries read DefaultPage directly.
            }
        }

        /// <summary>
        /// Steps the displayed page by <paramref name="delta"/> (positive = next, negative =
        /// previous), wrapping around this device's catalog pages relative to the active or
        /// targeted page. Ignored outside Synced/Switching; never changes <see cref="DefaultPage"/>.
        /// </summary>
        public void StepPage(int delta) => ApplyPageAction(null, delta);

        /// <summary>
        /// Jumps to the wire page for <paramref name="page"/> in this device's catalog. Ignored
        /// if this device has no such page or outside Synced/Switching; never changes
        /// <see cref="DefaultPage"/>.
        /// </summary>
        public void JumpToPage(ItmPage page) => ApplyPageAction(page, 0);

        /// <summary>
        /// Applies a coalesced user page action (an optional jump target followed by a relative
        /// step delta). Ignored outside Synced/Switching so presses while off, recovering,
        /// unavailable, or bringing up are never queued to replay later; never changes
        /// <see cref="DefaultPage"/>.
        /// </summary>
        public void ApplyPageAction(ItmPage? jump, int stepDelta)
        {
            lock (_session.Sync)
                ApplyPageActionCore(jump, stepDelta);
        }

        private void ApplyPageActionCore(ItmPage? jump, int stepDelta)
        {
            if (State != ItmLifecycleState.Synced && State != ItmLifecycleState.Switching)
                return;

            byte target;
            if (jump.HasValue)
            {
                target = PageNumberFor(jump.Value);
                if (target == 0)
                {
                    if (stepDelta != 0)
                        StepPage(stepDelta);
                    return;
                }
                if (stepDelta != 0)
                    target = StepCatalogPage(target, stepDelta);
            }
            else
            {
                if (stepDelta == 0)
                    return;
                byte anchor = State == ItmLifecycleState.Switching
                    ? (_pendingRequest != 0 ? _pendingRequest : _targetPage)
                    : CurrentPage;
                target = StepCatalogPage(anchor, stepDelta);
            }

            if (target != 0)
                RequestPage(target);
        }

        /// <summary>
        /// A wheel/hub/module change reported by the identity layer (FF 08). A hot-swap resets
        /// the display to a cold state that is invisible on the ITM channel itself, so this is
        /// treated as a full cold start: the handle map is dropped and bring-up re-runs.
        /// </summary>
        public void OnWheelChanged()
        {
            lock (_session.Sync)
            {
                switch (State)
                {
                    case ItmLifecycleState.Idle:
                        return;
                    case ItmLifecycleState.Disabled:
                        // The new wheel comes up with whatever gate setting persisted — re-assert off.
                        TurnOff();
                        _session.OpenSettleWindow(_seat, _now(), "a wheel was attached");
                        _session.TurnOffAgainAfterTheWindow(_seat, _now());
                        return;
                    default:
                        ColdEntry("wheel changed");
                        _session.OpenSettleWindow(_seat, _now(), "a wheel was attached");
                        return;
                }
            }
        }

        /// <summary>
        /// Has the session read what the firmware has sent since the last call, and hand this
        /// display its entries (<see cref="OnPush"/>). Call once per frame while the display is
        /// driven, before <see cref="Tick"/>. Nothing is read on a session that only sends, nor
        /// while a display with the same id has joined the session after this one: the replies
        /// are then that display's, and are left for its own call.
        /// </summary>
        public void ReadReplies()
        {
            lock (_session.Sync)
                _session.ReadReplies(_seat);
        }

        // A push the session read and routed here by display id.
        internal void OnReply(IReadOnlyList<ItmSubscription> entries, long readAtMs)
        {
            PushReadAt?.Invoke(readAtMs);
            OnPushCore(entries);
        }

        /// <summary>
        /// Applies one parsed firmware push report (col03-IN <c>FF 05 01</c> entries for this
        /// display). Entries are adopted into the handle map immediately, in every state; the
        /// report opens (or joins) an accumulation window that is judged as a whole, because a
        /// single page change can arrive fragmented across several reports.
        /// </summary>
        public void OnPush(IReadOnlyList<ItmSubscription> entries)
        {
            lock (_session.Sync)
                OnPushCore(entries);
        }

        private void OnPushCore(IReadOnlyList<ItmSubscription> entries)
        {
            if (entries == null || entries.Count == 0)
                return;

            for (int i = 0; i < entries.Count; i++)
            {
                var s = entries[i];
                if (s.IsUnsubscribe)
                    _subs.Remove(s.Handle);
                else
                    _subs[s.Handle] = s;
            }
            _subsSnapshot = null;

            long now = _now();
            _lastPushAt = now;
            bool? touched = null;
            if (DisplayButtonTouched != null)
            {
                try { touched = DisplayButtonTouched(); }
                catch { }
            }
            _pushTouched = _accumCloseAt == 0 && _graceUntil == 0 && !_judgeAtDrain ? touched
                : _pushTouched == true || touched == true ? true
                : _pushTouched == null || touched == null ? (bool?)null
                : false;
            if (_accumCloseAt == 0)
                _accumCloseAt = now + AccumulateWindowMs;
            // The display is still being moved about: wait for it to go quiet.
            if (_settlePage != 0)
                _settleRestoreAt = Math.Max(_settleRestoreAt, now + SettleQuietMs);
        }

        /// <summary>
        /// Drives the machine one tick. Call once per frame while the device is connected,
        /// with whether game telemetry is currently live.
        /// </summary>
        public void Tick(bool telemetryLive)
        {
            lock (_session.Sync)
                TickCore(telemetryLive);
        }

        private void TickCore(bool telemetryLive)
        {
            long now = _now();

            // A requested start runs here rather than in Start() itself, so the caller's
            // per-frame settings sync (DefaultPage in particular) has landed before the
            // bring-up target is chosen.
            if (_startPending)
            {
                _startPending = false;
                ColdEntry("start");
            }

            if (_session.OffAgainDue(_seat, now))
            {
                if (State == ItmLifecycleState.Disabled)
                {
                    TurnOff();
                    _log("ITM: gating off again — Fanatec's software may have switched ITM on after " + _session.SettleWhy(_seat));
                }
            }

            // Telemetry live→dead edge (game exit): clear the fields to placeholders so no
            // stale numbers linger. The ITM page stays visible: nothing here gates ITM off
            // (the caller does, through SetUserEnabled, when asked to). Only from Synced
            // (there's a page to clear); a mid-transition exit just lets its procedure resolve.
            bool becameLive = telemetryLive && !_wasLive;
            if (becameLive)
                _liveSince = now;
            if (_wasLive && !telemetryLive && State == ItmLifecycleState.Synced)
                _session.RequestFieldReset(_seat);
            // Game start (telemetry returns) from a settled Synced display: re-establish the
            // default page. The DefaultPage setting is a real default — each game launch starts
            // on it — while the wheel button owns navigation within a session. If the display is
            // already on the default (the common case), just repaint over the placeholders.
            if (becameLive && State == ItmLifecycleState.Synced)
            {
                byte def = EffectiveDefaultPage();
                if (_settlePage != 0)
                    // Sending it now would lose to the vendor service: bring it back with the
                    // waiting restore instead.
                    _settlePage = IsLegacyPage(def) ? (byte)0 : def;
                else if (CurrentPage != def)
                    BeginSwitch(def);
                else
                    SyncGeneration++;
            }
            _wasLive = telemetryLive;

            // Judge a completed push accumulation — unless a procedure's commands are still
            // being sent, in which case the judgment is deferred to the queue drain so that
            // every push goes through the one judgment path with the expectation armed.
            if (_accumCloseAt != 0 && now >= _accumCloseAt)
            {
                _accumCloseAt = 0;
                if (_session.Busy(_seat) || _armOnDrain)
                    _judgeAtDrain = true;
                else
                    JudgeAccumulation(now);
            }

            // Grace expiry. Grace opens in Synced when a push left the map in a state that
            // doesn't form a page: empty (unsubscribe-all with nothing following) or a partial
            // set (a change fragmented slower than the accumulation window). Anything arriving
            // meanwhile re-judges; expiry means nothing followed.
            if (_graceUntil != 0 && now >= _graceUntil && _accumCloseAt == 0)
            {
                _graceUntil = 0;
                if (State == ItmLifecycleState.Synced)
                {
                    var set = SubscribedParamSet();
                    if (set.Count == 0)
                    {
                        byte previousPage = CurrentPage;
                        byte legacy = LegacyPageNumber();
                        bool restorable = KeepOnDuringGame && previousPage != 0 && !IsLegacyPage(previousPage);
                        bool? touched = restorable || _settlePage != 0 ? _pushTouched : null;
                        string outside = restorable && touched != true
                            ? _session.OutsideCause(_seat, _lastPushAt) ?? (touched == false ? ButtonUntouched : null)
                            : null;
                        if (touched == true)
                        {
                            // Picked with the tuning-menu button: the user's choice, whatever else
                            // is going on.
                            CurrentPage = legacy;
                            SyncGeneration++;
                            _settlePage = 0;
                            _log("ITM: Legacy page or tuning menu chosen at the wheel (tuning-menu button in use) — leaving it there");
                        }
                        else if (outside != null)
                        {
                            // Moved by other software, possibly part-way through a burst:
                            // restoring now could lose to the rest of it. Wait it out.
                            CurrentPage = legacy;
                            SyncGeneration++;
                            _settlePage = previousPage;
                            _settleRestoreAt = now + SettleQuietMs;
                            _log("ITM: display dropped to the Legacy page "
                                 + (ReferenceEquals(outside, ButtonUntouched)
                                     ? "with " + outside
                                     : ((_lastPushAt - (_session.SettleUntil(_seat) - SettleWindowMs)) / 1000) + " s after " + outside)
                                 + " — bringing page " + previousPage + " back once the display is quiet");
                        }
                        else if (_settlePage != 0)
                        {
                            // Dropped again while a restore waits — it already has its page.
                            CurrentPage = legacy;
                            SyncGeneration++;
                        }
                        else if (restorable && _wasLive)
                        {
                            PruneKeepOnRestores(now);
                            if (_keepOnRestoreTimes.Count < KeepOnMaxRestores)
                            {
                                _keepOnLimitLogged = false;
                                CurrentPage = legacy;
                                _log("ITM: display dropped to the Legacy page during a game, " + ((now - _liveSince) / 1000)
                                     + " s after it started — restoring page " + previousPage
                                     + " (restore " + (_keepOnRestoreTimes.Count + 1) + " of " + KeepOnMaxRestores
                                     + " allowed in " + (KeepOnWindowMs / 1000) + " s)");
                                BeginSwitch(previousPage);
                                _keepOnRestore = true;
                            }
                            else
                            {
                                CurrentPage = legacy;
                                SyncGeneration++;
                                NoteKeepOnStopped("ITM Recovery paused after " + KeepOnMaxRestores
                                    + " restores in " + (KeepOnWindowMs / 1000) + " s");
                                if (!_keepOnLimitLogged)
                                {
                                    _keepOnLimitLogged = true;
                                    _log("ITM: display keeps dropping to the Legacy page — leaving it there");
                                }
                            }
                        }
                        else
                        {
                            // An unsubscribe-all with nothing following means the display moved to
                            // the legacy ITM page (no telemetry parameters) — the wheel button
                            // reaches it, and it's a valid destination. Adopt it; never fight it
                            // back to a telemetry page (that was the "can't select legacy" bug).
                            CurrentPage = legacy;
                            SyncGeneration++;
                            _log("ITM: on the Legacy page");
                        }
                    }
                    else
                    {
                        // A stable set that matches no catalog page — the firmware knows
                        // pages we don't. Adopt it; values flow for the encodable params.
                        CurrentPage = PageForParamSet(set);
                        SyncGeneration++;
                        _settlePage = 0;
                        _log("ITM: adopted uncataloged page set: " + DescribeMap());
                    }
                }
            }

            // A restore that waited for the vendor service: once its window has passed and
            // the display has been quiet, bring the page back — if the display is still on
            // legacy and nothing else is in flight.
            if (_settlePage != 0 && now >= _settleRestoreAt && now >= _session.SettleUntil(_seat)
                && State == ItmLifecycleState.Synced && _accumCloseAt == 0 && _graceUntil == 0
                && KeepOnDuringGame && IsLegacyPage(CurrentPage))
                // A service restarted while the restore waited may not move a display already
                // on legacy, so nothing else would show it is at it again.
                _session.OutsideCause(_seat, now);
            if (_settlePage != 0 && now >= _settleRestoreAt && now >= _session.SettleUntil(_seat)
                && State == ItmLifecycleState.Synced && _accumCloseAt == 0 && _graceUntil == 0)
            {
                byte page = _settlePage;
                _settlePage = 0;
                if (KeepOnDuringGame && IsLegacyPage(CurrentPage))
                {
                    PruneKeepOnRestores(now);
                    if (_keepOnRestoreTimes.Count < KeepOnMaxRestores)
                    {
                        _keepOnLimitLogged = false;
                        _log("ITM: display quiet — restoring page " + page);
                        BeginSwitch(page);
                        _keepOnRestore = true;
                        _restoringOutsideDrop = true;
                    }
                    else
                    {
                        NoteKeepOnStopped("ITM Recovery paused after " + KeepOnMaxRestores
                            + " restores in " + (KeepOnWindowMs / 1000) + " s");
                        if (!_keepOnLimitLogged)
                        {
                            _keepOnLimitLogged = true;
                            _log("ITM: display keeps dropping to the Legacy page — leaving it there");
                        }
                    }
                }
            }

            // Switching: after the quiet window, send the PageSet — but only once no push is
            // accumulating. A push arriving during the quiet window is evidence the display is
            // already changing pages (a wheel-button change or late firmware activity); sending
            // a PageSet over it would reintroduce the concurrent-traffic hazard. Wait for the
            // accumulation to be judged first — it may adopt that page and drop the host request
            // (the judgment above cleared _accumCloseAt, so this fires the same tick it resolves).
            if (State == ItmLifecycleState.Switching && _quietUntil != 0 && now >= _quietUntil
                && _accumCloseAt == 0)
            {
                _quietUntil = 0;
                // Counted against the limit only now: a restore that gave way before
                // sending anything has done nothing.
                if (_keepOnRestore)
                    _keepOnRestoreTimes.Enqueue(now);
                _session.RequestPageSet(_seat, _targetPage);
                ArmOnDrain(_targetPage);
            }

            // Unavailable: backoff expiry retries the strongest rung (gate cycle with
            // PageSet-while-off — the most reliable recovery observed).
            if (State == ItmLifecycleState.Unavailable && now >= _retryAt)
            {
                _log("ITM: retrying after backoff — gate cycle for page " + _targetPage);
                EnterRecovery(_targetPage, Rung.GateCycle);
            }

            // The session sends what this display has queued, and nothing of any other
            // display's. Once the last of its commands has been accepted, its expectation is
            // armed and a deferred judgment runs.
            _session.Pump(_seat, now);
            if (!_session.Busy(_seat))
                AfterDrain(now);

            // Expected-push deadline. Deferred while an accumulation is open — a push is
            // mid-flight and the judgment will resolve it.
            if (_deadlineAt != 0 && now >= _deadlineAt && _accumCloseAt == 0 && !_session.Busy(_seat))
            {
                ClearExpectation();
                OnPushMissed();
            }
        }

        // ── Procedures ───────────────────────────────────────────────────

        // Cold entry (start, restart, wheel change, power cycle): the session's cold start —
        // gate-off, PageSet, gate-on, each latched on transport accept; confirmation only ever
        // comes from the push. A PageSet sent while gated off is applied by the gate-on, and
        // that is the one sequence a freshly seated or powered display answers every time: a
        // PageSet alone it often ignores. The enable is kept for official-software parity — it
        // has never been observed to do anything, and no state transition depends on it. The
        // handle map is dropped: host state must never be used to infer firmware state.
        private void ColdEntry(string why)
        {
            AbandonInFlight();
            _subs.Clear();
            _subsSnapshot = null;
            CurrentPage = 0;
            _pendingRequest = 0;
            _keepOnRestoreTimes.Clear();
            _keepOnLimitLogged = false;
            _settlePage = 0;

            byte page = EffectiveDefaultPage();
            _targetPage = page;
            State = ItmLifecycleState.BringUp;
            _session.RequestColdStart(_seat, page);
            ArmOnDrain(page);
            _log("ITM: bring-up (" + why + ") — reset + gate-off + enable + PageSet(" + page + ") + gate-on");
        }

        private void BeginSwitch(byte page)
        {
            _targetPage = page;
            State = ItmLifecycleState.Switching;
            ClearExpectation();
            _graceUntil = 0;
            _quietUntil = _now() + SwitchQuietMs;   // values are suspended from this instant
        }

        private void EnterRecovery(byte target, Rung rung)
        {
            _targetPage = target;
            State = ItmLifecycleState.Recovery;
            _rung = rung;
            StartRung();
        }

        // The ladder, quiet throughout (the driver sends nothing outside Synced): re-PageSet ×2 →
        // flip-away-and-back (a genuine change MUST push, converting silence into a hard signal) →
        // gate cycle with PageSet-while-off (the most reliable recovery observed; also the only
        // move that un-wedges a display that stopped responding to PageSets) → Unavailable.
        // Every rung logs what it tried — the ladder doubles as field diagnostics.
        private void StartRung()
        {
            ClearProcedure();
            ClearExpectation();
            switch (_rung)
            {
                case Rung.PageSet1:
                case Rung.PageSet2:
                    _log("ITM retry: " + RungName(_rung) + " — PageSet(" + _targetPage + ")");
                    _session.RequestPageSet(_seat, _targetPage);
                    ArmOnDrain(_targetPage);
                    break;
                case Rung.FlipAway:
                    _flipPage = PickFlipPage(_targetPage);
                    _log("ITM retry: flip-away-and-back — PageSet(" + _flipPage + ") then back to " + _targetPage);
                    _session.RequestPageSet(_seat, _flipPage);
                    ArmOnDrain(_flipPage);
                    break;
                case Rung.FlipBack:
                    _session.RequestPageSet(_seat, _targetPage);
                    ArmOnDrain(_targetPage);
                    break;
                case Rung.GateCycle:
                    _log("ITM retry: gate cycle — gate-off, PageSet(" + _targetPage + ") while off, gate-on (display blanks briefly)");
                    _session.RequestGateCycle(_seat, _targetPage);
                    ArmOnDrain(_targetPage);
                    break;
            }
        }

        private void OnPushMissed()
        {
            // A PageSet to the legacy page can correctly push nothing (it carries no telemetry
            // parameters, and it may already be shown). A missed push there means we're on the
            // legacy page — confirm it, don't recover away from it.
            if ((State == ItmLifecycleState.AwaitPush || State == ItmLifecycleState.Switching)
                && IsLegacyPage(_targetPage))
            {
                ConfirmSync(_targetPage, "on the Legacy page (no push expected)");
                return;
            }

            switch (State)
            {
                case ItmLifecycleState.AwaitPush:
                case ItmLifecycleState.Switching:
                    _log("ITM: no push within " + PushDeadlineMs + " ms for page " + _targetPage +
                         " — retrying (a PageSet to the already-shown page correctly pushes nothing;" +
                         " the ladder disambiguates)");
                    EnterRecovery(_targetPage, Rung.PageSet1);
                    break;
                case ItmLifecycleState.Recovery:
                    AdvanceRung();
                    break;
            }
        }

        private void AdvanceRung()
        {
            switch (_rung)
            {
                case Rung.PageSet1:
                    _rung = Rung.PageSet2; StartRung(); break;
                case Rung.PageSet2:
                    _rung = Rung.FlipAway; StartRung(); break;
                case Rung.FlipAway:   // the flip page didn't push — a hard failure signal
                case Rung.FlipBack:
                    _rung = Rung.GateCycle; StartRung(); break;
                case Rung.GateCycle:
                    if (_keepOnRestore)
                        GiveUpKeepOnRestore();
                    else
                        EnterUnavailable();
                    break;
            }
        }

        // A restore gets one pass of the ladder. If that fails, something is holding ITM off:
        // settle on legacy rather than keep cycling the gate against it.
        private void GiveUpKeepOnRestore()
        {
            byte target = _targetPage;
            AbandonInFlight();
            // Legacy has no fields: anything picked up during the failed restore is not a page.
            _subs.Clear();
            _subsSnapshot = null;
            State = ItmLifecycleState.Synced;
            CurrentPage = LegacyPageNumber();
            SyncGeneration++;
            NoteKeepOnStopped("ITM Recovery could not bring the page back");
            _log("ITM: could not bring page " + target + " back — leaving the display on the Legacy page");

            byte pending = _pendingRequest;
            _pendingRequest = 0;
            if (pending != 0 && pending != CurrentPage)
                BeginSwitch(pending);
        }

        private void EnterUnavailable()
        {
            State = ItmLifecycleState.Unavailable;
            AbandonInFlight();
            // UnavailableBackoffMs is publicly settable — tolerate a null/empty list rather
            // than crashing the lifecycle on a bad tunable.
            var steps = UnavailableBackoffMs;
            int backoff;
            if (steps == null || steps.Count == 0)
                backoff = 5_000;
            else
            {
                backoff = steps[Math.Min(_backoffIdx, steps.Count - 1)];
                if (_backoffIdx < steps.Count - 1)
                    _backoffIdx++;
            }
            _retryAt = _now() + backoff;
            _log("ITM: retries exhausted for page " + _targetPage + " — display unavailable, retrying in "
                 + (backoff / 1000) + " s. If this persists, another program may be driving the display.");
        }

        // ── Push judgment ────────────────────────────────────────────────

        // Judges the state of the handle map after an accumulation window closes. Matching is
        // on the parameter SET (handles are setup-specific and can re-bind); the map itself was
        // already adopted entry-by-entry as reports arrived. Runs only with the command queue
        // drained (mid-procedure closes are deferred to the drain), so the armed expectation
        // is always in place when its push is judged.
        private void JudgeAccumulation(long now)
        {
            var set = SubscribedParamSet();

            if (set.Count == 0)
            {
                // Unsubscribe-only push (no telemetry parameters).
                // - If we asked for the legacy page, this IS its confirming push — the legacy
                //   ITM page carries no parameters, so an unsubscribe-all is all it emits.
                if (ExpectsTargetPush() && IsLegacyPage(_targetPage))
                {
                    ClearExpectation();
                    _graceUntil = 0;
                    ConfirmSync(_targetPage, "on the Legacy page");
                    return;
                }
                // - A restore, and Legacy or the tuning menu picked with the tuning-menu button:
                //   the user's choice wins. A page command already sent is ignored in the tuning
                //   menu, or brings its page, which is then taken as a change made at the wheel.
                if (_keepOnRestore && _pushTouched == true && ExpectsTargetPush())
                {
                    bool sent = !(State == ItmLifecycleState.Switching && _quietUntil != 0);
                    AbandonInFlight();
                    if (sent)
                        ForgetLastKeepOnRestore();
                    _pendingRequest = 0;
                    _settlePage = 0;
                    State = ItmLifecycleState.Synced;
                    CurrentPage = LegacyPageNumber();
                    SyncGeneration++;
                    _log("ITM: Legacy page or tuning menu chosen at the wheel (tuning-menu button in use) — leaving it there");
                    return;
                }
                // - A restore waiting on the vendor service that has not sent its page yet: the
                //   service is still at it, so go back to waiting.
                if (_restoringOutsideDrop && State == ItmLifecycleState.Switching && _quietUntil != 0)
                {
                    _settlePage = _targetPage;
                    _settleRestoreAt = now + SettleQuietMs;
                    _keepOnRestore = false;
                    _restoringOutsideDrop = false;
                    _pendingRequest = 0;
                    _quietUntil = 0;
                    State = ItmLifecycleState.Synced;
                    return;
                }
                // - In Synced it may be the front half of a page change (subs arrive within
                //   grace) or the display moving to the legacy page (wheel button) — grace
                //   decides (see the grace-expiry handling in Tick).
                if (State == ItmLifecycleState.Synced)
                    _graceUntil = now + UnsubGraceMs;
                return;
            }

            byte matchedPage = PageForParamSet(set);

            // The armed expectation confirms the procedure.
            if (_armedPage != 0 && SetEqualsPage(set, _armedPage))
            {
                byte page = _armedPage;
                ClearExpectation();
                _graceUntil = 0;
                if (State == ItmLifecycleState.Recovery && _rung == Rung.FlipAway && page == _flipPage)
                {
                    // Flip page confirmed — now flip back to the target.
                    _rung = Rung.FlipBack;
                    StartRung();
                    return;
                }
                ConfirmSync(page, "push confirmed");
                return;
            }

            // A push for the in-flight target that lands before the expectation is armed
            // (early) or after a rung re-targeted it (late). NOT during the flip-away rung:
            // there the flip PageSet is already accepted, so the display is about to move
            // again — confirming the target now would resume values mid-transition and
            // abandon the flip; wait for the flip page's push instead.
            if (ExpectsTargetPush() && SetEqualsPage(set, _targetPage)
                && !(State == ItmLifecycleState.Recovery && _rung == Rung.FlipAway))
            {
                ClearExpectation();
                _graceUntil = 0;
                ConfirmSync(_targetPage, "push confirmed (early)");
                return;
            }

            // A restore that has not sent its page command yet yields to a change the display
            // is making by itself: the drop was the front of a slow page change, not ITM going
            // off. Back to Synced, where grace waits for the rest. A page request queued behind
            // the restore is dropped, as it is for any change the display makes by itself.
            if (_keepOnRestore && State == ItmLifecycleState.Switching && _quietUntil != 0 && matchedPage == 0)
            {
                _keepOnRestore = false;
                _restoringOutsideDrop = false;
                _pendingRequest = 0;
                _quietUntil = 0;
                State = ItmLifecycleState.Synced;
                _graceUntil = now + UnsubGraceMs;
                return;
            }

            // Unexpected push: adopt, never fight.
            switch (State)
            {
                case ItmLifecycleState.Synced:
                    if (matchedPage == 0)
                    {
                        // A set that forms no page is most likely a fragment of a change
                        // still in flight (fragmented slower than the accumulation window).
                        // Suspend values (grace) and wait for the rest; grace expiry adopts
                        // whatever proved stable.
                        _graceUntil = now + UnsubGraceMs;
                        return;
                    }
                    _graceUntil = 0;
                    _settlePage = 0;
                    CurrentPage = matchedPage;
                    SyncGeneration++;
                    _log("ITM: page changed at the wheel — now page " + matchedPage + ": " + DescribeMap());
                    break;
                case ItmLifecycleState.AwaitPush:
                case ItmLifecycleState.Switching:
                case ItmLifecycleState.Recovery:
                case ItmLifecycleState.Unavailable:
                    // A COMPLETE different page than asked for (wheel button, late push from a
                    // boot-cold base): the display is demonstrably alive — sync to reality. Any
                    // queued host request is dropped rather than fought. Two look-alikes are
                    // NOT that and must not resolve the procedure:
                    // - a set matching no page is a fragment mid-flight; the rest lands in a
                    //   later accumulation — resuming values on it would reopen the re-bound-
                    //   handle hazard, so let the deadline/ladder decide;
                    // - a set matching the page we're LEAVING is a straggler re-announcement,
                    //   not a user action — confirming it would silently cancel the switch;
                    // - during flip-away the accepted flip PageSet means the display is about
                    //   to move again — wait for the flip push (or the deadline).
                    if (matchedPage == 0 || matchedPage == CurrentPage
                        || (State == ItmLifecycleState.Recovery && _rung == Rung.FlipAway))
                        break;
                    _pendingRequest = 0;
                    ClearExpectation();
                    _rung = Rung.None;
                    _graceUntil = 0;
                    ConfirmSync(matchedPage, "adopted unexpected push");
                    break;
                default:
                    // Idle / Disabled: keep the adopted map, no transition. While the user has
                    // ITM gated off, a push means someone else gated it on — note it, don't fight.
                    CurrentPage = matchedPage;
                    if (State == ItmLifecycleState.Disabled)
                        _log("ITM: subscription push received while gated off — another program may be driving the display");
                    break;
            }
        }

        private bool ExpectsTargetPush()
        {
            return State == ItmLifecycleState.AwaitPush
                || State == ItmLifecycleState.Switching
                || State == ItmLifecycleState.Recovery;
        }

        private void ConfirmSync(byte page, string why)
        {
            bool recovered = State == ItmLifecycleState.Recovery || State == ItmLifecycleState.Unavailable;
            // A restore whose page command was answered before the gate cycle found ITM still
            // on. The display had only moved to the legacy page, which someone picked: go back
            // there. A page that returns before the command is sent came back by itself.
            bool restoreSent = _keepOnRestore
                && !(State == ItmLifecycleState.Switching && _quietUntil != 0);
            bool pickedLegacy = restoreSent && !_restoringOutsideDrop && page == _targetPage
                && LegacyPageNumber() != 0
                && !(State == ItmLifecycleState.Recovery && _rung == Rung.GateCycle);
            _keepOnRestore = false;
            _restoringOutsideDrop = false;
            if (!IsLegacyPage(page))
                _settlePage = 0;
            State = ItmLifecycleState.Synced;
            CurrentPage = page;
            _rung = Rung.None;
            _backoffIdx = 0;
            SyncGeneration++;
            _log("ITM: " + why + " — page " + (page == 0 ? "?" : page.ToString())
                 + (recovered ? " (after retrying)" : "") + ": " + DescribeMap());

            // Reached a synced display with no game feeding it — a bring-up at connect or a
            // page change while idle. Clear the fields to placeholders so the page shows --- ,
            // not a previous session's cached values; a game arriving repaints over them. (Not
            // for the legacy page, which has no fields.)
            if (!_wasLive && !IsLegacyPage(page))
                _session.RequestFieldReset(_seat);

            byte next = _pendingRequest;
            _pendingRequest = 0;
            if (pickedLegacy)
            {
                ForgetLastKeepOnRestore();
                _log("ITM: page " + page + " came back at once, so ITM was still on and the Legacy page"
                     + " was picked — returning to it");
                if (next == 0)
                    next = LegacyPageNumber();
            }
            if (next != 0 && next != page)
                BeginSwitch(next);
        }

        // A legacy page someone picked is not a drop, and must not use up the restore limit.
        private void ForgetLastKeepOnRestore()
        {
            int keep = _keepOnRestoreTimes.Count - 1;
            for (int i = 0; i < keep; i++)
                _keepOnRestoreTimes.Enqueue(_keepOnRestoreTimes.Dequeue());
            if (keep >= 0)
                _keepOnRestoreTimes.Dequeue();
        }

        // ── What follows the session's sends ─────────────────────────────

        // The display is to be off: drop what it was doing and have the session gate off.
        private void TurnOff()
        {
            ClearProcedure();
            _session.TurnOff(_seat);
        }

        private void ArmOnDrain(byte page)
        {
            _armOnDrain = true;
            _armPage = page;
        }

        // Runs each tick once the session has nothing of this display's left to send.
        private void AfterDrain(long now)
        {
            if (_armOnDrain)
            {
                _armOnDrain = false;
                _armedPage = _armPage;
                _deadlineAt = now + PushDeadlineMs;
                if (State == ItmLifecycleState.BringUp)
                    State = ItmLifecycleState.AwaitPush;
            }

            // A push accumulation that closed while the commands were still being accepted
            // is judged now, with the expectation armed — the one JudgeAccumulation path
            // handles it exactly as if it had arrived after the drain. Judging is strictly
            // push-driven: with no push, the map alone can look "already right" from stale
            // pre-procedure state (e.g. a resume to the page shown before the exit), and
            // that must never self-confirm.
            if (_judgeAtDrain)
            {
                _judgeAtDrain = false;
                JudgeAccumulation(now);
            }
        }

        private void NoteKeepOnStopped(string note)
        {
            _keepOnNote = note;
            _keepOnNoteGeneration = SyncGeneration;
        }

        private void PruneKeepOnRestores(long now)
        {
            while (_keepOnRestoreTimes.Count > 0 && now - _keepOnRestoreTimes.Peek() >= KeepOnWindowMs)
                _keepOnRestoreTimes.Dequeue();
        }

        private void ClearProcedure()
        {
            _session.Abandon(_seat);
            _armOnDrain = false;
            _judgeAtDrain = false;
            _quietUntil = 0;
        }

        private void ClearExpectation()
        {
            _armedPage = 0;
            _deadlineAt = 0;
        }

        // Drops everything in flight: the command procedure, the push expectation, an open
        // accumulation, the grace window, and the recovery rung. Used by every transition
        // that abandons the current activity (stop, cold entry, user off) — hand-picked subsets
        // at each site drift, and a survivor (e.g. an open accumulation crossing a cold entry)
        // can mis-attribute a stale push to the new session.
        private void AbandonInFlight()
        {
            ClearProcedure();
            ClearExpectation();
            _accumCloseAt = 0;
            _graceUntil = 0;
            _rung = Rung.None;
            _keepOnRestore = false;
            _restoringOutsideDrop = false;
        }

        // ── Page catalog helpers ─────────────────────────────────────────

        private readonly HashSet<ushort> _setScratch = new HashSet<ushort>();

        private HashSet<ushort> SubscribedParamSet()
        {
            _setScratch.Clear();
            foreach (var kv in _subs)
                _setScratch.Add(kv.Value.ParamId);
            return _setScratch;
        }

        // The wire page whose parameter set exactly matches, or 0 if none does. Set matching is
        // the only reliable identification: handles are allocation-strategy-specific, and the
        // page number itself is never echoed anywhere in a push.
        private byte PageForParamSet(HashSet<ushort> set)
        {
            foreach (var p in ItmDeviceCatalog.PagesFor(_deviceId))
            {
                if (p.Params.Count != set.Count || p.Params.Count == 0)
                    continue;
                bool all = true;
                for (int i = 0; i < p.Params.Count; i++)
                {
                    if (!set.Contains(p.Params[i]))
                    {
                        all = false;
                        break;
                    }
                }
                if (all)
                    return p.Number;
            }
            return 0;
        }

        // The catalog entry for a wire page number on this device, or null if unknown.
        private ItmPageInfo PageInfoFor(byte page)
        {
            if (page != 0)
                foreach (var p in ItmDeviceCatalog.PagesFor(_deviceId))
                    if (p.Number == page)
                        return p;
            return null;
        }

        private bool SetEqualsPage(HashSet<ushort> set, byte page)
        {
            var info = PageInfoFor(page);
            // An unknown page (no catalog entry) can't be matched exactly — accept any non-empty
            // set as that procedure's outcome. Armed pages are always catalog pages, so this is
            // only a safety net.
            if (info == null)
                return set.Count > 0;
            // The legacy page carries no parameters, so its confirming push is the empty
            // unsubscribe-all (handled earlier in JudgeAccumulation). A NON-empty set reaching
            // here is a telemetry page and must never match legacy — otherwise we'd confirm
            // "on legacy" while holding telemetry subscriptions.
            if (info.Params.Count == 0)
                return set.Count == 0;

            var expected = info.Params;
            if (expected.Count != set.Count)
                return false;
            for (int i = 0; i < expected.Count; i++)
                if (!set.Contains(expected[i]))
                    return false;
            return true;
        }

        // The legacy ITM page has no telemetry parameters — its PageSet pushes only an
        // unsubscribe-all (or nothing, if already there), which the matcher must treat as a
        // valid destination rather than a dropped-subscriptions failure.
        private bool IsLegacyPage(byte page)
        {
            var info = PageInfoFor(page);
            return info != null && info.IsLegacy;
        }

        // The wire page number for a content page on this device, or 0 if not offered.
        private byte PageNumberFor(ItmPage page)
        {
            foreach (var p in ItmDeviceCatalog.PagesFor(_deviceId))
                if (p.Page == page)
                    return p.Number;
            return 0;
        }

        // Steps from a catalog page by delta, wrapping around this device's pages. From a
        // page that is not in the catalog (a set the display adopted that matches none),
        // forward lands on the first page and backward on the last.
        private byte StepCatalogPage(byte fromPage, int delta)
        {
            var pages = ItmDeviceCatalog.PagesFor(_deviceId);
            int count = pages.Count;
            if (count == 0)
                return 0;

            int index = -1;
            for (int i = 0; i < count; i++)
            {
                if (pages[i].Number == fromPage)
                {
                    index = i;
                    break;
                }
            }
            if (index < 0)
                return delta > 0 ? pages[0].Number : pages[count - 1].Number;

            int nextIndex = (int)((((long)index + delta) % count + count) % count);
            return pages[nextIndex].Number;
        }

        // The device's legacy page number, or 0 if it has none.
        private byte LegacyPageNumber()
        {
            foreach (var p in ItmDeviceCatalog.PagesFor(_deviceId))
                if (p.IsLegacy)
                    return p.Number;
            return 0;
        }

        // The configured starting page resolved to a real page on this device. Guards against a
        // 0 (unset) or an out-of-range value (e.g. a page number saved for a different display)
        // becoming a PageSet(0) or a target no push can ever confirm — falls back to the
        // device's first page.
        private byte EffectiveDefaultPage()
        {
            if (PageInfoFor(DefaultPage) != null)
                return DefaultPage;
            var pages = ItmDeviceCatalog.PagesFor(_deviceId);
            return pages.Count > 0 ? pages[0].Number : (byte)1;
        }

        // A different telemetry page to flip to — a genuine page change must push, so the flip
        // converts "no push" from ambiguous into a hard failure signal.
        private byte PickFlipPage(byte target)
        {
            foreach (var p in ItmDeviceCatalog.PagesFor(_deviceId))
                if (p.Params.Count > 0 && p.Number != target)
                    return p.Number;
            return target == 1 ? (byte)2 : (byte)1;
        }
    }
}
