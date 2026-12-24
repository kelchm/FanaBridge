using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Resources;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace FanaBridge.ArtifactSmoke
{
    /// <summary>
    /// Contract check for the merged plugin artifact (#104). Loads the exact
    /// ILRepack output in this process, reaching it only through reflection, and
    /// checks what the merge can break but the unit suite (which runs against
    /// the separate development assemblies) cannot see: the plugin entry type,
    /// the embedded wheel profiles, the WPF resource keys, WPF construction of
    /// the plugin's controls, and the hardware test window, whose XAML comes
    /// from a merged-in assembly. It also checks the SimHub assemblies it is
    /// run with for the Control Mapper members the plugin looks up by name,
    /// which neither the build nor the unit suite touches. Exit code is the
    /// number of failed checks. In references-only mode, 1 means missing
    /// references and 2 means the check could not run.
    ///
    /// Usage: FanaBridge.ArtifactSmoke.exe &lt;merged FanaBridge.dll&gt; [SimHub dir] [--references-only]
    /// </summary>
    internal static class Program
    {
        private static readonly List<string> Failures = new List<string>();
        private static readonly List<string> UnmergedRequests = new List<string>();
        private static Assembly? _plugin;
        private static string _simHubDir = "";

        [STAThread]
        private static int Main(string[] args)
        {
            bool referencesOnly = args.Contains("--references-only");
            args = args.Where(a => a != "--references-only").ToArray();
            if (args.Length < 1 || args.Length > 2)
            {
                Console.Error.WriteLine("Usage: FanaBridge.ArtifactSmoke.exe <merged FanaBridge.dll> [SimHub dir] [--references-only]");
                return 2;
            }

            string merged = Path.GetFullPath(args[0]);
            _simHubDir = args.Length > 1 ? args[1] : Metadata("SimHubDir");
            Console.WriteLine("Merged artifact: " + merged);
            Console.WriteLine("SimHub assemblies: " + _simHubDir);
            if (!File.Exists(merged))
            {
                Console.Error.WriteLine("Merged artifact not found. Build with -p:MergePlugin=true first.");
                return 2;
            }
            if (string.IsNullOrWhiteSpace(_simHubDir) || !File.Exists(Path.Combine(_simHubDir, "SimHub.Plugins.dll")))
            {
                Console.Error.WriteLine("SimHub assemblies not found in '" + _simHubDir +
                                        "'. Pass the SimHub install directory as the second argument.");
                return 2;
            }

            AppDomain.CurrentDomain.AssemblyResolve += Resolve;

            // A release has its own profiles, resources and internal API. Don't
            // run today's smoke checks against it or invoke any of its code.
            if (referencesOnly)
                return CheckReferences(merged);

            Check("Merged assembly", () => LoadMerged(merged));
            if (_plugin != null)
            {
                Check("Library versions", CheckLibraryVersions);
                Check("Plugin entry type", CheckPluginEntry);
                Check("Control Mapper members", CheckControlMapperMembers);
                Check("Built-in wheel profiles", CheckProfiles);
                Check("WPF resource keys", CheckWpfResources);
                Check("WPF construction: SettingsControl", ConstructSettingsControl);
                Check("WPF construction: ScreenSettingsPanel", () => Construct("FanaBridge.UI.Settings.ScreenSettingsPanel"));
                Check("WPF construction: TuningSettingsPanel", () => Construct("FanaBridge.UI.Settings.TuningSettingsPanel"));
                Check("WPF construction: LedColorLimitationNotice", ConstructLedNotice);
                Check("WPF construction: ButtonLightingSection", () => Construct("FanaBridge.UI.Devices.ButtonLightingSection"));
                Check("WPF construction: ButtonColorsDialog", ConstructButtonColorsDialog);
                Check("WPF construction: WheelProfileWizardDialog", ConstructWizard);
                Check("WPF construction: hardware test window", ConstructHardwareTestWindow);
            }

            // Any check can pull in an assembly the merge should have folded in.
            if (UnmergedRequests.Count > 0)
                Fail("Unmerged dependencies", "the artifact asked for " +
                     string.Join(", ", UnmergedRequests.Distinct()) +
                     ", which the merge should have folded into FanaBridge.dll");

            Console.WriteLine();
            if (Failures.Count == 0)
            {
                Console.WriteLine("Merged artifact contract: all checks passed.");
                return 0;
            }

            Console.WriteLine("Merged artifact contract: " + Failures.Count + " check(s) failed.");
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            {
                foreach (string failure in Failures)
                    Console.WriteLine("::error title=Merged artifact contract::" + failure);
            }
            return Failures.Count;
        }

        // ── Checks ───────────────────────────────────────────────────────

        private static string CheckLibraryVersions()
        {
            var refused = RefusedLibraries(_plugin!).ToList();
            if (refused.Count > 0)
                throw new SmokeFailure(string.Join("; ", refused));
            return "SimHub would load every library the artifact asks for";
        }

        /// <summary>
        /// The signed libraries SimHub ships in another version than the plugin was
        /// compiled against, after the redirects in SimHub's own configuration.
        /// Windows refuses to load those in SimHub. This process doesn't: it takes
        /// whatever version the install has (see <see cref="Resolve"/>).
        /// </summary>
        private static IEnumerable<string> RefusedLibraries(Assembly plugin)
        {
            XNamespace ns = "urn:schemas-microsoft-com:asm.v1";
            var redirects = XDocument.Load(Path.Combine(_simHubDir, "SimHubWPF.exe.config"))
                .Descendants(ns + "dependentAssembly")
                .Where(d => d.Element(ns + "bindingRedirect") != null)
                .ToLookup(d => (string)d.Element(ns + "assemblyIdentity").Attribute("name"), d => d.Element(ns + "bindingRedirect"),
                    StringComparer.OrdinalIgnoreCase);

            foreach (var wanted in plugin.GetReferencedAssemblies())
            {
                string path = Path.Combine(_simHubDir, wanted.Name + ".dll");
                if (wanted.GetPublicKeyToken().Length == 0 || !File.Exists(path))
                    continue;

                Version version = wanted.Version;
                foreach (var redirect in redirects[wanted.Name])
                {
                    var range = ((string)redirect.Attribute("oldVersion")).Split('-').Select(Version.Parse).ToList();
                    if (wanted.Version >= range.First() && wanted.Version <= range.Last())
                        version = Version.Parse((string)redirect.Attribute("newVersion"));
                }

                Version shipped = AssemblyName.GetAssemblyName(path).Version;
                if (version != shipped)
                    yield return $"SimHub would not load {wanted.Name} for this build: it was compiled against " +
                                 $"{wanted.Version}, this SimHub ships {shipped}";
            }
        }

        // Finds what SimHub removed, renamed or changed the signature of. A
        // member that only became non-public still resolves, so it is missed.
        private static int CheckReferences(string merged)
        {
            try
            {
                _plugin = Assembly.Load(File.ReadAllBytes(merged));
                if (_plugin.GetName().Name != "FanaBridge")
                    throw new SmokeFailure("expected FanaBridge.dll");

                var missing = new HashSet<string>(RefusedLibraries(_plugin));
                // Loading concrete types checks their interface and abstract slots.
                try { _plugin.GetTypes(); }
                catch (ReflectionTypeLoadException ex)
                {
                    foreach (var error in ex.LoaderExceptions)
                        missing.Add(error.Message);
                }

                Module module = _plugin.ManifestModule;
                // ECMA-335 TypeRef and MemberRef rows are numbered from 1.
                int types = ResolveTable(0x01000000, token => module.ModuleHandle.ResolveTypeHandle(token));
                int open = 0;
                int members = ResolveTable(0x0a000000, token =>
                {
                    // Nullable<T>.Value inside a generic method has no meaning
                    // without its caller. None of these are SimHub's so far.
                    try { ResolveMember(module, token); }
                    catch (BadImageFormatException) { open++; }
                });

                Console.WriteLine($"FanaBridge {_plugin.GetName().Version}: {types} type and {members - open} member references checked, " +
                                  $"{open} open generic ones not.");
                if (types == 0 || members == open)
                    throw new SmokeFailure("found no references to check");
                if (missing.Count == 0)
                    return 0;
                foreach (string problem in missing)
                    Console.WriteLine("FAIL  " + problem);
                Console.WriteLine("Review the missing APIs and release a compatible FanaBridge before users update SimHub.");
                return 1;

                int ResolveTable(int table, Action<int> resolve)
                {
                    for (int row = 1; ; row++)
                    {
                        try { resolve(table + row); }
                        catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "metadataToken") { return row - 1; }
                        catch (Exception ex) when (ex is MissingMemberException || ex is TypeLoadException || ex is FileNotFoundException)
                        {
                            missing.Add(ex.Message);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Could not check references: " + Describe(ex));
                return 2;
            }
        }

        private static void ResolveMember(Module module, int token)
        {
            // Module.ResolveMember reports a missing field as an out-of-range
            // token on net48. Resolve handles directly instead (FIELD = 6).
            if (module.ResolveSignature(token)[0] == 0x06)
                module.ModuleHandle.ResolveFieldHandle(token);
            else
                module.ModuleHandle.ResolveMethodHandle(token);
        }

        private static string LoadMerged(string merged)
        {
            // Load a private copy from a directory holding nothing else, so no
            // development assembly can be probed next to it, and the profile
            // store's user directory (created beside the DLL) starts empty.
            // Read the input first: it may be the copy a previous run left there.
            byte[] image = File.ReadAllBytes(merged);
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "artifact-under-test");
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(dir);
            string copy = Path.Combine(dir, Path.GetFileName(merged));
            File.WriteAllBytes(copy, image);

            var asm = Assembly.LoadFrom(copy);
            if (asm.GetName().Name != "FanaBridge")
                throw new SmokeFailure("assembly name is '" + asm.GetName().Name + "', expected 'FanaBridge'");

            var unmergedRefs = asm.GetReferencedAssemblies()
                .Where(r => r.Name.StartsWith("FanaBridge.", StringComparison.OrdinalIgnoreCase))
                .Select(r => r.Name)
                .ToList();
            if (unmergedRefs.Count > 0)
                throw new SmokeFailure("still references " + string.Join(", ", unmergedRefs) +
                                       "; the merge did not fold them in");

            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                var reasons = ex.LoaderExceptions.Where(e => e != null).Select(e => e.Message).Distinct();
                throw new SmokeFailure("types failed to load: " + string.Join("; ", reasons));
            }

            foreach (string ns in new[] { "FanaBridge.Core", "FanaBridge.Updater", "FanaBridge.Lab" })
            {
                if (!types.Any(t => t.Namespace != null && (t.Namespace == ns || t.Namespace.StartsWith(ns + "."))))
                    throw new SmokeFailure("no types from " + ns + "; it was not merged in");
            }

            _plugin = asm;
            return types.Length + " types, " + asm.GetName().Version;
        }

        private static string CheckPluginEntry()
        {
            Type plugin = RequireType("FanaBridge.FanatecPlugin");
            Type iPlugin = Type.GetType("SimHub.Plugins.IPlugin, SimHub.Plugins", throwOnError: true)!;
            if (!plugin.IsPublic || plugin.IsAbstract)
                throw new SmokeFailure(plugin.FullName + " must be a public, non-abstract class");
            if (!iPlugin.IsAssignableFrom(plugin))
                throw new SmokeFailure(plugin.FullName + " does not implement " + iPlugin.FullName);

            var nameAttr = plugin.GetCustomAttributes(inherit: false)
                .FirstOrDefault(a => a.GetType().FullName == "SimHub.Plugins.PluginNameAttribute");
            if (nameAttr == null)
                throw new SmokeFailure(plugin.FullName + " has no [PluginName]");

            Activator.CreateInstance(plugin);
            return "implements IPlugin, constructs";
        }

        // The plugin owns the list of names and the lookups (ControlMapperMembers),
        // so this runs the bridge's own lookups against the SimHub under test.
        private static string CheckControlMapperMembers()
        {
            Type members = RequireType("FanaBridge.ControlMapper.ControlMapperMembers");
            Type pluginManager = Type.GetType("SimHub.Plugins.PluginManager, SimHub.Plugins", throwOnError: true)!;
            MethodInfo check = members.GetMethod("Check", BindingFlags.NonPublic | BindingFlags.Static,
                                   null, new[] { typeof(Type) }, null)
                               ?? throw new SmokeFailure(members.FullName + ".Check(Type) is missing; this check calls it by name");

            object report = check.Invoke(null, new object[] { pluginManager })!;
            var missing = ((IEnumerable)Get(report, "Missing")!).Cast<string>().ToList();
            int looked = ((IEnumerable)Get(report, "Checked")!).Cast<string>().Distinct().Count();
            if (looked == 0)
                throw new SmokeFailure(members.FullName + ".Check looked for nothing");
            if (missing.Count > 0)
                throw new SmokeFailure("this SimHub build does not have what the Control Mapper integration looks up: " +
                                       string.Join("; ", missing));
            return looked + " members found in " + pluginManager.Assembly.GetName().Name;
        }

        private static string CheckProfiles()
        {
            var expected = MetadataList("ExpectedProfiles");
            if (expected.Count == 0)
                throw new SmokeFailure("no expected profiles were embedded in this harness at build time");

            Type store = RequireType("FanaBridge.Core.Devices.Profiles.WheelProfileStore");
            Invoke(store, "Reload");
            var loaded = ((IEnumerable)Invoke(store, "GetAll")!).Cast<object>()
                .Where(p => Get(p, "Source")?.ToString() == "BuiltIn")
                .ToList();
            var loadedByResource = loaded.ToDictionary(p => (string)Get(p, "SourcePath")!, p => (string)Get(p, "Id")!);

            string[] resources = _plugin!.GetManifestResourceNames();
            var problems = new List<string>();
            foreach (string file in expected)
            {
                string? resource = resources.FirstOrDefault(r =>
                    r.EndsWith(".Profiles." + file, StringComparison.OrdinalIgnoreCase));
                if (resource == null)
                    problems.Add(file + ": no embedded resource");
                else if (!loadedByResource.ContainsKey(resource))
                    problems.Add(file + ": embedded as " + resource + " but did not load as a built-in profile");
            }
            if (loaded.Count != expected.Count)
                problems.Add("loaded " + loaded.Count + " built-in profiles, expected " + expected.Count);

            if (problems.Count > 0)
                throw new SmokeFailure(string.Join("; ", problems));
            return loaded.Count + " built-in profiles loaded";
        }

        private static string CheckWpfResources()
        {
            var xaml = MetadataList("ExpectedXaml");
            if (xaml.Count == 0)
                throw new SmokeFailure("no expected XAML files were embedded in this harness at build time");

            var resources = MetadataList("ExpectedWpfResources");
            if (resources.Count == 0)
                throw new SmokeFailure("no <Resource> items were read from FanaBridge.csproj at build time");

            var labXaml = MetadataList("ExpectedLabXaml");
            if (labXaml.Count == 0)
                throw new SmokeFailure("no expected FanaBridge.Lab XAML files were embedded in this harness at build time");

            // Each compiled page as BAML, the hardware lab's pages among them
            // (under the lab assembly's name, where the merge puts them), plus
            // each <Resource> item such as the plugin icon.
            var expected = xaml.Concat(labXaml).Select(x => Path.ChangeExtension(x, ".baml"))
                .Concat(resources)
                .Select(NormalizeResourceId)
                .ToList();

            const string container = "FanaBridge.g.resources";
            var keys = new List<string>();
            using (var stream = _plugin!.GetManifestResourceStream(container)
                                ?? throw new SmokeFailure("no " + container + " manifest resource"))
            using (var reader = new ResourceReader(stream))
            {
                foreach (DictionaryEntry entry in reader)
                    keys.Add((string)entry.Key);
            }

            var present = new HashSet<string>(keys.Select(NormalizeResourceId), StringComparer.Ordinal);
            var missing = expected.Where(k => !present.Contains(k)).ToList();
            if (missing.Count > 0)
                throw new SmokeFailure("missing from " + container + ": " + string.Join(", ", missing) +
                                       " (present: " + string.Join(", ", keys) + ")");
            return expected.Count + " resource keys present";
        }

        // WPF stores each resource under a lower-cased, URI-escaped form of its
        // project-relative path. Comparing both sides unescaped matches it
        // without re-implementing WPF's exact escaping (a space, '#' or a
        // literal "%20" in a file name).
        private static string NormalizeResourceId(string id) =>
            Uri.UnescapeDataString(id.Replace('\\', '/')).ToLowerInvariant();

        private static string Construct(string typeName, params object[] ctorArgs)
        {
            Type type = RequireType(typeName);
            Activator.CreateInstance(type, ctorArgs);
            return "constructed";
        }

        private static string ConstructLedNotice()
        {
            Type caps = RequireType("FanaBridge.Core.Devices.Profiles.WheelCapabilities");
            object none = (caps.GetProperty("None", BindingFlags.Public | BindingFlags.Static)
                           ?? throw new SmokeFailure(caps.FullName + ".None is missing")).GetValue(null);
            var resolve = Expression.Lambda(
                typeof(Func<>).MakeGenericType(caps), Expression.Constant(none, caps)).Compile();
            return Construct("FanaBridge.UI.Devices.LedColorLimitationNotice", resolve);
        }

        private static string ConstructSettingsControl() =>
            // The constructor SimHub's settings page uses (GetWPFSettingsControl).
            Construct("FanaBridge.UI.Settings.SettingsControl", PluginWithWheelbase());

        // No installed device logos or connected wheel required.
        private static BitmapSource TestPhoto() =>
            new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null);

        private static string ConstructButtonColorsDialog()
        {
            Type store = RequireType("FanaBridge.Core.Devices.Profiles.WheelProfileStore");
            object profile = ((IEnumerable)Invoke(store, "GetAll")!).Cast<object>()
                .First(p => (int)Get(p, "ButtonRgbCount")! > 0);
            Type dialog = RequireType("FanaBridge.UI.Devices.ButtonColorsDialog");
            // Internal constructor. Null colors selects the profile defaults.
            Activator.CreateInstance(dialog, BindingFlags.NonPublic | BindingFlags.Instance,
                null, new object?[] { TestPhoto(), profile, null }, null);
            return "constructed";
        }

        // The runner window is compiled in FanaBridge.Lab, whose XAML is loaded
        // by a pack URI naming that assembly. After the merge there is no such
        // assembly, so this constructs the window from the merged DLL, around
        // the plugin's own host, and checks it lists the scenarios the plugin
        // embeds and can start each of them.
        private static string ConstructHardwareTestWindow()
        {
            var expected = MetadataList("ExpectedScenarios");
            if (expected.Count == 0)
                throw new SmokeFailure("no hardware test scenarios were read from FanaBridge.csproj at build time");

            Type hostType = RequireType("FanaBridge.HardwareTest.PluginLabHost");
            var ctor = hostType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                           .FirstOrDefault(c => c.GetParameters().Length == 4)
                       ?? throw new SmokeFailure(hostType.FullName + " has no (plugin, sessionRoot, scenarios, anyBase) constructor; this check calls it");
            // No base is connected here, and a scenario can be for some bases
            // only. Any base is allowed, so that what is checked is that each
            // one loads and needs nothing the plugin host does not offer.
            // A results folder of its own, never made: with none given the
            // host would make one under SimHub's PluginsData folder.
            string results = Path.Combine(Path.GetTempPath(), "fanabridge-smoke-" + Guid.NewGuid().ToString("N"));
            object host = ctor.Invoke(new object?[] { PluginWithWheelbase(), results, null, true });

            Type windowType = RequireType("FanaBridge.Lab.UI.RunnerWindow");
            var window = (System.Windows.Window)Activator.CreateInstance(windowType, host, "");

            var list = window.FindName("ScenarioList") as System.Windows.Controls.ListBox
                       ?? throw new SmokeFailure("the window has no ScenarioList: its XAML did not load");
            var problems = new List<string>();
            foreach (object item in list.Items)
            {
                if (Get(item, "Scenario") == null)
                    problems.Add(Get(item, "Title") + " cannot be started (" + Get(item, "Badge") + ": " + Get(item, "Problem") + ")");
            }
            if (list.Items.Count != expected.Count)
                problems.Add("lists " + list.Items.Count + " scenario(s), expected " + expected.Count + " (" + string.Join(", ", expected) + ")");
            if (problems.Count > 0)
                throw new SmokeFailure(string.Join("; ", problems));

            return "constructed as \"" + window.Title + "\", " + list.Items.Count + " bundled scenario(s) listed and startable";
        }

        private static string ConstructWizard() =>
            Construct("FanaBridge.UI.Wizard.WheelProfileWizardDialog", PluginWithWheelbase());

        // A plugin with an unconnected wheelbase. The wizard reads the wheel
        // identity from it, and it only exists after Init, so install one the
        // same way the unit suite does.
        private static object PluginWithWheelbase()
        {
            Type pluginType = RequireType("FanaBridge.FanatecPlugin");
            object plugin = Activator.CreateInstance(pluginType);
            object wheelbase = Activator.CreateInstance(RequireType("FanaBridge.Core.Devices.FanatecWheelbase"));
            RequireMethod(pluginType, "InstallWheelbaseForTest", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(plugin, new[] { wheelbase, false });
            return plugin;
        }

        // ── Plumbing ─────────────────────────────────────────────────────

        private static void Check(string name, Func<string> check)
        {
            try
            {
                Console.WriteLine("PASS  " + name + ": " + check());
            }
            catch (Exception ex)
            {
                Fail(name, Describe(ex));
            }
        }

        private static void Fail(string name, string reason)
        {
            Console.WriteLine("FAIL  " + name + ": " + reason);
            Failures.Add(name + ": " + reason.Split('\n')[0].Trim());
        }

        private static string Describe(Exception ex)
        {
            while (ex is TargetInvocationException tie && tie.InnerException != null)
                ex = tie.InnerException;
            return ex is SmokeFailure ? ex.Message : ex.ToString();
        }

        private static Assembly? Resolve(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name;
            // Satellite lookups (e.g. FanaBridge.resources) are WPF and the
            // resource manager probing for localized resources; none ship.
            if (name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
                return null;
            if (string.Equals(name, "FanaBridge", StringComparison.OrdinalIgnoreCase))
                return _plugin;
            if (name.StartsWith("FanaBridge.", StringComparison.OrdinalIgnoreCase))
            {
                lock (UnmergedRequests) UnmergedRequests.Add(name);
                return null;
            }

            // SimHub's own assemblies, at whatever version the install ships.
            // SimHub itself is stricter: RefusedLibraries checks that.
            foreach (string ext in new[] { ".dll", ".exe" })
            {
                string path = Path.Combine(_simHubDir, name + ext);
                if (File.Exists(path))
                    return Assembly.LoadFrom(path);
            }
            return null;
        }

        private static Type RequireType(string fullName) =>
            _plugin!.GetType(fullName, throwOnError: false)
            ?? throw new SmokeFailure(fullName + " is not in the merged assembly");

        private static MethodInfo RequireMethod(Type type, string name, BindingFlags flags) =>
            type.GetMethod(name, flags)
            ?? throw new SmokeFailure(type.FullName + "." + name + " is missing; this check calls it by name");

        private static object? Invoke(Type type, string method) =>
            (type.GetMethod(method, BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null)
             ?? throw new SmokeFailure(type.FullName + "." + method + "() is missing; this check calls it by name"))
                .Invoke(null, null);

        private static object? Get(object target, string property) =>
            (target.GetType().GetProperty(property)
             ?? throw new SmokeFailure(target.GetType().FullName + "." + property + " is missing; this check reads it by name"))
                .GetValue(target);

        private static string Metadata(string key) =>
            typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == key)?.Value ?? "";

        private static List<string> MetadataList(string key) =>
            Metadata(key).Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToList();

        /// <summary>A contract violation whose message is already the diagnostic.</summary>
        private sealed class SmokeFailure : Exception
        {
            public SmokeFailure(string message) : base(message) { }
        }
    }
}
