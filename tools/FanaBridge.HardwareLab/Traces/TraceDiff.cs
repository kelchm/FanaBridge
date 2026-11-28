using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace FanaBridge.HardwareLab.Traces
{
    /// <summary>Consecutive identical reports, folded into one entry.</summary>
    internal sealed class ReportRun
    {
        public string Channel { get; set; } = "";
        public string Hex { get; set; } = "";
        public string Result { get; set; } = "";
        public string? Label { get; set; }
        public int Count { get; set; }
        public double FirstMs { get; set; }
        public double LastMs { get; set; }

        public string Key => Channel + "|" + Hex + "|" + Result;

        public string Describe(bool withChannel = false)
        {
            var sb = new StringBuilder();
            if (withChannel) sb.Append(Channel).Append(' ');
            sb.Append(HexUtil.Trim(Hex));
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

        /// <summary>A matched report's time moved beyond the tolerance (timed steps only).</summary>
        public bool TimingMoved { get; set; }

        /// <summary>A matched report on a rate-compared channel repeats at a very different rate.</summary>
        public bool RateChanged { get; set; }

        /// <summary>A matched report in the exact stream was sent a different number of times in a row.</summary>
        public bool CountChanged { get; set; }

        public bool Differs => Op != EditOp.Same || RateChanged || CountChanged;
    }

    /// <summary>
    /// What a channel is compared by. Sent reports that reached the device are
    /// one ordered stream; these kinds are compared channel by channel.
    /// </summary>
    internal enum ChannelKind
    {
        /// <summary>ITM values, re-sent on a timer: the changes are in the sent stream; here only the rate counts.</summary>
        Rate,

        /// <summary>Failed or refused attempts, retried on a timer: which reports failed, and at what rate.</summary>
        Failed,

        /// <summary>Reports received from the device: they count only with --strict-input.</summary>
        Received,

        /// <summary>Reports sent on a timer whatever the step (keep-alive, SRM query): compared once per session, by rate.</summary>
        Periodic,
    }

    internal sealed class ChannelDiff
    {
        public string Channel { get; set; } = "";
        public ChannelKind Kind { get; set; }
        public int CountA { get; set; }
        public int CountB { get; set; }
        public bool RateChanged { get; set; }
        public List<RunEdit> Edits { get; } = new List<RunEdit>();

        public bool Received => Kind == ChannelKind.Received;
        public bool ContentDiffers => RateChanged || Edits.Any(e => e.Differs);
    }

    internal enum StepVerdict
    {
        Same,
        Different,
        Timing,
        Order,
        OnlyInA,
        OnlyInB,

        /// <summary>The step is marked compare: ignore. It is listed but never counts.</summary>
        NotCompared,
    }

    internal sealed class StepDiff
    {
        public string Id { get; set; } = "";
        public int Index { get; set; }
        public string Type { get; set; } = "";
        public string Title { get; set; } = "";
        public bool Human { get; set; }
        public bool Timed { get; set; }
        public CompareMode Compare { get; set; }
        public StepVerdict Verdict { get; set; }

        /// <summary>The step's sent reports, as one stream across channels.</summary>
        public List<RunEdit> Sent { get; } = new List<RunEdit>();

        /// <summary>Rate, failed and received channels.</summary>
        public List<ChannelDiff> Channels { get; } = new List<ChannelDiff>();

        public string? OrderNote { get; set; }

        /// <summary>How the step was compared, when that is not the usual exact match.</summary>
        public string? Note { get; set; }

        public int AttemptsA { get; set; }
        public int AttemptsB { get; set; }

        public bool Passes => Verdict == StepVerdict.Same || Verdict == StepVerdict.NotCompared;
    }

    internal sealed class DiffOptions
    {
        /// <summary>How far a matched report may move, relative to its step's start, in steps marked timed.</summary>
        public double ToleranceMs { get; set; } = 50;

        /// <summary>Count differences in received reports toward the verdict.</summary>
        public bool StrictInput { get; set; }

        /// <summary>A repeat rate this many times the other side's is a difference (rate-compared channels only).</summary>
        public double RateFactor { get; set; } = 3;

        /// <summary>Above this many cells, two streams are not aligned exactly; the middle is listed as removed and added.</summary>
        public long MaxAlignCells { get; set; } = 4_000_000;
    }

    /// <summary>
    /// Compares two sessions of the same scenario, step by step.
    ///
    /// Within a step, every report that reached the device, on any channel
    /// except the timer-driven ones, is one stream in event-time order. Only
    /// consecutive identical reports fold together, so a report repeated
    /// across a write on another channel stays two entries. The two streams
    /// must match report for report, in order and in count, in steps a person
    /// paces as much as in automated ones: a person's pace moves timestamps,
    /// not the order FanaBridge sends in. ITM values join the stream only when
    /// they change; their timed re-sends, failed and refused attempts, and
    /// received reports are compared per channel. The keep-alive and SRM query
    /// are compared once per session. Timing counts only in steps marked timed.
    ///
    /// Traces that cannot be trusted (dropped events, a file cut short, no HID
    /// traffic, different scenarios, no steps) make the comparison INVALID,
    /// and an invalid comparison never passes.
    /// </summary>
    internal sealed class TraceDiff
    {
        public TraceSet A { get; private set; } = null!;
        public TraceSet B { get; private set; } = null!;
        public DiffOptions Options { get; private set; } = new DiffOptions();
        public List<StepDiff> Steps { get; } = new List<StepDiff>();
        public List<ChannelDiff> Periodic { get; } = new List<ChannelDiff>();
        public List<string> Warnings { get; } = new List<string>();

        /// <summary>Reasons the comparison cannot be trusted. Any one makes it INVALID.</summary>
        public List<string> Problems { get; } = new List<string>();

        public bool Invalid => Problems.Count > 0;

        public bool Identical => !Invalid && Steps.All(s => s.Passes) && Periodic.All(p => !p.ContentDiffers);

        public static TraceDiff Compare(TraceSet a, TraceSet b, DiffOptions? options = null)
        {
            var diff = new TraceDiff { A = a, B = b, Options = options ?? new DiffOptions() };
            diff.Warnings.AddRange(a.Warnings.Where(w => !a.Problems.Contains(w)).Select(w => "A: " + w));
            diff.Warnings.AddRange(b.Warnings.Where(w => !b.Problems.Contains(w)).Select(w => "B: " + w));
            diff.Problems.AddRange(a.Problems.Select(p => "A: " + p));
            diff.Problems.AddRange(b.Problems.Select(p => "B: " + p));
            if (a.ScenarioId != b.ScenarioId)
                diff.Problems.Add("The sessions ran different scenarios: " + (a.ScenarioId ?? "(none)") + " and " + (b.ScenarioId ?? "(none)") + ".");
            string? ha = (string?)a.LabHeader?["scenarioHash"], hb = (string?)b.LabHeader?["scenarioHash"];
            if (ha != null && hb != null && ha != hb)
                diff.Warnings.Add("The scenario file changed between the sessions; steps are paired by id.");
            if (!a.Records.Any(r => r.IsHid)) diff.Problems.Add("A has no HID traffic. Was the trace on?");
            if (!b.Records.Any(r => r.IsHid)) diff.Problems.Add("B has no HID traffic. Was the trace on?");

            var segA = StepSegments.Split(a, mergeGroups: true);
            var segB = StepSegments.Split(b, mergeGroups: true);
            if (!segA.Any(s => s.Id != StepSegment.BeforeId)) diff.Problems.Add("A has no steps.");
            if (!segB.Any(s => s.Id != StepSegment.BeforeId)) diff.Problems.Add("B has no steps.");

            var mapB = segB.ToDictionary(s => s.Id);
            var seen = new HashSet<string>();
            foreach (var sa in segA)
            {
                seen.Add(sa.Id);
                if (mapB.TryGetValue(sa.Id, out var sb))
                    diff.Steps.Add(diff.CompareStep(sa, sb));
                else if (sa.Id != StepSegment.BeforeId || diff.HasCounted(sa))
                    diff.Steps.Add(Header(sa, StepVerdict.OnlyInA));
            }
            foreach (var sb in segB.Where(s => !seen.Contains(s.Id)))
                if (sb.Id != StepSegment.BeforeId || diff.HasCounted(sb))
                    diff.Steps.Add(Header(sb, StepVerdict.OnlyInB));

            diff.ComparePeriodic();
            return diff;
        }

        // Traffic before the first step counts as a step of its own only when it
        // holds something compared per step: not received reports (unless
        // strict), and not the timer-driven channels, which are compared per session.
        private bool HasCounted(StepSegment s) => s.Events.Any(r =>
            r.Kind == "out" ? !ReportClassifier.IsPeriodic(ReportClassifier.Channel(r)) : Options.StrictInput);

        private static StepDiff Header(StepSegment s, StepVerdict verdict) => new StepDiff
        {
            Id = s.Id, Index = s.Index, Type = s.Type, Title = s.Title, Human = s.Human, Timed = s.Timed,
            Compare = s.Compare, Verdict = verdict,
            AttemptsA = verdict == StepVerdict.OnlyInB ? 0 : s.Attempts,
            AttemptsB = verdict == StepVerdict.OnlyInA ? 0 : s.Attempts,
        };

        private StepDiff CompareStep(StepSegment a, StepSegment b)
        {
            var step = Header(a, StepVerdict.Same);
            step.AttemptsB = b.Attempts;
            step.Human = a.Human || b.Human;
            step.Timed = a.Timed && b.Timed && !step.Human && a.Id != StepSegment.BeforeId;
            step.Compare = (CompareMode)Math.Min((int)a.Compare, (int)b.Compare);   // the stricter side

            var streamA = SentStream(a);
            var streamB = SentStream(b);

            if (step.Compare == CompareMode.Presence)
            {
                ComparePresence(step, a, b, streamA, streamB);
                return step;
            }

            step.Sent.AddRange(Align(streamA, streamB, out string? note));
            step.Note = note;
            foreach (var e in step.Sent.Where(e => e.Op == EditOp.Same))
            {
                e.CountChanged = e.A!.Count != e.B!.Count;
                e.TimingMoved = step.Timed && Math.Abs(e.A.FirstMs - e.B.FirstMs) > Options.ToleranceMs;
            }

            foreach (var kind in new[] { ChannelKind.Rate, ChannelKind.Failed, ChannelKind.Received })
                step.Channels.AddRange(CompareChannels(kind, a, b));

            if (step.Compare == CompareMode.Ignore)
            {
                step.Verdict = StepVerdict.NotCompared;
                return step;
            }

            bool counts(ChannelDiff c) => !c.Received || Options.StrictInput;
            bool sentDiffers = step.Sent.Any(e => e.Differs);
            bool channelsDiffer = step.Channels.Any(c => counts(c) && c.ContentDiffers);
            if (sentDiffers || channelsDiffer)
            {
                step.Verdict = StepVerdict.Different;
                if (sentDiffers && !channelsDiffer && SameMultiset(streamA, streamB))
                {
                    step.Verdict = StepVerdict.Order;
                    step.OrderNote = FirstDivergence(step.Sent);
                }
            }
            else if (step.Sent.Any(e => e.TimingMoved))
                step.Verdict = StepVerdict.Timing;
            return step;
        }

        private static void ComparePresence(StepDiff step, StepSegment a, StepSegment b, List<ReportRun> streamA, List<ReportRun> streamB)
        {
            // Every distinct report, failed attempts included, must appear on
            // both sides; how often and in what order is free.
            List<ReportRun> distinct(StepSegment s, List<ReportRun> stream) => stream
                .Concat(RunsOf(s, r => r.Kind == "out" && !Sends(r) && !ReportClassifier.IsPeriodic(ReportClassifier.Channel(r))))
                .GroupBy(r => r.Key).Select(g => g.First()).ToList();
            var da = distinct(a, streamA);
            var db = distinct(b, streamB);
            var keysA = new HashSet<string>(da.Select(r => r.Key));
            var keysB = new HashSet<string>(db.Select(r => r.Key));
            foreach (var r in da.Where(r => !keysB.Contains(r.Key))) step.Sent.Add(new RunEdit { Op = EditOp.OnlyA, A = r });
            foreach (var r in db.Where(r => !keysA.Contains(r.Key))) step.Sent.Add(new RunEdit { Op = EditOp.OnlyB, B = r });
            step.Verdict = step.Sent.Count > 0 ? StepVerdict.Different : StepVerdict.Same;
            step.Note = "compared by presence: the same distinct reports, in any order and number";
        }

        // ── Streams ──────────────────────────────────────────────────────

        /// <summary>Delivered, or short: the report reached the device.</summary>
        private static bool Sends(TraceRecord r) => r.Outcome == "delivered" || r.Outcome == "short";

        /// <summary>
        /// The step's sent reports in event-time order, across channels, with
        /// only consecutive identical reports folded. Timer-driven channels are
        /// left out, and an ITM value joins only when it differs from the last
        /// value sent in the step.
        /// </summary>
        internal static List<ReportRun> SentStream(StepSegment seg)
        {
            var runs = new List<ReportRun>();
            string? lastRate = null;
            foreach (var r in seg.Events)
            {
                if (r.Kind != "out" || !Sends(r)) continue;
                string channel = ReportClassifier.Channel(r);
                if (ReportClassifier.IsPeriodic(channel)) continue;
                string hex = r.Hex ?? "";
                if (ReportClassifier.IsRate(channel))
                {
                    // A repeat of the last value, with the same outcome, is a re-send.
                    string key = hex + "|" + r.Outcome;
                    if (key == lastRate) continue;
                    lastRate = key;
                }
                else if (ReportClassifier.ResetsRate(channel))
                {
                    // After a reset, page, mode or enable, the same value again is a repaint.
                    lastRate = null;
                }
                double ms = seg.OffsetMs(r);
                var last = runs.Count > 0 ? runs[runs.Count - 1] : null;
                if (last != null && last.Channel == channel && last.Hex == hex && last.Result == r.Outcome)
                {
                    last.Count++;
                    last.LastMs = ms;
                    continue;
                }
                runs.Add(NewRun(channel, hex, r.Outcome, ms));
            }
            return runs;
        }

        private static ReportRun NewRun(string channel, string hex, string result, double ms) => new ReportRun
        {
            Channel = channel, Hex = hex, Result = result, Count = 1, FirstMs = ms, LastMs = ms,
            Label = ReportClassifier.Label(channel, hex),
        };

        /// <summary>Folded runs of the records a filter picks, each channel folding on its own.</summary>
        private static List<ReportRun> RunsOf(StepSegment seg, Func<TraceRecord, bool> pick)
        {
            var runs = new List<ReportRun>();
            var lastByChannel = new Dictionary<string, ReportRun>();
            foreach (var r in seg.Events)
            {
                if (!pick(r)) continue;
                string channel = ReportClassifier.Channel(r), hex = r.Hex ?? "", result = r.Kind == "in" ? "" : r.Outcome;
                double ms = seg.OffsetMs(r);
                if (lastByChannel.TryGetValue(channel, out var last) && last.Hex == hex && last.Result == result)
                {
                    last.Count++;
                    last.LastMs = ms;
                    continue;
                }
                var run = NewRun(channel, hex, result, ms);
                runs.Add(run);
                lastByChannel[channel] = run;
            }
            return runs;
        }

        private static bool SameMultiset(List<ReportRun> a, List<ReportRun> b)
        {
            Dictionary<string, int> count(List<ReportRun> s) => s.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.Sum(r => r.Count));
            var ca = count(a);
            var cb = count(b);
            return ca.Count == cb.Count && ca.All(kv => cb.TryGetValue(kv.Key, out int n) && n == kv.Value);
        }

        private static string FirstDivergence(List<RunEdit> edits)
        {
            int position = 1;
            foreach (var e in edits)
            {
                if (e.Differs)
                    return "the sent reports run in a different order from position " + position + ": A has " +
                           (e.A?.Describe(withChannel: true) ?? "nothing there") + ", B has " + (e.B?.Describe(withChannel: true) ?? "nothing there");
                position++;
            }
            return "the sent reports run in a different order";
        }

        // ── Per-channel comparisons ──────────────────────────────────────

        private IEnumerable<ChannelDiff> CompareChannels(ChannelKind kind, StepSegment a, StepSegment b)
        {
            Func<TraceRecord, bool> pick;
            switch (kind)
            {
                case ChannelKind.Rate:
                    pick = r => r.Kind == "out" && Sends(r) && ReportClassifier.IsRate(ReportClassifier.Channel(r));
                    break;
                case ChannelKind.Failed:
                    pick = r => r.Kind == "out" && !Sends(r) && !ReportClassifier.IsPeriodic(ReportClassifier.Channel(r));
                    break;
                default:
                    pick = r => r.Kind == "in";
                    break;
            }
            var ea = a.Events.Where(pick).ToList();
            var eb = b.Events.Where(pick).ToList();
            foreach (var channel in ea.Concat(eb).Select(ReportClassifier.Channel).Distinct().OrderBy(c => c, StringComparer.Ordinal))
            {
                bool mine(TraceRecord r) => pick(r) && ReportClassifier.Channel(r) == channel;
                var cd = new ChannelDiff { Channel = channel, Kind = kind, CountA = ea.Count(mine), CountB = eb.Count(mine) };
                if (kind == ChannelKind.Rate)
                {
                    // The values themselves are in the sent stream; only the rate counts here.
                    cd.RateChanged = RateChanged(cd.CountA, cd.CountB, a.DurationMs, b.DurationMs);
                }
                else
                {
                    foreach (var e in Align(RunsOf(a, mine), RunsOf(b, mine), out _))
                    {
                        if (e.Op == EditOp.Same)
                            e.RateChanged = RateChanged(e.A!.Count, e.B!.Count, a.DurationMs, b.DurationMs);
                        cd.Edits.Add(e);
                    }
                }
                yield return cd;
            }
        }

        private bool RateChanged(int a, int b, double durA, double durB)
        {
            if (Math.Abs(a - b) <= 5) return false;
            double rateA = a / Math.Max(durA, 1), rateB = b / Math.Max(durB, 1);
            double hi = Math.Max(rateA, rateB), lo = Math.Min(rateA, rateB);
            return lo == 0 || hi / lo >= Options.RateFactor;
        }

        /// <summary>
        /// The timer-driven channels, once per session. Delivered sends and
        /// failed or refused ones are compared apart, so a keep-alive that
        /// started failing is a difference. A keep-alive that stopped
        /// altogether is a difference; the SRM query only when it runs away,
        /// because a connect whose first identity read misses sends one query.
        /// </summary>
        private void ComparePeriodic()
        {
            double duration(TraceSet s) => s.Records.Count < 2 ? 1
                : (s.Records[s.Records.Count - 1].Ticks - s.Records[0].Ticks) / (double)TimeSpan.TicksPerMillisecond;
            List<TraceRecord> periodic(TraceSet s) => s.Records
                .Where(r => r.Kind == "out" && ReportClassifier.IsPeriodic(ReportClassifier.Channel(r))).ToList();
            var pa = periodic(A);
            var pb = periodic(B);
            foreach (var channel in pa.Concat(pb).Select(ReportClassifier.Channel).Distinct().OrderBy(c => c, StringComparer.Ordinal))
            {
                foreach (bool delivered in new[] { true, false })
                {
                    bool mine(TraceRecord r) => ReportClassifier.Channel(r) == channel && Sends(r) == delivered;
                    int na = pa.Count(mine), nb = pb.Count(mine);
                    if (na == 0 && nb == 0) continue;
                    bool presenceCounts = delivered && ReportClassifier.MustKeepRunning(channel);
                    Periodic.Add(new ChannelDiff
                    {
                        Channel = delivered ? channel : channel + " (not delivered)",
                        Kind = ChannelKind.Periodic, CountA = na, CountB = nb,
                        RateChanged = (presenceCounts && (na == 0) != (nb == 0)) || RateChanged(na, nb, duration(A), duration(B)),
                    });
                }
            }
        }

        // ── Alignment ────────────────────────────────────────────────────

        /// <summary>
        /// Longest-common-subsequence alignment by channel, report and outcome.
        /// The common prefix and suffix are matched first. When what is left
        /// is larger than <see cref="DiffOptions.MaxAlignCells"/>, it is listed
        /// as removed and added instead: still a difference, never a match.
        /// </summary>
        internal List<RunEdit> Align(IReadOnlyList<ReportRun> a, IReadOnlyList<ReportRun> b, out string? note)
        {
            note = null;
            int start = 0;
            while (start < a.Count && start < b.Count && a[start].Key == b[start].Key) start++;
            int endA = a.Count, endB = b.Count;
            while (endA > start && endB > start && a[endA - 1].Key == b[endB - 1].Key) { endA--; endB--; }

            var edits = new List<RunEdit>();
            for (int i = 0; i < start; i++) edits.Add(new RunEdit { Op = EditOp.Same, A = a[i], B = b[i] });

            int n = endA - start, m = endB - start;
            if ((long)n * m > Options.MaxAlignCells)
            {
                note = "too many differing reports to align exactly (" + n + " in A, " + m + " in B, from position " + (start + 1) +
                       "); they are listed as removed and added";
                for (int i = start; i < endA; i++) edits.Add(new RunEdit { Op = EditOp.OnlyA, A = a[i] });
                for (int j = start; j < endB; j++) edits.Add(new RunEdit { Op = EditOp.OnlyB, B = b[j] });
            }
            else if (n > 0 || m > 0)
            {
                var lcs = new int[n + 1, m + 1];
                for (int i = n - 1; i >= 0; i--)
                    for (int j = m - 1; j >= 0; j--)
                        lcs[i, j] = a[start + i].Key == b[start + j].Key ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
                int x = 0, y = 0;
                while (x < n && y < m)
                {
                    if (a[start + x].Key == b[start + y].Key)
                        edits.Add(new RunEdit { Op = EditOp.Same, A = a[start + x++], B = b[start + y++] });
                    else if (lcs[x + 1, y] >= lcs[x, y + 1])
                        edits.Add(new RunEdit { Op = EditOp.OnlyA, A = a[start + x++] });
                    else
                        edits.Add(new RunEdit { Op = EditOp.OnlyB, B = b[start + y++] });
                }
                while (x < n) edits.Add(new RunEdit { Op = EditOp.OnlyA, A = a[start + x++] });
                while (y < m) edits.Add(new RunEdit { Op = EditOp.OnlyB, B = b[start + y++] });
            }

            for (int i = endA, j = endB; i < a.Count; i++, j++) edits.Add(new RunEdit { Op = EditOp.Same, A = a[i], B = b[j] });
            return edits;
        }

        // ── Output ───────────────────────────────────────────────────────

        public string ToText(bool verbose = false)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Trace diff" + (A.ScenarioId != null ? ": " + A.ScenarioId : ""));
            sb.AppendLine("  A: " + Describe(A));
            sb.AppendLine("  B: " + Describe(B));
            sb.AppendLine("  Timing tolerance " + ReportRun.Ms(Options.ToleranceMs) + ", in steps marked timed; received reports " +
                          (Options.StrictInput ? "count." : "are listed but do not count."));
            foreach (var w in Warnings) sb.AppendLine("  Warning: " + w);
            sb.AppendLine();

            int differing = Steps.Count(s => !s.Passes);
            int periodic = Periodic.Count(p => p.ContentDiffers);
            if (Invalid)
            {
                sb.AppendLine("Verdict: INVALID. These traces cannot be compared:");
                foreach (var p in Problems) sb.AppendLine("  - " + p);
            }
            else if (differing == 0 && periodic == 0)
                sb.AppendLine("Verdict: SAME. Every step sent the same reports in the same order" + (Warnings.Count > 0 ? " (but see the warnings)." : "."));
            else
                sb.AppendLine("Verdict: DIFFERENT in " + differing + " of " + Steps.Count + " steps" +
                              (periodic > 0 ? ", and in " + periodic + " timer-driven channel" + (periodic == 1 ? "" : "s") : "") + ".");
            sb.AppendLine();

            foreach (var p in Periodic.Where(p => verbose || p.ContentDiffers))
                sb.AppendLine("[session] " + p.Channel + " (timer-driven): A ×" + p.CountA + ", B ×" + p.CountB + (p.ContentDiffers ? "  DIFFERENT" : ""));

            foreach (var s in Steps)
            {
                string idx = s.Index >= 0 ? "[" + (s.Index + 1).ToString(CultureInfo.InvariantCulture).PadLeft(2) + "]" : "[--]";
                string redo = s.AttemptsA > 1 || s.AttemptsB > 1 ? "  (attempts A " + s.AttemptsA + ", B " + s.AttemptsB + "; last compared)" : "";
                sb.AppendLine(idx + " " + s.Id + " (" + s.Type + ")  " + VerdictText(s.Verdict) + redo);
                if (s.Passes && !verbose) continue;
                if (s.OrderNote != null) sb.AppendLine("     order: " + s.OrderNote);
                if (s.Note != null) sb.AppendLine("     note: " + s.Note);
                foreach (var e in s.Sent)
                    AppendEdit(sb, e, verbose, withChannel: true);
                foreach (var c in s.Channels)
                {
                    if (!verbose && !c.ContentDiffers) continue;
                    sb.AppendLine("     " + c.Channel + " (" + KindText(c.Kind) + "): A ×" + c.CountA + ", B ×" + c.CountB +
                                  (c.RateChanged ? "  rate differs" : ""));
                    foreach (var e in c.Edits) AppendEdit(sb, e, verbose, withChannel: false);
                }
            }
            return sb.ToString();
        }

        private static void AppendEdit(StringBuilder sb, RunEdit e, bool verbose, bool withChannel)
        {
            switch (e.Op)
            {
                case EditOp.OnlyA:
                    sb.AppendLine("       - only in A: " + e.A!.Describe(withChannel));
                    break;
                case EditOp.OnlyB:
                    sb.AppendLine("       + only in B: " + e.B!.Describe(withChannel));
                    break;
                default:
                    if (e.TimingMoved || e.RateChanged || e.CountChanged)
                        sb.AppendLine("       ~ " + (withChannel ? e.A!.Channel + " " : "") + HexUtil.Trim(e.A!.Hex) + (e.A.Label != null ? " [" + e.A.Label + "]" : "") +
                                      (e.TimingMoved ? "  time A @+" + ReportRun.Ms(e.A.FirstMs) + ", B @+" + ReportRun.Ms(e.B!.FirstMs) : "") +
                                      (e.CountChanged || e.RateChanged ? "  repeats A ×" + e.A.Count + ", B ×" + e.B!.Count : ""));
                    else if (verbose)
                        sb.AppendLine("         " + e.A!.Describe(withChannel));
                    break;
            }
        }

        private static string KindText(ChannelKind k)
        {
            switch (k)
            {
                case ChannelKind.Rate: return "timed re-sends";
                case ChannelKind.Failed: return "failed attempts";
                case ChannelKind.Received: return "received";
                default: return "timer-driven";
            }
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
                case StepVerdict.OnlyInB: return "ONLY IN B";
                default: return "NOT COMPARED";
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
            JObject run(ReportRun r) => new JObject
            {
                ["channel"] = r.Channel, ["hex"] = r.Hex, ["result"] = r.Result, ["label"] = r.Label, ["count"] = r.Count,
                ["firstMs"] = Math.Round(r.FirstMs, 3), ["lastMs"] = Math.Round(r.LastMs, 3),
            };
            JObject edit(RunEdit e) => new JObject
            {
                ["op"] = e.Op == EditOp.OnlyA ? "onlyA" : e.Op == EditOp.OnlyB ? "onlyB" : "changed",
                ["timing"] = e.TimingMoved,
                ["rate"] = e.RateChanged,
                ["count"] = e.CountChanged,
                ["a"] = e.A == null ? null : run(e.A),
                ["b"] = e.B == null ? null : run(e.B),
            };
            JObject channel(ChannelDiff c) => new JObject
            {
                ["channel"] = c.Channel, ["kind"] = KindText(c.Kind), ["countA"] = c.CountA, ["countB"] = c.CountB,
                ["rateChanged"] = c.RateChanged, ["differs"] = c.ContentDiffers,
                ["edits"] = new JArray(c.Edits.Where(e => e.Differs || e.TimingMoved).Select(edit)),
            };

            var steps = new JArray();
            foreach (var s in Steps)
            {
                steps.Add(new JObject
                {
                    ["index"] = s.Index, ["id"] = s.Id, ["type"] = s.Type, ["title"] = s.Title, ["human"] = s.Human,
                    ["timed"] = s.Timed, ["compare"] = s.Compare.ToString().ToLowerInvariant(),
                    ["verdict"] = VerdictText(s.Verdict).ToLowerInvariant().Replace(' ', '-'),
                    ["order"] = s.OrderNote, ["note"] = s.Note, ["attemptsA"] = s.AttemptsA, ["attemptsB"] = s.AttemptsB,
                    ["sent"] = new JArray(s.Sent.Where(e => e.Differs || e.TimingMoved).Select(edit)),
                    ["channels"] = new JArray(s.Channels.Where(c => c.ContentDiffers).Select(channel)),
                });
            }
            return new JObject
            {
                ["verdict"] = Invalid ? "invalid" : Identical ? "same" : "different",
                ["problems"] = new JArray(Problems),
                ["scenario"] = A.ScenarioId,
                ["a"] = new JObject { ["path"] = A.Path, ["label"] = A.Label, ["headers"] = new JArray(A.Headers) },
                ["b"] = new JObject { ["path"] = B.Path, ["label"] = B.Label, ["headers"] = new JArray(B.Headers) },
                ["toleranceMs"] = Options.ToleranceMs,
                ["strictInput"] = Options.StrictInput,
                ["warnings"] = new JArray(Warnings),
                ["periodic"] = new JArray(Periodic.Select(channel)),
                ["steps"] = steps,
            };
        }
    }
}
