using FanaBridge.Core.Devices;

namespace FanaBridge
{
    /// <summary>
    /// One consistent view of a <see cref="FanatecPlugin"/> generation and its
    /// captured <see cref="WheelbaseSnapshot"/>, taken once at a decision's entry
    /// point via <see cref="FanatecPlugin.CaptureView"/>. Everything the decision
    /// uses afterwards — encoders, wheelbase, settings, capabilities — is reached
    /// through this view so state never crosses cores.
    /// </summary>
    internal readonly struct PluginView
    {
        public FanatecPlugin Plugin { get; }
        public FanatecWheelbase Wheelbase { get; }
        public WheelbaseSnapshot Snapshot { get; }
        public bool IsDeviceConnected { get; }
        public bool IsTransportConnected { get; }

        public bool HasPlugin => Plugin != null;

        private PluginView(
            FanatecPlugin plugin,
            FanatecWheelbase wheelbase,
            WheelbaseSnapshot snapshot,
            bool isDeviceConnected,
            bool isTransportConnected)
        {
            Plugin = plugin;
            Wheelbase = wheelbase;
            Snapshot = snapshot;
            IsDeviceConnected = isDeviceConnected;
            IsTransportConnected = isTransportConnected;
        }

        internal static PluginView Capture(FanatecPlugin plugin)
        {
            if (plugin == null)
                return default;
            bool isDeviceConnected = plugin.IsDeviceConnected;
            var wheelbase = plugin.Wheelbase;
            // Sample live transport health before taking the snapshot from the
            // same core (matching main's read order until step 4), so a frame
            // cannot capture an old snapshot, pause across a reader fault and
            // reconnect, and then admit the old snapshot against the new session.
            bool isTransportConnected = wheelbase != null && wheelbase.IsConnected;
            var snapshot = wheelbase?.Snapshot;
            return new PluginView(plugin, wheelbase, snapshot, isDeviceConnected, isTransportConnected);
        }
    }
}
