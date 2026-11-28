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

    /// <summary>How a send ended at the transport.</summary>
    public enum TraceOutcome
    {
        /// <summary>The report was written to the device.</summary>
        Delivered,

        /// <summary>The write was attempted and failed on the wire.</summary>
        Failed,

        /// <summary>Nothing was written: the transport refused the send (not open, wrong length).</summary>
        Refused,
    }

    internal enum TraceEventKind
    {
        Out,
        In,
        Mark,
    }

    /// <summary>
    /// One queued event. Built on the calling thread from a private copy of
    /// the report, then formatted and written on the trace writer's thread.
    /// </summary>
    internal sealed class TraceEvent
    {
        public TraceEventKind Kind;
        public long UtcTicks;
        public long Seq;
        public int Thread;
        public TraceChannel Channel;
        public byte[]? Data;
        public TraceOutcome Outcome;
        public string? Error;
        public string? Name;
        public IReadOnlyList<KeyValuePair<string, object?>>? Fields;
    }
}
