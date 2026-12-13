using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using FanaBridge.HardwareLab.Host;
using FanaBridge.HardwareLab.Rig;
using FanaBridge.HardwareLab.Traces;
using FanaBridge.Lab.Scenarios;
using FanaBridge.Lab.UI;
using Newtonsoft.Json;

namespace FanaBridge.HardwareLab
{
    internal static class Program
    {
        private const string Usage = @"FanaBridge hardware lab

  FanaBridge.HardwareLab.exe [run] [scenario.json] [--label <name>] [--out <dir>] [--simhub <SimHubWPF.exe>]
      Opens the guided runner. --label names the build under test (main, pr-147).
  FanaBridge.HardwareLab.exe diff <sessionA> <sessionB> [--tolerance-ms 50] [--strict-input] [--verbose] [--json <file>]
      Compares two sessions of one scenario. Exit 0 = same, 1 = different, 2 = error,
      3 = invalid (dropped events, a file cut short, no HID traffic, different scenarios).
  FanaBridge.HardwareLab.exe summary <session>
      Prints what a session measured: answers, identity readings, ITM pushes, failed sends.
  FanaBridge.HardwareLab.exe validate [scenario.json ...]
      Checks scenario files (all bundled ones by default).

A session is a folder from the runner, or a single .jsonl trace file.";

        [STAThread]
        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = new System.Text.UTF8Encoding(false); } catch (IOException) { }
            try
            {
                var verbs = new[] { "run", "diff", "summary", "validate", "help", "-h", "--help" };
                bool named = args.Length > 0 && verbs.Contains(args[0].ToLowerInvariant());
                string verb = named ? args[0].ToLowerInvariant() : "run";
                var rest = named ? args.Skip(1).ToArray() : args;
                switch (verb)
                {
                    case "run": return RunUi(rest);
                    case "diff": return Diff(rest);
                    case "summary": return Summary(rest);
                    case "validate": return Validate(rest);
                    case "help":
                    case "-h":
                    case "--help":
                        Console.WriteLine(Usage);
                        return 0;
                    default:
                        Console.Error.WriteLine("Unknown command '" + verb + "'.");
                        Console.Error.WriteLine(Usage);
                        return 2;
                }
            }
            catch (UsageException ex)
            {
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine();
                Console.Error.WriteLine(Usage);
                return 2;
            }
        }

        public static string ScenarioDirectory => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Scenarios");

        private static int RunUi(string[] args)
        {
            var options = new LabOptions();
            var positional = Parse(args, new Dictionary<string, Action<string>>
            {
                ["--label"] = v => options.Label = v,
                ["--out"] = v => options.Output = v,
                ["--simhub"] = v => options.SimHubExe = v,
            }, new Dictionary<string, Action>());
            if (positional.Count > 1) throw new UsageException("run takes at most one scenario file.");
            if (positional.Count == 1) options.ScenarioPath = Path.GetFullPath(positional[0]);

            HideOwnConsole();
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };

            // A base the lab disabled must not stay disabled whatever ends the
            // process. The recovery file outlives a crash; these re-enable it.
            AppDomain.CurrentDomain.UnhandledException += (s, e) => RestoreQuietly();
            AppDomain.CurrentDomain.ProcessExit += (s, e) => RestoreQuietly();
            app.DispatcherUnhandledException += (s, e) =>
            {
                string? problem = RestoreQuietly();
                MessageBox.Show("The lab hit an error and will close: " + e.Exception.Message +
                                (problem != null ? Environment.NewLine + Environment.NewLine + problem : ""),
                    "FanaBridge lab", MessageBoxButton.OK, MessageBoxImage.Error);
            };
            OfferRecovery();
            return app.Run(new RunnerWindow(new ExeHost(options), options.Label));
        }

        private static string? RestoreQuietly()
        {
            try { return DeviceRecovery.RestorePending(); }
            catch (Exception ex) { return ex.Message; }
        }

        // An earlier run that crashed or was killed can leave the base disabled.
        private static void OfferRecovery()
        {
            string? pending = DeviceRecovery.Pending();
            if (pending == null) return;
            var answer = MessageBox.Show(
                "An earlier lab run disabled the Fanatec base's USB device and did not re-enable it:" + Environment.NewLine +
                Environment.NewLine + pending + Environment.NewLine + Environment.NewLine + "Re-enable it now?",
                "FanaBridge lab", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes);
            if (answer != MessageBoxResult.Yes)
            {
                MessageBox.Show("It stays disabled. To re-enable it yourself, run this in an administrator terminal:" +
                                Environment.NewLine + DeviceRecovery.Command(pending), "FanaBridge lab", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string? problem = RestoreQuietly();
            MessageBox.Show(problem ?? "The base's USB device is enabled again.", "FanaBridge lab", MessageBoxButton.OK,
                problem != null ? MessageBoxImage.Error : MessageBoxImage.Information);
        }

        private static int Diff(string[] args)
        {
            var options = new DiffOptions();
            bool verbose = false;
            string? json = null;
            var positional = Parse(args, new Dictionary<string, Action<string>>
            {
                ["--tolerance-ms"] = v => options.ToleranceMs = double.Parse(v, CultureInfo.InvariantCulture),
                ["--json"] = v => json = v,
            }, new Dictionary<string, Action>
            {
                ["--strict-input"] = () => options.StrictInput = true,
                ["--verbose"] = () => verbose = true,
            });
            if (positional.Count != 2) throw new UsageException("diff needs two sessions.");

            TraceDiff diff;
            try
            {
                diff = TraceDiff.Compare(TraceSet.Load(positional[0]), TraceSet.Load(positional[1]), options);
            }
            catch (IOException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
            Console.Write(diff.ToText(verbose));
            if (json != null)
                File.WriteAllText(json, diff.ToJson().ToString(Formatting.Indented));
            return diff.Invalid ? 3 : diff.Identical ? 0 : 1;
        }

        private static int Summary(string[] args)
        {
            var positional = Parse(args, new Dictionary<string, Action<string>>(), new Dictionary<string, Action>());
            if (positional.Count != 1) throw new UsageException("summary needs one session.");
            try
            {
                Console.Write(SessionSummary.ToText(TraceSet.Load(positional[0])));
                return 0;
            }
            catch (IOException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
        }

        private static int Validate(string[] args)
        {
            var files = args.Length > 0 ? args.ToList() : Directory.GetFiles(ScenarioDirectory, "*.json").OrderBy(f => f).ToList();
            int bad = 0;
            foreach (var f in files)
            {
                try
                {
                    var s = Scenario.Load(f);
                    Console.WriteLine("ok    " + Path.GetFileName(f) + ": " + s.Steps.Count + " steps, " +
                                      s.Steps.Count(x => x.IsHuman) + " for the person, ~" + s.EstimatedMinutes + " min" +
                                      (s.Wheelbases != null ? ", for " + s.DescribeWheelbases() : ""));
                }
                catch (ScenarioException ex)
                {
                    bad++;
                    Console.WriteLine("FAIL  " + Path.GetFileName(f));
                    foreach (var e in ex.Errors) Console.WriteLine("      " + e);
                }
            }
            return bad == 0 ? 0 : 1;
        }

        private static List<string> Parse(string[] args, Dictionary<string, Action<string>> withValue, Dictionary<string, Action> flags)
        {
            var positional = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (withValue.TryGetValue(a, out var set))
                {
                    if (i + 1 >= args.Length) throw new UsageException(a + " needs a value.");
                    set(args[++i]);
                }
                else if (flags.TryGetValue(a, out var flag))
                    flag();
                else if (a.StartsWith("--", StringComparison.Ordinal))
                    throw new UsageException("Unknown option " + a + ".");
                else
                    positional.Add(a);
            }
            return positional;
        }

        // The exe is a console app so diff and summary can print. When the
        // runner was started from Explorer it got a console of its own; hide it.
        private static void HideOwnConsole()
        {
            var list = new uint[2];
            if (GetConsoleProcessList(list, 2) == 1)
                ShowWindow(GetConsoleWindow(), 0);
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("kernel32.dll")]
        private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private sealed class UsageException : Exception
        {
            public UsageException(string message) : base(message) { }
        }
    }
}
