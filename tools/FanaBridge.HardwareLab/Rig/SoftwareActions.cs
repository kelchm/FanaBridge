using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using FanaBridge.Core.Tracing;
using FanaBridge.HardwareLab.Engine;
using HidSharp;

namespace FanaBridge.HardwareLab.Rig
{
    /// <summary>
    /// Events the lab can cause without the person at the rig: restarting the
    /// base's USB device with its power on, disabling and enabling it, and
    /// stopping and starting SimHub with the trace pointed at the session.
    /// </summary>
    internal sealed class SoftwareActions
    {
        private const ushort FanatecVid = 0x0EB7;
        private const string SimHubProcess = "SimHubWPF";
        private static readonly TimeSpan SimHubCloseTimeout = TimeSpan.FromSeconds(45);

        private readonly string _simHubExe;
        private readonly string _traceDirectory;
        private readonly Func<int> _connectedPid;
        private readonly Action<string> _log;
        private string? _disabledDevice;

        public SoftwareActions(string simHubExe, string traceDirectory, Func<int> connectedPid, Action<string> log)
        {
            _simHubExe = simHubExe;
            _traceDirectory = traceDirectory;
            _connectedPid = connectedPid;
            _log = log ?? (_ => { });
            // A base an earlier run disabled is no longer on the HID bus, so the
            // recovery file is the only way to find it again.
            _disabledDevice = DeviceRecovery.Pending();
        }

        public static bool IsElevated
        {
            get
            {
                try
                {
                    using (var id = WindowsIdentity.GetCurrent())
                        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
                catch
                {
                    return false;
                }
            }
        }

        public Task<StepResult> RunAsync(string action, CancellationToken ct) =>
            Task.Run(() => Run(action, ct), ct);

        private StepResult Run(string action, CancellationToken ct)
        {
            switch (action)
            {
                case "usbRestart": return Pnp("/restart-device", "restarted");
                case "usbDisable": return Pnp("/disable-device", "disabled");
                case "usbEnable": return Pnp("/enable-device", "enabled");
                case "stopSimHub": return StopSimHub(ct);
                case "startSimHub": return StartSimHub();
                case "restartSimHub":
                    var stop = StopSimHub(ct);
                    return stop.Ok ? StartSimHub() : stop;
                default:
                    return StepResult.Failure("Unknown action '" + action + "'.");
            }
        }

        /// <summary>
        /// Re-enables a base this run, or an earlier one, disabled. Called on
        /// every way out: the end of a session, an abort, an unhandled
        /// exception and process exit. Returns null when nothing needed doing
        /// or it worked, otherwise what failed and the command to run by hand.
        /// </summary>
        public string? RestoreDevices()
        {
            if (_disabledDevice == null) return null;
            _log("Re-enabling " + _disabledDevice + " before leaving.");
            var result = Pnp("/enable-device", "enabled");
            return result.Ok ? null : DeviceRecovery.FailureText(_disabledDevice ?? "", result.Error);
        }

        // ── USB device ───────────────────────────────────────────────────

        private StepResult Pnp(string verb, string pastTense)
        {
            bool enable = verb == "/enable-device";
            string why = "";
            string? id = enable && _disabledDevice != null ? _disabledDevice : FindBaseInstanceId(requireWorking: !enable, out why);
            if (id == null)
                return StepResult.Failure("No single working Fanatec wheelbase USB device was found (" + why + "). Is the base on and plugged in?");

            // Written before the device goes away, so a crash part-way through
            // still leaves a way back.
            if (verb == "/disable-device") DeviceRecovery.Record(id);

            var run = RunPnputil(verb + " \"" + id + "\"");
            if (!run.Ran)
            {
                // pnputil never started (the prompt was declined): nothing changed.
                if (verb == "/disable-device" && _disabledDevice == null) DeviceRecovery.Clear();
                return StepResult.Failure(run.Error!);
            }
            HidTrace.Session?.Mark("lab.pnputil", ("verb", verb), ("device", id), ("exit", run.Code));

            // Once pnputil has run, a disable may have happened whatever it
            // returned (3010: done, but Windows wants a reboot to finish; a
            // timeout: unknown), so the recovery file stays.
            if (verb == "/disable-device") _disabledDevice = id;
            if (run.Error != null) return StepResult.Failure(run.Error, null, ("device", id));
            if (run.Code != 0)
                return StepResult.Failure("pnputil " + verb + " exited with " + run.Code +
                    (run.Code == 3010 ? " (Windows wants a reboot to finish this)" : "") +
                    (string.IsNullOrWhiteSpace(run.Output) ? "" : ": " + run.Output!.Trim()), null, ("device", id));

            if (enable)
            {
                _disabledDevice = null;
                DeviceRecovery.Clear();
            }
            return StepResult.Success(pastTense + " " + id, ("device", id));
        }

        /// <summary>
        /// The base's USB device instance id (the composite parent, e.g.
        /// <c>USB\VID_0EB7&amp;PID_0020\…</c>), whose restart re-enumerates every
        /// HID collection under it.
        /// </summary>
        internal string? FindBaseInstanceId(bool requireWorking, out string why)
        {
            why = "";
            int pid = _connectedPid();
            if (pid == 0)
            {
                var pids = FindBasePids();
                if (pids.Count > 1)
                {
                    why = "more than one Fanatec base is connected (product ids " + string.Join(", ", pids.Select(p => "0x" + p.ToString("X4"))) +
                          "); connect only the one under test";
                    return null;
                }
                pid = pids.FirstOrDefault();
            }
            if (pid == 0)
            {
                why = "no Fanatec device with a 64-byte control collection";
                return null;
            }

            string prefix = "USB\\VID_0EB7&PID_" + pid.ToString("X4");
            var devices = new List<(string Id, int ErrorCode)>();
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT DeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE DeviceID LIKE 'USB\\\\VID_0EB7%'"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementBaseObject o in results)
                    {
                        if (o["DeviceID"] is string id)
                            devices.Add((id, o["ConfigManagerErrorCode"] is uint code ? (int)code : -1));
                    }
                }
            }
            catch (Exception ex)
            {
                why = "device query failed: " + ex.Message;
                return null;
            }
            return PickInstanceId(devices, prefix, requireWorking, out why);
        }

        /// <summary>
        /// The composite parent with this prefix, not one of its MI_ interfaces.
        /// Refuses when more than one matches, and, when
        /// <paramref name="requireWorking"/>, when the match is not working
        /// (ConfigManagerErrorCode other than 0).
        /// </summary>
        internal static string? PickInstanceId(IEnumerable<(string Id, int ErrorCode)> devices, string prefix, bool requireWorking, out string why)
        {
            why = "";
            var matches = devices.Where(d => d.Id.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
            {
                why = "no USB device " + prefix;
                return null;
            }
            if (matches.Count > 1)
            {
                why = "more than one USB device " + prefix + " (" + string.Join(", ", matches.Select(m => m.Id)) + "); connect only the base under test";
                return null;
            }
            var only = matches[0];
            if (requireWorking && only.ErrorCode != 0)
            {
                why = only.Id + " is not working (ConfigManagerErrorCode " + only.ErrorCode + ")";
                return null;
            }
            return only.Id;
        }

        // The base is the Fanatec device with a 64-byte output report (col03),
        // the same rule the wheelbase uses. Enumerating does not open anything,
        // so this is safe while SimHub holds the device.
        private static List<int> FindBasePids()
        {
            var pids = new List<int>();
            try
            {
                foreach (var d in DeviceList.Local.GetHidDevices().Where(d => d.VendorID == FanatecVid))
                {
                    int len;
                    try { len = d.GetMaxOutputReportLength(); } catch { continue; }
                    if ((len == 64 || len == 65) && !pids.Contains(d.ProductID)) pids.Add(d.ProductID);
                }
            }
            catch { }
            return pids;
        }

        /// <summary>
        /// Runs pnputil. Elevated, it runs directly and its output is captured.
        /// Not elevated, Windows asks for permission, and only the exit code
        /// comes back.
        /// </summary>
        private (bool Ran, int Code, string? Output, string? Error) RunPnputil(string args) => RunPnputil(args, _log);

        /// <summary>
        /// Runs pnputil. <c>Ran</c> is false when it never started (the prompt
        /// was declined, or it could not be found); otherwise it ran, and
        /// <c>Error</c> is set only when it did not finish in time.
        /// </summary>
        internal static (bool Ran, int Code, string? Output, string? Error) RunPnputil(string args, Action<string> log)
        {
            string exe = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
            log("pnputil " + args + (IsElevated ? "" : " (asking Windows for permission)"));
            var psi = new ProcessStartInfo(exe, args) { CreateNoWindow = true };
            if (IsElevated)
            {
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
            }
            else
            {
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                psi.WindowStyle = ProcessWindowStyle.Hidden;
            }

            Process p;
            try
            {
                p = Process.Start(psi)!;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, -1, null, "Changing a USB device needs administrator rights, and the Windows prompt was declined. " +
                                         "Approve the prompt, or start the lab as administrator, then press Retry.");
            }
            catch (Exception ex)
            {
                return (false, -1, null, "pnputil could not run: " + ex.Message);
            }

            using (p)
            {
                // Both streams are read as they arrive, so a full pipe cannot
                // block pnputil and the timeout below always applies.
                var output = new System.Text.StringBuilder();
                if (psi.RedirectStandardOutput)
                {
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                }
                if (!p.WaitForExit(60000))
                    return (true, -1, null, "pnputil did not finish within a minute.");
                if (psi.RedirectStandardOutput) p.WaitForExit();   // drain the stream callbacks
                string? text;
                lock (output) text = psi.RedirectStandardOutput ? output.ToString() : null;
                return (true, p.ExitCode, text, null);
            }
        }

        // ── SimHub ───────────────────────────────────────────────────────

        private StepResult StopSimHub(CancellationToken ct)
        {
            var running = Process.GetProcessesByName(SimHubProcess);
            if (running.Length == 0) return StepResult.Success("SimHub was not running");

            foreach (var p in running)
            {
                try { p.CloseMainWindow(); } catch { }
            }

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < SimHubCloseTimeout)
            {
                ct.ThrowIfCancellationRequested();
                if (running.All(p => { try { return p.HasExited; } catch { return true; } }))
                {
                    HidTrace.Session?.Mark("lab.simhub-stopped", ("ms", (long)sw.Elapsed.TotalMilliseconds));
                    return StepResult.Success("SimHub closed after " + sw.Elapsed.TotalSeconds.ToString("0.0") + " s");
                }
                Thread.Sleep(200);
            }
            return StepResult.Failure("SimHub did not close within " + SimHubCloseTimeout.TotalSeconds +
                                      " s. It may be showing a dialog: close SimHub yourself, then press Retry.");
        }

        private StepResult StartSimHub()
        {
            if (Process.GetProcessesByName(SimHubProcess).Length > 0)
                return StepResult.Failure("SimHub is already running, so its trace may be going elsewhere. Close it and press Retry.");
            if (!File.Exists(_simHubExe))
                return StepResult.Failure("SimHub was not found at " + _simHubExe + ". Start the lab with --simhub <path to SimHubWPF.exe>.");

            var psi = new ProcessStartInfo(_simHubExe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(_simHubExe),
            };
            psi.EnvironmentVariables[HidTrace.EnvironmentVariable] = _traceDirectory;
            try
            {
                using (var p = Process.Start(psi)!)
                {
                    HidTrace.Session?.Mark("lab.simhub-started", ("pid", p.Id), ("trace", _traceDirectory));
                    return StepResult.Success("SimHub started (pid " + p.Id + "), tracing to the session folder",
                        ("pid", p.Id));
                }
            }
            catch (Exception ex)
            {
                return StepResult.Failure("SimHub could not start: " + ex.Message);
            }
        }
    }
}
