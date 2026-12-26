namespace FanaBridge.Core.Tuning
{
    /// <summary>How an attempt to change the base's tuning state ended.</summary>
    public enum TuningWriteStatus
    {
        /// <summary>Sent, and the base reports the requested state when read back.</summary>
        Applied,
        /// <summary>The base is not connected. Nothing was sent.</summary>
        NotConnected,
        /// <summary>The base gave no tuning report to start from. Nothing was sent.</summary>
        ReadFailed,
        /// <summary>The change was refused before sending; inspect <see cref="TuningWriteResult.State"/> for the latest report.</summary>
        Refused,
        /// <summary>The base switched to a different setup before the change could be sent. Nothing was written.</summary>
        SetupChanged,
        /// <summary>The change or its acknowledgement could not be sent.</summary>
        SendFailed,
        /// <summary>Sent, but the base reports a different state when read back.</summary>
        NotApplied,
        /// <summary>Sent, but no complete read back was received for the setup written.</summary>
        NotConfirmed,
    }

    /// <summary>The outcome of a tuning write or setup switch.</summary>
    public sealed class TuningWriteResult
    {
        public TuningWriteResult(TuningWriteStatus status, byte[] state)
        {
            Status = status;
            State = state;
        }

        public TuningWriteStatus Status { get; }

        /// <summary>
        /// The newest tuning report the base gave during the attempt, or null
        /// when what the base holds is unknown.
        /// </summary>
        public byte[] State { get; }
    }
}
