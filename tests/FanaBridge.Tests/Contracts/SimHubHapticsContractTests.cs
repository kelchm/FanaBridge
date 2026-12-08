using System;
using BA63Driver;
using BA63Driver.Interfaces;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Rumble;
using FanaBridge.Tests.TestDoubles;
using Newtonsoft.Json.Linq;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device;
using SimHub.Plugins.Devices;
using Xunit;

namespace FanaBridge.Tests.Contracts
{
    /// <summary>
    /// The parts of SimHub that rim vibration is built on. They are public but
    /// not a documented contract, so a SimHub that moves them fails here, at the
    /// version the build pins, instead of in a user's device page.
    /// </summary>
    public class SimHubHapticsContractTests
    {
        [Fact]
        public void This_SimHub_has_what_the_haptics_host_looks_for()
        {
            Assert.Null(HapticsSupport.FindMissing());
            Assert.True(HapticsSupport.Available);
        }

        [Fact]
        public void The_names_looked_up_at_runtime_are_the_types_the_host_is_compiled_against()
        {
            Assert.Equal(HapticsSupport.PartTypeName, typeof(StandardProtocolMotorsDeviceExtension).FullName);
            Assert.Equal(HapticsSupport.DriverTypeName, typeof(IMotorsDriver).FullName);
            Assert.Equal(HapticsSupport.StatesTypeName, typeof(MotorStates).FullName);
        }

        [Fact]
        public void A_motor_state_is_a_gain_and_there_are_at_least_two_of_them()
        {
            var states = new MotorStates();

            Assert.True(states.States.Length >= 2);
            states.States[1] = new MotorState { Gain = 0.5 };
            Assert.Equal(0.5, states.States[1].Gain);
        }

        [Fact]
        public void The_haptics_part_is_a_device_part_that_takes_a_root_device()
        {
            Assert.True(typeof(CompositableDeviceInstance).IsAssignableFrom(typeof(StandardProtocolMotorsDeviceExtension)));
        }

        // The host is built with the device, which SimHub builds whether or not
        // anything is running, so it must not need SimHub until it is given settings.
        [Fact]
        public void The_host_builds_without_a_running_SimHub_and_keeps_quiet_until_it_has_settings()
        {
            var profile = WheelProfileStore.FindByWheelType("CSSWPORSCHE");
            Assert.NotNull(profile);
            var config = new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) };
            var root = new FanaBridge.Devices.FanatecWheelDeviceInstance(config, null, new FakeLedModuleHost(), new FakeHapticsHost());

            var host = new FanatecHapticsHost(root, new FanatecRumbleDriver(config, () => null), "test");

            Assert.Null(host.Capture());
            Assert.Empty(host.SettingsControls());
            Assert.Empty(host.GetDynamicActions());
            var data = new GameReaderCommon.GameData();
            Assert.False(host.Update(null, ref data));
            host.End();
            host.End();
        }

        // Without a running SimHub the part cannot build its settings. That must
        // leave the host silent rather than throw into the device's load.
        [Fact]
        public void Settings_the_part_cannot_take_leave_the_host_silent()
        {
            var profile = WheelProfileStore.FindByWheelType("CSSWPORSCHE");
            var config = new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) };
            var root = new FanaBridge.Devices.FanatecWheelDeviceInstance(config, null, new FakeLedModuleHost(), new FakeHapticsHost());
            var host = new FanatecHapticsHost(root, new FanatecRumbleDriver(config, () => null), "test");

            host.Apply(new JObject { ["IsMuted"] = false }, false);
            Assert.Null(host.Capture());
            host.Apply(new JArray(1, 2, 3), false);   // not a form it reads: no defaults over it
            Assert.Null(host.Capture());
            host.LoadDefaults();

            Assert.Null(host.Capture());
            host.End();
        }
    }
}
