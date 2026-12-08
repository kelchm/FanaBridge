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
    /// A session that was not started, for a reason whose message is written
    /// for the person at the rig: a host shows it as it is. Anything else
    /// thrown while a session starts is an error, with a message written for
    /// a developer.
    /// </summary>
    public sealed class LabRefusal : InvalidOperationException
    {
        public LabRefusal(string message) : base(message) { }
        public LabRefusal(string message, Exception inner) : base(message, inner) { }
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

        public static LabSession Start(Scenario scenario, ILabHost host, string label, Action<string> log) =>
            Start(scenario, host, label, log, () => DateTime.Now);

        /// <summary>As <see cref="Start(Scenario, ILabHost, string, Action{string})"/>, with the clock that names the folder given (tests).</summary>
        internal static LabSession Start(Scenario scenario, ILabHost host, string label, Action<string> log, Func<DateTime> now)
        {
            var missing = host.Capabilities.Missing(scenario);
            if (missing.Count > 0)
                throw new InvalidOperationException("This scenario cannot run here. " + string.Join(" ", missing));
            string? notNow = host.WhyNotNow(scenario);
            if (notNow != null)
                throw new LabRefusal(notNow);

            // A host that asks for no label names the folder by time and
            // scenario alone, and its trace header carries no label.
            bool labelled = host.Wording.LabelPrompt != null;
            string dir = NewDirectory(host.SessionRoot,
                now().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Sanitize(scenario.Id) +
                (labelled ? "-" + Sanitize(string.IsNullOrWhiteSpace(label) ? "unlabelled" : label) : ""));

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

        /// <summary>
        /// Makes a folder that is this session's alone: the name, or the name
        /// with -2, -3 … when something already has it. Two sessions started
        /// in the same second would otherwise write into one folder, and each
        /// would be sent with the other's files in it. A name whose zip is
        /// already there is passed over too, so the zip of one session is
        /// never replaced by another's.
        ///
        /// The name is claimed in one step, so two programs (or two windows
        /// of one) that look for the same name at the same moment cannot both
        /// get it: making a folder succeeds whether or not it was already
        /// there, so an empty folder is made under a name nobody else has and
        /// renamed to the one wanted, which fails when that name is taken.
        /// </summary>
        internal static string NewDirectory(string root, string name) => NewDirectory(root, name, null);

        /// <summary>As <see cref="NewDirectory(string, string)"/>, with a call made between looking for a free name and claiming it (tests).</summary>
        internal static string NewDirectory(string root, string name, Action<string>? beforeClaim)
        {
            System.IO.Directory.CreateDirectory(root);
            string staging = Path.Combine(root, ".claim-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(staging);
            try
            {
                for (int n = 1; n < 1000; n++)
                {
                    string candidate = Path.Combine(root, n == 1 ? name : name + "-" + n.ToString(CultureInfo.InvariantCulture));
                    if (System.IO.Directory.Exists(candidate) || File.Exists(candidate) || File.Exists(SessionArchive.PathFor(candidate)))
                        continue;
                    beforeClaim?.Invoke(candidate);
                    try
                    {
                        System.IO.Directory.Move(staging, candidate);
                    }
                    catch (IOException) when (System.IO.Directory.Exists(candidate) || File.Exists(candidate))
                    {
                        continue;   // taken since the look: by someone doing the same
                    }
                    return candidate;
                }
            }
            catch
            {
                try { System.IO.Directory.Delete(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            try { System.IO.Directory.Delete(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw new IOException("No free folder name for the session under " + root + ".");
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
