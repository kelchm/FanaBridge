using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FanaBridge.HardwareLab.Traces
{
    /// <summary>One line of a trace file.</summary>
    internal sealed class TraceRecord
    {
        public long Ticks { get; set; }
        public string Kind { get; set; } = "";
        public long Seq { get; set; }
        public string? Ch { get; set; }
        public string? Hex { get; set; }
        public string? Result { get; set; }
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
        public string Path { get; private set; } = "";
        public List<TraceRecord> Records { get; } = new List<TraceRecord>();
        public List<JObject> Headers { get; } = new List<JObject>();
        public List<string> Files { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();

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
            if (set.Files.Count == 0) set.Warnings.Add("No .jsonl trace files in " + path + ".");
            set.Sort();
            return set;
        }

        /// <summary>Adds one file's text (tests use this directly).</summary>
        public void Add(string name, string text)
        {
            int fileIndex = Files.Count;
            Files.Add(name);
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
                    Warnings.Add(name + ":" + lineNo + " is not JSON (a line cut short?); skipped.");
                    continue;
                }

                string kind = (string?)o["kind"] ?? "";
                switch (kind)
                {
                    case "header":
                        source = (string?)o["source"] ?? "?";
                        o["file"] = name;
                        Headers.Add(o);
                        continue;
                    case "footer":
                        footer = true;
                        continue;
                    case "dropped":
                        Warnings.Add(name + ": " + (long?)o["count"] + " events were dropped at " + (string?)o["t"] +
                                     "; this trace is incomplete and its comparison is not reliable.");
                        continue;
                }

                Records.Add(new TraceRecord
                {
                    Ticks = ParseTime((string?)o["t"]),
                    Kind = kind,
                    Seq = (long?)o["seq"] ?? 0,
                    Ch = (string?)o["ch"],
                    Hex = (string?)o["hex"],
                    Result = (string?)o["result"],
                    Error = (string?)o["error"],
                    Family = (string?)o["family"],
                    Name = (string?)o["name"],
                    Fields = o["fields"] as JObject,
                    File = fileIndex,
                    Source = source,
                });
            }
            if (!footer)
                Warnings.Add(name + " has no footer: it was cut short or is still being written.");
        }

        public void Sort()
        {
            var sorted = Records.OrderBy(r => r.Ticks).ThenBy(r => r.File).ThenBy(r => r.Seq).ToList();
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
