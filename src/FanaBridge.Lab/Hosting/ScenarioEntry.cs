using System;
using System.IO;
using System.Linq;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.Lab.Hosting
{
    /// <summary>
    /// One row of the scenario list: a scenario that loaded, or the name of
    /// one that did not and why.
    /// </summary>
    public sealed class ScenarioEntry
    {
        private ScenarioEntry(string name, Scenario? scenario, string? problem)
        {
            Name = name;
            Scenario = scenario;
            Problem = problem;
        }

        /// <summary>What to call it when it did not load: its file or resource name.</summary>
        public string Name { get; }

        /// <summary>The scenario, or null when it did not load.</summary>
        public Scenario? Scenario { get; }

        /// <summary>Why it did not load, or null.</summary>
        public string? Problem { get; }

        /// <summary>Loads a scenario file.</summary>
        public static ScenarioEntry FromFile(string path) =>
            Load(Path.GetFileName(path), () => Scenario.Load(path));

        /// <summary>Loads a scenario held as text, such as one built into the program.</summary>
        public static ScenarioEntry FromText(string name, string json) =>
            Load(name, () => Scenario.Parse(json));

        private static ScenarioEntry Load(string name, Func<Scenario> load)
        {
            try
            {
                return new ScenarioEntry(name, load(), null);
            }
            catch (Exception ex)
            {
                return new ScenarioEntry(name, null,
                    ex is ScenarioException se ? string.Join("\n", se.Errors.Take(5)) : ex.Message);
            }
        }
    }
}
