# Rim Vibration

How FanaBridge drives the vibration motors built into some steering wheels from SimHub's effects, what else drives the same motors, and how they are stopped.

> **Experimental, and not yet proven on hardware.** The report FanaBridge sends is documented in the [protocol reference](reference/protocol.md#0x03--wheel-rim-vibration-motors) from public sources. Nobody has yet confirmed that a wheel takes it from FanaBridge. Until the [`probe-rim-rumble`](hardware-testing.md#bundled-scenarios) scenario has been run on a rim with motors, treat everything below about what the wheel does as expected, not measured.

## Which wheels

A profile says it has motors with `"rumbleMotors": 2`. The only built-in profile that does is the ClubSport Steering Wheel Porsche 918 RSR. Other rims with motors can be added once someone has one to test.

## What you get in SimHub

The device's page gains three tabs, which are SimHub's own:

- **Haptics**: SimHub's effects editor, as on its ShakeIt pages. Each effect can go to either motor or both.
- **Haptics settings**: for each motor, a test button, a correction curve, and an option to hold effects back until an axis is pressed.
- **Controls**: buttons for the overall gain and for mute.

It starts muted, so an update never makes a wheel start vibrating. The speaker button beside the gain slider on the Haptics tab turns it on.

The motors are not listed on SimHub's ShakeIt Motors page. SimHub has no way for a plugin to add an output there; a device can carry its own haptics instead, which is what this is. It needs SimHub 9.12 or later. On an older SimHub the tabs are not offered and the log says why.

These are plain rumble motors: they take a strength, not a frequency. SimHub's effects show a frequency all the same, and it is ignored. An effect such as ABS is felt as a steady buzz for as long as it is active, at the strength the effect gives it.

## What else drives the motors

Nothing reserves the motors for one program. The last report wins.

- **SHO**, in the base's tuning menu, is the motors' overall strength. It is expected to scale what SimHub sends, and at 0 to silence it. FanaBridge never changes it.
- **BLI**, in the tuning menu, makes the base vibrate the rim itself when the brake passes a threshold, whatever a host is sending. Turn it off, or expect the two to overlap. FanaBridge never changes it.
- **A game** that drives the motors through Fanatec's own support, and **Fanatec's software**, send their own levels. With either running alongside, the motors follow whichever wrote last. See [Running alongside Fanatec's software](fanatec-software.md).

## How the motors are stopped

A level is expected to stay in force until the next report, so a motor runs until it is told to stop. FanaBridge sends the stop:

- in any frame in which SimHub's haptics put no level in force, or failed;
- when the wheel is taken off, the base disconnects, or the device is switched off in SimHub;
- while the profile wizard is probing the wheel;
- when the plugin is torn down, and when SimHub closes.

Three things hold whatever a device does:

- **A stop that the base did not take stays owed.** The plugin's own update thread, which keeps running when a device's does not, sends it again about four times a second until it is delivered, and the log says once that a motor may be running.
- **A level nobody renews is stopped.** A device that is driving renews its level every frame. The same plugin thread stops a level that has gone half a second without being renewed, so a motor cannot outlive whatever was feeding it.
- **After teardown nothing can start a motor.** The plugin stops the motors and retires the encoder before it lets go of the base, and a retired encoder refuses every level, so a device frame still in flight cannot switch a motor back on. That last stop is tried three times; if none is delivered, the log says so.

FanaBridge drives one base. With two Fanatec bases on one PC, a stop owed to one of them can go to the other if the first drops off USB with a motor running.

What FanaBridge cannot do is stop a motor after SimHub has crashed or been killed. Whether the base then stops it by itself is one of the things the probe scenario measures. If it does not, the base's power switch does.

## How it is built

`RumbleEncoder` (Core) owns the report. It belongs to the base, like the display encoder, and every device shares it. It sends a level only when it changes, at most about thirty times a second, and never holds a stop back. Whoever sets a level names itself, and a stop from anyone else is ignored, so a device that is not driving cannot end what another one is.

`FanatecRumbleDriver` is what SimHub's haptics hands levels to. It maps the first two motors' gain, in whole percent steps, onto the report, and only while its own wheel is the one attached. It looks up the plugin on every call, so a level cannot go to a transport from an earlier plugin generation.

`FanatecHapticsHost` holds the device haptics part SimHub builds its own haptic devices from, and forwards the device's calls to it. That part is public but not a documented contract, so `HapticsSupport` looks it up by name before anything touches it, and `SimHubHapticsContractTests` pins what is used against the SimHub version the build pins. SimHub's haptics may wait on the UI thread, so the device calls it outside its output gate; see the [Threading Model](threading.md).

The haptics settings are stored in the device's settings under `haptics`. See [Device Settings Lifecycle](device-settings-lifecycle.md#haptics-settings) for how they are kept apart from the rest.
