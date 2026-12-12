using System;
using System.Collections.Generic;

namespace FanaBridge.Core.Tuning
{
    /// <summary>One field of a tuning setup, at a payload offset (byte offset + 2 of a READ reply).</summary>
    public sealed class TuningField
    {
        private readonly Func<byte, string> _format;

        private TuningField(int offset, string name, string description, bool confirmed, Func<byte, string> format)
        {
            Offset = offset;
            Name = name;
            Description = description;
            Confirmed = confirmed;
            _format = format;
        }

        public int Offset { get; }
        public string Name { get; }
        public string Description { get; }

        /// <summary>Whether the field's position and encoding are confirmed on hardware.</summary>
        public bool Confirmed { get; }

        public byte Raw(byte[] report) => report[Offset + FanatecTuningController.READ_SETUP_OFFSET];

        public string Format(byte[] report) => _format(Raw(report));

        public static readonly TuningField Sensitivity = new TuningField(1, "SEN", "Sensitivity", true, FormatSensitivity);
        public static readonly TuningField ForceFeedback = new TuningField(2, "FF", "Force feedback", true, v => v + "%");
        public static readonly TuningField EncoderMode = new TuningField(16, "MPS", "Encoder mode", true, FormatEncoderMode);

        /// <summary>Every field after the setup byte, in payload order.</summary>
        public static readonly IReadOnlyList<TuningField> All = new[]
        {
            Sensitivity,
            ForceFeedback,
            new TuningField(3, "SHO", "Shock", false, Tens),
            new TuningField(4, "BLI", "Brake level indicator", false, v => v == 101 ? "Off" : v.ToString()),
            new TuningField(5, "LIN", "Linearity", false, v => v == 0 ? "Linear" : v == 1 ? "Peak" : v.ToString()),
            new TuningField(6, "DEA", "Dead zone", false, v => v.ToString()),
            new TuningField(7, "DRI", "Drift mode", false, v => ((sbyte)v).ToString()),
            new TuningField(8, "FOR", "Force effect", false, Tens),
            new TuningField(9, "SPR", "Spring effect", false, Tens),
            new TuningField(10, "DPR", "Damper effect", false, Tens),
            new TuningField(11, "NDP", "Natural damper", false, v => v.ToString()),
            new TuningField(12, "NFR", "Natural friction", false, v => v.ToString()),
            new TuningField(13, "BRF", "Brake force or gain", false, v => v.ToString()),
            new TuningField(14, "BRG", "Brake force or gain", false, v => v.ToString()),
            new TuningField(15, "FEI", "Force effect intensity", false, v => v.ToString()),
            EncoderMode,
            new TuningField(17, "ACP", "Analogue clutch paddle mode", true, v => v.ToString()),
            new TuningField(18, "INT", "Interpolation", false, v => v == 0 ? "Off" : v.ToString()),
            new TuningField(19, "NIN", "Natural inertia", false, v => v.ToString()),
            new TuningField(20, "FUL", "Full force", false, v => v.ToString()),
            new TuningField(21, "BIL", "Not known", false, v => v.ToString()),
            new TuningField(22, "ROT", "Not known", false, v => v.ToString()),
        };

        private static string Tens(byte v) => (v * 10) + "%";

        // Confirmed on bases that turn more than 1080 degrees: 0x8A is 90 degrees,
        // each step is 10 degrees and wraps past 0xFF, and 0x7E is AUTO.
        private static string FormatSensitivity(byte v) =>
            v == 0x7E ? "Auto" : (((v - 0x8A) & 0xFF) * 10 + 90) + "°";

        private static string FormatEncoderMode(byte v) =>
            Enum.IsDefined(typeof(Tuning.EncoderMode), v) ? ((Tuning.EncoderMode)v).ToString() : v.ToString();
    }
}
