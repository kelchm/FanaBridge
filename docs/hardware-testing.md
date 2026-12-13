# Hardware Testing

How to record exactly what FanaBridge sends to the hardware and receives from it, so that two builds can be compared without anyone watching the wheel, and how to measure what the hardware itself keeps across physical events.

Two tools do this. The [HID trace](#the-hid-trace) is built into FanaBridge and records every report. The [hardware lab](#the-hardware-lab) is a developer tool: it walks the person at the rig through a scenario one step at a time, drives the hardware itself when SimHub is closed, and compares two sessions.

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
- `result` is `delivered` (the call succeeded), `failed` (the call failed; `error` says why) or `refused` (no call was made because the transport was not open or the report had the wrong length; `error` says which).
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

The hardware lab is a developer tool in two projects:

- `src/FanaBridge.Lab` is the part that runs a scenario: the scenario format and its validation, the step runner and its window, the output commands and the ITM handling. It does not open the base or start a trace itself. The program it runs in, its host, does that, and says which modes it offers and which steps it can run. A scenario in a mode its host does not offer, or with a step its host cannot run, is listed, with the reason, and cannot be started.
- `tools/FanaBridge.HardwareLab` is the EXE, the host described on this page. It can run every step. It adds its own connection to the base, the USB and SimHub steps, the SimHub mode, and the commands that compare and summarise sessions.

Both are built with the solution and tested in CI. Nothing in the plugin references either, and neither is part of the plugin artifact.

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
- The SRM query, `00 DE FA AD` on col03, which Core sends to identify an SRM kit. It is not documented by Fanatec.
- `FF 05 02 01`, the ITM gate-on. The gate is persistent: it survives power cycles. The lifecycle's cold bring-up and its last recovery rung both send gate-off, a page set, and gate-on, so the lab remembers a gate-off it sent without a delivered gate-on and sends gate-on when it lets ITM go, at a timeout, a cancel, an abort or the end of the session. A raw step can send a gate-off as well. That one is left as the scenario put it until a later gate report replaces it, and the lab sends gate-on when the session ends, or just before `labDisconnect` closes the lab's own connection. If the base cannot be reached by then, the gate stays off and the lab says so. There is no command to read the gate's state, so the lab never changes a gate it did not turn off itself.

On the way out of a standalone session (the end, an abort or closing the window), the lab also blanks every output it lit, as best it can, and hands the 7-segment back to the firmware. These exit rules, the gate-on included, run on the thread that does the lab's hardware work, straight after its last pass and before the lab closes its connection to the base. A step that thread is in the middle of is finished first. If that takes more than three seconds, the lab stops waiting and says so. The exit rules still run when the step ends, and the lab keeps running until they have, for up to half a minute, even if its window is closed. Another session does not open the base until then.

### The runner

The runner shows one step at a time in large text. Every step start and end, every answer, redo, pause and abort is a marker in the session's trace.

| Key | Does |
|-----|------|
| Space or Enter | Done, or submit the answers. A held key counts once, and nothing completes while paused |
| 1–9 | Answer the highlighted question; the highlight moves to the next unanswered one |
| Up, Down, Tab | Move between questions |
| N | Write a note on the highlighted question (Enter or Esc leaves the note) |
| Backspace | Go back to the previous step you did, and run from there again (automated steps in between run again) |
| P | Pause or resume |
| R, S | Retry or skip a failed automated step |
| Esc | Abort, after a confirmation; what was recorded is kept |

Choosing "Something else" puts the cursor in the note. When the session ends, the runner shows its summary.

Sessions are saved under `Documents\FanaBridge Lab\sessions\<time>-<scenario>-<label>\`, with a copy of the scenario. The label names the build under test, such as `main` or `pr-147`.

Command line:

```text
FanaBridge.HardwareLab.exe [run] [scenario.json] [--label <name>] [--out <dir>] [--simhub <SimHubWPF.exe>]
FanaBridge.HardwareLab.exe diff <sessionA> <sessionB> [--tolerance-ms 50] [--strict-input] [--verbose] [--json <file>]
FanaBridge.HardwareLab.exe summary <session>
FanaBridge.HardwareLab.exe validate [scenario.json ...]
```

### Scenarios

Scenarios are JSON files in `tools/FanaBridge.HardwareLab/Scenarios/`, so a new one needs no code. `validate` checks them, and so does the unit suite.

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

The identity keep-alive (`identity.enable`, every 10 s) and the SRM query (`srm.query`) run on a timer whatever the step. They are compared once per session, by rate, with delivered sends and failed or refused ones counted apart. A keep-alive that stopped altogether is a difference. The SRM query counts only when it runs away, because a connect whose first identity read misses sends one query, so one run can send one and another none.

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
| `probe-podium-dd-base-display` | Standalone | About 11 screens and 6 minutes. What a Podium DD's own display shows with ITM off and when ITM comes back on, whether a page set on the base display disturbs the wheel's telemetry page and the other way round, what `FF 02 02` with the values 1 and 0 does to each display, and whether the base display takes a page with no wheel fitted. Switches ITM off and on, and leaves it on | Podium DD1 or DD2, with a ClubSport Formula V3 or a hub with a Button Module Endurance |
| `parity-simhub` | SimHub | Cold connect, rim reseat and module hot-plug during output, a swap, a 7-segment value left showing while the wheel is pulled and another attached, Reconnect, USB restart, plugin disable and enable, an optional game exit, the wizard and the display test, SimHub exit | DD+ base, Podium Hub with PBME and PBMR, PSWBMW |

The facts and parity scenarios each take about 20–25 minutes of the person's time; the probes take 5–15.

In `parity-simhub`, each transition's instruction and the wait after it are one `group`, and each instruction says when to press Done, so a person's timing does not move reports from one step to the other. The display test uses static text. The game step is marked `"compare": "ignore"`, because what FanaBridge sends during a game follows the game, and the wait after it is compared as usual.
