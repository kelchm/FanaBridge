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

The directory is created if needed. Files are named `fanabridge-<source>-<UTC start>-<pid>.jsonl`, for example `fanabridge-plugin-20261128-141502-417-9120.jsonl`.

### What it costs

Tracing never does I/O and never waits on the thread that sends or receives. Sends run under the transport write lock, so the calling side only copies the report, takes a timestamp and a sequence number, and adds the event to a lock-free queue. A background thread, `FanaBridge trace writer`, formats and writes the queue at least every 50 ms.

The queue holds 65,536 events. If it fills, new events are dropped and counted, never waited for, and the file gets a `dropped` record at the point of the gap. A trace with a `dropped` record is incomplete and should not be used for a comparison.

When the plugin is torn down, the transport asks the writer to write out what is queued, without waiting for it. When SimHub exits, the writer gets up to a second to finish and write its footer. A file without a footer was cut short: SimHub was killed, or the writer could not keep up at exit.

### What is in it

The file is [JSON Lines](https://jsonlines.org/): one JSON object per line. Every line has a `kind`.

The first line is the header:

```json
{"kind":"header","format":"fanabridge-trace","formatVersion":1,"source":"plugin","t":"2026-11-28T14:15:02.4171234Z","fanabridge":"0.7.0-preview","commit":"8fdcffc","build":"Release","host":"SimHubWPF","hostVersion":"9.13.7.0","pid":9120,"capacity":65536}
```

`fanabridge`, `commit` and `build` come from the Core assembly. `host` and `hostVersion` are the process and its file version, which in SimHub is SimHub's version.

Each event line has these fields:

| Field | Meaning |
|-------|---------|
| `t` | UTC time the event happened on the calling thread, ISO 8601 with 100 ns digits. Read from the system's precise clock, so files written by different processes on one machine can be merged by time. |
| `seq` | Order within the file. Strictly increasing. |
| `thread` | Managed thread id of the caller. |
| `kind` | `out`, `in` or `mark`. |

A sent report (`out`):

```json
{"t":"…","seq":812,"thread":31,"kind":"out","ch":"col03","hex":"FF0100F800F800…","result":"delivered"}
{"t":"…","seq":813,"thread":31,"kind":"out","ch":"col01","hex":"01F8090102780600","result":"failed","error":"The device is not connected."}
```

- `ch` is the collection: `col01` (8-byte legacy control: 7-segment, legacy and base rev LEDs, display ownership) or `col03` (64-byte control: LEDs, ITM, the FF 08 identity commands, tuning).
- `hex` is the whole report as sent, report id included.
- `result` is `delivered`, `failed` (the write was tried and failed; `error` says why) or `refused` (nothing was written because the transport was not open or the report had the wrong length; `error` says which).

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

The last line is the footer, `{"kind":"footer","t":"…","events":12345,"dropped":0}`.

### Reading a trace

Each line stands alone, so ordinary tools work:

```powershell
# Every failed or refused send
Get-Content trace.jsonl | ConvertFrom-Json | Where-Object { $_.result -and $_.result -ne 'delivered' }

# The identity readings, with time
Get-Content trace.jsonl | ConvertFrom-Json | Where-Object family -eq 'identity' | Select-Object t, hex
```

In an FF 08 report, byte `0x18` (characters 48–49 of `hex`, counting from zero, when the report starts with `FF`) is the wheel or hub code and byte `0x1F` is the module; see [the system report](reference/protocol.md#0x08--system-report-identity).
