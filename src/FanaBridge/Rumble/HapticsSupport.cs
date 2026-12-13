using System;
using System.Linq;
using System.Runtime.CompilerServices;
using FanaBridge.Core.Devices.Profiles;
using SimHub.Plugins.Devices;

namespace FanaBridge.Rumble
{
    /// <summary>
    /// Decides whether a device gets SimHub's haptics, and builds the host.
    /// </summary>
    /// <remarks>
    /// The haptics part arrived in SimHub 9.12 and is not a documented
    /// contract. Naming it in a class that every device loads would stop every
    /// device loading on a SimHub without it, so it is looked up by name
    /// first, and the classes that name it are touched only when it is there.
    /// </remarks>
    internal static class HapticsSupport
    {
        /// <summary>The root a device's haptics settings are stored under.</summary>
        public const string SettingsRoot = "haptics";

        internal const string PartTypeName =
            "SimHub.Plugins.DataPlugins.ShakeItV3.Device.StandardProtocolMotorsDeviceExtension";
        internal const string DriverTypeName = "BA63Driver.Interfaces.IMotorsDriver";
        internal const string StatesTypeName = "BA63Driver.MotorStates";

        private static readonly Lazy<string> Missing = new Lazy<string>(FindMissing);
        private static int _missingLogged;

        /// <summary>Whether this SimHub has what the host is built on.</summary>
        public static bool Available => Missing.Value == null;

        /// <summary>
        /// The haptics host for a device: the real one when its profile has
        /// vibration motors and SimHub can host them, otherwise one that does
        /// nothing and leaves stored settings alone.
        /// </summary>
        public static IFanatecHapticsHost Create(
            DeviceInstance root, DeviceConfig config, Func<FanatecPlugin> pluginResolver)
        {
            if (!config.Capabilities.HasRumble)
                return new NoHapticsHost();

            if (!Available)
            {
                if (System.Threading.Interlocked.Exchange(ref _missingLogged, 1) == 0)
                {
                    SimHub.Logging.Current.Warn(
                        "FanaBridge: this SimHub cannot host device haptics (" + Missing.Value +
                        "), so the rim's vibration motors are not offered. SimHub 9.12 or later has it.");
                }
                return new NoHapticsHost();
            }

            try
            {
                return CreateHost(root, config, pluginResolver);
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn(
                    "FanaBridge: haptics could not be set up for " + config.Capabilities.Name + ": " + ex.Message);
                return new NoHapticsHost();
            }
        }

        // Kept out of line so the SimHub types are resolved only when this runs.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IFanatecHapticsHost CreateHost(
            DeviceInstance root, DeviceConfig config, Func<FanatecPlugin> pluginResolver)
        {
            return new FanatecHapticsHost(
                root, new FanatecRumbleDriver(config, pluginResolver), config.Capabilities.Name);
        }

        /// <summary>What the host needs that this SimHub lacks, or null.</summary>
        internal static string FindMissing()
        {
            try
            {
                var plugins = typeof(DeviceInstance).Assembly;
                var part = plugins.GetType(PartTypeName, throwOnError: false);
                if (part == null)
                    return "no " + PartTypeName;

                var drivers = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "BA63Driver")
                    ?? System.Reflection.Assembly.Load("BA63Driver");
                var driver = drivers.GetType(DriverTypeName, throwOnError: false);
                var states = drivers.GetType(StatesTypeName, throwOnError: false);
                if (driver == null || states == null)
                    return "no " + DriverTypeName;

                if (driver.GetMethod("SendMotors", new[] { states, typeof(bool) }) == null)
                    return "no SendMotors(MotorStates, bool)";

                var provider = typeof(Func<>).MakeGenericType(driver);
                if (part.GetConstructor(new[] { provider, typeof(int), typeof(bool), typeof(int), typeof(int) }) == null)
                    return "no constructor taking a motors driver";

                if (part.GetMethod("SetRootInstance", new[] { typeof(DeviceInstance) }) == null)
                    return "no SetRootInstance";

                return null;
            }
            catch (Exception ex)
            {
                return ex.GetType().Name + ": " + ex.Message;
            }
        }
    }
}
