using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.Lab.Rig
{
    /// <summary>
    /// Turns a scenario's steps into sends on a connection it is lent. It does
    /// not open, watch or close the connection: the host that owns the
    /// <see cref="FanatecWheelbase"/> attaches it and calls <see cref="Tick"/>
    /// from the one thread that does hardware work, as the plugin's update
    /// thread does. Each tick runs the ITM lifecycle and one queued job at a
    /// time. Every report goes through FanaBridge.Core's transport, so the HID
    /// trace records it like the plugin's.
    ///
    /// A session ends in two parts. <see cref="CloseToWork"/> can be called
    /// from any thread and does not wait: it refuses new steps and settles
    /// the ones outstanding. <see cref="RunExitRules"/> is the owner's to
    /// call, on the hardware thread, once it has stopped ticking and before it
    /// closes or takes back the connection: it leaves the base as the lab
    /// should.
    ///
    /// Steps are queued from any thread. Everything else here belongs to the
    /// hardware thread, except <see cref="CloseToWork"/>.
    /// </summary>
    /// <summary>What became of the ITM gate when an owner sealed the rig (<see cref="LabRig.SealAndSettleGate"/>).</summary>
    public enum GateSettlement
    {
        /// <summary>The lab had not left the gate off.</summary>
        NothingOwed,

        /// <summary>The lab had left the gate off, and the gate-on was delivered.</summary>
        TurnedBackOn,

        /// <summary>The lab had left the gate off, and the gate-on could not be delivered.</summary>
        LeftOff,

        /// <summary>
        /// A report of the lab's was still being written when the wait ran
        /// out, so nothing could be sent behind it. ITM is off if the lab had
        /// left it off, or if that report switches it off, and nothing of the
        /// lab's will switch it back on.
        /// </summary>
        WriteStuck,
    }

    public sealed class LabRig
    {
        private readonly Action<string> _log;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        // Guards the queue, _closed and taking a job as the current one, so
        // closing from another thread can never miss a job on its way from
        // the queue to the hardware thread.
        private readonly object _sync = new object();
        private readonly Queue<RigJob> _jobs = new Queue<RigJob>();
        private bool _closed;
        private RigJob? _current;

        private FanatecWheelbase? _wheelbase;
        private OutputCommands? _outputs;
        private LabItm? _itm;
        private volatile ItmGateGuard? _gate;
        private Func<bool>? _stillThisBase;
        private Func<StepFailureKind?>? _baseProblem;
        private bool _sealed;                    // under _sync
        private GateSettlement? _settlement;     // under _sync
        private int _wheelChanged;
        private int _hardwareThread;
        private volatile bool _exited;

        public LabRig(Action<string> log)
        {
            _log = log ?? (_ => { });
        }

        /// <summary>Tests: what the lab's ITM traffic goes through.</summary>
        internal ItmGateGuard? Gate => _gate;

        /// <summary>
        /// Lends the rig a connection. The owner keeps it: it connects,
        /// reconnects and closes it, and the rig only sends through it. Call
        /// once, on the hardware thread, before the first <see cref="Tick"/>.
        /// Steps queued before this wait for it.
        /// </summary>
        /// <param name="wheelbase">The connection.</param>
        /// <param name="stillThisBase">
        /// For an owner whose connection can come back as a different base
        /// (it reconnects by itself to whatever Fanatec base it finds): asked
        /// whenever the rig is about to send, and false while the base on the
        /// connection is not the one the session started on. The rig then
        /// treats the base as gone: steps fail as they do with nothing
        /// connected, and nothing, the exit rules included, is sent to a base
        /// the session did not set up. Null when the connection can only ever
        /// be the one base.
        /// </param>
        public void Attach(FanatecWheelbase wheelbase, Func<bool>? stillThisBase = null) =>
            Attach(wheelbase, stillThisBase, null);

        /// <summary>
        /// As <see cref="Attach(FanatecWheelbase, Func{bool})"/>, for an owner
        /// that can also say why the base on its connection cannot be sent
        /// to: <paramref name="baseProblem"/> returns null while it is the
        /// session's base, and otherwise which of
        /// <see cref="StepFailureKind.BaseNotConnected"/>,
        /// <see cref="StepFailureKind.AnotherBase"/> and
        /// <see cref="StepFailureKind.BaseNotIdentified"/> it is. A step that
        /// fails for want of the base then carries the reason it failed for,
        /// as it was at that moment.
        /// </summary>
        public void Attach(FanatecWheelbase wheelbase, Func<StepFailureKind?> baseProblem)
        {
            if (baseProblem == null) throw new ArgumentNullException(nameof(baseProblem));
            Attach(wheelbase, () => baseProblem() == null, baseProblem);
        }

        private void Attach(FanatecWheelbase wheelbase, Func<bool>? stillThisBase, Func<StepFailureKind?>? baseProblem)
        {
            if (_wheelbase != null) throw new InvalidOperationException("The rig already has a connection.");
            if (_exited) throw new InvalidOperationException("The rig has finished.");
            _wheelbase = wheelbase ?? throw new ArgumentNullException(nameof(wheelbase));
            _stillThisBase = stillThisBase;
            _baseProblem = baseProblem;
            Volatile.Write(ref _hardwareThread, Environment.CurrentManagedThreadId);
            _wheelbase.WheelChanged += OnWheelChanged;
            // Everything the lab sends goes through the gate guard, raw steps
            // included, so a gate-off from any of it is undone when the session
            // ends, and so the owner can stop all of it in one place.
            var gate = new ItmGateGuard(_wheelbase.Transport, stillThisBase);
            lock (_sync)
            {
                // Sealed before it had a connection: it gets one that sends nothing.
                if (_sealed) gate.Seal(0);
                _gate = gate;
            }
            _outputs = new OutputCommands(gate.ForOutputs());
            _itm = new LabItm(new ItmEncoder(gate), () => _clock.ElapsedMilliseconds, _log);
        }

        // Whether the base can be sent to: connected, and still the one the
        // session is for.
        private bool Reachable(FanatecWheelbase wb) => wb.IsConnected && (_stillThisBase == null || _stillThisBase());

        public Task<StepResult> SetAsync(Step step, CancellationToken ct)
        {
            if (step.Output == "itm") return Enqueue(new ItmJob(step), ct, 8000);
            if (step.Output == "buttonAnimation") return Enqueue(new AnimationJob(step.Ms ?? 0), ct, (step.Ms ?? 0) + 5000);
            return Enqueue(new OnceJob(r => r.DoSet(step)), ct, 8000);
        }

        public Task<StepResult> BlankAsync(string output, CancellationToken ct) =>
            Enqueue(new OnceJob(r => r.DoBlank(output)), ct, 3000);

        public Task<StepResult> ReadIdentityAsync(Step step, CancellationToken ct) =>
            Enqueue(new IdentityJob(step), ct, step.TimeoutMs ?? 15000);

        /// <summary>
        /// Queues work of the host's own, to run on the hardware thread in turn
        /// with the scenario's steps: closing or reopening a connection it
        /// owns, for one. <paramref name="tick"/> is given whether the base is
        /// connected, and returns a result when done or null to be called
        /// again next tick.
        /// </summary>
        public Task<StepResult> RunAsync(Func<bool, StepResult?> tick, CancellationToken ct, int timeoutMs) =>
            Enqueue(new HostJob(tick ?? throw new ArgumentNullException(nameof(tick))), ct, timeoutMs);

        /// <summary>
        /// A wheel change, on whatever thread the connection raises it: the
        /// lab goes idle on ITM, and turns a gate it left off back on. Raised
        /// on the hardware thread, which is where an owner servicing its own
        /// connection raises it, that happens at once, ahead of whatever the
        /// connection sends next. Raised on any other thread, this only
        /// records it, and the next <see cref="Tick"/> acts on it before
        /// anything else.
        /// </summary>
        internal void OnWheelChanged()
        {
            var wb = _wheelbase;
            if (wb != null && !_exited && Volatile.Read(ref _hardwareThread) == Environment.CurrentManagedThreadId)
                ReleaseItm(Reachable(wb));
            else
                Interlocked.Exchange(ref _wheelChanged, 1);
        }

        /// <summary>
        /// The owner's connection monitor saw the base go. Nothing can be sent
        /// any more, so this only stops the ITM lifecycle.
        /// </summary>
        public void ConnectionLost() => _itm?.Stop();

        private Task<StepResult> Enqueue(RigJob job, CancellationToken ct, int timeoutMs)
        {
            job.TimeoutMs = timeoutMs;
            // Cancellation is hooked up before the hardware thread can see the
            // job, so one whose token is already cancelled is never run.
            ct.Register(() => job.Tcs.TrySetCanceled());
            lock (_sync)
            {
                if (_closed || job.Tcs.Task.IsCompleted)
                {
                    job.Tcs.TrySetCanceled();
                    return job.Tcs.Task;
                }
                _jobs.Enqueue(job);
            }
            return job.Tcs.Task;
        }

        /// <summary>
        /// Closes the rig to work, from any thread, without waiting for the
        /// hardware thread. From here on a step that is queued completes at
        /// once as cancelled, and the step in progress and every step still
        /// queued are cancelled too, so nothing is left waiting on a rig that
        /// will not run it. A step the hardware thread is in the middle of
        /// still runs to its end there; only its result is dropped.
        ///
        /// This sends nothing. Leaving the base tidy is
        /// <see cref="RunExitRules"/>, which the connection's owner calls.
        /// </summary>
        public void CloseToWork()
        {
            lock (_sync)
            {
                _closed = true;
                while (_jobs.Count > 0) _jobs.Dequeue().Tcs.TrySetCanceled();
                _current?.Tcs.TrySetCanceled();
            }
        }

        // ── Hardware thread ──────────────────────────────────────────────

        /// <summary>
        /// One pass of the hardware thread, after the owner has serviced its
        /// connection. <paramref name="connected"/> is the owner's word on
        /// whether the base can be reached this tick. Does nothing once
        /// <see cref="RunExitRules"/> has run.
        /// </summary>
        public void Tick(bool connected)
        {
            if (_exited) return;
            var wb = _wheelbase ?? throw new InvalidOperationException("The rig has no connection yet.");
            Volatile.Write(ref _hardwareThread, Environment.CurrentManagedThreadId);
            try
            {
                Work(wb, connected && (_stillThisBase == null || _stillThisBase()));
            }
            catch (Exception ex)
            {
                _log("Rig tick failed: " + ex.Message);
                FailCurrent(ex.Message);
            }
        }

        private void Work(FanatecWheelbase wb, bool connected)
        {
            if (Interlocked.Exchange(ref _wheelChanged, 0) != 0)
                ReleaseItm(connected && Reachable(wb));

            if (connected)
            {
                wb.DrainItmReports(r => _itm!.OnReport(r));
                _itm!.Tick();
            }

            if (_current == null)
            {
                lock (_sync)
                {
                    if (_jobs.Count > 0)
                    {
                        _current = _jobs.Dequeue();
                        _current.StartedMs = _clock.ElapsedMilliseconds;
                    }
                }
            }
            if (_current == null) return;

            if (_current.Tcs.Task.IsCompleted)
            {
                // Cancelled from the runner (abort, redo) or by closing the
                // rig to work: undo what it started.
                if (_current.Begun) _current.Abandon(this, connected);
                _current = null;
                return;
            }
            var result = _current.Tick(this, connected);
            _current.Begun = true;
            if (result == null && _clock.ElapsedMilliseconds - _current.StartedMs > _current.TimeoutMs)
            {
                result = _current.TimedOut(this, connected);
                _current.Abandon(this, connected);
            }
            if (result != null)
            {
                _current.Tcs.TrySetResult(result);
                _current = null;
            }
        }

        /// <summary>
        /// Fails the step in progress, so the runner is not left waiting. For
        /// an owner whose own part of the tick (servicing the connection)
        /// threw before it could call <see cref="Tick"/>.
        /// </summary>
        public void FailCurrent(string error)
        {
            var job = _current;
            if (job == null) return;
            _current = null;
            job.Tcs.TrySetResult(StepResult.Failure(error));
            // What the step had started must not carry on behind a failed
            // step: an ITM lifecycle would keep climbing its recovery ladder.
            if (!job.Begun) return;
            var wb = _wheelbase;
            try { job.Abandon(this, wb != null && Reachable(wb)); }
            catch (Exception ex) { _log("Stopping the failed step's work failed: " + ex.Message); }
        }

        /// <summary>
        /// The exit rules: what the lab owes the base when a session ends,
        /// however it ended. Blanks what the lab lit, hands the 7-segment back
        /// to the firmware, and turns ITM back on if the lab left it gated
        /// off. The gate is kept by the device, so a gate-on that is missed
        /// here stays missed. Then lets go of the connection.
        ///
        /// The connection's owner calls this on the hardware thread, after
        /// its last <see cref="Tick"/> and before it closes or takes back the
        /// connection, with nothing of its own sent in between. Calling it
        /// again does nothing, and so does calling it for a rig that was never
        /// attached. It also closes the rig to work, in case the session has
        /// not.
        /// </summary>
        public void RunExitRules()
        {
            CloseToWork();
            if (_exited) return;
            _exited = true;
            var wb = _wheelbase;
            if (wb == null) return;   // never attached: nothing was sent

            try
            {
                bool connected = Reachable(wb);
                try
                {
                    if (connected) DoBlank("all");
                }
                catch (Exception ex)
                {
                    _log("Blanking on exit failed: " + ex.Message);
                }
                ReleaseItm(connected, lastChance: true);
            }
            finally
            {
                wb.WheelChanged -= OnWheelChanged;
            }
        }

        /// <summary>
        /// True when the lab turned the ITM gate off and its gate-on was never
        /// delivered: the base could not be reached when the session ended, or
        /// declined the report. The gate is persistent, so the host tells the
        /// person.
        /// </summary>
        public bool GateLeftOff
        {
            get
            {
                var gate = _gate;
                return gate != null && gate.GatedOff;
            }
        }

        /// <summary>
        /// For an owner that has to close the connection now and cannot wait
        /// any longer for the hardware thread, which may still be in a step.
        /// Call it from the thread that will close the connection, before it
        /// does.
        ///
        /// It seals the rig: from here on nothing more is sent through it, by
        /// any thread, so a step still running and the exit rules that follow
        /// it reach nothing. Then it settles the one debt that outlives the
        /// connection. If the lab turned the ITM gate off and no gate-on has
        /// been delivered since, this sends the gate-on itself, once, on the
        /// calling thread. A sealed rig cannot send it again.
        ///
        /// A report that is being written when this is called is waited for,
        /// for <paramref name="waitMs"/>. If it is still being written then,
        /// nothing is sent: a gate-on sent now could land ahead of it, and
        /// the connection is held by it in any case. That is
        /// <see cref="GateSettlement.WriteStuck"/>, and the log says what it
        /// means for ITM.
        ///
        /// What the lab lit is not blanked here: that is lost with the
        /// connection, and a power cycle clears it. The gate is not.
        /// </summary>
        /// <param name="waitMs">How long a report already being written is given to finish.</param>
        public GateSettlement SealAndSettleGate(int waitMs = 250)
        {
            CloseToWork();
            ItmGateGuard? gate;
            lock (_sync)
            {
                _sealed = true;
                if (_settlement != null) return _settlement.Value;
                gate = _gate;
            }

            var settlement = GateSettlement.NothingOwed;
            // Never attached: nothing was sent, so nothing is owed.
            switch (gate?.Seal(waitMs) ?? SealOutcome.NothingOwed)
            {
                case SealOutcome.GateOwed:
                    bool ok = false;
                    try { ok = gate!.SendGateOnAfterSeal(); }
                    catch (Exception ex) { _log("Gate-on failed: " + ex.Message); }
                    settlement = ok ? GateSettlement.TurnedBackOn : GateSettlement.LeftOff;
                    _log(ok
                        ? "The session was still in a step when the connection had to be closed, and had left ITM gated off; gate-on (FF 05 02 01) was sent in its place."
                        : "The session was still in a step when the connection had to be closed, and had left ITM gated off. The base could not be reached to turn it back on. It stays off until FanaBridge or the Fanatec app turns it on.");
                    break;

                case SealOutcome.WriteStuck:
                    _log(gate!.GatedOff
                        ? "A report of the session's was still being written when the connection had to be closed, and ITM is gated off or about to be. Nothing can be sent behind that report, so no gate-on was sent. ITM stays off until FanaBridge or the Fanatec app turns it on."
                        : "A report of the session's was still being written when the connection had to be closed. Nothing can be sent behind it. The session had not left ITM gated off.");
                    // Not remembered: a later call, once that report has
                    // landed, can still settle the gate.
                    return GateSettlement.WriteStuck;
            }
            lock (_sync) _settlement = _settlement ?? settlement;
            return settlement;
        }

        /// <summary>
        /// For an owner about to close the connection itself while the session
        /// goes on, as the EXE's <c>labDisconnect</c> does. It is the last
        /// moment a gate-on can be sent, so unlike <see cref="ReleaseItm(bool)"/>
        /// this also undoes a gate-off a raw step sent.
        /// </summary>
        public void ReleaseItmBeforeClosing(bool connected) => ReleaseItm(connected, lastChance: true);

        /// <summary>
        /// Stops the ITM lifecycle so no recovery rung keeps running, and when
        /// the lab left the gate off (an interrupted gate cycle), turns it back
        /// on. An owner about to close the connection calls this first, while
        /// the gate-on can still be sent. A gate-off that a raw step sent is
        /// left as the scenario put it; only the end of the session, or the
        /// connection being closed, undoes it.
        /// </summary>
        public void ReleaseItm(bool connected) => ReleaseItm(connected, lastChance: false);

        private void ReleaseItm(bool connected, bool lastChance)
        {
            _itm?.Stop();
            var gate = _gate;
            if (gate == null || !gate.GatedOff) return;
            if (gate.HeldOff && !lastChance) return;
            if (!connected)
            {
                if (lastChance)
                    _log("ITM is gated off and the base cannot be reached to turn it back on. It stays off until FanaBridge or the Fanatec app turns it on.");
                return;
            }
            _log(gate.HeldOff
                ? "A raw step left ITM gated off; sending gate-on (FF 05 02 01)."
                : "ITM was left gated off by an interrupted gate cycle; sending gate-on (FF 05 02 01).");
            try
            {
                if (!new ItmEncoder(gate).SetItmMode(true))
                    _log("Gate-on was not delivered; ITM may stay gated off until FanaBridge or the Fanatec app turns it on.");
            }
            catch (Exception ex)
            {
                _log("Gate-on failed: " + ex.Message);
            }
        }

        /// <summary>The connection line for the runner's header: what is connected and what is attached to it.</summary>
        public static LabStatus Describe(FanatecWheelbase wb, bool connected)
        {
            if (!connected) return new LabStatus("Not connected" + (string.IsNullOrEmpty(wb.LastConnectError) ? "" : ": " + wb.LastConnectError), ok: false);
            string attach = IdentityReading.TryDecode(wb.LastRawReport, out var id) ? id.Attachment : "identifying…";
            return new LabStatus((wb.ProductName ?? "Fanatec base") + " · " + attach, ok: true);
        }

        private StepResult DoSet(Step step)
        {
            var unreachable = Unreachable();
            if (unreachable != null) return unreachable;
            bool ok = _outputs!.Set(step);
            return ok ? StepResult.Success() : NotDelivered();
        }

        private StepResult DoBlank(string output)
        {
            var unreachable = Unreachable();
            if (unreachable != null) return unreachable;
            bool ok = true;
            if (output == "all")
            {
                foreach (var o in new List<string>(_outputs!.Touched))
                    ok &= _outputs.Blank(o);
                if (_itm!.Active) ok &= _itm.Reset();
            }
            else if (output == "itm")
                ok = _itm!.Reset();
            else
                ok = _outputs!.Blank(output);
            if (output == "all") ok &= _outputs!.ReleaseDisplay();
            return ok ? StepResult.Success() : NotDelivered();
        }

        // Why the base cannot be sent to right now, as a failed step, or null
        // when it can. One look decides both whether and why, so the reason a
        // step fails for is the one that made it fail.
        private StepResult? Unreachable()
        {
            var wb = _wheelbase;
            if (wb == null || !wb.IsConnected) return NotConnected(StepFailureKind.BaseNotConnected);
            if (_baseProblem != null)
            {
                var problem = _baseProblem();
                return problem == null ? null : NotConnected(problem.Value);
            }
            return _stillThisBase == null || _stillThisBase() ? null : NotConnected(StepFailureKind.AnotherBase);
        }

        // The base could not be sent to when the step came to send. Asked
        // again here because the tick's own look came first: the reason is
        // the one that holds as the step fails.
        private StepResult NotReachable() => Unreachable() ?? NotConnected(StepFailureKind.BaseNotConnected);

        private static StepResult NotConnected(StepFailureKind why)
        {
            switch (why)
            {
                case StepFailureKind.AnotherBase:
                    return StepResult.Failure("The base is not connected: the one on the connection is not the one the session started on.").As(why);
                case StepFailureKind.BaseNotIdentified:
                    return StepResult.Failure("The base is not connected: the one on the connection has not yet said which it is.").As(why);
                default:
                    return StepResult.Failure("The base is not connected.").As(StepFailureKind.BaseNotConnected);
            }
        }

        // What a step that ran out of time waiting for the base was waiting
        // for: a base at all, or the session's own.
        private StepFailureKind WaitedInVainFor()
        {
            var why = Unreachable()?.Kind ?? StepFailureKind.BaseNotConnected;
            return why == StepFailureKind.BaseNotConnected ? StepFailureKind.TimedOutWaitingForBase : why;
        }

        private static StepResult NotDelivered() =>
            StepResult.Failure("The transport did not deliver every report (see the trace).").As(StepFailureKind.NotDelivered);

        // ── Jobs: multi-tick operations run on the hardware thread ───────

        private abstract class RigJob
        {
            public readonly TaskCompletionSource<StepResult> Tcs =
                new TaskCompletionSource<StepResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            public int TimeoutMs;
            public long StartedMs;
            public bool Begun;

            /// <summary>Called when the job times out or is cancelled after it started.</summary>
            public virtual void Abandon(LabRig rig, bool connected) { }

            /// <summary>Returns a result when done, or null to be called again next tick.</summary>
            public abstract StepResult? Tick(LabRig rig, bool connected);

            public virtual StepResult TimedOut(LabRig rig, bool connected) =>
                connected
                    ? StepResult.Failure("Timed out.").As(StepFailureKind.TimedOut)
                    : StepResult.Failure("Timed out waiting for the base to connect.").As(rig.WaitedInVainFor());
        }

        private sealed class OnceJob : RigJob
        {
            private readonly Func<LabRig, StepResult> _run;
            public OnceJob(Func<LabRig, StepResult> run) { _run = run; }
            public override StepResult? Tick(LabRig rig, bool connected) => _run(rig);
        }

        /// <summary>Work the host queued with <see cref="RunAsync"/>.</summary>
        private sealed class HostJob : RigJob
        {
            private readonly Func<bool, StepResult?> _tick;
            public HostJob(Func<bool, StepResult?> tick) { _tick = tick; }
            public override StepResult? Tick(LabRig rig, bool connected) => _tick(connected);
        }

        /// <summary>
        /// Sends a button LED animation frame every rig tick (about 60 a second)
        /// for the step's duration, with the save bytes at 0. Leaves the last
        /// frame showing; a later step blanks it.
        /// </summary>
        private sealed class AnimationJob : RigJob
        {
            private readonly int _ms;
            private long _startMs = -1;
            private int _frames, _failed;

            public AnimationJob(int ms) { _ms = ms; }

            public override StepResult? Tick(LabRig rig, bool connected)
            {
                if (!connected) return rig.NotReachable();
                long now = rig._clock.ElapsedMilliseconds;
                if (_startMs < 0) _startMs = now;
                long elapsed = now - _startMs;
                if (!rig._outputs!.ButtonAnimationFrame(elapsed)) _failed++;
                _frames++;
                if (elapsed < _ms) return null;
                string summary = _frames + " frames in " + elapsed + " ms, " + _failed + " not fully delivered";
                return _failed == 0 ? StepResult.Success(summary) : StepResult.Failure(summary).As(StepFailureKind.NotDelivered);
            }
        }

        private sealed class ItmJob : RigJob
        {
            private readonly Step _step;
            private bool _begun;
            public ItmJob(Step step) { _step = step; }

            public override StepResult? Tick(LabRig rig, bool connected)
            {
                if (!connected) return null;
                var itm = rig._itm!;
                if (!_begun)
                {
                    _begun = true;
                    itm.Begin(_step);
                    return null;
                }
                if (itm.Interrupted)
                    return StepResult.Failure("ITM was stopped before the page was confirmed: the wheel changed or the base went away.")
                        .As(StepFailureKind.ItmInterrupted);
                if (itm.Pending) return null;
                return itm.NotOnPage.Count == 0
                    ? StepResult.Success(itm.Describe())
                    : StepResult.Success(itm.Describe() + "; not on this page: " + string.Join(", ", itm.NotOnPage),
                        ("notOnPage", string.Join(",", itm.NotOnPage)));
            }

            public override StepResult TimedOut(LabRig rig, bool connected) =>
                connected
                    ? StepResult.Failure("ITM did not confirm the page: " + rig._itm!.Describe()).As(StepFailureKind.ItmNotConfirmed)
                    : StepResult.Failure("ITM did not confirm the page: " + rig._itm!.Describe()).As(rig.WaitedInVainFor());

            // A lifecycle left running would keep climbing its recovery ladder,
            // gate cycles included, through the steps that follow.
            public override void Abandon(LabRig rig, bool connected) => rig.ReleaseItm(connected);
        }

        /// <summary>
        /// Waits for a connection, asks the base for one system report and waits
        /// for a reading newer than the one held before asking.
        /// </summary>
        private sealed class IdentityJob : RigJob
        {
            private const int RetriggerMs = 1000;
            private readonly Step _step;
            private byte[]? _before;
            private long _triggeredMs = -1;

            public IdentityJob(Step step) { _step = step; }

            public override StepResult? Tick(LabRig rig, bool connected)
            {
                if (!connected) return null;
                var wb = rig._wheelbase!;
                long now = rig._clock.ElapsedMilliseconds;
                if (_triggeredMs < 0 || now - _triggeredMs > RetriggerMs)
                {
                    _before = wb.LastRawReport;
                    var trigger = new byte[64];
                    trigger[0] = 0xFF; trigger[1] = 0x08; trigger[2] = 0x02;
                    // Through the guard, as everything the rig sends is.
                    rig._gate!.SendCol03(trigger);
                    _triggeredMs = now;
                    return null;
                }

                var raw = wb.LastRawReport;
                if (raw == null || ReferenceEquals(raw, _before)) return null;
                if (!IdentityReading.TryDecode(raw, out var id)) return null;

                var fields = new (string, object?)[]
                {
                    ("wheel", id.Wheel), ("module", id.Module), ("baseType", "0x" + id.BaseType.ToString("X2")),
                    ("hex", BitConverter.ToString(raw).Replace("-", "")),
                };
                var expect = _step.Expect;
                if (expect != null && (!Matches(expect.Wheel, id.Wheel) || !Matches(expect.Module, id.Module)))
                    return StepResult.Failure("Expected " + expect + ", but the base reports " + id.Attachment + ".",
                        "found " + id.Attachment, fields).As(StepFailureKind.WrongAttachment);
                return StepResult.Success("found " + id.Attachment, fields);
            }

            private static bool Matches(string? expected, string actual) =>
                expected == null || string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
        }
    }
}
