<p align="center">
  <img src="docs/images/fanabridge.png" alt="FanaBridge" width="224" />
</p>

<h1 align="center">FanaBridge</h1>

<p align="center">
  A <a href="https://www.simhubdash.com/">SimHub</a> plugin that provides native LED and display control for Fanatec steering wheels via HID.
</p>

<p align="center">
  <a href="https://discord.gg/vkGRCYkXfy"><img src="https://img.shields.io/discord/1486792131438706688?logo=discord&label=Discord" alt="Discord"></a>
  <a href="../../releases/latest"><img src="https://img.shields.io/github/v/release/kelchm/FanaBridge" alt="GitHub Release"></a>
  <a href="../../issues"><img src="https://img.shields.io/github/issues/kelchm/FanaBridge" alt="GitHub Issues"></a>
</p>

> **This is beta software.** Expect rough edges. Bug reports and feedback are welcome via [Issues](../../issues).

## Features

- **RGB button and encoder LEDs** — Full RGB color and 8-level intensity per LED, including Rev/RPM and Flag/status LED strips where present
- **7-segment LED and basic OLED displays** — Show gear, speed, speed with a brief gear overlay, or gear with upshift brackets. Basic OLEDs also offer the normal or inverted Fanatec logo during a game, while idle, or both. You can set an idle timeout for the logo
- **ITM OLED and ITM LCD displays** — Show live SimHub telemetry on the dashboard pages — speed, gear, lap times, position (overall or in-class), fuel/ERS/DRS, car settings, tire temps. Pages can be changed with the wheel's display button or bound to any button through SimHub's Controls and Events actions. With no game running the ITM page stays up with its fields empty; the Screen tab can blank the display instead, or keep the page up only for a set time. An optional, experimental setting on the Screen tab, **ITM Recovery**, brings the ITM page back if other software switches ITM off or moves the display to the Legacy page during a game, or in the first seconds after a wheel is attached or Fanatec's software starts
- **SimHub LED profiles** — Wheels appear in SimHub's Devices view with standard LED Editor support
- **Compatible with LED profile plugins** — Works with [ATSR Hub EVO](https://github.com/ATSR-Alex/ATSR-Hub-EVO) and other SimHub LED profile plugins
- **Automatic detection** — Detects connected wheels, hubs and button modules directly over HID and matches to a profile
- **Hot-plug support** — Reconnects gracefully when devices are plugged/unplugged or wheels are swapped
- **Custom wheel profiles** — JSON-based profiles mean unsupported wheels can be added without waiting for a plugin update
- **Experimental: Control Mapper integration** — Supplies FanaBridge's wheel identity to SimHub's Control Mapper so it can keep separate button mappings per Fanatec wheel, including bases and wheels SimHub can't identify on its own (Podium DD wheelbases, newer wheels such as the ClubSport Formula V3)
- **Experimental: Encoder mode** — Configure encoder behavior (relative, pulse, constant, auto) directly on supported devices

### Planned

- Customizable telemetry display and arbitrary text/messages (e.g., function layer activation)

## Supported Devices

Built-in profiles are included for 19 wheels, 5 hub + module combinations and 4 hubs on their own, covering most Fanatec steering wheels with LEDs or displays. See the [full supported devices list](docs/supported-devices.md) for details.

If you use a hub, [check which device to add](docs/supported-devices.md#choosing-a-hub-or-button-module). If your device is missing, [check what FanaBridge detected](docs/supported-devices.md#if-your-device-is-missing) before creating a profile.

## Requirements

- [SimHub](https://www.simhubdash.com/) 9.13.4 or later (latest version recommended)
- A Fanatec wheelbase connected via USB
- A supported Fanatec steering wheel

## Installation

1. Download the latest release `.zip` from the [Releases](../../releases) page
2. Close SimHub if it's running
3. Extract the archive directly into your SimHub installation directory (e.g., `C:\Program Files (x86)\SimHub\`)
   - `FanaBridge.dll` goes in the SimHub root
   - `DevicesLogos\` files go into the `DevicesLogos\` subdirectory
   - Don't keep a second copy of `FanaBridge.dll` (such as `FanaBridge (1).dll` or a backup `.dll`) in SimHub's folder — overwrite it when updating, since SimHub loads every `.dll` there
4. Start SimHub and enable the FanaBridge plugin

## Usage

1. Keep Fanatec's background program, **FanatecService**, closed while you drive: disable it in Task Manager's **Startup apps** and end it in Task Manager (closing the Fanatec App doesn't stop it). It moves ITM displays to the Legacy page when it starts, when a wheel or hub is attached and when a game with a Favorite profile launches. If you need it running, turn ITM off in the Fanatec App and turn on **ITM Recovery** on the Screen tab. See [Running alongside Fanatec's software](docs/fanatec-software.md)
2. Connect your Fanatec wheelbase and attach a supported wheel
3. Add the wheel as a SimHub device — either:
   - Open the **FanaBridge** settings tab and click **Add to SimHub** on the prompt that appears when a detected wheel or hub hasn't been added yet, or
   - In SimHub, go to **Devices**, click **Add** (+), then **Add New Device**, and choose your wheel. For a hub with a button module, choose the button module; if SimHub then asks which hub, pick the one it is on. A hub with a display of its own and no button module is listed under the hub's name
4. Configure LED profiles using SimHub's built-in LED Editor, or with a third-party LED profile plugin like [ATSR Hub EVO](https://github.com/ATSR-Alex/ATSR-Hub-EVO)

### SimHub controls for ITM pages

On wheels and modules with an ITM display, FanaBridge registers SimHub actions under **Controls and Events** so you can bind any wheel button or button box input to change pages without using the wheel's tuning button combination:

- `FanatecPlugin.ItmNextPage` / `FanatecPlugin.ItmPreviousPage` — cycle forward or backward through the active display's pages (wrapping around, relative to the page currently showing)
- `FanatecPlugin.ItmPageLapInfo`, `FanatecPlugin.ItmPageFuelErsDrs`, `FanatecPlugin.ItmPageCarSettings`, `FanatecPlugin.ItmPageLapTimes`, `FanatecPlugin.ItmPageTireTemps`, `FanatecPlugin.ItmPageLegacy` — jump directly to a specific page (pages not present on the connected display, such as Car Settings on the Bentley GT3, are ignored)

These actions change the page shown now without modifying the saved **Starting Page** in the device's Screen settings, and do nothing while ITM is off, unavailable, recovering, or no ITM wheel is attached. When a game starts, the display still returns to the Starting Page, unless a page change is in progress at that moment.

### SimHub controls for force feedback (experimental)

Turn on **Enable tuning features** in the FanaBridge settings to adjust the wheelbase's own force feedback settings, either with the sliders under **Force Feedback** on the same page or with buttons bound under **Controls and Events**. This helps most on wheels without a tuning menu. **Undo changes** puts the current setup back to what it was when FanaBridge first read it, with tuning features on, since connecting to the base. Untick **Force Feedback** under Experimental Features to hide the sliders; the buttons keep working.

- `FanatecPlugin.FfbNextSetting` / `FanatecPlugin.FfbPreviousSetting` — choose a setting
- `FanatecPlugin.FfbIncrease` / `FanatecPlugin.FfbDecrease` — change the chosen setting
- `FanatecPlugin.Ffb<setting>Increase` / `FanatecPlugin.Ffb<setting>Decrease` — change one setting directly, where `<setting>` is `FF`, `SEN`, `FFS`, `NDP`, `NFR`, `NIN`, `INT`, `FEI`, `FOR`, `SPR` or `DPR`
- `FanatecPlugin.FfbNextSetup` / `FanatecPlugin.FfbPreviousSetup`, `FanatecPlugin.FfbSetup1` to `FfbSetup5`, `FanatecPlugin.FfbSetupAuto` — switch setups
- `FanatecPlugin.FfbUndo` — put the current setup's force feedback settings back to what they were when FanaBridge first read that setup since connecting to the base
- `FanatecPlugin.FfbSave` — save the settings to the base

To see what you are changing, show these properties on a dashboard or overlay: `FanaBridge.Ffb.Setup`, `FanaBridge.Ffb.SelectedSetting`, `FanaBridge.Ffb.SelectedLabel`, `FanaBridge.Ffb.SelectedValue`, `FanaBridge.Ffb.Message` (why a press changed nothing, or that the settings were saved) and one per setting, such as `FanaBridge.Ffb.NDP`.

The wheelbase keeps the changes after it is switched off with its power button, but an emergency stop can lose them. Press **Save to base** next to the sliders, or a button bound to `FfbSave`, once you like how it feels. This has been tested on a Podium DD1. The buttons change nothing on Auto Setup, where the game sets the values. Sensitivity (SEN) can be changed on the Podium DD1 and ClubSport DD+ only, because its scale hasn't been checked on other bases.

### Adding an unsupported wheel

If FanaBridge recognizes your wheel or hub but has no matching profile, you can create one. If it shows **Unrecognized**, [report the device code](docs/supported-devices.md#if-your-device-is-missing) first.

1. Open the FanaBridge plugin settings tab in SimHub
2. Connect your wheel — it will show as "connected" even without a profile
3. Click **New Profile Wizard** and follow the steps
   - The wizard sends test signals to your wheel (LEDs light up, display shows a test pattern) and asks what you observe
   - It uses your answers to build a profile describing the hardware layout
4. Once saved, restart SimHub so the new device appears in the Devices list
5. Optionally, click **Open a GitHub Issue** in the settings and choose **Profile submission** to share your profile — this helps other users with the same wheel or hub

## Building from Source

### Prerequisites

- .NET SDK (includes .NET Framework 4.8 targeting pack)
- SimHub installed (the project references DLLs from the SimHub directory)

### Build

```powershell
dotnet build src\FanaBridge\FanaBridge.csproj
```

To install directly to your local SimHub (for development):

```powershell
dotnet build src\FanaBridge\FanaBridge.csproj -p:InstallToSimHub=true
```

The `SimHubDir` property defaults to `C:\Program Files (x86)\SimHub\`. Override it in `Directory.Build.props.user` if your install is elsewhere.

CI builds against the SimHub release pinned in [`.simhub-version`](.simhub-version); a weekly workflow opens a bump PR when SimHub publishes a new release. `SimHubEnumSnapshotTests` guards the public Fanatec enum metadata that FanaBridge's Control Mapper variant ids stay name-compatible with — after a SimHub update changes it, regenerate the snapshot with `.\scripts\update-simhub-enum-snapshot.ps1`.

The oldest supported SimHub release is recorded in [`.simhub-min-version`](.simhub-min-version). Releases, and the builds CI attaches to pull requests, are compiled against that release: SimHub ships libraries that FanaBridge uses, such as log4net, and won't load a plugin built against a newer version of one than it ships. The packaged DLL is then checked against the newest release too. Code that needs a newer SimHub fails there until the file is raised. Raising it means updating the version under [Requirements](#requirements) too; a test checks the two match.

Each release carries a manifest beside its zip, `FanaBridge-<version>.json`, which the release workflow writes from that file with `scripts/write-release-manifest.ps1`. The self-updater reads it and won't install a release whose manifest asks for a newer SimHub than the one running. A release without a manifest installs as before, and so does any release when SimHub's version can't be read.

## Documentation

Project documentation lives in [docs/](docs/):

- [Supported Devices](docs/supported-devices.md) — Complete list of wheels and hub/module combos with built-in profiles
- [docs/reference/](docs/reference/) — Fanatec hardware and HID protocol reference
  - [Devices](docs/reference/devices.md) — Hardware catalog (wheelbases, wheels, hubs, modules)
  - [SRM Conversion Kits](docs/reference/srm-conversion-kits.md) — How the kits identify themselves, and what works through one
  - [Protocol](docs/reference/protocol.md) — HID protocol reference (col01, col03, tuning, ITM, LEDs)
- [Terminology](docs/terminology.md) — Glossary of Fanatec ecosystem concepts
- [Running alongside Fanatec's software](docs/fanatec-software.md) — Keeping FanatecService closed, or what to set if you keep it running
- [Running a Hardware Test](docs/hardware-test.md) — If you were asked to test your hardware: how to run a test from FanaBridge's settings page and send the result

## Disclaimer

FanaBridge is an independent, open-source project and is not affiliated with, endorsed by, or sponsored by Fanatec, Endor AG, Corsair, or any of their affiliated companies. The name “Fanatec” is used solely to describe hardware compatibility. Product images are used only for device identification purposes and remain the property of their respective owners. All trademarks and copyrights are the property of their respective owners. This software is provided “as is,” without warranty of any kind.

## License

[MIT](LICENSE)
