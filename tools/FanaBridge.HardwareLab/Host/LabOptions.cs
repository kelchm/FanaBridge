using System;
using System.IO;

namespace FanaBridge.HardwareLab.Host
{
    /// <summary>Settings for a run, from the command line.</summary>
    internal sealed class LabOptions
    {
        public static string DefaultSimHubExe =>
            Path.Combine(Environment.GetEnvironmentVariable("SIMHUB_DIR")
                         ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "SimHub"),
                "SimHubWPF.exe");

        public static string DefaultOutput =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "FanaBridge Lab", "sessions");

        public string? ScenarioPath { get; set; }
        public string Label { get; set; } = "";
        public string Output { get; set; } = DefaultOutput;
        public string SimHubExe { get; set; } = DefaultSimHubExe;
    }
}
