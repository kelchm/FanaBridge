namespace FanaBridge.Core.Tuning
{
    /// <summary>How an attempt to change the encoder mode ended.</summary>
    public enum EncoderModeWriteStatus
    {
        /// <summary>Written, and the base reports the requested mode when read back.</summary>
        Applied,
        /// <summary>The base is not connected. Nothing was written.</summary>
        NotConnected,
        /// <summary>The base gave no tuning report to modify. Nothing was written.</summary>
        ReadFailed,
        /// <summary>The write or its acknowledgement could not be sent.</summary>
        SendFailed,
        /// <summary>Written, but the base reports a different mode when read back.</summary>
        NotApplied,
        /// <summary>Written, but no complete read back was received for the setup written.</summary>
        NotConfirmed,
    }

    /// <summary>The outcome of <see cref="FanatecTuningController.SetEncoderMode"/>.</summary>
    public sealed class EncoderModeWriteResult
    {
        public EncoderModeWriteResult(EncoderModeWriteStatus status, byte[] state)
        {
            Status = status;
            State = state;
        }

        public EncoderModeWriteStatus Status { get; }

        /// <summary>
        /// The newest tuning report the base gave during the attempt, or null
        /// when what the base holds is unknown.
        /// </summary>
        public byte[] State { get; }
    }
}
