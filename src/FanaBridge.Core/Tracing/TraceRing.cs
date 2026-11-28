#nullable enable
using System;
using System.Threading;

namespace FanaBridge.Core.Tracing
{
    /// <summary>
    /// A preallocated ring of trace events: many producers, one consumer (the
    /// trace writer). Adding an event is wait-free: a producer reserves room
    /// with one atomic increment, takes the next position with another, writes
    /// the slot and publishes it by setting the slot's sequence number. It
    /// never retries and never waits for another producer, so one that stops
    /// between taking a position and publishing it holds up nobody but the
    /// consumer, which reads slots in order and waits for that one. A full
    /// ring is reported as a failure so the caller can count a drop.
    /// </summary>
    internal sealed class TraceRing
    {
        private struct Slot
        {
            public long Sequence;
            public TraceEvent? Item;
        }

        private readonly Slot[] _slots;
        private readonly int _capacity;

        // Reserved and not yet consumed. It never exceeds _capacity when a
        // reservation succeeds, which keeps a producer's position off any slot
        // the consumer has not freed.
        private int _count;
        private long _enqueuePos;
        private long _dequeuePos;   // the consumer's own

        public TraceRing(int capacity)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
            _capacity = capacity;
            _slots = new Slot[capacity];
        }

        public int Capacity => _capacity;

        /// <summary>
        /// Adds an event, or returns false when the ring is full. Wait-free.
        /// <paramref name="claimed"/> runs between taking the position and
        /// publishing it (tests pause a producer there).
        /// </summary>
        public bool TryEnqueue(TraceEvent item, Action? claimed = null)
        {
            if (Interlocked.Increment(ref _count) > _capacity)
            {
                Interlocked.Decrement(ref _count);
                return false;
            }

            // At most _capacity positions are reserved and unconsumed, and the
            // consumer frees slots in order before it releases their
            // reservations, so the slot for this position is free.
            long pos = Interlocked.Increment(ref _enqueuePos) - 1;
            int index = (int)(pos % _capacity);
            try
            {
                claimed?.Invoke();
            }
            catch
            {
                // A test hook; the event is published either way.
            }
            finally
            {
                // Always publish a taken position: the consumer waits for it.
                _slots[index].Item = item;
                Volatile.Write(ref _slots[index].Sequence, pos + 1);
            }
            return true;
        }

        /// <summary>Takes the oldest published event. Consumer thread only.</summary>
        public bool TryDequeue(out TraceEvent? item)
        {
            long pos = _dequeuePos;
            int index = (int)(pos % _capacity);
            if (Volatile.Read(ref _slots[index].Sequence) != pos + 1)
            {
                item = null;   // empty, or the next position is not published yet
                return false;
            }
            item = _slots[index].Item;
            _slots[index].Item = null;
            _dequeuePos = pos + 1;
            Interlocked.Decrement(ref _count);
            return true;
        }
    }
}
