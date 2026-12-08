using System;
using System.Threading;
using BA63Driver;
using BA63Driver.Interfaces;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Rumble;
using FanaBridge.Devices;

namespace FanaBridge.Rumble
{
    /// <summary>
    /// What SimHub's haptics hands motor levels to: maps the first two motors
    /// onto the rim's vibration motors through the shared
    /// <see cref="RumbleEncoder"/>.
    /// </summary>
    /// <remarks>
    /// Holds no encoder. Every call resolves the plugin that is published
    /// now, so a level can never go to a transport from an earlier plugin
    /// generation (issue #37). It writes only while this device's wheel is the
    /// one attached: the encoder belongs to the base, and another device's
    /// driver must not stop motors it is not driving.
    /// </remarks>
    internal sealed class FanatecRumbleDriver : IMotorsDriver
    {
        private readonly DeviceConfig _config;
        private readonly Func<FanatecPlugin> _plugin;
        private int _feeds;

        public FanatecRumbleDriver(DeviceConfig config, Func<FanatecPlugin> pluginResolver)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _plugin = pluginResolver ?? throw new ArgumentNullException(nameof(pluginResolver));
        }

        /// <summary>How many times SimHub has handed over levels.</summary>
        public int FeedCount => Volatile.Read(ref _feeds);

        public bool IsConnected
        {
            get
            {
                var plugin = _plugin();
                return plugin?.Rumble != null && FanatecWheelDeviceInstance.IsAttached(plugin, _config);
            }
        }

        public string SerialNumber => null;

        public string FirmwareVersion => null;

        public bool SendMotors(MotorStates states, bool forceRefresh)
        {
            Interlocked.Increment(ref _feeds);

            var plugin = _plugin();
            var rumble = plugin?.Rumble;
            if (rumble == null || !FanatecWheelDeviceInstance.IsAttached(plugin, _config))
                return false;

            // The wizard owns the wheel while it probes, and a profile override
            // can take the motors away without the restart that removes the tabs.
            if (plugin.WizardActive || !plugin.ResolveCapsFor(_config).HasRumble)
                return rumble.Stop();

            var motors = states?.States;
            return rumble.Set(Level(motors, 0), Level(motors, 1));
        }

        public void Clear()
        {
            var plugin = _plugin();
            if (plugin?.Rumble != null && FanatecWheelDeviceInstance.IsAttached(plugin, _config))
                plugin.Rumble.Stop();
        }

        // The encoder is the plugin's, not this driver's.
        public void Dispose() { }

        /// <summary>
        /// SimHub's gain runs from 0 to 1 and dithers from frame to frame.
        /// Whole percent steps keep that off the wire.
        /// </summary>
        internal static byte Level(MotorState[] motors, int index)
        {
            if (motors == null || index >= motors.Length)
                return 0;

            double gain = motors[index].Gain;
            if (double.IsNaN(gain) || gain <= 0)
                return 0;

            return RumbleEncoder.LevelFromPercent((int)Math.Round(Math.Min(gain, 1.0) * 100));
        }
    }
}
