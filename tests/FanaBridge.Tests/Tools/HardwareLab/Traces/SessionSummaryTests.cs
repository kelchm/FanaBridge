using System.Linq;
using FanaBridge.HardwareLab.Traces;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanaBridge.Tests.Tools.HardwareLab.Traces
{
    public class SessionSummaryTests
    {
        [Fact]
        public void Measures_the_no_wheel_window_and_late_ITM_pushes_across_a_swap()
        {
            var f = new TraceFixture()
                .Step(0, "start", "readIdentity")
                .Identity(10, 0x0C, 0x01)                 // PHUB + PBME
                .Step(1000, "swap", "instruct", human: true)
                .Identity(1500, 0x00)                     // nothing attached
                .In(1520, "itm", "FF050103000100341C")    // a push still on the wire
                .Identity(1740, 0x0F)                     // PSWBMW
                .In(1800, "itm", "FF0501")
                .Out(1900, "col01", "01F8090102000000", "failed")
                .Mark(2500, "step.end", new JObject { ["id"] = "swap", ["outcome"] = "done", ["ms"] = 1500 })
                .Finish(3000);

            var facts = SessionSummary.Analyse(f.Set());
            var swap = facts.Single(x => x.Segment.Id == "swap");
            Assert.Equal(new[] { "PHUB + PBME → none", "none → PSWBMW" }, swap.Changes.Select(c => c.From + " → " + c.To).ToArray());
            var gap = Assert.Single(swap.NoWheel);
            Assert.Equal(500, gap.StartMs, 3);
            Assert.Equal(240, gap.LengthMs!.Value, 3);
            Assert.Equal(new[] { 20.0, 60.0 }, swap.ItmAfterChange.Select(v => System.Math.Round(v, 3)).ToArray());
            Assert.Single(swap.NotDelivered);

            string text = SessionSummary.ToText(f.Set());
            Assert.Contains("no wheel reported from @+500ms for 240ms", text);
            Assert.Contains("identity @+740ms: none → PSWBMW", text);
            Assert.Contains("not delivered: display.7seg failed", text);
        }

        [Fact]
        public void Lists_each_failed_or_short_write_attempt_and_overlapping_transports()
        {
            var f = new TraceFixture()
                .Step(0, "paint", "set")
                .Out(10, "col01", "01F8090102000000", "failed")
                .Out(11, "col01", "01F8090102000000", via: "writefile", written: 5)
                .Out(20, "col03", "FF0100", instance: 2)
                .Finish(100);

            var paint = SessionSummary.Analyse(f.Set()).Single(x => x.Segment.Id == "paint");
            Assert.Equal(2, paint.NotDelivered.Count);
            Assert.Equal(new[] { 1, 2 }, paint.Transports.ToArray());

            string text = SessionSummary.ToText(f.Set());
            Assert.Contains("not delivered: display.7seg failed via stream", text);
            Assert.Contains("not delivered: display.7seg short via writefile (5 of 8 bytes)", text);
            Assert.Contains("reports from transports 1, 2", text);
        }

        [Fact]
        public void Shows_the_answers_given()
        {
            var f = new TraceFixture()
                .Step(0, "look", "observe", human: true)
                .Mark(500, "step.end", new JObject
                {
                    ["id"] = "look", ["outcome"] = "answered",
                    ["answers"] = new JObject { ["rev"] = new JObject { ["answer"] = "Dark" }, ["screen"] = new JObject { ["answer"] = "Something else", ["note"] = "shows 2_2" } },
                })
                .Finish(600);
            string text = SessionSummary.ToText(f.Set());
            Assert.Contains("rev: Dark", text);
            Assert.Contains("screen: Something else — shows 2_2", text);
        }

        [Theory]
        [InlineData("col03", "FF0100", "led.rev", "blank")]
        [InlineData("col03", "FF0101F81F", "led.flag", null)]
        [InlineData("col03", "FF0102", "led.button-color", "blank")]
        [InlineData("col03", "FF050401", "itm.page", null)]
        [InlineData("col03", "FF050501", "itm.reset", "placeholders")]
        [InlineData("col03", "FF050200", "itm.mode", "off")]
        [InlineData("col03", "FF0801FF", "identity.enable", null)]
        [InlineData("col03", "0000DEFAAD", "srm.query", null)]
        [InlineData("col03", "FF00DEFAAD", "srm.query", null)]
        [InlineData("col01", "01F8090102000000", "display.7seg", "blank")]
        [InlineData("col01", "01F8090118020000", "display.ownership", null)]
        [InlineData("col01", "01F8090800000000", "legacy.rev", "blank")]
        [InlineData("col01", "01F8130100000000", "base.rev", null)]
        public void Classifies_reports_into_channels(string ch, string hex, string channel, string? label)
        {
            string padded = hex + new string('0', (ch == "col01" ? 16 : 128) - hex.Length);
            var r = new TraceRecord { Kind = "out", Ch = ch, Hex = padded };
            Assert.Equal(channel, ReportClassifier.Channel(r));
            Assert.Equal(label, ReportClassifier.Label(channel, padded));
        }
    }
}
