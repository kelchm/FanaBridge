using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Core.Tracing;
using FanaBridge.HardwareLab.Rig;
using FanaBridge.HardwareLab.Traces;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Rig;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.HardwareLab.Host
{
    /// <summary>
    /// The developer EXE as a host of the lab's runner. It is the host that
    /// can do everything: it runs with SimHub closed, so it opens the base
    /// itself, and it can restart the base's USB device and start and stop
    /// SimHub. Scenarios are the JSON files next to the exe, or the one named
    /// on the command line.
    /// </summary>
    internal sealed class ExeHost : ILabHost
    {
        /// <summary>Every software action: the USB and SimHub ones, and closing and reopening the lab's own connection.</summary>
        internal static readonly string[] SoftwareActionNames =
        {
            "usbRestart", "usbDisable", "usbEnable", "stopSimHub", "startSimHub", "restartSimHub", "labDisconnect", "labReconnect",
        };

        private readonly LabOptions _options;

        public ExeHost(LabOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        public LabCapabilities Capabilities { get; } = new LabCapabilities(SoftwareActionNames);

        public string SessionRoot => _options.Output;

        public IReadOnlyList<ScenarioEntry> Scenarios()
        {
            var files = _options.ScenarioPath != null
                ? new[] { _options.ScenarioPath }
                : Directory.Exists(Program.ScenarioDirectory)
                    ? Directory.GetFiles(Program.ScenarioDirectory, "*.json").OrderBy(f => f).ToArray()
                    : new string[0];
            return files.Select(ScenarioEntry.FromFile).ToList();
        }

        public string StartNotice =>
            (SoftwareActions.IsElevated ? "Running as administrator." : "Not elevated: a USB restart will ask Windows for permission.") +
            "  Sessions go to " + _options.Output + ".";

        public string NoScenariosNotice => "No scenarios found in " + Program.ScenarioDirectory + ".";

        public LabNotice? BeforeStart(Scenario scenario)
        {
            if (scenario.Mode == ScenarioMode.Standalone && Process.GetProcessesByName("SimHubWPF").Length > 0)
                return new LabNotice("Close SimHub first",
                    "SimHub is running. Standalone scenarios open the base themselves, and two programs writing to it would spoil the measurement.\n\nClose SimHub, then press Start again.");
            return null;
        }

        /// <summary>
        /// In standalone mode the lab's trace holds the HID traffic and the
        /// step events together; in SimHub mode it holds only step events, and
        /// SimHub writes its own trace into the same folder.
        /// </summary>
        public ILabHostSession Open(LabSessionInfo session, Action<string> log)
        {
            var header = new List<KeyValuePair<string, object?>>(session.Header)
            {
                new KeyValuePair<string, object?>("elevated", SoftwareActions.IsElevated),
            };
            bool standalone = session.Scenario.Mode == ScenarioMode.Standalone;

            // The lab's own session must exist before Core builds a transport,
            // so FANABRIDGE_TRACE in the lab's environment cannot start another.
            var trace = HidTrace.Start(session.Directory, standalone ? "lab" : "lab-steps", header);
            StandaloneConnection? connection = null;
            if (standalone)
            {
                connection = new StandaloneConnection(log);
                connection.Start();
            }
            var software = new SoftwareActions(_options.SimHubExe, session.Directory, () => connection?.ProductId ?? 0, log);
            return new ExeHostSession(connection, software, trace);
        }

        public string Summarize(string sessionDirectory) => SessionSummary.ToText(TraceSet.Load(sessionDirectory));
    }

    /// <summary>
    /// The EXE's side of one session: the trace it started, its own connection
    /// to the base (standalone mode only), and the software actions.
    /// </summary>
    internal sealed class ExeHostSession : ILabHostSession
    {
        private static readonly LabStatus SimHubMode = new LabStatus("SimHub mode: the lab does not open the base", ok: null);

        private readonly StandaloneConnection? _connection;
        private readonly SoftwareActions _software;

        public ExeHostSession(StandaloneConnection? connection, SoftwareActions software, TraceSession trace)
        {
            _connection = connection;
            _software = software ?? throw new ArgumentNullException(nameof(software));
            Log = new TraceSessionLog(trace);
        }

        public ISessionLog Log { get; }
        public LabRig? Rig => _connection?.LabRig;
        public LabStatus Status => _connection?.Status ?? SimHubMode;

        public Task<StepResult> RunActionAsync(string action, CancellationToken ct)
        {
            switch (action)
            {
                case "labDisconnect": return Standalone.DisconnectAsync(ct);
                case "labReconnect": return Standalone.ReconnectAsync(ct);
                default: return _software.RunAsync(action, ct);
            }
        }

        private StandaloneConnection Standalone =>
            _connection ?? throw new InvalidOperationException("This step needs standalone mode.");

        /// <summary>Set by <see cref="Dispose"/> when a disabled base could not be re-enabled.</summary>
        public LabNotice? Problem { get; private set; }

        public void Dispose()
        {
            try { _connection?.Dispose(); }
            finally
            {
                string? problem = _software.RestoreDevices();
                Problem = problem == null ? null : new LabNotice("The base is still disabled", problem);
                HidTrace.Stop(TimeSpan.FromSeconds(5));
            }
        }
    }
}
