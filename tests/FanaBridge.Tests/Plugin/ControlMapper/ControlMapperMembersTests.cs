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
            Assert.Contains(report.Missing, m => m.Contains(".AvailableControllers is declared as"));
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
            string source = File.ReadAllText(Path.Combine(
                RepoRoot(), "src", "FanaBridge", "ControlMapper", "ControlMapperBridge.cs"));

            // No reflection lookup of its own, and no quoted name handed to a helper.
            Assert.DoesNotMatch(new Regex(@"\.Get(Field|Property|Method|Member)s?\("), source);
            Assert.DoesNotMatch(QuotedMemberLookup, source);
        }

        private static readonly Regex QuotedMemberLookup =
            new Regex(@"\b(GetProp|AsInt|AsString|HasAssigned|Property)\s*\((?:[^()""]|\([^()]*\))*""");

        [Fact]
        public void QuotedMemberLookup_CatchesLiteralPassedToProperty()
        {
            Assert.Matches(QuotedMemberLookup, @"ControlMapperMembers.Property(desc.GetType(), ""CustomName"")");
            Assert.DoesNotMatch(QuotedMemberLookup,
                "ControlMapperMembers.Property(desc.GetType(), ControlMapperMembers.CustomName)");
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
#pragma warning restore CS0649, CS0169, CS0414, IDE0044, IDE0051
    }
}
