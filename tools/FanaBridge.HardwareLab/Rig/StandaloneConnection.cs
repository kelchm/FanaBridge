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
        private FanatecWheelbase? _wheelbase;
        private ConnectionMonitor? _monitor;
        private Thread? _thread;
        private volatile bool _stopping;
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
            LabRig.ReleaseItm(!_labDisconnected && (_wheelbase?.IsConnected ?? false));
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
                Wire(new FanatecWheelbase());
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

            _wheelbase?.Dispose();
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
        /// Stops the rig thread and closes the connection. The session ends
        /// the <see cref="LabRig"/> first (<see cref="LabRig.End"/>), which
        /// blanks what the lab lit while the connection is still open.
        /// </summary>
        public void Dispose()
        {
            _stopping = true;
            _thread?.Join(3000);
        }
    }
}
