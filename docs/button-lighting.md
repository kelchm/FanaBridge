# Button Lighting

How FanaBridge drives a wheel's button LEDs outside SimHub's effects: what it shows when output stops, when it saves the wheel's power-on lighting, and how it paces the reports. The reports themselves, and their save flags, are in [Power-on state](reference/protocol.md#power-on-state-save-flags) in the protocol reference.

The user sets this in the **Base lighting** section of a device's LEDs tab: one color per button LED (a brightness for brightness-only encoder rings), whether SimHub shows them always, only during a game, or not at all, and whether the buttons keep them or go dark once SimHub closes. FanaBridge stores it in its own device settings under `buttonLighting` and copies it into SimHub's LED module at runtime.

## What goes on the wire

FanaBridge doesn't send `0x0D`. It handles the button LEDs with the color and brightness reports:

| When | What FanaBridge sends |
|------|-----------------------|
| Every frame | Only the report that changed, with both save flags at `0x00` |
| Output stops (SimHub closes, the device is switched off) | The power-on lighting, live with save `0x00`: the base colors when **When SimHub closes** keeps them, otherwise black. Color buttons at brightness 7; encoder rings at their base brightness when kept, otherwise 0 |
| The power-on lighting differs from what FanaBridge last saved to this wheel: on the first connect with a version that has the Base lighting section, or 1.5 s after the user last changed the base colors or **When SimHub closes** | The power-on lighting with save `0x01`, colors and brightness (7 for color buttons, each encoder ring's brightness for the encoder slots), then the next frame in full, since the save also shows live. Only while that device is switched on and its wheel is attached; a failed save is retried after 10 s |

Color buttons are always left at brightness 7 and darkened by their color, so a host that later restores colors without touching brightness, as the Fanatec app does, shows them.

FanaBridge can't read back what the wheel has saved, so it records a signature of what it last saved (profile, color slots, intensities) as `savedToWheel` in the device's settings and compares against that each frame. A save that fails clears the record, since part of it may have reached the wheel. Templates leave it out, since the device they're applied to has its own wheel.

Stopping saves nothing. Once the save has gone through, the live power-on lighting it sends is what the wheel has saved, so it looks the same as the next power-on. If SimHub stops before then (within 1.5 s of an edit, or after a failed save), the wheel powers on with what it had saved before.

## Pacing

On a PSWBMW the base forwards one button report at a time and drops a waiting brightness report when a color report arrives (see [Pacing](reference/protocol.md#pacing-colors-after-brightness)). `LedEncoder` holds a button color report until 16 ms after the last brightness report, and any button report, brightness too, until 30 ms after a save. A run of frames that change only colors doesn't wait, since no brightness report goes out between them; the first colors after a brightness change wait at most one frame.

## History

- **Saved black buttons.** Earlier versions treated the save flags as commits and set them on almost every update. A color-only change saved the colors, so SimHub's black idle frame and the black exit blank became the wheel's power-on colors, and the buttons booted dark while the encoder rings booted bright. Running frames now always send `0x00`. A device with no `savedToWheel` saves once on its first connect, which repairs a wheel left with saved black colors.
- **Dark encoder rings after the first save.** An early version of the Base lighting save sent the saved pair, then the same pair live, right after a frame's pair, so each color report discarded the brightness report before it. Earlier versions never sent more than one pair per frame, so never hit it. The hardware lab probes `probe-pswbmw-encoder-save`, `probe-pswbmw-button-report-timing`, `probe-pswbmw-ring-model` and `probe-pswbmw-ring-model-2` found the cause.
