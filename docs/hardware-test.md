# Running a Hardware Test

Some Fanatec hardware is not on any FanaBridge developer's desk. A hardware test lets you find out how yours behaves on their behalf: FanaBridge sends a fixed set of commands to your wheel base, asks you what you see after each one, and saves your answers together with a record of what was sent and received.

You only need FanaBridge and SimHub. Nothing else is installed or downloaded.

## Before you start

- **Not during a race.** While a test runs, FanaBridge stops driving your wheel: nothing on it follows the game. FanaBridge takes the wheel back when the test ends.
- **A test can be for particular wheel bases.** One that is not for yours is listed as not available, and says which wheel bases it is for. It cannot be started on another.
- **Close Fanatec's own software** (the Fanatec app, FanaLab) if it is open. It sends to the wheel base too, and that would spoil the result.
- **Use the FanaBridge version you were asked to use.** Each test comes with a FanaBridge release; an older version may not have it.
- Each test says roughly how long it takes. Most take 5 to 15 minutes, and you can stop at any point.

## Run the test

1. In SimHub, open **FanaBridge** in the left menu.
2. Under **Device Status**, click **Run a Hardware Test**. It is next to **Copy Debug Info**.
3. Pick the test you were asked to run and press **Start**.
4. Follow the steps. There are three kinds:
   - **Do this**: something to do with your hands, such as taking the steering wheel off. Press **Done** (or Space) when you have.
   - **Look, then answer**: one or more questions about what you see. Click an answer, or press its number. If nothing fits, choose **Something else** and say what you see in the note. You can add a note to any answer with **N**.
   - Steps that run by themselves and move on when they finish.
5. At the end, the window says where the results are.

If a step that runs by itself fails, the window says what happened and what to do: usually press **R** to try it again, or **S** to skip it.

While the test window is open, the rest of SimHub cannot be clicked. That is on purpose: it keeps anything else from sending to the wheel base in the middle of a test.

Useful keys:

| Key | Does |
|-----|------|
| Space or Enter | Done, or save your answers |
| 1–9 | Pick an answer |
| N | Write a note on the highlighted question |
| Backspace | Go back to the previous step you did and run from there again |
| P | Pause, and carry on |
| R, S | Try a failed step again, or skip it |
| Esc | Stop the test. Your answers so far are kept |

## Send the results

1. On the last screen, press **Save as a zip**. A zip file is written next to the results folder, and Explorer opens with it selected. If the button is greyed out, the test is still finishing a step; it becomes available when that step has ended.
2. Attach that zip to the GitHub issue you were asked to run the test for: drag it into the comment box. If nobody asked, use **Open a GitHub Issue** on FanaBridge's settings page and attach it there.

A phone photo of a display is welcome alongside the zip when a test asks what a screen shows.

Results are kept in `Documents\FanaBridge\Hardware tests`, one folder per test run, named by date, time and test. If FanaBridge cannot write to your Documents folder, it uses `%LOCALAPPDATA%\FanaBridge\Hardware tests` instead; the test window says which folder it is using. You can make the zip again later from that folder, or delete the folder when you no longer need it.

## What is in the results

| File | What it is |
|------|------------|
| `scenario.json` | The steps of the test, exactly as they were run |
| `answers.txt` | Each step with what happened, and your answers and notes. Open it to see what you are sending |
| `fanabridge-lab-….jsonl` | Every report sent to the wheel base and every report it sent back, with times, from the moment FanaBridge stopped driving your wheel until the test ended. It also notes the FanaBridge and SimHub versions and which wheel base and steering wheel were connected |

That is all. The results hold nothing else from your PC: none of your file or folder names, no account or computer name, nothing from a game. The record starts only once FanaBridge has stopped driving the wheel, so nothing it was showing from a game is in it. The notes are whatever you typed.

## If something looks wrong afterwards

- **A display or LED stays wrong after a test.** Switch the wheel base off and on again. If it is still wrong after that, say so in the issue.
- **"The test is still finishing".** A step was still running when you stopped. You can start another test, and save the zip, once that step has ended: the **Save as a zip** button becomes available. If it never does, switch the wheel base off and on.
- **"ITM was left switched off".** The test switched ITM, the telemetry mode of a Fanatec display, off and could not switch it back on: the wheel base had gone, or was not the one the test started on. ITM stays off, even after the wheel base is switched off and on, until something switches it on again. The ITM switch in the Fanatec app does, and so does FanaBridge the next time it drives a telemetry display on a steering wheel fitted to that wheel base. Please say in the issue that this happened.
- **SimHub was closed in the middle of a test.** FanaBridge ends the test first, and waits up to three seconds for the step that was running. Whether or not that step ended in time, it switches ITM back on if the test had switched it off. If the step did not end in time, something the test lit may stay lit until the wheel base is switched off and on. What was recorded up to then is in the results folder.
- **The wheel base lost power or its cable during a test.** The step that was running fails. Reconnect it, wait until the window shows the base again, and press **R** to retry the step, or stop the test.
- **A different wheel base was connected during a test.** A test only ever sends to the wheel base it started on. While another one is connected, its steps fail and nothing is sent. Connect the first one again and press **R**, or stop the test.
- **"The test could not start".** The message says why. Nothing was sent to your wheel base, and FanaBridge carries on as before.
- **The test window does not open.** A message says so. The details are in SimHub's log; please open an issue and say what you did.
