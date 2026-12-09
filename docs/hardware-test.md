# Running a Hardware Test

Some Fanatec hardware is not on any FanaBridge developer's desk. A hardware test lets you find out how yours behaves on their behalf: FanaBridge sends a fixed set of commands to your wheel base, asks you what you see after each one, and saves your answers together with a record of what was sent and received.

You only need FanaBridge and SimHub. Nothing else is installed or downloaded.

## Before you start

- **Not during a race.** While a test runs, FanaBridge stops driving your wheel: nothing on it follows the game. FanaBridge takes the wheel back once the test has finished with the wheel base, which can be a little after its last step.
- **A test can be for particular wheel bases.** One that is not for yours is listed as not available, and says which wheel bases it is for. It cannot be started on another.
- **Close Fanatec's own software** (the Fanatec app, FanaLab) if it is open. It sends to the wheel base too, and that would spoil the result.
- **Use the FanaBridge version you were asked to use.** Each test comes with a FanaBridge release; an older version may not have it.
- Each test says roughly how long it takes. Most take 5 to 15 minutes, and you can stop at any point.

## Run the test

1. In SimHub, open **FanaBridge** in the left menu.
2. Under **Hardware Test**, near the bottom of the page, click **Run a Hardware Test**.
3. Pick the test you were asked to run and press **Start**. The window says it is getting the wheel base ready while FanaBridge finishes what it was sending to your wheel; that is normally over at once. **Cancel** gives the test up before it has begun.
4. Follow the steps. There are three kinds:
   - **Do this**: something to do with your hands, such as taking the steering wheel off. Press **Done** (or Space) when you have.
   - **Look, then answer**: one or more questions about what you see. Click an answer, or press its number. If nothing fits, choose **Something else** and say what you see in the note that opens. **Add a note**, or **N**, adds a note to any question.
   - Steps that run by themselves and move on when they finish.

   The counter at the top counts only the steps you act on. While steps run by themselves, it shows the number of your next one.
5. At the end, the window says where the results are.

If a step that runs by itself fails, the window says what happened and what to do. A step that sends a command to the wheel base can be tried again with **R**; if it fails again, stop the test with **Esc** and send what you have. Such a step cannot be skipped, because the question after it asks what the command did. A step that only waits can be skipped with **S**.

While the test window is open, the rest of SimHub cannot be clicked. That is on purpose: it keeps anything else from sending to the wheel base in the middle of a test.

Useful keys:

| Key | Does |
|-----|------|
| Space or Enter | Done, or save your answers |
| 1–9 | Pick an answer |
| N | Write a note on the highlighted question |
| Backspace | Go back to the previous step you did and run from there again |
| P | Pause, and carry on |
| R | Try a failed step again |
| S | Skip a failed step that only waits. Not offered for a step that sends a command |
| Esc | Stop the test. Your answers so far are kept. While the wheel base is being made ready, give the test up |

## Send the results

1. On the last screen, press **Save as a zip** and choose where to save it. Explorer then opens with the zip selected. If Explorer cannot be opened, the window still says where the zip is. Cancel saves nothing. If the button is greyed out, the test is still finishing; it becomes available when the results are ready.
2. Attach that zip to the GitHub issue you were asked to run the test for: drag it into the comment box. If nobody asked, use **Open a GitHub Issue** on FanaBridge's settings page and attach it there.

A phone photo of a display is welcome alongside the zip when a test asks what a screen shows.

The raw results are kept in SimHub's own folder, under `PluginsData\FanaBridge\Hardware tests` (normally `C:\Program Files (x86)\SimHub\PluginsData\FanaBridge\Hardware tests`), one folder per test run, named by date, time and test. If FanaBridge cannot write there, it uses `%LOCALAPPDATA%\FanaBridge\Hardware tests` instead. The last screen shows the folder, and **Open the results folder** opens it. You can delete it when you no longer need it.

## What is in the results

| File | What it is |
|------|------------|
| `scenario.json` | The steps of the test, exactly as they were run |
| `answers.txt` | Each step with what happened, and your answers and notes. Open it to see what you are sending |
| `fanabridge-lab-….jsonl` | Every report sent to the wheel base and every report it sent back, with times, from the moment FanaBridge stopped driving your wheel until the test ended. It also notes the FanaBridge and SimHub versions and which wheel base and steering wheel were connected |

If the last screen says the record is incomplete, send the results all the same and say so in the issue.

That is all. The results hold nothing else from your PC: none of your file or folder names, no account or computer name, nothing from a game. The record starts only once FanaBridge has stopped driving the wheel, so nothing it was showing from a game is in it. The notes are whatever you typed.

## If something looks wrong afterwards

- **A display or LED stays wrong after a test.** Switch the wheel base off and on again. If it is still wrong after that, say so in the issue.
- **"The test is still finishing".** The test had not finished with the wheel base when you stopped it or it ended: it may still be sending a command, tidying up, or closing its files. FanaBridge takes your wheel back once it has. You can start another test, and save the zip, when the **Save as a zip** button becomes available. If it never does, switch the wheel base off and on.
- **"ITM was left switched off".** The test switched ITM, the telemetry mode of a Fanatec display, off and could not switch it back on: the wheel base had gone, was not the one the test started on, or did not take the command. ITM stays off, even after the wheel base is switched off and on, until something switches it on again. The ITM switch in the Fanatec app does, and so does FanaBridge the next time it drives a telemetry display on a steering wheel fitted to that wheel base. Please say in the issue that this happened. You are told as soon as it is known: in a message when the test ends, on the last screen if the test was still finishing then, or in a message from FanaBridge's settings page if the test window had already closed. A message that comes some time after the test ended says which test it is about, by the time it was started.
- **SimHub was closed in the middle of a test.** FanaBridge ends the test first and gives it a short time to finish with the wheel base. If the test had switched ITM off, FanaBridge then switches it back on itself before it closes its connection. There are two cases in which it cannot: the wheel base could not be reached, or a command of the test's was still being sent at that moment. Either way SimHub's log says what happened, and FanaBridge tells you the next time its settings page is open; see "ITM was left switched off" above. If the test had not finished in time, something it lit may stay lit until the wheel base is switched off and on. What was recorded up to then is in the results folder.
- **The wheel base lost power or its cable during a test.** The step that was running fails. Reconnect it, wait until the window shows the base again, and press **R** to retry the step, or stop the test. A wheel base that has only just reconnected is still the one the test started on, so stopping at that moment tidies up as usual.
- **A different wheel base was connected during a test.** A test only ever sends to the wheel base it started on. While another one is connected, its steps fail and nothing is sent. Connect the first one again and press **R**, or stop the test.
- **"The test could not start".** The message says why, and how things stand. Normally nothing was sent to your wheel base and FanaBridge carries on as before. If FanaBridge had already stopped driving your wheel to make way for the test, the message says so, and that it has taken the wheel back. A start also fails when FanaBridge could not finish what it was sending to your wheel in time, or when the wheel base changed while the test was being set up: try again.
- **The test window does not open.** A message says so. The details are in SimHub's log; please open an issue and say what you did.
