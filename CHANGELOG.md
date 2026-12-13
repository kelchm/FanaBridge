# Changelog

## v0.8.1 - 2026-12-12

### Fixed
- **Built-in OLED logo no longer interrupts the wheel's tuning menu or Clutch Bite Point adjustment.** On basic OLED wheels such as the Button Module Rally, the periodic 15-second logo refresh now pauses while the tuning menu is open (including Standard ↔ Advanced mode holds) and while pulling the analog clutch paddles for Clutch Bite Point adjustment, then repaints the logo cleanly once the menu closes or CBP settles. External tuning writes from the Fanatec App or FanaLab do not trigger false pauses. ([#217](https://github.com/kelchm/FanaBridge/pull/217), [#224](https://github.com/kelchm/FanaBridge/pull/224); closes [#214](https://github.com/kelchm/FanaBridge/issues/214))
- **Control Mapper entries keep following SimHub device renames.** FanaBridge now remembers the last name it assigned to each wheel variant, so renaming a device more than once (or updating a profile's short name) keeps updating the Control Mapper entry while still leaving manual Control Mapper renames alone. ([#202](https://github.com/kelchm/FanaBridge/pull/202), closes [#150](https://github.com/kelchm/FanaBridge/issues/150))
- **Malformed custom wheel profiles are rejected at load instead of breaking device registration.** A hand-edited user profile with invalid LED entries or `"leds": null` no longer throws during SimHub startup or forces a reconnect loop; `"leds": null` now means no LEDs, and invalid profiles log a clear warning identifying the file and entry while leaving other devices unaffected. ([#195](https://github.com/kelchm/FanaBridge/pull/195), fixes [#189](https://github.com/kelchm/FanaBridge/issues/189))

### Changed
- **SimHub version checks and safer self-updates.** FanaBridge now warns on startup if the installed SimHub is older than the minimum supported version (9.13.4), and the built-in updater refuses to one-click-install a release whose manifest requires a newer SimHub. ([#196](https://github.com/kelchm/FanaBridge/pull/196), closes [#190](https://github.com/kelchm/FanaBridge/issues/190))
- **Seven more device profiles marked as tested:** the ClubSport F1 Esports V2, ClubSport Porsche 918 RSR, ClubSport Universal Hub V2 + Button Module Endurance, ClubSport Universal Hub V2 + Button Module Rally, CSL Elite P1 (Xbox), CSL Universal Hub and GT DD PRO are now listed as tested and no longer show the unverified-profile notice (16 tested, 12 unverified). ([#222](https://github.com/kelchm/FanaBridge/pull/222))
- **Documentation updates:** clarified display types and hub selection in [Supported Devices](docs/supported-devices.md), corrected the tuning report byte layout in the protocol reference, and clarified USB product IDs and the SRM Conversion Kit ITM limitation in the device reference. ([#194](https://github.com/kelchm/FanaBridge/pull/194), [#197](https://github.com/kelchm/FanaBridge/pull/197), [#199](https://github.com/kelchm/FanaBridge/pull/199))
- Internal: merged-plugin smoke test now verifies the SimHub members Control Mapper uses, settings snapshot updates preserve unrelated fields automatically, and CI now builds against SimHub 9.13.11 with Dependabot and scheduled NuGet vulnerability audits. No functional or install impact. ([#188](https://github.com/kelchm/FanaBridge/pull/188), [#191](https://github.com/kelchm/FanaBridge/pull/191), [#203](https://github.com/kelchm/FanaBridge/pull/203), [#218](https://github.com/kelchm/FanaBridge/pull/218), [#219](https://github.com/kelchm/FanaBridge/pull/219), [#220](https://github.com/kelchm/FanaBridge/pull/220), [#221](https://github.com/kelchm/FanaBridge/pull/221))

## v0.8.0 - 2026-12-06

**Requires SimHub 9.13.4 or later.** Update SimHub before updating FanaBridge: on older versions, ITM displays stop working.

### Added
- **More hubs and button modules work out of the box.** The ClubSport Universal Hub V2 with the Button Module Endurance (ITM) or Rally, and the ClubSport Universal Hub for Xbox One with the Button Module Endurance, now have built-in profiles. Four hubs get a device of their own for their 3-digit display when no module is fitted: the ClubSport Universal Hub, ClubSport Universal Hub V2, ClubSport Universal Hub for Xbox One and CSL Universal Hub. All of these are marked unverified until someone confirms them on hardware. The same button module can now be added for more than one hub, and SimHub's Add-device list shows each hub + module device under its module. A hub carrying a module FanaBridge doesn't recognize is shown as an unknown module and left alone unless there is a profile for it. ([#161](https://github.com/kelchm/FanaBridge/pull/161), [#162](https://github.com/kelchm/FanaBridge/pull/162), [#163](https://github.com/kelchm/FanaBridge/pull/163), [#165](https://github.com/kelchm/FanaBridge/pull/165), [#166](https://github.com/kelchm/FanaBridge/pull/166); closes [#16](https://github.com/kelchm/FanaBridge/issues/16) and [#133](https://github.com/kelchm/FanaBridge/issues/133))
- **Base lighting for button LEDs.** On wheels and modules with color button LEDs (Podium Steering Wheel BMW M4 GT3, GT Steering Wheel Extreme, and the Button Module Rally on either hub), the LEDs tab starts with a Base lighting section: a picture of the device to set each button's color, whether SimHub shows those colors always, only during a game or never, and whether the buttons stay lit or turn off when SimHub closes. The wheel powers on the same way. Existing devices start with the default colors, so buttons that used to sit dark between effects now show them. ([#182](https://github.com/kelchm/FanaBridge/pull/182))
- **The Fanatec logo on basic OLED displays.** Wheels and the Button Module Rally with a basic OLED display can show the firmware's Fanatec logo, normal or inverted, while a game is running, when none is, or both. ([#172](https://github.com/kelchm/FanaBridge/pull/172), closes [#126](https://github.com/kelchm/FanaBridge/issues/126))
- **Class position and class size on ITM displays**, for multi-class sessions. ([#169](https://github.com/kelchm/FanaBridge/pull/169), closes [#112](https://github.com/kelchm/FanaBridge/issues/112))
- **SimHub controls for changing ITM pages.** Any button bound in SimHub's Controls and Events can step through ITM pages or jump straight to one, without the wheel's tuning button combination. ([#170](https://github.com/kelchm/FanaBridge/pull/170), closes [#123](https://github.com/kelchm/FanaBridge/issues/123))
- **ITM Recovery (experimental).** An option on the Screen page brings the ITM page back when other software switches ITM off or moves the display to the Legacy page, during a game or just after a wheel or hub is attached or Fanatec's background service starts. It waits for the service to finish first, and leaves a Legacy page picked with the tuning-menu button alone. See [Running alongside Fanatec's software](https://github.com/kelchm/FanaBridge/blob/main/docs/fanatec-software.md). ([#171](https://github.com/kelchm/FanaBridge/pull/171), [#176](https://github.com/kelchm/FanaBridge/pull/176), [#177](https://github.com/kelchm/FanaBridge/pull/177), [#178](https://github.com/kelchm/FanaBridge/pull/178))

### Changed
- **The Screen page says what happens in a game and out of one.** One choice covers what the display shows while a game runs, and another what it shows when no game is running: blank the display, keep the ITM page up, or show the Fanatec logo, optionally for a set number of minutes. On ITM devices the Basic (Legacy) display has its own section, which can also be set to Nothing. Defaults keep v0.7.0's behavior. ([#174](https://github.com/kelchm/FanaBridge/pull/174), [#176](https://github.com/kelchm/FanaBridge/pull/176), [#184](https://github.com/kelchm/FanaBridge/pull/184))
- **ITM displays are no longer experimental.** ITM Recovery keeps its experimental label. ([#187](https://github.com/kelchm/FanaBridge/pull/187))
- **More wheels confirmed by their owners:** the ClubSport RS, ClubSport Formula V3 and CSL Elite P1 (PS4) are now listed as tested, and the ClubSport BMW M3 GT2 V2 no longer shows the unverified-profile notice. ([#160](https://github.com/kelchm/FanaBridge/pull/160), [#187](https://github.com/kelchm/FanaBridge/pull/187))
- **Reporting an issue.** The Settings page has one **Open a GitHub Issue** link next to Copy Debug Info, which opens forms for bug reports, wheel compatibility, profile submissions and feature requests. ([#167](https://github.com/kelchm/FanaBridge/pull/167), [#168](https://github.com/kelchm/FanaBridge/pull/168), closes [#127](https://github.com/kelchm/FanaBridge/issues/127))
- Internal: source and tests reorganized around domain-aligned namespaces, the merged plugin artifact checked in CI before packaging, a threading contract documented, an opt-in HID report trace and a hardware lab for rig testing. No functional or install impact. ([#103](https://github.com/kelchm/FanaBridge/pull/103), [#145](https://github.com/kelchm/FanaBridge/pull/145), [#148](https://github.com/kelchm/FanaBridge/pull/148), [#151](https://github.com/kelchm/FanaBridge/pull/151), [#152](https://github.com/kelchm/FanaBridge/pull/152); closes [#102](https://github.com/kelchm/FanaBridge/issues/102) and [#104](https://github.com/kelchm/FanaBridge/issues/104))

### Fixed
- **Button LEDs no longer power on dark.** FanaBridge saved almost every button LED frame to the wheel as its power-on colors, usually the black frame SimHub sends when idle or closing. It now saves only the Base lighting, and only when it changes; the first connect after updating repairs a wheel left saved dark. ([#182](https://github.com/kelchm/FanaBridge/pull/182))
- **A wheel or hub attached while ITM is off now drops to the basic display.** Fanatec's software could switch ITM back on just after a hot-swap, leaving the display stuck on the ITM Legacy page. ITM start-up is also steadier on a freshly seated wheel or hub. ([#176](https://github.com/kelchm/FanaBridge/pull/176), [#185](https://github.com/kelchm/FanaBridge/pull/185))
- **LED frames are retried after a failed write**, so an unchanged frame no longer stays lost after a silent write failure, and overlapping LED writes can no longer mix two frames. ([#144](https://github.com/kelchm/FanaBridge/pull/144), closes [#79](https://github.com/kelchm/FanaBridge/issues/79) and [#80](https://github.com/kelchm/FanaBridge/issues/80))
- **Deleting a wheel's last profile, or switching to one without LEDs or a display, stops output cleanly** while the device stays connected and keeps its settings. ([#155](https://github.com/kelchm/FanaBridge/pull/155), [#156](https://github.com/kelchm/FanaBridge/pull/156), closes [#137](https://github.com/kelchm/FanaBridge/issues/137))
- **Wheel profiles resolve the same way everywhere.** Two profiles sharing an ID no longer resolve differently depending on where they are looked up, and a profile without a wheel code no longer matches any unrecognized wheel. ([#136](https://github.com/kelchm/FanaBridge/pull/136), [#140](https://github.com/kelchm/FanaBridge/pull/140), closes [#81](https://github.com/kelchm/FanaBridge/issues/81) and [#138](https://github.com/kelchm/FanaBridge/issues/138))
- SimHub's Add-device picker lists the attached wheel or hub as found. Before, a ClubSport Wheel Base V2 listed every FanaBridge device and other bases listed none. ([#141](https://github.com/kelchm/FanaBridge/pull/141), closes [#139](https://github.com/kelchm/FanaBridge/issues/139))
- The restart notice now shows when a profile switch leaves a device's settings tabs on the previous profile. ([#143](https://github.com/kelchm/FanaBridge/pull/143), closes [#134](https://github.com/kelchm/FanaBridge/issues/134))
- Turning off the Control Mapper integration no longer stops Control Mapper input until SimHub restarts. ([#135](https://github.com/kelchm/FanaBridge/pull/135), closes [#132](https://github.com/kelchm/FanaBridge/issues/132))
- The Button Module Rally's button LED names now match the buttons they belong to. ([#182](https://github.com/kelchm/FanaBridge/pull/182))
- Profiles saved by the profile wizard now include every required LED field, so they validate against the profile schema. ([#131](https://github.com/kelchm/FanaBridge/pull/131))

## v0.7.0 - 2026-08-08

### Added
- **Automatic update checks and one-click updates.** FanaBridge checks GitHub for new releases at startup and can install an update from its settings page, ready for a SimHub restart. Update checks can be turned off in About, and installations that cannot be completed automatically fall back to the release download page. ([#96](https://github.com/kelchm/FanaBridge/pull/96), closes [#95](https://github.com/kelchm/FanaBridge/issues/95))
- **Basic segment displays can now be left to another application.** Display Mode "None" hands off the display while FanaBridge continues driving the LEDs; it was previously available only for the legacy page of ITM wheels. ([#97](https://github.com/kelchm/FanaBridge/pull/97))

### Fixed
- **Devices now behave correctly while FanaBridge is unavailable.** Settings are preserved, disabled devices stop output and darken, status stays in sync without log spam, and devices recover when the plugin returns. Profile overrides also produce the correct LED editor after restart. ([#89](https://github.com/kelchm/FanaBridge/pull/89), [#90](https://github.com/kelchm/FanaBridge/pull/90); fixes [#91](https://github.com/kelchm/FanaBridge/issues/91), [#92](https://github.com/kelchm/FanaBridge/issues/92), and [#94](https://github.com/kelchm/FanaBridge/issues/94))
- RevStripe colors now work correctly on the CSL Elite P1 (Xbox and PlayStation) and CSL Elite WRC wheels. Legacy LED mode switching, color encoding, and channel clearing were corrected along with the affected profiles. ([#84](https://github.com/kelchm/FanaBridge/pull/84), closes [#76](https://github.com/kelchm/FanaBridge/issues/76), [#78](https://github.com/kelchm/FanaBridge/issues/78), and [#82](https://github.com/kelchm/FanaBridge/issues/82))
- GT DD Pro rev LEDs are now driven as fixed-color on/off LEDs instead of unsupported per-LED colors. ([#93](https://github.com/kelchm/FanaBridge/pull/93), closes [#77](https://github.com/kelchm/FanaBridge/issues/77))

## v0.6.0 - 2026-07-14

### Changed
- ITM display reworked for reliable page switching and automatic recovery (experimental): page changes are confirmed by the display instead of sent blind, a stuck display self-recovers, fields clear cleanly outside a game, and the starting-page setting re-applies each game start. Device Status shows the live ITM state and warns when Fanatec's own software is running alongside FanaBridge. ([#69](https://github.com/kelchm/FanaBridge/pull/69))
- Internal: the device stack now lives in a separate `FanaBridge.Core` project, merged into the shipped `FanaBridge.dll` at package time — installation is unchanged. ([#67](https://github.com/kelchm/FanaBridge/pull/67))
- Internal: repository reorganized (`src`/`tests`/`scripts`) with build, test-seam, and CI improvements — no functional or install impact. ([#58](https://github.com/kelchm/FanaBridge/pull/58), [#61](https://github.com/kelchm/FanaBridge/pull/61), [#62](https://github.com/kelchm/FanaBridge/pull/62), [#66](https://github.com/kelchm/FanaBridge/pull/66))

### Fixed
- Gear now renders on Formula V3 and GT Extreme wheels, which declare the gear field as text rather than a number. ([#68](https://github.com/kelchm/FanaBridge/pull/68), fixes [#70](https://github.com/kelchm/FanaBridge/issues/70))
- ITM bring-up, page changes, and "/total" suffixes are retried when the wheel briefly declines a write, so the display no longer streams to a session that never started. ([#60](https://github.com/kelchm/FanaBridge/pull/60))
- Display-type and ITM device-id profile overrides now take effect live, without a restart. ([#64](https://github.com/kelchm/FanaBridge/pull/64))
- Control Mapper integration failures now show a clear status line instead of stopping silently, and a transient startup hiccup no longer disables it for the session. ([#63](https://github.com/kelchm/FanaBridge/pull/63))
- Pulling a wheel mid-session no longer logs a warning every second (a re-armed SRM Conversion Kit ping loop). ([#65](https://github.com/kelchm/FanaBridge/pull/65))
- Fixed an LED-pipeline stall when a profile changed mid-write, wrong LED bindings after changing counts via Back in the profile wizard, and the 7-segment display test fighting live gear/speed. ([#60](https://github.com/kelchm/FanaBridge/pull/60))

## v0.5.0 - 2026-07-07

### Added
- **ITM telemetry display support (experimental).** Wheels and button modules with Fanatec's graphical ITM display now show live SimHub telemetry, driven natively over HID with no dependency on the Fanatec software. FanaBridge streams values for whichever page is on screen — Lap Info (speed, gear, lap, position, gaps to the cars ahead/behind), Fuel/ERS/DRS, Car Settings, Lap Times, and Tire Temps — and the wheel's display button switches between them. Outside of a game the fields show placeholders instead of holding the last frame. Per-device screen options cover turning the ITM display on/off, the page shown on connect, "/total" suffixes on the lap and position fields, and what the legacy page shows (the classic gear/speed modes, or nothing). See [Supported Devices](docs/supported-devices.md) for the ITM-capable devices and their testing status. ([#40](https://github.com/kelchm/FanaBridge/pull/40), [#44](https://github.com/kelchm/FanaBridge/pull/44), [#48](https://github.com/kelchm/FanaBridge/pull/48); closes [#6](https://github.com/kelchm/FanaBridge/issues/6))
- **One-click device add from the settings page.** A detected wheel or hub still has to be added as a SimHub device before any LED or display output works — a step that's easy to miss after installing. The Device Status section now shows a prompt whenever the attached wheel/hub isn't in SimHub's device list yet, with an **Add to SimHub** button that adds it on the spot ([#49](https://github.com/kelchm/FanaBridge/pull/49))

### Fixed
- **SRM Conversion Kit wheels are detected again.** A Fanatec wheel/hub run through an SRM Conversion Kit no longer sits at "Connecting…" — FanaBridge recovers the wheel's identity from the conversion kit when the base doesn't emit the usual Fanatec system report (regressed in v0.4.0). The genuine-hardware detection path is unchanged. ([#47](https://github.com/kelchm/FanaBridge/pull/47), fixes [#52](https://github.com/kelchm/FanaBridge/issues/52))
- **Changing the active game in SimHub no longer kills all LED and display output.** SimHub restarts its plugin manager in-process on every game change, and FanaBridge used to be torn down and rebuilt while SimHub's device instances kept writing into the disposed connection — everything went dark (while still showing *Connected*) until SimHub itself was restarted. FanaBridge now survives the restart with its hardware connection intact ([#51](https://github.com/kelchm/FanaBridge/issues/51))
- Device instances now rebind to the live hardware core if the plugin is ever replaced in-process (e.g. disabled and re-enabled), instead of silently driving a dead transport
- **SimHub no longer freezes when changing wheels with the Control Mapper integration enabled.** Swapping the wheel or hub could deadlock FanaBridge against SimHub's UI thread, which SimHub surfaced as an "Abnormal Inactivity" watchdog kill of the plugin ([#53](https://github.com/kelchm/FanaBridge/pull/53))
- **FanaBridge no longer floods the SimHub log with timeout errors.** Wheel input was polled once per telemetry frame, and each idle poll logged a ~60-line timeout error — growing the log by several MB per minute while everything worked normally. Input is now read by a dedicated per-connection thread that waits for data instead of polling. The same rework stops inbound reports from being lost while SimHub stalls (e.g. during a game change) and reconnects automatically if the USB read path errors out ([#55](https://github.com/kelchm/FanaBridge/pull/55))
- **The display no longer keeps showing the last telemetry after a game exits.** SimHub keeps the final telemetry values around after a game ends, so the wheel used to hold the last gear/speed indefinitely. FanaBridge now blanks the display when the game stops running, retrying until the wheel accepts the write ([#54](https://github.com/kelchm/FanaBridge/issues/54))
- The 7-segment display no longer marks a gear/speed as shown when the write never reached the wheel, so a briefly unavailable transport can't freeze the display on a stale value
- A device's LED module no longer stays permanently unbuilt if SimHub asked for it before FanaBridge finished initializing

## v0.4.0 - 2026-07-01

### Changed
- **Device detection is now handled entirely by FanaBridge over HID** — wheel, hub, and module identity is read straight from the wheelbase (the col03 `FF 08` system report), dropping the dependency on SimHub's Fanatec SDK integration (`SimHub.FanatecManaged.dll`).

### Added
- **Control Mapper Integration (experimental)**: SimHub's Control Mapper can keep separate button mappings per wheel, but only for wheels its built-in support recognizes. FanaBridge now supplies its own wheel identity to Control Mapper, extending that per-rim recognition to Fanatec wheels and bases SimHub can't identify on its own (Podium DD, newer wheels). On by default, but a no-op unless Control Mapper's own "Recognize Individual Wheels" setting is also on (the settings page flags it when it isn't); SimHub still wins for wheels it already recognizes, so existing mappings are untouched.
- **Device Status** now shows the connected hardware as a `wheelbase › wheel/hub › module` chain with friendly names and a live connection indicator; unrecognized hardware shows its raw identity byte.
- **Copy Debug Info** copies a read-only report (HID interfaces, decoded identity, the raw `FF 08` bytes, the DirectInput controllers Control Mapper sees, and a Control Mapper resolution snapshot) to the clipboard for bug reports — no need to close SimHub or run a separate tool.
- A disconnected device now shows *why* (no device found, interface in use, lost connection, …).

### Fixed
- Detection now covers hardware SimHub's Fanatec SDK couldn't identify — Podium DD wheelbases and newer wheels such as the ClubSport Formula V3 are now recognized, both for FanaBridge's own device matching and for the Control Mapper integration.

## v0.3.2 - 2026-06-22

### Fixed
- Button LEDs on the GT Steering Wheel Extreme (GTSWX) now work when "Individual LEDs profiles" is disabled. The button LED region was mapped with the wrong offset, so button lighting only worked in individual-LEDs mode ([#34](https://github.com/kelchm/FanaBridge/pull/34), fixes [#29](https://github.com/kelchm/FanaBridge/issues/29))

### Changed
- GT Steering Wheel Extreme (GTSWX) profile marked as verified

## v0.3.1 - 2026-06-18

### Fixed
- Speed display now follows the km/h vs mph unit set in SimHub instead of always showing km/h, by reading `SpeedLocal` rather than `SpeedKmh` ([#27](https://github.com/kelchm/FanaBridge/issues/27))

## v0.3.0 - 2026-03-28

### Added
- **Legacy LED support (col01)**: wheels with on/off rev LEDs, 3-bit color rev LEDs, RevStripe, and legacy flag LEDs are now controllable via SimHub
- Device logos for all newly profiled wheels
- Wheel type alias mapping to handle SDK naming divergence (e.g., BENTLEY → PSWBENT)
- Settings UI shows detected hardware capabilities for the connected wheel
- Restart prompt when a profile change requires it
- [Supported Devices](docs/supported-devices.md) documentation page

### New Wheel Support
- ClubSport Steering Wheel BMW M3 GT2
- ClubSport Steering Wheel BMW M3 GT2 V2
- ClubSport Steering Wheel F1 Esports V2
- ClubSport Steering Wheel Formula Carbon
- ClubSport Steering Wheel Formula V3
- ClubSport Steering Wheel Porsche 918 RSR
- ClubSport Steering Wheel RS
- CSL Elite Steering Wheel McLaren GT3 V1.0
- CSL Elite Steering Wheel McLaren GT3 V2
- CSL Elite Steering Wheel P1 for Xbox One
- CSL Elite Steering Wheel P1 for PlayStation 4
- CSL Elite Steering Wheel Porsche Vision GT
- CSL Elite Steering Wheel WRC
- CSL Steering Wheel GT3
- GT Steering Wheel PRO
- GT Steering Wheel Extreme
- Podium Steering Wheel Bentley GT3

### Changed
- LED channel naming reworked for clarity (`revRgb`, `flagRgb`, `buttonRgb`, `legacyRevOnOff`, `legacyRev3Bit`, `legacyRevStripe`)
- Profile schema updated to v2
- Documentation reorganized into `docs/reference/`

## v0.2.1 - 2026-03-18

### New Wheel Support
- ClubSport Steering Wheel Formula V2.5 (CSSWFORMV2)

## v0.2.0 - 2026-03-16

### Added
- **Wheel Profile Wizard**: 8-step dialog that probes hardware to generate custom profiles for unsupported wheels
- **JSON Wheel Profiles**: device capabilities are now defined in editable JSON files; user-created profiles are supported alongside built-ins
- **Encoder tuning** (experimental): read and set encoder mode (Encoder / Pulse / Constant / Auto) from plugin settings
- Profile picker in settings when multiple profiles match the connected wheel
- Settings UI actions: delete custom profile, "Open Profiles Folder", "Contribute to GitHub"

### Fixed
- Green color corruption on Button Module Rally hardware
- `GearAndSpeed` display mode: gear now shows as a 2-second overlay after each shift, then reverts to speed
- LED settings not persisting between sessions

### New Wheel Support
- Podium Hub + Button Module Endurance

## v0.1.0 - 2026-02-23 (beta)

### Added
- Initial public beta release
- Fanatec wheel detection via SDK (wheel type + button module identification)
- Button LED control: full RGB565 color and 8-level intensity per LED
- 7-segment display control: gear, speed, and custom text modes
- SimHub Devices integration: each wheel type appears as a separate device with LED profile support
- Automatic device reconnection on disconnect/hot-plug
- Settings UI with connection status, wheel info, and reconnect button
- Device logo support for recognized wheels

### Supported Wheels
- Podium Steering Wheel BMW M4 GT3
- Podium Hub + Button Module Rally
