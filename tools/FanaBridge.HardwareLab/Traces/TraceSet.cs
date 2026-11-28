using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FanaBridge.Core.Tracing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FanaBridge.HardwareLab.Traces
{
    /// <summary>One line of a trace file.</summary>
    internal sealed class TraceRecord
    {
        /// <summary>
        /// UTC time in <see cref="DateTime.Ticks"/>. When every file shares one
        /// QPC timeline this is worked out from <see cref="Qpc"/> through one
        /// anchor for the whole set; otherwise it is the line's own "t".
        /// </summary>
        public long Ticks { get; set; }

        /// <summary>The line's QPC reading (format 2): submission for a send, completion for a read.</summary>
        public long? Qpc { get; set; }

        /// <summary>For a send that made a write call, the QPC reading after it returned.</summary>
        public long? QpcEnd { get; set; }

        public string Kind { get; set; } = "";
        public long Seq { get; set; }
        public int? Instance { get; set; }
        public string? Ch { get; set; }
        public string? Via { get; set; }
        public string? Hex { get; set; }
        public string? Result { get; set; }

        /// <summary>The byte count WriteFile reported, when the line has one.</summary>
        public int? Written { get; set; }

        /// <summary>True when the write call wrote less than the report.</summary>
        public bool Short { get; set; }

        /// <summary>What a comparison keys on: the result, with a short write told apart from a full one.</summary>
        public string Outcome => Short && Result == "delivered" ? "short" : Result ?? "";

        public string? Error { get; set; }
        public string? Family { get; set; }
        public string? Name { get; set; }
        public JObject? Fields { get; set; }
        public int File { get; set; }
        public string Source { get; set; } = "";

        public bool IsHid => Kind == "out" || Kind == "in";

        public string? Field(string key) => Fields?[key]?.Type == JTokenType.Null ? null : (string?)Fields?[key];
    }

    /// <summary>
    /// Every trace file of one session, merged into one timeline. A session is
    /// a folder (the lab's step file plus SimHub's plugin trace files) or a
    /// single file (a standalone session holds both).
    /// </summary>
    internal sealed class TraceSet
    {
        /// <summary>A file's anchor pair: one QPC reading and the UTC time read with it.</summary>
        private sealed class FileClock
        {
            public long Qpc;
            public long UtcTicks;
            public long Frequency;

            /// <summary>The UTC time QPC read zero: the boot, give or take the anchor's precision.</summary>
            public double ZeroUtcTicks => UtcTicks - (double)Qpc * TimeSpan.TicksPerSecond / Frequency;

            public long UtcTicksAt(long qpc)
            {
                long delta = qpc - Qpc;
                return UtcTicks + delta / Frequency * TimeSpan.TicksPerSecond + delta % Frequency * TimeSpan.TicksPerSecond / Frequency;
            }
        }

        // Two files whose anchors put QPC zero further apart than this did not
        // come from one boot of one machine.
        private static readonly long SameBootToleranceTicks = TimeSpan.TicksPerSecond;

        private readonly List<FileClock?> _clocks = new List<FileClock?>();

        public string Path { get; private set; } = "";
        public List<TraceRecord> Records { get; } = new List<TraceRecord>();
        public List<JObject> Headers { get; } = new List<JObject>();
        public List<string> Files { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();

        /// <summary>
        /// Reasons the set cannot be trusted for a comparison: events were
        /// dropped, a file has no footer, or a line could not be read. Each is
        /// also in <see cref="Warnings"/>.
        /// </summary>
        public List<string> Problems { get; } = new List<string>();

        /// <summary>Events the trace writers reported dropping, across every file.</summary>
        public long Dropped { get; private set; }

        private void Problem(string text)
        {
            Problems.Add(text);
            Warnings.Add(text);
        }

        /// <summary>The lab's header (scenario, label), if a lab file is in the set.</summary>
        public JObject? LabHeader => Headers.FirstOrDefault(h => ((string?)h["source"] ?? "").StartsWith("lab", StringComparison.Ordinal));

        public string Label => (string?)LabHeader?["label"] ?? System.IO.Path.GetFileName(Path.TrimEnd('\\', '/'));
        public string? ScenarioId => (string?)LabHeader?["scenario"];

        public static TraceSet Load(string path)
        {
            var set = new TraceSet { Path = path };
            IEnumerable<string> files;
            if (Directory.Exists(path))
                files = Directory.GetFiles(path, "*.jsonl").OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
            else if (File.Exists(path))
                files = new[] { path };
            else
                throw new FileNotFoundException("No trace file or session folder at " + path);

            foreach (var file in files)
            {
                string text;
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(fs))
                    text = reader.ReadToEnd();
                set.Add(System.IO.Path.GetFileName(file), text);
            }
            if (set.Files.Count == 0) set.Problem("No .jsonl trace files in " + path + ".");
            set.Sort();
            return set;
        }

        /// <summary>Adds one file's text (tests use this directly).</summary>
        public void Add(string name, string text)
        {
            int fileIndex = Files.Count;
            Files.Add(name);
            _clocks.Add(null);
            string source = "?";
            bool footer = false;
            int lineNo = 0;
            foreach (var raw in text.Split('\n'))
            {
                lineNo++;
                string line = raw.Trim();
                if (line.Length == 0) continue;
                JObject o;
                try
                {
                    using (var r = new JsonTextReader(new StringReader(line)) { DateParseHandling = DateParseHandling.None })
                        o = JObject.Load(r);
                }
                catch (JsonException)
                {
                    Problem(name + ":" + lineNo + " is not JSON (a line cut short?); skipped.");
                    continue;
                }

                string kind = (string?)o["kind"] ?? "";
                switch (kind)
                {
                    case "header":
                        source = (string?)o["source"] ?? "?";
                        o["file"] = name;
                        Headers.Add(o);
                        if ((int?)o["formatVersion"] is int version && version > TraceSession.FormatVersion)
                            Warnings.Add(name + " uses trace format " + version + ", newer than this lab reads (" + TraceSession.FormatVersion + ").");
                        if (o["clock"] is JObject clock && (long?)clock["frequency"] is long frequency && frequency > 0
                            && (long?)clock["qpc"] is long anchorQpc && (string?)clock["utc"] is string anchorUtc)
                            _clocks[fileIndex] = new FileClock { Qpc = anchorQpc, UtcTicks = ParseTime(anchorUtc), Frequency = frequency };
                        continue;
                    case "footer":
                        footer = true;
                        continue;
                    case "dropped":
                        Dropped += (long?)o["count"] ?? 1;
                        Problem(name + ": " + (long?)o["count"] + " events were dropped at " + (string?)o["t"] +
                                     "; this trace is incomplete and its comparison is not reliable.");
                        continue;
                }

                Records.Add(new TraceRecord
                {
                    Ticks = ParseTime((string?)o["t"]),
                    Qpc = (long?)o["qpc"],
                    QpcEnd = (long?)o["qpcEnd"],
                    Kind = kind,
                    Seq = (long?)o["seq"] ?? 0,
                    Instance = (int?)o["instance"],
                    Ch = (string?)o["ch"],
                    Via = (string?)o["via"],
                    Hex = (string?)o["hex"],
                    Result = (string?)o["result"],
                    Written = (int?)o["written"],
                    Short = (bool?)o["short"] ?? false,
                    Error = (string?)o["error"],
                    Family = (string?)o["family"],
                    Name = (string?)o["name"],
                    Fields = o["fields"] as JObject,
                    File = fileIndex,
                    Source = source,
                });
            }
            if (!footer)
                Problem(name + " has no footer: it was cut short or is still being written.");
        }

        /// <summary>True when the set was merged on one QPC timeline rather than by each line's UTC time.</summary>
        public bool MergedByQpc { get; private set; }

        /// <summary>
        /// Puts every record on one timeline. Files from one boot of one machine
        /// share QPC, so they are merged by it, with times worked out through
        /// the first file's anchor; within a file, seq breaks ties. Otherwise
        /// (an older format, or files from different boots) each line's UTC
        /// time is used, and the set says so.
        /// </summary>
        public void Sort()
        {
            var used = Records.Select(r => r.File).Distinct().ToList();
            var clocks = used.Select(i => _clocks[i]).ToList();
            MergedByQpc = clocks.Count > 0 && clocks.All(c => c != null)
                          && clocks.All(c => c!.Frequency == clocks[0]!.Frequency)
                          && clocks.Max(c => c!.ZeroUtcTicks) - clocks.Min(c => c!.ZeroUtcTicks) <= SameBootToleranceTicks
                          && Records.All(r => r.Qpc != null);

            List<TraceRecord> sorted;
            if (MergedByQpc)
            {
                var reference = clocks[0]!;
                foreach (var r in Records) r.Ticks = reference.UtcTicksAt(r.Qpc!.Value);
                sorted = Records.OrderBy(r => r.Qpc!.Value).ThenBy(r => r.File).ThenBy(r => r.Seq).ToList();
            }
            else
            {
                if (used.Count > 1)
                    Warnings.Add("The files do not share one QPC timeline (an older trace format, or a different boot or machine), so they were merged by UTC time, which can misorder events closer together than the clocks agree.");
                sorted = Records.OrderBy(r => r.Ticks).ThenBy(r => r.File).ThenBy(r => r.Seq).ToList();
            }
            Records.Clear();
            Records.AddRange(sorted);
        }

        internal static long ParseTime(string? t)
        {
            if (t == null) return 0;
            return DateTime.Parse(t, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal).Ticks;
        }
    }
}
