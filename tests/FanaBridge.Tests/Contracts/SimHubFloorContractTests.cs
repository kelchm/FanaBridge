using System;
using System.IO;
using System.Reflection;
using FanaBridge.Updater;
using Xunit;

namespace FanaBridge.Tests.Contracts
{
    /// <summary>
    /// <c>.simhub-min-version</c> is the one place the oldest supported SimHub
    /// is recorded; these keep the build and the README in step with it.
    /// </summary>
    public class SimHubFloorContractTests
    {
        // At most three parts: the running SimHub version is reported as major.minor.revision.
        [Fact]
        public void FloorFile_IsAVersionTheUpdaterCanRead()
        {
            Assert.Matches(@"^[0-9]{1,9}(\.[0-9]{1,9}){1,2}$", ReadFloor());
            Assert.True(UpdateVersion.TryParse(ReadFloor(), out _));
        }

        [Fact]
        public void Build_EmbedsTheFloor()
        {
            Assert.Equal(ReadFloor(), BuildIdentity.MinimumSimHubVersion);
        }

        [Fact]
        public void Readme_StatesTheFloor()
        {
            string readme = File.ReadAllText(Path.Combine(FindRepoRoot(), "README.md"));
            Assert.Contains(ReadFloor() + " or later", readme);
        }

        private static string ReadFloor()
            => File.ReadAllText(Path.Combine(FindRepoRoot(), ".simhub-min-version")).Trim();

        private static string FindRepoRoot()
        {
            foreach (string? start in new[]
            {
                Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location),
                AppDomain.CurrentDomain.BaseDirectory,
                Environment.CurrentDirectory,
            })
            {
                for (string? dir = start; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
                {
                    if (File.Exists(Path.Combine(dir, "FanaBridge.sln"))) return dir!;
                }
            }
            throw new InvalidOperationException(
                "Could not locate FanaBridge.sln. Run tests from a checkout of the repo.");
        }
    }
}
