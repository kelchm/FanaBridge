using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.HardwareLab.Engine;
using FanaBridge.HardwareLab.Scenarios;
using FanaBridge.HardwareLab.Traces;

namespace FanaBridge.HardwareLab.Rig
{
    /// <summary>
    /// The lab's own connection to the base, with SimHub closed. One rig
    /// thread does all hardware work, as the plugin's update thread does: it
    /// runs the product's <see cref="ConnectionMonitor"/> (connect, heartbeat,
    /// reconnect, identity), the ITM lifecycle, and one queued job at a time.
    /// Every report goes through FanaBridge.Core's transport, so the HID trace
    /// records it like the plugin's.
    ///
    /// This is the part that has never run against hardware; it is kept to
    /// wiring so that what it does is what Core does.
    /// </summary>
    internal sealed class StandaloneRig : IDisposable
    {
        private const int TickMs = 15;

        private readonly Action<string> _log;
        private readonly BlockingCollection<RigJob> _jobs = new BlockingCollection<RigJob>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private FanatecWheelbase? _wheelbase;
        private ConnectionMonitor? _monitor;
        private OutputCommands? _outputs;
        private LabItm? _itm;
        private ItmGateGuard? _gate;
        private Thread? _thread;
        private volatile bool _stopping;
        private volatile bool _labDisconnected;
        // The base last seen connected, so a reconnect on the way out opens the same one.
        private volatile int _lastProductId;
        private volatile string _status = "Not started";
        private volatile int _productId;
        private RigJob? _current;

        public StandaloneRig(Action<string> log)
        {
            _log = log ?? (_ => { });
        }

        /// <summary>Tests: a rig around a given wheelbase, wired up but with no rig thread.</summary>
        internal StandaloneRig(Action<string> log, FanatecWheelbase wheelbase) : this(log)
        {
            Wire(wheelbase);
        }

        /// <summary>Tests: what the lab's ITM traffic goes through.</summary>
        internal ItmGateGuard? Gate => _gate;

        /// <summary>
        /// Whether a vibration motor was started and its stop never delivered.
        /// Read after <see cref="Dispose"/>, so the person can be told when the
        /// log is no longer on screen.
        /// </summary>
        public bool MotorMayBeRunning
        {
            get
            {
                try { return _outputs != null && _outputs.Touched.Contains("rumble"); }
                catch (InvalidOperationException) { return true; }   // cleanup is still at work on it
            }
        }

        /// <summary>One line for the UI: connection and attachment.</summary>
        public string Status => _status;

        /// <summary>The connected base's USB product id, or 0.</summary>
        public int ProductId => _productId;

        public void Start()
        {
            if (_thread != null) return;
            _thread = new Thread(Loop) { IsBackground = true, Name = "HardwareLab rig" };
            _thread.Start();
        }

        public Task<StepResult> SetAsync(Step step, CancellationToken ct)
        {
            if (step.Output == "itm") return Enqueue(new ItmJob(step), ct, 8000);
            if (step.Output == "buttonAnimation") return Enqueue(new AnimationJob(step.Ms ?? 0), ct, (step.Ms ?? 0) + 5000);
            if (step.Output == "rumble" && step.Ms != null) return Enqueue(new RumblePulseJob(step), ct, step.Ms.Value + 5000);
            return Enqueue(new OnceJob(r => r.DoSet(step)), ct, 8000);
        }

        public Task<StepResult> BlankAsync(string output, CancellationToken ct) =>
            Enqueue(new OnceJob(r => r.DoBlank(output)), ct, 3000);

        public Task<StepResult> ReadIdentityAsync(Step step, CancellationToken ct) =>
            Enqueue(new IdentityJob(step), ct, step.TimeoutMs ?? 15000);

        /// <summary>Closes the lab's HID handles and keeps them closed (a host going away).</summary>
        public Task<StepResult> DisconnectAsync(CancellationToken ct) =>
            Enqueue(new OnceJob(r => r.DisconnectNow()), ct, 3000);

        /// <summary>
        /// The disconnect job's body, on the rig thread. ITM is let go while the
        /// handles are still open, so a gate-off the lab left pending gets its
        /// gate-on: once disconnected, nothing later can send it.
        /// </summary>
        internal StepResult DisconnectNow()
        {
            ReleaseItm(!_labDisconnected && (_wheelbase?.IsConnected ?? false));
            int productId = _wheelbase?.ConnectedProductId ?? 0;
            if (productId != 0) _lastProductId = productId;
            _labDisconnected = true;
            _wheelbase?.Disconnect();
            return StepResult.Success("lab closed its HID handles");
        }

        /// <summary>A wheel change: the lab goes idle on ITM, and turns a gate it left off back on.</summary>
        internal void OnWheelChanged() => ReleaseItm(!_labDisconnected && (_wheelbase?.IsConnected ?? false));

        /// <summary>Reopens the HID handles through the connection monitor.</summary>
        public Task<StepResult> ReconnectAsync(CancellationToken ct) =>
            Enqueue(new ConnectJob(), ct, 15000);

        private Task<StepResult> Enqueue(RigJob job, CancellationToken ct, int timeoutMs)
        {
            job.TimeoutMs = timeoutMs;
            ct.Register(() => job.Tcs.TrySetCanceled());
            _jobs.Add(job);
            return job.Tcs.Task;
        }

        // ── Rig thread ───────────────────────────────────────────────────

        private void Loop()
        {
            try
            {
                Wire(new FanatecWheelbase());
                _monitor!.TryInitialConnect();
            }
            catch (Exception ex)
            {
                _status = "Could not start: " + ex.Message;
                _log("Rig start failed: " + ex);
                return;
            }

            while (!_stopping)
            {
                try
                {
                    TickOnce();
                }
                catch (Exception ex)
                {
                    _log("Rig tick failed: " + ex.Message);
                    _current?.Tcs.TrySetResult(StepResult.Failure(ex.Message));
                    _current = null;
                }
                Thread.Sleep(TickMs);
            }

            Cleanup();
            _wheelbase?.Dispose();
        }

        private void Wire(FanatecWheelbase wheelbase)
        {
            _wheelbase = wheelbase;
            _wheelbase.WheelChanged += OnWheelChanged;
            _outputs = new OutputCommands(_wheelbase.Transport);
            _gate = new ItmGateGuard(_wheelbase.Transport);
            _itm = new LabItm(new ItmEncoder(_gate), () => _clock.ElapsedMilliseconds, _log);
            _monitor = new ConnectionMonitor(_wheelbase, () => _wheelbase.AutoConnect(), _log, _log);
            // Already disconnected: nothing can be sent, so only stop.
            _monitor.Disconnected += () => _itm?.Stop();
        }

        /// <summary>
        /// Best effort on the way out (session end, abort, close): blank what
        /// the lab lit, hand the 7-segment back to the firmware, and make sure
        /// ITM is not left gated off.
        /// </summary>
        internal void Cleanup()
        {
            ReconnectToStopRumble();
            bool connected = !_labDisconnected && (_wheelbase?.IsConnected ?? false);
            try
            {
                if (connected) DoBlank("all");
            }
            catch (Exception ex)
            {
                _log("Blanking on exit failed: " + ex.Message);
            }
            StopRumbleOrSaySo(connected);
            ReleaseItm(connected);
        }

        /// <summary>
        /// A vibration motor runs until it is told to stop, and nothing else
        /// will tell it. If the base is not open with one running (the lab
        /// closed its handles, or the link dropped), the lab opens the same
        /// base again so the blank on the way out can send the stop.
        /// </summary>
        private void ReconnectToStopRumble()
        {
            if (_outputs == null || !_outputs.Touched.Contains("rumble"))
                return;
            if (!_labDisconnected && (_wheelbase?.IsConnected ?? false))
                return;

            _log("A vibration motor may still be running; reopening the base to stop it.");
            _labDisconnected = false;
            try
            {
                // The base it was started on, not whichever is found first.
                bool open = _lastProductId != 0
                    ? (_wheelbase?.Connect(_lastProductId) ?? false)
                    : (_wheelbase?.AutoConnect() ?? false);
                if (!open)
                    _log("Could not reopen the base.");
            }
            catch (Exception ex)
            {
                _log("Reopening the base failed: " + ex.Message);
            }
        }

        /// <summary>
        /// The blank on the way out is best effort for everything else. For a
        /// motor it is tried again, and when it still has not been delivered
        /// the log says so in words nobody can miss.
        /// </summary>
        private void StopRumbleOrSaySo(bool connected)
        {
            if (_outputs == null || !_outputs.Touched.Contains("rumble"))
                return;

            for (int attempt = 0; connected && attempt < 3; attempt++)
            {
                try
                {
                    if (_outputs.Blank("rumble")) return;
                }
                catch (Exception ex)
                {
                    _log("Stopping the vibration motors failed: " + ex.Message);
                }
                Thread.Sleep(50);
            }

            _log("A VIBRATION MOTOR MAY STILL BE RUNNING: the stop was not delivered. Switch the base off.");
        }

        /// <summary>
        /// Stops the ITM lifecycle so no recovery rung keeps running, and when
        /// the lab left the gate off (an interrupted gate cycle), turns it back on.
        /// </summary>
        private void ReleaseItm(bool connected)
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

        private void TickOnce()
        {
            var wb = _wheelbase!;
            bool connected = false;
            if (!_labDisconnected)
                connected = _monitor!.Update();

            if (connected)
            {
                wb.DrainItmReports(r => _itm!.OnReport(r));
                _itm!.Tick();
            }
            _productId = connected ? wb.ConnectedProductId : 0;
            if (connected && _productId != 0) _lastProductId = _productId;
            _status = Describe(wb, connected);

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

        private string Describe(FanatecWheelbase wb, bool connected)
        {
            if (_labDisconnected) return "Lab disconnected (handles closed)";
            if (!connected) return "Not connected" + (string.IsNullOrEmpty(wb.LastConnectError) ? "" : ": " + wb.LastConnectError);
            string attach = IdentityReading.TryDecode(wb.LastRawReport, out var id) ? id.Attachment : "identifying…";
            return (wb.ProductName ?? "Fanatec base") + " · " + attach;
        }

        internal StepResult DoSet(Step step)
        {
            if (!(_wheelbase?.IsConnected ?? false)) return StepResult.Failure("The base is not connected.");
            bool ok = _outputs!.Set(step);
            return ok ? StepResult.Success() : StepResult.Failure("The transport did not deliver every report (see the trace).");
        }

        internal StepResult DoBlank(string output)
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
            if (!ok && _outputs!.Touched.Contains("rumble"))
                return StepResult.Failure("The stop for the vibration motors was not delivered. If a motor is still running, switch the base off.");
            return ok ? StepResult.Success() : StepResult.Failure("The transport did not deliver every report (see the trace).");
        }

        public void Dispose()
        {
            _stopping = true;
            _thread?.Join(3000);
            while (_jobs.TryTake(out var job)) job.Tcs.TrySetCanceled();
        }

        // ── Jobs: multi-tick operations run on the rig thread ────────────

        internal abstract class RigJob
        {
            public readonly TaskCompletionSource<StepResult> Tcs =
                new TaskCompletionSource<StepResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            public int TimeoutMs;
            public long StartedMs;
            public bool Begun;

            /// <summary>Called when the job times out or is cancelled after it started.</summary>
            public virtual void Abandon(StandaloneRig rig, bool connected) { }

            /// <summary>Returns a result when done, or null to be called again next tick.</summary>
            public abstract StepResult? Tick(StandaloneRig rig, bool connected);

            public virtual StepResult TimedOut(StandaloneRig rig, bool connected) =>
                StepResult.Failure(connected ? "Timed out." : "Timed out waiting for the base to connect.");
        }

        private sealed class OnceJob : RigJob
        {
            private readonly Func<StandaloneRig, StepResult> _run;
            public OnceJob(Func<StandaloneRig, StepResult> run) { _run = run; }
            public override StepResult? Tick(StandaloneRig rig, bool connected) => _run(rig);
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

            public override StepResult? Tick(StandaloneRig rig, bool connected)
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

        /// <summary>
        /// Motors on, held, and off again as one step, so nothing a person does
        /// (a pause, a slow answer) can fall between the start and the stop.
        /// </summary>
        internal sealed class RumblePulseJob : RigJob
        {
            private readonly Step _step;
            private long _startMs = -1;

            public RumblePulseJob(Step step) { _step = step; }

            public override StepResult? Tick(StandaloneRig rig, bool connected)
            {
                long now = rig._clock.ElapsedMilliseconds;
                if (_startMs < 0)
                {
                    var started = rig.DoSet(_step);
                    if (!started.Ok) return started;
                    _startMs = now;
                    return null;
                }
                if (now - _startMs < _step.Ms) return null;
                return rig.DoBlank("rumble");
            }

            public override void Abandon(StandaloneRig rig, bool connected)
            {
                if (_startMs >= 0) rig.DoBlank("rumble");
            }
        }

        private sealed class ConnectJob : RigJob
        {
            private bool _requested;

            public override StepResult? Tick(StandaloneRig rig, bool connected)
            {
                if (!_requested)
                {
                    _requested = true;
                    rig._labDisconnected = false;
                    rig._monitor!.ForceReconnect();
                    return null;
                }
                return connected ? StepResult.Success("connected: " + rig._status) : null;
            }
        }

        private sealed class ItmJob : RigJob
        {
            private readonly Step _step;
            private bool _begun;
            public ItmJob(Step step) { _step = step; }

            public override StepResult? Tick(StandaloneRig rig, bool connected)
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

            public override StepResult TimedOut(StandaloneRig rig, bool connected) =>
                StepResult.Failure("ITM did not confirm the page: " + rig._itm!.Describe());

            // A lifecycle left running would keep climbing its recovery ladder,
            // gate cycles included, through the steps that follow.
            public override void Abandon(StandaloneRig rig, bool connected) => rig.ReleaseItm(connected);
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

            public override StepResult? Tick(StandaloneRig rig, bool connected)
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
                    ("hex", HexUtil.ToHex(raw)),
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
