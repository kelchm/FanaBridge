# Fanatec Protocol & Device Documentation

This directory documents the Fanatec HID protocols and hardware ecosystem — as used by [FanaBridge](../README.md) and applicable to anyone working with Fanatec steering wheels, wheelbases, and button modules. The **reference** docs are vendor-neutral; **FanaBridge-specific** material is grouped separately.

## Reference

Vendor-neutral Fanatec protocol and hardware documentation, independent of FanaBridge:

| Document | Description |
|----------|-------------|
| [Terminology](terminology.md) | Glossary of all key concepts — hardware categories, display types, protocol terms, color encodings, SDK concepts |
| [Devices](reference/devices.md) | Wheelbases, wheels, hubs, button modules — identification, capabilities, and the compositional model |
| [Protocol](reference/protocol.md) | HID transport, LED control, 7-segment display, ITM display, tuning menu, clutch bite point |

## FanaBridge

Documentation specific to the FanaBridge plugin:

| Document | Description |
|----------|-------------|
| [Supported Devices](supported-devices.md) | Wheels and hub + module combos with built-in FanaBridge profiles — tested vs. unverified, and their LED/display capabilities |
| [Running alongside Fanatec's software](fanatec-software.md) | Keeping FanatecService closed while you drive, what it does to the display, and what to set if you keep it running |
| [Displays](displays.md) | How FanaBridge drives basic 3-digit/OLED screens and ITM telemetry displays — modes, built-in logos, lifecycle, and ITM Recovery |
| [Rim Vibration](rim-vibration.md) | How FanaBridge drives a rim's vibration motors from SimHub's effects (experimental) — which wheels, what else drives the motors, and how they are stopped |
| [Button Lighting](button-lighting.md) | How FanaBridge drives button and encoder LEDs outside SimHub's effects — Base lighting, exit state, power-on saves, and report pacing |
| [Architecture](architecture.md) | Solution layers, namespace rule, test-tree convention, hub + module catalog and profiles, and frozen names |
| [Threading Model](threading.md) | Which threads own what, how wheelbase snapshots cross threads, and the lock hierarchy |
| [Device Settings Lifecycle](device-settings-lifecycle.md) | How a device decides what to store, why the LED editor is built up front, and the rules that keep a save from erasing settings |
| [Hardware Testing](hardware-testing.md) | The HID trace, and the hardware lab: guided rig scenarios, standalone hardware measurements, and the trace diff that compares two builds |

## Conventions

- **Byte values** are written in hexadecimal with `0x` prefix (e.g., `0xFF`).
- **Report bytes** are shown as space-separated hex: `FF 05 04 03 01`.
- **Byte offsets** are zero-indexed.
- **Host** refers to the PC sending commands to the device.
- **Device** refers to the Fanatec wheelbase + attached peripherals.
- All multi-byte integer values are **little-endian** unless noted otherwise.
