# Button Lighting

How FanaBridge drives a wheel's button and encoder LEDs outside SimHub's effects: the Base lighting controls, what goes on the wire per frame and when output stops, when FanaBridge saves the wheel's power-on lighting, and how button reports are paced. For the HID report formats and hardware save-flag behavior, see [Power-on state (save flags)](reference/protocol.md#power-on-state-save-flags) in the protocol reference.

This applies to devices whose profile defines color button LEDs (`buttonRgb`). Some of those wheels also include brightness-only encoder rings (`buttonAuxIntensity`, such as the Podium BMW M4 GT3's three encoder rings), whose color is fixed in hardware.

## Base lighting settings

In the device's **LEDs** tab, FanaBridge adds a **Base lighting** section above SimHub's effect profiles, replacing SimHub's own lighting presets. It controls three things:

- **Base colors** — one RGB color per color button LED (starting from the profile's `defaultColor`, or white if none is set) and a brightness level from 0 to 7 per brightness-only encoder ring (starting at full brightness `7`, rendered in the editor using the profile's `fixedColor`).
- **While SimHub is running** — whether SimHub draws the base colors under its effects always (`always`, the default), only during a game (`inGame`), or not at all (`off`, effects only).
- **When SimHub closes** — whether the buttons keep the base colors (`keep`, the default) or turn off (`off`) once SimHub stops driving the wheel.

FanaBridge stores these choices in the device's settings under `buttonLighting` (omitting the object when everything is at defaults and nothing has been saved to the wheel) and pushes the resolved colors and running mode into SimHub's LED module whenever settings load, change, or reset. If the attached wheel's profile changes while SimHub runs (an override or a reloaded custom profile) to one with the same button LED count, FanaBridge re-applies base lighting so default colors follow the active profile.

## What goes on the wire

FanaBridge never sends col01 [`0x0D`](reference/protocol.md#0x0d--button-led-colors-reload-or-factory-reset). It drives button and encoder LEDs solely with the col03 color (`FF 01 02`) and brightness (`FF 01 03`) reports:

| When | What FanaBridge sends |
|------|-----------------------|
| Running frames | Only whichever report (colors, brightness, or both) changed since the last send, with both save flags at `0x00`. |
| Output stops (SimHub closes, the plugin is disabled, the device is switched off, or the wheel disconnects) | The configured exit lighting, live with save flags at `0x00`: base colors when **When SimHub closes** is **Keep base colors**, or black when set to **Turn the buttons off**. Color buttons are sent at brightness 7; brightness-only encoder rings are sent at their base brightness when kept, or 0 when turned off. |
| Power-on save (when the desired exit lighting differs from what FanaBridge last saved to this wheel) | Both reports unconditionally with save flags at `0x01` — the same colors and brightnesses as the exit lighting above (color buttons at brightness 7 with either base colors or black; encoder rings at base brightness when kept, or 0 when turned off). Because a saved report also takes effect live, FanaBridge forces the next frame to repaint so whichever button reports differ from the saved lighting are sent back out live. |

Color buttons always stay at brightness 7 and are darkened through their RGB color (`0x0000` for off). That way a host that later restores colors without touching brightness, as the Fanatec app does, still shows them.

## Saving power-on lighting

Because the wheel provides no way to read back what it has saved, FanaBridge records a signature of the last saved state (profile ID, color slots, and intensity payload) as `savedToWheel` inside `buttonLighting`, and compares the desired exit lighting against it each frame.

Saves run only while the device is switched on, its settings are not faulted, and its own wheel is attached (attachment is re-checked immediately before writing):

- **First connect or mismatch** — if `savedToWheel` is missing or does not match (for example, the first time a wheel connects after upgrading to a build with Base lighting), FanaBridge saves as soon as the wheel is attached.
- **After edits** — changing base colors, encoder brightness, or **When SimHub closes** waits **1.5 s** after the last change before saving, so clicking through the color editor writes to the wheel once rather than on every click.
- **After a failed save** — a save that is not delivered clears `savedToWheel` (since one of the two reports may still have reached the wheel) and retries after **10 s**.
- **Templates and resets** — device templates omit `savedToWheel` because a template may be applied to a different physical wheel. Resetting a device to defaults preserves `savedToWheel`, since resetting SimHub settings does not change what is already stored on the wheel.

Stopping output never saves. Once a save has succeeded, the live lighting sent on exit matches what is stored on the wheel, so closing SimHub looks the same as the next power-on (note that on a Podium BMW M4 GT3, hardware testing showed the brightness-only encoder rings always boot at full brightness regardless of what was saved). If SimHub stops before a pending save runs — within 1.5 s of an edit, or after a failed save — the wheel powers on with whatever it had saved previously.

## Report pacing

On a Podium BMW M4 GT3, the wheelbase forwards one button LED report at a time and drops a queued brightness report when a color report arrives (see [Pacing: colors after brightness](reference/protocol.md#pacing-colors-after-brightness)). To keep brightness updates and saves from being dropped, `LedEncoder` enforces two delays before acquiring the transport batch (so other senders on the transport are not blocked while it waits):

- **16 ms after any brightness report** before sending the next button color report (armed even if the brightness send failed, since it may still have reached the base).
- **30 ms after a save** before sending any button report, colors or brightness.

A run of frames that change only button colors does not wait at all, since no brightness report goes out between them; a color update immediately after a brightness change waits at most one frame (~16 ms).

## History

- **Saved black buttons.** Earlier versions treated the save flags as commits and set them on almost every update. A color-only update saved the colors, so SimHub's black idle frame and exit blank became the wheel's power-on colors, leaving the buttons dark at boot while encoder rings booted bright. Running frames now always send `0x00`, and a device with no `savedToWheel` saves once on first connect, repairing wheels left with saved black colors.
- **Dark encoder rings after the first save.** An early version of the Base lighting save sent the saved pair and then a live pair right after a frame's pair, back to back, causing each color report to discard the brightness report before it. Earlier versions never sent more than one pair per frame, so they never hit it. The hardware lab probes `probe-pswbmw-encoder-save`, `probe-pswbmw-button-report-timing`, `probe-pswbmw-ring-model`, and `probe-pswbmw-ring-model-2` found the cause and established the pacing rules above.
