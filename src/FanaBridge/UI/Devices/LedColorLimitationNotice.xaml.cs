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
        private readonly Func<FanatecPlugin> _pluginResolver;
        private FanatecPlugin _subscribedPlugin;
        private bool _isLoaded;
        private bool _watchingInstance;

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
            _pluginResolver = pluginResolver ?? (() => FanatecPlugin.Instance);
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            IsVisibleChanged += OnVisibleChanged;
            Refresh();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = true;
            if (!_watchingInstance)
            {
                FanatecPlugin.InstanceChanged += OnPluginInstanceChanged;
                _watchingInstance = true;
            }
            SyncSubscription();
            Refresh();
        }

        private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if ((bool)e.NewValue)
            {
                if (_isLoaded)
                    SyncSubscription();
                Refresh();
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = false;
            if (_watchingInstance)
            {
                FanatecPlugin.InstanceChanged -= OnPluginInstanceChanged;
                _watchingInstance = false;
            }
            Unsubscribe();
        }

        private void SyncSubscription()
        {
            FanatecPlugin current;
            try
            {
                current = _pluginResolver();
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("LedColorLimitationNotice: plugin lookup failed: " + ex.Message);
                return;
            }

            if (ReferenceEquals(current, _subscribedPlugin))
                return;

            Unsubscribe();
            if (current != null)
            {
                current.StateChanged += OnPluginStateChanged;
                _subscribedPlugin = current;
            }
        }

        private void Unsubscribe()
        {
            if (_subscribedPlugin == null)
                return;

            _subscribedPlugin.StateChanged -= OnPluginStateChanged;
            _subscribedPlugin = null;
        }

        private void OnPluginInstanceChanged()
        {
            if (Dispatcher.CheckAccess())
                ResyncIfLoaded();
            else
                Dispatcher.BeginInvoke(new Action(ResyncIfLoaded));
        }

        private void ResyncIfLoaded()
        {
            if (!_isLoaded)
                return;

            SyncSubscription();
            Refresh();
        }

        private void OnPluginStateChanged()
        {
            if (Dispatcher.CheckAccess())
                RefreshIfLoaded();
            else
                Dispatcher.BeginInvoke(new Action(RefreshIfLoaded));
        }

        private void RefreshIfLoaded()
        {
            if (!_isLoaded)
                return;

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
