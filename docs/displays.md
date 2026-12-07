# Displays

FanaBridge's choices on top of the display protocol in the [protocol reference](reference/protocol.md).

## Built-in OLED screens

FanaBridge offers the normal (`0x01`) and inverted (`0x02`) Fanatec logo screens of [`0x50`](reference/protocol.md#0x50--built-in-oled-screen) on every wheel profile classified with `"display": "basic"` and `"displayPanel": "oled"`. The firmware drops a built-in screen about 60 s after the last `0x50`, so FanaBridge resends it every 15 s.

In wheel profiles, `"displayPanel": "oled"` (alongside `"display": "basic"`) classifies a basic OLED display and enables both logo options; `"displayPanel": "segment"` classifies a physical LED 7-segment display. Profiles created by the Wheel Profile Wizard omit `displayPanel`; it can be added to a profile JSON file by hand.

## Restoring the ITM page

Fanatec's service moves the ITM display to the Legacy page in bursts (see [Other Writers](reference/protocol.md#other-writers)), and a page sent during a burst is overwritten. FanaBridge waits the burst out before restoring its page: until it is both 12 s after a wheel attach, a wheelbase connect or the service starting, and 2 s since the last subscription push.

To tell a page change made at the wheel from one made by other software, ITM Recovery follows the [tuning-menu button](reference/protocol.md#the-tuning-menu-button). FanaBridge reads the button's place from the col01 report descriptor rather than assuming the Podium DD+'s (report ID 1, byte 4, bit `0x80`).
