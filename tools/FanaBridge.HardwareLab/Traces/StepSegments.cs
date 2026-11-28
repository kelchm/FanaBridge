using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace FanaBridge.HardwareLab.Traces
{
    /// <summary>How the diff compares a step's sent reports.</summary>
    internal enum CompareMode
    {
        /// <summary>The same reports, in the same order, the same number of times.</summary>
        Exact,

        /// <summary>The same set of distinct reports; order and counts are free (a step whose traffic follows something nobody controls, such as a game).</summary>
        Presence,

        /// <summary>Listed, never counted.</summary>
        Ignore,
    }

    /// <summary>The HID traffic between one step's start and the next step's start.</summary>
    internal sealed class StepSegment
    {
        public const string BeforeId = "(before first step)";

        public string Id { get; set; } = "";
        public int Index { get; set; }
        public string Type { get; set; } = "";
        public string Title { get; set; } = "";
        public bool Human { get; set; }
        public int Attempts { get; set; } = 1;

        /// <summary>Timing is compared only on steps that ask for it.</summary>
        public bool Timed { get; set; }

        public CompareMode Compare { get; set; }

        /// <summary>Steps with the same group are compared as one segment (an instruct and the wait that follows it).</summary>
        public string? Group { get; set; }

        public long StartTicks { get; set; }
        public long EndTicks { get; set; }
        public JObject? End { get; set; }
        public List<TraceRecord> Events { get; } = new List<TraceRecord>();

        public double DurationMs => (EndTicks - StartTicks) / (double)TimeSpan.TicksPerMillisecond;
        public double OffsetMs(TraceRecord r) => (r.Ticks - StartTicks) / (double)TimeSpan.TicksPerMillisecond;

        internal static CompareMode ParseMode(string? s) =>
            s == "presence" ? CompareMode.Presence : s == "ignore" ? CompareMode.Ignore : CompareMode.Exact;
    }

    internal static class StepSegments
    {
        /// <summary>
        /// Splits a session by its step.start markers, by position in the
        /// merged record list, so a report that shares a tick with a marker
        /// stays on the side of it where it was recorded. Traffic before the
        /// first step is its own segment; traffic after the finish or abort
        /// marker is left out, except what shares the marker's tick.
        ///
        /// A step start at index i supersedes every segment from index i on:
        /// a step that was redone keeps its last attempt, and a step the redo
        /// did not reach again (a condition now skips it, or the session ended
        /// first) is dropped. With <paramref name="mergeGroups"/>, consecutive
        /// steps of one group become one segment.
        /// </summary>
        public static List<StepSegment> Split(TraceSet set, bool mergeGroups = false)
        {
            var records = set.Records;
            var attempts = new Dictionary<string, int>();
            var live = new Dictionary<string, StepSegment>();
            var before = new StepSegment
            {
                Id = StepSegment.BeforeId, Index = -1, Type = "-", Title = "traffic before the first step",
                StartTicks = records.Count > 0 ? records[0].Ticks : 0,
            };
            StepSegment current = before;
            StepSegment? last = null;   // the segment open when the session finished
            long finishTicks = 0;
            bool finished = false;

            foreach (var r in records)
            {
                if (r.Kind == "mark")
                {
                    if (finished) continue;
                    switch (r.Name)
                    {
                        case "step.start":
                        {
                            string id = r.Field("id") ?? ("#" + live.Count);
                            int index = (int?)r.Fields?["index"] ?? live.Count;
                            foreach (var stale in live.Values.Where(s => s.Index >= index).ToList())
                                live.Remove(stale.Id);
                            attempts[id] = attempts.TryGetValue(id, out int n) ? n + 1 : 1;
                            current.EndTicks = r.Ticks;
                            current = new StepSegment
                            {
                                Id = id,
                                Index = index,
                                Type = r.Field("type") ?? "?",
                                Title = r.Field("title") ?? id,
                                Human = (bool?)r.Fields?["human"] ?? false,
                                Timed = (bool?)r.Fields?["timed"] ?? false,
                                Compare = StepSegment.ParseMode(r.Field("compare")),
                                Group = r.Field("group"),
                                Attempts = attempts[id],
                                StartTicks = r.Ticks,
                            };
                            live[id] = current;
                            break;
                        }
                        case "step.end":
                        {
                            string? id = r.Field("id");
                            if (id != null && live.TryGetValue(id, out var owner) && ReferenceEquals(owner, current))
                                owner.End = r.Fields;
                            break;
                        }
                        case "session.finish":
                        case "session.abort":
                            finished = true;
                            finishTicks = r.Ticks;
                            current.EndTicks = r.Ticks;
                            last = current;
                            break;
                    }
                    continue;
                }
                if (!r.IsHid) continue;
                if (!finished)
                    current.Events.Add(r);
                else if (r.Ticks <= finishTicks)
                    last!.Events.Add(r);
            }
            if (!finished)
                current.EndTicks = records.Count > 0 ? records[records.Count - 1].Ticks + 1 : current.StartTicks;

            var result = new List<StepSegment>();
            if (before.Events.Count > 0)
            {
                if (before.EndTicks == 0) before.EndTicks = current.EndTicks;
                result.Add(before);
            }
            var steps = live.Values.OrderBy(s => s.Index).ToList();
            result.AddRange(mergeGroups ? MergeGroups(steps) : steps);
            return result;
        }

        private static IEnumerable<StepSegment> MergeGroups(List<StepSegment> steps)
        {
            for (int i = 0; i < steps.Count; i++)
            {
                var s = steps[i];
                if (s.Group == null)
                {
                    yield return s;
                    continue;
                }
                var merged = new StepSegment
                {
                    Id = s.Group, Index = s.Index, Type = "group", Title = s.Title, Human = s.Human, Timed = s.Timed,
                    Compare = s.Compare, Group = s.Group, Attempts = s.Attempts, StartTicks = s.StartTicks,
                    EndTicks = s.EndTicks, End = s.End,
                };
                merged.Events.AddRange(s.Events);
                while (i + 1 < steps.Count && steps[i + 1].Group == s.Group)
                {
                    var next = steps[++i];
                    merged.Human |= next.Human;
                    merged.Timed &= next.Timed;
                    // The group carries the noise of its loosest part.
                    merged.Compare = (CompareMode)Math.Max((int)merged.Compare, (int)next.Compare);
                    merged.Attempts = Math.Max(merged.Attempts, next.Attempts);
                    merged.EndTicks = next.EndTicks;
                    merged.Events.AddRange(next.Events);
                }
                yield return merged;
            }
        }
    }
}
