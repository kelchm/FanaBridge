using System;
using FanaBridge.Logging;
using Xunit;

namespace FanaBridge.Tests.Plugin.Logging
{
    public class LastResortLogTests
    {
        [Fact]
        public void Error_FindsSimHubsLogger()
        {
            // It is looked up by name, so nothing else notices when that changes.
            Assert.True(LastResortLog.Error("test"));
            Assert.True(LastResortLog.Error("test", new InvalidOperationException()));
        }
    }
}
