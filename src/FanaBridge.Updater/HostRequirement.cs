#nullable enable
namespace FanaBridge.Updater
{
    /// <summary>Checks the running host's version against a minimum.</summary>
    public static class HostRequirement
    {
        /// <summary>
        /// True only when both versions parse and <paramref name="running"/> is the
        /// older one. An unknown version on either side never counts as unmet.
        /// </summary>
        public static bool IsUnmet(string? running, string? minimum)
            => UpdateVersion.TryParse(running, out UpdateVersion have)
                && UpdateVersion.TryParse(minimum, out UpdateVersion need)
                && have.CompareTo(need) < 0;
    }
}
