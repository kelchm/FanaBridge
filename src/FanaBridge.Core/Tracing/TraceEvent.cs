#nullable enable
using System.Collections.Generic;

namespace FanaBridge.Core.Tracing
{
    /// <summary>The HID collection a report travelled on.</summary>
    public enum TraceChannel
    {
        /// <summary>The 8-byte legacy control collection (7-segment, legacy LEDs, base rev LEDs).</summary>
        Col01,

        /// <summary>The 64-byte control collection (LEDs, ITM, FF 08 identity, tuning).</summary>
        Col03,
    }

    /// <summary>How one write attempt ended at the transport.</summary>
    public enum TraceOutcome
    {
        /// <summary>The write call succeeded.</summary>
        Delivered,

        /// <summary>The write was attempted and failed on the wire.</summary>
        Failed,

        /// <summary>Nothing was written: the transport refused the send (not open, wrong length).</summary>
        Refused,
    }

    /// <summary>Which write call an attempt used.</summary>
    public enum TraceWritePath
    {
        /// <summary>No write call was made (a refused send).</summary>
        None,

        /// <summary>HidSharp's stream (interrupt OUT).</summary>
        Stream,

        /// <summary>The Win32 <c>WriteFile</c> fallback on col01.</summary>
        WriteFile,
    }

    internal enum TraceEventKind
    {
        Out,
        In,
        Mark,
    }

    /// <summary>
    /// One recorded event. Built on the calling thread from a private copy of
    /// the report; the writer assigns its sequence number and formats it.
    /// </summary>
    internal sealed class TraceEvent
    {
        public TraceEventKind Kind;

        /// <summary>
        /// The event's time on the shared QPC timeline: for a send, just before
        /// the write call; for a received report, just after the read returned;
        /// for a refused send or a marker, when it was recorded.
        /// </summary>
        public long Qpc;

        /// <summary>For a send that made a write call, just after the call returned; otherwise 0.</summary>
        public long QpcEnd;

        public int Thread;
        public int Instance;
        public TraceChannel Channel;
        public byte[]? Data;
        public TraceOutcome Outcome;
        public TraceWritePath Via;

        /// <summary>Bytes the write call reported, or -1 when it reports none.</summary>
        public int Written = -1;

        public string? Error;
        public string? Name;
        public IReadOnlyList<KeyValuePair<string, object?>>? Fields;
    }
}
