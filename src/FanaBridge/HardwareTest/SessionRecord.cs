#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Scenarios;
using Newtonsoft.Json.Linq;

namespace FanaBridge.HardwareTest
{
    /// <summary>
    /// What happened in one hardware test, step by step, as the runner
    /// reported it. Every event is passed on to the session's trace; this
    /// keeps a copy so the answers can also be saved as text a person can
    /// read, whichever file the trace went to.
    /// </summary>
    internal sealed class SessionRecord : ISessionLog
    {
        private readonly ISessionLog _trace;
        private readonly Scenario _scenario;
        private readonly List<string> _lines = new List<string>();
        private readonly DateTime _started = DateTime.Now;
        private readonly HashSet<string> _stepsStarted = new HashSet<string>(StringComparer.Ordinal);
        private string _outcome = "stopped before the end";

        public SessionRecord(ISessionLog trace, Scenario scenario)
        {
            _trace = trace ?? throw new ArgumentNullException(nameof(trace));
            _scenario = scenario ?? throw new ArgumentNullException(nameof(scenario));
        }

        public void Mark(string name, params (string Key, object? Value)[] fields)
        {
            _trace.Mark(name, fields);
            try
            {
                lock (_lines) Note(name, fields ?? Array.Empty<(string, object?)>());
            }
            catch (Exception)
            {
                // The trace has the event; the text copy is a convenience.
            }
        }

        private void Note(string name, (string Key, object? Value)[] fields)
        {
            object? Field(string key) => fields.FirstOrDefault(f => f.Key == key).Value;
            string id = Convert.ToString(Field("id"), CultureInfo.InvariantCulture) ?? "";
            var step = _scenario.Steps.FirstOrDefault(s => s.Id == id);

            switch (name)
            {
                case "step.start":
                    _stepsStarted.Add(id);
                    int attempt = Field("attempt") is int a ? a : 1;
                    _lines.Add("");
                    _lines.Add(id + (attempt > 1 ? "  (attempt " + attempt + ")" : ""));
                    if (step != null && !string.IsNullOrWhiteSpace(step.Label))
                        _lines.Add("  " + OneLine(step.Label));
                    break;

                case "step.end":
                    string outcome = Convert.ToString(Field("outcome"), CultureInfo.InvariantCulture) ?? "";
                    if (Field("answers") is JObject answers)
                    {
                        foreach (var answer in answers.Properties())
                        {
                            string prompt = step?.Questions.FirstOrDefault(q => q.Id == answer.Name)?.Prompt ?? answer.Name;
                            string? note = (string?)answer.Value["note"];
                            _lines.Add("  " + OneLine(prompt) + ": " + (string?)answer.Value["answer"] +
                                       (string.IsNullOrWhiteSpace(note) ? "" : "  (note: " + OneLine(note!) + ")"));
                        }
                    }
                    else if (outcome == "failed")
                        _lines.Add("  failed: " + OneLine(Convert.ToString(Field("error"), CultureInfo.InvariantCulture) ?? ""));
                    else
                    {
                        string? detail = Convert.ToString(Field("detail"), CultureInfo.InvariantCulture);
                        _lines.Add("  " + outcome + (string.IsNullOrWhiteSpace(detail) ? "" : ": " + OneLine(detail!)));
                    }
                    break;

                case "step.skip":
                    // A step left out because of an earlier answer is not part of the story.
                    if (Field("reason") == null)
                        _lines.Add("  skipped after failing");
                    break;

                case "step.redo":
                    _lines.Add("");
                    _lines.Add("(went back to " + Convert.ToString(Field("to"), CultureInfo.InvariantCulture) + ")");
                    break;

                case "session.finish":
                    _outcome = "finished";
                    break;

                case "session.abort":
                    _outcome = "stopped at " + (id.Length > 0 ? id : "the start");
                    break;
            }
        }

        private static string OneLine(string text) => text.Replace("\r", " ").Replace("\n", " ").Trim();

        /// <summary>
        /// The record as text: what was run, on what, and each step with its
        /// outcome or answers. <paramref name="about"/> lines go under the
        /// title, each a name and a value.
        /// </summary>
        public string ToText(IEnumerable<KeyValuePair<string, string>> about)
        {
            var text = new StringBuilder();
            text.AppendLine("FanaBridge hardware test");
            text.AppendLine();
            Row(text, "Test", _scenario.Title + " (" + _scenario.Id + ")");
            Row(text, "Started", _started.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            foreach (var row in about) Row(text, row.Key, row.Value);
            lock (_lines)
            {
                // The tester's own steps first, as the window counted them;
                // the automatic ones between them after.
                int humanStarted = _scenario.Steps.Count(s => s.IsHuman && _stepsStarted.Contains(s.Id));
                Row(text, "Result", _outcome + ", " + humanStarted + " of " + _scenario.Steps.Count(s => s.IsHuman) + " tester steps and " +
                                    _stepsStarted.Count + " of " + _scenario.Steps.Count + " steps in all started");
                foreach (string line in _lines) text.AppendLine(line);
            }
            return text.ToString();
        }

        private static void Row(StringBuilder text, string name, string value) =>
            text.AppendLine((name + ":").PadRight(12) + value);
    }
}
