namespace FanaBridge.Core.Tuning
{
    /// <summary>
    /// Field access for a tuning report as <see cref="FanatecTuningController"/>
    /// returns it: 64 bytes with the FF 03 signature at offset 0.
    /// </summary>
    public static class TuningReport
    {
        /// <summary>Names the tuning setup the report describes.</summary>
        public static byte SetupByte(byte[] report) =>
            report[FanatecTuningController.READ_SETUP_OFFSET];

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
        /// values. The value used (1, in either tuning menu) is not yet
        /// confirmed on hardware, so use this to inform, never to refuse.
        /// </summary>
        public static bool IsAutoSetup(byte[] report) =>
            (SetupByte(report) & 0x7F) == 0x01;
    }
}
