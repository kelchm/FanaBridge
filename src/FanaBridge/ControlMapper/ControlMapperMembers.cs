using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SimHub.Plugins.OutputPlugins.ControlRemapper.Variants;

namespace FanaBridge.ControlMapper
{
    /// <summary>
    /// Every SimHub Control Mapper member FanaBridge looks up by name at runtime, and
    /// the lookups themselves. <see cref="ControlMapperBridge"/> names a member only
    /// through this class, and the artifact smoke test runs <see cref="Check(Type)"/>
    /// against the SimHub build under test, so a renamed member fails that build
    /// instead of disabling the integration on users' machines.
    /// </summary>
    internal static class ControlMapperMembers
    {
        private const BindingFlags PublicInstance = BindingFlags.Public | BindingFlags.Instance;
        private const BindingFlags NonPublicInstance = BindingFlags.NonPublic | BindingFlags.Instance;

        // The plugin, its worker and the provider list.
        internal const string PluginTypeName = "SimHub.Plugins.OutputPlugins.ControlRemapper.ControlMapperPlugin";
        internal const string GetPlugin = "GetPlugin";
        internal const string RemapperWorker = "remapperWorker";
        internal const string VariantHelper = "variantHelper";
        internal const string VariantProviders = "VariantProviders";
        internal const string UpdateControllerList = "UpdateControllerList";
        internal const string PluginSettings = "controlMapperPluginSettings";

        // The plugin's settings. "Indiviual" is SimHub's spelling.
        internal const string ControllerMappings = "ControllerMappings";
        internal const string AvailableControllers = "AvailableControllers";
        internal const string RecognizeIndividualWheels = "RecognizeIndiviualWheels";

        // One configured source controller.
        internal const string ControllerDescription = "ControllerDescription";
        internal const string ControllerState = "ControllerState";
        internal const string ControllerMapping = "ControllerMapping";

        // A controller's description.
        internal const string VendorId = "VendorID";
        internal const string ProductId = "ProductId";
        internal const string ControllerName = "ControllerName";
        internal const string CustomName = "CustomName";
        internal const string Variant = "Variant";

        // A controller's live state; the bridge reads whichever of the two exists.
        internal const string IsConnected = "IsConnected";
        internal const string Available = "Available";

        // A controller's mapped inputs.
        internal const string Buttons = "Buttons";
        internal const string Axis = "Axis";
        internal const string HasRoleAssigned = "HasRoleAssigned";

        // ---- lookups, shared by the bridge and the check ----

        internal static Type PluginType(Assembly simHubPlugins)
            => simHubPlugins.GetType(PluginTypeName, throwOnError: false);

        /// <summary>The open generic <c>PluginManager.GetPlugin&lt;T&gt;()</c>.</summary>
        internal static MethodInfo GetPluginMethod(Type pluginManager)
            => pluginManager.GetMethods(PublicInstance)
                .FirstOrDefault(m => m.Name == GetPlugin
                                  && m.IsGenericMethodDefinition
                                  && m.GetParameters().Length == 0
                                  && m.GetGenericArguments().Length == 1);

        internal static FieldInfo RemapperWorkerField(Type plugin)
            => plugin.GetField(RemapperWorker, NonPublicInstance);

        internal static FieldInfo VariantHelperField(Type remapperWorker)
            => remapperWorker.GetField(VariantHelper, NonPublicInstance);

        internal static FieldInfo VariantProvidersField(Type variantHelper)
            => variantHelper.GetField(VariantProviders, NonPublicInstance);

        internal static MethodInfo UpdateControllerListMethod(Type remapperWorker)
        {
            MethodInfo method = remapperWorker.GetMethod(UpdateControllerList,
                PublicInstance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return method != null && !method.IsGenericMethodDefinition ? method : null;
        }

        internal static FieldInfo PluginSettingsField(Type plugin)
            => plugin.GetField(PluginSettings, PublicInstance);

        internal static PropertyInfo Property(Type owner, string name)
            => owner.GetProperty(name, PublicInstance);

        // ---- the check ----

        /// <summary>What <see cref="Check(Type)"/> found.</summary>
        internal sealed class Report
        {
            private readonly List<string> _checked = new List<string>();
            private readonly List<string> _missing = new List<string>();

            /// <summary>The names looked for, found or not.</summary>
            public IReadOnlyList<string> Checked => _checked;

            /// <summary>One line per member that is missing or no longer the shape the
            /// bridge relies on, each naming the member.</summary>
            public IReadOnlyList<string> Missing => _missing;

            internal T Require<T>(string name, T found, string description) where T : class
            {
                _checked.Add(name);
                if (found == null) _missing.Add(description);
                return found;
            }

            internal void Fail(string description) => _missing.Add(description);
        }

        /// <summary>
        /// Looks up every member above against <paramref name="pluginManager"/>'s
        /// assembly, reaching each type through the declared type of the member before
        /// it, so nothing has to be running.
        /// </summary>
        /// <remarks>
        /// This checks names, kinds and declared types. What SimHub does with the
        /// members needs a running SimHub: which monitor guards the provider list, the
        /// order providers are asked in, and that re-listing controllers leaves
        /// <c>CustomName</c> alone.
        /// </remarks>
        internal static Report Check(Type pluginManager)
        {
            var report = new Report();
            Type plugin = report.Require(PluginTypeName, PluginType(pluginManager.Assembly),
                "type " + PluginTypeName + " in " + pluginManager.Assembly.GetName().Name);
            if (plugin != null)
                Check(pluginManager, plugin, report);
            return report;
        }

        /// <summary>Test seam: checks a stand-in for the plugin type.</summary>
        internal static Report Check(Type pluginManager, Type plugin)
        {
            var report = new Report();
            Check(pluginManager, plugin, report);
            return report;
        }

        private static void Check(Type pluginManager, Type plugin, Report report)
        {
            MethodInfo getPlugin = report.Require(GetPlugin, GetPluginMethod(pluginManager),
                "method " + pluginManager.FullName + "." + GetPlugin + "<T>() (public, no parameters)");
            if (getPlugin != null && !Closes(getPlugin, plugin))
                report.Fail("method " + pluginManager.FullName + "." + GetPlugin + "<T>() no longer accepts "
                    + plugin.FullName + " as T");

            FieldInfo workerField = report.Require(RemapperWorker, RemapperWorkerField(plugin),
                "field " + plugin.FullName + "." + RemapperWorker + " (non-public)");
            Type worker = workerField == null ? null
                : Holder(report, workerField.FieldType, plugin.FullName + "." + RemapperWorker);
            if (worker != null)
            {
                report.Require(UpdateControllerList, UpdateControllerListMethod(worker),
                    "method " + worker.FullName + "." + UpdateControllerList + "() (no parameters)");

                FieldInfo helperField = report.Require(VariantHelper, VariantHelperField(worker),
                    "field " + worker.FullName + "." + VariantHelper + " (non-public)");
                Type helper = helperField == null ? null
                    : Holder(report, helperField.FieldType, worker.FullName + "." + VariantHelper);
                FieldInfo providers = helper == null ? null : report.Require(
                    VariantProviders, VariantProvidersField(helper),
                    "field " + helper.FullName + "." + VariantProviders + " (non-public)");
                // The bridge stores a List<IVariantProvider> in it.
                if (providers != null && !providers.FieldType.IsAssignableFrom(typeof(List<IVariantProvider>)))
                    report.Fail("field " + helper.FullName + "." + VariantProviders
                        + " is declared as " + providers.FieldType + ", which cannot hold a List<IVariantProvider>");
            }

            FieldInfo settingsField = report.Require(PluginSettings, PluginSettingsField(plugin),
                "field " + plugin.FullName + "." + PluginSettings + " (public)");
            Type settings = settingsField == null ? null
                : Holder(report, settingsField.FieldType, plugin.FullName + "." + PluginSettings);
            if (settings == null) return;

            RequireProperty(report, settings, RecognizeIndividualWheels, typeof(bool));
            // Of a live controller the bridge reads only the ids.
            Type available = RequireElements(report, settings, AvailableControllers);
            if (available != null) CheckIds(report, available);
            Type source = RequireElements(report, settings, ControllerMappings);
            if (source == null) return;

            Type description = RequireHolder(report, source, ControllerDescription);
            if (description != null) CheckDescription(report, description);

            Type state = RequireHolder(report, source, ControllerState);
            if (state != null)
            {
                report.Require(IsConnected + "/" + Available,
                    BoolProperty(state, IsConnected) ?? BoolProperty(state, Available),
                    "property " + state.FullName + "." + IsConnected + " or ." + Available + " (bool)");
            }

            Type mapping = RequireHolder(report, source, ControllerMapping);
            if (mapping != null)
            {
                foreach (string inputs in new[] { Buttons, Axis })
                {
                    Type entry = RequireElements(report, mapping, inputs);
                    if (entry != null) RequireProperty(report, entry, HasRoleAssigned, typeof(bool));
                }
            }
        }

        private static void CheckIds(Report report, Type description)
        {
            RequireProperty(report, description, VendorId, typeof(int));
            RequireProperty(report, description, ProductId, typeof(int));
        }

        private static void CheckDescription(Report report, Type description)
        {
            CheckIds(report, description);
            RequireProperty(report, description, ControllerName, typeof(string));
            RequireProperty(report, description, Variant, typeof(string));
            PropertyInfo customName = RequireProperty(report, description, CustomName, typeof(string));
            if (customName != null && !customName.CanWrite)
                report.Fail("property " + description.FullName + "." + CustomName + " cannot be written");
        }

        /// <summary>A public property that can be read, of <paramref name="type"/> when one
        /// is given. Reports it and returns null otherwise.</summary>
        private static PropertyInfo RequireProperty(Report report, Type owner, string name, Type type)
        {
            string description = "property " + owner.FullName + "." + name
                + (type == null ? "" : " (" + type.Name + ")");
            PropertyInfo property = null;
            string problem = null;
            try { property = Property(owner, name); }
            catch (AmbiguousMatchException) { problem = ", now declared more than once"; }

            if (property != null)
            {
                if (property.GetGetMethod() == null || property.GetIndexParameters().Length != 0)
                    problem = ", which can no longer be read as a plain property";
                else if (type != null && property.PropertyType != type)
                    problem = ", now declared as " + property.PropertyType;
            }
            return report.Require(name, problem == null ? property : null, description + problem);
        }

        /// <summary>A property whose value the bridge reads members from; returns its type.</summary>
        private static Type RequireHolder(Report report, Type owner, string name)
        {
            PropertyInfo property = RequireProperty(report, owner, name, null);
            return property == null ? null : Holder(report, property.PropertyType, owner.FullName + "." + name);
        }

        /// <summary>
        /// The bridge reads members off the object a member holds, and the check can only
        /// see the declared type. An interface or <c>object</c> says nothing about what
        /// that object will be, so it is reported instead of passed.
        /// </summary>
        private static Type Holder(Report report, Type declared, string member)
        {
            if (!declared.IsInterface && declared != typeof(object)) return declared;
            report.Fail(member + " is declared as " + declared
                + ", so the members of what it holds cannot be checked without a running SimHub");
            return null;
        }

        private static bool Closes(MethodInfo openGeneric, Type argument)
        {
            try { return openGeneric.MakeGenericMethod(argument) != null; }
            catch (ArgumentException) { return false; }
        }

        /// <summary>A public collection property; returns the declared type of its elements.</summary>
        private static Type RequireElements(Report report, Type owner, string name)
        {
            Type collection = RequireProperty(report, owner, name, null)?.PropertyType;
            if (collection == null) return null;
            Type element = new[] { collection }.Concat(collection.GetInterfaces())
                .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                .Select(i => i.GetGenericArguments()[0])
                .FirstOrDefault();
            if (element == null)
            {
                report.Fail("property " + owner.FullName + "." + name + " is declared as " + collection
                    + ", which does not say what its elements are, so their members cannot be checked");
                return null;
            }
            return Holder(report, element, "an element of " + owner.FullName + "." + name);
        }

        private static PropertyInfo BoolProperty(Type owner, string name)
        {
            PropertyInfo property = Property(owner, name);
            return property != null && property.PropertyType == typeof(bool) && property.GetGetMethod() != null
                ? property
                : null;
        }
    }
}
