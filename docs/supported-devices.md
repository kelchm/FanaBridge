# Supported Devices

Look for your wheel or hub in the [tested](#tested) and [unverified](#unverified) tables. Both groups have built-in profiles. The columns show which LEDs and displays FanaBridge can drive.

Using a hub? See [which device to add in SimHub](#choosing-a-hub-or-button-module). If your wheel or module is missing, [check what FanaBridge detected](#if-your-device-is-missing) before creating a profile.

## Display types

- **7-segment LED** displays use three physical digits for gear or speed.
- **Basic OLED** displays draw gear or speed using pixels. FanaBridge also offers built-in logo options.
- **ITM OLED** and **ITM LCD** displays have live telemetry pages. Selecting the [Legacy page](displays.md#page-switching-and-the-legacy-page) keeps ITM on.

See [Displays](displays.md) for the settings available on each type.

## Tested

These profiles have been verified on hardware.

| Device | Rev LEDs | Flag LEDs | Button LEDs | Display |
|--------|:---:|:---:|:---:|:---:|
| ClubSport BMW M3 GT2 V2 | On/Off | — | — | 7-segment LED |
| ClubSport F1 Esports V2 | Full color | Full color | — | 7-segment LED |
| ClubSport Formula V2.5 | Full color | Full color | — | Basic OLED |
| ClubSport Formula V3 | Full color | Full color | — | ITM OLED |
| ClubSport Porsche 918 RSR | On/Off | — | — | 7-segment LED |
| ClubSport RS | On/Off | — | — | 7-segment LED |
| ClubSport Universal Hub V2 + Button Module Endurance | Full color | Full color | — | ITM OLED |
| ClubSport Universal Hub V2 + Button Module Rally | — | — | Full color | Basic OLED |
| CSL Elite P1 (PS4) | 7 colors (RevStripe) | — | — | 7-segment LED |
| CSL Elite P1 (Xbox) | 7 colors (RevStripe) | — | — | 7-segment LED |
| CSL Universal Hub | — | — | — | 7-segment LED |
| GT DD PRO | On/Off | — | — | Basic OLED |
| GT Extreme | Full color | Full color | Full color | ITM OLED |
| Podium BMW M4 GT3 | — | — | Full color | Basic OLED |
| Podium Hub + Button Module Endurance | Full color | Full color | — | ITM OLED |
| Podium Hub + Button Module Rally | — | — | Full color | Basic OLED |

> **ClubSport Porsche 918 RSR:** its profile also offers the rim's two vibration motors to SimHub's effects. This is experimental and has not been run on a wheel yet; see [Rim Vibration](rim-vibration.md).

## Unverified

These built-in profiles are based on SDK data and should work. We still need confirmation from owners of the listed devices. A [wheel compatibility report](https://github.com/kelchm/FanaBridge/issues/new?template=2-wheel-compatibility.yml) helps even when everything works. With the wheel or hub attached, click **Copy Debug Info** in FanaBridge settings and paste the result into the report.

| Device | Rev LEDs | Flag LEDs | Button LEDs | Display |
|--------|:---:|:---:|:---:|:---:|
| ClubSport BMW M3 GT2 | On/Off | — | — | 7-segment LED |
| ClubSport Formula Carbon | On/Off | — | — | 7-segment LED |
| ClubSport Universal Hub | — | — | — | 7-segment LED |
| ClubSport Universal Hub V2 | — | — | — | 7-segment LED |
| ClubSport Universal Hub for Xbox One | — | — | — | 7-segment LED |
| ClubSport Universal Hub for Xbox One + Button Module Endurance | Full color | Full color | — | ITM OLED |
| CSL Elite McLaren GT3 V1.0 | — | — | — | Basic OLED |
| CSL Elite McLaren GT3 V2 | — | — | — | Basic OLED |
| CSL Elite Porsche Vision GT | — | — | — | Basic OLED |
| CSL Elite WRC | 7 colors (RevStripe) | — | — | 7-segment LED |
| CSL GT3 | — | — | — | Basic OLED |
| Podium Bentley GT3 | Full color | Full color | — | ITM LCD |

The Bentley GT3 page layout is inferred. Its Legacy page and gear or speed output with ITM off still need testing on hardware.

## Choosing a hub or button module

With the hub attached, click **Add to SimHub** if FanaBridge offers it. To add a device manually, open **Devices → Add (+) → Add New Device** in SimHub.

| What's attached | What to add |
|---|---|
| Button Module Endurance or Rally | Choose the **button module**, then the hub if prompted. If SimHub lists each combination separately, choose the entry matching both. |
| Universal Hub without a button module | Choose the **hub** to drive its own 7-segment LED display. |
| Podium Hub without a button module | Nothing to add. The hub has no display or LEDs of its own. |
| [Fanatec Wheel Hub](https://help.fanatec.com/hc/en-us/articles/43914984975889-Modular-Wheels-A-FAQ) | Nothing to add. The hub has no display or LEDs and passes neither data nor power to the rim. |

**With a module**, SimHub saves settings separately for each hub and module combination. The Endurance and Rally modules have both been tested on the Podium Hub and the ClubSport Universal Hub V2.

**Without a module**, use the Universal Hub profile that matches your hub to show gear or speed on its own display.

Check which name FanaBridge detects before creating a profile. These two possible matches still need confirmation.

- **ClubSport Universal Hub V2 for Xbox** may appear as **ClubSport Universal Hub V2**.
- **CSL Universal Hub V2** may appear as **CSL Universal Hub**.

## If your device is missing

If you see a module code followed by **(please report)**, FanaBridge detected a module it doesn't recognize. The hub-only profile won't drive it. Please include that code in your compatibility report.

If the wheel or hub itself is **Unrecognized**, include its code and **Copy Debug Info** in a compatibility report. The wizard needs a recognized wheel or hub to match a profile.

If FanaBridge recognizes the wheel or hub but has no profile for it or its attached module, use the [New Profile Wizard](../README.md#adding-an-unsupported-wheel).
