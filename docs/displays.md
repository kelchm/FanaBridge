# Displays

The [supported devices table](supported-devices.md) lists the panel on each wheel or button module. The profile's `display` field selects how FanaBridge drives it.

| Display type | Profile settings | Output |
|---|---|---|
| 7-segment LED | `"display": "basic"`, `"displayPanel": "segment"` | Gear or speed on three LED digits |
| Basic OLED | `"display": "basic"`, `"displayPanel": "oled"` | Gear or speed, plus built-in logo options |
| ITM OLED or ITM LCD | `"display": "itm"` | With ITM on, telemetry pages and the Legacy page. With ITM off, legacy mode. |

A profile with `"display": "none"` has no display output. See the [protocol reference](reference/protocol.md#displays) for the underlying commands.

<a id="basic-displays-7-segment-and-basic-oled"></a>

## 7-segment LED and basic OLED displays

Basic displays are driven by `FanatecDisplayDriver` over `DisplayEncoder`. The **Screen** tab splits behavior into two independent settings:

- **While a game is running (`displayMode`)** — `Gear` (default), `Speed`, `GearAndSpeed` (shows speed, switching to gear for 2 s after each gear change), `GearUpshiftBrackets` (`[G]` when RPM is above zero and redline is reached), built-in logo screens (`Logo`, `LogoInverted`) on basic OLED profiles, or `None` (leave the display to other software).
- **When no game is running (`idleDisplayMode`, `idleDisplayMinutes`)** — defaults to blanking what FanaBridge drew once when a game ends; on basic OLED profiles it can instead show the normal or inverted Fanatec logo for 1, 5, 15, or 60 minutes, or until the next game (`0` means no limit).

When `displayMode` is `None` (and no idle screen is active), FanaBridge blanks anything it previously drew once, releases its hold on `DisplayEncoder` (`HasWritten` becomes false), and writes nothing further — including at plugin shutdown — so another application can own the screen.

### Built-in OLED screens

For a basic OLED, the **Screen** tab offers the normal (`0x01`) and inverted (`0x02`) Fanatec logos for driving, idle time, or both. The firmware reverts after about a minute, so `FanatecDisplayDriver` resends [col01 `0x50`](reference/protocol.md#0x50--built-in-oled-screen) every 15 seconds. Each successful logo write clears the cached gear and speed. The first telemetry frame after the logo therefore repaints even if the value is unchanged.

On the Button Module Rally, a logo refresh can cover the tuning menu while leaving it open. With either logo configured, `TuningMenuFollower` watches the [tuning button](reference/protocol.md#the-tuning-menu-button) on col01 and listens for tuning reports on col03.

- **Button input.** When closed, any press opens the tracked menu regardless of hold duration. When open, releasing the button closes the menu unless a non-host col03 tuning report flipped the Standard/Advanced mode bit (byte 2, bit 7) after at least 1 second of holding (confirming the firmware's Standard ↔ Advanced switch, with a 2.5-second fallback if col03 isn't subscribed). There is no inactivity timeout.
- **External software isolation.** Unsolicited col03 tuning reports never open a closed menu, so tuning writes or profile loads from the Fanatec App or FanaLab cannot pause logo refreshes or invert button tracking.
- **Display output.** While the button is held, the clutch axis is pulled (up to 60 s) or settling for 300 ms after release (CBP adjustment, verified on ClubSport DD+ when the wheelbase exposes the tuning-menu button on col01), or the menu is open, the driver pauses logo refreshes and defers clearing an expired idle logo. On close or after the clutch settle window, the next frame redraws the logo or clears it if the timer expired. If the button watch fails, refreshes resume and may cover the menu until the watch recovers.

**Custom profiles.** Set `"display": "basic"` and `"displayPanel": "oled"` to enable the logo choices. Use `"segment"` for a physical 7-segment display. The New Profile Wizard omits `displayPanel`, so add it by hand if needed. Restart SimHub after a profile change that adds or removes the logo choices.

### Sharing the encoder across devices and tests

`DisplayEncoder` is shared across all device instances and the settings page's Display Test, and increments `WriteCount` on every accepted write. Each `FanatecDisplayDriver` skips unchanged values, so it checks `WriteCount` each frame to notice when another writer (such as a hub device blanking during a module hot-plug, or the Display Test) overwrote the screen and repaints on the next frame.

## ITM displays

Graphical ITM displays are driven by three layers: `ItmSession` (one per wheelbase connection: everything that is the connection's rather than a display's), `ItmLifecycleController` (one per display: a pure state machine for bring-up, page switches and recovery) and `ItmDisplayDriver` (telemetry mapping, rate limiting, and `ParamDefs` suffixes).

### What belongs to the connection

Several ITM commands carry no display id: the gate (`FF 05 02`), `DisplayReset` (`FF 05 05`) and `FF 02 02`. A page set does, but it goes out in order with the ones that don't, inside a cold start or a gate cycle. So every ITM command is sent by the session, and a display sends nothing itself. It says whether it is wanted, and asks the session for a cold start, a page set, a gate cycle, a field reset, or to be off.

| The session (`ItmSession`) | Each display (`ItmLifecycleController`) |
|---|---|
| Sends every ITM command: each display's from that display's own queue, with 100 ms between one display's page sets | Page target and page requests |
| The gate, and the gate-on owed at exit | Subscriptions, the push it expects, and accumulation |
| `DisplayReset` and `FF 02 02` | Retries up to flip-away-and-back, and when to ask for a gate cycle |
| When each display's window after `FanatecService` resets it opens and closes | Which page to restore after such a window, or whether to go off again |
| Reads the firmware's ITM replies and hands each display id's to one display | Tuning-menu button attribution |

Each device instance driving an ITM display puts its display on the session of the wheelbase it is driven through. Inside the session, four things are kept per display and not per connection: the commands the display has asked for and that have not gone out yet, the time of its last page set, what it is owed at exit, and the window it is waiting out after `FanatecService` resets the display.

- A display's queued commands go out only on that display's own update. After a wheel swap the arriving wheel's device can update before the departing wheel's device has been stopped, and the new wheel must then be sent its own bring-up and nothing the old wheel's device still had queued.
- A display that stops takes its queued commands with it. A new one starts with none, and with no earlier page set to keep its distance from, so a driver replaced on the same connection (a profile override that changes the display id) sends its whole bring-up at once. A display that stops and starts again still keeps the 100 ms from its own last page set.
- What is owed at exit is per display because the gate setting lives on the wheel: a device whose wheel was taken off while gated off still owes that wheel a gate-on when it comes back. Only a gate command sent for that display changes what it is owed, so another wheel's bring-up never pays it.

- The window is per display because each display opens it when its own device notices the wheelbase connecting or a wheel being attached. The departing wheel's device can still do that on its last frame after a swap, and that must not move the time the arriving wheel's display is waiting for. Opening or extending one display's window never changes another's, a display that stops takes its window with it, and the question "was this drop the service's doing?" is answered from the window of the display that asks. The `FanatecService` age provider is shared across the connection, though each display queries it when checking an outside cause.

A reply names a display id and nothing else. While a wheel is swapped for another whose display has the same id, two displays with that id are on the session for a frame or so: the departing wheel's, whose device has not been stopped yet, and the arriving wheel's. The replies are then handed to one of them only: the one that joined the session last, which is the arriving wheel's. The earlier display is handed none, its own update reads none (they wait for the update of the display they are for), and it goes on with its own queued commands and its own gate-on owed until its device stops it. If the later display stops first, the earlier one is handed that id's replies again. A display joins when it starts, is told to be off, or first asks for replies, and joining again while already on the session changes nothing.

The session reads replies on the update thread of the device that is driving a display, not on the plugin update thread; see [Threading Model](threading.md). When a wheel change is committed, the replies still waiting are discarded first, since they are the previous wheel's. Where the [host doesn't carry ITM](#hosts-that-dont-carry-itm) no display is on the session and the replies are left unread.

`ItmLifecycleController` and `ItmDisplayDriver` can also be built around an `ItmEncoder` alone. That gives one display a session of its own that only sends, for a host that reads the replies and hands them over itself, as the hardware lab does.

### Hosts that don't carry ITM

`WheelbaseSnapshot.Host` (`ConnectionHost`) describes what the PC is talking to: what kind of thing it is (a wheelbase, a converter standing in for one, or not yet known), its name, and whether it carries ITM to the wheel. An [SRM Conversion Kit](reference/srm-conversion-kits.md) doesn't, because [no known kit firmware implements it](https://github.com/kelchm/FanaBridge/issues/74). What a kit carries is decided in one place, `SrmKitCapabilities`, which is given its firmware version and USB identity. Read the host rather than testing for a kit.

`Capabilities` stays what the attachment itself can do. When it has an ITM display and the host doesn't carry ITM (`WheelbaseSnapshot.ItmHeldBack`):

- The device drives it as a basic display. Gear or speed goes out on col01 as it does for the Legacy page, and no ITM command is sent.
- With ITM on and the Legacy page set to **Nothing**, nothing is written.
- Device Status and Copy Debug Info say that ITM is not supported, and the **Screen** tab explains why. The stored ITM settings are not changed.
- No SimHub restart is asked for, since that compares the attachment's own capabilities.

To try kit firmware that does implement ITM, run this in a terminal, then close and reopen SimHub:

```
setx FANABRIDGE_SRM_ITM 1
```

The setting lasts until you turn it off, which is the same steps with `setx FANABRIDGE_SRM_ITM 0`. On firmware without ITM, leave it off: with it on, a display set to ITM isn't run as a basic display instead.

With it on, FanaBridge treats a kit as carrying ITM, sends the usual commands, reads the replies, and says so in SimHub's log. It is for development; nothing in the UI mentions it.

### While a hardware test has the base

The plugin keeps a pause between its own output and the connection, which a [hardware test](hardware-testing.md#lending-the-base) closes for as long as it has the base. The session is the wheelbase's and is built on the wheelbase's transport, so the plugin has it send its displays' commands, and read their replies, through the pause instead (`ItmSession.SendThrough`). With no test running the pause passes everything on, and what reaches the base is the same. During a test:

- **Nothing is sent.** A display's command is refused by the pause like any other send of FanaBridge's, and recorded in the test's trace as refused. To the session it is a declined write.
- **Nothing is read.** A display reads its replies through the pause, which hands over none while it is closed, so no display reads, routes or acts on a reply, whichever thread asks. The replies are the test's: its rig reads them off the connection (`FanatecWheelbase.DrainItmReports`), and what it reads is handed to the rig and to no display. The wheelbase's discard at a wheel change empties the connection's queue as it always does.
- **The displays are stood down.** At hand-over each device stops its display as it does at shutdown, sending the gate-on it is owed through the session. The plugin then stands down any display still on the session (`ItmSession.StandDown`) and discards the replies waiting, and does both again at hand-back. Standing down stops each display as its own `Stop` does, and also has every display forget the time of its last page set. So after a test no display has a queued command, a window, a push it is waiting for, or a page set to keep its distance from: each starts from cold on its device's next frame, as after a fresh connection.
- **A gate-on still owed is kept**, and nothing else. One the wheel did not take at hand-over stays owed for that display. A device SimHub removes during the test leaves its gate-on with the plugin; it stays recorded in the session for that display, and the plugin pays it through the session, so it is sent once whoever gets to it first.

The lab's own ITM lifecycle is one built around an `ItmEncoder` alone: a session of its own, which sends through the lab's gate guard and reads nothing. Between hand-over and hand-back it is the only one of the two that sends, and the replies it acts on are the ones the rig reads off the connection.

### Lifecycle and sync

The firmware's col03 subscription push is the protocol's only acknowledgment. FanaBridge never caches a page-to-handle table: it adopts handle bindings and declared data types from each push, identifies pages by matching their subscribed parameter set against `ItmDeviceCatalog`, and suspends all `ValueUpdate` and `ParamDefs` sends whenever a page switch, push accumulation window (50 ms), unsubscribe grace window (100 ms), or recovery rung is open.

- **Cold bring-up** — on connect, re-enable, or wheel change (`WheelChangeCount`), FanaBridge clears its handle map and sends `DisplayReset` → gate-off (`FF 05 02 00`) → ITM Enable (`FF 02 02 00`) → `PageSet(DefaultPage)` → gate-on (`FF 05 02 01`). Each command is retried on subsequent frames until the transport accepts it.
- **Recovery ladder** — if no confirming push arrives within 250 ms, FanaBridge escalates through re-`PageSet` (twice) → flip-away-and-back (forces a genuine page change to distinguish silence from already being on that page) → gate cycle (gate-off, `PageSet`, gate-on) → `Unavailable` (retrying the gate cycle on a 5 s, 30 s, 300 s backoff).
- **Telemetry pacing and suffixes** — after each sync, `ItmDisplayDriver` paints values immediately and double-taps them 20 ms later, then sends `ParamDefs` for unit and total suffixes (double-tapped 50 ms later) whenever the suffix set changes. Steady value updates are capped at 40 ms spacing and re-asserted every 500 ms even when unchanged.

### No-game behavior and persistent gate cleanup

- **Game exit and start** — when a game stops while **When no game is running** is set to keep the ITM page up, FanaBridge sends `DisplayReset` (`FF 05 05 01`) to clear fields to placeholders while leaving the ITM page visible. When a game starts again from a settled display, FanaBridge switches back to the configured **Starting Page**.
- **Gating ITM off** — when **When no game is running** blanks the display (immediately or after its time limit), or when the user chooses **Basic (Legacy)** or **Nothing** on the Screen tab, FanaBridge sends gate-off (`FF 05 02 00`). While ITM stays disabled and `FanatecService` is running, FanaBridge queues a second gate-off once the 12 s settle window passes, since the service can switch ITM back on while greeting a wheel without emitting a push.
- **Restoring the persistent gate on exit** — because the wheel remembers the `FF 05 02` gate across power cycles, any gate-off FanaBridge sent for a reason other than the user turning ITM off (waiting for a game, or an interrupted bring-up or gate cycle) marks a gate-on as owed. When output stops, the plugin shuts down, or the device switches away from ITM, FanaBridge sends gate-on (`FF 05 02 01`) — except when the wheelbase is still connected and now carries a different wheel.

### Page switching and the Legacy page

On the **Screen** tab, there are two ways to show gear or speed on an ITM display.

- **Legacy page (ITM on).** Select **ITM** for driving. The **Basic (Legacy)** section controls what FanaBridge writes to the last page. Choosing **Nothing** in that section leaves the page available but stops FanaBridge from writing to it. Switch back to telemetry with the wheel or a SimHub control.
- **Legacy mode (ITM off).** Select **Basic (Legacy)** for driving. FanaBridge switches ITM off and shows gear or speed directly. Select **ITM** again to use telemetry pages.

Both use the same col01 display command, so the gear or speed can look identical. The **Legacy page** has a small **ITM** indicator. **Legacy mode** has no ITM indicator. Character output on the Bentley GT3 LCD is still unverified.

FanaBridge adopts unexpected page changes as soon as it identifies the page from the firmware's subscription push. The exception is a drop to the Legacy page that [ITM Recovery](#itm-recovery) attributes to other software.

SimHub page actions (`ItmNextPage`, `ItmPreviousPage`, `ItmPage*`) can run on any thread. They post requests to a mailbox on `ItmDisplayDriver` under `_actionLock`. The device update thread applies requests only in `Synced` or `Switching` and leaves the saved **Starting Page** unchanged.

### ITM Recovery

**ITM Recovery** (`itmKeepOnDuringGame`, experimental, off by default) restores the previous telemetry page when another program — usually Fanatec's background service (`FanatecService`) — drops the display to the Legacy page. What users should set is in [Running alongside Fanatec's software](fanatec-software.md).

- **Waiting out service bursts** — `FanatecService` moves the ITM display to the Legacy page in bursts (see [Other Writers](reference/protocol.md#other-writers)), and a page sent during a burst is overwritten. When `FanatecService` is running, FanaBridge waits until it is both **12 s** after a wheel attach, a wheelbase connect, or `FanatecService` starting, and **2 s** since the last subscription push before restoring the page. A page requested meanwhile cancels the waiting restore.
- **Following the tuning-menu button** — on wheel and module OLED displays (ITM device ID 3, such as PBME, GT Extreme, and Formula V3), ITM Recovery follows the [tuning-menu button](reference/protocol.md#the-tuning-menu-button) (HID Button 28) on a separate col01 input stream. `HidButtonLocator` reads the button's byte and bit position from the col01 report descriptor rather than assuming the ClubSport DD+'s offset (report ID 1, byte 4, bit `0x80`). If the button was held when the push was read or released within **1.5 s** (with a 50 ms margin for cross-thread read skew), the drop is treated as the user's choice and is never restored, even inside a settle window. If the button is known to be untouched, the drop is treated as an outside drop and restored once the display goes quiet (and past any active settle window), whether or not a game is running.
- **Fallback without the button** — when the button cannot be followed (ITM device ID other than 3, no Button 28 in the descriptor, or the col01 watch failed to start, retried every 5 s), drops inside the 12 s settle window while `FanatecService` is running are waited out and restored regardless of game state. Outside that window, drops are restored only during a game; if the first `PageSet` is answered before the gate-cycle rung, ITM was still on — meaning someone chose Legacy at the wheel — so FanaBridge returns to Legacy without counting the restore.
- **Rate limit and co-driver warning** — ITM Recovery performs at most **3 restores in 30 s**, and a restore that exhausts the recovery ladder settles on Legacy rather than looping. Separately, `FanatecSoftwareMonitor` checks for running `FanatecService` or `Fanatec` processes (cached for 10 s) to warn in the Device Status panel and log when another driver is active.
