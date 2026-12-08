using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FanaBridge.Core.Tracing;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.Lab.Engine
{
    /// <summary>Writes the runner's step events into a trace session.</summary>
    public sealed class TraceSessionLog : ISessionLog
    {
        private readonly TraceSession _session;
        public TraceSessionLog(TraceSession session) { _session = session; }
        public void Mark(string name, params (string Key, object? Value)[] fields) => _session.Mark(name, fields);
    }

    /// <summary>
    /// One run of one scenario: its folder, its runner, and the host's side of
    /// it (the trace, the rig, the software steps). The folder and the copy of
    /// the scenario in it are made here; the host starts the trace, so each
    /// host decides how its trace relates to the session.
    /// </summary>
    internal sealed class LabSession : IDisposable
    {
        private LabSession(string directory, ScenarioRunner runner, ILabHostSession host)
        {
            Directory = directory;
            Runner = runner;
            Host = host;
        }

        public string Directory { get; }
        public ScenarioRunner Runner { get; }
        public ILabHostSession Host { get; }

        public static LabSession Start(Scenario scenario, ILabHost host, string label, Action<string> log)
        {
            var missing = host.Capabilities.Missing(scenario);
            if (missing.Count > 0)
                throw new InvalidOperationException("This scenario cannot run here. " + string.Join(" ", missing));
            string? notNow = host.WhyNotNow(scenario);
            if (notNow != null)
                throw new InvalidOperationException(notNow);

            // A host that asks for no label names the folder by time and
            // scenario alone, and its trace header carries no label.
            bool labelled = host.Wording.LabelPrompt != null;
            string dir = Path.Combine(host.SessionRoot,
                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Sanitize(scenario.Id) +
                (labelled ? "-" + Sanitize(string.IsNullOrWhiteSpace(label) ? "unlabelled" : label) : ""));
            System.IO.Directory.CreateDirectory(dir);

            // A scenario from a file is copied as it is on disk now. One that
            // came from text has no file, so the text it was parsed from is saved.
            string copy = Path.Combine(dir, "scenario.json");
            string? source = null;
            if (scenario.SourcePath != null)
            {
                File.Copy(scenario.SourcePath, copy, overwrite: true);
                source = File.ReadAllText(scenario.SourcePath);
            }
            else if (scenario.SourceText != null)
            {
                File.WriteAllText(copy, scenario.SourceText);
                source = scenario.SourceText;
            }

            var header = new List<KeyValuePair<string, object?>>
            {
                new KeyValuePair<string, object?>("scenario", scenario.Id),
                new KeyValuePair<string, object?>("scenarioTitle", scenario.Title),
                new KeyValuePair<string, object?>("scenarioHash", source == null ? null : Hash(source)),
                new KeyValuePair<string, object?>("mode", scenario.Mode.ToString()),
                new KeyValuePair<string, object?>("label", labelled ? label : null),
            };

            var hosted = host.Open(new LabSessionInfo(scenario, dir, label, header), log);
            var runner = new ScenarioRunner(scenario, new LabExecutor(hosted), hosted.Log);
            return new LabSession(dir, runner, hosted);
        }

        /// <summary>Set by <see cref="Dispose"/> when the host left something for the person to put right.</summary>
        public LabNotice? Problem { get; private set; }

        /// <summary>
        /// Ends the session, however it ended, from the thread that ends it.
        /// The rig is closed to work first, so no step is left waiting and
        /// none can start; then the host closes its side, which is where the
        /// base is left tidy (see <see cref="ILabHostSession"/>).
        /// </summary>
        public void Dispose()
        {
            try { Host.Rig?.CloseToWork(); }
            finally
            {
                Host.Dispose();
                Problem = Host.Problem;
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
