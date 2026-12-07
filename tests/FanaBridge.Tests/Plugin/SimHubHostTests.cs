using SimHub.Plugins;
using Xunit;

namespace FanaBridge.Tests.Plugin
{
    public class SimHubHostTests
    {
        [Theory]
        [InlineData("9.13.4", "9.13.4")]
        [InlineData("9.13.11", "9.13.11")]
        [InlineData("10.0.0", "10.0.0")]
        [InlineData("9.14.0b2", "9.14.0")]
        public void Format_ReadsSimHubsVersionParts(string simHubVersion, string expected)
        {
            Assert.Equal(expected, SimHubHost.Format(new VersionParser(simHubVersion)));
        }

        [Fact]
        public void Format_NullWhenSimHubReportsNothing()
        {
            Assert.Null(SimHubHost.Format(null));
        }

        [Fact]
        public void Version_NullOutsideSimHub()
        {
            // Nothing sets SimHub's version in the test process.
            Assert.Null(SimHubHost.Version);
            Assert.False(SimHubHost.IsTooOld);
        }
    }
}
