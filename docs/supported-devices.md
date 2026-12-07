# Supported Devices

FanaBridge includes built-in profiles for the devices listed below. Each profile tells FanaBridge what it can control on your wheel — which LEDs are addressable, whether color is supported, and what display modes are available.

> **Don't see your wheel?** Use the **New Profile Wizard** in the FanaBridge settings tab to generate a profile for any wheel not listed here. See [Adding an unsupported wheel](../README.md#adding-an-unsupported-wheel) for details.

## Tested

These profiles have been confirmed on hardware, by the maintainer or in user reports.

| Device | Rev LEDs | Flag LEDs | Button LEDs | Display |
|--------|:---:|:---:|:---:|:---:|
| ClubSport BMW M3 GT2 V2 | On/Off | — | — | 3-digit |
| ClubSport Formula V2.5 | Full color | Full color | — | 3-digit |
| ClubSport Formula V3 | Full color | Full color | — | ITM |
| ClubSport RS | On/Off | — | — | 3-digit |
| CSL Elite P1 (PS4) | 8 colors (RevStripe) | — | — | 3-digit |
| GT Extreme | Full color | Full color | Full color | ITM |
| Podium BMW M4 GT3 | — | — | Full color | 3-digit |
| Podium Hub + Button Module Endurance | Full color | Full color | — | ITM |
| Podium Hub + Button Module Rally | — | — | Full color | 3-digit |

> **ITM displays:** devices marked *ITM* show live telemetry pages on their graphical display, plus a legacy page with the classic gear/speed modes. Tested on the Podium Hub + Button Module Endurance, GT Extreme and ClubSport Formula V3; the Podium Bentley GT3's page layout is inferred and not yet tested on hardware.

> **Known gaps:** the ClubSport BMW M3 GT2 V2 report covered the rev LEDs, not the display ([#9](https://github.com/kelchm/FanaBridge/issues/9)). On the ClubSport Formula V3, the ITM display can drop to the legacy page ([#111](https://github.com/kelchm/FanaBridge/issues/111), [#118](https://github.com/kelchm/FanaBridge/issues/118)) and engine mapping always shows 0 ([#118](https://github.com/kelchm/FanaBridge/issues/118)).

## Unverified

These profiles are based on SDK data and should work, but have not been tested on hardware. If you have one of these devices, please [submit a report](https://github.com/kelchm/FanaBridge/issues/new/choose) (choose **Wheel compatibility report**) — even if everything works.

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
| CSL Elite P1 (Xbox) | 8 colors (RevStripe) | — | — | 3-digit |
| CSL Elite Porsche Vision GT | — | — | — | 3-digit |
| CSL Elite WRC | 8 colors (RevStripe) | — | — | 3-digit |
| CSL GT3 | — | — | — | 3-digit |
| CSL Universal Hub | — | — | — | 3-digit |
| GT PRO | On/Off | — | — | 3-digit |
| Podium Bentley GT3 | Full color | Full color | — | ITM |

> **Partial reports:** a GT PRO owner confirmed the display ([#26](https://github.com/kelchm/FanaBridge/issues/26)), but the rev LEDs have since changed to on/off and that hasn't been confirmed. A ClubSport Porsche 918 RSR owner reported the display working but the rev LEDs not lighting ([#28](https://github.com/kelchm/FanaBridge/issues/28)). A CSL Elite WRC report was inconclusive ([#25](https://github.com/kelchm/FanaBridge/issues/25)).

> **Hubs with a button module:** a button module is expected to behave the same on every hub it fits, so these profiles reuse what was tested on the Podium Hub. The ClubSport Universal Hub V2 profiles also match profiles their owners reported working. If you have one of these, please confirm it works.

> **Hubs without a button module:** these profiles drive the hub's own 3-digit display, and apply only while no button module is fitted. The ClubSport Universal Hub V2 and CSL Universal Hub profiles match profiles their owners posted; the other two follow Fanatec's documentation. If you have one of these, please confirm it works. The Podium Hub has nothing to drive without a module.

> **A button module FanaBridge doesn't recognize:** the hub is shown as carrying an unknown module and is not treated as a hub with no module, so nothing is driven until there is a profile for that hub with that module. The **New Profile Wizard** can create one in the meantime; please also [submit a report](https://github.com/kelchm/FanaBridge/issues/new/choose).
