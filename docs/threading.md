# Threading Model

Which threads run FanaBridge code, how wheelbase state crosses threads, and what each lock guards.

## What SimHub does

Observed with SimHub 9.13.7 (see `.simhub-version` for the version the build currently pins):

- **Plugins share one update thread.** SimHub calls every plugin's `DataUpdate` on the same thread, including when no game is running, and pauses it while restarting its plugin manager between games. Time spent there delays every other plugin.
- **Each added device has its own update thread.** SimHub calls each `FanatecWheelDeviceInstance.DataUpdate` one frame at a time and coalesces skipped frames. `End` runs on the teardown thread after the device's update thread stops.
- **Devices outlive the plugin.** Device instances survive in-process plugin manager restarts and disable/re-enable cycles (which construct a new `FanatecPlugin` instance). See [Device Settings Lifecycle](device-settings-lifecycle.md).
- **Shutdown runs in parallel.** At application exit, `DeviceInstance.End` and `FanatecPlugin.FinalizePlugin` can run concurrently in either order.
- **Control Mapper and WPF run on their own threads.** Control Mapper polls `IVariantProvider` on its own thread; Settings, the wizard, and device panels run on the WPF UI thread.

## Threads

| Thread | Owns / runs | Rules |
|--------|-------------|-------|
| **Plugin update thread** (`FanatecPlugin.DataUpdate`) | `ConnectionMonitor` (connect, heartbeat, reconnect, pending `ForceReconnect`), `FanatecWheelbase.UpdateIdentity()` (drain identity/ITM/SRM queues, settle, commit), Control Mapper reconcile, and `RumbleEncoder.StopIfStale`, which stops a vibration level no device has renewed and resends a stop that failed. | Never do unbounded work; never wait on the UI thread while holding a FanaBridge lock. |
| **`Init`, `End`, `FinalizePlugin`** (SimHub) | `Init` builds the hardware core once per plugin object and attempts initial connect. `End` only saves settings (core stays alive across manager restarts). `FinalizePlugin` unpublishes `Instance`, retires Control Mapper, blanks active devices, and disposes the wheelbase. | Unpublish `FanatecPlugin.Instance` before blanking/disposing so in-flight device frames stop driving. |
| **col03 reader thread** (one per connection) | `FanatecTransport` performs blocking HID reads and routes reports to family queues. Non-consuming taps, including diagnostics and `TuningMenuFollower`'s tuning tap, receive separate copies outside the queue lock. | Keep callbacks short. They may take a leaf lock but must never call back into the transport or write to HID. |
| **col01 watch thread** | `WatchCol01Input` reads a separate input stream for ITM Recovery or built-in OLED logos. It feeds `DisplayButtonTracker` or `TuningMenuTracker`. | Take only the tracker lock. Never write to HID. Disconnect closes the stream. The follower starts a replacement when needed. |
| **Device update threads** (one per device) | `FanatecWheelDeviceInstance.DataUpdate` manages both followers, the display, ITM and LED drivers, and power-on lighting saves under `_outputGate`. After the gate is released, the frame of SimHub's haptics that sets a rim's vibration motors through `FanatecRumbleDriver`. `FanatecLedDriver.SendLeds` dispatches LED writes via `Task.Run`. | Capture one `WheelbaseSnapshot` per frame. Never touch another instance's drivers. |
| **WPF UI thread** (+ display-test scroll timer & wizard blink workers) | WPF controls, profile store load/save/delete, copy-on-write override swaps (`SetProfileOverrides`), synchronous `RefreshCapabilities()`, tuning reads/writes, diagnostics capture, `WizardActive` / `DisplayTestActive` flags. | Never mutate the override dictionary in place; persist settings before `RefreshCapabilities()`. |
| **Control Mapper thread** | `FanaBridgeVariantProvider.GetVariant` and `Poll`. | Check live transport health and read one `WheelbaseSnapshot` for both PID gating and variant formatting. |
| **Whichever thread SimHub runs an action on** (not assumed to be any of the above) | `FanatecPlugin` action callbacks (`ItmNextPage`, `ItmPreviousPage`, `ItmPage*`). | Never touch HID or `ItmLifecycleController` directly; copy `_deviceInstances` under `_deviceInstancesLock` and record requests in each live `ItmDisplayDriver`'s mailbox for its device update thread to drain. |
| **Updater tasks & daily timer** (`UpdateService`) | Self-updater network checks and DLL swap. | Does not touch the hardware core. |
| **Trace writer thread** (optional, when `FANABRIDGE_TRACE` is set) | Formatting and disk I/O for the [HID trace](hardware-testing.md#the-hid-trace). | Takes no FanaBridge locks and never reads live core state. |

## State publication and snapshots

`FanatecWheelbase` publishes connection state, USB product ID/name, `WheelChangeCount`, `IdentityStable`, base/wheel/module/SRM identity, and resolved `WheelCapabilities` together in one immutable `WheelbaseSnapshot`, exposed via a single `volatile WheelbaseSnapshot _snapshot`.

- **Single publish path (`PublishSnapshot`):** Every transition (`Adopt`, `Disconnect`, settle start, unchanged settle end, `CommitIdentity`, `CommitSrmIdentity`, `RefreshCapabilities`) runs under the leaf `_stateLock`. Because the previous snapshot and the immutable override map are read under the same lock that stores the new snapshot, an identity commit on the plugin update thread and `RefreshCapabilities()` on the UI thread cannot interleave or overwrite each other with stale capabilities.
- **Pure in-memory resolution:** `ResolveCapabilities` is `static` and runs in memory under `_stateLock` with no disk I/O, logging, or callbacks. Callers ensure the catalog is loaded (`WheelProfileStore.EnsureLoaded()`) outside the lock. `WheelProfileStore` itself uses immutable snapshot-and-swap on `Reload()`.
- **Copy-on-write overrides:** `SetProfileOverrides` copies the caller's map into a private case-insensitive dictionary outside `_stateLock` and swaps the reference under it. UI helpers (`ProfileOverrideRules`) always produce new dictionaries rather than mutating in place.
- **Events outside locks:** `WheelChanged` carries no state (`event Action`) and is raised after `_stateLock` is released; handlers read `Snapshot`. An unchanged settle restores `IdentityStable` without re-resolving capabilities, bumping `WheelChangeCount`, clearing buffered ITM reports, or raising `WheelChanged`.
- **Live transport health vs. published snapshot:** `FanatecWheelbase.IsConnected` remains backed by `IDeviceTransport.IsConnected` so `ConnectionMonitor`, device admission, and Control Mapper see a dropped HID stream immediately. `ConnectionMonitor.IsConnected` is `volatile` for UI/status consumers.
- **Plugin handoff:** `FanatecPlugin.Instance` and `FanatecPlugin._wheelbase` are `volatile`. Cross-thread readers (`FanatecWheelDeviceInstance`, `FanatecDevicesRegistry`, `FanaBridgeVariantProvider`, `ControlMapperBridge`, `DiagnosticsReport`, `SettingsControl`, `WheelProfileWizardDialog`) capture one snapshot per frame or operation.

## Locks and ordering

| Lock | Guards | Rules |
|------|--------|-------|
| `FanatecWheelbase._stateLock` | Computing and publishing `_snapshot`; swapping `_profileOverrides`. | **Leaf lock.** Never hold across I/O, logging, events, callbacks, or any other lock. |
| `FanatecWheelbase._itmLock` | Staged ITM subscription reports (`_itmReports`). | **Leaf lock.** Cleared before publishing a committed wheel change; never nested with `_stateLock` and never logs while held. |
| `ReportStream` queue locks (transport) | Per-family HID input queues (`Identity`, `Itm`, `Srm`, `Tuning`). | **Leaf lock** inside the transport. |
| `FanatecWheelDeviceInstance._outputGate` | Serializes `DriveHardware` against `FinalizePlugin` → `BlankOutput`. | Never nests with another device's `_outputGate` or waits on the UI thread. |
| `FanatecWheelDeviceInstance._powerOnGate` | Pending power-on button lighting edit and retry timestamps (`_powerOnWanted`, `_powerOnEditedAt`, `_powerOnFailedAt`). | **Leaf lock.** Taken by settings listeners and by the device update thread. |
| `LedEncoder` / `LegacyLedEncoder` / `DisplayEncoder` / `RumbleEncoder` locks | Per-encoder pooled buffers and dirty/write tracking (`DisplayEncoder` also updates `HasWritten` and `_writeCount` under it; `RumbleEncoder` the level in force, who set it, whether a stop is owed, and whether it is retired). | Below `_outputGate` (and UI display test / wizard / `FinalizePlugin` clear); may call into the transport write lock. |
| `FanatecTransport` write lock | HID writes, multi-report batches, and stream teardown. | Below encoder locks and direct transport callers (tuning, diagnostics, identity enable/query); never takes locks above it. |
| `FanatecPlugin._deviceInstancesLock` | Registered `FanatecWheelDeviceInstance` list. | Short reads/copies only; `FinalizePlugin` copies the list out before calling `BlankOutput()`, and ITM page actions copy it out before posting to `ItmDisplayDriver`. |
| `ItmDisplayDriver._actionLock` | Cross-thread pending ITM page action mailbox (`_hasPendingAction`, `_pendingJump`, `_pendingSteps`). | **Leaf lock.** Taken by an action callback, by the device update thread each frame and when it stops the display, and by teardown; some of those hold `_outputGate` and some hold nothing. Nothing else is taken while it is held, and no call into `ItmLifecycleController` or the transport is made under it. |
| `DisplayButtonFollower` / `TuningMenuFollower` lock | Device updates and teardown use this lock for button discovery, watch lifetime and tuning subscriptions. | Acquire the follower lock before the transport write lock, tuning queue lock or tracker lock. Never take the follower lock while holding any of those locks or from a callback. |
| `DisplayButtonTracker` lock | ITM button timing. Each replacement watch gets a fresh tracker. | **Leaf lock.** The col01 watch thread records button events. The device update thread reads their timing and compares it with the timestamp of the ITM push. |
| `TuningMenuTracker` lock | Button state, clutch-hold/settle state, and tuning setup byte for a single attachment, including watch retries. | **Leaf lock.** Checking the watch identity and applying the input happen under this lock. |
| `FanatecDeviceSettings` lock | Per-device settings snapshot and persistence. | See [Device Settings Lifecycle](device-settings-lifecycle.md); may be taken below `_outputGate`, and never takes locks above it. |
| `ControlMapperBridge._sync` / `ControlMapperIntegration` lock | Provider registration and `CustomName` stamping. | May read `_deviceInstancesLock` (via `GetConnectedWheelDisplayName`) and SimHub's Control Mapper list lock; never held across `RequestReEnumerate()` (which dispatches to the UI thread). |

`HidTrace` event recording is lock-free and safe to call under any lock above.

### ITM button timing

`HidReportQueue.Enqueue` timestamps each ITM push on the col03 reader thread. The device update thread passes that timestamp to `DisplayButtonFollower.OnPushHandling` so a delayed frame still checks the button at the time of the push. The col03 reader never needs the ITM button tracker.

### Tracking the OLED tuning menu

`TuningMenuFollower` keeps one tracker and one col03 tuning subscription per attachment. A col01 watch can stop and restart during that lifetime. Keeping the tracker lets a tuning callback already in flight finish against the same state. A replacement watch starts with no button held. The tracker ignores input from the old watch.

- **col01** supplies button presses/releases and the analog clutch axis (pausing logo refreshes during CBP paddle holds up to 60 s and for a 300 ms post-release settle window before repainting). **col03** supplies tuning reports so `TuningMenuTracker` can track the setup byte (byte 2) and confirm a Standard ↔ Advanced mode switch (bit 7 flip after at least 1 s of holding Button 28 in an open menu) while ignoring FanaBridge's own host tuning operations (and a 500 ms settle window afterward). Unsolicited `FF 03` reports never open a closed menu.
- **Device updates** check the menu's transition count as well as its current state. An open and close between frames still invalidates the cached logo. While the button watch is unavailable, refreshes continue.
- **Teardown** retires the tracker under its lock before disposing either subscription. Late callbacks cannot change a new attachment's state. Ending Display Test invalidates the display driver's cached output without clearing the tracked menu state.

## Practical notes and boundaries

- **Expected transport waits:** Tuning reads (~1 s), diagnostics converter probes (~0.7–1.2 s), initial identity reads (~0.5 s), and reader-thread join on disconnect (up to ~1 s) can hold the transport write lock briefly.
- **Wizard and display test exclusion:** `FanatecPlugin.WizardActive` and `DisplayTestActive` are `volatile` flags polled by `DriveHardware` so probe/test output isn't overwritten by frame updates.
- **Individual SimHub properties:** SimHub invokes each `FanaBridge.*` delegate separately, so two adjacent properties can occasionally observe consecutive snapshots during a transition.
- **SimHub's haptics runs outside the output gate.** It may wait on the UI thread, and teardown can run on the UI thread while it waits for `_outputGate`. The ordering the gate gives the other outputs comes from the encoder instead: `FinalizePlugin` retires `RumbleEncoder` before it disposes the transport, and a retired encoder refuses every level, so a frame still in flight cannot start a motor after the last stop.
- **In-flight frames:** A device frame admitted right before a wheel swap or disconnect finishes its current draw and drops to `Scanning` (and blanks/stops) on the next frame.
