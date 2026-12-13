using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FanaBridge.Core.Tracing;
using FanaBridge.HardwareLab.Rig;
using FanaBridge.HardwareLab.Scenarios;

namespace FanaBridge.HardwareLab.Engine
{
    /// <summary>Writes the runner's step events into the session's trace.</summary>
    internal sealed class TraceSessionLog : ISessionLog
    {
        private readonly TraceSession _session;
        public TraceSessionLog(TraceSession session) { _session = session; }
        public void Mark(string name, params (string Key, object? Value)[] fields) => _session.Mark(name, fields);
    }

    /// <summary>Settings for a run, from the command line.</summary>
    internal sealed class LabOptions
    {
        public static string DefaultSimHubExe =>
            Path.Combine(Environment.GetEnvironmentVariable("SIMHUB_DIR")
                         ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "SimHub"),
                "SimHubWPF.exe");

        public static string DefaultOutput =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "FanaBridge Lab", "sessions");

        public string? ScenarioPath { get; set; }
        public string Label { get; set; } = "";
        public string Output { get; set; } = DefaultOutput;
        public string SimHubExe { get; set; } = DefaultSimHubExe;
    }

    /// <summary>
    /// One run of one scenario: its folder, its trace, and the rig or the
    /// software actions it needs. In standalone mode the lab's trace holds the
    /// HID traffic and the step events together; in SimHub mode it holds only
    /// step events, and SimHub writes its own trace into the same folder.
    /// </summary>
    internal sealed class LabSession : IDisposable
    {
        private LabSession(string directory, ScenarioRunner runner, StandaloneRig? rig, SoftwareActions software, TraceSession trace)
        {
            Directory = directory;
            Runner = runner;
            Rig = rig;
            Software = software;
            Trace = trace;
        }

        public string Directory { get; }
        public ScenarioRunner Runner { get; }
        public StandaloneRig? Rig { get; }
        public SoftwareActions Software { get; }
        public TraceSession Trace { get; }

        public static LabSession Start(Scenario scenario, LabOptions options, Action<string> log)
        {
            string label = Sanitize(string.IsNullOrWhiteSpace(options.Label) ? "unlabelled" : options.Label);
            string dir = Path.Combine(options.Output,
                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Sanitize(scenario.Id) + "-" + label);
            System.IO.Directory.CreateDirectory(dir);
            if (scenario.SourcePath != null)
                File.Copy(scenario.SourcePath, Path.Combine(dir, "scenario.json"), overwrite: true);

            var header = new List<KeyValuePair<string, object?>>
            {
                new KeyValuePair<string, object?>("scenario", scenario.Id),
                new KeyValuePair<string, object?>("scenarioTitle", scenario.Title),
                new KeyValuePair<string, object?>("scenarioHash", scenario.SourcePath == null ? null : Hash(File.ReadAllText(scenario.SourcePath))),
                new KeyValuePair<string, object?>("mode", scenario.Mode.ToString()),
                new KeyValuePair<string, object?>("label", options.Label),
                new KeyValuePair<string, object?>("elevated", SoftwareActions.IsElevated),
            };
            bool standalone = scenario.Mode == ScenarioMode.Standalone;

            // The lab's own session must exist before Core builds a transport,
            // so FANABRIDGE_TRACE in the lab's environment cannot start another.
            var trace = HidTrace.Start(dir, standalone ? "lab" : "lab-steps", header);
            StandaloneRig? rig = null;
            if (standalone)
            {
                rig = new StandaloneRig(log);
                rig.Start();
            }
            var software = new SoftwareActions(options.SimHubExe, dir, () => rig?.ProductId ?? 0, log);
            var runner = new ScenarioRunner(scenario, new LabExecutor(rig, software), new TraceSessionLog(trace));
            return new LabSession(dir, runner, rig, software, trace);
        }

        /// <summary>Set by <see cref="Dispose"/> when a disabled base could not be re-enabled: what to show the person.</summary>
        public string? RestoreProblem { get; private set; }

        /// <summary>Set by <see cref="Dispose"/> when a vibration motor's stop was never delivered: what to show the person.</summary>
        public string? MotorProblem { get; private set; }

        public void Dispose()
        {
            try
            {
                Rig?.Dispose();
                if (Rig?.MotorMayBeRunning == true)
                    MotorProblem = "A vibration motor was started and the stop for it was not delivered. If it is still running, switch the base off.";
            }
            finally
            {
                RestoreProblem = Software.RestoreDevices();
                HidTrace.Stop(TimeSpan.FromSeconds(5));
            }
        }

        internal static string Sanitize(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s.Trim())
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' ? c : '-');
            return sb.Length == 0 ? "x" : sb.ToString();
        }

        private static string Hash(string text)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))).Take(8).Select(b => b.ToString("x2")));
        }
    }
}
