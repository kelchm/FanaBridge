using System.Linq;

namespace FanaBridge.Core.Tuning
{
    /// <summary>
    /// Field access for a tuning report as <see cref="FanatecTuningController"/>
    /// returns it: 64 bytes with the FF 03 signature at offset 0.
    /// </summary>
    public static class TuningReport
    {
        /// <summary>Set on the setup byte while the base is in the Standard tuning menu.</summary>
        internal const byte STANDARD_MENU_BIT = 0x80;

        /// <summary>Names the tuning setup the report describes.</summary>
        public static byte SetupByte(byte[] report) =>
            report[FanatecTuningController.READ_SETUP_OFFSET];

        /// <summary>The setup without the menu bit: 1 is Auto Setup, 2 to 6 are Setup 1 to 5.</summary>
        public static byte SetupNumber(byte[] report) =>
            (byte)(SetupByte(report) & ~STANDARD_MENU_BIT);

        public static bool IsStandardMenu(byte[] report) =>
            (SetupByte(report) & STANDARD_MENU_BIT) != 0;

        /// <summary>The raw encoder mode byte, whether or not it is a known mode.</summary>
        public static byte EncoderModeByte(byte[] report) =>
            report[FanatecTuningController.READ_ENCODER_MODE_OFFSET];

        /// <summary>The encoder mode, or null when the byte is not a known mode.</summary>
        public static EncoderMode? EncoderModeOf(byte[] report)
        {
            byte raw = EncoderModeByte(report);
            return System.Enum.IsDefined(typeof(EncoderMode), raw) ? (EncoderMode?)raw : null;
        }

        /// <summary>
        /// Whether the report describes Auto Setup, where the game sets the
        /// values: 0x01 in the Advanced menu and 0x81 in the Standard menu,
        /// both observed on hardware.
        /// </summary>
        public static bool IsAutoSetup(byte[] report) => SetupNumber(report) == 0x01;

        /// <summary>
        /// Whether two reports describe the same setup with the same values.
        /// Bytes that belong to no known field are left out, as some vary by themselves.
        /// </summary>
        public static bool SameValues(byte[] a, byte[] b) =>
            SetupByte(a) == SetupByte(b) && TuningField.All.All(f => f.Raw(a) == f.Raw(b));

        /// <summary>Names a setup as the wheel's tuning menu does.</summary>
        public static string SetupName(bool standardMenu, byte setupNumber)
        {
            if (setupNumber == 0x01) return "Auto Setup";
            if (standardMenu) return setupNumber == 0x02 ? "Custom" : "Setup 0x" + setupNumber.ToString("X2");
            return setupNumber >= 0x02 && setupNumber <= 0x06
                ? "Setup " + (setupNumber - 1)
                : "Setup 0x" + setupNumber.ToString("X2");
        }

        /// <summary>For example "Advanced menu, Setup 2".</summary>
        public static string Describe(byte[] report) =>
            (IsStandardMenu(report) ? "Standard menu, " : "Advanced menu, ")
            + SetupName(IsStandardMenu(report), SetupNumber(report));
    }
}
