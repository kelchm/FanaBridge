# Fanatec HID Protocol

Fanatec wheelbases communicate with the host PC over USB HID (Human Interface Device). All commands and data flow through HID reports organized into separate **collections**, each with its own endpoint, report size, and purpose.

> **Status — how to read this.** This reference describes the Fanatec HID protocol as pieced together from observation and experimentation — **not an official specification**. Some details are confirmed against hardware; others are inferred and may be incomplete or wrong.

## Table of Contents

- [USB Identifiers](#usb-identifiers)
- [HID Collections](#hid-collections)
- [Report Framing](#report-framing)
- [Collection Routing](#collection-routing)
- [col01 Reference](#col01-reference)
  - [0x09 — General Control](#0x09--general-control)
    - [0x02 — Rim White LED](#0x02--rim-white-led)
    - [0x06 — RevStripe Enable/Disable (Setting)](#0x06--revstripe-enabledisable-setting)
    - [0x07 — Rev LED Mode (Color / Bitmask)](#0x07--rev-led-mode-color--bitmask)
    - [0x08 — Rev LED Data (Bitmask / Color)](#0x08--rev-led-data-bitmask--color)
    - [0x0A — Legacy RGB Rev LEDs](#0x0a--legacy-rgb-rev-leds-per-led-3-bit-color)
    - [0x0B — Legacy Flag LEDs](#0x0b--legacy-flag-leds)
    - [0x0C — LED Brightness (Legacy RGB)](#0x0c--led-brightness-legacy-rgb)
    - [0x0D — Button LED Colors: Reload or Factory Reset](#0x0d--button-led-colors-reload-or-factory-reset)
    - [0x01 — Extended Operations (Group)](#0x01--extended-operations-group)
      - [0x02 — 7-Segment Display Data](#0x02--7-segment-display-data)
      - [0x03 — Wheel Rim Vibration Motors](#0x03--wheel-rim-vibration-motors)
      - [0x04 — Pedal Vibration Motors](#0x04--pedal-vibration-motors)
      - [0x06 — Report Trigger / ACK](#0x06--report-trigger--ack)
      - [0x17 — Set Clutch Bite Point](#0x17--set-clutch-bite-point)
      - [0x18 — Display Ownership](#0x18--display-ownership)
      - [0x50 — Built-In OLED Screen](#0x50--built-in-oled-screen)
  - [0x13 / 0x14 — Base Rev LEDs](#0x13--0x14--base-rev-leds)
    - [0x13 — Base Rev LED Data](#0x13--base-rev-led-data)
    - [0x14 — Base Rev LED Enable](#0x14--base-rev-led-enable)
- [col03 Reference](#col03-reference)
  - [0x01 — LED Control](#0x01--led-control)
    - [0x00 — Rev LEDs](#0x00--rev-leds)
    - [0x01 — Flag LEDs](#0x01--flag-leds)
    - [0x02 — Button Colors](#0x02--button-colors)
    - [0x03 — Button Intensities](#0x03--button-intensities)
    - [Power-on state (save flags)](#power-on-state-save-flags)
  - [0x02 — ITM Enable](#0x02--itm-enable)
  - [0x03 — Tuning Menu](#0x03--tuning-menu)
    - [READ vs WRITE Report Layout](#read-vs-write-report-layout)
    - [0x02 — READ](#0x02--read)
    - [Setup Byte](#setup-byte)
    - [0x01 — SELECT SETUP](#0x01--select-setup)
    - [0x06 — TOGGLE](#0x06--toggle)
    - [Live Change Notifications](#live-change-notifications)
    - [0x00 — WRITE](#0x00--write)
    - [Read-Modify-Write Pattern](#read-modify-write-pattern)
    - [0x03 — SAVE](#0x03--save)
    - [0x04 — RESET](#0x04--reset)
    - [Tuning Payload Structure](#tuning-payload-structure)
    - [CBP in Tuning Context](#cbp-in-tuning-context)
  - [0x05 — ITM Display](#0x05--itm-display)
    - [0x01 — ValueUpdate](#0x01--valueupdate)
    - [0x02 — ITM Mode (Enable Gate)](#0x02--itm-mode-enable-gate)
    - [0x03 — ParamDefs](#0x03--paramdefs)
    - [0x04 — PageSet](#0x04--pageset)
    - [0x05 — DisplayReset](#0x05--displayreset)
    - [Control Model](#control-model)
    - [Firmware Subscription Pushes (Device → Host)](#firmware-subscription-pushes-device--host)
    - [Timing & Rate Limiting](#timing--rate-limiting)
    - [Automatic Page Changes (Alerts)](#automatic-page-changes-alerts)
    - [Other Writers](#other-writers)
    - [The Tuning-Menu Button](#the-tuning-menu-button)
  - [0x08 — System Report (Identity)](#0x08--system-report-identity)
    - [Enable / Trigger](#enable--trigger)
    - [Report Layout](#report-layout-device--host)
    - [Identity codes](#identity-codes)
    - [Engage Sequence](#engage-sequence)
- [Cross-Reference Topics](#cross-reference-topics)
  - [LEDs](#leds)
  - [Displays](#displays)
  - [Vibration Motors](#vibration-motors)
  - [Tuning & Configuration](#tuning--configuration)
- [Appendix](#appendix)
  - [RGB333 Color Encoding](#rgb333-color-encoding)
  - [BGR565 Color Encoding](#bgr565-color-encoding)
  - [7-Segment Encoding Tables](#7-segment-encoding-tables)
  - [ITM Parameter IDs](#itm-parameter-ids)
  - [ITM Page Layouts](#itm-page-layouts)
  - [ITM Supported Devices](#itm-supported-devices)
  - [Analog clutch paddle mode](#analog-clutch-paddle-mode)

---

## USB Identifiers

| Field | Value |
|-------|-------|
| Vendor ID | `0x0EB7` (Endor AG / Fanatec) |
| Product ID | [Varies with the device and mode](devices.md#usb-product-ids). Several models share the same ID. |

## HID Collections

The host identifies each collection and its report lengths from the HID descriptor. Check the input and output lengths separately. The col01 and col02 lengths below were observed on the CSL Elite+ (PS4) and ClubSport DD+.

| Collection | Role | Reports |
|---|---|---|
| **col01** | Joystick input and legacy control commands | 34-byte input and 8-byte output |
| **col02** | Joystick input | 34-byte input and 8-byte output |
| **col03** | System reports, modern LEDs, ITM and tuning | 64-byte input and output where present |

### col01 — Legacy Control (8 bytes)

The original control channel, used by older wheels and for commands that predate the 64-byte protocol. See [col01 Reference](#col01-reference) for all subcmds.

<a id="col02--input-8-bytes"></a>

### col02 — Input

col02 is a second HID joystick collection. Both collections advertised the same joystick usage (`0001/0004`) and report lengths on the tested bases. The [tuning-menu button](#the-tuning-menu-button) is reported on col01. Any additional role for col02 is unknown.

### col03 — Modern Control (64 bytes)

The extended control channel carries larger payloads. A base can expose col03 even when the attached wheel uses col01 for its LEDs. See [col03 Reference](#col03-reference) for the command classes.

## Report Framing

### col01 Reports

All col01 output reports are **8 bytes**. The first byte is the **report ID**, followed by a command header:

```
Byte:  [0]     [1]   [2]   [3]      [4]      [5]   [6]   [7]
       ReportID 0xF8  0x09  subcmd   data...
```

The report ID byte (`0x00` or `0x01`) is device-specific and assigned during initialization: use `0x01` on col03-capable devices and `0x00` on col01-only devices. The `0xF8` byte marks a Fanatec control command, and the bytes after it address it in tiers:

- **byte[2] — command class.** `0x09` for most LED/display/config commands; a few dedicated classes such as `0x13`/`0x14` ([base rev LEDs](#0x13--0x14--base-rev-leds)).
- **byte[3] — subcommand** (within class `0x09`). Most subcommands are complete here — e.g. `0x08` = rev LED data.
- **byte[4] — operation.** One subcommand, `0x01`, is a *group*: rather than acting on its own it selects a further set of operations in byte[4].

```
[ReportID, 0xF8, 0x09, 0x01, operation, data...]    ← group 0x01
```

### col03 Reports

All col03 output reports are **64 bytes**, zero-padded. The first byte is always `0xFF`:

```
Byte:  [0]   [1]        [2]      [3..63]
       0xFF  cmd_class  subcmd   payload (zero-padded)
```

The **command class** (byte[1]) determines the protocol domain:

| Command Class | Protocol |
|---------------|----------|
| `0x01` | [LED control](#0x01--led-control) |
| `0x02` | [ITM enable](#0x02--itm-enable) |
| `0x03` | [Tuning menu](#0x03--tuning-menu) |
| `0x05` | [ITM display](#0x05--itm-display) |
| `0x08` | [System report (identity)](#0x08--system-report-identity) |

## Collection Routing

The host opens col01 and col03 independently. Their output reports use different framing.

| Collection | First Byte | Report Size |
|------------|-----------|-------------|
| col03 | `0xFF` | 64 bytes |
| col01 | Device report ID | 8 bytes |

> **Note:** The Fanatec SDK provides a single high-level send path that uses the first byte of the application buffer as a routing hint (`0xFF` → col03, anything else → col01 with the first byte replaced by the device report ID). This is an SDK convenience, not a wire-level mechanism.

### col03 Endpoint Discovery

The col03 collection is a separate HID interface from col01. On Windows, col03 device paths typically contain `"col03"` in the path string and can also be identified by a 64-byte maximum output report length.

Enumerate the collections at connection time. The [CSL Elite captures](devices.md#col03-capability) show why the family name alone is insufficient. Whether changing the rim on a given base can affect col03 availability remains unverified.

---

## col01 Reference

Most col01 commands use the `[ReportID, 0xF8, 0x09, ...]` framing described in [Report Framing](#col01-reports). The sections below are grouped by **command class** (byte[2]): the general `0x09` class, then the [base rev-LED](#0x13--0x14--base-rev-leds) classes `0x13`/`0x14`.

### 0x09 — General Control

The catch-all control class — rev and flag LEDs, displays, and configuration. The **subcommand** sits in byte[3]; most subcommands are complete there (listed below). The exception is subcommand `0x01`, a *group* whose [operations](#0x01--extended-operations-group) are selected by byte[4].

#### 0x02 — Rim White LED

Turns a single white LED on the rim on or off. It has no effect on rev LED output; the rev LEDs are driven entirely by [`0x08`](#0x08--rev-led-data-bitmask--color) and need no enable command.

```
[ReportID, 0xF8, 0x09, 0x02, enable, 0x00, 0x00, 0x00]
```

| Byte | Field | Values |
|------|-------|--------|
| 4 | enable | `0x01` = on, `0x00` = off |

Thought to correspond to the small status LED next to the XBox button on some wheels, but this has not yet been verified.

#### 0x06 — RevStripe Enable/Disable (Setting)

Enables or disables the RevStripe on the [P1 and WRC wheels](devices.md#revstripe).

**Inverted semantics** — `0x00` means ON:

```
Enable:  [ReportID, 0xF8, 0x09, 0x06, 0x00, 0x00, 0x00, 0x00]
Disable: [ReportID, 0xF8, 0x09, 0x06, 0x01, 0x00, 0x00, 0x00]
```

| Byte | Field | Values |
|------|-------|--------|
| 4 | enable | `0x00` = on, `0x01` = off (inverted) |

**RevStripe sequence captured from Fanatec's software**

```
1. Base rev LEDs off: [RID, F8, 14, FF, 00, 00, 00, 00]
2. Set color (red):   [RID, F8, 09, 08, 00, 38, 00, 00]     (repeated per color)
3. Base rev LEDs on:  [RID, F8, 14, 00, 00, 00, 00, 00]
```

#### 0x07 — Rev LED Mode (Color / Bitmask)

Selects how the rim interprets subsequent [`0x08`](#0x08--rev-led-data-bitmask--color) writes.

```
[ReportID, 0xF8, 0x09, 0x07, mode, 0x00, 0x00, 0x00]
```

| Byte | Field | Values |
|------|-------|--------|
| 4 | mode | `0x00` = `0x08` payloads are colors, `0x01` = payloads are on/off patterns |

**The driver stack sends this command on your behalf.** On CSL Elite P1 (Xbox), CSL Elite P1 (PS4) and CSL Elite WRC, Fanatec's driver watches `0x08` writes and injects a mode change in response to specific payloads:

| Payload written | Driver injects | Resulting mode |
|---|---|---|
| `01 00` | `0x07` with `0x01` | pattern |
| `00 07` (blue) | `0x07` with `0x00` | color |
| `00 38` (red) | `0x07` with `0x00` | color |

Fanatec's driver infers the intended mode from the `0x08` payload because `01 00` is ambiguous. It can mean LED 0 alone in a bitmask or an intermediate RGB333 green value (`r=0, g=4, b=0`). The driver injects `0x07` only when the mode changes.

In pattern mode, the stripe lights in a fixed color when bit 0 of `data_lo` is set. Green, cyan, yellow and white all set that bit. Pure red or pure blue switches the driver back to color mode.

#### 0x08 — Rev LED Data (Bitmask / Color)

Sends LED data — interpreted as either a bitmask or a color depending on the connected rim.

```
[ReportID, 0xF8, 0x09, 0x08, data_lo, data_hi, 0x00, 0x00]
```

**Non-RGB rims** (e.g., CSSWBMWV2): 9-bit bitmask. LED 0 sits alone in `data_lo` bit 0; LEDs 1-8 pack into `data_hi` **most-significant-first**, so LED 1 is bit 7 and LED 8 is bit 0. Note this differs from the `0x13` base ordering.

```
Example: LEDs 0, 1, 2 on, rest off
  data_lo = 0x01, data_hi = 0xC0   (LED0; LED1 = bit7, LED2 = bit6)

Example: All 9 LEDs on
  data_lo = 0x01, data_hi = 0xFF
```

**RevStripe wheels** (`CSLESWP1X`, `CSLESWP1PS4`, `CSLESWWRC`) use one [palette value](#rgb333-color-encoding) for the whole stripe.

```
Example: Red     → data_lo = 0x00, data_hi = 0x38
Example: Green   → data_lo = 0x01, data_hi = 0xC0
```

#### 0x0A — Legacy RGB Rev LEDs (per-LED 3-bit color)

Per-LED color for **RGB rims without col03**, one bit per channel — seven colors plus off.

```
[ReportID, 0xF8, 0x09, 0x0A, data0, data1, data2, data3]
```

27 bits packed LSB-first across the four data bytes, three bits per LED for nine LEDs, in the order `[LED0.R, LED0.G, LED0.B, LED1.R, ...]`. So LED *n*'s red bit is `3n`, green `3n+1`, blue `3n+2`.

```
Example: LED 0 red        → data0 = 0x01
Example: LED 0 blue       → data0 = 0x04
Example: all nine green   → 92 24 49 02
```

Note the channel order here is **R, G, B** — the only conventional ordering in this protocol, and different from both [`0x08`](#0x08--rev-led-data-bitmask--color) (G, R, B) and the col03 color paths (B, G, R).

#### 0x0B — Legacy Flag LEDs

Per-LED 3-bit color for flag LEDs on col01, packed the same way as [`0x0A`](#0x0a--legacy-rgb-rev-leds-per-led-3-bit-color) but for six flag LEDs (18 bits). Only a subset of wheels have flag LEDs — see the [devices reference](devices.md#flag-leds) for the support matrix.

```
[ReportID, 0xF8, 0x09, 0x0B, data0, data1, data2, data3]
```

#### 0x0C — LED Brightness (Legacy RGB)

Sets overall brightness for the legacy RGB rev LEDs driven by [`0x0A`](#0x0a--legacy-rgb-rev-leds-per-led-3-bit-color).

```
[ReportID, 0xF8, 0x09, 0x0C, brightness, dirty_flag, 0x00, 0x00]
```

The brightness value goes through the same conversion the col03 intensity path applies.

#### 0x0D — Button LED Colors: Reload or Factory Reset

Replaces the live [button colors](#0x02--button-colors) with a set the wheel keeps itself.

```
[ReportID, 0xF8, 0x09, 0x0D, mode, 0x00, 0x00, save]
```

| Byte | Field | Values |
|------|-------|--------|
| 4 | mode | `0x01` = factory colors, `0x02` = the saved power-on colors |
| 7 | save | `0x01` = also save the result as the power-on colors |

- **`01 F8 09 0D 01 00 00 01`** is the Fanatec app's "default RGB LED color" button. It restores the wheel's factory palette and saves it. The palette comes from the wheel's firmware, so the same report suits every device with button LEDs. On a PSWBMW the factory colors appear straight away and survive a power cycle (hardware-tested).
- **`01 F8 09 0D 02 00 00 00`** shows the saved power-on colors without changing anything. Fanatec's app sends it to hand the button LEDs back after its LED test. It reloads colors only: brightness, including the PSWBMW's brightness-only encoder slots, stays as it was.

- **`01 F8 09 0D 01 00 00 00`**, mode 1 without the save, shows the factory colors live and leaves the saved ones alone. On a PSWBMW with cyan saved, it showed factory colors, a reload then showed cyan, and the wheel booted cyan (hardware-tested). Saving the factory colors this way (brightness saved first, then `0D 01` with save `0x01`) made the wheel boot with factory colors even after a live dark frame.

A host can't read back what a wheel has saved: no report returns it.

#### 0x01 — Extended Operations (Group)

Subcommand `0x01` doesn't act on its own — byte[4] selects the operation:

```
[ReportID, 0xF8, 0x09, 0x01, operation, data...]
```

##### 0x02 — 7-Segment Display Data

Sends three character patterns for gear, speed or short text. A **7-segment LED** display lights physical segments. A **basic OLED** draws the same patterns with pixels.

On ITM displays that accept col01 character data, this command supplies the characters shown on the **Legacy page** when ITM is enabled and in **legacy mode** when ITM is disabled. It neither selects a page nor changes the [ITM gate](#0x02--itm-mode-enable-gate). The [Legacy page number](#itm-page-layouts) varies by display. The Bentley GT3's col01 behavior remains unverified.

```
[ReportID, 0xF8, 0x09, 0x01, 0x02, <seg1>, <seg2>, <seg3>]
```

| Byte | Field | Description |
|------|-------|-------------|
| 5 | seg1 | Left digit — segment bitmask |
| 6 | seg2 | Center digit — segment bitmask |
| 7 | seg3 | Right digit — segment bitmask |

Each segment byte is a bitmask controlling 7 segments plus a decimal point. See [7-Segment Encoding Tables](#7-segment-encoding-tables) for the full digit, letter, and symbol lookup tables.

```
   seg 0
  ───────
│       │
5       1
│       │
  ───────  seg 6
│       │
4       2
│       │
  ───────  • seg 7 (dot/decimal point)
   seg 3
```

| Bit | Segment | Position |
|-----|---------|----------|
| 0 | Top | Horizontal top bar |
| 1 | Upper-right | Vertical right upper |
| 2 | Lower-right | Vertical right lower |
| 3 | Bottom | Horizontal bottom bar |
| 4 | Lower-left | Vertical left lower |
| 5 | Upper-left | Vertical left upper |
| 6 | Middle | Horizontal middle bar |
| 7 | Dot | Decimal point |

The decimal point (bit 7, `0x80`) can be combined with any character via bitwise OR:
```
Digit 3 with dot: 0x4F | 0x80 = 0xCF
Letter A with dot: 0x77 | 0x80 = 0xF7
```

**Examples:**

```
Display Gear "5":    [RID, F8, 09, 01, 02, 00, 6D, 00]   (center = 0x6D)
Display Speed "142": [RID, F8, 09, 01, 02, 06, 66, 5B]   (1, 4, 2)
Display Text "Hi":   [RID, F8, 09, 01, 02, 76, 06, 00]   (H, I, blank)
Clear Display:       [RID, F8, 09, 01, 02, 00, 00, 00]
```

##### 0x03 — Wheel Rim Vibration Motors

Sets the vibration motors built into some steering wheels. This is how a host drives them directly; it is separate from force feedback, and from the base vibrating them on its own through the BLI tuning setting.

```
[ReportID, 0xF8, 0x09, 0x01, 0x03, <motor1>, <motor2>, 0x00]
```

| Byte | Field | Description |
|------|-------|-------------|
| 5 | motor1 | First motor's level, `0x00` = off |
| 6 | motor2 | Second motor's level, `0x00` = off |
| 7 | | Not known to be used; send `0x00` |

```
Both motors on:  [RID, F8, 09, 01, 03, FF, FF, 00]
Both motors off: [RID, F8, 09, 01, 03, 00, 00, 00]
```

A level is expected to stay in force until the next report, as on the pedals: nothing has to be resent to keep a motor running, and a report of zeros stops it. A host that stops sending, or exits, therefore leaves the motors as it last set them, and must send the stop itself.

The base's SHO tuning setting is the strength of these motors, so the level a host sends is expected to be scaled by it, and SHO at 0 to silence it.

> **Not yet confirmed on hardware here.** The report is the one the open-source Linux driver [hid-fanatecff](https://github.com/gotzl/hid-fanatecff) sends for wheel vibration, where it is enabled for the CSL Elite bases only. Which byte is which motor, whether the level is proportional or just on and off, whether the motors stop by themselves when nothing is sent, and whether bases of the direct-drive generation take the report at all are open. [`probe-rim-rumble`](../hardware-testing.md#bundled-scenarios) measures each of them.

##### 0x04 — Pedal Vibration Motors

The same report for the vibration motors in a pedal set (ClubSport Pedals V3), sent to the pedals when they are connected by USB on their own.

```
[ReportID, 0xF8, 0x09, 0x01, 0x04, <throttle>, <brake>, 0x00]
```

`0xFF` runs a motor and `0x00` stops it; a level stays in force until the next report. SimHub's ShakeIt Motors drives these itself, listed as "Fanatec pedals motors (usb only)". FanaBridge does not send this report.

##### 0x06 — Report Trigger / ACK

A **general, SubId-parameterized report trigger** — **not** a button-module command. A single firmware command requests that the device emit a class of report selected by the SubId byte; button-module refresh is only one of its uses (distinct, non-module purposes such as clutch-bite-point and legacy identity ride the identical `F8 09 01 06` frame). Sent as an ON/OFF pair:

```
Trigger ON:  [ReportID, 0xF8, 0x09, 0x01, 0x06, 0xFF, <SubId>, 0x00]
Trigger OFF: [ReportID, 0xF8, 0x09, 0x01, 0x06, 0x00, 0x00,    0x00]
```

| Byte | ON value | OFF value | Description |
|------|----------|-----------|-------------|
| 4 | `0x06` | `0x06` | Report trigger subcmd |
| 5 | `0xFF` | `0x00` | Enable flag (ON/OFF) |
| 6 | SubId | `0x00` | Identifies the trigger purpose |
| 7 | `0x00` | `0x00` | Padding |

**SubId values:**

| SubId | Purpose | Used By |
|-------|---------|---------|
| 0 | Plain "emit USB input report" / the OFF (deassert) half of every pair | input-report trigger; trailing OFF of every ON/OFF pulse |
| 1 | Button module detection refresh | BME refresh — re-scan the attached button module |
| 2 | **CBP data request / notification** | **[Set CBP](#0x17--set-clutch-bite-point) / Get CBP** |
| 3 | Hardware-identity report trigger | **legacy** stack only; superseded by the `FF 08` system report on modern col03 bases |

SubId=2 tells the firmware either "I just set CBP" (after Set) or "please report the current CBP" (before Get). The firmware responds with a HID input report that the input handler processes.

> SubId selects which report the device returns; the same `0x06` frame carries all of them, so the mechanism is general rather than module-specific. From what we've observed, the SubId is understood to select: `1` = re-detect an attached button module, `2` = clutch bite point (paired with [Set CBP](#0x17--set-clutch-bite-point)), `3` = a legacy hardware-identity report (superseded by the [System Report](#0x08--system-report-identity) on modern col03 bases). A `SubId = 4` is also emitted during a modern base's startup sequence; its effect is currently unknown.

The correct sequence is **one ON/OFF pair** followed by a **100ms sleep**. The sleep gives the firmware time to process the trigger and send its response.

##### 0x17 — Set Clutch Bite Point

Sets the clutch bite point (CBP) engagement threshold for analog clutch paddles.

```
[ReportID, 0xF8, 0x09, 0x01, 0x17, 0x01, <CBP>, 0x00]
```

| Byte | Field | Description |
|------|-------|-------------|
| 5 | `0x01` | Enable flag (always `0x01`) |
| 6 | CBP | CBP value (0–100, clamped) |

CBP uses a **completely separate command path** from the [tuning menu](#0x03--tuning-menu) — it is not part of the tuning payload structure.

**Prerequisites:**
- The connected steering wheel must have clutch paddles.
- CBP operations should not be performed during active display updates to avoid flickering.

**Complete Set CBP sequence:**

```
1. Send: [RID, F8, 09, 01, 17, 01, <CBP>, 00]   ← Set CBP value
2. Send: [RID, F8, 09, 01, 06, FF, 02,    00]   ← Trigger ON (SubId=2)
3. Send: [RID, F8, 09, 01, 06, 00, 00,    00]   ← Trigger OFF
4. Wait: 100ms                                    ← Firmware processing time
```

**Complete Get CBP sequence:**

```
1. Send: [RID, F8, 09, 01, 06, FF, 02, 00]   ← Trigger ON (SubId=2)
2. Send: [RID, F8, 09, 01, 06, 00, 00, 00]   ← Trigger OFF
3. Wait: 100ms                                  ← Wait for firmware response
4. Read: CBP value from device input report
```

The 100ms delay is necessary because the firmware sends a response via the input handler. The official software retrieves the resulting value from a Windows registry key where the filter driver stores it.

**Display interaction:** The SubId=2 trigger can cause the firmware to momentarily display the CBP value on the 7-segment display. This is by design — the firmware uses the trigger as a signal to show CBP feedback to the user. The 100ms delay helps, but the firmware may hold the CBP display for longer. During this period, sending [7-segment display](#0x02--7-segment-display-data) commands will conflict with the firmware's CBP display, causing visible flickering. For OLED-equipped devices (e.g., PBME), use [display ownership](#0x18--display-ownership) to yield to the firmware during CBP operations. For non-OLED devices, display suspension must be managed by the host software.

<!-- TODO: Document exact firmware display hold duration and recommended host-side delay/backoff strategy -->

##### 0x18 — Display Ownership

On certain OLED-equipped devices (currently only the PBME), the host can explicitly take or release control of the display. The official software checks whether the device has an OLED before sending this command.

```
Host takes control:   [RID, F8, 09, 01, 18, 02, 00, 00]
Release to firmware:  [RID, F8, 09, 01, 18, 01, 00, 00]
```

| Byte[5] | Meaning |
|---------|---------|
| `0x02` | Host control — firmware stops updating the display |
| `0x01` | Firmware control — firmware resumes display ownership |

This is important during operations where the firmware needs to show its own content (e.g., [CBP adjustment](#0x17--set-clutch-bite-point), tuning menu navigation). The host should release control, wait for the operation to complete, then reclaim control.

On every other device (7-segment LED displays and basic OLED displays such as the PBMR's), this command is a no-op. Display conflict management on these devices must be handled by the host software.

##### 0x50 — Built-In OLED Screen

Selects one of the four built-in screens used by Fanatec's OLED Display Test. These screens are expected on all known basic OLED displays. The normal and inverted logos have been verified on the Podium Steering Wheel BMW M4 GT3 (`PSWBMW`) and Podium Button Module Rally (`PBMR`).

```text
[ReportID, 0xF8, 0x09, 0x01, 0x50, <screen>, 0x00, 0x00]
```

| Byte 5 | Screen |
|---|---|
| `0x00` | All pixels off |
| `0x01` | Fanatec logo |
| `0x02` | Inverted Fanatec logo |
| `0x03` | All pixels on |

The firmware returns to its normal display about 60 seconds after the last `0x50` command. To keep a screen visible, resend the command before it expires. A [7-segment write](#0x02--7-segment-display-data), including a blank, replaces the screen immediately.

**Tuning menu on the PBMR.** A `0x50` refresh can cover the menu without closing it. The next button tap then closes the hidden menu and leaves the OLED blank. Suspend refreshes while the menu is open and resend the selected screen after it closes. See [The tuning-menu button](#the-tuning-menu-button) for the available signals.

### 0x13 / 0x14 — Base Rev LEDs

Some older wheelbases (e.g., CSL Elite Wheel Base) have a resident 9-LED rev strip on the wheelbase itself — separate from any rev indicator on the connected wheel. This can be driven by its own command class at byte[2] = `0x13`.

**The base and wheel share the rev-LED channel, then split.** At power-on both the base strip and the wheel's rev LEDs follow the legacy [`0x08`](#0x08--rev-led-data-bitmask--color) writes. The first `0x13` write moves the base onto its own channel; afterward `0x13` drives the base and `0x08` drives only the wheel — independently, until power-cycle. That's how an RPM display can run on the base strip and a RevStripe wheel at once: drive the wheel via `0x08` and the base via `0x13`.

#### 0x13 — Base Rev LED Data

Sets which of the base strip's LEDs are lit:

```
[ReportID, 0xF8, 0x13, bits_0_7, bit_8, 0x00, 0x00, 0x00]
```

9-LED bitmask in **natural** bit order — byte[3] = LEDs 0–7 (bit N → LED N), byte[4] bit 0 = LED 8.

> **Different packing from [`0x08`](#0x08--rev-led-data-bitmask--color).** `0x13` is natural order (bit 0 = LED 0); the wheel's `0x08` bitmask is *reversed* (`data_hi` bits 7..0 = LEDs 1..8). Encode each target with its own layout.

#### 0x14 — Base Rev LED Enable

Seen in captures alongside `0x13`; appears to enable/disable the base strip:

```
Enable:  [ReportID, 0xF8, 0x14, 0x00, 0x00, 0x00, 0x00, 0x00]
Disable: [ReportID, 0xF8, 0x14, 0xFF, 0x00, 0x00, 0x00, 0x00]
```

Captures of official software driving a RevStripe wheel bracket the color writes with `0x14` — `0xFF` first, `0x00` afterwards.

---

## col03 Reference

All col03 commands use the `[0xFF, cmd_class, subcmd, ...]` framing described in [Report Framing](#col03-reports).

### 0x01 — LED Control

Modern LED protocol using per-LED RGB565 color values. Used by newer rims with col03 support (PBME, CSSWFORMV3, GTSWX, etc.).

```
Byte:  [0]   [1]   [2]      [3..4]    [5..6]    ...
       0xFF  0x01  subcmd   LED0_RGB  LED1_RGB  ...
```

Each LED color is a **16-bit [BGR565](#bgr565-color-encoding)** value stored in **big-endian** byte order. A color value of `0x0000` means the LED is off.

#### 0x00 — Rev LEDs

RPM/shift indicator colors. Up to 30 LEDs, one RGB565 value per LED.

```
FF 01 00 [R0hi R0lo] [R1hi R1lo] ... [R8hi R8lo] 00...
```

#### 0x01 — Flag LEDs

Status/warning indicator colors. Up to 30 LEDs, one RGB565 value per LED.

```
FF 01 01 [F0hi F0lo] [F1hi F1lo] ... [F5hi F5lo] 00...
```

#### 0x02 — Button Colors

Button backlight RGB colors. Up to 12 RGB565 values. Only applies to devices with RGB-capable button LEDs (currently PSWBMW, GTSWX, and the PBMR module).

> **Note — PBMR color inconsistency:** The PBMR is the only known device that interprets these 16-bit values as [BGR555](#bgr555-variant) (5 bits per channel, green MSB ignored). The 6th green bit — bit 10 — is silently discarded. For example, `0x0400` (G=32, a dim green) renders as **black** on the PBMR because bit 10 is the only bit set and it's the ignored one. Construct colors for the PBMR by quantizing green to 5 bits and shifting it left by **5**, which leaves bit 10 clear. See [PBMR](devices.md#pbmr-podium-button-module-rally) for details.

```
Byte:  [0]   [1]   [2]   [3..4]    ... [25..26]  [27]
       0xFF  0x01  0x02  LED0_RGB  ... LED11_RGB  save
```

| Field | Bytes | Description |
|-------|-------|-------------|
| LED colors | 3–26 | Up to 12 RGB565 values (big-endian) |
| Save | 27 | `0x01` = also save as the power-on colors, `0x00` = live only. See [Power-on state](#power-on-state-save-flags) |

#### 0x03 — Button Intensities

Per-button intensity values. 3-bit values (range 0–7).

```
Byte:  [0]   [1]   [2]   [3]     [4]     ... [17]    [18]
       0xFF  0x01  0x03  int_0   int_1   ... int_14  save
```

| Field | Bytes | Description |
|-------|-------|-------------|
| Intensities | 3–17 | 15 intensity bytes (3-bit, range 0–7) |
| Save | 18 | `0x01` = also save as the power-on brightness, `0x00` = live only. See [Power-on state](#power-on-state-save-flags) |

The intensity payload has 15 slots while the color payload has 12 — the extra slots exist because intensity values are 1 byte each vs 2 bytes for RGB565 colors. On some devices, the higher-indexed intensity slots control additional lighting elements (e.g., encoder backlighting) that are intensity-only and have no corresponding color slot.

#### Power-on state (save flags)

The last byte after each payload is a **save flag**, not a commit. Each report takes effect on its own as soon as it arrives, with either flag value; with the flag at `0x01` the wheel also keeps that report as what it shows at power-on. Fanatec's own software sets it only when it means to save, which the Fanatec app does only when the user edits colors.

Hardware-tested on a PSWBMW:

- Both reports apply live with the flag at `0x00`, alone or together. A 20 s animation at about 60 frames a second, with both flags at `0x00`, ran smoothly on the buttons and on the encoder slots, and changed nothing the wheel kept.
- An all-zero intensity payload darkens every slot live, with or without the flag.
- Live state survives the host closing its handles; the wheel doesn't restore anything when the host goes away.
- **At power-on the buttons show the last saved colors.** Saved black colors boot dark, saved cyan boots cyan.
- **The encoder slots (12–14) always boot bright.** Saving 0 or 1 for them makes no difference, so a host can only switch them off while it's connected.

So a host that sets these flags on every update makes whatever it shows last, often a black idle or exit frame, the wheel's power-on lighting: the buttons then boot dark while the encoder slots boot bright. Running updates should send `0x00`, and a host should set the flag only when it means to change what the wheel powers on with.

#### Pacing: colors after brightness

A brightness report can be lost if a color report follows it too closely. Hardware-tested on a PSWBMW on a DD+ base:

- The base forwards one button LED report to the wheel at a time. A colors and brightness pair takes between 8 and 15 ms to go through.
- While it is busy it keeps only the newest waiting color report and the newest waiting brightness report. When it is free, a waiting color report goes first and the waiting brightness report is discarded. A lost brightness report leaves every slot, buttons and encoder rings alike, as it was.
- So a pair sent on its own always lands, back to back or in either order, saved or live: a 60 fps animation sending colors then brightness about 1 ms apart every 16 ms ran smoothly. But colors sent before the last brightness report has gone through lose it: colors, brightness, then colors 2 ms later, or a second pair 6 ms after the first, left the brightness unchanged. A second pair 14 or 30 ms after the first landed.
- The save flag doesn't change this. One case is unexplained: after a pair with both flags set, a live pair 7 ms later was lost entirely, colors too.

So a host should hold a color report until about 16 ms after its last brightness report, and any button report until about 30 ms after a save, since a brightness report sent too soon would also replace a saved one still waiting. Color reports alone can follow each other at once: with no brightness report between them, there is nothing to lose.

### 0x02 — ITM Enable

Conventionally the ITM session **enable** (command class `0x02`, not `0x05`). It is separate from the persistent [ITM Mode gate](#0x02--itm-mode-enable-gate) (`FF 05 02`); Fanatec's bring-up sequences include both, though only the gate has been observed to have a measured effect to date — see [Control Model](#control-model).

```
FF 02 02 00 [00 x60]
```

| Byte | Value | Description |
|------|-------|-------------|
| 0 | `0xFF` | Report ID |
| 1 | `0x02` | Command class |
| 2 | `0x02` | Sub-command |
| 3 | `0x00`/`0x01` | Observed as `0x00` (before page changes) and `0x01` (at software startup) in official-software captures. Not a page selector — paging is [PageSet](#0x04--pageset). Semantics unresolved. |

**Important:**
- In hardware testing to date, "Enable" produced **no observable effect in any state tried** — mid-session, after gate-off, after a wheel hot-swap, after a base power cycle — and cold bring-up succeeds without it (gate + PageSet alone). Until this command is better understood, it is recommended to retain it in bring-up sequences purely to match official-software behavior.
- On its own, Enable shows nothing. What the display shows is governed by the [ITM Mode gate](#0x02--itm-mode-enable-gate) and [PageSet](#0x04--pageset) — see [Control Model](#control-model) for the bring-up.

### 0x03 — Tuning Menu

The wheelbase keeps a set of tuning values for each setup. A read returns the active setup and its values together. A write sends the whole setup back, even when only one setting changes.

#### READ vs WRITE Report Layout

Count bytes from `FF` at offset 0. Each col03 report is 64 bytes. If the HID API supplies a prefix before `FF 03`, exclude it from the count.

Each row below accounts for all 64 bytes. `SS` is the full [setup byte](#setup-byte), `NN` is the setup number and `data[n]` is a byte at payload offset *n*. Offset 0 of the payload is `SS`.

| Report | Leading bytes (hex) | Remaining bytes |
|---|---|---|
| WRITE | `FF 03 00 SS` | 60 bytes, `data[1]` through `data[60]` |
| SELECT SETUP | `FF 03 01 NN` | 60 zero bytes |
| READ request | `FF 03 02` | 61 zero bytes |
| READ reply or live update | `FF 03 SS` | 61 bytes, `data[1]` through `data[61]` |
| SAVE | `FF 03 03` | 61 zero bytes |
| RESET | `FF 03 04` | 61 zero bytes |
| TOGGLE | `FF 03 06` | 61 zero bytes |

On Advanced Setup 1, the request and reply both start with `FF 03 02`. The third byte of the reply identifies the setup. A reader that expects an echo of the command will miss every other setup.

#### 0x02 — READ

Send `FF 03 02` followed by zeros. Here is the start of a reply captured on a ClubSport DD+ with Advanced Setup 2 active.

```text
Byte         0  1  2  3  4  5  6  7  8  9 10 11 12 13 14 15 16 17 18
Reply       FF 03 03 7E 3C 0A 65 01 00 00 0A 0A 0A 32 00 32 32 64 03 …
```

Byte 2 identifies Setup 2 (`0x03`). Byte 3 reports automatic steering sensitivity (`0x7E`), byte 4 reports 60% force feedback (`0x3C`), and byte 18 reports Auto mode for the multi-position switches (`0x03`).

#### Setup Byte

Bit 7 selects the menu. Bits 0–6 identify the setup within that menu.

| Selection on the wheel | Advanced | Standard |
|---|---|---|
| Auto Setup | `0x01` | `0x81` |
| Setup 1 / Custom | `0x02` | `0x82` |
| Setups 2–5 | `0x03`–`0x06` | Unavailable in the menu |

#### 0x01 — SELECT SETUP

Send `FF 03 01 NN` followed by zeros. Use the low seven bits of the desired setup for `NN`. The base retains the current menu bit and reports the newly selected setup.

Use only `0x01` or `0x02` in Standard mode. A ClubSport DD+ accepted `0x03` in that mode and reported `0x83`, a selection the wheel's menu does not offer.

#### 0x06 — TOGGLE

> **Changing menus can reset Setup 1.** On a ClubSport DD+, switching to Standard with `FF 03 06` replaced Setup 1 values with defaults. Switching back to Advanced did not restore them.

TOGGLE changes the menu and triggers a tuning report. In that test the new values included FF 60%, LIN/FFS 1, NDP 50, MPS 3, INT 11 and `01 01` at payload offsets 21–22. To select a different setup in the same menu, use [SELECT SETUP](#0x01--select-setup).

#### Live Change Notifications

The ClubSport DD+ sent a report when the user changed a setting or switched setups at the wheel, or when the host issued SELECT SETUP or TOGGLE. A [WRITE](#0x00--write) that changes a value can also produce a report.

Live updates and READ replies share a layout and carry no request ID. Discard queued reports before sending a READ and check the [setup byte](#setup-byte) on the response. A delayed update from an earlier WRITE can still arrive first, even if the user has since changed the value on the same setup.

#### 0x00 — WRITE

A WRITE starts with `FF 03 00` and carries 61 payload bytes. Keep the setup byte from the read. The effect of writing to an inactive setup is unknown.

**Reports after a WRITE.** Fanatec's software sent the following sequences on hardware. In both, the [col01 trigger](#0x06--report-trigger--ack) (`0x06`) uses SubId 2.

| Operation | After each col03 WRITE | Tuning report from the base |
|---|---|---|
| Change MPS (four writes) | Four col01 trigger pairs without a CBP command | Each write produced a report with the new mode 1.5–4.7 ms later. |
| Resend unchanged settings while setting [clutch bite point](#cbp-in-tuning-context) (two writes) | One col01 CBP command, then one trigger pair | Neither write produced a tuning report. The next report followed an explicit READ. |

A notification can arrive before the first trigger pair finishes. Whether the trigger is required remains unverified. The col03 [TOGGLE](#0x06--toggle) command also uses `0x06` but switches menus.

**Persistence.** On a ClubSport DD+, Setup 1 values restored with a WRITE and col01 triggers survived a power cycle without an explicit SAVE. The timing and frequency of flash writes remain unknown.

#### Read-Modify-Write Pattern

1. Read the active setup. Discard incomplete reports. Padding a short reply with zeros would overwrite settings that the host never read.
2. Build a 64-byte WRITE with header `FF 03 00`. Copy bytes 2 through 62 of the reply into bytes 3 through 63 of the WRITE. The last byte of the reply has no slot in the WRITE.
3. Change the intended field and preserve all other bytes, including unknown fields. A field at payload offset *n* moves from reply byte *n* + 2 to WRITE byte *n* + 3.
4. After writing, read the setup again. Compare the **entire setup byte**, including bit 7, before checking the value. A different setup leaves the write unconfirmed.

| Requested change | Payload offset | WRITE | Verify in the READ reply |
|---|---:|---|---|
| MPS to Constant | 16 | `writeBuf[19] = 0x02` | `readBuf[18] == 0x02` |
| FF to 80% | 2 | `writeBuf[5] = 0x50` (80 decimal) | `readBuf[4] == 0x50` |

#### 0x03 — SAVE

`FF 03 03` is believed to save the current tuning state to flash. Its effect has not been verified separately from WRITE.

#### 0x04 — RESET

`FF 03 04` is believed to restore factory tuning defaults. Its scope and effect remain unverified.

<a id="write-report-byte-map"></a>

#### Tuning Payload Structure

**Read** and **Write** give zero-based byte positions in the complete report. Each field occupies one unsigned byte unless marked otherwise. Hardware tests covered the setup byte, SEN, FF, MPS and two ACP values. Treat the remaining ranges and labels as provisional.

| Payload | Read | Write | Field | Meaning and encoding |
|---:|---:|---:|---|---|
| 0 | 2 | 3 | Setup | [Menu and setup number](#setup-byte) |
| 1 | 3 | 4 | SEN | Steering angle. See [sensitivity](#sensitivity-sen). |
| 2 | 4 | 5 | FF | Force feedback strength, 0–100% |
| 3 | 5 | 6 | SHO | Vibration strength, 0–100%. Each raw count (0–10) adds 10%. |
| 4 | 6 | 7 | BLI | Brake level indicator, 0–100 or 101 for Off |
| 5 | 7 | 8 | LIN / FFS | Force feedback scaling, 0 = linear, 1 = peak |
| 6 | 8 | 9 | DEA | Possibly dead zone |
| 7 | 9 | 10 | DRI | Drift mode, **signed** byte from −5 to 3 |
| 8 | 10 | 11 | FOR | Force effect, 0–120%. Each raw count (0–12) adds 10%. |
| 9 | 11 | 12 | SPR | Spring effect, 0–120%. Each raw count (0–12) adds 10%. |
| 10 | 12 | 13 | DPR | Damper effect, 0–120%. Each raw count (0–12) adds 10%. |
| 11 | 13 | 14 | NDP | Natural damper, 0–100 |
| 12 | 14 | 15 | NFR | Natural friction, 0–100 |
| 13 | 15 | 16 | BRF | Brake setting, assignment uncertain |
| 14 | 16 | 17 | BRG | Brake setting, assignment uncertain |
| 15 | 17 | 18 | FEI | Force effect intensity. Raw values 0, 10, …, 100 map directly to the displayed value. |
| 16 | 18 | 19 | MPS | Multi-position switch mode, 0 = Encoder, 1 = Pulse, 2 = Constant, 3 = Auto |
| 17 | 19 | 20 | ACP | [Analog clutch paddle mode](#analog-clutch-paddle-mode), 1–4. Only 1 and 2 observed. |
| 18 | 20 | 21 | INT | Force feedback interpolation, 0–20 with 0 = Off |
| 19 | 21 | 22 | NIN | Natural inertia, 0–100 |
| 20 | 22 | 23 | FUL | FullForce, 0–100 |
| 21 | 23 | 24 | BIL | Unknown |
| 22 | 24 | 25 | ROT | Unknown |
| 23–25 | 25–27 | 26–28 | — | Varies across reports. Preserve all three bytes. |
| 26–60 | 28–62 | 29–63 | — | Zero in the captures examined |
| 61 | 63 | — | — | Read only |

##### Sensitivity (SEN)

On the ClubSport DD+, `0x7E` means Auto. For fixed angles, subtract `0x8A` with unsigned 8-bit wraparound, then convert to degrees.

```text
degrees = 90 + 10 × ((SEN − 0x8A) & 0xFF)
SEN     = (0x8A + (degrees − 90) / 10) & 0xFF
```

The formula maps 90° to `0x8A`, 900° to `0xDB`, 1080° to `0xED` and 2520° to `0x7D`.

The captured sweep moved in 90° steps from 2520° to 1080°, then in 10° steps down to 900°. Bases limited to 1080° may use 10° per count with no offset. That encoding remains unverified.

##### Field observations

- **FF** changed in single percentage points from `0x64` (100%) to `0x50` (80%).
- **Scaling.** At 100%, SHO, FOR, SPR and DPR were `0x0A` (10). FF and FEI were `0x64` (100).
- **MPS** is stored per setup. Setup 1 retained Constant while Setup 2 used Auto.
- **BRF and BRG** both read `0x32` (50) throughout the test. These reports cannot distinguish brake force from brake gain.
- **Offsets 23–25** have appeared as `01 01 01` in writes from Fanatec's software and `03 03 03` in replies. Their meaning is unknown.

#### CBP in Tuning Context

[Clutch bite point](#0x17--set-clutch-bite-point) uses col01. It has no field in the col03 tuning payload. When updating both, Fanatec's software sends the col03 WRITE first, then the col01 CBP command, a trigger pair with SubId 2 and a 100 ms wait.

### 0x05 — ITM Display

Controls OLED and LCD telemetry displays. Provides multi-page telemetry dashboards with parameters like speed, gear, lap times, tyre temperatures, and more. See [ITM Supported Devices](#itm-supported-devices) for the device compatibility matrix.

All ITM display commands share the frame:

```
Byte:  [0]   [1]   [2]      [3..63]
       0xFF  0x05  subcmd   payload
```

#### 0x01 — ValueUpdate

Sends telemetry values for display. Each entry contains a handle, parameter ID, and value:

```
FF 05 01 <entries...> [00-padded to 64 bytes]
```

Each entry:

| Offset | Size | Field | Description |
|--------|------|-------|-------------|
| 0 | 1 | Device ID | Which display this entry is for (values as in [PageSet](#0x04--pageset)) |
| 1 | 1 | Handle | Parameter handle (dictated by the firmware — see [Firmware Subscription Pushes](#firmware-subscription-pushes-device--host)) |
| 2–3 | 2 | Param ID | Parameter ID (little-endian). See [ITM Parameter IDs](#itm-parameter-ids). |
| 4 | 1 | Size | Value size in bytes — 1, 2, or 4 for numeric types; text-typed parameters use the character count (e.g. ENGINE_MAPPING sends 1–2 bytes) |
| 5+ | N | Value | Parameter value (little-endian, size from above) |

> **The leading byte is the display-device id** — which display the entry is for, using the same values as [PageSet](#0x04--pageset). Entries addressed to a display that isn't attached are silently ignored.
>
> Multiple entries may be packed into one report; the firmware accepts batched updates.

#### 0x02 — ITM Mode (Enable Gate)

`FF 05 02` turns ITM on or off in the firmware. It controls the same persistent setting as the ITM switch in Fanatec's software. The separate [session enable command](#0x02--itm-enable) (`FF 02 02`) has no measured effect on that setting. See [Control Model](#control-model).

The Legacy page and legacy mode can show the same [col01 characters](#0x02--7-segment-display-data). On the Button Module Endurance, the small ITM indicator is in the lower-right corner of the Legacy page. Legacy mode has no indicator. The following behavior was verified on that module.

| State | ITM gate | ITM indicator | Effect of a PageSet for a telemetry page |
|---|---|---|---|
| Legacy page | On | Present | Switches to the requested page immediately |
| Legacy mode | Off | Absent | Records the requested page for the next gate-on |

- **Gate off** (`FF 05 02 00`) enters legacy mode. A previously written gear or speed value can remain visible.
- **Gate on** (`FF 05 02 01`) displays the most recent [PageSet](#0x04--pageset) requested while the gate was off. With no intervening PageSet, `gate off → gate on` leaves ITM enabled on the [Legacy page](#itm-page-layouts).

When changing pages, the firmware sends an **unsubscribe-all** to clear the old handles, followed by new subscriptions for a telemetry page. Entering the Legacy page or switching ITM off can produce just the unsubscribe-all. When enabling ITM leaves the display on the same page, the firmware sends no subscription push.

**An unsubscribe-all alone cannot distinguish the two states.** There is no state query. A PageSet for a telemetry page that produces a new subscription confirms ITM was enabled, but also changes the page. Silence can mean ITM was disabled or the command was lost. To reach a specific page from either state, use `gate off → PageSet(N) → gate on`.

```
Enable:   FF 05 02 01 [00 x60]
Disable:  FF 05 02 00 [00 x60]
```

| Byte | Value | Description |
|------|-------|-------------|
| 3 | `0x01` / `0x00` | ITM on / off |

The **setting** is persistent (survives power cycles — the same state the official software's ITM switch reflects), but the **runtime session is not**: after a base power cycle or a wheel re-seat the device behaves cold regardless of the persisted setting — `PageSet`s are ignored until a fresh `gate off → PageSet → gate on` re-establishes the session. Persistence tells you what the display *will* be set to; it does not save the host from re-running bring-up.

#### 0x03 — ParamDefs

Functionally a **unit/suffix report**: it attaches a short ASCII decoration to a parameter the firmware has already subscribed — a unit like `"C"` on a temperature, or a total like `"/24"` that renders "Position 5 **/24**". That is all it does. "ParamDefs" is the historical name used throughout these docs, dating from an early misreading that this command *defined* which parameters a page displays — it does not: page composition and placement are fixed by the firmware and announced via [subscription pushes](#firmware-subscription-pushes-device--host); this command only decorates those slots.

```
FF 05 03 <entries...> [00-padded to 64 bytes]
```

Each entry:

| Offset | Size | Field | Description |
|--------|------|-------|-------------|
| 0 | 1 | Device ID | Which display this entry is for (values as in [PageSet](#0x04--pageset)) |
| 1 | 1 | Slot ID | The target parameter's handle with the high bit set (`0x80 \| handle` — e.g., `0x82` decorates handle 2) |
| 2 | 1 | Position Lo | Low byte of position. Always `0x00` in captures; purpose unknown. |
| 3 | 1 | Position Hi | High byte of position. Always `0x00` in captures; purpose unknown. |
| 4 | 1 | Suffix Length | Number of suffix bytes following (0 = no suffix) |
| 5+ | N | Suffix Bytes | ASCII text appended after values (e.g., `2F 30` = "/0") |

**Example — two slots with suffix "/0":**
```
03 82 00 00 02 2F 30   ← slot 0x82, suffix "/0" (2 bytes: '/', '0')
03 83 00 00 02 2F 30   ← slot 0x83, suffix "/0"
```

The suffix system attaches a unit/total to a slot (e.g. `2F 30` = "/0" total denominator → "Lap 5 / 20"; `43` = "C" for °C on temperature params). **The slot ID is `0x80 + handle`** — i.e. ParamDefs decorates the same handles used by [ValueUpdate](#0x01--valueupdate), but with the high bit set. ParamDefs is **cosmetic** (units only): a param's value renders from its ValueUpdate alone; only params that carry a unit/total get a ParamDefs entry.

Suffixes are the *entire* wire-level unit mechanism. Unit conversion happens host-side — the value is converted before sending (°C vs °F, km/h vs mph) and the matching suffix text chosen; the firmware renders whatever number it is given. A total suffix like `"/24"` is literal text, so the entry must be re-sent whenever the total changes. Suffix frames appear at bring-up, on page changes, and on total changes — not per value tick.

Maximum subscribed parameters per device: **16**.

#### 0x04 — PageSet

Selects which ITM page is active on a specific display device. Byte[3] is always the
display-device id; byte[4] is the page:

```
FF 05 04 <deviceId> <page> [00 x59]
```

| Byte | Field | Description |
|------|-------|-------------|
| 3 | Device ID | Target display: 1=Base, 3=PBME/GTSWX/Formula V3, 4=Bentley — see [ITM Supported Devices](#itm-supported-devices). Device 2 ("SmallOLED") exists in the protocol's device numbering but no known hardware implements it; frames addressed to it are seemingly accepted, but have no effect. |
| 4 | Page number | Page to display (1–6, device-dependent). See [ITM Page Layouts](#itm-page-layouts). |

Space page-change commands at least ~100 ms apart — an established convention that matches official-software pacing; tighter spacing has not been probed.

**Dropped `PageSet`s: concurrent traffic is an identified cause.** `PageSet` reliability depends on what else is on the wire. In hardware testing, switches issued on an otherwise-quiet col03 channel were consistently confirmed by a push, while switches issued with [ValueUpdate](#0x01--valueupdate)s streaming alongside failed a substantial fraction of the time (no push, no page change) — and in one instance, streaming that continued through the retries left the display unresponsive until a quiet gate-off → PageSet → gate-on cycle recovered it. The failure *rate* likely varies with wheelbase, firmware, and traffic volume; the *mechanism* — a switch can silently fail to take, and concurrent traffic makes that more likely — should be assumed everywhere. Two rules for reliable host-driven paging follow: **(1) suspend ValueUpdate/ParamDefs traffic from shortly before a `PageSet` until its push confirms; (2) treat the push as the only acknowledgment that a switch happened** — never assume a `PageSet` took, and be prepared to retry.

A second, *expected* case looks identical to a dropped command: **the firmware only pushes on an actual page *change*. A `PageSet` for the page the display is already on correctly produces no push** (consistent in testing; a preceding Enable makes no difference). The absence of a push is therefore ambiguous — the host cannot tell "already on this page" from "command lost." To convert silence into signal, force a *genuine* change: switch to a different page and back (each real change must push).

Practical guidance for host-driven paging: suspend value traffic around the switch, treat a missing push as a possible failure only when targeting a *different* page, retry with ≥100 ms spacing, and escalate to a flip-away-and-back — then to a gate cycle with the PageSet sent while gated off, the most reliable recovery observed in testing (see the [gate](#0x02--itm-mode-enable-gate)).

**The dev-2 `PageSet` stream is not a keepalive.** Current official software emits `PageSet(2, X)` at ~10 Hz from its first ITM activity until it exits (X varies by rig/version — pinned to 11, device 2's legacy page, or mirroring the active device-3 page). Since no current hardware implements device 2, the stream has no effect on anything; it runs even while gated off and stops only when the software exits. It serves no protocol function: the display has **no idle timeout** (see [Control Model](#control-model)) and no periodic frame is needed — our recommendation is to not send it.

#### 0x05 — DisplayReset

Resets every rendered ITM field to its per-field placeholder — laps show `--- / -`, times show `--:--.-`, and so on. The frame is fixed; it takes no device id and no page (**interface-global** — it resets the ITM display state as a whole, not one display device):

```
FF 05 05 01 [00 x60]
```

What it does and doesn't touch (hardware-verified):

- **Cleared:** every field value previously written by [ValueUpdate](#0x01--valueupdate), on every ITM page.
- **Untouched:** the ITM Mode gate, the session enable, the active page, and the firmware's current subscriptions — no subscription push is emitted, and value flow resumes at the existing handles. (The reset elicits nothing on the input endpoint; it is a command, not a query.)
- **Untouched:** the col01 characters shown on the Legacy page or in legacy mode. Clear them with a [col01 display write](#0x02--7-segment-display-data).

This is the **only known way to clear already-written field values**: gating ITM off and back on does *not* clear them — the firmware retains every field's value across the off→on cycle and shows it again on re-enable (hardware-verified). The official software issues a reset during its own ITM initialization. Because subscriptions survive the reset, subsequent [ValueUpdate](#0x01--valueupdate)s repaint the same handles with no re-bring-up.

#### Control Model

Control of the ITM display is **split** between the host and the firmware — neither drives it alone:

- **The host selects the page.** A host [PageSet](#0x04--pageset) chooses which page is shown; the wheel's display button does the same thing. The two are equivalent triggers within a live session — neither works before a session exists (a cold display ignores both until brought up).
- **The firmware assigns the handles.** On every page change it *pushes* the new page's parameter subscriptions (see [Firmware Subscription Pushes](#firmware-subscription-pushes-device--host)); the host echoes [ValueUpdate](#0x01--valueupdate)s only at the handles the firmware pushed. Values sent at *guessed* handles — for a page the firmware hasn't announced — are ignored.

So the host chooses *what page*; the firmware chooses *which handles*.

**Bring-up sequence** (hardware-verified on a PBME):

```
1. FF 05 02 01 ...        ← ITM Mode gate ON (persistent — 0x02 above)
2. FF 02 02 00 ...        ← session Enable (optional, kept for official parity; see 0x02 — ITM Enable)
3. FF 05 04 <dev> <page>  ← PageSet to establish a page
4. FF 05 01 <entries>     ← ValueUpdates at the handles the PageSet pushes back
```

Step 3 is what actually brings a page up: in testing, a bare [`FF 02 02`](#0x02--itm-enable) enable with no PageSet produced no push and no page. Within a live session, a [PageSet](#0x04--pageset) — or a wheel-button press — is all that's needed to make the firmware push a page's subscription. But note the gate's **setting-vs-session** distinction (see [ITM Mode](#0x02--itm-mode-enable-gate)): after a power cycle or wheel re-seat the device is cold no matter what setting persisted, and the full sequence — with the gate command actually re-sent — is required again.

**No keepalive.** The display has no idle timeout: it holds its content indefinitely, and the value stream isn't even required to keep it lit. (Hardware-confirmed.) There is no liveness ping in this protocol — the periodic frame current official software emits is a page-set to an absent display device, not a keepalive (see [PageSet](#0x04--pageset)) — and none is needed.

#### Firmware Subscription Pushes (Device → Host)

This is the mechanism behind the [Control Model](#control-model) above. When the page changes — from a host [PageSet](#0x04--pageset) or the wheel button — the firmware *pushes* one or more `FF 05 01` reports on the col03 **input** endpoint, telling the host exactly which parameters to display at which handles. A host `PageSet` makes the firmware push the new page's subscription within tens of milliseconds (20–70 ms observed in testing; hosts should budget a comfortably larger deadline before treating a push as missed); the host then echoes [ValueUpdate](#0x01--valueupdate)s for those subscriptions.

> **Fragmentation varies by setup.** One tested setup (ClubSport DD+ with a PBME) consolidates a push into 1–2 multi-entry reports; another (ClubSport DD with a GTSWX) sends **one entry per report** — 6–7 reports arriving ~2 ms apart for a single page change. Both wheelbase and wheel differ between those observations, so whether the framing is determined by the base or by the wheel/module is unknown. Accumulate across reports in all cases.

Each pushed report uses the same `FF 05 01` framing, with 5-byte entries:

| Offset | Size | Field | Description |
|--------|------|-------|-------------|
| 0 | 1 | Device ID | Which display this entry is for (values as in [PageSet](#0x04--pageset)) |
| 1 | 1 | Handle | Firmware handle. The `0x80` bit marks a "slot" param (one with a ParamDefs unit). **Host ValueUpdate handle = handle `& 0x7F`.** |
| 2–3 | 2 | Param ID | Subscribed parameter (little-endian), or `0xFFFF` = **unsubscribe** that handle. |
| 4 | 1 | Type | Value data-type/size selector — **low nibble** is the wire type (`1`=text, `2/3`=1-byte, `4/5`=2-byte, `6/7/9`=int32, `8/10`=float32); high-nibble meaning unknown (varies per display for the same parameter). Not the display unit. **The same parameter can declare different types on different displays** — GEAR is a 1-byte int on a PBME (`0x12`) but text on a GTSWX (`0x11`) — and the host's value encoding **must follow the declared type**, or the field renders nothing (capture- and hardware-confirmed). |

A page change arrives across **several** reports — an unsubscribe of the old handles (`0xFFFF`), plus one or more (often overlapping / partial) reports listing the new page's handles. **The host must accumulate them** — apply each entry as it arrives (subscribe, or `0xFFFF` = unsubscribe) — never treating a single report as the complete set. (One observed instance: page 3's 7 handles arrived as two overlapping reports sharing `h1–h5`, one adding `h6=BRAKE_BIAS`, the other `h0=SPEED` — the specific handles are illustrative only, per the allocation rules below.) Example — switching to the Tyre Temps page:

```
FF 05 01  03 00 0001 34  03 01 0004 12  03 82 002A 32  03 83 0030 32 ...
          └ h0=SPEED ┘   └ h1=GEAR ┘    └ h2=TYRE_FL ┘ └ h3=TYRE_RL ┘
```

(`0x82 & 0x7F = 2`, so the host sends TYRE_FL at handle 2.)

**Never assume a fixed page→handle map — handle allocation varies by setup, and handles are not page-owned.** The universal rules, consistent across every observation:

- The firmware announces every assignment via push; assignments are **not** a property of the page. Whichever page is established *first* takes the base handles (a session brought up on page 2 lands it at the handles page 1 would otherwise get).
- **A handle number can be re-bound to a different parameter on any page change** — observed within a single session: `h9` = ERS_LEVEL while Fuel/ERS/DRS was up, then BEST_LAP_TIME after switching to Lap Times. This is the deeper reason to stop sending values the moment a page change begins: entries at the *old* page's handles may land on re-bound parameters, not just be ignored.
- Handle numbers live in a small bounded space (≈`h0–h13`; no growth observed over 60 consecutive switches), every change unsubscribes what it replaces, and a [gate](#0x02--itm-mode-enable-gate) cycle resets the table.

On top of those invariants, two different **allocation strategies** have been observed: one setup (ClubSport DD+ with a PBME) double-buffers between two regions (≈`h0–h5` / `h6–h13`), subscribing each new page into the currently-free region — the same page lands at different handles on successive visits (`6, 0, 6, 0 …` across a full cycle), and a 7th parameter spills into the far region. Another setup (ClubSport DD with a GTSWX) **reuses one region in place** for every page, rebinding the same handle numbers each change. Neither strategy should be assumed: follow the pushed handles after every change and never cache a page→handle map across visits.

**Getting the first page.** The firmware pushes a subscription only when a page is *established or changed*. So after enabling, send a [PageSet](#0x04--pageset) (or wait for a wheel-button press) and populate the handles it pushes back; values sent before that push, at guessed handles, are ignored. See [Control Model](#control-model) for the full bring-up.

#### Timing & Rate Limiting

Not all parameters need to be sent at full rate. Recommended minimum intervals:

| Category | Delay (ms) | Parameters |
|----------|-----------|------------|
| Real-time | 0 | SPEED, GEAR, POSITION, LAP, LAST_LAP_TIME, BEST_LAP_TIME, BRAKE_BIAS, FUEL, DRS, ABS, TC |
| Near real-time | 30 | LAP_TIME |
| Moderate | 40–50 | RPM_MAX, TYRE temps |
| Low-frequency | 100 | ENGINE_MAPPING, ERS, others |

#### Automatic Page Changes (Alerts)

The official software supports automatic page switching based on telemetry events (page contents are in [ITM Page Layouts](#itm-page-layouts)):

**Value-Change Triggers:**

| Trigger | Target Page |
|---------|-------------|
| Lap number or Position changed | Page 1 (Lap Info) |
| DRS zone or DRS active changed | Page 2 (Fuel/ERS/DRS) |
| TC, ABS, EngineMap, or BrakeBias changed | Page 3 (Car Settings) |
| Best lap time changed | Page 4 (Lap Times) |

**Threshold Triggers:**

| Trigger | Target Page |
|---------|-------------|
| Fuel below threshold | Page 2 |
| ERS below threshold | Page 2 |
| Oil temp above threshold | Page 3 |
| Any tyre temp out of range | Page 5 |

**Favorite Page:**

Each device has a configurable favorite page with a display duration (default 10 seconds, range 3–60 seconds). After a trigger-caused page change, the display reverts to the favorite page after the duration expires.

#### Other Writers

Nothing on the wire arbitrates between hosts: whoever writes last wins, and no query tells a host that another one is writing. Fanatec's background service (`FanatecService`) is the usual other writer. Observed on a ClubSport DD+ with a Podium Hub and PBME:

| When | What the service does to the display |
|------|--------------------------------------|
| It starts | About 5 s in, a PageSet to the Legacy page; about 8 s in, the gate on. |
| A wheel is attached | For about 4 s: two DisplayResets, gate off and on, and about eight PageSets to the Legacy page (page 6 on a PBME). |
| A wheel is removed | The gate off. |
| A game starts from its launcher, and that game has a favorite profile | Applying the profile moves the display to the Legacy page. Without a favorite profile, nothing. |
| The Fanatec App's ITM option is on | About 30 writes a second for as long as a session runs. |

A page sent while one of these bursts is still going is overwritten by the rest of it. One sent after it has finished holds, so a host restoring its page has to wait the burst out.

With the service stopped, nothing else was seen writing to the display, apart from a game with its own Fanatec support (iRacing), which sends a short burst at session start. iRacing also sets the rev LEDs to their default colors when it exits.

#### The Tuning-Menu Button

On a Podium Hub with either the Endurance or Rally module, the tuning-menu button reports as HID Button 28 (usage page 9) on col01. The bit stays set while held. Other wheels with a tuning button are expected to use the same HID usage. Read its location from the descriptor. On the ClubSport DD+ it was mask `0x80` at byte 4 of report ID 1 (34 bytes).

Windows delivered tens to hundreds of reports per second while the wheel turned. A stationary wheel could go seconds without a report, so silence does not imply a release. A second input handle worked alongside the game controller and Fanatec's service.

| Module on Podium Hub | Observed behavior |
|---|---|
| Endurance (PBME) | A tap opens or closes the menu. While it is open, the base ignores PageSet and gate commands and sends no ITM subscription. Closing the menu restores the previous ITM page. |
| Rally (PBMR) | A tap opens or closes the menu. While the menu is open, holding the button for about 2–3 seconds switches between Standard and Advanced without closing it (holding from closed opens the menu without switching modes). Closing the menu leaves the screen blank after a [built-in logo](#0x50--built-in-oled-screen). |

On the PBME, holding the button and turning the FunkySwitch changes the ITM page. The new subscription arrived while the button was held or within about 100 ms of release. That timing can help distinguish a page change at the wheel from a request by other software.

On the PBMR with a ClubSport DD+, the menu stayed open for more than 50 seconds without input. The five trailing vendor bytes showed no menu-state flag. D-pad navigation produced no corresponding col01 button events, but changing a value or setup produced a col03 [tuning report](#0x03--tuning-menu).

On the same setup, pulling either analog clutch paddle or pulling both paddles to enter Clutch Bite Point (CBP) adjustment drives the col01 unsigned 16-bit `Generic Desktop / Y` axis (usage `0x0001 / 0x0031`, report ID 1, byte 23, resting at `65535` and pulling down to `0`) with no separate CBP flag on col01 or col03. Releasing CBP leaves the OLED blank briefly before the overlay exits.

### 0x08 — System Report (Identity)

The **system report** is how a modern col03-capable wheelbase reports its identity and configuration: the connected base, the attached wheel or hub, and any button module on a module-capable hub. It is the primary way to identify connected hardware over pure HID.

#### Enable / Trigger

```
Enable push-on-change:  FF 08 01 FF        (disable: FF 08 01 00)
Trigger one report:     FF 08 02
```

After a single **enable**, the base **pushes** a fresh system report on every attachment change (wheel, hub, or module connect/disconnect) and is otherwise silent. A **trigger** requests one immediate report — used to seed the initial identity on connect. A directly-connected modern base needs no prior handshake to respond.

> As far as we've observed, the system report is specific to modern col03-capable wheelbases; older col01-only wheels self-identify through their regular input report instead, and some wheel-side adapters expose col03 without implementing it. Behavior on the oldest bases is inferred, not confirmed.

#### Report Layout (device → host)

The base replies on col03 with a 64-byte report beginning `FF 08`. Identity-bearing fields (offsets relative to the leading `0xFF`):

| Offset | Field | Description |
|--------|-------|-------------|
| `0x02`–`0x03` | SystemConfig | A 16-bit little-endian value that selects the firmware version layout below. The low byte at `0x02` can also serve as a [wheelbase model hint](devices.md#known-wheelbases) when byte `0x03` is zero. |
| `0x18` | WheelCode | Attached wheel or hub, as a single-byte code. `0x00` = nothing attached; `0xFF` = `EXT_INFO`, a reserved escape for devices that report identity through extended fields instead. Code → device: see [devices.md](devices.md). |
| `0x1F` | Module | Button-module presence, read whenever a **hub** is attached: `0x00` = none, `0x01` = PBME, `0x02` = PBMR. Other values are not known. Not all hubs accept modules, and what a hub that takes none sends here has not been reported; `0x00` is assumed. |

The wheel and module codes stay at the same offsets in both layouts. Only the firmware version fields change width. Other bytes carry transient status and can change between reports even when the hardware stays connected. Compare the identity fields above to detect a change of attachment.

| SystemConfig | Layout | Wheelbase firmware at `0x05` | Other component versions |
|---|---|---|---|
| Below 6 | Legacy | Two bytes, little-endian | One byte each |
| 6 or higher | Extended | Four bytes | Four bytes each |

For example, a CSL Elite+ (PS4) with a P1 wheel returned `FF 08 05 00 01 C4 02 …`. Bytes 2–3 give `SystemConfig = 0x0005`, so bytes 5–6 encode firmware `0x02C4` (708). The wheel code at `0x18` was `0x08` (`CSLESWP1PS4`).

#### Identity codes

Use the [device tables](devices.md#identification-hierarchy) to decode the wheel, hub and module. Preserve unknown codes and continue processing the report. Treat the base code as advisory even when the high byte is zero. An [SRM Conversion Kit](devices.md#srm-conversion-kits) can return the same `SystemConfig` as a Fanatec wheelbase.

> **Worked example.** `FF 08 0C 00 00 … 0C … 02 …` → BaseType `0x0C`, WheelCode `0x0C`, Module `0x02` = a ClubSport DD+ base with a Podium Hub and a Podium Button Module Rally attached.

#### Engage Sequence

To bring a modern base online for identity, the host:

1. **Enable** the system report: `FF 08 01 FF`
2. **Trigger** one report to seed initial state: `FF 08 02`
3. **Read** col03 and scan the first bytes for the `FF 08` signature; decode BaseType / WheelCode / Module.

Thereafter, attachment changes arrive as pushed `FF 08` reports — no repeated triggering is needed (re-enable periodically to keep the subscription alive). To force a re-detect of a button module hot-attached to an already-connected hub, send the [0x06 Report Trigger](#0x06--report-trigger--ack) with **SubId = 1**. A modern wheelbase needs no acquire or host-presence handshake before responding.

---

## Cross-Reference Topics

These sections group related commands across collections for quick navigation.

### LEDs

Fanatec steering wheels support several types of LEDs controlled through two distinct protocol generations:

| Type | Purpose | Typical Count | Color |
|------|---------|---------------|-------|
| **Rev LEDs** | RPM / shift indicator strip | 9 | Per-LED RGB (modern) or on/off (legacy) |
| **Flag LEDs** | Status / warning indicators | 6 | Per-LED RGB (modern) or single color (legacy) |
| **Button LEDs** | Button backlighting (RGB devices only) | Up to 12 | Per-LED RGB + intensity |
| **RevStripe** | Illuminated stripe on the rim | 1 (whole stripe) | RGB333, 7 colors plus off |

**Protocol selection by wheel type:**

| Capability | Protocol | Collection | Color Depth |
|------------|----------|------------|-------------|
| RGB LED + col03 support | Modern | [col03 0x01](#0x01--led-control) | RGB565 (65K colors) |
| RGB LED + no col03 | Legacy RGB | [col01 0x0A](#0x0a--legacy-rgb-rev-leds-per-led-3-bit-color) | 3-bit per LED via col01 |
| Non-RGB LED | Legacy bitmask | [col01 0x08](#0x08--rev-led-data-bitmask--color) | On/off only + global RGB333 |
| RevStripe | Legacy color | [col01 0x08](#0x08--rev-led-data-bitmask--color) | RGB333, 7 colors plus off |

See the [devices reference](devices.md#wheel-protocol-summary) for the per-wheel capability matrix.

**Batching behavior:** The official software tracks per-LED dirty state internally and batches changes — only sending reports for LEDs whose on/off state or color has changed since the last update.

### Displays

The [panel type](devices.md#display-types) determines which commands apply. On an ITM display, the active page also matters.

| Content | Where it appears | Command |
|---|---|---|
| Gear, speed or short text | 7-segment LED, basic OLED, or a supported ITM display on the Legacy page (ITM on) or in legacy mode (ITM off) | [col01 group `0x01`, operation `0x02`](#0x02--7-segment-display-data) |
| Built-in test screens (all pixels off, logo, inverted logo, all pixels on) | Basic OLED displays | [col01 group `0x01`, operation `0x50`](#0x50--built-in-oled-screen) |
| Telemetry pages | ITM OLED and ITM LCD displays | [col03 `0x05`](#0x05--itm-display) and the [ITM gate](#0x02--itm-mode-enable-gate) |

**Display preemption:** The 7-segment display can be preempted by tuning menu navigation, [CBP adjustment](#0x17--set-clutch-bite-point), and firmware boot/init. During these periods, host display writes will conflict with firmware output. See [Display Ownership](#0x18--display-ownership) for OLED mitigation.

### Vibration Motors

| Motors | Collection | Command | Also driven by |
|--------|-----------|---------|----------------|
| Wheel rim | col01 | [group 0x01, 0x03](#0x03--wheel-rim-vibration-motors) | The base itself (BLI), and games through Fanatec's SDK |
| Pedals, on their own USB connection | col01 of the pedals | [group 0x01, 0x04](#0x04--pedal-vibration-motors) | SimHub's ShakeIt Motors |

Nothing reserves the motors for one program: the last report wins. The SHO tuning value sets the motors' overall strength, and BLI makes the base vibrate them when the brake passes a threshold, whatever a host is sending.

### Tuning & Configuration

Tuning spans two collections:

| Function | Collection | Command |
|----------|-----------|---------|
| Read/write tuning parameters | col03 | [0x03 subcmds](#0x03--tuning-menu) |
| Clutch bite point | col01 | [0x17 Set CBP](#0x17--set-clutch-bite-point) + [0x06 Trigger](#0x06--report-trigger--ack) |
| Display ownership during tuning | col01 | [0x18 Display Ownership](#0x18--display-ownership) |

When setting both tuning parameters and CBP, always send col03 tuning data first, then col01 CBP. See [CBP in Tuning Context](#cbp-in-tuning-context).

---

## Appendix

### RGB333 Color Encoding

The legacy col01 protocol uses a 9-bit **RGB333** color encoding packed into 2 bytes:

```
byte[5] (data_hi):  [ G1 G0 | R2 R1 R0 | B2 B1 B0 ]   (GG_RRR_BBB)
byte[4] (data_lo):  [  0  0   0  0  0   0  0  G2  ]   (.......G)
```

**RevStripe supports seven colors plus off.** Fanatec's software uses only `0` and `7` for each channel. Use the palette below. Intermediate values can trigger [pattern mode](#0x07--rev-led-mode-color--bitmask) instead of producing a different shade.

| Color | R | G | B | data_lo (byte[4]) | data_hi (byte[5]) |
|-------|---|---|---|-------------------|-------------------|
| Off | 0 | 0 | 0 | `0x00` | `0x00` |
| Red | 7 | 0 | 0 | `0x00` | `0x38` |
| Green | 0 | 7 | 0 | `0x01` | `0xC0` |
| Blue | 0 | 0 | 7 | `0x00` | `0x07` |
| Yellow | 7 | 7 | 0 | `0x01` | `0xF8` |
| Magenta | 7 | 0 | 7 | `0x00` | `0x3F` |
| Cyan | 0 | 7 | 7 | `0x01` | `0xC7` |
| White | 7 | 7 | 7 | `0x01` | `0xFF` |


### BGR565 Color Encoding

The modern col03 protocol uses 16-bit colors in **big-endian** byte order, packed **blue-high, red-low**:

```
Bits:  BBBBB GGGGGG RRRRR
       15-11  10-5   4-0
```

- Blue: 5 bits (0–31)
- Green: 6 bits (0–63)
- Red: 5 bits (0–31)
- 65,536 possible colors
- `0x0000` = LED off

Sanity check: pure red is `0x001F`, pure blue is `0xF800`.

**Channel order is per-interface**, and no format name carries it:

| Path | Channel order (high → low) |
|---|---|
| col03 color (`FF 01 00/01/02`) | **B, G, R** |
| col01 [`0x08`](#0x08--rev-led-data-bitmask--color) RevStripe color | **G, R, B** |
| col01 [`0x0A`](#0x0a--legacy-rgb-rev-leds-per-led-3-bit-color) per-LED 3-bit | **R, G, B** (bits `3n`, `3n+1`, `3n+2`) |

Green sits in bits 10-5 under either 565 layout, so a green-only value cannot distinguish them. Verify ordering with red or blue.

#### BGR555 variant

Some hardware reads only 5 green bits and ignores the sixth. For those devices, quantize green to 5 bits and place it in the **low 5 bits of the green field**, leaving bit 10 clear:

```
Bits:  BBBBB _GGGGG RRRRR
       15-11 10 9-5  4-0
        (bit 10 always zero)
```

### 7-Segment Encoding Tables

#### Digit Encoding

| Character | Hex | Binary | Segments Active |
|-----------|-----|--------|-----------------|
| 0 | `0x3F` | `0111111` | 0,1,2,3,4,5 |
| 1 | `0x06` | `0000110` | 1,2 |
| 2 | `0x5B` | `1011011` | 0,1,3,4,6 |
| 3 | `0x4F` | `1001111` | 0,1,2,3,6 |
| 4 | `0x66` | `1100110` | 1,2,5,6 |
| 5 | `0x6D` | `1101101` | 0,2,3,5,6 |
| 6 | `0x7D` | `1111101` | 0,2,3,4,5,6 |
| 7 | `0x07` | `0000111` | 0,1,2 |
| 8 | `0x7F` | `1111111` | 0,1,2,3,4,5,6 |
| 9 | `0x6F` | `1101111` | 0,1,2,3,5,6 |

#### Letter Encoding

| Char | Hex | Char | Hex | Char | Hex |
|------|-----|------|-----|------|-----|
| A | `0x77` | J | `0x0E` | S | `0x6D` |
| B | `0x7C` | K | `0x75` | T | `0x78` |
| C | `0x58` | L | `0x38` | U | `0x3E` |
| D | `0x5E` | M | `0x37` | V | `0x18` |
| E | `0x79` | N | `0x54` | W | `0x7E` |
| F | `0x71` | O | `0x5C` | X | `0x76` |
| G | `0x3D` | P | `0x73` | Y | `0x6E` |
| H | `0x76` | Q | `0x67` | Z | `0x5B` |
| I | `0x06` | R | `0x50` | | |

#### Symbol Encoding

| Symbol | Hex | Description |
|--------|-----|-------------|
| Blank | `0x00` | All segments off |
| `-` (Dash) | `0x40` | Middle segment only |
| `_` (Underscore) | `0x08` | Bottom segment only |
| `.` (Dot) | `0x80` | Decimal point only |

### ITM Parameter IDs

The firmware recognizes a vocabulary of parameter IDs. Only a subset is confirmed to render correctly on current firmware — the rest may display no label, show unexpected formatting, or be silently ignored.

#### Vehicle Telemetry (1–84)

| ID | Name | Size | Type | Notes |
|----|------|------|------|-------|
| 1 | SPEED | 2 | Int16 LE | Header field on telemetry pages |
| 2 | RPM | 4 | Int32 | |
| 3 | RPM_MAX | 4 | Int32 | |
| 4 | GEAR | 1 | **Per-display** | Header field on telemetry pages. **The wire form differs by display and is dictated by the Type byte in the [subscription push](#firmware-subscription-pushes-device--host)**: displays declaring a Uint8 type (e.g. PBME) take numeric — `0x00` renders "n", `1–9` literal digits, **`0xFF` renders "r"** (reverse) — and **ignore ASCII bytes**; displays declaring a text type (e.g. GTSWX, Formula V3) take a single ASCII char — `'n'`, `'1'`–`'9'`, `'r'` (lowercase) — as the official software sends. Both capture-confirmed. Sending the wrong form renders nothing. |
| 5 | FUEL | 4 | Float32 LE | Supports total (FUEL_MAX) |
| 6 | FUEL_MAX | 4 | Float32 LE | |
| 7 | FUEL_PER_LAP | 4 | Float32 LE | |
| 9 | ERS_LEVEL | 4 | Int32 LE | Percentage |
| 14 | DRS_ZONE | 1 | Uint8 | 0 or 1 |
| 15 | DRS_ACTIVE | 1 | Uint8 | 0 or 1 |
| 18 | ABS_SETTING | 1 | Uint8 | |
| 20 | TC_SETTING | 1 | Uint8 | |
| 25 | BRAKE_BIAS | 4 | Int32 LE | Tenths of a percent — 51.2% = `512`. **Int32, not Float32** (confirmed by capture; sending a float displays a capped 99.9%). |
| 26 | ENGINE_MAPPING | 1–2 | ASCII text | The map **rendered as text** — map 10 travels as bytes `'1' '0'` (`31 30`), size = digit count. **Not a Uint8** (confirmed by capture; sending the numeric byte hangs the PBME Car Settings page). |
| 33 | OIL_TEMP | 1 | Uint8 | Unit-converted (C/F) |
| 42 | TYRE_FL_C_TEMP | 1 | Uint8 | Unit-converted (C/F) |
| 45 | TYRE_FR_C_TEMP | 1 | Uint8 | Unit-converted (C/F) |
| 48 | TYRE_RL_C_TEMP | 1 | Uint8 | Unit-converted (C/F) |
| 51 | TYRE_RR_C_TEMP | 1 | Uint8 | Unit-converted (C/F) |

#### Race / Timing (501–536)

| ID | Name | Size | Type | Notes |
|----|------|------|------|-------|
| 501 | POSITION | 1 | Uint8 | Supports total (POSITION_TOTAL) |
| 505 | LAP | 1 | Uint8 | Supports total (LAP_TOTAL) |
| 509 | LAP_TIME | 4 | Float32 LE | Current lap, seconds |
| 510 | LAST_LAP_TIME | 4 | Float32 LE | |
| 511 | BEST_LAP_TIME | 4 | Float32 LE | |
| 516 | DELTA_OWN_BEST | 4 | Float32 LE | Seconds, +/- |
| 519 | CAR_AHEAD | 4 | Float32 LE | Gap in seconds |
| 520 | CAR_BEHIND | 4 | Float32 LE | Gap in seconds |

#### Additional Defined Parameters

The full parameter vocabulary includes 120+ IDs covering tyre pressures, brake temps, G-forces, pedal positions, flags, system metrics (CPU/GPU), and more. These are defined in the firmware's shared vocabulary but are **not confirmed to render** on all display types. The complete parameter ID ranges:

- 0–84: Vehicle telemetry
- 501–536: Race/timing data and flags
- 1001–1008: System metrics (CPU load, GPU temp, FPS, etc.)
- 65535 (`0xFFFF`): UNSUBSCRIBE sentinel

### ITM Page Layouts

Telemetry pages include SPEED and GEAR as header fields. The Legacy page receives its characters over col01 and has no telemetry subscriptions.

#### Base / BME Pages (1–6)

Base and BME use identical page layouts. Page 6 is the Legacy page.

**Page 1 — Lap Info:**

| Param ID | Name | Size | Type |
|----------|------|------|------|
| 1 | SPEED | 2 | Int16 LE |
| 4 | GEAR | 1 | Uint8 |
| 505 | LAP | 1 | Uint8 |
| 501 | POSITION | 1 | Uint8 |
| 509 | LAP_TIME | 4 | Float32 LE |
| 510 | LAST_LAP_TIME | 4 | Float32 LE |

Detection signature: LAP (505) present in subscription.

**Page 2 — Fuel / ERS / DRS:**

| Param ID | Name | Size | Type |
|----------|------|------|------|
| 1 | SPEED | 2 | Int16 LE |
| 4 | GEAR | 1 | Uint8 |
| 5 | FUEL | 4 | Float32 LE |
| 9 | ERS_LEVEL | 4 | Int32 LE |
| 14 | DRS_ZONE | 1 | Uint8 |
| 15 | DRS_ACTIVE | 1 | Uint8 |
| 516 | DELTA_OWN_BEST | 4 | Float32 LE |

Detection signature: ERS_LEVEL (9).

**Page 3 — Car Settings:**

| Param ID | Name | Size | Type |
|----------|------|------|------|
| 1 | SPEED | 2 | Int16 LE |
| 4 | GEAR | 1 | Uint8 |
| 20 | TC_SETTING | 1 | Uint8 |
| 18 | ABS_SETTING | 1 | Uint8 |
| 25 | BRAKE_BIAS | 4 | Int32 LE (tenths of a percent) |
| 26 | ENGINE_MAPPING | 1–2 | ASCII text |
| 33 | OIL_TEMP | 1 | Uint8 |

Detection signature: OIL_TEMP (33).

> **Warning:** This page is format-sensitive. BRAKE_BIAS is an Int32 in tenths of a percent (a Float32 shows a capped 99.9%), and ENGINE_MAPPING is ASCII text (map 10 = `31 30`) — sending it as a numeric Uint8 hangs the PBME firmware. Rapid value cycling on this page can also cause firmware lockups.

**Page 4 — Lap Times:**

| Param ID | Name | Size | Type |
|----------|------|------|------|
| 1 | SPEED | 2 | Int16 LE |
| 4 | GEAR | 1 | Uint8 |
| 510 | LAST_LAP_TIME | 4 | Float32 LE |
| 511 | BEST_LAP_TIME | 4 | Float32 LE |
| 519 | CAR_AHEAD | 4 | Float32 LE |
| 520 | CAR_BEHIND | 4 | Float32 LE |

Detection signature: CAR_AHEAD (519).

**Page 5 — Tyre Temps:**

| Param ID | Name | Size | Type |
|----------|------|------|------|
| 1 | SPEED | 2 | Int16 LE |
| 4 | GEAR | 1 | Uint8 |
| 42 | TYRE_FL_C_TEMP | 1 | Uint8 |
| 45 | TYRE_FR_C_TEMP | 1 | Uint8 |
| 48 | TYRE_RL_C_TEMP | 1 | Uint8 |
| 51 | TYRE_RR_C_TEMP | 1 | Uint8 |

Detection signature: TYRE_FL_C_TEMP (42).

**Page 6 — Legacy**

ITM remains enabled. This page has no telemetry parameters and shows [col01 display data](#0x02--7-segment-display-data). Disabling ITM enters [legacy mode](#0x02--itm-mode-enable-gate).

#### Bentley Pages (1–5)

The inferred Bentley GT3 layout omits Car Settings and has five pages. The page assignments and col01 character output on page 5 still need hardware verification.

| Page | Content | Detection |
|------|---------|-----------|
| 1 | Lap Info | LAP (505) |
| 2 | Fuel / ERS / DRS | ERS_LEVEL (9) |
| 3 | Lap Times | CAR_AHEAD (519) |
| 4 | Tyre Temps | TYRE_FL_C_TEMP (42) |
| 5 | Legacy page | — |

#### GTSWX Pages (1–6)

GTSWX uses the same page content as Base/BME but with **multi-parameter detection signatures** — all params in the group must be present before the page is matched:

| Page | Content | Detection (ALL required) |
|------|---------|-------------------------|
| 1 | Lap Info | LAP + POSITION + LAP_TIME + LAST_LAP_TIME |
| 2 | Fuel / ERS / DRS | FUEL + ERS_LEVEL + DRS_ZONE + DRS_ACTIVE + DELTA_OWN_BEST |
| 3 | Car Settings | TC_SETTING + ABS_SETTING + ENGINE_MAPPING + OIL_TEMP + BRAKE_BIAS |
| 4 | Lap Times (compact) | LAST_LAP_TIME + BEST_LAP_TIME + CAR_AHEAD (no CAR_BEHIND) |
| 5 | Tyre Temps | Any one of: TYRE_FL/FR/RL_C_TEMP |
| 6 | Legacy page | — |

### ITM Supported Devices

ITM display support depends on the wheelbase, steering wheel, and button module combination:

| ITM Device | Detection | Device ID | Notes |
|------------|-----------|-----------|-------|
| **Base** | Wheelbase is PDD1, PDD1 (PS4), or PDD2 | 1 | Wheelbase's own display |
| **PBME** | Button Module Endurance connected | 3 | PBME's large OLED |
| **Bentley** | Bentley GT3 steering wheel | 4 | Bentley wheel's built-in display |
| **GTSWX** | GT Steering Wheel Extreme | 3 | GTSWX's built-in display |
| **CSSWFORMV3** | ClubSport Steering Wheel Formula V3 | 3 | Formula V3's built-in OLED |

Device ID 3 addresses the OLED on the attached Button Module Endurance, GT Extreme or Formula V3. Only one of these displays can be attached at a time.

<a id="apm-capable-wheels"></a>

<a id="analogue-clutch-paddle-mode"></a>

### Analog clutch paddle mode

Payload offset 17 records the selected paddle mode. It does not indicate whether an [Advanced Paddle Module](../terminology.md#apm-advanced-paddle-module) is fitted. On a Podium Hub with a Button Module Endurance, changing ACP in the tuning menu switched this byte between `0x01` and `0x02`. No other payload byte changed. See [how to select ACP by wheel](devices.md#analog-clutch-paddle-mode).
