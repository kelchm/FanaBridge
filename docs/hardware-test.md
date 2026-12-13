# Running a Hardware Test

Some Fanatec hardware isn't on a FanaBridge developer's desk. A built-in hardware test lets you capture how yours behaves: FanaBridge sends a fixed sequence of commands to your wheelbase, asks what you see after each step, and saves your answers alongside a USB HID trace.

Everything runs inside FanaBridge and SimHub — nothing extra to download or install.

## Before you start

- **Don't run while driving.** While a test runs, FanaBridge pauses its wheel LED and display output — nothing on the wheel follows the game. Output resumes once the test finishes with the wheelbase (which can be briefly after the last step).
- **Check wheelbase compatibility.** Tests designed for specific wheelbases are marked **not available** on other hardware and list which models they require.
- **Close Fanatec software.** Exit the Fanatec App and FanaLab before starting — anything else sending commands to the wheelbase will interfere with the trace.
- **Use the requested FanaBridge version.** Hardware tests are bundled with each release, so older builds may not include the test you were asked to run.
- Each test shows an estimated duration (usually 5–15 minutes), and you can stop at any point without losing what you've already recorded.

## Run the test

1. In SimHub, open **FanaBridge** from the left sidebar.
2. Scroll to **Hardware Test** near the bottom and click **Run a Hardware Test**.
3. Select the test you were asked to run and click **Start** (or press **Enter**). The window briefly pauses FanaBridge's wheel output before beginning; click **Cancel** (or press **Esc**) if you want to back out before it starts.
4. Follow each step on screen. Steps come in three types:
   - **Instructions**: a physical action for you to perform (such as removing a steering wheel). Click **Done** (or press **Space**) when ready.
   - **Observe**: one or more questions about what you see, shown one at a time. Click an answer or press its number key (`1`–`9`) to advance; click any answered row (or press **Up**/**Down**/**Tab**) to reopen and edit it. If none of the options fit, choose **Something else** and describe what you see in the note box. You can also press **N** (or click **Add a note**) on any question. Once every question is answered, the bottom-right button switches to **Next**.
   - **Automated steps** (*Sending command*, *Waiting*, *Checking hardware*, *Cleaning up*): run automatically and advance on their own.

   The step counter in the top bar counts only the steps you interact with. While automated steps run, it shows the number of your next step.
5. When the test ends, follow the instructions on the final screen to save and share the results.

If an automated step fails, the window explains what happened and what to do next. Steps that send commands to the wheelbase can be retried with **R** — if a retry still fails, press **Esc** to stop and share what you have. Command steps cannot be skipped because the next screen asks about their effect. Wait-only steps can be skipped with **S**.

While the test window is open, SimHub's UI is locked so you can't accidentally trigger FanaBridge settings, profile saves, or display tests mid-run (and FanaBridge pauses its own wheel output).

### Keyboard shortcuts

| Key | Action |
|-----|--------|
| `Space` or `Enter` | **Done**, or **Next** once every question is answered |
| `1`–`9` | Choose an answer for the active question |
| `Up` / `Down` / `Tab` | Switch between questions |
| `N` | Add or edit a note on the active question (`Enter` or `Esc` leaves the box) |
| `Backspace` | Go back to the previous step you acted on and re-run from there |
| `P` | Pause or resume |
| `R` | Retry a failed automated step |
| `S` | Skip a failed wait step (not available for command steps) |
| `Esc` | Stop the test (completed steps so far are saved), or cancel setup before it starts |

## Send the results

1. On the final screen, click **Save as zip** and choose where to save the archive. Explorer opens with the zip selected (if Explorer can't be opened, the window shows the saved path). Canceling the Save dialog writes nothing. If **Save as zip** is disabled, wait a moment for the test to finish closing its files.
2. Drag the zip into a comment on the GitHub issue that requested the test. If nobody requested it, click **Open a GitHub Issue** on FanaBridge's settings page and attach it there.

Phone photos of your displays are always welcome alongside the zip when a test asks what a screen shows.

Raw session folders are stored under SimHub's plugin data folder at `PluginsData\FanaBridge\Hardware tests` (typically `C:\Program Files (x86)\SimHub\PluginsData\FanaBridge\Hardware tests`), with one timestamped folder per run. If SimHub's folder isn't writable, FanaBridge falls back to `%LOCALAPPDATA%\FanaBridge\Hardware tests`. Click **Open results folder** on the final screen to browse it directly, and feel free to delete old folders once you've shared the zip.

## What's in the results

| File | Contents |
|------|----------|
| `scenario.json` | The exact test steps as they were run |
| `answers.txt` | Each step's outcome along with your answers and notes — plain text, safe to open and inspect |
| `fanabridge-lab-….jsonl` | Timestamped USB HID traffic sent to and received from the wheelbase while FanaBridge's output was paused, plus your FanaBridge/SimHub versions and connected Fanatec hardware |

If the final screen notes that the record is incomplete, please attach it anyway and mention that in the issue.

Nothing else from your PC is collected: no Windows account or computer names, no local file paths, and no game telemetry. Recording starts only after FanaBridge pauses wheel output, so nothing drawn from a game appears in the trace. Your notes contain only what you typed.

## Troubleshooting

- **A display or LED stays stuck after a test.** Power-cycle the wheelbase. If it still looks wrong afterward, mention it in the GitHub issue.
- **"The test is still finishing."** The test hadn't finished releasing the wheelbase when it ended or was stopped (it may still be sending a command, cleaning up, or closing files). FanaBridge resumes its wheel output once it finishes, and **Save as zip** enables as soon as the files are ready. If it stays stuck, power-cycle the wheelbase.
- **"ITM was left off."** The test turned off ITM (Fanatec's telemetry display mode) and couldn't turn it back on — the wheelbase disconnected, changed, or didn't accept the command. ITM stays off across power cycles until something turns it back on: use the ITM switch in the Fanatec App, or let FanaBridge drive a telemetry display on an attached steering wheel. Please mention this in the GitHub issue. FanaBridge shows this notice as soon as it knows — on the final screen, in a dialog, or on FanaBridge's settings page if the test window already closed (late notices include the time you started the test).
- **SimHub closed or FanaBridge was disabled mid-test.** FanaBridge tries to finish cleanup and restore ITM before closing its USB connection. If the wheelbase couldn't be reached or a command was still in flight, details are written to SimHub's log — and if FanaBridge was disabled and re-enabled within the same SimHub session, FanaBridge also shows a notice the next time you open its settings page (see *"ITM was left off"* above). Anything still lit clears on a wheelbase power cycle, and everything recorded up to that point remains in the results folder.
- **The wheelbase lost power or USB disconnected mid-test.** The next command step fails (wait and observation screens remain on screen until a command runs). Reconnect the wheelbase, wait for its name to reappear in the top-right status pill, and press **R** to retry — or press **Esc** to stop. Reconnecting the same wheelbase still lets cleanup run normally when you stop.
- **A different wheelbase was connected mid-test.** Tests only ever send commands to the wheelbase they started on. Command steps fail and nothing is sent until you reconnect the original wheelbase and press **R** (or stop the test).
- **"The test couldn't start."** The message explains why and whether FanaBridge's wheel output was paused. Usually nothing was sent and FanaBridge continues normally; if output had already been paused, it resumes automatically. If FanaBridge couldn't finish an in-flight frame in time or the wheelbase changed during setup, simply try again.
- **The test window won't open.** An error dialog appears and the details are written to SimHub's log. Please open a GitHub issue and describe what you did.
