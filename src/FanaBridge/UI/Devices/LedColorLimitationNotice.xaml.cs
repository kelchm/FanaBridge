using System;
using System.Windows;
using System.Windows.Controls;
using FanaBridge.Core.Devices.Profiles;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// Explains, in the SimHub LEDs tab, the ways this wheel's LEDs cannot show
    /// the colors the picker offers.
    /// <para>
    /// This is presentation only. The colors are matched in the encoder, because
    /// they also arrive from gradients, the brightness slider and imported LED
    /// profiles — none of which pass through this UI, so constraining the picker
    /// would mislead without fixing anything.
    /// </para>
    /// </summary>
    public partial class LedColorLimitationNotice : UserControl
    {
        private readonly Func<WheelCapabilities> _resolveCaps;

        /// <param name="resolveCaps">
        /// Queried on construction, on visibility/load, and whenever the active
        /// plugin signals a state/capability change, so the notice tracks live
        /// profile switches and deletions while the LEDs tab is open.
        /// </param>
        public LedColorLimitationNotice(Func<WheelCapabilities> resolveCaps)
            : this(resolveCaps, null)
        {
        }

        internal LedColorLimitationNotice(
            Func<WheelCapabilities> resolveCaps,
            Func<FanatecPlugin> pluginResolver)
        {
            _resolveCaps = resolveCaps ?? throw new ArgumentNullException(nameof(resolveCaps));
            InitializeComponent();
            _ = new PluginStateWatcher(this, pluginResolver, Refresh);
            Refresh();
        }

        internal void Refresh()
        {
            WheelCapabilities caps;
            try
            {
                caps = _resolveCaps();
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("LedColorLimitationNotice: caps lookup failed: " + ex.Message);
                return;
            }

            var limitations = LedColorLimitation.ForCapabilities(caps);
            if (limitations.Count == 0)
            {
                listLimitations.ItemsSource = null;
                root.Visibility = Visibility.Collapsed;
                return;
            }

            listLimitations.ItemsSource = limitations;
            root.Visibility = Visibility.Visible;
        }
    }
}
