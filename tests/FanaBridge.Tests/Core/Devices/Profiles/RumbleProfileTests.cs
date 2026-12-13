using System.Linq;
using FanaBridge.Core.Devices.Profiles;
using Newtonsoft.Json;
using Xunit;

namespace FanaBridge.Tests.Core.Devices.Profiles
{
    /// <summary>Which rims are offered vibration motors, and what a profile has to say for it.</summary>
    public class RumbleProfileTests
    {
        private static WheelCapabilities Caps(int? rumbleMotors)
        {
            string json = "{\"schemaVersion\":2,\"id\":\"X\",\"name\":\"X\",\"shortName\":\"X\",\"display\":\"none\"," +
                          (rumbleMotors == null ? "" : "\"rumbleMotors\":" + rumbleMotors + ",") + "\"leds\":[]}";
            return new WheelCapabilities(JsonConvert.DeserializeObject<WheelProfile>(json)!);
        }

        [Theory]
        [InlineData(null, 0)]
        [InlineData(0, 0)]
        [InlineData(1, 0)]   // the report addresses two motors; one is not a layout it knows
        [InlineData(2, 2)]
        [InlineData(5, 2)]
        public void A_profile_states_its_motors_and_none_is_the_default(int? stated, int count)
        {
            var caps = Caps(stated);

            Assert.Equal(count, caps.RumbleMotorCount);
            Assert.Equal(count > 0, caps.HasRumble);
        }

        [Fact]
        public void The_918_RSR_is_the_only_built_in_rim_offered_motors_so_far()
        {
            WheelProfileStore.EnsureLoaded();

            var withMotors = WheelProfileStore.GetAll()
                .Where(p => p.Source == ProfileSource.BuiltIn && p.RumbleMotors > 0)
                .Select(p => p.Id)
                .ToArray();

            Assert.Equal(new[] { "CSSWPORSCHE" }, withMotors);
        }

        [Fact]
        public void A_profile_without_motors_does_not_write_the_property()
        {
            var profile = new WheelProfile { Id = "X", Name = "X" };

            Assert.DoesNotContain("rumbleMotors", JsonConvert.SerializeObject(profile));
        }

        [Fact]
        public void Motors_coming_or_going_need_a_restart_because_the_tabs_are_built_with_the_device()
        {
            var with = Caps(2);
            var without = Caps(0);

            Assert.Equal("Vibration motors added", with.GetRestartReason(without));
            Assert.Equal("Vibration motors removed", without.GetRestartReason(with));
            Assert.Null(with.GetRestartReason(with));
        }
    }
}
