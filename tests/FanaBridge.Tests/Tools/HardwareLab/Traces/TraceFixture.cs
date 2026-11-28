using System;
using System.Globalization;
using System.Text;
using FanaBridge.HardwareLab.Traces;
using Newtonsoft.Json.Linq;

namespace FanaBridge.Tests.Tools.HardwareLab.Traces
{
    /// <summary>
    /// Writes a trace in the on-disk format, one call per line, with times as
    /// millisecond offsets from a fixed start. Each call to <see cref="Step"/>
    /// writes a step.start marker as the runner does. Every fixture shares one
    /// QPC timeline, as two processes on one machine do; <c>utcSkewMs</c> moves
    /// a file's UTC anchor, as an imprecise anchor pair would, and
    /// <c>legacy</c> writes format 1, which has no QPC.
    /// </summary>
    internal sealed class TraceFixture
    {
        private static readonly DateTime Origin = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        private const long QpcOrigin = 5_000_000_000;
        private const long Frequency = 10_000_000;
        private readonly StringBuilder _sb = new StringBuilder();
        private readonly double _skewMs;
        private readonly bool _legacy;
        private long _seq;
        private int _index;

        public TraceFixture(string source = "lab", string? label = null, string scenario = "s", double utcSkewMs = 0, bool legacy = false)
        {
            _skewMs = utcSkewMs;
            _legacy = legacy;
            var header = new JObject
            {
                ["kind"] = "header", ["format"] = "fanabridge-trace", ["formatVersion"] = legacy ? 1 : 2, ["source"] = source,
                ["t"] = T(_skewMs), ["fanabridge"] = "0.7.0", ["commit"] = "abc1234", ["scenario"] = scenario, ["label"] = label,
            };
            if (!legacy)
                header["clock"] = new JObject { ["qpc"] = Qpc(0), ["utc"] = T(_skewMs), ["frequency"] = Frequency };
            Line(header);
        }

        public static string T(double ms) =>
            Origin.AddTicks((long)(ms * TimeSpan.TicksPerMillisecond)).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

        public static long Qpc(double ms) => QpcOrigin + (long)(ms * Frequency / 1000);

        /// <summary>The time fields of an event at <paramref name="ms"/>, as this file would write them.</summary>
        private JObject Event(double ms, string kind, int thread)
        {
            var o = new JObject { ["t"] = T(ms + _skewMs), ["seq"] = ++_seq };
            if (!_legacy) o["qpc"] = Qpc(ms);
            o["thread"] = thread;
            o["kind"] = kind;
            return o;
        }

        private TraceFixture Line(JObject o)
        {
            _sb.Append(o.ToString(Newtonsoft.Json.Formatting.None)).Append('\n');
            return this;
        }

        public TraceFixture Step(double ms, string id, string type = "wait", bool human = false,
            bool timed = false, string compare = "exact", string? group = null, int? index = null)
        {
            int i = index ?? _index;
            _index = i + 1;
            return Start(ms, id, i, type, human, timed, compare, group);
        }

        /// <summary>A step.start for a step index already used: a redo, a retry, or a step re-run after a redo.</summary>
        public TraceFixture Redo(double ms, string id, int index, string type = "wait", bool human = false, bool timed = false)
        {
            _index = index + 1;
            return Start(ms, id, index, type, human, timed, "exact", null);
        }

        private TraceFixture Start(double ms, string id, int index, string type, bool human, bool timed, string compare, string? group)
        {
            var o = Event(ms, "mark", 1);
            o["name"] = "step.start";
            o["fields"] = new JObject
            {
                ["index"] = index, ["id"] = id, ["type"] = type, ["title"] = id, ["attempt"] = 1, ["human"] = human,
                ["timed"] = timed, ["compare"] = compare, ["group"] = group,
            };
            return Line(o);
        }

        public TraceFixture Mark(double ms, string name, JObject? fields = null)
        {
            var o = Event(ms, "mark", 1);
            o["name"] = name;
            o["fields"] = fields;
            return Line(o);
        }

        /// <summary>One write attempt. A delivered WriteFile attempt with fewer bytes than the report is marked short.</summary>
        public TraceFixture Out(double ms, string ch, string hex, string result = "delivered",
            string? via = "stream", int? written = null, int instance = 1)
        {
            var o = Event(ms, "out", 9);
            if (!_legacy)
            {
                if (result != "refused") o["qpcEnd"] = Qpc(ms + 0.1);
                o["instance"] = instance;
            }
            o["ch"] = ch;
            if (!_legacy && result != "refused" && via != null) o["via"] = via;
            o["hex"] = Pad(ch, hex);
            o["result"] = result;
            if (written is int n)
            {
                o["written"] = n;
                if (n < Pad(ch, hex).Length / 2) o["short"] = true;
            }
            return Line(o);
        }

        public TraceFixture In(double ms, string family, string hex, int instance = 1)
        {
            var o = Event(ms, "in", 7);
            if (!_legacy) o["instance"] = instance;
            o["ch"] = "col03";
            o["family"] = family;
            o["hex"] = Pad("col03", hex);
            return Line(o);
        }

        /// <summary>An FF 08 report with the given wheel code and module byte.</summary>
        public TraceFixture Identity(double ms, byte wire, byte module = 0)
        {
            var b = new byte[64];
            b[0] = 0xFF; b[1] = 0x08; b[2] = 0x0C; b[0x18] = wire; b[0x1F] = module;
            return In(ms, "identity", HexUtil.ToHex(b));
        }

        public TraceFixture Dropped(double ms, int count) =>
            Line(new JObject { ["kind"] = "dropped", ["t"] = T(ms + _skewMs), ["qpc"] = Qpc(ms), ["count"] = count, ["total"] = count });

        public TraceFixture Finish(double ms)
        {
            Mark(ms, "session.finish");
            return Line(new JObject { ["kind"] = "footer", ["t"] = T(ms + _skewMs), ["qpc"] = Qpc(ms), ["events"] = _seq, ["dropped"] = 0 });
        }

        private static string Pad(string ch, string hex)
        {
            int len = ch == "col01" ? 16 : 128;
            return hex.Length >= len ? hex : hex + new string('0', len - hex.Length);
        }

        public override string ToString() => _sb.ToString();

        public TraceSet Set(string path = "session")
        {
            var set = new TraceSet();
            set.Add(path + ".jsonl", ToString());
            set.Sort();
            return set;
        }

        public static TraceSet Merge(params (string Name, TraceFixture Fixture)[] files)
        {
            var set = new TraceSet();
            foreach (var f in files) set.Add(f.Name, f.Fixture.ToString());
            set.Sort();
            return set;
        }
    }
}
