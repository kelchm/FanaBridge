# Supported Devices

Look for your wheel or hub in the [tested](#tested) and [unverified](#unverified) tables. Both groups have built-in profiles. The columns show which LEDs and displays FanaBridge can drive.

Using a hub? See [which device to add in SimHub](#choosing-a-hub-or-button-module). If your wheel or module is missing, [check what FanaBridge detected](#if-your-device-is-missing) before creating a profile.

## Tested

These profiles have been verified on hardware.

| Device | Rev LEDs | Flag LEDs | Button LEDs | Display |
|--------|:---:|:---:|:---:|:---:|
| ClubSport BMW M3 GT2 V2 | On/Off | — | — | 3-digit |
| ClubSport Formula V2.5 | Full color | Full color | — | 3-digit |
| ClubSport Formula V3 | Full color | Full color | — | ITM |
| ClubSport RS | On/Off | — | — | 3-digit |
| CSL Elite P1 (PS4) | 7 colors + off (RevStripe) | — | — | 3-digit |
| GT Extreme | Full color | Full color | Full color | ITM |
| Podium BMW M4 GT3 | — | — | Full color | 3-digit |
| Podium Hub + Button Module Endurance | Full color | Full color | — | ITM |
| Podium Hub + Button Module Rally | — | — | Full color | 3-digit |

**ITM** displays have live telemetry pages and a Legacy page for gear or speed. The Bentley GT3 page layout is inferred and still needs testing.

## Unverified

These profiles still need confirmation on the listed hardware. A [wheel compatibility report](https://github.com/kelchm/FanaBridge/issues/new?template=2-wheel-compatibility.yml) helps even when everything works. With the wheel or hub attached, click **Copy Debug Info** in FanaBridge settings and paste the result into the report.

| Device | Rev LEDs | Flag LEDs | Button LEDs | Display |
|--------|:---:|:---:|:---:|:---:|
| ClubSport BMW M3 GT2 | On/Off | — | — | 3-digit |
| ClubSport F1 Esports V2 | Full color | Full color | — | 3-digit |
| ClubSport Formula Carbon | On/Off | — | — | 3-digit |
| ClubSport Porsche 918 RSR | On/Off | — | — | 3-digit |
| ClubSport Universal Hub | — | — | — | 3-digit |
| ClubSport Universal Hub V2 | — | — | — | 3-digit |
| ClubSport Universal Hub V2 + Button Module Endurance | Full color | Full color | — | ITM |
| ClubSport Universal Hub V2 + Button Module Rally | — | — | Full color | 3-digit |
| ClubSport Universal Hub for Xbox One | — | — | — | 3-digit |
| ClubSport Universal Hub for Xbox One + Button Module Endurance | Full color | Full color | — | ITM |
| CSL Elite McLaren GT3 V1.0 | — | — | — | 3-digit |
| CSL Elite McLaren GT3 V2 | — | — | — | 3-digit |
| CSL Elite P1 (Xbox) | 7 colors + off (RevStripe) | — | — | 3-digit |
| CSL Elite Porsche Vision GT | — | — | — | 3-digit |
| CSL Elite WRC | 7 colors + off (RevStripe) | — | — | 3-digit |
| CSL GT3 | — | — | — | 3-digit |
| CSL Universal Hub | — | — | — | 3-digit |
| GT DD PRO | On/Off | — | — | 3-digit |
| Podium Bentley GT3 | Full color | Full color | — | ITM |

## Choosing a hub or button module

With the hub attached, click **Add to SimHub** if FanaBridge offers it. To add a device manually, open **Devices → Add (+) → Add New Device** in SimHub.

| What's attached | What to add |
|---|---|
| Button Module Endurance or Rally | Choose the **button module**. If prompted, select the hub it is mounted on. |
| Universal Hub without a button module | Choose the **hub** to drive its own 3-digit display. |
| Podium Hub without a button module | Nothing to add. The hub has no display or LEDs of its own. |
| [Fanatec Wheel Hub](https://help.fanatec.com/hc/en-us/articles/43914984975889-Modular-Wheels-A-FAQ) | Nothing to add. A third-party wheel connects to the PC separately for its controls and display. |

Check which name FanaBridge detects before creating a profile. These two possible matches still need confirmation.

- **ClubSport Universal Hub V2 for Xbox** may appear as **ClubSport Universal Hub V2**.
- **CSL Universal Hub V2** may appear as **CSL Universal Hub**.

## If your device is missing

If you see a module code followed by **(please report)**, FanaBridge detected a module it doesn't recognize. The hub-only profile won't drive it. Please include that code in your compatibility report.

If no profile matches your wheel or the combination of hub and module, use the [New Profile Wizard](../README.md#adding-an-unsupported-wheel) in FanaBridge settings.
