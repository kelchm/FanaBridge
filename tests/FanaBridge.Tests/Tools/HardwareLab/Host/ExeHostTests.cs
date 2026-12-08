using System.IO;
using System.Linq;
using FanaBridge.HardwareLab.Host;
using FanaBridge.Lab.Scenarios;
using FanaBridge.Tests.Lab.Scenarios;
using Xunit;

namespace FanaBridge.Tests.Tools.HardwareLab.Host
{
    /// <summary>The developer exe is the host that can run everything.</summary>
    public class ExeHostTests
    {
        [Fact]
        public void The_exe_runs_every_software_action_the_scenario_format_allows()
        {
            var known = Scenario.StandaloneActions.Concat(Scenario.SimHubActions).Distinct().OrderBy(a => a);
            var host = new ExeHost(new LabOptions());
            Assert.Equal(known, host.Capabilities.SoftwareActions.OrderBy(a => a));
        }

        [Fact]
        public void The_exe_offers_both_scenario_modes()
        {
            var host = new ExeHost(new LabOptions());
            Assert.Equal(new[] { ScenarioMode.Standalone, ScenarioMode.SimHub }, host.Capabilities.Modes.OrderBy(m => m));
        }

        [Fact]
        public void The_names_the_scenario_format_allows_cannot_be_changed_by_a_caller()
        {
            foreach (var names in new[] { Scenario.SetOutputs, Scenario.BlankOutputs, Scenario.StandaloneActions, Scenario.SimHubActions })
                Assert.Throws<System.NotSupportedException>(() => ((System.Collections.Generic.IList<string>)names)[0] = "anything");
        }

        [Fact]
        public void The_exe_can_run_every_bundled_scenario()
        {
            var host = new ExeHost(new LabOptions());
            string dir = Path.Combine(ScenarioTests.RepoRoot(), "tools", "FanaBridge.HardwareLab", "Scenarios");
            foreach (var f in Directory.GetFiles(dir, "*.json"))
                Assert.Empty(host.Capabilities.Missing(Scenario.Load(f)));
        }

        [Fact]
        public void A_scenario_named_on_the_command_line_is_the_only_one_listed()
        {
            string file = Directory.GetFiles(Path.Combine(ScenarioTests.RepoRoot(), "tools", "FanaBridge.HardwareLab", "Scenarios"), "*.json").First();
            var host = new ExeHost(new LabOptions { ScenarioPath = file, Output = @"C:\sessions" });

            var entry = Assert.Single(host.Scenarios());
            Assert.Equal(file, entry.Scenario!.SourcePath);
            Assert.Equal(@"C:\sessions", host.SessionRoot);
            Assert.EndsWith("Sessions go to C:\\sessions.", host.StartNotice);
        }
    }
}
