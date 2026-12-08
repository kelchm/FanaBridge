using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using FanaBridge.ControlMapper;
using SimHub.Plugins.OutputPlugins.ControlRemapper.Variants;
using Xunit;

namespace FanaBridge.Tests.Plugin.ControlMapper
{
    /// <summary>
    /// Covers <see cref="ControlMapperMembers"/>: the one list of SimHub member names
    /// the bridge looks up, and the check the artifact smoke test runs against a real
    /// SimHub build. Here it runs against the fakes, which keeps them in step with
    /// the list too.
    /// </summary>
    public class ControlMapperMembersTests
    {
        [Fact]
        public void Check_AgainstTheFakes_FindsEveryMember()
        {
            var report = ControlMapperMembers.Check(typeof(FakePluginManager));

            Assert.Empty(report.Missing);
        }

        [Fact]
        public void Check_LooksForEveryNameInTheList()
        {
            var listed = typeof(ControlMapperMembers)
                .GetFields(BindingFlags.NonPublic | BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                .Select(f => (string)f.GetRawConstantValue())
                .ToList();
            Assert.NotEmpty(listed);

            var looked = ControlMapperMembers.Check(typeof(FakePluginManager)).Checked
                .SelectMany(name => name.Split('/'))
                .ToList();

            Assert.Empty(listed.Except(looked));
        }

        [Fact]
        public void Check_PluginTypeNotInTheAssembly_NamesIt()
        {
            // typeof(string)'s assembly has no ControlMapperPlugin.
            var report = ControlMapperMembers.Check(typeof(string));

            string missing = Assert.Single(report.Missing);
            Assert.Contains(ControlMapperMembers.PluginTypeName, missing);
        }

        [Fact]
        public void Check_RenamedField_NamesItAndItsOwner()
        {
            var report = ControlMapperMembers.Check(typeof(FakePluginManager), typeof(PluginWithRenamedHelper));

            Assert.Contains(report.Missing, m =>
                m.Contains(typeof(WorkerWithRenamedHelper).FullName + ".variantHelper"));
            // Everything not behind the renamed field is still checked, and found.
            Assert.DoesNotContain(report.Missing, m => m.Contains("UpdateControllerList"));
            Assert.DoesNotContain(report.Missing, m => m.Contains("controlMapperPluginSettings"));
        }

        [Fact]
        public void Check_MissingFieldsAndMethods_AreAllNamed()
        {
            var report = ControlMapperMembers.Check(typeof(object), typeof(EmptyPlugin));

            Assert.Contains(report.Missing, m => m.Contains("GetPlugin<T>()"));
            Assert.Contains(report.Missing, m => m.Contains("remapperWorker"));
            Assert.Contains(report.Missing, m => m.Contains("controlMapperPluginSettings"));
        }

        [Fact]
        public void Check_PropertiesThatChangedShape_AreNamed()
        {
            var report = ControlMapperMembers.Check(typeof(FakePluginManager), typeof(PluginWithChangedSettings));

            Assert.Contains(report.Missing, m => m.Contains(".VendorID (Int32), now declared as System.Int64"));
            Assert.Contains(report.Missing, m => m.Contains(".CustomName cannot be written"));
            Assert.Contains(report.Missing, m => m.Contains(".Variant (String)") && !m.Contains("now declared"));
            Assert.Contains(report.Missing, m => m.Contains(".IsConnected or .Available"));
            Assert.Contains(report.Missing, m => m.Contains(".ControllerMapping"));
            Assert.Contains(report.Missing, m => m.Contains(".RecognizeIndiviualWheels"));
            Assert.Contains(report.Missing, m => m.Contains(".AvailableControllers is declared as")
                                                  && m.Contains("does not say what its elements are"));
        }

        [Fact]
        public void Check_MembersItCannotSeeInto_AreReportedNotPassed()
        {
            var report = ControlMapperMembers.Check(typeof(FakePluginManager), typeof(PluginWithOpaqueSettings));

            // An interface says nothing about the object the bridge will read from.
            Assert.Contains(report.Missing, m =>
                m.Contains(".ControllerDescription is declared as") && m.Contains("cannot be checked"));
            Assert.Contains(report.Missing, m =>
                m.Contains("WriteOnlyInputMap.HasRoleAssigned (Boolean), which can no longer be read"));
            Assert.Contains(report.Missing, m =>
                m.Contains("HidingInputMap.HasRoleAssigned (Boolean), now declared more than once"));
        }

        [Fact]
        public void Check_MethodsTheBridgeCouldNotCall_AreNamed()
        {
            var report = ControlMapperMembers.Check(typeof(ManagerForValueTypesOnly), typeof(PluginWithGenericUpdate));

            Assert.Contains(report.Missing, m => m.Contains("GetPlugin<T>() no longer accepts"));
            Assert.Contains(report.Missing, m => m.Contains(".UpdateControllerList() (no parameters)"));
        }

        [Fact]
        public void Check_LiveControllersCarryingOnlyIds_Pass()
        {
            var report = ControlMapperMembers.Check(typeof(FakePluginManager), typeof(PluginWithLeanLiveControllers));

            Assert.Empty(report.Missing);
        }

        [Fact]
        public void Check_ProviderListThatCannotHoldOurList_IsNamed()
        {
            var report = ControlMapperMembers.Check(typeof(FakePluginManager), typeof(PluginWithArrayProviders));

            Assert.Contains(report.Missing, m => m.Contains(".VariantProviders is declared as"));
        }

        [Fact]
        public void Bridge_LooksUpSimHubMembersOnlyThroughTheList()
        {
            // Everything beside the list itself.
            string folder = Path.Combine(RepoRoot(), "src", "FanaBridge", "ControlMapper");
            string source = string.Concat(Directory.GetFiles(folder, "*.cs")
                .Where(f => Path.GetFileName(f) != "ControlMapperMembers.cs")
                .Select(File.ReadAllText));
            Assert.Contains("class ControlMapperBridge", source);

            // No reflection lookup of its own, and no quoted name handed to a helper.
            Assert.DoesNotMatch(new Regex(@"\.Get(Runtime)?(Field|Property|Method|Member|Event)s?\s*\("), source);
            Assert.DoesNotMatch(
                new Regex(@"\b(GetProp|AsInt|AsString|HasAssigned)\s*\((?:[^()""]|\([^()]*\))*"""), source);
        }

        private static string RepoRoot()
        {
            for (string? dir = AppDomain.CurrentDomain.BaseDirectory; !string.IsNullOrEmpty(dir);
                dir = Path.GetDirectoryName(dir))
            {
                if (File.Exists(Path.Combine(dir, "FanaBridge.sln")))
                    return dir!;
            }
            throw new InvalidOperationException("Could not locate FanaBridge.sln.");
        }

        // ---- stand-ins for a Control Mapper whose members changed ----
#pragma warning disable CS0649, CS0169, CS0414, IDE0044, IDE0051 // read only through reflection

        private class EmptyPlugin
        {
        }

        private class PluginWithRenamedHelper
        {
            internal WorkerWithRenamedHelper remapperWorker = new WorkerWithRenamedHelper();
            public FakeSettings controlMapperPluginSettings = new FakeSettings();
        }

        private class WorkerWithRenamedHelper
        {
            internal FakeVariantHelper variantsHelper = new FakeVariantHelper();
            internal void UpdateControllerList() { }
        }

        private class PluginWithArrayProviders
        {
            internal WorkerWithArrayProviders remapperWorker = new WorkerWithArrayProviders();
            public FakeSettings controlMapperPluginSettings = new FakeSettings();
        }

        private class WorkerWithArrayProviders
        {
            internal HelperWithArrayProviders variantHelper = new HelperWithArrayProviders();
            internal void UpdateControllerList() { }
        }

        private class HelperWithArrayProviders
        {
            private IVariantProvider[]? VariantProviders;
        }

        private class PluginWithChangedSettings
        {
            internal FakeRemapperWorker remapperWorker = new FakeRemapperWorker();
            public ChangedSettings controlMapperPluginSettings = new ChangedSettings();
        }

        private class ChangedSettings
        {
            public System.Collections.IEnumerable? AvailableControllers { get; set; }
            public List<ChangedSourceMapping> ControllerMappings { get; } = new List<ChangedSourceMapping>();
            public bool RecognizeIndividualWheels { get; set; }
        }

        private class ChangedSourceMapping
        {
            public ChangedDescription? ControllerDescription { get; set; }
            public ChangedState? ControllerState { get; set; }
        }

        private class ChangedDescription
        {
            public long VendorID { get; set; }
            public int ProductId { get; set; }
            public string? ControllerName { get; set; }
            public string? CustomName => null;
        }

        private class ChangedState
        {
            public bool Connected { get; set; }
        }

        private class PluginWithOpaqueSettings
        {
            internal FakeRemapperWorker remapperWorker = new FakeRemapperWorker();
            public OpaqueSettings controlMapperPluginSettings = new OpaqueSettings();
        }

        private class OpaqueSettings
        {
            public List<IdsOnlyDescription> AvailableControllers { get; } = new List<IdsOnlyDescription>();
            public List<OpaqueSourceMapping> ControllerMappings { get; } = new List<OpaqueSourceMapping>();
            public bool RecognizeIndiviualWheels { get; set; }
        }

        private class OpaqueSourceMapping
        {
            public IDescription? ControllerDescription { get; set; }
            public FakeControllerState? ControllerState { get; set; }
            public MappingWithHiddenEntries? ControllerMapping { get; set; }
        }

        private interface IDescription
        {
            int VendorID { get; }
        }

        private class IdsOnlyDescription
        {
            public int VendorID { get; set; }
            public int ProductId { get; set; }
        }

        private class MappingWithHiddenEntries
        {
            public List<HidingInputMap> Buttons { get; } = new List<HidingInputMap>();
            public List<WriteOnlyInputMap> Axis { get; } = new List<WriteOnlyInputMap>();
        }

        private class HidingInputMap : FakeInputMap
        {
            public new int HasRoleAssigned { get; set; }
        }

        private class WriteOnlyInputMap
        {
            public bool HasRoleAssigned { set { } }
        }

        private class ManagerForValueTypesOnly
        {
            public T GetPlugin<T>() where T : struct => default;
        }

        private class PluginWithGenericUpdate
        {
            internal WorkerWithGenericUpdate remapperWorker = new WorkerWithGenericUpdate();
            public FakeSettings controlMapperPluginSettings = new FakeSettings();
        }

        private class WorkerWithGenericUpdate
        {
            internal FakeVariantHelper variantHelper = new FakeVariantHelper();
            internal void UpdateControllerList<T>() { }
        }

        private class PluginWithLeanLiveControllers
        {
            internal FakeRemapperWorker remapperWorker = new FakeRemapperWorker();
            public LeanSettings controlMapperPluginSettings = new LeanSettings();
        }

        private class LeanSettings
        {
            public List<IdsOnlyDescription> AvailableControllers { get; } = new List<IdsOnlyDescription>();
            public List<FakeControllerSourceMapping> ControllerMappings { get; } = new List<FakeControllerSourceMapping>();
            public bool RecognizeIndiviualWheels { get; set; }
        }
#pragma warning restore CS0649, CS0169, CS0414, IDE0044, IDE0051
    }
}
