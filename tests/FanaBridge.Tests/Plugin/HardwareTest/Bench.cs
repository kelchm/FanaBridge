using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Transport;
using FanaBridge.Devices;
using FanaBridge.Leds;
using FanaBridge.Tests.TestDoubles;
using GameReaderCommon;
using Xunit;

namespace FanaBridge.Tests.Plugin.HardwareTest
{
    /// <summary>
    /// A connected transport that keeps every report sent through it, in
    /// order, with the thread that sent it. What a test reads to say what
    /// reached the base and when.
    /// </summary>
    internal sealed class WireLog : IConnectableTransport, IDeviceLocation
    {
        /// <summary>Where the base is plugged in. Change it for a different base turning up on the connection.</summary>
        public volatile string? Path = @"\\?\hid#vid_0eb7&pid_0020&mi_00&col03#port-1";
        public string DevicePath => Connected ? Path! : null!;

        public sealed class Report
        {
            public string Channel = "";
            public string Hex = "";
            public int Thread;
            public override string ToString() => Channel + " " + Hex;
        }

        private readonly List<Report> _sent = new List<Report>();
        public volatile bool Connected = true;
        public readonly FakeReportStream Identity = new FakeReportStream();
        public readonly FakeReportStream Itm = new FakeReportStream();
        public readonly FakeReportStream Srm = new FakeReportStream();
        public int Batches;

        /// <summary>Runs on the sending thread before a report is recorded, so a test can hold a send in flight.</summary>
        public Action<Report>? BeforeSend;

        /// <summary>A report this returns true for is not taken: the send fails, as when the base declines it.</summary>
        public Func<Report, bool>? Decline;

        /// <summary>A copy of everything sent so far.</summary>
        public Report[] Sent()
        {
            lock (_sent) return _sent.ToArray();
        }

        /// <summary>How many reports have been sent so far.</summary>
        public int Count
        {
            get { lock (_sent) return _sent.Count; }
        }

        /// <summary>The reports sent after the first <paramref name="skip"/>, as "col03 FF0502…" trimmed to <paramref name="bytes"/> bytes.</summary>
        public string[] Since(int skip, int bytes = 4) =>
            Sent().Skip(skip).Select(r => r.Channel + " " + r.Hex.Substring(0, Math.Min(r.Hex.Length, bytes * 2))).ToArray();

        public bool Connect(int productId) => Connected = true;
        public void Disconnect() => Connected = false;
        public void Dispose() => Connected = false;
        public bool IsConnected => Connected;
        public bool IsDevicePresent => Connected;
        public FanatecTransport.TransportConnectStatus LastConnectStatus => FanatecTransport.TransportConnectStatus.Connected;

        public bool SendCol03(byte[] data) => Record("col03", data);
        public bool SendCol01(byte[] data) => Record("col01", data);

        private bool Record(string channel, byte[] data)
        {
            var report = new Report
            {
                Channel = channel,
                Hex = BitConverter.ToString(data).Replace("-", ""),
                Thread = Environment.CurrentManagedThreadId,
            };
            BeforeSend?.Invoke(report);
            if (!Connected) return false;
            if (Decline?.Invoke(report) == true) return false;
            lock (_sent) _sent.Add(report);
            return true;
        }

        public IReportStream IdentityReports => Identity;
        public IReportStream ItmReports => Itm;
        public IReportStream SrmReports => Srm;
        public IReportStream TuningReports => FakeReportStream.Empty;
        public int Col03MaxInputReportLength => 64;
        public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
        public int Col01MaxInputReportLength => 34;

        public IDisposable BeginBatch()
        {
            Interlocked.Increment(ref Batches);
            return new NoOp();
        }

        private sealed class NoOp : IDisposable { public void Dispose() { } }
    }

    /// <summary>
    /// A plugin whose hardware core is a wheelbase on a <see cref="WireLog"/>,
    /// with its encoders built as the plugin builds them, and devices to run
    /// frames on.
    /// </summary>
    internal sealed class Bench
    {
        private sealed class OneBase : IHidBusEnumerator
        {
            public IReadOnlyList<HidDeviceInfo> GetDevices(ushort vendorId) =>
                new[] { new HidDeviceInfo(0x0020, 64, 64, "Test base") };
        }

        private long _clock;

        public WireLog Wire { get; } = new WireLog();
        public FanatecWheelbase Wheelbase { get; }
        public FanatecPlugin Plugin { get; }

        private Bench()
        {
            Wheelbase = new FanatecWheelbase(Wire, new OneBase(), () => _clock);
            Assert.True(Wheelbase.AutoConnect());
            Plugin = new FanatecPlugin();
            Plugin.InstallWheelbaseForTest(Wheelbase, withDisplayEncoder: true);
            Plugin.InstallEncodersForTest();
        }

        /// <summary>A base with this wheel attached and its identity settled. The base is a ClubSport DD+ unless told otherwise.</summary>
        public static Bench WithWheel(string wheelCode, string baseCode = "CSDDPlus")
        {
            var bench = new Bench();
            var frame = Ff08(FanatecDeviceTables.Wheels.First(kv => kv.Value == wheelCode).Key);
            frame[FanatecIdentity.OffBaseType] = FanatecDeviceTables.Wheelbases.First(kv => kv.Value == baseCode).Key;
            bench.Attach(frame);
            return bench;
        }

        /// <summary>A base with this hub and module attached and its identity settled.</summary>
        public static Bench WithHub(string hub, string module)
        {
            var bench = new Bench();
            bench.Attach(HubFrame(hub, module));
            return bench;
        }

        public static byte[] Ff08(byte wire)
        {
            var b = new byte[64];
            b[0] = 0xFF; b[1] = 0x08;
            b[FanatecIdentity.OffBaseType] = 0x0C;
            b[FanatecIdentity.OffWireCode] = wire;
            return b;
        }

        public static byte[] HubFrame(string hub, string module)
        {
            var frame = Ff08(FanatecDeviceTables.Hubs.First(kv => kv.Value == hub).Key);
            frame[FanatecIdentity.OffModule] = FanatecDeviceTables.Modules.First(kv => kv.Value == module).Key;
            return frame;
        }

        /// <summary>The base reports this attachment, and the plugin's update thread settles it.</summary>
        public void Attach(byte[] ff08)
        {
            Wire.Identity.Enqueue(ff08);
            _clock += 10;
            Wheelbase.UpdateIdentity();
            _clock += 250;
            Assert.True(Wheelbase.UpdateIdentity());
        }

        /// <summary>One pass of the plugin's update thread.</summary>
        public void ServiceConnection()
        {
            _clock += 16;
            Wheelbase.UpdateIdentity();
        }

        /// <summary>
        /// The base drops off and the plugin's update thread connects again,
        /// to whatever is on the wire now. The base has not yet said which
        /// it is: the snapshot is a connected one with no base type, as it
        /// is for the first moments after any reconnect.
        /// </summary>
        public void Reconnect()
        {
            _clock += 1000;
            Assert.True(Wheelbase.AutoConnect());
            Assert.True(Wheelbase.Snapshot.Connected);
            Assert.False(Wheelbase.Snapshot.HasIdentity);
        }

        /// <summary>A FanaBridge device for this wheel, or hub and module, bound to the bench's plugin.</summary>
        public FanatecWheelDeviceInstance Device(string wheel, string? module = null, IFanatecLedModuleHost? ledHost = null)
        {
            var profile = WheelProfileStore.Resolve(wheel, module, null, out _);
            Assert.NotNull(profile);
            var config = new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) };
            var device = ledHost == null
                ? new FanatecWheelDeviceInstance(config)
                : new FanatecWheelDeviceInstance(config, null, ledHost);
            device.PluginResolver = () => Plugin;
            return device;
        }

        // StatusDataBase is abstract with internal setters: close StatusData<T>
        // over object and set them by reflection, as the device tests do.
        private static readonly Type StatusDataType =
            typeof(GameData).Assembly.GetType("GameReaderCommon.StatusData`1").MakeGenericType(typeof(object));

        /// <summary>A frame of a running game in this gear.</summary>
        public static GameData Running(string gear)
        {
            var status = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(StatusDataType);
            StatusDataType.GetProperty("Gear")!.GetSetMethod(true)!.Invoke(status, new object[] { gear });
            var data = new GameData { NewData = (StatusDataBase)status };
            typeof(GameData).GetProperty("GameRunning")!.GetSetMethod(true)!.Invoke(data, new object[] { true });
            return data;
        }

        /// <summary>Runs one frame of a device, as SimHub's device update thread does.</summary>
        public static void Frame(FanatecWheelDeviceInstance device, string gear = "3")
        {
            var data = Running(gear);
            device.DataUpdate(null, ref data);
        }

        /// <summary>The 7-segment frames (01 F8 09 01 02 …) among reports, as their three segment bytes in hex.</summary>
        public static string[] Segments(IEnumerable<WireLog.Report> reports) =>
            reports.Where(r => r.Channel == "col01" && r.Hex.StartsWith("01F8090102", StringComparison.Ordinal))
                .Select(r => r.Hex.Substring(10, 6)).ToArray();

        public const string BlankSegments = "000000";
    }
}
