using System.Linq;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Scenarios;
using Xunit;

namespace FanaBridge.Tests.Lab.Hosting
{
    /// <summary>A host says what it can run, and a scenario that needs more is refused before it starts.</summary>
    public class LabCapabilitiesTests
    {
        private static Scenario Parse(string steps, string mode = "standalone") =>
            Scenario.Parse("{\"id\":\"t\",\"title\":\"T\",\"mode\":\"" + mode + "\",\"steps\":" + steps + "}");

        private const string UsbAndReconnect = @"[
            {""type"":""instruct"",""id"":""a"",""text"":""Do A""},
            {""type"":""software"",""id"":""usb"",""action"":""usbRestart""},
            {""type"":""set"",""id"":""rev"",""output"":""revLeds"",""color"":""#FF0000"",""count"":9},
            {""type"":""software"",""id"":""off"",""action"":""labDisconnect""},
            {""type"":""software"",""id"":""on"",""action"":""labReconnect""}
        ]";

        [Fact]
        public void A_host_with_every_action_a_scenario_uses_can_run_it()
        {
            var host = new LabCapabilities(new[] { "usbRestart", "labDisconnect", "labReconnect" });
            Assert.Empty(host.Missing(Parse(UsbAndReconnect)));
        }

        [Fact]
        public void Each_step_a_host_cannot_run_is_named()
        {
            var host = new LabCapabilities(new[] { "labDisconnect" });
            var missing = host.Missing(Parse(UsbAndReconnect));

            Assert.Equal(2, missing.Count);
            Assert.Contains("Step 2 (usb)", missing[0]);
            Assert.Contains("usbRestart", missing[0]);
            Assert.Contains("Step 5 (on)", missing[1]);
            Assert.Contains("labReconnect", missing[1]);
        }

        [Fact]
        public void Steps_that_are_not_software_actions_run_on_any_host()
        {
            var nothing = new LabCapabilities(new string[0]);
            Assert.Empty(nothing.Missing(Parse(@"[
                {""type"":""instruct"",""text"":""t""},
                {""type"":""observe"",""questions"":[{""id"":""q"",""prompt"":""?"",""answers"":[""Yes"",""No""]}]},
                {""type"":""set"",""output"":""display"",""text"":""123""},
                {""type"":""blank"",""output"":""all""},
                {""type"":""wait"",""ms"":1},
                {""type"":""readIdentity""}
            ]")));
        }

        [Fact]
        public void A_SimHub_scenario_is_refused_by_a_host_that_cannot_start_SimHub()
        {
            var host = new LabCapabilities(new[] { "usbRestart", "usbDisable", "usbEnable", "labDisconnect", "labReconnect" });
            var missing = host.Missing(Parse(@"[{""type"":""software"",""id"":""go"",""action"":""restartSimHub""}]", mode: "simHub"));
            Assert.Single(missing);
            Assert.Contains("restartSimHub", missing.Single());
        }
    }
}
