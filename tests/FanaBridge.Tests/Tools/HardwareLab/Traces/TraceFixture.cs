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
    /// writes a step.start marker as the runner does.
    /// </summary>
    internal sealed class TraceFixture
    {
        private static readonly DateTime Origin = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        private readonly StringBuilder _sb = new StringBuilder();
        private long _seq;
        private int _index;

        public TraceFixture(string source = "lab", string? label = null, string scenario = "s")
        {
            Line(new JObject
            {
                ["kind"] = "header", ["format"] = "fanabridge-trace", ["formatVersion"] = 1, ["source"] = source,
                ["t"] = T(0), ["fanabridge"] = "0.7.0", ["commit"] = "abc1234", ["scenario"] = scenario, ["label"] = label,
            });
        }

        public static string T(double ms) =>
            Origin.AddTicks((long)(ms * TimeSpan.TicksPerMillisecond)).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

        private TraceFixture Line(JObject o)
        {
            _sb.Append(o.ToString(Newtonsoft.Json.Formatting.None)).Append('\n');
            return this;
        }

        public TraceFixture Step(double ms, string id, string type = "wait", bool human = false) =>
            Line(new JObject
            {
                ["t"] = T(ms), ["seq"] = ++_seq, ["thread"] = 1, ["kind"] = "mark", ["name"] = "step.start",
                ["fields"] = new JObject { ["index"] = _index++, ["id"] = id, ["type"] = type, ["title"] = id, ["attempt"] = 1, ["human"] = human },
            });

        public TraceFixture Redo(double ms, string id, int index, string type = "wait", bool human = false) =>
            Line(new JObject
            {
                ["t"] = T(ms), ["seq"] = ++_seq, ["thread"] = 1, ["kind"] = "mark", ["name"] = "step.start",
                ["fields"] = new JObject { ["index"] = index, ["id"] = id, ["type"] = type, ["title"] = id, ["attempt"] = 2, ["human"] = human },
            });

        public TraceFixture Mark(double ms, string name, JObject? fields = null) =>
            Line(new JObject { ["t"] = T(ms), ["seq"] = ++_seq, ["thread"] = 1, ["kind"] = "mark", ["name"] = name, ["fields"] = fields });

        public TraceFixture Out(double ms, string ch, string hex, string result = "delivered") =>
            Line(new JObject { ["t"] = T(ms), ["seq"] = ++_seq, ["thread"] = 9, ["kind"] = "out", ["ch"] = ch, ["hex"] = Pad(ch, hex), ["result"] = result });

        public TraceFixture In(double ms, string family, string hex) =>
            Line(new JObject { ["t"] = T(ms), ["seq"] = ++_seq, ["thread"] = 7, ["kind"] = "in", ["ch"] = "col03", ["family"] = family, ["hex"] = Pad("col03", hex) });

        /// <summary>An FF 08 report with the given wheel code and module byte.</summary>
        public TraceFixture Identity(double ms, byte wire, byte module = 0)
        {
            var b = new byte[64];
            b[0] = 0xFF; b[1] = 0x08; b[2] = 0x0C; b[0x18] = wire; b[0x1F] = module;
            return In(ms, "identity", HexUtil.ToHex(b));
        }

        public TraceFixture Dropped(double ms, int count) =>
            Line(new JObject { ["kind"] = "dropped", ["t"] = T(ms), ["count"] = count, ["total"] = count });

        public TraceFixture Finish(double ms)
        {
            Mark(ms, "session.finish");
            return Line(new JObject { ["kind"] = "footer", ["t"] = T(ms), ["events"] = _seq, ["dropped"] = 0 });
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
