using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using FanaBridge.Lab.Rig;
using Newtonsoft.Json.Linq;

namespace FanaBridge.HardwareLab.Traces
{
    /// <summary>
    /// What one session measured, step by step: the answers given, the identity
    /// readings the base pushed (with how long it reported no wheel during a
    /// swap), ITM pushes that arrived after the attachment changed, every write
    /// attempt that failed, was refused or was short, and steps in which more
    /// than one transport sent or read reports. This is the readout for a hardware-facts
    /// session; the diff is the readout for a parity session.
    /// </summary>
    internal static class SessionSummary
    {
        internal sealed class IdentityChange
        {
            public double Ms { get; set; }
            public string From { get; set; } = "";
            public string To { get; set; } = "";
        }

        internal sealed class StepFacts
        {
            public StepSegment Segment { get; set; } = null!;
            public List<(double Ms, string Attachment)> Readings { get; } = new List<(double, string)>();
            public List<IdentityChange> Changes { get; } = new List<IdentityChange>();

            /// <summary>Each span the base reported nothing attached, as (start, length) in ms; length is null when it never ended in the step.</summary>
            public List<(double StartMs, double? LengthMs)> NoWheel { get; } = new List<(double, double?)>();

            /// <summary>ITM pushes after the last change of attachment in the step, by offset from that change.</summary>
            public List<double> ItmAfterChange { get; } = new List<double>();
            public int ItmPushes { get; set; }
            public List<string> NotDelivered { get; } = new List<string>();
            public int Sent { get; set; }

            /// <summary>The transport instances that sent or read reports in the step.</summary>
            public SortedSet<int> Transports { get; } = new SortedSet<int>();
        }

        public static List<StepFacts> Analyse(TraceSet set)
        {
            var result = new List<StepFacts>();
            string? attachment = null;
            foreach (var seg in StepSegments.Split(set))
            {
                var facts = new StepFacts { Segment = seg };
                double? changeAt = null;
                double? noWheelSince = null;
                foreach (var r in seg.Events)
                {
                    double ms = seg.OffsetMs(r);
                    if (r.IsHid && r.Instance is int instance) facts.Transports.Add(instance);
                    if (r.Kind == "out")
                    {
                        facts.Sent++;
                        if (r.Outcome != "delivered")
                            facts.NotDelivered.Add(ReportClassifier.Channel(r) + " " + r.Outcome
                                                   + (r.Via != null ? " via " + r.Via : "")
                                                   + (r.Short ? " (" + r.Written + " of " + HexUtil.FromHex(r.Hex).Length + " bytes)" : "")
                                                   + (r.Error != null ? " (" + r.Error + ")" : "") + " @+" + ReportRun.Ms(ms));
                        continue;
                    }
                    if (r.Family == "itm")
                    {
                        facts.ItmPushes++;
                        if (changeAt != null) facts.ItmAfterChange.Add(ms - changeAt.Value);
                        continue;
                    }
                    if (r.Family != "identity" || !IdentityReading.TryDecode(HexUtil.FromHex(r.Hex), out var id)) continue;

                    facts.Readings.Add((ms, id.Attachment));
                    if (attachment != null && id.Attachment != attachment)
                    {
                        facts.Changes.Add(new IdentityChange { Ms = ms, From = attachment, To = id.Attachment });
                        changeAt = ms;
                    }
                    if (!id.WheelPresent && noWheelSince == null) noWheelSince = ms;
                    if (id.WheelPresent && noWheelSince != null)
                    {
                        facts.NoWheel.Add((noWheelSince.Value, ms - noWheelSince.Value));
                        noWheelSince = null;
                    }
                    attachment = id.Attachment;
                }
                if (noWheelSince != null) facts.NoWheel.Add((noWheelSince.Value, null));
                result.Add(facts);
            }
            return result;
        }

        public static string ToText(TraceSet set)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Session " + set.Label + (set.ScenarioId != null ? " · " + set.ScenarioId : "") + "  (" + set.Path + ")");
            foreach (var h in set.Headers)
                sb.AppendLine("  " + (string?)h["source"] + ": FanaBridge " + (string?)h["fanabridge"] + " " + ((string?)h["commit"] ?? "") +
                              ", " + (string?)h["host"] + " " + (string?)h["hostVersion"] + ", started " + (string?)h["t"]);
            foreach (var w in set.Warnings) sb.AppendLine("  Warning: " + w);
            sb.AppendLine();

            foreach (var f in Analyse(set))
            {
                var s = f.Segment;
                string idx = s.Index >= 0 ? (s.Index + 1).ToString(CultureInfo.InvariantCulture).PadLeft(2) : "--";
                string outcome = (string?)s.End?["outcome"] ?? "";
                sb.AppendLine("[" + idx + "] " + s.Id + " (" + s.Type + ") " + ReportRun.Ms(s.DurationMs) + (outcome.Length > 0 ? " · " + outcome : "") +
                              (s.Attempts > 1 ? " · " + s.Attempts + " attempts" : ""));
                if (s.End?["answers"] is JObject answers)
                    foreach (var p in answers.Properties())
                        sb.AppendLine("     " + p.Name + ": " + (string?)p.Value["answer"] + ((string?)p.Value["note"] is string note ? " — " + note : ""));
                if ((string?)s.End?["detail"] is string detail) sb.AppendLine("     " + detail);
                if ((string?)s.End?["error"] is string error) sb.AppendLine("     error: " + error);
                foreach (var c in f.Changes)
                    sb.AppendLine("     identity @+" + ReportRun.Ms(c.Ms) + ": " + c.From + " → " + c.To);
                foreach (var nw in f.NoWheel)
                    sb.AppendLine("     no wheel reported from @+" + ReportRun.Ms(nw.StartMs) + (nw.LengthMs is double len ? " for " + ReportRun.Ms(len) : " to the end of the step"));
                if (f.Changes.Count > 0 && f.NoWheel.Count == 0)
                    sb.AppendLine("     no reading without a wheel between the attachments");
                if (f.ItmAfterChange.Count > 0)
                    sb.AppendLine("     ITM pushes after the attachment changed: " + string.Join(", ", f.ItmAfterChange.Select(ms => "+" + ReportRun.Ms(ms))));
                else if (f.ItmPushes > 0)
                    sb.AppendLine("     ITM pushes: " + f.ItmPushes);
                if (f.Transports.Count > 1)
                    sb.AppendLine("     reports from transports " + string.Join(", ", f.Transports) + " (more than one transport was live)");
                foreach (var nd in f.NotDelivered.Take(10))
                    sb.AppendLine("     not delivered: " + nd);
                if (f.NotDelivered.Count > 10) sb.AppendLine("     … and " + (f.NotDelivered.Count - 10) + " more not delivered");
            }
            return sb.ToString();
        }
    }
}
