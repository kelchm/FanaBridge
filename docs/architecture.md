# Architecture

Rules and frozen names for the FanaBridge solution. Folder inventories and history live elsewhere; this page is the contract.

## Layers

Four source projects, layered by dependency:

| Project | Role |
|---------|------|
| **FanaBridge.Core** | SimHub-free device stack: HID transport, Fanatec protocol, profiles, LEDs, display encoding, tuning, diagnostics. References only non-SimHub libraries (HidSharp, Newtonsoft.Json). |
| **FanaBridge** (plugin) | SimHub / WPF shell: plugin entrypoint, device registry, Control Mapper bridge, settings, UI, display drivers, and the hardware test host. References Core, Updater and Lab. |
| **FanaBridge.Updater** | Isolated self-updater (release feed, download, file swap). References neither Core nor the plugin — audit boundary for code that rewrites files next to SimHub. |
| **FanaBridge.Lab** | The hardware lab's runner ([Hardware Testing](hardware-testing.md)): the scenario format, the step runner and its window, and the output commands. References Core only, and no SimHub assembly. It runs nothing by itself: a host supplies the connection, the trace and the scenarios. |

The runner has two hosts. The plugin is one (`src/FanaBridge/HardwareTest`), so a tester can run a scenario built into the plugin against the connection the plugin holds. **`tools/FanaBridge.HardwareLab`** is the other, the developer EXE, which references Core and Lab and adds what needs SimHub closed or administrator rights. The EXE sits outside the shipped layers: nothing in `src/` references it, and it is not merged into the plugin.

**Reference rules:** Core, Updater and Lab must not reference SimHub assemblies. Core and Updater reference nothing internal; Lab references Core. The plugin may reference all three. Packaging uses **ILRepack** to merge Core + Updater + Lab into the shipped **`FanaBridge.dll`** (development builds keep separate assemblies for layering), and the self-updater accepts only that one file. Lab is the one merged assembly with XAML of its own: ILRepack moves its compiled pages into the plugin's resources under `fanabridge.lab/` and repoints the window's resource path at the merged assembly. The unit suite runs against the separate assemblies, so CI also runs `tests/FanaBridge.ArtifactSmoke` against the merged DLL before packaging; it loads the artifact by reflection in its own process and checks the plugin entry type, the built-in profiles, the BAML keys, WPF construction of the plugin's controls, and construction of the hardware test window around the plugin's host, with every bundled scenario listed and startable.

## Namespace rule

```
namespace = project namespace root + relative folder path
```

| Project | Namespace root |
|---------|----------------|
| `src/FanaBridge.Core` | `FanaBridge.Core` |
| `src/FanaBridge` | `FanaBridge` |
| `src/FanaBridge.Updater` | `FanaBridge.Updater` |
| `src/FanaBridge.Lab` | `FanaBridge.Lab` |
| `tests/FanaBridge.Tests` | `FanaBridge.Tests` |
| `tests/FanaBridge.ArtifactSmoke` | `FanaBridge.ArtifactSmoke` |
| `tools/FanaBridge.HardwareLab` | `FanaBridge.HardwareLab` |

Enforced at compile time via **IDE0130** (`dotnet_style_namespace_match_folder = true`, severity error, `EnforceCodeStyleInBuild`). Deliberate exceptions use an in-file `#pragma warning disable IDE0130` with a one-line reason.

**Product exceptions:**

1. **`Log` in namespace `FanaBridge`** (`FanaBridge.Core/Logging/Log.cs`) — unqualified `Log.*` call sites in both Core and plugin resolve only when the type lives on the shared root ancestor.
2. **`ModuleInitializerAttribute`** (`FanaBridge/Properties/ModuleInitializerAttribute.cs`) — net48 polyfill; must live in `System.Runtime.CompilerServices` by definition.

XAML `x:Class` values follow the same path rule and are checked by a contract test (the C# analyzer does not cover markup).

Domain folders and their matching namespaces are a **navigational taxonomy**, not directional boundaries. Cross-domain references within a project are expected (e.g. Devices ↔ Transport in Core). The only compiler-enforced directional boundaries are the assembly references: Core references nothing internal, Updater references nothing internal, Lab references Core, and the plugin references all three.

The plugin's hardware test host lives in the folder `HardwareTest`, namespace `FanaBridge.HardwareTest`, not `Lab`: `FanaBridge.Lab` is the runner assembly's namespace root, and a plugin folder of that name would put plugin types in it.

## Threading model

FanaBridge runs on threads it does not create: SimHub's shared plugin update thread, one update thread per device, the WPF UI thread, and Control Mapper's own. `FanatecWheelbase` publishes connection, identity, stability, and capabilities atomically as one immutable `WheelbaseSnapshot` under a leaf lock, and readers capture one snapshot per frame or operation without locking. See [Threading Model](threading.md) for the thread ownership and lock rules.

## Test tree

`tests/FanaBridge.Tests` mirrors the product projects:

- `Core/` → `FanaBridge.Tests.Core…`
- `Plugin/` → `FanaBridge.Tests.Plugin…` (`Plugin/HardwareTest/` covers the plugin as a host of the hardware lab's runner: the pause, the hand-over order, teardown, and the session folder)
- `Updater/` → `FanaBridge.Tests.Updater…`
- `Lab/` → `FanaBridge.Tests.Lab…` (the hardware lab's runner: scenarios, step runner, output commands, and what it asks of a host)
- `Tools/HardwareLab/` → `FanaBridge.Tests.Tools.HardwareLab…` (the hardware lab's EXE: its host, its own connection to the base, and the trace diff)
- `Contracts/` → repo-wide / external-contract tests (XAML layout, SimHub enum snapshot)

Domain-local fakes live next to their domain; multi-domain doubles live under `TestDoubles/`. A third layout exception lives in the test tree: the Control Mapper reflection shim (see `tests/FanaBridge.Tests/README.md` for conventions and details).

## Hub + module devices in SimHub's device list

Every hub + button module is its own SimHub device (`Fanatec_<hub>_<module>`) with its own settings.

The hub-only profile matches when the module byte is zero. For an unrecognized nonzero byte, `FanatecIdentity` keeps the value in a placeholder code such as `UNKNOWN03` for `0x03`. This prevents the hub-only profile from claiming the device and lets a custom profile match that specific combination.

Listing every combination in SimHub's manual Add-device list would repeat each module for every compatible hub. The list shows one card per module, then SimHub asks which hub is attached.

- **The device** is registered as before, but flagged as a non-primary variant, which keeps it out of the manual list. It belongs to no variant group, so when it is attached, SimHub's "devices found on your system" list and FanaBridge's own "Add to SimHub" prompt add exactly that device. (A grouped device that is detected gets its group's primary added in its place, which would be another hub's device.)
- **The catalog entry** (`ModuleCatalogDescriptor`, id `FanatecCatalog_<hub>_<module>`) exists only for the manual list. A module's entries form one variant group: the first is the module's card, and each is a tile in SimHub's variant chooser. Hubs whose profile is verified on hardware come first. An entry is never detected.
- **The swap.** SimHub hands a new device the descriptor it was added from. `HubModuleDeviceInstance` replaces a catalog entry with the device's own descriptor, so the device is saved, restored and limited under the device id, however it was added.
- **Parent ids.** SimHub counts descriptors that share a parent id toward one instance limit. A hub + module device is its own parent and its catalog entry names it as parent, so a second add of the same hub + module is refused whichever way it is attempted. No two devices share a parent id; when they did, two hubs with the same module could not both be added.
- **Pictures.** The card shows the module (`Fanatec_Module_<module>.png`) and each tile shows its hub (`Fanatec_<hub>.png`). A hub without a logo shows the module.

This relies on SimHub behavior that is public but not a documented contract. At registration `ModuleCatalog` checks that a device can still replace its descriptor and that the finished list is one SimHub accepts. If either check fails it logs why and lists every hub + module device on its own, as the list worked before.

## Hub profiles

A button module brings the same LEDs and display to every hub it fits, so a hub's profiles are not written by hand. `scripts/build-hub-profiles.ps1` writes `Resources/Profiles/<hub>.json` for the hub alone and `<hub>_<module>.json` for each module it takes, from two parts in `src/FanaBridge.Core/Resources/ProfileParts`:

- `modules/<module>.json`: what the module brings (names, display, color format, LEDs).
- `hubs/<hub>.json`: the hub's names, the display it has with no module fitted, and the modules it takes. Not every hub takes every module. The hub, and each entry in its list, is marked `"verified": false` until someone has run it on hardware.

The written profiles are ordinary profiles and are checked in, so everything that reads profiles sees plain files. CI runs the script with `-Check` and fails if a profile differs from what its parts describe. To add a module to a hub, add it to the hub's list and run the script. To give one hub + module a profile of its own, mark its entry in the hub's list `"handWritten": true` and write the file by hand; the script then leaves that file alone.

Matching is exact on both codes: a hub's own profile applies only with no module fitted, and a hub + module profile only with that module. A module the identity tables don't know still counts as a module. `FanatecIdentity.DecodeModule` gives it a placeholder code, so every reader that compares codes keeps the hub's own profile and device away from it without a special case.

## Frozen names

These strings are invisible to the C# namespace analyzer but **breaking to rename** (SimHub persistence, embedded resources, dashboards, or the updater whitelist):

| Name | Why frozen |
|------|------------|
| **`FanaBridge.dll`** | Shipped assembly file name; updater package whitelist and install path. |
| **`FanaBridge.FanatecPlugin`** | Fully-qualified plugin type name persisted by SimHub. |
| **`Profiles` path segment** (under Core's embedded resources) | The built-in wheel-profile loader matches manifest names on a `.Profiles.` substring and `.json` suffix; keep profile JSON under a `Profiles/` folder. After the merge every embedded resource is in one assembly, so no other resource name may contain `.Profiles.`; the bundled hardware test scenarios are named `FanaBridge.HardwareTest.Scenarios.<file>`. |
| **`FanatecPlugin.FanaBridgeSettings.json`** | On-disk settings file under SimHub `PluginsData/Common/`. |
| **`AttachDelegate` / `AddEvent` / `AddAction` keys** | Property, event, and action names registered with SimHub (`FanaBridge.*` properties, `DeviceConnected`, `DeviceDisconnected`, `WheelChanged`, `ItmNextPage`, `ItmPreviousPage`, `ItmPage*`, …). Dashboards, automations, and Controls and Events mappings bind to these strings. |
| **`Fanatec_<wheel>[_<module>]`** | `DeviceTypeID` format for SimHub device descriptors; also the name of each device's logo in `DevicesLogos\`, with `Fanatec_Module_<module>.png` as the shared fallback for hubs with that module. Catalog entries use `FanatecCatalog_`, which no device id can start with; those ids are not saved. |
| **`FS_WHEEL_SWTYPE_<code>`** | Control Mapper variant ids (`FanaBridgeVariantProvider`); persisted in users' Control Mapper settings. |

Not frozen, for the record: SimHub's `ResolveCache.json` stores plugin/registry FQNs, but the cache is hash-invalidated whenever `FanaBridge.dll` changes on disk, so those entries rebuild on every update — cache state, not durable state.
