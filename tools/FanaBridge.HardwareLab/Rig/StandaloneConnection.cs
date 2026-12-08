using System;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Core.Devices;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Rig;

namespace FanaBridge.HardwareLab.Rig
{
    /// <summary>
    /// The lab's own connection to the base, with SimHub closed. It creates
    /// and owns the wheelbase and the product's <see cref="ConnectionMonitor"/>
    /// (connect, heartbeat, reconnect, identity), and runs the one thread that
    /// does all hardware work, as the plugin's update thread does. Each tick
    /// it services the connection, then hands the tick to the shared
    /// <see cref="LabRig"/>, which turns the scenario's steps into sends.
    ///
    /// This is the part that has never run against hardware; it is kept to
    /// wiring so that what it does is what Core does.
    /// </summary>
    internal sealed class StandaloneConnection : IDisposable
    {
        private const int TickMs = 15;
        private static readonly LabStatus LabDisconnected = new LabStatus("Lab disconnected (handles closed)", ok: false);

        private readonly Action<string> _log;
        private readonly Func<FanatecWheelbase> _open = () => new FanatecWheelbase();
        private FanatecWheelbase? _wheelbase;
        private ConnectionMonitor? _monitor;
        private Thread? _thread;
        private Thread? _keeper;
        private volatile bool _stopping;
        private volatile bool _stopTimedOut;
        private volatile bool _labDisconnected;
        private volatile LabStatus _status = new LabStatus("Not started", ok: false);
        private volatile int _productId;

        public StandaloneConnection(Action<string> log)
        {
            _log = log ?? (_ => { });
            LabRig = new LabRig(_log);
        }

        /// <summary>Tests: around a given wheelbase, wired up but with no rig thread.</summary>
        internal StandaloneConnection(Action<string> log, FanatecWheelbase wheelbase) : this(log)
        {
            Wire(wheelbase);
        }

        /// <summary>Tests: with a rig thread, around the wheelbase <paramref name="open"/> makes on it.</summary>
        internal StandaloneConnection(Action<string> log, Func<FanatecWheelbase> open) : this(log)
        {
            _open = open;
        }

        /// <summary>How long <see cref="Dispose"/> waits for the rig thread to stop.</summary>
        internal int StopTimeoutMs { get; set; } = 3000;

        /// <summary>
        /// True after <see cref="Dispose"/> for as long as the rig thread is
        /// still in the middle of a step. It leaves the base tidy and closes
        /// the connection when that step ends.
        /// </summary>
        public bool StillStopping => _stopTimedOut && (_thread?.IsAlive ?? false);

        /// <summary>The rig that runs the scenario's steps. It sends through the connection this class owns.</summary>
        public LabRig LabRig { get; }

        /// <summary>One line for the UI: connection and attachment.</summary>
        public LabStatus Status => _status;

        /// <summary>The connected base's USB product id, or 0.</summary>
        public int ProductId => _productId;

        public void Start()
        {
            if (_thread != null) return;
            _thread = new Thread(Loop) { IsBackground = true, Name = "HardwareLab rig" };
            _thread.Start();
        }

        /// <summary>Closes the lab's HID handles and keeps them closed (a host going away).</summary>
        public Task<StepResult> DisconnectAsync(CancellationToken ct) =>
            LabRig.RunAsync(_ => DisconnectNow(), ct, 3000);

        /// <summary>
        /// The disconnect job's body, on the rig thread. ITM is let go while the
        /// handles are still open, so a gate-off the lab left pending gets its
        /// gate-on: once disconnected, nothing later can send it.
        /// </summary>
        internal StepResult DisconnectNow()
        {
            LabRig.ReleaseItmBeforeClosing(!_labDisconnected && (_wheelbase?.IsConnected ?? false));
            _labDisconnected = true;
            _wheelbase?.Disconnect();
            return StepResult.Success("lab closed its HID handles");
        }

        /// <summary>Reopens the HID handles through the connection monitor.</summary>
        public Task<StepResult> ReconnectAsync(CancellationToken ct)
        {
            bool requested = false;
            return LabRig.RunAsync(connected =>
            {
                if (!requested)
                {
                    requested = true;
                    // Reconnecting closes handles that are still open, so this
                    // is also a last moment to turn a gated-off ITM back on.
                    LabRig.ReleaseItmBeforeClosing(!_labDisconnected && (_wheelbase?.IsConnected ?? false));
                    _labDisconnected = false;
                    _monitor!.ForceReconnect();
                    return null;
                }
                return connected ? StepResult.Success("connected: " + _status.Text) : null;
            }, ct, 15000);
        }

        // ── Rig thread ───────────────────────────────────────────────────

        private void Loop()
        {
            try
            {
                try
                {
                    Wire(_open());
                    _monitor!.TryInitialConnect();
                }
                catch (Exception ex)
                {
                    _status = new LabStatus("Could not start: " + ex.Message, ok: false);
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
                        LabRig.FailCurrent(ex.Message);
                    }
                    Thread.Sleep(TickMs);
                }
            }
            finally
            {
                // Every way out of this thread ends here: the session ending,
                // a start that failed, or an error nothing above caught. The
                // exit rules run on this thread, straight after the last tick
                // and before the connection closes, however long that tick's
                // step took and with nothing sent in between. They also close
                // the rig to work, so no step is left waiting on a thread that
                // has gone.
                try
                {
                    LabRig.RunExitRules();
                }
                catch (Exception ex)
                {
                    _log("Leaving the base tidy failed: " + ex.Message);
                }
                finally
                {
                    try { _wheelbase?.Dispose(); }
                    catch (Exception ex) { _log("Closing the connection failed: " + ex.Message); }
                }
            }
        }

        private void Wire(FanatecWheelbase wheelbase)
        {
            _wheelbase = wheelbase;
            LabRig.Attach(wheelbase);
            _monitor = new ConnectionMonitor(wheelbase, () => wheelbase.AutoConnect(), _log, _log);
            _monitor.Disconnected += LabRig.ConnectionLost;
        }

        private void TickOnce()
        {
            var wb = _wheelbase!;
            bool connected = false;
            if (!_labDisconnected)
                connected = _monitor!.Update();

            _productId = connected ? wb.ConnectedProductId : 0;
            _status = _labDisconnected ? LabDisconnected : LabRig.Describe(wb, connected);
            LabRig.Tick(connected);
        }

        /// <summary>
        /// Ends the connection, from the thread closing the session. The rig
        /// thread finishes the tick it is in, runs the lab's exit rules
        /// (<see cref="LabRig.RunExitRules"/>: blank what was lit, hand the
        /// 7-segment back, turn a gated-off ITM back on) and then closes the
        /// connection. This waits for that, but not for ever: a step that
        /// takes longer leaves <see cref="StillStopping"/> true until the rig
        /// thread has done the same when the step ends. The program is held
        /// open for that, for up to <see cref="HoldOpenMs"/>, even if its
        /// window is closed.
        /// </summary>
        public void Dispose()
        {
            LabRig.CloseToWork();
            _stopping = true;
            var thread = _thread;
            if (thread == null || thread.Join(StopTimeoutMs)) return;
            _stopTimedOut = true;
            // A background thread dies with the program, and the exit rules
            // with it. So the program is held open until the step has ended
            // and the base is tidy, but not for ever: a write that never
            // returns must not leave the program running with no window.
            var keeper = new Thread(() => thread.Join(HoldOpenMs)) { IsBackground = false, Name = "HardwareLab rig (finishing)" };
            keeper.Start();
            _keeper = keeper;
            _log("The rig thread is still in the middle of a step; it leaves the base tidy when the step ends.");
        }

        /// <summary>
        /// Waits for the rig thread to end, after <see cref="Dispose"/>. True
        /// when it has ended, or never ran.
        /// </summary>
        public bool WaitUntilStopped(int timeoutMs)
        {
            var thread = _thread;
            return thread == null || thread.Join(timeoutMs);
        }

        /// <summary>
        /// How long the program is held open for a rig thread that was still
        /// in a step when <see cref="Dispose"/> stopped waiting for it.
        /// </summary>
        internal int HoldOpenMs { get; set; } = 30000;

        /// <summary>Whether the program is being held open for the rig thread to finish.</summary>
        internal bool HoldsProgramOpen => _keeper != null && _keeper.IsAlive;
    }
}
