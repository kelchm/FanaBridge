using System;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.Lab.Hosting
{
    /// <summary>
    /// What the runner window says that depends on where it runs. The defaults
    /// are the developer EXE's words: a lab, scenarios, sessions, a build under
    /// test. A host whose reader is not a developer supplies its own, so
    /// nothing on screen describes a program they are not using.
    /// </summary>
    public sealed class LabWording
    {
        /// <summary>The window's title bar.</summary>
        public string WindowTitle { get; set; } = "FanaBridge Hardware Lab";

        /// <summary>The heading above the scenario list.</summary>
        public string Heading { get; set; } = "FanaBridge Hardware Lab";

        /// <summary>The line under the heading.</summary>
        public string Intro { get; set; } = "Pick a scenario. Everything you do is timestamped next to the HID trace.";

        /// <summary>
        /// The caption of the box that names the run, or null for no box. With
        /// no box a session folder is named by time and scenario alone.
        /// </summary>
        public string? LabelPrompt { get; set; } = "Build under test";

        /// <summary>The tooltip on that box.</summary>
        public string LabelToolTip { get; set; } = "main, pr-147 … names this session in the diff";

        /// <summary>
        /// What a scenario's mode is called in its badge, or null to leave the
        /// mode out of the badge.
        /// </summary>
        public Func<ScenarioMode, string?> ModeName { get; set; } =
            mode => mode == ScenarioMode.SimHub ? "SimHub" : "Standalone";

        /// <summary>The caption of the dialog that says a session could not start.</summary>
        public string DialogCaption { get; set; } = "Hardware Lab";

        /// <summary>The button that stops a run early.</summary>
        public string StopButton { get; set; } = "Abort";

        /// <summary>The question asked before a run is stopped early.</summary>
        public string StopQuestion { get; set; } = "Stop this session? What was recorded so far is kept.";

        /// <summary>The caption of that question.</summary>
        public string StopCaption { get; set; } = "Abort";

        /// <summary>The line under "Paused".</summary>
        public string PausedHint { get; set; } = "Press P to carry on. No scenario steps run while paused.";

        /// <summary>The heading when every step was done.</summary>
        public string CompleteTitle { get; set; } = "Session complete";

        /// <summary>The heading when the run was stopped early.</summary>
        public string StoppedTitle { get; set; } = "Session stopped";

        /// <summary>The button that opens the session folder.</summary>
        public string OpenFolderButton { get; set; } = "Open session folder";

        /// <summary>The button that goes back to the list.</summary>
        public string AnotherButton { get; set; } = "Run another scenario";

        /// <summary>
        /// The button that writes a zip of the session folder next to it, or
        /// null for no such button.
        /// </summary>
        public string? ZipButton { get; set; }

        /// <summary>
        /// The small heading over a step, by its type: what kind of step the
        /// person is looking at.
        /// </summary>
        public Func<StepType, string> StepKind { get; set; } = DefaultStepKind;

        /// <summary>What is shown while an automated step with no text of its own runs.</summary>
        public Func<Step, string> StepProgress { get; set; } = DefaultStepProgress;

        /// <summary>
        /// What the person is told when an automated step fails: given the
        /// step, the kind of failure and the runner's own message, which was
        /// written for a developer. A host for anyone else says what happened
        /// in its reader's words, and what to do next.
        /// </summary>
        public Func<Step, StepFailureKind, string, string> FailureText { get; set; } = (step, kind, error) => error;

        /// <summary>
        /// Whether a failed step may be skipped. The developer EXE leaves
        /// that to the developer. A host whose scenarios ask about the
        /// effect of the step before would have its reader answer about
        /// something that never happened, and offers Retry alone.
        /// </summary>
        public Func<Step, bool> CanSkip { get; set; } = step => true;

        /// <summary>
        /// What the person is told when a session could not start, given what
        /// was thrown. The default is the developer EXE's: the exception's
        /// own message. A <see cref="LabRefusal"/> carries words that were
        /// written for the person.
        /// </summary>
        public Func<Exception, string> StartFailure { get; set; } = ex => "The session could not start: " + ex.Message;

        /// <summary>Shown under the list while the host gets ready for the first step.</summary>
        public string GettingReady { get; set; } = "Getting ready…";

        /// <summary>The button that gives up a start the host has not finished getting ready for.</summary>
        public string CancelStartButton { get; set; } = "Cancel";

        /// <summary>
        /// True to show, under a step that has ended, what the runner found
        /// ("found PHUB + PBME", the ITM lifecycle's state). False for a
        /// reader those would mean nothing to; the trace has them either way.
        /// </summary>
        public bool ShowStepResults { get; set; } = true;

        /// <summary>The developer EXE's step headings.</summary>
        public static string DefaultStepKind(StepType type)
        {
            switch (type)
            {
                case StepType.Instruct: return "DO THIS";
                case StepType.Observe: return "LOOK, THEN ANSWER";
                case StepType.Set: return "SETTING A KNOWN STATE";
                case StepType.Blank: return "BLANKING";
                case StepType.Wait: return "WAITING";
                case StepType.ReadIdentity: return "READING WHAT THE BASE REPORTS";
                default: return "SOFTWARE EVENT";
            }
        }

        /// <summary>The developer EXE's words for a running step.</summary>
        public static string DefaultStepProgress(Step s)
        {
            switch (s.Type)
            {
                case StepType.Set: return "Setting " + s.Output + "…";
                case StepType.Blank: return "Blanking " + s.Output + "…";
                case StepType.Wait: return "Waiting…";
                case StepType.ReadIdentity: return "Reading the identity…";
                default:
                    switch (s.Action)
                    {
                        case "usbRestart": return "Restarting the base's USB device…";
                        case "usbDisable": return "Disabling the base's USB device…";
                        case "usbEnable": return "Enabling the base's USB device…";
                        case "startSimHub": return "Starting SimHub with the trace on…";
                        case "stopSimHub": return "Closing SimHub…";
                        case "restartSimHub": return "Restarting SimHub…";
                        case "labDisconnect": return "Closing the lab's connection to the base…";
                        case "labReconnect": return "Reconnecting to the base…";
                        default: return s.Action ?? "";
                    }
            }
        }

        /// <summary>Shown beside the zip button while the session's files are not yet closed.</summary>
        public string ZipNotYet { get; set; } = "The session is still finishing; the zip can be saved when it has.";

        /// <summary>What the person is told when a zip could not be written, given what was thrown.</summary>
        public Func<Exception, string> ZipFailed { get; set; } = ex => "The zip could not be written: " + ex.Message;

        /// <summary>
        /// Added to the line that says where the zip was saved, when it was
        /// saved and could then not be shown in Explorer.
        /// </summary>
        public string ZipNotShown { get; set; } = "It could not be shown in Explorer; it is next to the session folder.";

        /// <summary>
        /// True when <see cref="ILabHost.Summarize"/> returns sentences for a
        /// person, shown wrapped in the window's own font; false when it
        /// returns a table, shown in fixed-width type without wrapping.
        /// </summary>
        public bool SummaryIsProse { get; set; }
    }
}
