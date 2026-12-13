using System;
using System.Collections.Generic;
using System.Linq;
using FanaBridge.Core.Rumble;
using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device;
using SimHub.Plugins.Devices;

namespace FanaBridge.Rumble
{
    /// <summary>
    /// Hosts the device haptics part SimHub builds its own haptic devices
    /// from, with <see cref="FanatecRumbleDriver"/> as its motors.
    /// </summary>
    /// <remarks>
    /// SimHub composes that part into its own devices and forwards their
    /// calls to it; a FanaBridge device is not one of those, so this does the
    /// forwarding. The part is public but not a documented contract:
    /// <see cref="HapticsSupport"/> checks it is there before this class is
    /// ever touched, and a contract test pins what is used.
    ///
    /// The part builds its settings on the UI thread and waits for that, so
    /// nothing here may run under a FanaBridge lock.
    /// </remarks>
    internal sealed class FanatecHapticsHost : IFanatecHapticsHost
    {
        private readonly DeviceInstance _root;
        private readonly FanatecRumbleDriver _driver;
        private readonly StandardProtocolMotorsDeviceExtension _part;
        private readonly string _name;

        // The part has settings to speak for, and took all of them.
        private volatile bool _usable;
        private volatile bool _ended;
        private bool _captureFailureLogged;

        public FanatecHapticsHost(DeviceInstance root, FanatecRumbleDriver driver, string name)
        {
            _root = root ?? throw new ArgumentNullException(nameof(root));
            _driver = driver ?? throw new ArgumentNullException(nameof(driver));
            _name = name;

            // No frequency: these are plain rumble motors, driven by strength alone.
            _part = new StandardProtocolMotorsDeviceExtension(
                () => _driver, RumbleEncoder.MotorCount, hasFrequency: false, minimumFrequency: 0, maximumFrequency: 0);
            _part.SetRootInstance(root);

            // A composite device pushes its switch onto its parts. This one is
            // only updated while the device should run, so it is always on.
            _part.Enabled = true;
        }

        public void Apply(JToken stored, bool isDefault)
        {
            if (stored == null || stored.Type == JTokenType.Null)
            {
                LoadDefaults();
                return;
            }

            _usable = false;

            // Something this build cannot read as haptics settings. Defaults
            // would be saved over it, so it is left alone and nothing is driven.
            if (stored.Type != JTokenType.Object)
            {
                SimHub.Logging.Current.Warn(
                    "FanatecHapticsHost[" + _name + "]: the stored haptics settings are not in a form this " +
                    "version reads, so they are kept as they are and the motors stay off.");
                return;
            }

            try
            {
                _part.SetSettings(stored, isDefault);
                _usable = true;
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn(
                    "FanatecHapticsHost[" + _name + "]: the stored haptics settings could not be applied, " +
                    "so they are kept as they are and the motors stay off: " + ex.Message);
            }
        }

        public void LoadDefaults()
        {
            _usable = false;
            try
            {
                _part.LoadDefaultSettings();

                // Off until the user turns it on: SimHub's defaults would start
                // driving the motors as soon as a game runs. Muted is SimHub's
                // own switch for that, shown beside the gain slider.
                if (_part.GetSettings(false, false) is JObject defaults)
                {
                    defaults["IsMuted"] = true;
                    _part.SetSettings(defaults, true);
                }

                _usable = true;
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn(
                    "FanatecHapticsHost[" + _name + "]: the default haptics settings could not be loaded, " +
                    "so the motors stay off: " + ex.Message);
            }
        }

        public JToken Capture()
        {
            if (!_usable)
                return null;

            try
            {
                var settings = _part.GetSettings(false, false);
                _captureFailureLogged = false;
                return settings;
            }
            catch (Exception ex)
            {
                // The editor may be mid-edit on another thread. The stored copy
                // stays, and the next save asks again.
                if (!_captureFailureLogged)
                {
                    _captureFailureLogged = true;
                    SimHub.Logging.Current.Warn(
                        "FanatecHapticsHost[" + _name + "]: the haptics settings could not be read for saving; " +
                        "keeping the stored copy: " + ex.Message);
                }
                return null;
            }
        }

        public bool Update(PluginManager pluginManager, ref GameData data)
        {
            if (!_usable || _ended)
                return false;

            if (!ReferenceEquals(_part.DeviceDescriptor, _root.DeviceDescriptor))
                _part.DeviceDescriptor = _root.DeviceDescriptor;

            int before = _driver.AcceptedCount;
            _part.DataUpdate(pluginManager, ref data);
            return _driver.AcceptedCount != before;
        }

        public IEnumerable<DeviceSettingControl> SettingsControls()
        {
            if (!_usable)
                return Enumerable.Empty<DeviceSettingControl>();

            try
            {
                return _part.GetSettingsControls().ToList();
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn(
                    "FanatecHapticsHost[" + _name + "]: the haptics tabs could not be built: " + ex.Message);
                return Enumerable.Empty<DeviceSettingControl>();
            }
        }

        public IEnumerable<DynamicButtonAction> GetDynamicActions() =>
            _usable ? _part.GetDynamicButtonActions() : Enumerable.Empty<DynamicButtonAction>();

        public void End()
        {
            if (_ended)
                return;
            _ended = true;

            try
            {
                // Also takes the driver back out of SimHub's registry, which
                // the part put it in when it was built.
                _part.End();
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn(
                    "FanatecHapticsHost[" + _name + "]: ending haptics failed: " + ex.Message);
            }
        }
    }
}
