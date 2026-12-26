# Fanatec Devices

The Fanatec ecosystem consists of four hardware categories:

- **Wheelbases** — The motor unit that connects to the PC via USB and provides force feedback. All HID communication flows through the wheelbase.
- **Wheels** — Self-contained rims with built-in controls and a quick-release connection to the wheelbase. Some accept a paddle module. Only hubs accept button modules.
- **Hubs** — Active mounts for attaching third-party or custom steering wheels to a wheelbase. Some also provide a USB-C connection for a button module.
- **Button modules** — Attach to hubs via USB-C. Provide LEDs, displays, and additional buttons. A hub's effective capabilities are **compositional** — determined by the hub's native features plus the attached module's capabilities.

> **Note:** Wheels and hubs share one identity code space (the byte-`0x18` wire code); modules use a separate space (byte `0x1F`). The rule that only certain hubs accept a module is physical — it is not encoded in the identity bytes themselves.

## Table of Contents

- [Device Identification](#device-identification)
  - [Identification Hierarchy](#identification-hierarchy)
  - [Feature Capabilities](#feature-capabilities)
- [Wheelbases](#wheelbases)
  - [Known Wheelbases](#known-wheelbases)
  - [USB Product IDs](#usb-product-ids)
    - [SRM Conversion Kits](#srm-conversion-kits)
  - [Base ITM Display](#base-itm-display)
  - [col03 Capability](#col03-capability)
  - [Base Rev LEDs](#base-rev-leds)
- [Wheels](#wheels)
  - [Known Wheels](#known-wheels)
  - [Naming Conventions](#naming-conventions)
  - [Rev LEDs](#rev-leds)
  - [Flag LEDs](#flag-leds)
  - [RGB LED Support](#rgb-led-support)
  - [Button LEDs](#button-leds)
  - [Display Capabilities](#display-capabilities)
  - [Analog clutch paddle mode](#analog-clutch-paddle-mode)
  - [Wheel Protocol Summary](#wheel-protocol-summary)
- [Hubs](#hubs)
  - [Hub Types](#hub-types)
  - [Module Capabilities](#module-capabilities)
- [Button Modules](#button-modules)
  - [Compositional Capability Model](#compositional-capability-model)
  - [Module Types](#module-types)
  - [PBME (Podium Button Module Endurance)](#pbme-podium-button-module-endurance)
  - [PBMR (Podium Button Module Rally)](#pbmr-podium-button-module-rally)

---

## Device Identification

Fanatec wheelbases use USB vendor ID `0x0EB7`. A [product ID](#usb-product-ids) can narrow down the possibilities, but several models share an ID and a single base can change IDs when it switches modes.

### Identification Hierarchy

On bases that return a [system report](protocol.md#0x08--system-report-identity), read these fields to identify the hardware attached to the PC. Offsets start at the first byte of `FF 08`.

| Hardware | Report byte | How to interpret it |
|---|---|---|
| [Wheelbase](#known-wheelbases) | `0x02` | Use as a `BaseType` hint only if byte `0x03` is zero. Together these bytes encode `SystemConfig`. |
| [Wheel](#known-wheels) or [hub](#hub-types) | `0x18` | `0x00` means nothing is attached. Wheels and hubs share one set of codes. |
| [Button module](#module-types) | `0x1F` | On a hub, `0x00` means no module is attached. Any nonzero value means a module is attached, even if its model is unknown. |

**The tables list the codes known today.** The wheel or hub code occupies one byte. Most values in the low range are already assigned, and `0xFF` (`EXT_INFO`) is reserved for extended identification. If a code is missing from a table, keep the reported value so a new model can be identified later.

### Feature Capabilities

| Feature | Depends On | Protocol |
|---------|-----------|----------|
| Rev LEDs | Wheel type or attached module | col03 (modern) or col01 (legacy) |
| Flag LEDs | Wheel type or attached module | col03 or col01 |
| Button LEDs | Wheel type or attached module | col03 |
| RevStripe | Specific wheels only | col01 |
| 7-Segment Display | Wheel, hub, or module | col01 |
| ITM Display | Specific bases, wheels, or modules | col03 |
| Host access to tuning settings | Wheelbase with [col03](#col03-capability) and tuning support | col03 |
| Clutch Bite Point | Wheels/hubs with clutch paddles | col01 |

---

## Wheelbases

All Fanatec wheelbases connect to the host PC via USB and expose HID endpoints for control. The wheelbase handles force feedback and acts as the communication hub for attached steering wheels and button modules.

### Known Wheelbases

| SDK BaseType (decimal) | Code | Display Name | col03 Support | Tuning over USB | Base ITM |
|------------:|------|-------------|---------------|-------------|----------|
| 1 | CSWV2 | ClubSport Wheel Base V2 | No (inferred) | No | No |
| 2 | CSWV25 | ClubSport Wheel Base V2.5 | Yes (inferred) | Yes | No |
| 3 | CSLE_1_0 | CSL Elite Wheel Base (rev 1.0) | No (inferred) | No (inferred) | No |
| 4 | CSLE_1_1 | CSL Elite Wheel Base (rev 1.1) | No | No | No |
| 5 | CSLEPS4 | CSL Elite Wheel Base+ (PS4) | Yes | Yes | No |
| 6 | PDD1 | Podium Wheel Base DD1 | Yes | Yes | **Yes** |
| 7 | PDD1_PS4 | Podium Wheel Base DD1 (PS4) | Yes | Yes | **Yes** |
| 8 | PDD2 | Podium Wheel Base DD2 | Yes | Yes | **Yes** |
| 9 | GTDDPRO | GT DD PRO Wheel Base | Yes | Yes | No |
| 10 | CSLDD | CSL DD Wheel Base | Yes | Yes | No |
| 11 | CSDD | ClubSport DD Wheel Base | Yes | Yes | No |
| 12 | CSDDPlus | ClubSport DD+ Wheel Base | Yes | Yes | No |
| 13 | PDD25 | Podium Wheel Base DD | Yes | Yes | No |
| 14 | PDD25PLUS | Podium Wheel Base DD+ | Yes | Yes | No |
| 99 | CSWV1 | ClubSport Wheel Base V1 | No (inferred) | No (inferred) | No |

The SDK assigns a model number even to bases without a system report. For example, `CSLE_1_1` is model 4 in the SDK. On a base that returns `FF 08`, the low byte of `SystemConfig` can provide a [BaseType hint](#identification-hierarchy) when its high byte is zero.

**col03 Support** describes the HID collection exposed on Windows. **Tuning over USB** covers tuning through Fanatec's Windows software. The [Linux driver](https://github.com/gotzl/hid-fanatecff/blob/22b21121e66f34140002a9d8651dbe0a684d3ac3/hid-ftec.c#L1324-L1326) enables tuning for the CSL Elite (`0x0E03`). We haven't tested that path.

**Inferred** entries are estimates based on the hardware generation and known tuning support. [Fanatec documents PC tuning sync](https://forum.fanatec.com/news/introducing-fanalab-beta-version-available-now/page/2/) for the ClubSport V2.5 and CSL Elite+ (PS4), and excludes the ClubSport V2 and CSL Elite rev 1.1. The [tuning protocol](protocol.md#0x03--tuning-menu) uses col03. The ClubSport V1 and CSL Elite rev 1.0 predate the V2 and rev 1.1 respectively. We have no USB captures for these four models (ClubSport V1, V2, V2.5 and CSL Elite rev 1.0).

### USB Product IDs

The GT DD PRO, ClubSport DD+ and Podium DD all reported `0x0020`. The four ClubSport DD+ entries came from one wheelbase in different operating modes.

| Product ID | USB product string | Device and mode | BaseType |
|---|---|---|---|
| `0x0004` | `FANATEC Wheel` | ClubSport DD+, compatibility mode | Unread |
| `0x0005` | `FANATEC CSL Elite Wheel Base PlayStation 4` | CSL Elite Wheel Base+ (PS4) | 5 |
| `0x0006` | `FANATEC Podium Wheel Base DD1` | [Podium DD1](https://github.com/kelchm/FanaBridge/issues/118#issuecomment-6895194705) | 6 |
| `0x0020` | `FANATEC Wheel` | [GT DD PRO](https://github.com/kelchm/FanaBridge/issues/129#issuecomment-6954742467) | 9 |
| `0x0020` | `FANATEC Wheel` | ClubSport DD+, PC mode | 12 |
| `0x0020` | `FANATEC Wheel` | [Podium DD](https://github.com/kelchm/FanaBridge/issues/122#issuecomment-6911691079) | 13 |
| `0x0E03` | `FANATEC CSL Elite Wheel Base` | [CSL Elite](https://github.com/kelchm/FanaBridge/issues/36#issuecomment-5199187514), including [rev 1.1](#col03-capability) | No col03 collection |
| `0x0E04` | `FANATEC WHEEL(CSL E WB PS4 Comp. Mode)` | ClubSport DD+, PS4 compatibility mode | Unread |
| `0x0E07` | `FANATEC WHEEL(PS5 MODE)` | ClubSport DD+, PS5 mode | Unread |

The [Linux `hid-fanatecff` driver](https://github.com/gotzl/hid-fanatecff/blob/22b21121e66f34140002a9d8651dbe0a684d3ac3/hid-ftec.h#L14-L24) lists four more pairings for which we have no capture.

| Product ID | Additional device |
|---|---|
| `0x0001` | ClubSport Wheel Base V2 |
| `0x0004` | ClubSport Wheel Base V2.5 |
| `0x0007` | Podium DD2 |
| `0x0020` | CSL DD |

#### SRM Conversion Kits

> **[No known SRM Conversion Kit firmware supports ITM](https://github.com/kelchm/FanaBridge/issues/74).** Even on an ITM-capable wheel, display output through the kit is limited to basic functions such as gear and speed.

An SRM Conversion Kit emulates a Fanatec wheelbase for both the attached wheel and the PC. That includes reporting a Fanatec USB product ID to the PC. The following combinations were observed on individual kits.

| Kit firmware | USB product ID | USB product string | System report observed |
|---|---|---|---|
| 5.25 | `0x0005` | `FANATEC CSL Elite Wheel Base` | None |
| 6.10 | `0x0005` | `FANATEC CSL Elite Wheel Base` | None |
| 6.12 | `0x0005` | `FANATEC CSL Elite Wheel Base` | One of two captures, BaseType 5 |
| 7.06 | `0x0020` | `Fanatec Wheel` | None |
| [7.20](https://github.com/kelchm/FanaBridge/issues/120) | `0x0020` | `FANATEC Wheel` | None |

Neither the USB descriptor nor the system report tells a kit from a Fanatec wheelbase. The 7.20 kit had the same product ID, product string, manufacturer and USB device version as a [Podium DD](https://github.com/kelchm/FanaBridge/issues/37), and the 6.12 system report began with `FF 08 05 00`, the same prefix as the CSL Elite+ (PS4). The USB device version is not the kit's firmware version: the 6.12 kit reported 7.05.

The reply to the SRM wheel identity query on col03 (`FF 00 DE FA AD`) does. The 6.12, 7.06 and 7.20 kits all answered it. We have no result for the 5.25 and 6.10 kits. A GT DD PRO, ClubSport DD, ClubSport DD+, Podium DD and Podium DD1 did not answer. The other wheelbases with col03 have not been tried: CSL DD, CSL Elite+ (PS4), ClubSport V2.5, Podium DD1 (PS4), Podium DD2 and Podium DD+.

FanaBridge reads the system report first, then sends the query in two cases:

- **No system report arrived.** It asks every second, on any product ID, until a kit names a wheel or a system report arrives.
- **A system report arrived, on a product ID kits are known to use** (`0x0005`, `0x0020` or `0x0E03`). It asks up to three times per connection. A reply marks the host as a kit whatever the system report says. On any other product ID, the system report is taken at its word.

The wheel and module come from the system report where the kit sends one, and otherwise from the reply.

FanaBridge only opens devices with Fanatec's USB vendor ID (`0x0EB7`). A kit on firmware that uses SRM's own vendor ID (`0x35F9`) is not detected. We have no capture of a kit on 8.x firmware.

The first six bytes starting at `0xDD` identify the kit and attached hardware.

| Offset | Field |
|---|---|
| 0 | `0xDD` reply signature |
| 1 | Kit firmware major version, never `0x00` |
| 2 | Kit firmware minor version in binary-coded decimal (`06 12` in bytes 1–2 means version 6.12) |
| 3 | Wheel or hub ID. For `0x17`, FanaBridge uses CSL Elite WRC on SRM kits (unverified on hardware). The [Fanatec code](#known-wheels) identifies the BMW M4 GT3. |
| 4 | Wheel firmware version |
| 5 | [Button module code](#module-types) (`0x00` if absent) |

### Base ITM Display

Only three wheelbases have a built-in ITM display:

- **PDD1** (Podium Wheel Base DD1)
- **PDD1_PS4** (Podium Wheel Base DD1 for PS4)
- **PDD2** (Podium Wheel Base DD2)

These use **Device ID 1** for ITM commands. See the [ITM display protocol](protocol.md#0x05--itm-display) section for details.

Other wheelbases (CSDD, CSDDPlus, GTDDPRO, CSLDD, etc.) do not have a base display, but ITM is still available through compatible steering wheels or button modules.

### col03 Capability

The direct-drive bases listed above support col03. Check the [HID collections](protocol.md#col03-endpoint-discovery) when connecting, especially on older bases or in compatibility modes. A rim can use col01 for its LEDs while the base exposes col03 for identity and tuning.

The **CSL Elite Wheel Base+ (PS4)** supports col03. The **CSL Elite Wheel Base rev 1.1** does not. The rev 1.1 still has an on-wheel tuning menu, but the PC cannot use the col03 [tuning commands](protocol.md#0x03--tuning-menu) or request a [system report](protocol.md#0x08--system-report-identity). The [USB product ID](#usb-product-ids) alone cannot distinguish revisions.

### Base Rev LEDs

Some wheelbases have a **resident rev-LED strip on the base unit** (not on the wheel). Confirmed on the **CSL Elite Wheel Base**: 9 fixed-color rev LEDs, individually on/off.

The base strip isn't a wholly separate device — it's driven through the same legacy col01 rev-LED protocol as a connected wheel's rev LEDs. At power-on both respond to the *same* writes; the base only becomes separately controllable once the host addresses it on its dedicated base-LED command, which splits it onto its own channel for the rest of the session. See [Base Rev LEDs](protocol.md#0x13--0x14--base-rev-leds) for the commands and that split behavior.

Once split, a base with resident rev LEDs paired with a wheel that *also* has a rev indicator (e.g. a RevStripe wheel like CSLESWWRC) can be driven simultaneously — an RPM display shown on both at once.

---

## Wheels

Wheels and hubs share one identity code space (the byte-`0x18` wire code). See [Hubs](#hubs) for the hub entries.

### Known Wheels

**Wire** is the byte the wheelbase sends at offset `0x18` of the [system report](protocol.md#0x08--system-report-identity). **Code** is the stable identifier used in the capability tables below. A code can cover more than one hardware revision.

| Wire (`0x18`) | Code | Display Name |
|--------------:|------|-------------|
| `0x01` | CSSWBMW | ClubSport Steering Wheel BMW M3 GT2 |
| `0x02` | CSSWFORM | ClubSport Steering Wheel Formula Carbon |
| `0x03` | CSSWPORSCHE | ClubSport Steering Wheel Porsche 918 RSR |
| `0x07` | CSLESWP1X | CSL Elite Steering Wheel P1 for Xbox One |
| `0x08` | CSLESWP1PS4 | CSL Elite Steering Wheel P1 for PlayStation 4 |
| `0x09` | CSLESWMCL | CSL Elite Steering Wheel McLaren GT3 V1.0 |
| `0x0A` | CSSWFORMV2 | ClubSport Steering Wheel Formula V2 and V2.5 |
| `0x0B` | CSLESWMCLV2 | CSL Elite Steering Wheel McLaren GT3 V2 |
| `0x0E` | PSWBENT | Podium Steering Wheel Bentley GT3 |
| `0x0F` | PSWBMW | Podium Steering Wheel BMW M4 GT3 |
| `0x10` | GTSWPRO | GT DD PRO Steering Wheel |
| `0x12` | CSLESWWRC | CSL Elite Steering Wheel WRC |
| `0x13` | CSSWBMWV2 | ClubSport Steering Wheel BMW M3 GT2 V2 |
| `0x14` | CSSWRS | ClubSport Steering Wheel RS |
| `0x16` | CSSWF1ESV2 | ClubSport Steering Wheel F1 Esports V2 |
| `0x17` | PSWBMW | Podium Steering Wheel BMW M4 GT3 (hardware revision of `0x0F`) |
| `0x18` | GTSWX | GT Steering Wheel Extreme |
| `0x1B` | CSSWPVGT | CSL Elite Steering Wheel Porsche Vision GT |
| `0x1C` | CSSWFORMV3 | ClubSport Steering Wheel Formula V3 |
| `0x1D` | CSLSWGT3 | CSL Steering Wheel GT3 |

- The **BMW M4 GT3** revisions report different bytes (`0x0F` and `0x17`). Both map to `PSWBMW`.
- The **Formula V2 and V2.5** both report `0x0A` and map to `CSSWFORMV2`. The wire byte alone cannot distinguish them.

### Naming Conventions

The same wheel or hub appears under different name conventions across Fanatec's own software and third-party tools, so a name reported elsewhere may not match the **Code** used in this reference:

| Convention | Style | Examples |
|------------|-------|----------|
| "Steering Wheel" (used here) | `CSSW…` / `CSLESW…` | `CSSWBMW`, `CSLESWP1X` |
| "Wheel Rim" (older) | `CSWR…` / `CSLR…` | `CSWRBMW`, `CSLRP1X` |
| Product / marketing name | — | `BENTLEY`, `DDRGT` |

This reference uses the "Steering Wheel"-style **Code** throughout. When matching a wheel identified by other software, watch for these variants — for example the Bentley GT3 is sometimes reported as `BENTLEY` rather than `PSWBENT`, and the GT DD PRO wheel as `DDRGT` rather than `GTSWPRO`.

### Rev LEDs

Rev LEDs are the RPM/shift indicator strip, typically 9 LEDs across the top of the wheel.

#### Individually-Addressable Rev LEDs

| Code | LED Count | Color | Protocol |
|------|-----------|-------|----------|
| CSSWBMW | 9 | Non-RGB | Legacy (col01) |
| CSSWFORM | 9 | Non-RGB | Legacy (col01) |
| CSSWPORSCHE | 9 | Non-RGB | Legacy (col01) |
| GTSWPRO | 9 | Non-RGB | Legacy (col01) |
| CSSWBMWV2 | 9 | Non-RGB | Legacy (col01) |
| CSSWRS | 9 | Non-RGB | Legacy (col01) |
| CSSWFORMV2 | 9 | **RGB** | Modern (col03) |
| CSSWF1ESV2 | 9 | **RGB** | Modern (col03) |
| PSWBENT | 9 | **RGB** | Modern (col03) |
| GTSWX | 9 | **RGB** | Modern (col03) |
| CSSWFORMV3 | 9 | **RGB** | Modern (col03) |

#### RevStripe

The RevStripe lights the center mark at the top of the rim. It shows one color at a time. The [col01 color command](protocol.md#0x08--rev-led-data-bitmask--color) sets the whole stripe and carries no LED index.

| Code | Wheel |
|---|---|
| CSLESWP1X | CSL Elite P1 (Xbox) |
| CSLESWP1PS4 | CSL Elite P1 (PS4) |
| CSLESWWRC | CSL Elite WRC |

The [RGB333 palette](protocol.md#rgb333-color-encoding) supports **seven colors plus off**. Each channel uses either zero or full intensity, giving red, green, blue, cyan, magenta, yellow and white.

#### No Rev LEDs

| Code | Notes |
|------|-------|
| CSLESWMCL | |
| CSLESWMCLV2 | |
| PSWBMW | Has RGB button LEDs but no rev LED strip |
| CSSWPVGT | No rev, flag, or button LEDs |
| CSLSWGT3 | No rev, flag, or button LEDs |

### Flag LEDs

Flag LEDs are status/warning indicators. Only these wheels have native flag LEDs:

| Code |
|------|
| CSSWFORMV2 |
| CSSWF1ESV2 |
| PSWBENT |
| GTSWX |
| CSSWFORMV3 |

### RGB LED Support

Wheels with per-LED RGB color support via the modern col03 protocol:

| Code | Rev RGB | Flag RGB |
|------|---------|----------|
| CSSWFORMV2 | Yes | Yes |
| CSSWF1ESV2 | Yes | Yes |
| PSWBENT | Yes | Yes |
| GTSWX | Yes | Yes |
| CSSWFORMV3 | Yes | Yes |

> **Note:** PSWBMW exposes an RGB **button-LED** path but has no rev-LED strip. CSSWPVGT and CSLSWGT3 have no physical LEDs.

### Button LEDs

Some wheels have built-in button backlighting:

| Code | Protocol | Notes |
|------|----------|-------|
| PSWBMW | Modern (col03) | RGB button LEDs |
| GTSWX | Modern (col03) | RGB button LEDs |

### Display Capabilities

The display type describes the physical panel and whether it supports Intelligent Telemetry Mode (ITM). Two different panels can accept the same [7-segment display command](protocol.md#0x02--7-segment-display-data).

#### Display Types

| Display type | Panel | Display commands |
|---|---|---|
| 7-segment LED | Three digits made of LED segments | col01 for gear, speed or short text |
| Basic OLED | Dot-matrix OLED, typically about 1 inch | col01 for characters and built-in test screens |
| ITM OLED | Graphical OLED, such as the 2.7-inch Button Module Endurance display | col03 for telemetry, col01 for gear, speed or short text |
| ITM LCD | Graphical LCD, such as the 3.4-inch Bentley GT3 display | col03 for telemetry. Bentley col01 character output is unverified. |

The SDK defines an 11-page SmallOLED layout (device ID 2), but current firmware disables it on basic OLED displays.

Fanatec's [OLED Display Test](https://assets.fanatec.com/fanatec-pwa/image/upload/downloads-prod/pdfs/Driver-Firmware-Instructions-Manual-EN_Web_02_MO.pdf#page=6) uses [col01 operation `0x50`](protocol.md#0x50--built-in-oled-screen) on basic OLED displays. The four built-in screens are **all pixels off**, **Fanatec logo**, **inverted Fanatec logo** and **all pixels on**.

With ITM enabled, the last page is the [Legacy page](../terminology.md#legacy-page). Selecting it leaves the other [ITM pages](protocol.md#itm-page-layouts) available. Where the display supports col01 characters, they appear both on this page and in [legacy mode](../terminology.md#legacy-mode) with ITM disabled.

#### Per-Wheel Display Matrix

| Code | Display Type | ITM Device ID | Notes |
|------|-------------|---------------|-------|
| CSSWBMW | 7-segment LED | — | |
| CSSWFORM | 7-segment LED | — | |
| CSSWPORSCHE | 7-segment LED | — | |
| CSLESWP1X | 7-segment LED | — | |
| CSLESWP1PS4 | 7-segment LED | — | |
| CSLESWWRC | 7-segment LED | — | |
| CSSWBMWV2 | 7-segment LED | — | |
| CSSWRS | 7-segment LED | — | |
| CSSWF1ESV2 | 7-segment LED | — | |
| CSLESWMCL | Basic OLED | — | |
| CSSWFORMV2 | Basic OLED | — | |
| CSLESWMCLV2 | Basic OLED | — | |
| GTSWPRO | Basic OLED | — | |
| PSWBMW | Basic OLED | — | Built-in logo and inverted logo screens seen on hardware ([col01 `0x50`](protocol.md#0x50--built-in-oled-screen)) |
| CSSWPVGT | Basic OLED | — | Round display; SmallOLED ITM mode planned but disabled in current firmware |
| CSSWFORMV3 | ITM OLED | 3 | |
| CSLSWGT3 | Basic OLED | — | |
| GTSWX | ITM OLED | 3 | Dedicated GTSWX ITM pages |
| PSWBENT | ITM LCD | 4 | 3.4" 800x800, dedicated Bentley ITM pages |

<a id="apm-advanced-paddle-mode"></a>

<a id="analogue-clutch-paddle-mode"></a>

### Analog clutch paddle mode

[Analog clutch paddle mode (ACP)](../terminology.md#analog-clutch-paddle-mode) works with built-in paddles as well as add-on paddles. For example, the [CSL GT3](https://www.fanatec.com/us/en/explorer/products/steering-wheel/csl-sw-gt3-s/) has its own analog paddles and a mode selector. Its design [does not accept a separate paddle module](https://help.fanatec.com/hc/en-us/articles/48647345990801-Paddle-Module-FAQ).

| Wheel | Code | Paddle mode control |
|---|---|---|
| CSL Elite McLaren GT3 V1 and V2 | `CSLESWMCL`, `CSLESWMCLV2` | [Center selector](https://assets.fanatec.com/fanatec-pwa/image/upload/downloads-prod/pdfs/CSL-E-SWRMcL-V2-QG-EN_Web_08_MO.pdf#page=2) |
| CSL GT3 | `CSLSWGT3` | Four-position selector for the built-in paddles |
| ClubSport Formula V2 and V2.5 | `CSSWFORMV2` | [Center A–D selector](https://www.fanatec.com/us/en/explorer/products/shifters/p-apm/) with the [Advanced Paddle Module (APM)](../terminology.md#apm-advanced-paddle-module) fitted |
| ClubSport Formula V3 | `CSSWFORMV3` | [Tuning menu](https://www.fanatec.com/uk/en/explorer/products/steering-wheel/formula-v3-and-formula-v25-compared/) with the APM fitted. The center dial is a 12-position switch for game inputs. |

On a Podium Hub with the Button Module Endurance, changing ACP in the tuning menu changed [payload offset 17](protocol.md#tuning-payload-structure) (READ byte 19, WRITE byte 20).

### Wheel Protocol Summary

| Protocol | Collection | Wheels |
|----------|-----------|--------|
| Modern (col03, RGB565) | col03 64B | CSSWFORMV2, CSSWF1ESV2, PSWBENT, GTSWX, CSSWFORMV3 |
| Legacy Non-RGB (bitmask) | col01 8B | CSSWBMW, CSSWFORM, CSSWPORSCHE, GTSWPRO, CSSWBMWV2, CSSWRS |
| RevStripe (RGB333) | col01 8B | CSLESWP1X, CSLESWP1PS4, CSLESWWRC |
| No rev LED protocol | — | CSLESWMCL, CSLESWMCLV2, PSWBMW, CSSWPVGT, CSLSWGT3 |

---

## Hubs

Hubs are active devices with their own PCB and microcontroller. They serve as a mounting platform; **module-capable** hubs also provide a USB-C interface for a [button module](#button-modules), though not all hubs accept one. A module-capable hub's effective capabilities are the combination of its own native features plus whatever module is attached.

### Hub Types

Keyed by the [system report](protocol.md#0x08--system-report-identity) wire code (byte `0x18`).

| Wire (`0x18`) | Code | Display Name | PBME | PBMR | Native 7-Seg |
|--------------:|------|-------------|:----:|:----:|--------------|
| `0x04` | CSSWUH | ClubSport Universal Hub | No | No | Yes |
| `0x06` | CSSWUHX | ClubSport Universal Hub for Xbox One | **Yes** | No | Yes |
| `0x0C` | PHUB | Podium Hub | **Yes** | **Yes** | No |
| `0x11` | CSLSWUH | CSL Universal Hub | No | No | Yes |
| `0x15` | CSUHV2 | ClubSport Universal Hub V2 | **Yes** | **Yes** | Yes |
| `0x1E` | WHEELHUB | Fanatec Wheel Hub | No | No | No |

The table lists module pairings published by Fanatec. The **ClubSport Universal Hub V2 for Xbox** also accepts both modules. Its wire code is unconfirmed. It may share `0x15` with the ClubSport Universal Hub V2.

Fanatec's driver maps `0x1E` to `WHEELHUB`, which the SDK names **Wheel Hub**. The code identifies the [hub](https://www.fanatec.com/us/en/p/sim-racing-accessories/crd-9020024-ww/fanatec-wheel-hub) itself. The base cannot identify the third-party rim mounted on it because the hub passes neither data nor power to the rim.

Some hubs have their own 3-digit display. Whether the host can address it independently while a module with a display is attached remains unconfirmed.

### Module Capabilities

| Fitted module | Display | LEDs | [Display ownership](protocol.md#0x18--display-ownership) |
|---|---|---|---|
| [Endurance](#pbme-podium-button-module-endurance) | 2.7-inch ITM OLED | 9 RGB rev LEDs and 6 RGB flag LEDs | The host can take or release control with col01 `0x18`. |
| [Rally](#pbmr-podium-button-module-rally) | Basic OLED | Button and encoder LEDs | `0x18` has no effect. Pause host writes while the firmware uses the screen. |

---

## Button Modules

Button modules connect via USB-C to [compatible hubs](#hub-types). Standalone wheels cannot accept a module.

### Compositional Capability Model

**Hub features + button module features = effective capabilities.** This rule applies to any compatible module. The hub supplies its own controls and electronics, and the attached module adds its buttons, display and LEDs.

The system report identifies the hub and module separately. Swapping an Endurance module for a Rally module leaves the Podium Hub code at `0x0C` but changes the module byte from `0x01` to `0x02`. The display and LED capabilities change with it.

### Module Types

| ID (`0x1F`) | Code | Display Name |
|------------:|------|-------------|
| `0x01` | PBME | Podium Button Module Endurance |
| `0x02` | PBMR | Podium Button Module Rally |

Only `0x00` means no module is attached. Other values outside this table identify an unknown module.

### PBME (Podium Button Module Endurance)

The PBME is the more capable of the two modules, featuring a 2.7" 256x64 OLED display and full LED support.

#### Capabilities

| Feature | Details | Protocol |
|---------|---------|----------|
| Rev LEDs | 9 LEDs, per-LED RGB565 color | Modern (col03) |
| Flag LEDs | 6 LEDs, per-LED RGB565 color | Modern (col03) |
| Display | ITM OLED — 2.7" 256×64 | col03 for telemetry, col01 for gear or speed |

#### Device-Specific Notes

- With ITM enabled (device ID 3), pages 1–5 show telemetry and page 6 is the Legacy page. Page 6 includes the ITM indicator. With [ITM disabled](protocol.md#0x02--itm-mode-enable-gate), the display is in legacy mode and has no ITM indicator.
- Supports display ownership control via subcmd `0x18`. See [Display Ownership](protocol.md#0x18--display-ownership).
- **Compatible hubs** (per Fanatec): ClubSport Universal Hub for Xbox One, ClubSport Universal Hub V2, ClubSport Universal Hub V2 for Xbox, and Podium Hub. See [Hub Types](#hub-types).

### PBMR (Podium Button Module Rally)

The PBMR is a simpler module focused on rally-style controls with button and encoder LEDs.

#### Capabilities

| Feature | Details | Protocol |
|---------|---------|----------|
| Button LEDs | 9 LEDs, RGB555 color (5-5-5 bit) | Modern (col03) |
| Encoder LEDs | 3 LEDs, RGB555 color | Modern (col03) |
| Display | Basic OLED, about 1 inch, with [four built-in test screens](protocol.md#0x50--built-in-oled-screen) | col01 |

#### Device-Specific Notes

- Uses **RGB555** color encoding (5 bits per channel) instead of the standard RGB565, resulting in a slightly reduced color range.
- The OLED display is only addressable via col01 commands despite being a dot-matrix display; built-in logo and inverted logo screens ([col01 `0x50`](protocol.md#0x50--built-in-oled-screen)) have been seen on hardware.
- Display ownership (subcmd `0x18`) is a no-op. Display conflict management must be handled by pausing host writes.
- **Compatible hubs** (per Fanatec): Podium Hub, ClubSport Universal Hub V2, and ClubSport Universal Hub V2 for Xbox. The older universal hubs and the CSL Universal Hub are not listed. See [Hub Types](#hub-types).
