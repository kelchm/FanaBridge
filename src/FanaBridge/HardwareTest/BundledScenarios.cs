#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using FanaBridge.Lab.Hosting;

namespace FanaBridge.HardwareTest
{
    /// <summary>
    /// The hardware test scenarios built into the plugin. They are the only
    /// ones it can run: a scenario can send raw reports, including ones that
    /// change settings a base keeps, so each is reviewed like code and nothing
    /// is read from a file, a setting or the network.
    ///
    /// Each is embedded from its file in tools/FanaBridge.HardwareLab/Scenarios
    /// (see FanaBridge.csproj), so the developer lab and the plugin run the
    /// same text.
    /// </summary>
    internal static class BundledScenarios
    {
        /// <summary>The manifest resource name every bundled scenario starts with.</summary>
        internal const string ResourcePrefix = "FanaBridge.HardwareTest.Scenarios.";

        /// <summary>The bundled scenarios, by file name, each parsed or with the reason it could not be.</summary>
        public static IReadOnlyList<ScenarioEntry> Load() => Load(typeof(BundledScenarios).Assembly);

        internal static IReadOnlyList<ScenarioEntry> Load(Assembly assembly)
        {
            var entries = new List<ScenarioEntry>();
            foreach (string resource in assembly.GetManifestResourceNames()
                         .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(n => n, StringComparer.Ordinal))
            {
                string name = resource.Substring(ResourcePrefix.Length);
                string text;
                using (var stream = assembly.GetManifestResourceStream(resource))
                {
                    if (stream == null) continue;
                    // The scenario is saved into the session folder as it is
                    // here, so a byte order mark is left out of the text.
                    using (var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true))
                        text = reader.ReadToEnd();
                }
                entries.Add(ScenarioEntry.FromText(name, text));
            }
            return entries;
        }
    }
}
