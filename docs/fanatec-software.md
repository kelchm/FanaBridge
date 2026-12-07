# Running alongside Fanatec's software

A Fanatec wheel, hub or button module takes LED and display commands from any program that sends them, and nothing reserves it for one program: whichever writes last wins. FanaBridge works best with Fanatec's own software not running while you drive.

## What runs, and what matters

- **The Fanatec App** (`Fanatec.exe`) is the settings window. Closing it doesn't stop the background program below.
- **FanatecService** (`FanatecService.exe`) is a background program that starts when you sign in to Windows. It's the one that writes to the display. It's an ordinary startup app, not a Windows service, so you won't find it in Windows Services.
- **Fanatec Wheel Service** (`FWPnpService`) is the one real Windows service. It only keeps the wheelbase from being suspended and never touches the LEDs or display. Leave it alone.

## Recommended: keep FanatecService closed while you drive

You don't need to uninstall anything. Keep the Fanatec App for firmware updates and wheelbase settings.

1. **Stop it starting with Windows:** in Task Manager, open **Startup apps** and disable **FanatecService**.
2. **Stop it now:** close the Fanatec App, then end **FanatecService** in Task Manager.
3. **When you need the Fanatec App** (a firmware update, wheelbase settings): open it as usual. It starts FanatecService again for that session. When you're done, close the app and end FanatecService again.
4. **If you use FanaLab**, close it too while you drive.

Without FanatecService, force feedback, inputs, the wheelbase's tuning menu, wheel hot-swaps, sleep and wake, and all of FanaBridge's LEDs and displays keep working. What needs FanatecService is the Fanatec App's own features, such as profiles it loads when a game starts.

## What FanatecService does to the display

Seen on a ClubSport DD+ with a Podium Hub and Button Module Endurance, with the Fanatec App's ITM option off:

| When | What happens |
|---|---|
| FanatecService starts (at sign-in, or when the Fanatec App is opened) | For about 9 seconds it resets the ITM display and moves it to the Legacy page. |
| A wheel or hub is attached | For about 4 seconds it moves the display to the Legacy page and switches ITM on and off. |
| A game's launcher starts, and that game has a **Favorite** profile in the Fanatec App | Applying the profile moves the display to the Legacy page. Without a Favorite profile, nothing happens. |
| The Fanatec App's **ITM** option is on | It writes to the display about 30 times a second whenever you're in the car, whether the game is set to native support or Fanatec App support. |

With FanatecService closed, none of this happens.

## If you keep FanatecService running

1. **Turn ITM off in the Fanatec App.** With it on, FanatecService overwrites the display for the whole session, and nothing FanaBridge does can win.
2. **Remove the Favorite profile** from games you drive with FanaBridge, unless you rely on the Fanatec App loading it.
3. **Turn on ITM Recovery** on the device's Screen tab in SimHub. When FanatecService starts or a wheel or hub is attached, FanaBridge waits for it to finish and brings your ITM page back. On wheels and modules with a tuning-menu button, it also brings the page back after a Favorite profile is applied, and leaves a Legacy page you pick yourself with that button alone. If something keeps switching the display away, Recovery pauses after 3 tries in 30 seconds and says so in Device Status.

FanaBridge also handles some of this without Recovery. It brings the ITM display back to your Starting Page when a game starts, unless the display is in the middle of changing pages. While ITM is off, whether turned off or blanked between games, it switches it off again once FanatecService has finished with a newly attached wheel or hub.

FanaBridge's settings page warns you under Device Status while an ITM display is in use and FanatecService or the Fanatec App is running.

## Games

Some games write to Fanatec wheels themselves, with FanatecService closed and their own Fanatec option off. iRacing sets the rev LEDs to Fanatec's default colors when you leave a session. If your SimHub LED profile is dark or doesn't change when no game is running, those colors stay lit until the LEDs next change.
