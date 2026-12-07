using FanaBridge.Updater;
using Xunit;

namespace FanaBridge.Tests.Updater
{
    public class ReleaseManifestTests
    {
        [Theory]
        [InlineData(@"{""minimumSimHubVersion"":""9.13.4""}", "9.13.4")]
        [InlineData(@"{ ""minimumSimHubVersion"": "" 9.14 "", ""somethingNew"": [1, 2] }", "9.14")]
        public void TryParse_ReadsTheMinimum(string json, string expected)
        {
            Assert.True(ReleaseManifest.TryParse(json, out string? minimum, out string? error));
            Assert.Equal(expected, minimum);
            Assert.Null(error);
        }

        [Theory]
        [InlineData("{}")]
        [InlineData(@"{""somethingNew"":true}")]
        public void TryParse_NoMinimum_SucceedsWithNull(string json)
        {
            Assert.True(ReleaseManifest.TryParse(json, out string? minimum, out string? error));
            Assert.Null(minimum);
            Assert.Null(error);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not json")]
        [InlineData("[]")]
        [InlineData(@"{""minimumSimHubVersion"":""latest""}")]
        [InlineData(@"{""minimumSimHubVersion"":""""}")]
        [InlineData(@"{""minimumSimHubVersion"":null}")]
        [InlineData(@"{""minimumSimHubVersion"":9}")]
        [InlineData(@"{""minimumSimHubVersion"":{""version"":""9.13.4""}}")]
        public void TryParse_Unusable_Fails(string? json)
        {
            Assert.False(ReleaseManifest.TryParse(json, out string? minimum, out string? error));
            Assert.Null(minimum);
            Assert.NotNull(error);
        }
    }
}
