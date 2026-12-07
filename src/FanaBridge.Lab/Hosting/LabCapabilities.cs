using System;
using System.Collections.Generic;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.Lab.Hosting
{
    /// <summary>
    /// What a host can run. Scenarios are the same files everywhere, but not
    /// every program can do every step: restarting SimHub, for one, cannot be
    /// done from inside it. A scenario is checked against this when it is
    /// listed and again when it starts, so it is refused up front instead of
    /// failing part-way through.
    /// </summary>
    public sealed class LabCapabilities
    {
        private readonly HashSet<string> _softwareActions;

        /// <param name="softwareActions">The software step actions this host runs (usbRestart, startSimHub, labDisconnect, …).</param>
        public LabCapabilities(IEnumerable<string> softwareActions)
        {
            _softwareActions = new HashSet<string>(softwareActions ?? throw new ArgumentNullException(nameof(softwareActions)), StringComparer.Ordinal);
        }

        /// <summary>The software step actions this host runs.</summary>
        public IReadOnlyCollection<string> SoftwareActions => _softwareActions;

        /// <summary>Why this host cannot run the scenario, one line per step it cannot run. Empty when it can.</summary>
        public IReadOnlyList<string> Missing(Scenario scenario)
        {
            if (scenario == null) throw new ArgumentNullException(nameof(scenario));
            var missing = new List<string>();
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
