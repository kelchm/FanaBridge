using FanaBridge.Updater;
using Xunit;

namespace FanaBridge.Tests.Updater
{
    public class HostRequirementTests
    {
        [Theory]
        [InlineData("9.13.3", "9.13.4")]
        [InlineData("9.12.9", "9.13")]
        [InlineData("9.13", "9.13.1")]
        public void IsUnmet_WhenRunningIsOlder(string running, string minimum)
        {
            Assert.True(HostRequirement.IsUnmet(running, minimum));
        }

        [Theory]
        [InlineData("9.13.4", "9.13.4")]
        [InlineData("9.13", "9.13.0")]
        [InlineData("9.13.11", "9.13.4")]
        [InlineData("10.0.0", "9.13.4")]
        public void IsMet_WhenRunningIsSameOrNewer(string running, string minimum)
        {
            Assert.False(HostRequirement.IsUnmet(running, minimum));
        }

        [Theory]
        [InlineData(null, "9.13.4")]
        [InlineData("9.13.3", null)]
        [InlineData("", "9.13.4")]
        [InlineData("not a version", "9.13.4")]
        [InlineData("9.13.3", "not a version")]
        public void IsMet_WhenEitherVersionIsUnknown(string? running, string? minimum)
        {
            Assert.False(HostRequirement.IsUnmet(running, minimum));
        }
    }
}
