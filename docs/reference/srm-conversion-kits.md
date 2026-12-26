# SRM Conversion Kits

An SRM Conversion Kit is a USB board that connects a Fanatec wheel to a PC without a Fanatec wheelbase. It poses as a wheelbase to both the wheel and the PC. This page covers how a kit appears to a host and how to tell it from a wheelbase.

SRM's **wheel emulators** are different products. They sit on the other side of the connection and pose as a Fanatec wheel to a real wheelbase. Nothing here applies to them.

## Table of Contents

- [USB identity](#usb-identity)
- [Identity query](#identity-query)
  - [Reply layout](#reply-layout)
  - [Wheel code 0x17](#wheel-code-0x17)
  - [What has answered](#what-has-answered)
- [Telling a kit from a wheelbase](#telling-a-kit-from-a-wheelbase)
- [What works through a kit](#what-works-through-a-kit)

## USB identity

These combinations were observed on individual kits, all with Fanatec's USB vendor ID (`0x0EB7`).

| Kit firmware | USB product ID | USB product string | [System report](protocol.md#0x08--system-report-identity) (`FF 08`) observed |
|---|---|---|---|
| 5.25 | `0x0005` | `FANATEC CSL Elite Wheel Base` | None |
| 6.10 | `0x0005` | `FANATEC CSL Elite Wheel Base` | None |
| 6.12 | `0x0005` | `FANATEC CSL Elite Wheel Base` | One of two captures, BaseType 5 |
| 7.06 | `0x0020` | `Fanatec Wheel` | None |
| [7.20](https://github.com/kelchm/FanaBridge/issues/120) | `0x0020` | `FANATEC Wheel` | None |

[Fanatec wheelbases use the same product IDs](devices.md#usb-product-ids). Neither the USB descriptor nor the system report tells the two apart:

- The 7.20 kit had the same product ID, product string, manufacturer and USB device version as a [Podium DD](https://github.com/kelchm/FanaBridge/issues/37).
- The 6.12 system report began with `FF 08 05 00`, the same prefix as the CSL Elite+ (PS4).

The USB device version is not the kit's firmware version. The 6.12 kit reported 7.05.

Not covered by the table:

- Older kits are believed to use `0x0E03`, with unnumbered reports. We have no capture of one.
- Some firmware uses SRM's own USB vendor ID, `0x35F9`. We have no capture of it.
- We have no capture of a kit on 8.x firmware.

## Identity query

A kit answers a query that Fanatec wheelbases don't. Send it on col03, as a 64-byte report padded with zeros:

```
FF 00 DE FA AD
```

The first byte is the report ID. On a kit with unnumbered reports it is `00`.

### Reply layout

The reply arrives on col03. A 6.12 kit with a ClubSport Formula V2 or V2.5 attached (they share a code) sent `FF DD 06 12 0A 2F 00 …`, where `FF` is the report ID. Offsets start at `0xDD`.

| Offset | Field |
|---|---|
| 0 | `0xDD` reply signature |
| 1 | Kit firmware major version, never `0x00` |
| 2 | Kit firmware minor version in binary-coded decimal (`06 12` in bytes 1–2 means version 6.12) |
| 3 | [Wheel](devices.md#known-wheels) or [hub](devices.md#hub-types) code, `0x00` if nothing is attached. [`0x17`](#wheel-code-0x17) differs. |
| 4 | Wheel firmware version |
| 5 | [Button module code](devices.md#module-types), `0x00` if absent |

The bytes after these were zero in every capture. Don't rely on that, since later firmware could use them.

### Wheel code 0x17

The codes at offset 3 match the ones Fanatec wheelbases report, with one exception. This one is unverified on hardware.

| Source | `0x17` means |
|---|---|
| Kit's `0xDD` reply | CSL Elite WRC |
| Fanatec wheelbase's system report | BMW M4 GT3, in one of its two hardware revisions |

### What has answered

| Hardware | Result |
|---|---|
| Kits on 6.12, 7.06 and 7.20 | Answered |
| Kit on 6.10 | Answered, going by [a report](https://github.com/kelchm/FanaBridge/issues/74) in which its wheel was identified. We have no capture of the reply. |
| Kit on 5.25 | No result |
| GT DD PRO, ClubSport DD, ClubSport DD+, Podium DD, Podium DD1 | Did not answer |
| CSL DD, CSL Elite+ (PS4), ClubSport V2.5, Podium DD1 (PS4), Podium DD2, Podium DD+ | Not tried |

## Telling a kit from a wheelbase

1. **Read the system report first.** Every wheelbase with [col03 support](devices.md#col03-capability) should send one. Most kits don't.
2. **Send the identity query** if no system report arrives, or if one arrives on a product ID that kits share (`0x0005`, `0x0020` or `0x0E03`). A kit can send the system report of the wheelbase it poses as.
3. **Treat a reply as proof of a kit**, whatever the system report says. The wheelbase model in that report is then the one the kit poses as.
4. **Take the wheel and button module from the system report** where the kit sends one, and from the `0xDD` reply otherwise.
5. **Ask again if the reply names no wheel.** Without a system report, nothing else says when one is attached.

## What works through a kit

| Function | Through a kit |
|---|---|
| LEDs | Work ([reported on 6.10](https://github.com/kelchm/FanaBridge/issues/74)) |
| Gear and speed on a [basic or 7-segment display](protocol.md#0x02--7-segment-display-data) | Work ([reported on a BMW M4 GT3](https://github.com/kelchm/FanaBridge/issues/30), kit firmware not given) |
| [Tuning menu](protocol.md#0x03--tuning-menu) (`FF 03`) | Works (same report) |
| [ITM display](protocol.md#0x05--itm-display) | [Not supported by any known kit firmware](https://github.com/kelchm/FanaBridge/issues/74) |
