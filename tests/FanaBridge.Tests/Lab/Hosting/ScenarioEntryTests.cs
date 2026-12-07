using System;
using System.IO;
using FanaBridge.Lab.Hosting;
using Xunit;

namespace FanaBridge.Tests.Lab.Hosting
{
    /// <summary>The scenario list takes scenarios from files or from text, and keeps the ones that do not load.</summary>
    public class ScenarioEntryTests
    {
        private const string Valid = "{\"id\":\"t\",\"title\":\"From text\",\"mode\":\"standalone\",\"steps\":[{\"type\":\"wait\",\"ms\":1}]}";

        [Fact]
        public void A_scenario_from_text_loads_without_a_file_and_keeps_its_text()
        {
            var entry = ScenarioEntry.FromText("built-in.json", Valid);
            Assert.Equal("built-in.json", entry.Name);
            Assert.Null(entry.Problem);
            Assert.Equal("From text", entry.Scenario!.Title);
            Assert.Null(entry.Scenario.SourcePath);
            Assert.Equal(Valid, entry.Scenario.SourceText);
        }

        [Fact]
        public void A_scenario_from_a_file_remembers_the_file()
        {
            string path = Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, Valid);
            try
            {
                var entry = ScenarioEntry.FromFile(path);
                Assert.Equal(Path.GetFileName(path), entry.Name);
                Assert.Equal(path, entry.Scenario!.SourcePath);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void A_scenario_that_does_not_load_is_listed_with_its_first_problems()
        {
            var entry = ScenarioEntry.FromText("broken.json", "{\"id\":\"\",\"title\":\"\",\"mode\":\"standalone\",\"steps\":[]}");
            Assert.Null(entry.Scenario);
            Assert.Contains("needs an id", entry.Problem);
            Assert.Contains("has no steps", entry.Problem);

            var missing = ScenarioEntry.FromFile(Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N"), "nope.json"));
            Assert.Equal("nope.json", missing.Name);
            Assert.Null(missing.Scenario);
            Assert.False(string.IsNullOrEmpty(missing.Problem));
        }
    }
}
