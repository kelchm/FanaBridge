using System;
using System.Collections.Generic;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.Lab.Hosting
{
    /// <summary>
    /// What a host can run. Scenarios are the same files everywhere, but not
    /// every program can run every one: a scenario's mode says who drives the
    /// base, and a host offers only the modes it can set up; and not every
    /// program can do every step, since restarting SimHub, for one, cannot be
    /// done from inside it. A scenario is checked against this when it is
    /// listed and again when it starts, so it is refused up front instead of
    /// failing part-way through.
    /// </summary>
    public sealed class LabCapabilities
    {
        private readonly HashSet<ScenarioMode> _modes;
        private readonly HashSet<string> _softwareActions;

        /// <param name="modes">The scenario modes this host offers.</param>
        /// <param name="softwareActions">The software step actions this host runs (usbRestart, startSimHub, labDisconnect, …).</param>
        public LabCapabilities(IEnumerable<ScenarioMode> modes, IEnumerable<string> softwareActions)
        {
            _modes = new HashSet<ScenarioMode>(modes ?? throw new ArgumentNullException(nameof(modes)));
            _softwareActions = new HashSet<string>(softwareActions ?? throw new ArgumentNullException(nameof(softwareActions)), StringComparer.Ordinal);
        }

        /// <summary>The scenario modes this host offers.</summary>
        public IReadOnlyCollection<ScenarioMode> Modes => _modes;

        /// <summary>The software step actions this host runs.</summary>
        public IReadOnlyCollection<string> SoftwareActions => _softwareActions;

        /// <summary>
        /// Why this host cannot run the scenario: a line for its mode when the
        /// host does not offer it, then one line per step it cannot run. Empty
        /// when it can.
        /// </summary>
        public IReadOnlyList<string> Missing(Scenario scenario)
        {
            if (scenario == null) throw new ArgumentNullException(nameof(scenario));
            var missing = new List<string>();
            if (!_modes.Contains(scenario.Mode))
                missing.Add(scenario.Mode + " mode scenarios cannot be run from here.");
            for (int i = 0; i < scenario.Steps.Count; i++)
            {
                var s = scenario.Steps[i];
                if (s.Type == StepType.Software && !_softwareActions.Contains(s.Action ?? ""))
                    missing.Add("Step " + (i + 1) + " (" + s.Id + "): the " + s.Action + " action cannot be run from here.");
            }
            return missing;
        }
    }
}
