using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace FanaBridge.HardwareLab.Traces
{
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
        public long StartTicks { get; set; }
        public long EndTicks { get; set; }
        public JObject? End { get; set; }
        public List<TraceRecord> Events { get; } = new List<TraceRecord>();

        public double DurationMs => (EndTicks - StartTicks) / (double)TimeSpan.TicksPerMillisecond;
        public double OffsetMs(TraceRecord r) => (r.Ticks - StartTicks) / (double)TimeSpan.TicksPerMillisecond;
    }

    internal static class StepSegments
    {
        /// <summary>
        /// Splits a session by its step.start markers. A step that was redone
        /// keeps its last attempt. Traffic before the first step is its own
        /// segment.
        /// </summary>
        public static List<StepSegment> Split(TraceSet set)
        {
            var records = set.Records;
            var starts = new List<int>();
            for (int i = 0; i < records.Count; i++)
                if (records[i].Kind == "mark" && records[i].Name == "step.start") starts.Add(i);

            // One tick past the last record, so a session without a finish
            // marker (aborted, cut short) keeps its final event.
            long last = records.Count > 0 ? records[records.Count - 1].Ticks + 1 : 0;
            var finish = records.FirstOrDefault(r => r.Kind == "mark" && (r.Name == "session.finish" || r.Name == "session.abort"));

            var byId = new Dictionary<string, StepSegment>();
            var order = new List<string>();

            var before = new StepSegment
            {
                Id = StepSegment.BeforeId, Index = -1, Type = "-", Title = "traffic before the first step",
                StartTicks = records.Count > 0 ? records[0].Ticks : 0,
                EndTicks = starts.Count > 0 ? records[starts[0]].Ticks : last,
            };

            for (int s = 0; s < starts.Count; s++)
            {
                var mark = records[starts[s]];
                string id = mark.Field("id") ?? ("#" + s);
                long end = s + 1 < starts.Count ? records[starts[s + 1]].Ticks
                         : finish != null && finish.Ticks >= mark.Ticks ? finish.Ticks : last;
                var seg = new StepSegment
                {
                    Id = id,
                    Index = (int?)mark.Fields?["index"] ?? s,
                    Type = mark.Field("type") ?? "?",
                    Title = mark.Field("title") ?? id,
                    Human = (bool?)mark.Fields?["human"] ?? false,
                    StartTicks = mark.Ticks,
                    EndTicks = end,
                };
                if (byId.TryGetValue(id, out var earlier))
                    seg.Attempts = earlier.Attempts + 1;
                else
                    order.Add(id);
                byId[id] = seg;
            }

            foreach (var r in records)
            {
                if (r.Kind == "mark")
                {
                    if (r.Name == "step.end")
                    {
                        string? id = r.Field("id");
                        if (id != null && byId.TryGetValue(id, out var owner) && r.Ticks >= owner.StartTicks)
                            owner.End = r.Fields;
                    }
                    continue;
                }
                if (!r.IsHid) continue;
                if (r.Ticks < before.EndTicks || starts.Count == 0)
                {
                    before.Events.Add(r);
                    continue;
                }
                // Each id keeps only its last attempt, so a record belongs to the
                // segment whose window holds it, if that segment survived.
                foreach (var id in order)
                {
                    var seg = byId[id];
                    if (r.Ticks >= seg.StartTicks && r.Ticks < seg.EndTicks)
                    {
                        seg.Events.Add(r);
                        break;
                    }
                }
            }

            var result = new List<StepSegment>();
            if (before.Events.Count > 0) result.Add(before);
            result.AddRange(order.Select(id => byId[id]).OrderBy(s => s.Index));
            return result;
        }
    }
}
