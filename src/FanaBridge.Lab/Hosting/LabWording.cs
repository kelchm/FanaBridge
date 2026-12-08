using System;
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

        /// <summary>What goes in front of the reason a session could not start.</summary>
        public string CouldNotStart { get; set; } = "The session could not start: ";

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

        /// <summary>Shown beside the zip button while the session's files are not yet closed.</summary>
        public string ZipNotYet { get; set; } = "The session is still finishing; the zip can be saved when it has.";

        /// <summary>What goes in front of the reason a zip could not be written.</summary>
        public string ZipFailed { get; set; } = "The zip could not be written: ";

        /// <summary>
        /// True when <see cref="ILabHost.Summarize"/> returns sentences for a
        /// person, shown wrapped in the window's own font; false when it
        /// returns a table, shown in fixed-width type without wrapping.
        /// </summary>
        public bool SummaryIsProse { get; set; }
    }
}
