using System;
using System.Windows;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// Keeps a control on a device's settings page in step with the plugin. Runs its callback on
    /// the control's own thread when the control is loaded or shown, and whenever the plugin's
    /// state changes while it is loaded. Follows the plugin across being disabled and enabled.
    /// </summary>
    internal sealed class PluginStateWatcher
    {
        private readonly FrameworkElement _owner;
        private readonly Func<FanatecPlugin> _pluginResolver;
        private readonly Action _changed;
        private FanatecPlugin _subscribedPlugin;
        private bool _isLoaded;
        private bool _watchingInstance;

        public PluginStateWatcher(FrameworkElement owner, Func<FanatecPlugin> pluginResolver, Action changed)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _pluginResolver = pluginResolver ?? (() => FanatecPlugin.Instance);
            _changed = changed ?? throw new ArgumentNullException(nameof(changed));
            owner.Loaded += OnLoaded;
            owner.Unloaded += OnUnloaded;
            owner.IsVisibleChanged += OnVisibleChanged;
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
            _changed();
        }

        private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if ((bool)e.NewValue)
            {
                if (_isLoaded)
                    SyncSubscription();
                _changed();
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
                SimHub.Logging.Current.Warn(_owner.GetType().Name + ": plugin lookup failed: " + ex.Message);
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

        private void OnPluginInstanceChanged() => OnOwnerThread(() =>
        {
            SyncSubscription();
            _changed();
        });

        private void OnPluginStateChanged() => OnOwnerThread(_changed);

        // The control can be unloaded before a queued call runs.
        private void OnOwnerThread(Action action)
        {
            void IfLoaded()
            {
                if (_isLoaded)
                    action();
            }

            if (_owner.Dispatcher.CheckAccess())
                IfLoaded();
            else
                _owner.Dispatcher.BeginInvoke(new Action(IfLoaded));
        }
    }
}
