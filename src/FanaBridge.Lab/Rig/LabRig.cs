using System;
using System.Collections.Concurrent;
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
    /// Steps are queued from any thread. Everything else here belongs to the
    /// hardware thread, except <see cref="End"/>.
    /// </summary>
    public sealed class LabRig
    {
        private readonly Action<string> _log;
        private readonly BlockingCollection<RigJob> _jobs = new BlockingCollection<RigJob>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly ManualResetEventSlim _ended = new ManualResetEventSlim();
        private FanatecWheelbase? _wheelbase;
        private OutputCommands? _outputs;
        private LabItm? _itm;
        private ItmGateGuard? _gate;
        private volatile bool _attached;
        private volatile bool _endRequested;
        private RigJob? _current;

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
        public void Attach(FanatecWheelbase wheelbase)
        {
            if (_wheelbase != null) throw new InvalidOperationException("The rig already has a connection.");
            _wheelbase = wheelbase ?? throw new ArgumentNullException(nameof(wheelbase));
            _wheelbase.WheelChanged += OnWheelChanged;
            _outputs = new OutputCommands(_wheelbase.Transport);
            _gate = new ItmGateGuard(_wheelbase.Transport);
            _itm = new LabItm(new ItmEncoder(_gate), () => _clock.ElapsedMilliseconds, _log);
            _attached = true;
        }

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

        /// <summary>A wheel change: the lab goes idle on ITM, and turns a gate it left off back on.</summary>
        internal void OnWheelChanged() => ReleaseItm(_wheelbase?.IsConnected ?? false);

        /// <summary>
        /// The owner's connection monitor saw the base go. Nothing can be sent
        /// any more, so this only stops the ITM lifecycle.
        /// </summary>
        public void ConnectionLost() => _itm?.Stop();

        private Task<StepResult> Enqueue(RigJob job, CancellationToken ct, int timeoutMs)
        {
            job.TimeoutMs = timeoutMs;
            ct.Register(() => job.Tcs.TrySetCanceled());
            _jobs.Add(job);
            return job.Tcs.Task;
        }

        // ── Hardware thread ──────────────────────────────────────────────

        /// <summary>
        /// One pass of the hardware thread, after the owner has serviced its
        /// connection. <paramref name="connected"/> is the owner's word on
        /// whether the base can be reached this tick.
        /// </summary>
        public void Tick(bool connected)
        {
            if (_ended.IsSet) return;
            var wb = _wheelbase ?? throw new InvalidOperationException("The rig has no connection yet.");
            try
            {
                if (_endRequested) Finish();
                else Work(wb, connected);
            }
            catch (Exception ex)
            {
                _log("Rig tick failed: " + ex.Message);
                FailCurrent(ex.Message);
            }
        }

        private void Work(FanatecWheelbase wb, bool connected)
        {
            if (connected)
            {
                wb.DrainItmReports(r => _itm!.OnReport(r));
                _itm!.Tick();
            }

            if (_current == null && _jobs.TryTake(out var next))
            {
                _current = next;
                _current.StartedMs = _clock.ElapsedMilliseconds;
            }
            if (_current == null) return;

            if (_current.Tcs.Task.IsCompleted)
            {
                // Cancelled from the runner (abort, redo): undo what it started.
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
            _current?.Tcs.TrySetResult(StepResult.Failure(error));
            _current = null;
        }

        /// <summary>
        /// Ends the session's use of the connection, from the thread closing
        /// the session (not the hardware thread). The next <see cref="Tick"/>
        /// leaves the base as the lab should: it blanks what the lab lit,
        /// hands the 7-segment back to the firmware, and turns ITM back on if
        /// the lab left it gated off. This waits for that tick, so the owner
        /// can close or take back the connection straight after. Steps still
        /// queued are cancelled. Returns false when the hardware thread did not
        /// get to it in time.
        /// </summary>
        public bool End(int timeoutMs = 3000)
        {
            _endRequested = true;
            // Never attached: nothing was sent, and nothing is ticking.
            bool done = !_attached || _ended.Wait(timeoutMs);
            while (_jobs.TryTake(out var job)) job.Tcs.TrySetCanceled();
            return done;
        }

        /// <summary>
        /// Best effort on the way out (session end, abort, close): blank what
        /// the lab lit, hand the 7-segment back to the firmware, and make sure
        /// ITM is not left gated off. Then let go of the connection.
        /// </summary>
        private void Finish()
        {
            try
            {
                bool connected = _wheelbase?.IsConnected ?? false;
                try
                {
                    if (connected) DoBlank("all");
                }
                catch (Exception ex)
                {
                    _log("Blanking on exit failed: " + ex.Message);
                }
                ReleaseItm(connected);
                if (_wheelbase != null) _wheelbase.WheelChanged -= OnWheelChanged;
            }
            finally
            {
                _ended.Set();
            }
        }

        /// <summary>
        /// Stops the ITM lifecycle so no recovery rung keeps running, and when
        /// the lab left the gate off (an interrupted gate cycle), turns it back
        /// on. An owner about to close the connection calls this first, while
        /// the gate-on can still be sent.
        /// </summary>
        public void ReleaseItm(bool connected)
        {
            _itm?.Stop();
            if (!connected || _gate == null || !_gate.GatedOff) return;
            _log("ITM was left gated off by an interrupted gate cycle; sending gate-on (FF 05 02 01).");
            try
            {
                if (!new ItmEncoder(_gate).SetItmMode(true))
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
            if (!(_wheelbase?.IsConnected ?? false)) return StepResult.Failure("The base is not connected.");
            bool ok = _outputs!.Set(step);
            return ok ? StepResult.Success() : StepResult.Failure("The transport did not deliver every report (see the trace).");
        }

        private StepResult DoBlank(string output)
        {
            if (!(_wheelbase?.IsConnected ?? false)) return StepResult.Failure("The base is not connected.");
            bool ok = true;
            if (output == "all")
            {
                foreach (var o in new System.Collections.Generic.List<string>(_outputs!.Touched))
                    ok &= _outputs.Blank(o);
                if (_itm!.Active) ok &= _itm.Reset();
            }
            else if (output == "itm")
                ok = _itm!.Reset();
            else
                ok = _outputs!.Blank(output);
            if (output == "all") ok &= _outputs!.ReleaseDisplay();
            return ok ? StepResult.Success() : StepResult.Failure("The transport did not deliver every report (see the trace).");
        }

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
                StepResult.Failure(connected ? "Timed out." : "Timed out waiting for the base to connect.");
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
                if (!connected) return StepResult.Failure("The base is not connected.");
                long now = rig._clock.ElapsedMilliseconds;
                if (_startMs < 0) _startMs = now;
                long elapsed = now - _startMs;
                if (!rig._outputs!.ButtonAnimationFrame(elapsed)) _failed++;
                _frames++;
                if (elapsed < _ms) return null;
                string summary = _frames + " frames in " + elapsed + " ms, " + _failed + " not fully delivered";
                return _failed == 0 ? StepResult.Success(summary) : StepResult.Failure(summary);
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
                if (itm.Pending) return null;
                return itm.NotOnPage.Count == 0
                    ? StepResult.Success(itm.Describe())
                    : StepResult.Success(itm.Describe() + "; not on this page: " + string.Join(", ", itm.NotOnPage),
                        ("notOnPage", string.Join(",", itm.NotOnPage)));
            }

            public override StepResult TimedOut(LabRig rig, bool connected) =>
                StepResult.Failure("ITM did not confirm the page: " + rig._itm!.Describe());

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
                    wb.Transport.SendCol03(trigger);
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
                        "found " + id.Attachment, fields);
                return StepResult.Success("found " + id.Attachment, fields);
            }

            private static bool Matches(string? expected, string actual) =>
                expected == null || string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
        }
    }
}
