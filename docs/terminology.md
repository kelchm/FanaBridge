# Terminology

A reference glossary for Fanatec ecosystem concepts as used in this documentation and the FanaBridge codebase. Intended as a grounding reference for both human contributors and LLM agents.

---

## Hardware

### Wheelbase
The motor unit that connects to the host PC via USB. All HID communication flows through the wheelbase — it acts as the communication bridge between the host and all attached peripherals (wheels, hubs, modules). Provides force feedback. Identified by the [system report](#system-report-identity) BaseType byte (`0x02`). See [Wheelbases](reference/devices.md#wheelbases).

### Wheel
A self-contained steering wheel rim with built-in controls. Some wheels accept a [paddle module](#apm-advanced-paddle-module). Only hubs accept [button modules](#button-module). Wheels and hubs share the same [system report](#system-report-identity) byte (`0x18`). See [Wheels](reference/devices.md#wheels).

### Hub
A mounting platform with an **active** PCB/MCU and a quick-release connection to the wheelbase. Designed for attaching third-party or custom steering wheels. Module-capable hubs have a USB-C interface for connecting a **button module** (not all hubs accept one). A hub's effective capabilities are **compositional** — the combination of its own native features plus whatever module is attached. Identified by the [system report](#system-report-identity) wire code (byte `0x18`), the same code space as wheels. See [Hubs](reference/devices.md#hubs).

### Button Module
An accessory that attaches to a **hub** (never a standalone wheel) via USB-C. Provides LEDs, displays, buttons, and encoders. The module's capabilities become the hub's effective capabilities. Identified by the [system report](#system-report-identity) module byte (`0x1F`). See [Button Modules](reference/devices.md#button-modules) for specific modules and their capabilities.

### APM (Advanced Paddle Module)
The [Podium Advanced Paddle Module](https://www.fanatec.com/us/en/p/sim-racing-accessories/P_APM/podium-advanced-paddle-module) adds shifters and analog clutch paddles. [Compatible hardware](https://help.fanatec.com/hc/en-us/articles/48647345990801-Paddle-Module-FAQ) includes the Podium Hub, ClubSport Universal Hub V2 and several standalone wheels, including the ClubSport Formula V2.5 and V3.

### Compositional Capability Model
The principle that a hub's effective capabilities are determined by the combination of its native features plus the attached module's features. This is not hardcoded to specific modules — if a new module were released, any compatible hub would gain its capabilities. See [Button Modules](reference/devices.md#button-modules).

---

## Displays

### LED 7-Segment Display
A physical display using discrete LED segments to render 3 digits. Found on older wheels. Controlled via the col01 7-segment protocol. Cannot display arbitrary graphics. Not ITM-capable.

### OLED (Basic)
A dot-matrix OLED display (typically ~1") that renders 7-segment-style content only. Addressed via the same col01 7-segment protocol as physical LED 7-segment displays. Not ITM-capable. The SDK planned a dedicated "SmallOLED" ITM mode for these displays but it is disabled in current firmware.

### OLED (ITM)
A larger dot-matrix OLED display capable of full ITM telemetry dashboards via col03. Can also operate in legacy mode (7-segment-style content via col01). See [Display Capabilities](reference/devices.md#display-capabilities) for the per-device matrix.

### LCD
A graphical LCD display. ITM-capable. See [Display Capabilities](reference/devices.md#display-capabilities).

### ITM Display
Any display capable of showing multi-page telemetry dashboards via the col03 ITM protocol. Supported on certain wheelbases, wheels, and button modules. See [ITM Display Protocol](reference/protocol.md#0x05--itm-display).

### Legacy Mode
The last ITM page on an ITM-capable display. Renders 7-segment-style content (gear number, speed) and is addressed via the col01 7-segment protocol. This is not a separate protocol mode — it is an ITM page that the firmware uses when no telemetry data is being sent. Sometimes called "basic mode" in FanaBridge.

### Display Ownership
A mechanism (subcmd `0x18`) allowing the host to explicitly take or release control of a display. When the firmware needs to show its own content (e.g., during CBP adjustment or tuning menu navigation), the host should release ownership. See [Display Ownership](reference/protocol.md#0x18--display-ownership).

---

## LEDs

### Rev LEDs
RPM / shift indicator LEDs, typically a strip of 9 LEDs across the top of a wheel or module. Can be individually-addressable (per-LED on/off or per-LED RGB color) depending on the device. Not all wheels have them. See [LED Control](reference/protocol.md#0x01--led-control).

### Flag LEDs
Status / warning indicator LEDs. Found on select wheels and modules. See [devices](reference/devices.md#flag-leds) for the support matrix.

### Button LEDs
Per-button backlight LEDs. Found on some wheels and modules. Driven on col03 by two reports, one for colors and one for intensities, each applying on its own. Each report ends in a save flag that also makes it the wheel's power-on state. FanaBridge's running frames leave it clear; it sets it only when it saves the Base Lighting as the power-on lighting. See [Power-on state](reference/protocol.md#power-on-state-save-flags).

### Base Lighting
What a wheel's button and encoder LEDs show when no effect lights them: the first layer of the device's LEDs tab, with SimHub's button effects drawn on top. Its **Base lighting** section, which replaces SimHub's own lighting presets, sets one color per button LED (a brightness for brightness-only encoder rings) in an editor on the device photo, starting from the profile's `defaultColor` values and full brightness for encoder rings, whose color (`fixedColor`) is fixed; whether SimHub shows them always, only during a game, or not at all; and whether the wheel keeps them or goes dark once SimHub closes. FanaBridge saves that last choice to the wheel as its power-on lighting. See [Button Lighting](button-lighting.md).

### RevStripe
A single-color LED strip (not individually-addressable) found on a small number of wheels. Controlled as a single unit with RGB333 color encoding. Uses inverted enable semantics (`0x00` = on, `0x01` = off). See [devices](reference/devices.md#revstripe) for the specific wheels.

### Encoder LEDs
LEDs associated with rotary encoders. Some are ordinary color button LEDs (`buttonRgb`), like the PBMR's. Others, like the PSWBMW's three rings, are brightness-only (`buttonAuxIntensity`): set through the extra slots of the button intensity payload on col03, with a fixed color of their own (`fixedColor`), so intensity 0 is the only way to turn them off. The PSWBMW's rings always come on bright at power-on, whatever was saved.

---

## Color Encodings

### RGB565
16-bit color encoding: 5 bits red, 6 bits green, 5 bits blue. Stored big-endian in col03 reports. Used by the modern LED protocol for per-LED color on RGB-capable devices. ~65K colors.

### RGB555
15-bit color encoding: 5 bits per channel. Slightly reduced color range vs RGB565 (green channel has 5 bits instead of 6).

### RGB333
9-bit color encoding: 3 bits per channel, packed across 2 bytes. Used by the legacy col01 LED protocol for RevStripe color. 512 values are representable, but no hardware tested to date renders more than the eight fully saturated combinations — seven colors plus off. Official software emits no others, and at least one of the remainder switches the rim into pattern mode. See [RGB333 Color Encoding](reference/protocol.md#rgb333-color-encoding).

---

## HID Protocol

### col01
The legacy 8-byte HID collection. Used for: 7-segment display commands, legacy LED control, clutch bite point, display ownership, and the report trigger mechanism. All col01 output reports use the `[ReportID, 0xF8, 0x09, ...]` framing. The report ID is device-specific and assigned at initialization: use `0x01` on col03-capable devices and `0x00` on col01-only devices.

### col02
The 8-byte input HID collection. Carries button states, encoder positions, and axis values from device to host. Read by the OS HID driver and exposed as a standard game controller. Not directly controlled by the host.

### col03
The modern 64-byte HID collection. Used for: modern LED control (RGB565), ITM display commands, and tuning menu read/write. All col03 output reports start with `0xFF`. Not all devices support col03 — older wheelbases and wheels operate exclusively through col01.

### Collection Routing
col01 and col03 are separate HID interfaces. The host opens and writes to each independently. The Fanatec SDK provides a single send path that uses the first byte of the application buffer as a routing hint (`0xFF` → col03, anything else → col01), but this is an SDK convenience — on the wire, the collection is determined by which interface the host writes to.

### Command Class
The second byte of a col03 report, identifying the protocol domain: `0x01` = LED control, `0x02` = ITM enable, `0x03` = tuning menu, `0x05` = ITM display (mode gate, page set, param defs, value updates, display reset), `0x08` = system report (identity).

### Report Trigger
A general-purpose, SubId-parameterized notification mechanism using col01 reports — not specific to any single function. Sends an ON/OFF pair: `[RID, F8, 09, 01, 06, FF, <SubId>, 00]` followed by `[RID, F8, 09, 01, 06, 00, 00, 00]`. The SubId selects the purpose: 1 = button-module re-detect, 2 = clutch bite point, 3 = legacy hardware-identity (superseded by the system report on modern bases). See [Report Trigger](reference/protocol.md#0x06--report-trigger--ack).

### System Report (Identity)
The identity/configuration report a modern col03-capable wheelbase emits, beginning `0xFF 0x08`. It carries the wheelbase code (byte `0x02`), the attached wheel/hub code (byte `0x18`), and button-module presence (byte `0x1F`). Enabled with `FF 08 01 FF` (push-on-change) and requested once with `FF 08 02`; the base then pushes a fresh report on every attachment change. This is how FanaBridge identifies connected hardware. See [System Report (Identity)](reference/protocol.md#0x08--system-report-identity).

### Save Flag
The byte after a button LED report's payload (byte 27 for colors, byte 18 for intensities). `0x01` asks the wheel to keep the report as its power-on state; the report applies live either way. Earlier FanaBridge documentation called it a staged commit, which hardware testing disproved. See [Power-on state](reference/protocol.md#power-on-state-save-flags).

---

## Tuning & Configuration

### Tuning Menu
The wheelbase menu for steering angle, force feedback, damping and other settings. The [tuning protocol](reference/protocol.md#0x03--tuning-menu) uses col03 command class `0x03`. A WRITE carries the whole setup, so changing one field requires a [read-modify-write cycle](reference/protocol.md#read-modify-write-pattern).

### Setup Slot
A set of tuning values stored on the wheelbase. The Advanced menu offers Auto Setup and Setups 1–5. The Standard menu offers Auto Setup and Custom. The [setup byte](reference/protocol.md#setup-byte) identifies both the menu and the slot.

### MPS (Multi-Position Switch)
The setting that determines how rotary switches report their positions. Each setup has its own mode (Encoder, Pulse, Constant or Auto). See the [tuning field table](reference/protocol.md#tuning-payload-structure).

<a id="apm-advanced-paddle-mode"></a>

<a id="analogue-clutch-paddle-mode"></a>

### Analog clutch paddle mode
**ACP** controls how the analog clutch paddles behave, whether they are built into the wheel or supplied by an [APM](#apm-advanced-paddle-module). Depending on the [wheel](reference/devices.md#analog-clutch-paddle-mode), select the mode with a dedicated switch or in the tuning menu.

Older Fanatec software used **APM** for analog paddle mode. [Fanatec later changed the abbreviation to ACP](https://forum.fanatec.com/topic/6790-fanatec-driver-431beta-for-csl-csw-and-podium-wb-all-wheels/). This guide uses **APM** for the [physical module](#apm-advanced-paddle-module).

### CBP (Clutch Bite Point)
The engagement threshold for analog clutch paddles, from 0 to 100. The [clutch bite point command](reference/protocol.md#0x17--set-clutch-bite-point) uses col01 independently of the col03 tuning report.

---

## ITM (Intelligent Telemetry Mode)

### ITM
The telemetry display system that shows multi-page dashboards on compatible displays — live speed, gear, lap times, fuel, tire temps, and so on. See [ITM Display Protocol](reference/protocol.md#0x05--itm-display).

### ITM Device ID
A numeric identifier routing ITM commands to the correct physical display. Values: 1 = wheelbase display, 2 = steering wheel / SmallOLED (disabled in current firmware), 3 = button module or compatible wheel display (shared, mutually exclusive), 4 = dedicated wheel display. See [ITM Display — Supported Devices](reference/protocol.md#itm-supported-devices) for the specific device mapping.

### ParamDefs
Parameter definition reports (`FF 05 03 ...`) that tell the firmware what parameters will be displayed and in which slot positions. Required when using raw HID (FanaBridge approach). The SDK handles this internally.

### ValueUpdate
Parameter value reports (`FF 05 01 ...`) that send actual telemetry data for display. Each entry contains a handle, parameter ID, size, and value.

### Keepalive
Historically a periodic `FF 05 04 02 0B` packet thought to keep the ITM display alive. It is actually a [PageSet](reference/protocol.md#0x04--pageset) to 'device 2' (seemingly absent on current hardware); captures show the official software does not send it, and the ValueUpdate stream is what keeps the display fed. Hardware testing indicates the display has no idle timeout, so no keepalive is needed; FanaBridge no longer sends one.

### Page
An ITM display layout showing a specific set of telemetry parameters. Most devices have 6 pages (page 6 = legacy), some have 5 (page 5 = legacy). Pages contain SPEED and GEAR as persistent headers plus page-specific parameters. See [Page Layouts](reference/protocol.md#itm-page-layouts).

### Subscription Table
The firmware's internal table of up to 16 parameter slots. In the SDK approach, the host queries this table to learn what parameters the firmware expects. In the raw HID approach (FanaBridge), the host defines the slots directly via ParamDefs.

---

## SDK Concepts

### STEERINGWHEEL_TYPE
The SDK enum identifying all wheels and hubs. Uses a single enum for both categories despite them being physically distinct device types. At runtime FanaBridge identifies these devices by the byte-`0x18` wire code, an 8-bit space rather than a fixed enumeration. See [Wheels](reference/devices.md#wheels) and [Hubs](reference/devices.md#hubs).

### BASE_TYPE
The SDK enum identifying wheelbase models. Values 1–14, plus 99 = CSWV1 (legacy ClubSport Wheel Base V1). See [Wheel Bases](reference/devices.md#wheelbases).

### BUTTON_MODULE_TYPE
The SDK enum identifying button modules: 0 = none, 1 = PBME, 2 = PBMR.

### QueryInterface
The native SDK's mechanism for obtaining typed interface objects from a device. Different type IDs return different interface classes (e.g., type 6 = wheel rev LEDs, type 7 = flag LEDs, type 0xB = tuning menu, type 0xD = wheel commands / CBP).

### Native SDK
The Fanatec C++ DLLs (`EndorFanatecSdk64_VS2019.dll`, `EndorFanatecSdkLibAdaptor.dll`) that construct HID reports and perform device I/O. This is the authoritative source for protocol behavior.

### Managed SDK
The C# wrapper layer (`EndorFanatecSdkDll.dll`, `FanatecLib.dll`) that provides P/Invoke declarations to the native SDK. May be from an older SDK version than the native DLLs.

### GameControlService
The Fanatec application-layer service (FanaLab backend). Handles game telemetry, LED animations, ITM page management, and tuning UI.
