using System;
using System.Collections.Generic;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Transport;

namespace FanaBridge.Tests.TestDoubles
{
    /// <summary>A HID bus with nothing on it, for a wheelbase built around a fake transport.</summary>
    internal sealed class NoBus : IHidBusEnumerator
    {
        public IReadOnlyList<HidDeviceInfo> GetDevices(ushort vendorId) => Array.Empty<HidDeviceInfo>();
    }

    /// <summary>A HID bus with one wheelbase on it, so a wheelbase built around a fake transport can connect.</summary>
    internal sealed class OneBaseBus : IHidBusEnumerator
    {
        public IReadOnlyList<HidDeviceInfo> GetDevices(ushort vendorId) =>
            new[] { new HidDeviceInfo(0x0020, 64, 64, "Test base") };
    }

    /// <summary>
    /// A connected transport that logs each send (its first four bytes) and
    /// each disconnect, in order. A test with a hardware thread of its own
    /// reads the log with <see cref="Sent"/>.
    /// </summary>
    internal sealed class RigTransport : IConnectableTransport
    {
        public volatile bool Connected = true;
        public readonly List<string> Log = new List<string>();

        /// <summary>A copy of the log, safe to take while another thread is sending.</summary>
        public string[] Sent()
        {
            lock (Log) return Log.ToArray();
        }

        public bool Connect(int productId) => Connected = true;
        public void Disconnect() { lock (Log) Log.Add("disconnect"); Connected = false; }
        public void Dispose() { }
        public bool IsConnected => Connected;
        public bool IsDevicePresent => Connected;
        public FanatecTransport.TransportConnectStatus LastConnectStatus => FanatecTransport.TransportConnectStatus.Connected;

        public bool SendCol03(byte[] data)
        {
            lock (Log) Log.Add(BitConverter.ToString(data, 0, 4).Replace("-", ""));
            return Connected;
        }

        public bool SendCol01(byte[] data) => SendCol03(data);
        public IReportStream IdentityReports => FakeReportStream.Empty;
        public IReportStream ItmReports => FakeReportStream.Empty;
        public IReportStream SrmReports => FakeReportStream.Empty;
        public IReportStream TuningReports => FakeReportStream.Empty;
        public int Col03MaxInputReportLength => 64;
        public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
        public int Col01MaxInputReportLength => 34;
        public IDisposable BeginBatch() => new NoOp();
        private sealed class NoOp : IDisposable { public void Dispose() { } }
    }
}
