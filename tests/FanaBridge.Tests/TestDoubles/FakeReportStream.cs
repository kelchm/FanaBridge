using System;
using System.Collections.Generic;
using FanaBridge.Core.Transport;

namespace FanaBridge.Tests.TestDoubles
{
    /// <summary>
    /// Scriptable <see cref="IReportStream"/> for transport fakes: enqueue frames
    /// with <see cref="Enqueue"/>, and they come back from <see cref="TryRead"/>
    /// in order (-1 when empty — timeouts are not simulated), with the read time
    /// they were enqueued with (0 by default). Records Flush calls and forwards
    /// enqueued frames to any taps, mirroring the real stream.
    /// </summary>
    internal sealed class FakeReportStream : IStampedReportStream
    {
        private readonly Queue<KeyValuePair<byte[], long>> _frames = new Queue<KeyValuePair<byte[], long>>();
        private readonly List<Action<byte[]>> _taps = new List<Action<byte[]>>();

        public int FlushCount;
        public int ReadCount;

        /// <summary>Runs when a read finds nothing waiting, before it returns: what arrives just too late for it.</summary>
        public Action? OnEmptyRead;

        /// <summary>A shared always-empty stream for fakes that never script reads.</summary>
        public static readonly FakeReportStream Empty = new FakeReportStream();

        public void Enqueue(byte[] frame, long readAtMs = 0)
        {
            _frames.Enqueue(new KeyValuePair<byte[], long>(frame, readAtMs));
            foreach (var tap in _taps.ToArray())
                tap((byte[])frame.Clone());
        }

        public int PendingCount => _frames.Count;

        public int TryRead(byte[] destination, int timeoutMs) => TryRead(destination, timeoutMs, out _);

        public int TryRead(byte[] destination, int timeoutMs, out long readAtMs)
        {
            ReadCount++;
            readAtMs = 0;
            if (_frames.Count == 0)
            {
                OnEmptyRead?.Invoke();
                return -1;
            }
            var entry = _frames.Dequeue();
            var frame = entry.Key;
            readAtMs = entry.Value;
            int n = Math.Min(frame.Length, destination.Length);
            Array.Copy(frame, destination, n);
            return n;
        }

        public void Flush()
        {
            FlushCount++;
            _frames.Clear();
        }

        public IDisposable Tap(Action<byte[]> observer)
        {
            _taps.Add(observer);
            return new TapToken(this, observer);
        }

        private sealed class TapToken : IDisposable
        {
            private readonly FakeReportStream _stream;
            private readonly Action<byte[]> _observer;
            public TapToken(FakeReportStream stream, Action<byte[]> observer)
            {
                _stream = stream;
                _observer = observer;
            }
            public void Dispose() => _stream._taps.Remove(_observer);
        }
    }
}
