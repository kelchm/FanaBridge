# Hardware Testing

How to record exactly what FanaBridge sends to the hardware and receives from it, so that two builds can be compared without anyone watching the wheel.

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

A received report (`in`) has `ch`, `hex` and, on col03, `family`: `identity` (FF 08), `itm` (FF 05), `srm` (DD), `tuning` (FF 03) or `other`. The reader thread records every report it reads, including the ones the transport then drops as `other`. On col01 only the diagnostics capture reads, and those reads are recorded too.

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
