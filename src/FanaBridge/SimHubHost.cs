using System;
using System.Runtime.CompilerServices;
using FanaBridge.Updater;
using SimHub.Plugins;

namespace FanaBridge
{
    /// <summary>The SimHub this plugin is running in.</summary>
    internal static class SimHubHost
    {
        private static readonly Lazy<string> RunningVersion = new Lazy<string>(ReadVersion);

        /// <summary>Running SimHub version, e.g. "9.13.4", or null when SimHub doesn't report one.</summary>
        public static string Version => RunningVersion.Value;

        /// <summary>True when SimHub is known to be older than this build supports.</summary>
        public static bool IsTooOld => HostRequirement.IsUnmet(Version, BuildIdentity.MinimumSimHubVersion);

        /// <summary>A beta reads as its release: "9.14.0b2" gives "9.14.0".</summary>
        internal static string Format(VersionParser version)
            => version == null ? null : version.Major + "." + version.Minor + "." + version.Revision;

        private static string ReadVersion()
        {
            try { return ReadReportedVersion(); }
            catch (Exception) { return null; }
        }

        // Kept out of line so a SimHub without this member fails inside the try above.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string ReadReportedVersion() => Format(Configuration.SimHubVersion);
    }
}
