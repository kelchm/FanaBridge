#nullable enable
using System;
using System.Threading;

namespace FanaBridge.Core.Tracing
{
    /// <summary>
    /// A preallocated ring of trace events: many producers, one consumer (the
    /// trace writer). Each slot carries a sequence number that says whose turn
    /// it is, so a producer claims a slot with one compare-and-swap and
    /// publishes it with one volatile write. A producer never waits for
    /// another producer: if one stops between claiming and publishing, the
    /// others claim the slots after it and return. Only the consumer waits for
    /// that slot. A full ring, or a claim that keeps losing its race, is
    /// reported as a failure so the caller can count a drop.
    /// </summary>
    internal sealed class TraceRing
    {
        // A claim fails only when another producer's claim succeeded, so this
        // bounds the work one call can do rather than any wait.
        private const int MaxClaimAttempts = 64;

        private struct Slot
        {
            public long Sequence;
            public TraceEvent? Item;
        }

        private readonly Slot[] _slots;
        private readonly int _capacity;
        private long _enqueuePos;
        private long _dequeuePos;   // the consumer's own

        public TraceRing(int capacity)
        {
            // One slot cannot tell "published, unread" from "free for the next lap".
            if (capacity < 2) throw new ArgumentOutOfRangeException(nameof(capacity));
            _capacity = capacity;
            _slots = new Slot[capacity];
            for (int i = 0; i < capacity; i++) _slots[i].Sequence = i;
        }

        public int Capacity => _capacity;

        /// <summary>
        /// Adds an event, or returns false when the ring is full or the claim
        /// kept losing. Never waits. <paramref name="claimed"/> runs between
        /// claiming the slot and publishing it (tests pause a producer there).
        /// </summary>
        public bool TryEnqueue(TraceEvent item, Action? claimed = null)
        {
            for (int attempt = 0; attempt < MaxClaimAttempts; attempt++)
            {
                long pos = Volatile.Read(ref _enqueuePos);
                int index = (int)(pos % _capacity);
                long diff = Volatile.Read(ref _slots[index].Sequence) - pos;
                if (diff == 0)
                {
                    if (Interlocked.CompareExchange(ref _enqueuePos, pos + 1, pos) != pos)
                        continue;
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
                        // Always publish a claimed slot: the consumer waits for it.
                        _slots[index].Item = item;
                        Volatile.Write(ref _slots[index].Sequence, pos + 1);
                    }
                    return true;
                }
                if (diff < 0) return false;   // the slot still holds an unread event: full
                // diff > 0: another producer took this position; try the next.
            }
            return false;
        }

        /// <summary>Takes the oldest published event. Consumer thread only.</summary>
        public bool TryDequeue(out TraceEvent? item)
        {
            long pos = _dequeuePos;
            int index = (int)(pos % _capacity);
            if (Volatile.Read(ref _slots[index].Sequence) != pos + 1)
            {
                item = null;   // empty, or the next claim is not published yet
                return false;
            }
            item = _slots[index].Item;
            _slots[index].Item = null;
            Volatile.Write(ref _slots[index].Sequence, pos + _capacity);
            _dequeuePos = pos + 1;
            return true;
        }
    }
}
