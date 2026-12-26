# Hardware Testing

How to record exactly what FanaBridge sends to the hardware and receives from it, so that two builds can be compared without anyone watching the wheel, and how to measure what the hardware itself keeps across physical events.

Two tools do this. The [HID trace](#the-hid-trace) is built into FanaBridge and records every report. The [hardware lab](#the-hardware-lab) walks the person at the rig through a scenario one step at a time and drives the hardware itself. It runs in two places: a developer EXE, which runs with SimHub closed and also compares two sessions, and [the plugin](#running-a-scenario-from-the-plugin), where someone who has only FanaBridge installed can run a scenario on hardware the project does not own. [Running a Hardware Test](hardware-test.md) is the page to point a tester at.

## The HID trace

The trace records every HID report the transport sends or receives, with a timestamp and the outcome of each send. It is off by default. When it is off, each instrumented call costs one volatile read and a null check.

### Turning it on

Set `FANABRIDGE_TRACE` to a directory before SimHub starts. The plugin reads it once, when it builds its transport, and writes one new file per SimHub process.

```powershell
$env:FANABRIDGE_TRACE = 'C:\FanaBridge\traces'
& 'C:\Program Files (x86)\SimHub\SimHubWPF.exe'
```

SimHub's log shows `FanaBridge: HID trace started, writing <path>` once the file is open. To turn tracing off, start SimHub without the variable. There is no setting in the UI.

A directory the writer cannot use (a bad path, no permission, a full disk) stops the trace and logs `FanaBridge: HID trace stopped: <reason>`. It never stops the plugin from loading or changes what is sent.

The directory is created if needed. Files are named `fanabridge-<source>-<UTC start>-<pid>.jsonl`, for example `fanabridge-plugin-20261128-141502-417-9120.jsonl`.

### What it costs

Recording never does I/O, takes no lock, never waits and never throws on the thread that sends or receives. Sends run under the transport write lock, so the calling side only copies the report, reads the QPC counter and publishes the event to a preallocated ring. A producer reserves room and takes a slot with two atomic increments and publishes it with one write. It never retries, so it never waits for another producer either: if one is preempted between taking its slot and publishing it, the others take the slots after it and return. One background thread per process, `FanaBridge trace writer`, assigns sequence numbers, formats and writes the ring at least every 50 ms.

The ring holds 65,536 events. Whenever an event cannot be published without waiting (the ring is full, or recording failed), it is dropped and counted. The file then gets a `dropped` record: an aggregate loss notice that says how many events were lost since the previous one, not which. A trace with a `dropped` record is incomplete and should not be used for a comparison.

When the plugin is torn down and its last transport is disposed, the transport asks the writer to write out what is recorded and close the file, and does not wait. A transport built later (a re-enabled plugin) reopens the same file and appends to it; anything recorded in between waits in the ring until then. It resumes only the original file, exactly as it was left. If the file was moved, deleted, replaced or truncated while closed, the trace stops instead of starting a file whose `seq`, events and footer would not match: it logs `FanaBridge: HID trace stopped: <reason>`, writes no footer, and, when the original file is still there but shorter, ends it with a `{"kind":"fault","reason":…}` record. When SimHub exits, the trace stops admitting events, waits for any recording already under way, and writes out the ring and a footer, reopening the file if teardown closed it. SimHub's exit waits at most a second for that. A file without a footer was cut short: SimHub was killed, or the writer could not finish within that second.

### What is in it

The file is [JSON Lines](https://jsonlines.org/): one JSON object per line. Every line has a `kind`.

The first line is the header:

```json
{"kind":"header","format":"fanabridge-trace","formatVersion":2,"source":"plugin","t":"2026-11-28T14:15:02.4171234Z","clock":{"qpc":81234567890,"utc":"2026-11-28T14:15:02.4171234Z","frequency":10000000},"fanabridge":"0.7.0-preview","commit":"8fdcffc","build":"Release","host":"SimHubWPF","hostVersion":"9.13.7.0","pid":9120,"capacity":65536}
```

`fanabridge`, `commit` and `build` come from the Core assembly. `host` and `hostVersion` are the process and its file version, which in SimHub is SimHub's version. `clock` pairs one QPC reading with the precise UTC clock, read together when the session started; see [Time](#time).

Each event line has these fields:

| Field | Meaning |
|-------|---------|
| `t` | The event's time in UTC, ISO 8601 with 100 ns digits, for display. Worked out from `qpc` and the header's `clock`, so it always agrees with `qpc`. |
| `seq` | File order, assigned by the writer: 1, 2, 3 … with no gaps, across reopens. |
| `qpc` | The event's time as a QPC (`QueryPerformanceCounter`) reading. Use this to order and merge. What it marks depends on the kind; see [Time](#time). |
| `qpcEnd` | On a send that made a write call, the QPC reading just after the call returned. |
| `thread` | Managed thread id of the caller. |
| `instance` | On `out` and `in`, the transport object that sent or read the report, matching the `instance` of its `transport.*` markers, so overlapping transports can be told apart. |
| `kind` | `out`, `in` or `mark`. |

A write attempt (`out`):

```json
{"t":"…","seq":812,"qpc":81240117304,"qpcEnd":81240117391,"thread":31,"instance":2,"kind":"out","ch":"col03","via":"stream","hex":"FF0100F800F800…","result":"delivered"}
{"t":"…","seq":813,"qpc":81240117502,"qpcEnd":81240121644,"thread":31,"instance":2,"kind":"out","ch":"col01","via":"stream","hex":"01F8090102780600","result":"failed","error":"The device is not connected."}
{"t":"…","seq":814,"qpc":81240121650,"qpcEnd":81240121702,"thread":31,"instance":2,"kind":"out","ch":"col01","via":"writefile","hex":"01F8090102780600","result":"delivered","written":8}
```

- Each write call is its own line. On col01, a HidSharp stream write that fails is followed by a `WriteFile` attempt, and the trace shows both, each with its own `result`.
- `ch` is the collection: `col01` (8-byte legacy control: 7-segment, legacy and base rev LEDs, display ownership) or `col03` (64-byte control: LEDs, ITM, the FF 08 identity commands, tuning).
- `via` is the write call: `stream` (HidSharp) or `writefile` (the Win32 fallback on col01). A refused send has none.
- `hex` is the whole report as sent, report id included.
- `result` is `delivered` (the call succeeded), `failed` (the call failed; `error` says why) or `refused` (no call was made because the transport was not open or the report had the wrong length; `error` says which). In the plugin a send is also refused while a hardware test has the base (`error` is `paused: a hardware test has the base`). That one is recorded with the first three bytes of the report only: they say which command it was, and the rest can be what a game or a person put on a display.
- `written` is the byte count `WriteFile` reported. When it is less than the report, the line also has `"short":true`; the transport still treats that as sent, as it always has.

A received report (`in`) has `ch`, `hex` and, on col03, `family`: `identity` (FF 08), `itm` (FF 05), `srm` (DD), `tuning` (FF 03) or `other`. The reader thread records every report it reads, including the ones the transport then drops as `other`. On col01, the diagnostics capture's reads are recorded too (the separate col01 input watch for ITM Recovery's tuning-menu button is not).

A marker (`mark`) has a `name` and optional `fields`. The transport and connection monitor write these:

| Name | When | Fields |
|------|------|--------|
| `transport.created` | A transport object is built. A new plugin object builds a new one, so this also marks a plugin generation. | `instance` |
| `transport.connect` | Each attempt to open the streams. | `instance`, `pid`, `ok`, `status` |
| `transport.disconnect` | Open streams are closed. | `instance` |
| `transport.disposed` | The transport is disposed, at plugin teardown. | `instance` |
| `monitor.connect-attempt` | The connection monitor tries to connect: at start (`initial`) and after each cooldown. | `ok`, `initial` |
| `monitor.disconnect` | The monitor drops the connection. | `reason` |
| `monitor.reconnect-requested` | Someone asked for a reconnect, such as the Reconnect button. | |

Identity changes need no marker: every FF 08 report the base pushes is an `in` line with `family` `identity`, so a swap shows up as the readings themselves.

The last line is the footer, `{"kind":"footer","t":"…","qpc":…,"events":12345,"dropped":0}`. It is written only when the process exits, after every event that was admitted has been written or counted as dropped, so `events` plus `dropped` is everything recorded.

### Time

Every event is stamped with a QPC reading on the thread that recorded it. QPC is one counter for the whole machine, so the plugin's trace and the hardware lab's file share a timeline and merge by `qpc` directly. It is monotonic and does not move when Windows adjusts the clock. Readings from different boots, or different machines, are not comparable.

What `qpc` marks, per kind:

| Kind | `qpc` | `qpcEnd` |
|------|-------|----------|
| `out` with a write call | Submission: just before the write call. | Completion: as soon as it returned or threw, before anything else, the error text included. |
| `out` refused | When the send was refused. | none |
| `in` | Completion: as soon as the read returned the report, before the reader does anything else. | none |
| `mark` | When it was recorded. | none |

A device cannot answer a request it has not been sent, so a reply's `qpc` is always later than the `qpc` of the request that triggered it, even when the reader records the reply before the write call returns. Sort by `qpc`, then by `seq`, to get event order. File order (`seq`) is the order events were published: it matches `qpc` order within one thread, but events from different threads can appear in either order.

To turn a `qpc` into UTC, take the header's `clock`: `utc + (qpc − clock.qpc) ÷ frequency` seconds. That is how `t` is written. Each file has its own anchor pair, so two files' `t` values can differ by the precision of their anchors (about a microsecond); their `qpc` values do not.

### Reading a trace

Each line stands alone, so ordinary tools work:

```powershell
# Every failed or refused send
Get-Content trace.jsonl | ConvertFrom-Json | Where-Object { $_.result -and $_.result -ne 'delivered' }

# The identity readings, with time
Get-Content trace.jsonl | ConvertFrom-Json | Where-Object family -eq 'identity' | Select-Object t, hex
```

In an FF 08 report, byte `0x18` (characters 48–49 of `hex`, counting from zero, when the report starts with `FF`) is the wheel or hub code and byte `0x1F` is the module; see [the system report](reference/protocol.md#0x08--system-report-identity).

## The hardware lab

The hardware lab is one runner with two hosts:

- `src/FanaBridge.Lab` is the part that runs a scenario: the scenario format and its validation, the step runner and its window, the output commands and the ITM handling. It does not open the base or start a trace itself. The program it runs in, its host, does that, and says which modes it offers, which steps it can run, and what the window calls things. A scenario in a mode its host does not offer, or with a step its host cannot run, is listed, with the reason, and cannot be started.
- `tools/FanaBridge.HardwareLab` is the developer EXE, the host most of this page describes. It can run every step. It adds its own connection to the base, the USB and SimHub steps, the SimHub mode, and the commands that compare and summarise sessions. It is never shipped.
- `src/FanaBridge/HardwareTest` is the plugin as a host. It runs the scenarios built into the plugin against the connection the plugin already holds; see [Running a scenario from the plugin](#running-a-scenario-from-the-plugin).

All three are built with the solution and tested in CI. `FanaBridge.Lab` is merged into the shipped `FanaBridge.dll`; the EXE is not part of any artifact.

```powershell
dotnet build FanaBridge.sln
tools\FanaBridge.HardwareLab\bin\Debug\FanaBridge.HardwareLab.exe
```

It needs SimHub installed, because it uses the HidSharp and Newtonsoft.Json that SimHub ships, as the plugin does.

### Two modes

- **Standalone** answers what the hardware does by itself. SimHub is closed. The lab opens the base through FanaBridge.Core's own transport, connection monitor, encoders and ITM lifecycle, sets known output states, and records everything in one trace file in the HID trace format, with the step events in the same file. The lab never repaints on its own: after a reseat, swap or reconnect it sends nothing until the scenario says so, because that is the thing being measured.
- **SimHub** answers whether a build changes what FanaBridge sends. The lab does not open the base. It closes SimHub, starts it again with `FANABRIDGE_TRACE` pointing at the session folder, and records only step events, stamped with the same QPC clock as the plugin's trace. The diff merges the files by `qpc` (see [Time](#time)). Files that do not share one QPC timeline, such as traces in the older format without `qpc`, are merged by UTC time instead, with a warning.

### What the lab sends that is not fully understood

Standalone sessions drive the base through FanaBridge.Core, so they send what the plugin sends, including commands whose meaning is not settled:

- `FF 02 02 00`, ITM Enable, which the ITM lifecycle sends at bring-up to match the official software. In testing it has had no observable effect; its semantics are unresolved (see [the protocol reference](reference/protocol.md#0x02--itm-enable)).
- The SRM query, `00 DE FA AD` on col03, which Core sends to find out whether a connection is an SRM kit. It goes to any base that hasn't sent its system report, and to one that has if its USB product ID is [one that kits share](reference/srm-conversion-kits.md#telling-a-kit-from-a-wheelbase). The first is asked every second, until a system report arrives or a kit names a wheel, and the second up to three times per connection. It is not documented by Fanatec. No genuine base we have asked answers it.
- `FF 05 02 01`, the ITM gate-on. The gate is persistent: it survives power cycles. The lifecycle's cold bring-up and its last recovery rung both send gate-off, a page set, and gate-on, so the lab remembers a gate-off it sent without a delivered gate-on and sends gate-on when it lets ITM go, at a timeout, a cancel, an abort or the end of the session. A raw step can send a gate-off as well. That one is left as the scenario put it until a later gate report replaces it, and the lab sends gate-on when the session ends, or just before `labDisconnect` closes the lab's own connection. If the base cannot be reached by then, the gate stays off and the lab says so. There is no command to read the gate's state, so the lab never changes a gate it did not turn off itself.

On the way out of a standalone session (the end, an abort or closing the window), the lab also blanks every output it lit, as best it can, and hands the 7-segment back to the firmware. These exit rules, the gate-on included, run on the thread that does the lab's hardware work, straight after its last pass and before the lab closes its connection to the base. A step that thread is in the middle of is finished first. If that takes more than three seconds, the lab stops waiting and says so. The exit rules still run when the step ends, and the lab keeps running until they have, for up to half a minute, even if its window is closed. Another session does not open the base until then.

### The runner

The runner shows one step at a time in large text. Every step start and end, every answer, redo, pause and abort is a marker in the session's trace.

The header's "Step 3 of 14", its progress bar and the scenario list's badge count only the steps the person acts on (`instruct` and `observe`, `Step.IsHuman`). While automatic steps run, the counter shows the number of the next one, beside a working bar. Questions are laid out as a centered single-column vertical accordion (max width 780 px): only the active question is expanded at a time, with its answers as full-width radio rows stacked in order and "Something else" last under a divider. Answering a question collapses it to a one-line green summary row showing the chosen answer pill (and a `· note` tag if noted) and automatically expands the next unanswered question; clicking any collapsed row or pressing `Up`/`Down`/`Tab` re-expands it to edit. A single-question screen stays expanded.

| Key | Does |
|-----|------|
| Space or Enter | Done, or Next once every question is answered. A held key counts once, and nothing completes while paused |
| 1–9 | Answer the active question; answered questions collapse and focus advances to the next unanswered one |
| Up, Down, Tab | Expand and switch between questions |
| N | Open a note on the active question (Enter or Esc leaves the note). Each question also has an "Add a note" button. An empty note closes again |
| Backspace | Go back to the previous step you did, and run from there again (automated steps in between run again) |
| P | Pause or resume |
| R, S | Retry or skip a failed automated step |
| Esc | Abort, after a confirmation; what was recorded is kept |

Choosing "Something else" opens the note and puts the cursor in it. When the session ends, the runner shows its summary.

Sessions are saved under `Documents\FanaBridge Lab\sessions\<time>-<scenario>-<label>\`, with a copy of the scenario. The label names the build under test, such as `main` or `pr-147`. A session never shares a folder: when the name is taken, by a session started in the same second or by a folder or zip left under it, the next one gets `-2`, `-3` and so on.

Command line:

```text
FanaBridge.HardwareLab.exe [run] [scenario.json] [--label <name>] [--out <dir>] [--simhub <SimHubWPF.exe>]
FanaBridge.HardwareLab.exe diff <sessionA> <sessionB> [--tolerance-ms 50] [--strict-input] [--verbose] [--json <file>]
FanaBridge.HardwareLab.exe summary <session>
FanaBridge.HardwareLab.exe validate [scenario.json ...]
```

### Running a scenario from the plugin

The plugin's settings page has a **Run a Hardware Test** link in a HARDWARE TEST section of its own, near the bottom of the page. It opens the same runner window, hosted by the plugin, with a tester's words in place of a developer's ("test" for scenario and session, no build label, no mode badge). The tester picks a scenario, follows the steps, and ends with a folder, which they save as a zip wherever they choose, to attach to an issue. [Running a Hardware Test](hardware-test.md) is written for them.

What is different from the EXE:

| | Developer EXE | Plugin |
|---|---|---|
| Scenarios | Every JSON file next to the EXE, or one named on the command line | Only those embedded in the build: `probe-podium-dd-base-display` and `probe-rim-white-led` for now. No file, setting or download can add one |
| Modes | Standalone and SimHub | Standalone only: the lab drives the base |
| `software` steps | All | None. SimHub and the USB device cannot be restarted from inside SimHub, and `labDisconnect` and `labReconnect` are not offered because the connection is the plugin's, not the lab's, to close |
| Connection | Its own: it opens the base, and its rig thread runs the connection monitor | The plugin's. The plugin's update thread keeps connecting, reconnecting and reading identity; the lab only sends through it |
| A scenario that names its wheelbases (`wheelbases`) | Shown with the bases it is for, and run on whatever is connected | Refused on any other base: listed as not available, with the reason. `FANABRIDGE_HARDWARE_TEST_ANY_BASE=1` lifts that (below) |
| Other senders | None: SimHub is closed | FanaBridge's own output, which is paused for the session, and the connection's upkeep, which is not (below) |
| Which base | The one it opened | The one the plugin's connection was on when the session opened, taken once: the base requirement is checked against that, and the hand-over confirms it is still that base before anything is sent. The connection can reconnect to another; the session then sends nothing (below) |
| Trace | Started before the base is opened | Its file is opened when the session opens, and a session whose file cannot be opened is refused. It records what the connection carries only from the hand-over, once FanaBridge's own output is paused |
| Sessions | `Documents\FanaBridge Lab\sessions\<time>-<scenario>-<label>` | `<SimHub>\PluginsData\FanaBridge\Hardware tests\<time>-<scenario>`, where `<SimHub>` is the folder SimHub's own assemblies load from, not the working directory; `%LOCALAPPDATA%\FanaBridge\Hardware tests` when that cannot be written to, and the same under the temporary folder failing that. Folders earlier builds left under `Documents\FanaBridge\Hardware tests` are left alone |
| The zip | None | "Save as zip" asks where, in a standard Save dialog over the runner, suggesting `FanaBridge-hardware-test-<folder>.zip`, then shows it selected in Explorer. Cancel writes nothing |
| `diff`, `summary`, `validate` | Yes | No. A tester's folder is read with the EXE: `summary <folder>` works on it as on any session |
| A failed step | Retry or Skip, as the developer chooses | Retry, then stopping the test, for a step that sends to the base (`set`, `blank`, `readIdentity`): Skip is not offered, because the question after it asks what the command did. Skip stays for a step that only waits (`LabWording.CanSkip`) |
| Closing the window over a session | Asks first, on every close | The same. `RunnerWindow.EndWithoutAsking` is the one call that ends a session unasked, and only the plugin makes it |

Scenarios are bundled because a scenario can send raw reports, including ones that change settings a base keeps. Each one in the plugin is reviewed for running on someone else's hardware. They are embedded from the files in `tools/FanaBridge.HardwareLab/Scenarios/` (see the `EmbeddedResource` items in `FanaBridge.csproj`), so the EXE and the plugin run the same text, and a unit test checks every embedded scenario parses and needs nothing the plugin host does not offer.

#### Lending the base

A session borrows the base, and nothing of FanaBridge's own may be sent between the session's first report and its last. The session's rig thread does all of it, in this order:

1. **Hand-over** (`FanatecPlugin.LendToHardwareTest`).
   1. `HardwareTestActive` is set, so a device frame that has not started does nothing.
   2. Each device's output gate is taken and let go. A frame already drawing, or already stopping its device because its wheel went, finishes what it is sending. The wait is bounded (`FanatecPlugin.HandOverWaitMs`, five seconds for this step and the next together).
   3. The plugin's output transport is paused. That waits, within the same bound, for any send or batch still in flight on any thread, and refuses every one after it. If the bound runs out in this step or the one before, the hand-over fails and is undone: a frame or a batch that will not end does not hold a start for ever.
   4. The session confirms the base on the connection is still the one its identity was taken from, and refuses the start if it is not. Then its trace starts recording what the connection carries (`HidTrace.Attach`). Not before: the last frame FanaBridge drew from a game must not be in a file a tester sends on.
   5. Every FanaBridge device is stopped the way plugin shutdown stops it: outputs blanked (button LEDs to what the wheel powers on with), the 7-segment blanked if FanaBridge wrote it, ITM let go with any gate-on FanaBridge owes, through the connection's ITM session, which sends through the pause like everything else of FanaBridge's. The rig thread sends this itself, through the pause, which lets that one thread through (`PausableTransport.LetThisThreadThrough`). So the blank is the last thing of FanaBridge's on the wire: an LED write that was already on a pool thread, or a timer's tick past its own check, was refused in step 3 and cannot land after it. A device SimHub removed since step 1 is not among them, and could not send the ITM gate-on it owed; the plugin sends it here in its place (below). What the blank came to is kept: how many reports it sent and how many the base did not take go into the trace's `lab.lent` marker, and a blank that did not all arrive is a `Start:` line in `answers.txt`, so a test that may have started with something still showing is not read as a clean start.
   6. Any ITM display still on the session is stood down (`ItmSession.StandDown`): stopped, sending nothing, so none holds a queued command, a window or a push it is waiting for during the test. Then the ITM replies waiting in the transport's queue are dropped (`ItmSession.DiscardReplies`). The session keeps none of its own, so that is all of them.
2. **The session.** The rig is attached to the plugin's wheelbase and ticked every 15 ms, the EXE's rate. Only the rig reads the firmware's ITM replies: it reads them off the connection (`FanatecWheelbase.DrainItmReports`), while FanaBridge's own ITM displays read through the pause, which hands them none. The lab's ITM lifecycle has a session of its own, built on the rig's gate guard, so it sends through the guard and never through the plugin's session.
3. **Exit rules.** After the last tick, on the same thread: blank what the lab lit, hand the 7-segment back to the firmware, send gate-on if the lab left ITM gated off.
4. **The files.** The session's trace is stopped, so its file has its footer, and `answers.txt` is written. The folder is offered as a zip only once the trace file is really closed (`ILabHostSession.FilesClosed`). A file that has not closed after five seconds does not keep the wheel from FanaBridge: the base is handed back first, and the folder is finished when the file closes, or after thirty more seconds as it is, with the record said to be incomplete. The trace file can still be open then, so the zip reads each file with sharing that lets a writer keep it open (`SessionArchive`). Answers that could not be written make the record incomplete too.
5. **Hand-back** (`TakeBackFromHardwareTest`). The ITM displays are stood down again and the ITM replies left unread are dropped, so no display carries a queued command, a settle window, an expectation or the time of a page set from before the test, and none is answered by a reply that was the test's. A gate-on a display is still owed is the one thing kept. Unless the bounded stand-down timed out or threw (in which case any pending debt is kept for later), an ITM gate-on a removed device left with the plugin is sent; then the pause is lifted, and each device starts again on its next frame as it does after a reconnect: LEDs repainted in full, the display redrawn, ITM brought up from cold.

If the hand-over throws at any point, it is undone before the exception leaves: recording stops, the pause is lifted and the flag cleared. ITM replies still waiting are dropped only when the hand-over had reached its blank. Before that FanaBridge's displays are still running, and the replies are their answers. The session reports it through `ILabHostSession.Ready`, which the runner waits for before it shows the first step, and the person is told the test could not start, and whether FanaBridge had already stopped driving the wheel by then. Nothing of the session's has been sent.

While `Ready` is pending the window shows that the wheelbase is being made ready, with Start and the list disabled and a Cancel button. Cancel ends the session at once as far as the window goes; the rig thread, when the hand-over returns, attaches nothing, sends nothing of the test's and hands the base back (`lab.start-cancelled` in the trace).

**A device removed while the base is lent.** `End()` sends nothing during a test, so an ITM gate-on the device owed (it had switched ITM off until a game starts, say) would be lost with it. It hands the debt to the plugin (`FanatecPlugin.TakeItmRestoreDebt`), carrying both its attachment check and the `BaseIdentity` captured when the device began driving that base (so the debt can never fire on a different wheelbase with a matching wheel; the device's own direct `RestoreItmIfOwed` path checks the same wheelbase identity too). On the same wheelbase, if the wheel has not been read yet the debt waits rather than being dropped; on a different wheelbase it is dropped without sending. The debt itself stays where the device's display recorded it, in the connection's ITM session, and the plugin pays it through the session for that display, so it is sent once whoever gets to it first. The plugin pays outstanding debts in the hand-over's blank when that is still to come, otherwise at hand-back, before FanaBridge's output resumes, and at teardown. A hand-over that gave up before it had paused FanaBridge's output sends nothing: the gate-on would wait behind the frame or batch the hand-over gave up on, so the loan is undone and the failed start reported first, and the debt is kept for the next hand-over, hand-back or teardown. A device removed just as the loan ends finds the base no longer lent and sends the gate-on itself. A device removed just as the loan begins can have looked before the base was lent and sent after: the pause refuses its gate-on, and the hand-over neither waits for nor blanks a device that is already unregistered. `End()` then looks again and hands the debt over as above.

Two layers hold FanaBridge's output off while the base is lent. Device instances, the ITM page actions, the display test, the wizard, the Tuning tab and Copy Debug Info's probe check `HardwareTestActive` and do nothing; a device SimHub removes during a test sends nothing either. Under them, every encoder the plugin owns, and the connection's ITM session, sends through `PausableTransport`, which refuses each send while paused and records it in the HID trace as `refused` with the reason `paused: a hardware test has the base` and the first three bytes of the report. A refused line in a tester's trace therefore means something tried to write during the test and was stopped; the three bytes say which command it was. The runner window is modal, so nothing else in SimHub can be clicked while it is open: a profile save (which raises the wheelbase's `WheelChanged` and would stop an ITM step in progress), Reconnect and the display test are out of reach.

What is still sent besides the scenario is the connection's own upkeep, from the plugin's update thread: the identity enable every 10 s; the connect sequence if the base reconnects; on a base with a USB product ID that SRM kits use, the SRM query after it and two more a second apart; and, for as long as a connection has not yet said which base it is, or an SRM kit has not named a wheel, the SRM query once a second. The EXE's standalone sessions carry the same traffic from its own connection monitor.

**The base the session is for.** The plugin's connection reconnects by itself to whatever Fanatec base it finds, and a session that switched ITM off on one base must not carry on, or send its gate-on, to another. A session takes the base's identity once, when it opens (`BaseIdentity`: USB product id, where on the PC it is plugged in, and the base type it reports, all from one look at the connection). The scenario's `wheelbases` requirement is checked against that look, the hand-over confirms the connection is still on that base before anything is sent, and the rig asks before every send; the check sits in the gate guard that everything the rig sends goes through. While another base is connected the rig is told the base is unreachable: steps fail for Retry, the status line says a different wheelbase is connected, and neither a step nor the exit rules send anything. If the session ends that way with a gate-off outstanding, the person gets the "ITM was left switched off" notice.

A base that has just reconnected has not yet reported its base type. That alone does not make it a different base: the same product in the same place is the session's base, so a stop or a teardown in that moment still sends the gate-on. A base type that has been reported and is another one is always a different base. A failed step carries the reason it failed for (`StepFailureKind.BaseNotConnected`, `AnotherBase` or `BaseNotIdentified`), as the rig found it when the step came to send, and the tester is told that, not how things stand when the failure is read. Two bases of the same model swapped on the same USB port cannot be told apart.

#### When the session is not ended by the person

- **The plugin is disabled, or SimHub exits.** `FinalizePlugin` ends the session before its own teardown: the rig is closed to work, the rig thread runs the exit rules while the connection is still open, and teardown waits for it, for at most three seconds, without asking anything. Whatever that wait comes to, teardown then seals the rig (`LabRig.SealAndSettleGate`): nothing more is sent through it from any thread, and if the lab's gate guard says a gate-off is outstanding, teardown sends the gate-on itself, once, on its own thread, before it closes the connection. The guard has one lock, which a send holds from the moment it is let in until its report is written and which sealing takes, so once the rig is sealed no report let in earlier can still land, and the gate-on is the last word. A gate-off is marked as on its way as soon as it has that lock, before the guard asks whether the base is still the session's, so the guard never says nothing is owed while one is about to be written. Sealing waits a quarter of a second for that lock. If a report is still being written then, nothing can be sent behind it: teardown sends no gate-on, says in SimHub's log that ITM may be left off, and goes on. If the rig thread was still in a step, what the lab lit may stay lit; when its step ends, its exit rules go through the sealed guard and reach nothing. FanaBridge's output stays paused through the teardown that follows, so its devices are not started up only to be stopped again. A session that had ended before teardown began is not touched. One that ended after teardown began, because the window's close got to it first, is sealed and settled like any other: that close said nothing and handed nothing back. When ITM is left off, the notice is kept for the life of the process and FanaBridge's settings page shows it the next time it is loaded (`HardwareTestNotices`).
- **The window is closed.** Every close over a running session asks "Stop this test?" first, whoever closed the window and however. It asks after the window's `Closing` event has returned, not from inside it: that close is turned down, and a yes closes the window again. There is one question at a time: a second close, or Esc, while one is waiting or up asks nothing more. So the window is never left closing behind a dialog, and `EndWithoutAsking` can end the session and close it at any point. `EndWithoutAsking` is the only path that skips the question; the plugin calls it at teardown and when its dialog returns with a session alive. It shows no dialog either: what the session left to say goes to the host (`RunnerWindow.ProblemNotTold`), which keeps an ITM notice for the settings page. A close that cannot be turned down (Windows shutting down) ends the session once the window has gone.
- **The dialog returns with a session still alive** (it threw, or went away without the window's `Closing` running). `PluginLabHost.Show` ends the session before it returns.
- **The session ends while the rig thread is still busy** (in a step, in the hand-over, tidying up, or closing its files). The window stops waiting after three seconds and says the test is still finishing. FanaBridge stays paused until the exit rules have run, and another session cannot start until then. "Save as zip" stays disabled until the session's files are closed (`ILabHostSession.FilesClosed`). Whether ITM was left off is known only once the base has been handed back, which is after the finished screen was filled: the plugin then has the finished screen filled again (`RunnerWindow.RefreshFinished`), shows the notice in a dialog if the window has moved on, or keeps it for the settings page if the window has closed, or if the window's dispatcher took the notice and shut down before showing it (`PluginLabHost.GateLeftOffLate`). Another test can have been started by then, so a notice that comes this late begins by saying which test it is about, by its start time. A notice kept for the settings page lasts as long as the SimHub process; SimHub's log has it too.
- **The base disconnects.** The rig is told, stops its ITM lifecycle and sends nothing. A step that needs the base fails, for Retry, and `readIdentity` waits. The plugin's update thread reconnects as usual; nothing of FanaBridge's restarts, because the base is still lent. The session is not ended automatically: a power cycle can be part of a scenario, and a base that is gone for good cannot be told from one. When the person stops the session with the base gone, the exit rules have nothing to send to and FanaBridge takes the base back at once.
- **A different base connects.** As above, and nothing is sent to it; see [the base the session is for](#lending-the-base).
- **The wheel is swapped.** The rig handles the wheelbase's `WheelChanged` at its next tick, as in the EXE. FanaBridge's devices stay stopped.
- **SimHub restarts its plugin manager** (a game starts or exits). The connection and the session carry on; the rig thread does not depend on SimHub's update callbacks. While SimHub is not calling the plugin, identity reports are not read off the connection, so a wheel change made then is not noticed until it is called again. ITM replies are not held up: the rig thread reads them off the connection itself.

#### What the tester is told

The runner's words come from its host (`LabWording`), and the plugin's are written for someone who is not a developer. That covers the steps as well as the screens around them: a step that runs by itself and has no text of its own is described by the host ("Sending command to your wheelbase…", not "Setting raw…"), and a failed step is worded by the host from the step and the kind of failure the rig reports (`StepFailureKind`), with what to do next. It says what is known and no more: that part of a command did not reach the base, not that the base refused it. The runner's own message ("The transport did not deliver every report (see the trace)") and any exception's text are what the trace, `answers.txt` and SimHub's log record; neither is shown to a tester, since an exception's text is a developer's and can hold a path on their PC. A start that was refused for a reason worded for the tester is a `LabRefusal`, and is shown as it is. The rig's remarks go to SimHub's log, not to the window.

What is said about the wheel is what is true at that moment. FanaBridge "resumes its wheel output once the test finishes with the wheelbase", not when the test ends, because the exit rules and the hand-back can come after the last step; and nothing of the kind is said once the plugin is shutting down.

#### The session folder

| File | Holds |
|------|-------|
| `scenario.json` | The scenario as it was run |
| `fanabridge-lab-<UTC start>-<pid>.jsonl` | The session's trace: HID traffic and step events in one file, as in a standalone session of the EXE. Its header has `"labHost":"plugin"`. A `lab.connection` marker gives what was connected when the session opened (product, base, wheel, module and the last identity report), since the transport was built, and the identity read, before this trace existed. `lab.lent` and `lab.done` mark the hand-over and the end of the exit rules; `lab.lent` carries what FanaBridge's blank came to (`blankReports`, `blankNotDelivered`, `blankErrors`). `lab.start-failed` and `lab.start-cancelled` mark a start that did not happen |
| `answers.txt` | The steps with their outcomes, answers and notes, as text. A `Record:` line says when the trace is incomplete (it lost entries, stopped being written or could not be closed), and a `Start:` line when FanaBridge's blank before the test did not all reach the base; the finished screen says both too. If `answers.txt` itself cannot be written, the finished screen says the record is incomplete |
| `trace-location.txt` | Only when a trace was already running (`FANABRIDGE_TRACE`): there is one trace per process, so the session is recorded into that one, with a `lab.session` marker carrying what would have been the header, and this file gives that trace's file name. Not its path, which can hold a Windows account name. No `.jsonl` is written to the folder, so the zip holds this note and not the reports: the finished screen says so, and that the trace it names has to be sent as well |

The zip saved from the last screen holds the folder under its own name and no path above it. It is written beside the name the tester chose and swapped in when complete, so a file it replaces is replaced only by a whole zip. Saved into the session folder itself, it does not pack itself. A session's folder is claimed in one step (an empty folder renamed to the name wanted, which fails when the name is taken), so two windows or two programs starting in the same second cannot share one.

A session whose trace file cannot be opened is refused before anything is lent or sent, and leaves a folder with only `scenario.json` in it. So does one refused because the base it opened on is not one the scenario is for. One whose hand-over failed, or was given up, leaves the scenario and a trace with no steps.

Compared with Copy Debug Info, a session folder adds every report sent and received during the session with its timing, the tester's answers and notes, the scenario, and SimHub's version and process id in the trace header. It leaves out what only Copy Debug Info has: the Windows version, the HID interface list with device paths and USB serial number, the report descriptors, the DirectInput controller list and the Control Mapper section. Neither holds a user name, a computer name or anything from a game: the session's trace records nothing until FanaBridge's own output is paused, and a send refused during the session is recorded without its content.

Besides the unit suite (against a fake transport) and the merged DLL's window being constructed, not shown, the plugin host has been run in SimHub on a real base.

### Scenarios

Scenarios are JSON files in `tools/FanaBridge.HardwareLab/Scenarios/`, so a new one needs no code. `validate` checks them, and so does the unit suite. A scenario is offered in the plugin only once it is added to the embedded list in `FanaBridge.csproj`.

```json
{
  "id": "my-scenario",
  "title": "What the PBME keeps across a reseat",
  "mode": "standalone",
  "estimatedMinutes": 5,
  "steps": [
    { "type": "set", "id": "rev", "output": "revLeds", "color": "#FF0000", "count": 9 },
    { "type": "instruct", "id": "reseat", "text": "Pull the hub off the base, then put it straight back." },
    { "type": "readIdentity", "id": "back", "expect": { "wheel": "PHUB", "module": "PBME" } },
    { "type": "observe", "id": "look", "questions": [
      { "id": "rev", "prompt": "Rev LEDs", "answers": ["All red", "Dark"] }
    ] }
  ]
}
```

Every step has a `type`, and should have an `id`: the diff pairs steps by id. `title`, `text` and `detail` are shown to the person. Unknown fields are errors, so a typo is caught rather than ignored.

A scenario can say which wheelbases it is for, with an optional `"wheelbases"` list beside `mode`:

```json
"wheelbases": ["PDD1", "PDD1_PS4", "PDD2"]
```

The entries are the base codes the identity layer gives (`FanatecIdentity.KnownBaseCodes`: `CSLDD`, `CSDD`, `CSDDPlus`, `GTDDPRO`, `PDD1`, `PDD1_PS4`, `PDD2`, `PDD25`, `PDD25PLUS` and the older bases), letter for letter. An unknown code, an empty list or a repeated code is a validation error. Leave the field out for a scenario that is for any base. Name the bases when a scenario only makes sense on some, and always when it changes something a base keeps. The EXE shows the requirement in its list and in `validate`, and runs the scenario on whatever is connected. The plugin refuses it on any other base, and with no base connected: it is listed as not available with the reason ("This test requires a Podium DD1, Podium DD1 (PS4), or Podium DD2. Connected: ClubSport DD+."), and the list follows a base being switched on or swapped.

To try a scenario's flow in the plugin on a base it is not for, set the environment variable `FANABRIDGE_HARDWARE_TEST_ANY_BASE=1` before SimHub starts. The plugin then runs it on any base, and the session's trace header carries `"onAnotherBase": true` when the base was not one the scenario names, so the result cannot be mistaken for one from the right hardware. It is for the maintainer; nothing a tester reads mentions it.

Three fields tell the diff how to compare a step: `timed` (automated steps only), `compare` (`exact`, `presence` or `ignore`) and `group` (consecutive steps compared as one). See [Comparing two sessions](#comparing-two-sessions).

| Type | Fields | Does |
|------|--------|------|
| `instruct` | `text`; `stop` (optional, default false) | A physical action for the person. Waits for Done — or, with `"stop": true`, ends the path there (hides Done so the person can only go Back or Stop). |
| `observe` | `questions`: each `id`, `prompt`, `answers`; `allowOther` (default true) | Questions with one-key answers. "Something else" is added unless `allowOther` is false. |
| `set` | `output` and its fields, below | Puts an output into a known state. Standalone only. Always sends, even when it repeats the last state. |
| `blank` | `output`: one of the outputs below, or `all` (everything set since it was last blanked) | Turns an output off. `itm` sends DisplayReset, which clears the fields to placeholders. Standalone only. |
| `wait` | `ms` | Waits, showing the time left. |
| `readIdentity` | `expect`: `wheel` and `module` codes, or `none`; `timeoutMs` (default 15000) | Waits for the base to be connected, asks for one FF 08 report and records it. Fails, for Retry or Skip, when the attachment is not the expected one. Standalone only. |
| `software` | `action` | An event the lab causes itself; see below. |

The outputs for `set`:

| Output | Fields | Sends |
|--------|--------|-------|
| `revLeds`, `flagLeds` | `colors` (a list of `#RRGGBB`), or `color` and `count` | col03 `FF 01 00` / `FF 01 01` |
| `buttonLeds` | `colors`, or `color` and `count` (at most 12); `intensities` (15 values 0–7) or `intensity` (default 7); `colorFormat`: `rgb565` (default) or `rgb555` for the PBMR | col03 `FF 01 02`, then `FF 01 03`, both with the save byte at 0 |
| `buttonAnimation` | `ms` (1000–120000) | About 60 frames a second for `ms`: a rainbow chase on the 12 button colors and a 0–7 fade on intensity slots 12–14, both reports with the save byte at 0. Leaves the last frame showing until `buttonLeds` is blanked, which `blank all` and the end of the session do |
| `legacyRev` | `leds`: up to 9 booleans | col01 `0x08` bitmask |
| `baseRev` | `leds`: up to 9 booleans | col01 `0x13`, the base's own strip |
| `display` | `text` | col01 7-segment |
| `displayOwnership` | `host`: true or false | col01 `0x18`. If the lab took the 7-segment (`host: true`), `blank all` and the end of the session hand it back to the firmware |
| `itm` | `page` (default 1); `values`: parameter name (as in `ItmParam`, such as `Speed`, `Lap`) or number → value | Brings ITM up through the product's lifecycle, waits for the page's push, then sends the values at the handles the firmware assigned, encoded by the type it declared |
| `raw` | `ch`: `col01` or `col03`; `hex`; `allowPersistent` | Exactly those bytes; a col03 report is padded to 64. Several reports split by `\|` go out back to back, and a `wait <ms>` part (up to 1000) between them waits that long. A report that writes a setting the base keeps (a tuning write `FF 03 00`, save `FF 03 03` or factory reset `FF 03 04`, the ITM gate `FF 05 02`, the RevStripe setting `01 F8 09 06`, a button color or intensity report with its save byte set, a button color reset `01 F8 09 0D` with its save byte set) is refused unless the step has `"allowPersistent": true` |

The `software` actions:

| Action | Mode | Does |
|--------|------|------|
| `usbRestart` | both | `pnputil /restart-device` on the base's USB device, with the base still powered |
| `usbDisable`, `usbEnable` | both | `pnputil /disable-device` and `/enable-device`. A base the lab disabled is enabled again when the session ends, is aborted, or the lab crashes; see below. |
| `labDisconnect`, `labReconnect` | standalone | The lab closes its HID handles and keeps them closed, as a host does when it exits, then reopens them |
| `stopSimHub`, `startSimHub`, `restartSimHub` | SimHub | Closes SimHub's window and waits up to 45 s for it to exit; starts SimHub with `FANABRIDGE_TRACE` set to the session folder |

`pnputil` needs administrator rights. The lab finds the base's USB device by the Fanatec vendor id and the product id that has the 64-byte control collection, and restarts the composite device, not one of its interfaces. It refuses to pick when more than one Fanatec base, or more than one matching USB device, is connected, and it restarts or disables only a device Windows reports as working. Run as administrator, the lab calls `pnputil` directly. Otherwise Windows asks for permission at each USB step; if the prompt is declined, the step fails with that reason, for Retry. Starting the lab elevated also starts SimHub elevated from it, so for SimHub sessions approving the prompts is the closer match to normal use.

A disabled base drops off the HID bus, so the lab writes its instance id to `%LOCALAPPDATA%\FanaBridge Lab\disabled-device.txt` before disabling it, and deletes the file only once `/enable-device` succeeds. The lab re-enables it at the end of a session, on an abort, on an unhandled error and at process exit. On startup it offers to re-enable a device an earlier run left disabled. If re-enabling fails, the lab says so and shows the exact `pnputil /enable-device "<id>"` command to run in an administrator terminal.

A step or a question can depend on an earlier answer, with `"when": { "answer": "<step id>.<question id>", "is": "Yes" }` or `"not"`. A step whose condition fails is skipped and logged as skipped. The questions about the base's own rev LEDs use this, so a base without them is asked once.

Templates keep repeated blocks short. A `templates` object maps names to step lists, and `{ "type": "use", "template": "name", "prefix": "after-swap", "with": { "when": "after the swap" } }` puts a copy in place, with `after-swap.` in front of each id and every `{{when}}` replaced.

### Known output states in SimHub mode

With no game running there is no telemetry, so FanaBridge sends little, and there is no general way to make it light a chosen state. The parity scenario uses what does exist:

- **ITM** comes up by itself on connect and after each attachment change, and shows its placeholders.
- **The 7-segment** is written only by FanaBridge's own display test, which the scenario uses to leave a known value showing. With no game, the display driver writes nothing.
- **LEDs** show whatever the active SimHub LED profile draws with no game. Use a profile that does not animate when idle, or the two runs will differ by when the animation happened to be sampled.
- **The wizard** lights the LEDs it probes.

The parity scenario does not need a known state on the screen. It needs the same inputs on both runs; the trace is what is compared.

A game exit cannot be simulated without a game, so that step asks first and is skipped if there is none to hand. A plugin manager restart between games does not rebuild the transport, so the trace shows it only through what FanaBridge sends around it.

### Comparing two sessions

```powershell
FanaBridge.HardwareLab.exe diff <main session folder> <PR session folder> --json diff.json
```

The diff splits each session at its step markers, by position in the merged trace, and compares the steps by id. A redone step is compared by its last attempt. A step the redo did not reach again, because a changed answer now skips it or the session ended first, is left out. Steps that share a `group` are compared as one, so it does not matter when, within the group, the person pressed Done.

Every report is sorted into a channel (`led.rev`, `led.button-color`, `display.7seg`, `itm.page`, `itm.value`, `identity.enable`, `in.identity` and so on), and times are taken from the step's start. Within a step, the diff compares:

- **The sent stream.** Every report that reached the device, on every channel, in event-time order (by `qpc`). Only consecutive identical reports fold together, so a report repeated across a write on another channel stays two entries. The two sides must match report for report, in order and in count, including in steps a person paces: a person's pace moves timestamps, not the order FanaBridge sends in. ITM values join the stream only when they change; after an ITM reset, page, mode or enable, the same value again counts as a repaint.
- **Timed re-sends.** ITM values re-sent while unchanged are compared by rate only: a rate several times the other side's is a difference.
- **Failed and refused attempts.** These are compared per channel, by which report failed and at what rate, because a failing write is retried on a timer.
- **Received reports.** These are listed, but count only with `--strict-input`, because they mostly show when the hardware was moved.

The identity keep-alive (`identity.enable`, every 10 s) and the SRM query (`srm.query`) run on a timer whatever the step. They are compared once per session, by rate, with delivered sends and failed or refused ones counted apart. A keep-alive that stopped altogether is a difference. The SRM query counts only when it runs away, because how many a run has depends on how often it connected (up to three for each connect once the system report has arrived) and on how long the system report was missing (one a second).

A step is:

- **SAME** when the sent stream and every counted channel match;
- **DIFFERENT** when a report, blanks included, was sent on one side only, a report was sent a different number of times, a short write replaced a full one, or a rate-compared channel repeats several times faster;
- **ORDER** when the same reports were sent the same number of times, in a different order;
- **TIMING** when the reports match but one moved by more than the tolerance (50 ms by default), in a step marked `timed`;
- **NOT COMPARED** when the step is marked `"compare": "ignore"`. It is listed and never counts;
- **ONLY IN A** or **ONLY IN B** when the other session has no such step.

A step marked `"compare": "presence"` passes when both sides sent the same distinct reports, in any order and number. Use it for traffic that follows something nobody controls, such as a game. Timing is compared only on steps marked `"timed": true`. That's for an automated step whose own start triggers the traffic, never one that a person, a USB event or a polling delay can shift.

Two runs of the same build might differ in ORDER between ITM reports, sent on the device's update thread, and LED reports, sent from a background task, around a connect, reseat or reconnect; an A/A run (main against main) decides whether that happens, and until then the order stays strict.

The comparison is **INVALID**, and never passes, when either session dropped events, has a file without its footer or a line that could not be read, has no HID traffic or no steps, or when the two ran different scenarios.

Exit code 0 means the sessions are the same, 1 different, 2 an error, and 3 invalid. `--json` writes the same result for an agent to read. When a PR's parity session is SAME, the hardware saw what it saw on main, and nobody needs to watch the wheel.

### Reading a hardware-facts session

`summary` prints each step with its answers and what the trace shows: the identity readings and changes, how long the base reported no wheel during a swap, ITM pushes that arrived after the attachment changed, every write attempt that failed, was refused or was short, with the write call it used, and any step in which reports came from more than one transport instance.

### Bundled scenarios

| Scenario | Mode | About | Hardware |
|----------|------|-------|----------|
| `facts-1-leds-and-swaps` | Standalone | Rev, flag and button LEDs across a reseat, a swap and a module hot-plug; the 7-segment repaint in each swap direction; a 7-segment and LED write with no wheel attached; one re-check of the base-held 7-segment buffer and of the ITM cold drop; two fast swaps for the no-wheel window | DD+ base, Podium Hub with PBME and PBMR, PSWBMW |
| `facts-2-usb-and-power` | Standalone | Every output across the host closing its handles, a USB restart with the base powered, ten seconds with the USB device disabled, the Fanatec app starting, and a power cycle; whether the base's own rev LEDs follow the legacy channel after power-up | DD+ base, Podium Hub with PBME, PSWBMW |
| `probe-pswbmw-led-flags` | Standalone | Whether the button LED "commit" bytes are save flags: each report alone with the flag at 0, an all-zero intensity payload, the host disconnecting, FanaBridge's old exit bytes, and a power cycle. Saves brightness 0, then 7 again | DD+ base, PSWBMW |
| `probe-pswbmw-led-flags-tail` | Standalone | What the wheel has saved (a reload of saved colors), and whether saved encoder brightness is used at power-on. Saves brightness, ending on 7 | DD+ base, PSWBMW |
| `probe-pswbmw-led-flags-3` | Standalone | Saved colors are the power-on colors (saves cyan), and the factory color reset works. Leaves factory colors | DD+ base, PSWBMW |
| `probe-pswbmw-led-animation` | Standalone | A live button and encoder animation with no save, a live blank, and a reload and a power cycle to show nothing was saved | DD+ base, PSWBMW |
| `probe-pswbmw-button-lighting` | Standalone | Button lighting: a live `0D 01` shows factory colors without saving (saves cyan first so a save would show), `0D 02` reloads the saved colors, and saving factory colors survives a power cycle. Leaves factory colors | DD+ base, PSWBMW |
| `probe-pswbmw-encoder-save` | Standalone | From everything off, FanaBridge's save sequence sent back to back leaves the encoder rings dark, and a brightness report sent later lights them; tries other orders. Leaves factory colors | DD+ base, PSWBMW |
| `probe-pswbmw-button-report-timing` | Standalone | Whether saved reports show live, two brightness reports back to back, and brightness 3, 8 and 20 ms after colors. Leaves factory colors | DD+ base, PSWBMW |
| `probe-pswbmw-ring-model` | Standalone | Twelve back-to-back sequences, from off, from one lit ring, from dim rings and from button brightness 0, telling apart explanations for lost brightness reports. Leaves factory colors | DD+ base, PSWBMW |
| `probe-pswbmw-ring-model-2` | Standalone | The right encoder ring on its own, and pairs, saves and live reports 2 to 30 ms apart, to measure how long a brightness report stays at risk. Leaves factory colors | DD+ base, PSWBMW |
| `probe-rim-white-led` (also in the plugin) | Standalone | Up to 14 screens and 5 minutes. What `01 F8 09 02` does on the attached wheel: whether it switches a single white light and where that is, whether one command holds for ten seconds, whether the light and the rev LEDs leave each other alone, what the light does at power-on, and whether the wheel saves its state. Ends early on a wheel that shows nothing. Leaves the light on if the tester saw it on beforehand, otherwise as it powers on | Any wheel; Xbox-compatible wheels and hubs are the likely ones |
| `probe-podium-dd-base-display` (also in the plugin) | Standalone | About 11 screens and 6 minutes. What a Podium DD's own display shows with ITM off and when ITM comes back on, whether a page set on the base display disturbs the wheel's telemetry page and the other way round, what `FF 02 02` with the values 1 and 0 does to each display, and whether the base display takes a page with no wheel fitted. Switches ITM off and on, and leaves it on. Names its bases (`PDD1`, `PDD1_PS4`, `PDD2`), so the plugin runs it on those only | Podium DD1 or DD2, with a ClubSport Formula V3 or a hub with a Button Module Endurance |
| `parity-simhub` | SimHub | Cold connect, rim reseat and module hot-plug during output, a swap, a 7-segment value left showing while the wheel is pulled and another attached, Reconnect, USB restart, plugin disable and enable, an optional game exit, the wizard and the display test, SimHub exit | DD+ base, Podium Hub with PBME and PBMR, PSWBMW |

The facts and parity scenarios each take about 20–25 minutes of the person's time; the probes take 5–15.

In `parity-simhub`, each transition's instruction and the wait after it are one `group`, and each instruction says when to press Done, so a person's timing does not move reports from one step to the other. The display test uses static text. The game step is marked `"compare": "ignore"`, because what FanaBridge sends during a game follows the game, and the wait after it is compared as usual.
