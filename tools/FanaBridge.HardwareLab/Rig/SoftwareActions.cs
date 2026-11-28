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

        /// <summary>Re-enables a base this session disabled. Called on abort and exit.</summary>
        public void RestoreDevices()
        {
            if (_disabledDevice == null) return;
            _log("Re-enabling " + _disabledDevice + " before leaving.");
            Pnp("/enable-device", "enabled");
        }

        // ── USB device ───────────────────────────────────────────────────

        private StepResult Pnp(string verb, string pastTense)
        {
            string why = "";
            string? id = _disabledDevice != null && verb == "/enable-device" ? _disabledDevice : FindBaseInstanceId(out why);
            if (id == null)
                return StepResult.Failure("No Fanatec wheelbase USB device was found (" + why + "). Is the base on and plugged in?");

            var (code, output, error) = RunPnputil(verb + " \"" + id + "\"");
            if (error != null) return StepResult.Failure(error);
            HidTrace.Session?.Mark("lab.pnputil", ("verb", verb), ("device", id), ("exit", code));

            // 3010: done, but Windows wants a reboot to finish.
            if (code != 0)
                return StepResult.Failure("pnputil " + verb + " exited with " + code +
                    (code == 3010 ? " (Windows wants a reboot to finish this)" : "") +
                    (string.IsNullOrWhiteSpace(output) ? "" : ": " + output!.Trim()), null, ("device", id));

            if (verb == "/disable-device") _disabledDevice = id;
            if (verb == "/enable-device") _disabledDevice = null;
            return StepResult.Success(pastTense + " " + id, ("device", id));
        }

        /// <summary>
        /// The base's USB device instance id (the composite parent, e.g.
        /// <c>USB\VID_0EB7&amp;PID_0020\…</c>), whose restart re-enumerates every
        /// HID collection under it.
        /// </summary>
        internal string? FindBaseInstanceId(out string why)
        {
            why = "";
            int pid = _connectedPid();
            if (pid == 0) pid = FindBasePid();
            if (pid == 0)
            {
                why = "no Fanatec device with a 64-byte control collection";
                return null;
            }

            string prefix = "USB\\VID_0EB7&PID_" + pid.ToString("X4");
            var ids = new List<string>();
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE 'USB\\\\VID_0EB7%'"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementBaseObject o in results)
                    {
                        string? id = o["DeviceID"] as string;
                        if (id != null) ids.Add(id);
                    }
                }
            }
            catch (Exception ex)
            {
                why = "device query failed: " + ex.Message;
                return null;
            }
            string? found = PickInstanceId(ids, prefix);
            if (found == null) why = "no USB device " + prefix;
            return found;
        }

        /// <summary>The composite parent with this prefix, not one of its MI_ interfaces.</summary>
        internal static string? PickInstanceId(IEnumerable<string> ids, string prefix) =>
            ids.Where(i => i.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase))
               .OrderBy(i => i.Length)
               .FirstOrDefault();

        // The base is the Fanatec device with a 64-byte output report (col03),
        // the same rule the wheelbase uses. Enumerating does not open anything,
        // so this is safe while SimHub holds the device.
        private static int FindBasePid()
        {
            try
            {
                foreach (var d in DeviceList.Local.GetHidDevices().Where(d => d.VendorID == FanatecVid))
                {
                    int len;
                    try { len = d.GetMaxOutputReportLength(); } catch { continue; }
                    if (len == 64 || len == 65) return d.ProductID;
                }
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// Runs pnputil. Elevated, it runs directly and its output is captured.
        /// Not elevated, Windows asks for permission, and only the exit code
        /// comes back.
        /// </summary>
        private (int Code, string? Output, string? Error) RunPnputil(string args)
        {
            string exe = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
            _log("pnputil " + args + (IsElevated ? "" : " (asking Windows for permission)"));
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

            try
            {
                using (var p = Process.Start(psi)!)
                {
                    string? output = IsElevated ? p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd() : null;
                    if (!p.WaitForExit(60000))
                        return (-1, output, "pnputil did not finish within a minute.");
                    return (p.ExitCode, output, null);
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (-1, null, "Restarting a USB device needs administrator rights, and the Windows prompt was declined. " +
                                  "Approve the prompt, or start the lab as administrator, then press Retry.");
            }
            catch (Exception ex)
            {
                return (-1, null, "pnputil could not run: " + ex.Message);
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
