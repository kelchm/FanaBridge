using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace FanaBridge.HardwareLab.Traces
{
    /// <summary>Consecutive identical reports on one channel, folded into one entry.</summary>
    internal sealed class ReportRun
    {
        public string Channel { get; set; } = "";
        public string Hex { get; set; } = "";
        public string Result { get; set; } = "";
        public string? Label { get; set; }
        public int Count { get; set; }
        public double FirstMs { get; set; }
        public double LastMs { get; set; }

        public string Key => Hex + "|" + Result;

        public string Describe()
        {
            var sb = new StringBuilder(HexUtil.Trim(Hex));
            if (Label != null) sb.Append(" [").Append(Label).Append(']');
            if (Result != "delivered" && Result != "") sb.Append(" (").Append(Result).Append(')');
            if (Count > 1) sb.Append(" ×").Append(Count);
            sb.Append(" @+").Append(Ms(FirstMs));
            return sb.ToString();
        }

        internal static string Ms(double ms) => ms.ToString("0", CultureInfo.InvariantCulture) + "ms";
    }

    internal enum EditOp
    {
        Same,
        OnlyA,
        OnlyB,
    }

    internal sealed class RunEdit
    {
        public EditOp Op { get; set; }
        public ReportRun? A { get; set; }
        public ReportRun? B { get; set; }

        /// <summary>Set when a matched report's timing moved beyond the tolerance.</summary>
        public bool TimingMoved { get; set; }

        /// <summary>Set when a matched report repeats at a very different rate.</summary>
        public bool RateChanged { get; set; }
    }

    internal sealed class ChannelDiff
    {
        public string Channel { get; set; } = "";
        public bool Received { get; set; }
        public List<RunEdit> Edits { get; } = new List<RunEdit>();

        public bool ContentDiffers => Edits.Any(e => e.Op != EditOp.Same || e.RateChanged);
        public bool TimingDiffers => Edits.Any(e => e.TimingMoved);
    }

    internal enum StepVerdict
    {
        Same,
        Different,
        Timing,
        Order,
        OnlyInA,
        OnlyInB,
    }

    internal sealed class StepDiff
    {
        public string Id { get; set; } = "";
        public int Index { get; set; }
        public string Type { get; set; } = "";
        public string Title { get; set; } = "";
        public bool Human { get; set; }
        public StepVerdict Verdict { get; set; }
        public List<ChannelDiff> Channels { get; } = new List<ChannelDiff>();
        public string? OrderNote { get; set; }
        public int AttemptsA { get; set; }
        public int AttemptsB { get; set; }
    }

    internal sealed class DiffOptions
    {
        /// <summary>How far a matched report may move, relative to its step's start, in automated steps.</summary>
        public double ToleranceMs { get; set; } = 50;

        /// <summary>Count differences in received reports toward the verdict.</summary>
        public bool StrictInput { get; set; }

        /// <summary>A repeat rate this many times the other side's is a difference.</summary>
        public double RateFactor { get; set; } = 3;
    }

    /// <summary>
    /// Compares two sessions of the same scenario, step by step and channel by
    /// channel. Within a step, times are relative to the step's start and runs
    /// of identical reports are folded together, so the human's pace does not
    /// show up as a difference. What counts: a report sent on one side and not
    /// the other (blanks included), a change in order on a channel or across
    /// channels, a repeat rate several times higher, and, in steps nobody has
    /// to touch, a move in time beyond the tolerance. Reports received from the
    /// device are listed but only count with <see cref="DiffOptions.StrictInput"/>:
    /// they mostly show when the person moved the hardware.
    /// </summary>
    internal sealed class TraceDiff
    {
        public TraceSet A { get; private set; } = null!;
        public TraceSet B { get; private set; } = null!;
        public DiffOptions Options { get; private set; } = new DiffOptions();
        public List<StepDiff> Steps { get; } = new List<StepDiff>();
        public List<string> Warnings { get; } = new List<string>();

        public bool Identical => Steps.All(s => s.Verdict == StepVerdict.Same);

        public static TraceDiff Compare(TraceSet a, TraceSet b, DiffOptions? options = null)
        {
            var diff = new TraceDiff { A = a, B = b, Options = options ?? new DiffOptions() };
            diff.Warnings.AddRange(a.Warnings.Select(w => "A: " + w));
            diff.Warnings.AddRange(b.Warnings.Select(w => "B: " + w));
            if (a.ScenarioId != null && b.ScenarioId != null && a.ScenarioId != b.ScenarioId)
                diff.Warnings.Add("The sessions ran different scenarios: " + a.ScenarioId + " and " + b.ScenarioId + ".");
            string? ha = (string?)a.LabHeader?["scenarioHash"], hb = (string?)b.LabHeader?["scenarioHash"];
            if (ha != null && hb != null && ha != hb)
                diff.Warnings.Add("The scenario file changed between the sessions; steps are paired by id.");
            if (!a.Records.Any(r => r.IsHid)) diff.Warnings.Add("A has no HID traffic. Was the trace on?");
            if (!b.Records.Any(r => r.IsHid)) diff.Warnings.Add("B has no HID traffic. Was the trace on?");

            var segA = StepSegments.Split(a);
            var segB = StepSegments.Split(b);
            var mapB = segB.ToDictionary(s => s.Id);
            var seen = new HashSet<string>();

            foreach (var sa in segA)
            {
                seen.Add(sa.Id);
                if (!mapB.TryGetValue(sa.Id, out var sb))
                {
                    diff.Steps.Add(Header(sa, StepVerdict.OnlyInA));
                    continue;
                }
                diff.Steps.Add(diff.CompareStep(sa, sb));
            }
            foreach (var sb in segB.Where(s => !seen.Contains(s.Id)))
                diff.Steps.Add(Header(sb, StepVerdict.OnlyInB));
            return diff;
        }

        private static StepDiff Header(StepSegment s, StepVerdict verdict) => new StepDiff
        {
            Id = s.Id, Index = s.Index, Type = s.Type, Title = s.Title, Human = s.Human, Verdict = verdict,
            AttemptsA = verdict == StepVerdict.OnlyInB ? 0 : s.Attempts,
            AttemptsB = verdict == StepVerdict.OnlyInA ? 0 : s.Attempts,
        };

        private StepDiff CompareStep(StepSegment a, StepSegment b)
        {
            var step = Header(a, StepVerdict.Same);
            step.AttemptsB = b.Attempts;
            // Timing is only meaningful when nobody's hands set the pace.
            bool timed = !a.Human && !b.Human && a.Id != StepSegment.BeforeId;

            var runsA = RunsByChannel(a);
            var runsB = RunsByChannel(b);
            foreach (var channel in runsA.Keys.Union(runsB.Keys).OrderBy(c => c.StartsWith("in.", StringComparison.Ordinal)).ThenBy(c => c, StringComparer.Ordinal))
            {
                var ra = runsA.TryGetValue(channel, out var x) ? x : new List<ReportRun>();
                var rb = runsB.TryGetValue(channel, out var y) ? y : new List<ReportRun>();
                var cd = new ChannelDiff { Channel = channel, Received = channel.StartsWith("in.", StringComparison.Ordinal) };
                foreach (var e in Align(ra, rb))
                {
                    if (e.Op == EditOp.Same)
                    {
                        e.TimingMoved = timed && Math.Abs(e.A!.FirstMs - e.B!.FirstMs) > Options.ToleranceMs;
                        e.RateChanged = RateChanged(e.A!, e.B!, a.DurationMs, b.DurationMs);
                    }
                    cd.Edits.Add(e);
                }
                step.Channels.Add(cd);
            }

            bool counts(ChannelDiff c) => !c.Received || Options.StrictInput;
            if (step.Channels.Any(c => counts(c) && c.ContentDiffers))
                step.Verdict = StepVerdict.Different;
            else
            {
                // Across channels, only steps nobody touches have a meaningful
                // order: in a human step it follows when the hands moved. There
                // the note is kept for reading but does not count.
                step.OrderNote = CrossChannelOrder(a, b);
                if (step.OrderNote != null && timed)
                    step.Verdict = StepVerdict.Order;
                else if (step.Channels.Any(c => counts(c) && c.TimingDiffers))
                    step.Verdict = StepVerdict.Timing;
                if (step.OrderNote != null && !timed)
                    step.OrderNote += " (human step: not counted)";
            }
            return step;
        }

        private bool RateChanged(ReportRun a, ReportRun b, double durA, double durB)
        {
            if (Math.Abs(a.Count - b.Count) <= 5) return false;
            double rateA = a.Count / Math.Max(durA, 1), rateB = b.Count / Math.Max(durB, 1);
            double hi = Math.Max(rateA, rateB), lo = Math.Min(rateA, rateB);
            return lo == 0 || hi / lo >= Options.RateFactor;
        }

        internal static Dictionary<string, List<ReportRun>> RunsByChannel(StepSegment seg)
        {
            var byChannel = new Dictionary<string, List<ReportRun>>();
            foreach (var r in seg.Events)
            {
                string channel = ReportClassifier.Channel(r);
                if (!byChannel.TryGetValue(channel, out var runs))
                    byChannel[channel] = runs = new List<ReportRun>();
                string hex = r.Hex ?? "", result = r.Result ?? "";
                double ms = seg.OffsetMs(r);
                var lastRun = runs.Count > 0 ? runs[runs.Count - 1] : null;
                if (lastRun != null && lastRun.Hex == hex && lastRun.Result == result)
                {
                    lastRun.Count++;
                    lastRun.LastMs = ms;
                    continue;
                }
                runs.Add(new ReportRun
                {
                    Channel = channel, Hex = hex, Result = result, Count = 1, FirstMs = ms, LastMs = ms,
                    Label = ReportClassifier.Label(channel, hex),
                });
            }
            return byChannel;
        }

        /// <summary>Longest-common-subsequence alignment of two run lists by report bytes and outcome.</summary>
        internal static List<RunEdit> Align(IReadOnlyList<ReportRun> a, IReadOnlyList<ReportRun> b)
        {
            int n = a.Count, m = b.Count;
            var lcs = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
                for (int j = m - 1; j >= 0; j--)
                    lcs[i, j] = a[i].Key == b[j].Key ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

            var edits = new List<RunEdit>();
            int x = 0, y = 0;
            while (x < n && y < m)
            {
                if (a[x].Key == b[y].Key)
                {
                    edits.Add(new RunEdit { Op = EditOp.Same, A = a[x++], B = b[y++] });
                }
                else if (lcs[x + 1, y] >= lcs[x, y + 1])
                    edits.Add(new RunEdit { Op = EditOp.OnlyA, A = a[x++] });
                else
                    edits.Add(new RunEdit { Op = EditOp.OnlyB, B = b[y++] });
            }
            while (x < n) edits.Add(new RunEdit { Op = EditOp.OnlyA, A = a[x++] });
            while (y < m) edits.Add(new RunEdit { Op = EditOp.OnlyB, B = b[y++] });
            return edits;
        }

        // Every channel can match on its own while the reports interleave
        // differently: a blank that used to precede a repaint now follows it.
        // Compared by first appearance, so a report repeated on a timer does not
        // count as moving.
        private static string? CrossChannelOrder(StepSegment a, StepSegment b)
        {
            var sa = Interleaving(a);
            var sb = Interleaving(b);
            if (sa.SequenceEqual(sb)) return null;
            int i = 0;
            while (i < sa.Count && i < sb.Count && sa[i] == sb[i]) i++;
            string at(List<string> s) => i < s.Count ? s[i] : "(end)";
            return "sent reports interleave differently across channels from position " + (i + 1) +
                   ": A has " + at(sa) + ", B has " + at(sb);
        }

        private static List<string> Interleaving(StepSegment seg)
        {
            var seq = new List<string>();
            var seen = new HashSet<string>();
            foreach (var r in seg.Events)
            {
                if (r.Kind != "out") continue;
                string channel = ReportClassifier.Channel(r);
                if (ReportClassifier.IsPeriodic(channel)) continue;
                string key = channel + " " + HexUtil.Trim(r.Hex ?? "") + (r.Result == "delivered" ? "" : " (" + r.Result + ")");
                if (seen.Add(key)) seq.Add(key);
            }
            return seq;
        }

        // ── Output ───────────────────────────────────────────────────────

        public string ToText(bool verbose = false)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Trace diff" + (A.ScenarioId != null ? ": " + A.ScenarioId : ""));
            sb.AppendLine("  A: " + Describe(A));
            sb.AppendLine("  B: " + Describe(B));
            sb.AppendLine("  Timing tolerance " + ReportRun.Ms(Options.ToleranceMs) + ", in steps nobody touches; received reports " +
                          (Options.StrictInput ? "count." : "are listed but do not count."));
            foreach (var w in Warnings) sb.AppendLine("  Warning: " + w);
            sb.AppendLine();

            int differing = Steps.Count(s => s.Verdict != StepVerdict.Same);
            sb.AppendLine(differing == 0
                ? "Verdict: SAME. Every step sent the same reports in the same order" + (Warnings.Count > 0 ? " (but see the warnings)." : ".")
                : "Verdict: DIFFERENT in " + differing + " of " + Steps.Count + " steps.");
            sb.AppendLine();

            foreach (var s in Steps)
            {
                string idx = s.Index >= 0 ? "[" + (s.Index + 1).ToString(CultureInfo.InvariantCulture).PadLeft(2) + "]" : "[--]";
                string redo = s.AttemptsA > 1 || s.AttemptsB > 1 ? "  (attempts A " + s.AttemptsA + ", B " + s.AttemptsB + "; last compared)" : "";
                sb.AppendLine(idx + " " + s.Id + " (" + s.Type + ")  " + VerdictText(s.Verdict) + redo);
                if (s.Verdict == StepVerdict.Same && !verbose) continue;
                if (s.OrderNote != null) sb.AppendLine("     order: " + s.OrderNote);
                foreach (var c in s.Channels)
                {
                    bool show = verbose || c.ContentDiffers || c.TimingDiffers;
                    if (!show) continue;
                    sb.AppendLine("     " + c.Channel + (c.Received ? " (received)" : "") + ":");
                    foreach (var e in c.Edits)
                    {
                        switch (e.Op)
                        {
                            case EditOp.OnlyA:
                                sb.AppendLine("       - only in A: " + e.A!.Describe());
                                break;
                            case EditOp.OnlyB:
                                sb.AppendLine("       + only in B: " + e.B!.Describe());
                                break;
                            default:
                                if (e.TimingMoved || e.RateChanged)
                                    sb.AppendLine("       ~ " + HexUtil.Trim(e.A!.Hex) + (e.A.Label != null ? " [" + e.A.Label + "]" : "") +
                                                  (e.TimingMoved ? "  time A @+" + ReportRun.Ms(e.A.FirstMs) + ", B @+" + ReportRun.Ms(e.B!.FirstMs) : "") +
                                                  (e.RateChanged ? "  repeats A ×" + e.A.Count + ", B ×" + e.B!.Count : ""));
                                else if (verbose)
                                    sb.AppendLine("         " + e.A!.Describe());
                                break;
                        }
                    }
                }
            }
            return sb.ToString();
        }

        private static string VerdictText(StepVerdict v)
        {
            switch (v)
            {
                case StepVerdict.Same: return "SAME";
                case StepVerdict.Different: return "DIFFERENT";
                case StepVerdict.Timing: return "TIMING";
                case StepVerdict.Order: return "ORDER";
                case StepVerdict.OnlyInA: return "ONLY IN A";
                default: return "ONLY IN B";
            }
        }

        private static string Describe(TraceSet set)
        {
            var parts = new List<string> { set.Label };
            foreach (var h in set.Headers)
            {
                string src = (string?)h["source"] ?? "?";
                if (src.StartsWith("lab", StringComparison.Ordinal) && set.Headers.Count > 1) continue;
                parts.Add(src + " " + (string?)h["fanabridge"] + " " + ((string?)h["commit"] ?? "no-commit") +
                          ((string?)h["hostVersion"] != null && src == "plugin" ? " on " + (string?)h["host"] + " " + (string?)h["hostVersion"] : ""));
            }
            return string.Join(" · ", parts) + "  (" + set.Path + ")";
        }

        public JObject ToJson()
        {
            JObject run(ReportRun? r) => r == null ? null! : new JObject
            {
                ["hex"] = r.Hex, ["result"] = r.Result, ["label"] = r.Label, ["count"] = r.Count,
                ["firstMs"] = Math.Round(r.FirstMs, 3), ["lastMs"] = Math.Round(r.LastMs, 3),
            };

            var steps = new JArray();
            foreach (var s in Steps)
            {
                var channels = new JArray();
                foreach (var c in s.Channels.Where(c => c.ContentDiffers || c.TimingDiffers))
                {
                    var edits = new JArray();
                    foreach (var e in c.Edits.Where(e => e.Op != EditOp.Same || e.TimingMoved || e.RateChanged))
                    {
                        edits.Add(new JObject
                        {
                            ["op"] = e.Op == EditOp.OnlyA ? "onlyA" : e.Op == EditOp.OnlyB ? "onlyB" : e.TimingMoved ? "timing" : "rate",
                            ["a"] = e.A == null ? null : run(e.A),
                            ["b"] = e.B == null ? null : run(e.B),
                        });
                    }
                    channels.Add(new JObject { ["channel"] = c.Channel, ["received"] = c.Received, ["edits"] = edits });
                }
                steps.Add(new JObject
                {
                    ["index"] = s.Index, ["id"] = s.Id, ["type"] = s.Type, ["title"] = s.Title, ["human"] = s.Human,
                    ["verdict"] = VerdictText(s.Verdict).ToLowerInvariant().Replace(' ', '-'),
                    ["order"] = s.OrderNote, ["attemptsA"] = s.AttemptsA, ["attemptsB"] = s.AttemptsB,
                    ["channels"] = channels,
                });
            }
            return new JObject
            {
                ["verdict"] = Identical ? "same" : "different",
                ["scenario"] = A.ScenarioId,
                ["a"] = new JObject { ["path"] = A.Path, ["label"] = A.Label, ["headers"] = new JArray(A.Headers) },
                ["b"] = new JObject { ["path"] = B.Path, ["label"] = B.Label, ["headers"] = new JArray(B.Headers) },
                ["toleranceMs"] = Options.ToleranceMs,
                ["strictInput"] = Options.StrictInput,
                ["warnings"] = new JArray(Warnings),
                ["steps"] = steps,
            };
        }
    }
}
