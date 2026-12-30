using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Tracing;
using HidSharp;
using Microsoft.Win32.SafeHandles;

namespace FanaBridge.Core.Transport
{
    /// <summary>
    /// HID transport layer for Fanatec wheel hardware.
    /// Manages device lifecycle (connect/disconnect) and provides the
    /// <see cref="IDeviceTransport"/> interface used by protocol encoders
    /// (LEDs, display, tuning).
    /// </summary>
    public class FanatecTransport : IDisposable, IDeviceTransport, IConnectableTransport, IDeviceLocation, IConnectionIdentity, FanatecTransport.ICol01Sink
    {
        private const int DISPLAY_REPORT_LENGTH = 8;

        // ── Write serialization ────────────────────────────────────────────
        // IDeviceTransport.SendCol03 / SendCol01 acquire this lock per-call.
        // IDeviceTransport.BeginBatch acquires it for multi-report sequences.
        private readonly object _writeLock = new object();

        private HidDevice _ledDevice;       // col03: 64-byte LED control
        private HidStream _ledStream;

        private HidDevice _displayDevice;   // col01: 8-byte display/config
        private HidStream _displayStream;

        // ── col03 input path ───────────────────────────────────────────────
        // A dedicated thread parks in a blocking HID read and routes every frame
        // by wire signature into per-family queues (identity / ITM / SRM /
        // tuning); consumers read their own family stream and never touch the
        // HID handle. Polling the handle directly with a 0 ms timeout (the old
        // per-frame drain) made HidSharp throw a caught TimeoutException every
        // frame, and SimHub's first-chance handler logs each throw as a full
        // ERROR stack trace — a debug log grew ~8 MB/minute while everything
        // worked.
        // volatile: published by Connect and read lock-free by FamilyStream
        // consumers on other threads (release/acquire on the reference).
        private volatile Col03QueueSet _col03Queues;   // one per connection session
        private Thread _col03Reader;

        // Set by Disconnect BEFORE disposing the stream so the reader thread can
        // tell intentional teardown from a device failure; reset by the next
        // StartCol03Reader.
        private volatile bool _col03Stopping;

        // Set when the reader thread gives up after persistent read errors while
        // the device still looks present. IsConnected reports false so the
        // ConnectionMonitor tears down and reconnects (fresh stream + reader) —
        // without this, input would be dead while writes still succeed.
        private volatile bool _col03ReaderFaulted;

        // A transient read error (USB suspend blip, driver hiccup) must not kill
        // the input path — retry a few times before declaring the reader dead.
        // Internal so the reader-loop invariant tests pin the exact thresholds.
        internal const int COL03_READ_RETRY_MAX = 5;
        internal const int COL03_READ_RETRY_DELAY_MS = 50;

        // Stable facades over the current session's queues, so consumers can
        // cache IReportStream references across reconnects.
        private readonly FamilyStream _identityReports;
        private readonly FamilyStream _itmReports;
        private readonly FamilyStream _srmReports;
        private readonly FamilyStream _tuningReports;

        // Numbers transport objects in the trace: a new plugin object builds a
        // new wheelbase and transport, so a trace shows a plugin generation swap,
        // and every report says which transport sent or read it.
        private static int s_instances;
        private readonly int _instance = System.Threading.Interlocked.Increment(ref s_instances);

        // The trace session this transport registered with, so disposing it
        // releases that session's file and no other.
        private readonly TraceSession _traceRegistration;
        private int _disposed;

        public FanatecTransport()
        {
            // The HID trace is off unless FANABRIDGE_TRACE names a directory
            // (docs/hardware-testing.md). Reads the variable once per process,
            // never throws, and does no I/O here.
            HidTrace.StartFromEnvironment();
            _traceRegistration = HidTrace.Session;
            _traceRegistration?.TransportCreated(_instance);

            _identityReports = new FamilyStream(this, Col03Family.Identity);
            _itmReports = new FamilyStream(this, Col03Family.Itm);
            _srmReports = new FamilyStream(this, Col03Family.Srm);
            _tuningReports = new FamilyStream(this, Col03Family.Tuning);
        }

        // Effectively "wait for data": int.MaxValue ms (~24 days) avoids the
        // (uint)-1 / Timeout.Infinite ambiguity inside HidSharp's overlapped
        // wait. A blocked read is woken by Disconnect() disposing the stream
        // (HidSharp signals its close event → ObjectDisposedException).
        private const int COL03_READER_TIMEOUT_MS = int.MaxValue;

        // Windows API fallback for col01 writes
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(
            SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;

        private SafeFileHandle _displayHandle;

        /// <summary>Product name from HID descriptor, or null if not connected.</summary>
        public string ProductName { get; private set; }

        /// <summary>
        /// The path of the connected base's control interface, or null while
        /// disconnected. See <see cref="IDeviceLocation.DevicePath"/>.
        /// </summary>
        public string DevicePath => _devicePath;
        private volatile string _devicePath;

        /// <summary>The product ID we connected to, for presence checks.</summary>
        private int _connectedProductId;

        /// <summary>
        /// Categorised reason the most recent <see cref="Connect"/> attempt failed
        /// (or <see cref="TransportConnectStatus.Connected"/> on success). Lets the
        /// caller surface an accurate reason instead of assuming exclusive-access
        /// contention for every failure — notably, a col01-only/legacy base that
        /// exposes no col03 interface is <see cref="TransportConnectStatus.NoCol03Interface"/>,
        /// not a held handle.
        /// </summary>
        public TransportConnectStatus LastConnectStatus { get; private set; }

        /// <summary>Outcome categories for <see cref="Connect"/>.</summary>
        public enum TransportConnectStatus
        {
            /// <summary>Connected successfully.</summary>
            Connected,
            /// <summary>No HID device with the requested VID/PID was present.</summary>
            NoDeviceForPid,
            /// <summary>Device(s) found, but none exposed a col03 (64-byte) control collection.</summary>
            NoCol03Interface,
            /// <summary>A col03 collection was found but could not be opened (held by another process).</summary>
            Col03OpenFailed,
            /// <summary>An unexpected error occurred while connecting.</summary>
            UnexpectedError,
        }

        /// <summary>
        /// True if the HID streams appear to be open AND the col03 reader thread
        /// is alive. A faulted reader means input is dead even though writes
        /// still work — reporting false here is what makes the ConnectionMonitor
        /// reconnect out of that state.
        /// </summary>
        public bool IsConnected
        {
            get
            {
                try
                {
                    return _ledStream != null && _ledStream.CanWrite && !_col03ReaderFaulted;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Checks whether the USB device is still present on the HID bus.
        /// More reliable than IsConnected for detecting power-off / unplug.
        /// </summary>
        public bool IsDevicePresent
        {
            get
            {
                if (_connectedProductId == 0) return false;
                try
                {
                    return DeviceList.Local.GetHidDevices()
                        .Any(d => d.VendorID == FanatecWheelbase.FANATEC_VENDOR_ID
                               && d.ProductID == _connectedProductId);
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Connects to a Fanatec device by product ID.
        /// Opens the col03 (LED) and col01 (display) HID interfaces.
        /// The product ID should come from FanatecWheelbase.ConnectedProductId.
        /// </summary>
        public bool Connect(int productId)
        {
            bool connected = ConnectCore(productId);
            HidTrace.Session?.Mark("transport.connect",
                ("instance", _instance), ("pid", "0x" + productId.ToString("X4")),
                ("ok", connected), ("status", LastConnectStatus.ToString()));
            return connected;
        }

        private bool ConnectCore(int productId)
        {
            // Release any previous connection to prevent resource leaks
            Disconnect();

            try
            {
                var devices = DeviceList.Local.GetHidDevices()
                    .Where(d => d.VendorID == FanatecWheelbase.FANATEC_VENDOR_ID && d.ProductID == productId)
                    .ToList();

                if (devices.Count == 0)
                {
                    LastConnectStatus = TransportConnectStatus.NoDeviceForPid;
                    Log.Info("FanatecTransport: No devices found for PID 0x" + productId.ToString("X4"));
                    return false;
                }

                // Locate the col03 (LED/identity) control interface — by its &col03
                // path token, else by a 64-byte OUTPUT report. col03 can
                // enumerate a moment AFTER col01, so (mirroring the official SDK, which
                // opens it with a short retry) re-scan a few times before concluding it
                // is absent. Defensive length reads avoid a descriptor-query throw being
                // misclassified as an unexpected error.
                _displayDevice = devices.FirstOrDefault(d => d.DevicePath.Contains("col01"));
                _ledDevice = SelectCol03(devices);
                for (int attempt = 1; _ledDevice == null && attempt < COL03_FIND_ATTEMPTS; attempt++)
                {
                    Thread.Sleep(COL03_FIND_RETRY_MS);
                    devices = DeviceList.Local.GetHidDevices()
                        .Where(d => d.VendorID == FanatecWheelbase.FANATEC_VENDOR_ID && d.ProductID == productId)
                        .ToList();
                    _displayDevice = devices.FirstOrDefault(d => d.DevicePath.Contains("col01"));
                    _ledDevice = SelectCol03(devices);
                }

                if (_ledDevice == null)
                {
                    // Debug, not Warn: the wheelbase logs a single de-duped Warn for this;
                    // logging here every retry/poll would spam the log.
                    LastConnectStatus = TransportConnectStatus.NoCol03Interface;
                    Log.Debug(
                        "FanatecTransport: No col03 (64-byte) control interface found for PID 0x"
                        + productId.ToString("X4") + " after " + COL03_FIND_ATTEMPTS + " attempt(s)");
                    return false;
                }

                try
                {
                    _ledStream = _ledDevice.Open();
                }
                catch (Exception ex)
                {
                    // The col03 collection exists but we could not open it — this is
                    // the only failure that is genuine exclusive-access contention.
                    LastConnectStatus = TransportConnectStatus.Col03OpenFailed;
                    Log.Warn(
                        "FanatecTransport: col03 interface open failed (held by another process?): " + ex.Message);
                    return false;
                }

                Log.Info(string.Format(
                    "FanatecTransport: LED interface opened (MaxOutput={0})", SafeMaxOutput(_ledDevice)));

                // Open col01 via HidStream (interrupt OUT — confirmed working in PoC)
                if (_displayDevice != null)
                {
                    try
                    {
                        _displayStream = _displayDevice.Open();
                        Log.Info("FanatecTransport: Display interface (col01) opened via HidStream");
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("FanatecTransport: col01 HidStream failed: " + ex.Message);
                    }

                    // Also open raw handle as fallback
                    try
                    {
                        _displayHandle = CreateFile(
                            _displayDevice.DevicePath,
                            GENERIC_READ | GENERIC_WRITE,
                            FILE_SHARE_READ | FILE_SHARE_WRITE,
                            IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

                        if (_displayHandle.IsInvalid)
                        {
                            _displayHandle = null;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("FanatecTransport: col01 WriteFile handle failed: " + ex.Message);
                    }
                }

                try
                {
                    ProductName = _ledDevice.GetProductName();
                }
                catch
                {
                    ProductName = "Fanatec Device";
                }

                _connectedProductId = productId;
                _devicePath = _ledDevice.DevicePath;
                LastConnectStatus = TransportConnectStatus.Connected;
                StartCol03Reader();
                Log.Info("FanatecTransport: Connected to " + ProductName);
                return true;
            }
            catch (Exception ex)
            {
                LastConnectStatus = TransportConnectStatus.UnexpectedError;
                Log.Error("FanatecTransport: Connection error: " + ex.Message);
                return false;
            }
        }

        // col03 can enumerate slightly after col01; the official SDK opens it with a
        // short retry, so we re-scan a few times before declaring it absent.
        private const int COL03_FIND_ATTEMPTS = 3;
        private const int COL03_FIND_RETRY_MS = 10;

        // col03 control interface: the &col03 node, else a node with a 64-byte OUTPUT
        // report (col03 is the LED/FF 08 WRITE channel). A 64-byte INPUT alone is NOT
        // col03 — e.g. a console/PS4-mode gamepad collection (col01) has a 64-byte input
        // report; selecting it would open the wrong endpoint and fail every LED write.
        private static HidDevice SelectCol03(System.Collections.Generic.List<HidDevice> devices)
        {
            return devices.FirstOrDefault(d => d.DevicePath.Contains("col03"))
                ?? devices.FirstOrDefault(d => IsCol03ReportLength(SafeMaxOutput(d)));
        }

        private static bool IsCol03ReportLength(int len) => len == 64 || len == 65;
        private static int SafeMaxOutput(HidDevice d) { try { return d.GetMaxOutputReportLength(); } catch { return 0; } }
        private static int SafeMaxInput(HidDevice d) { try { return d.GetMaxInputReportLength(); } catch { return 0; } }

        // Failed writes are retried at frame rate by the LED/display drivers, so
        // a persistently failing stream would otherwise emit one Warn per frame.
        // Each path logs a failure message once and stays quiet while the same
        // message repeats; a successful write re-arms the logging.
        private string _lastLedWriteWarn;
        private string _lastDisplayWriteWarn;

        /// <summary>
        /// Sends a 64-byte report on the LED interface (col03).
        /// </summary>
        private bool SendLedReport(byte[] data)
        {
            // Recording stays outside the write's exception handler and never
            // throws, so tracing cannot change what this returns.
            var trace = HidTrace.Session;
            if (_ledStream == null)
            {
                trace?.Sent(TraceChannel.Col03, data, data?.Length ?? 0, TraceOutcome.Refused, "not connected",
                    instance: _instance);
                return false;
            }

            long started = trace == null ? 0 : TraceSession.Timestamp();
            Exception error = null;
            try
            {
                _ledStream.Write(data);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            // Sampled as soon as the call returns or throws, before the error
            // text or anything else is evaluated.
            long completed = trace == null ? 0 : TraceSession.Timestamp();
            trace?.Sent(TraceChannel.Col03, data, data?.Length ?? 0,
                error == null ? TraceOutcome.Delivered : TraceOutcome.Failed, error?.Message,
                started, _instance, TraceWritePath.Stream, completed: completed);

            if (error == null)
            {
                _lastLedWriteWarn = null;
                return true;
            }
            if (error.Message != _lastLedWriteWarn)
            {
                _lastLedWriteWarn = error.Message;
                Log.Warn(
                    "FanatecTransport: LED write error: " + error.Message + " (suppressing repeats)");
            }
            return false;
        }

        /// <summary>
        /// Sends an 8-byte report on the display interface (col01).
        /// Uses HidStream (interrupt OUT) as primary, WriteFile as fallback.
        /// </summary>
        private bool SendDisplayReport(byte[] data) => SendDisplayReport(data, this);

        /// <summary>
        /// The col01 send against <paramref name="sink"/>, so tests can drive
        /// both write paths. Each write call is its own trace event with its own
        /// outcome; recording stays outside the exception handler and never
        /// throws, so tracing cannot trigger the fallback or change the result.
        /// </summary>
        internal bool SendDisplayReport(byte[] data, ICol01Sink sink)
        {
            var trace = HidTrace.Session;
            if (data.Length != DISPLAY_REPORT_LENGTH)
            {
                trace?.Sent(TraceChannel.Col01, data, data.Length, TraceOutcome.Refused, "length " + data.Length,
                    instance: _instance);
                return false;
            }

            bool attempted = false;
            if (sink.HasStream)
            {
                attempted = true;
                long started = trace == null ? 0 : TraceSession.Timestamp();
                Exception error = null;
                try
                {
                    sink.WriteStream(data);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                long completed = trace == null ? 0 : TraceSession.Timestamp();
                trace?.Sent(TraceChannel.Col01, data, data.Length,
                    error == null ? TraceOutcome.Delivered : TraceOutcome.Failed, error?.Message,
                    started, _instance, TraceWritePath.Stream, completed: completed);

                if (error == null)
                {
                    _lastDisplayWriteWarn = null;
                    return true;
                }
                if (error.Message != _lastDisplayWriteWarn)
                {
                    _lastDisplayWriteWarn = error.Message;
                    Log.Warn(
                        "FanatecTransport: Display stream write failed: " + error.Message + " (suppressing repeats)");
                }
            }

            if (sink.HasHandle)
            {
                long started = trace == null ? 0 : TraceSession.Timestamp();
                bool ok = sink.WriteHandle(data, out uint written, out int win32Error);
                long completed = trace == null ? 0 : TraceSession.Timestamp();
                trace?.Sent(TraceChannel.Col01, data, data.Length,
                    ok ? TraceOutcome.Delivered : TraceOutcome.Failed, ok ? null : "WriteFile error " + win32Error,
                    started, _instance, TraceWritePath.WriteFile, (int)written, completed);
                return ok;
            }

            if (!attempted)
                trace?.Sent(TraceChannel.Col01, data, data.Length, TraceOutcome.Refused, "not connected",
                    instance: _instance);
            return false;
        }

        /// <summary>The two col01 write calls, as a seam for tests.</summary>
        internal interface ICol01Sink
        {
            bool HasStream { get; }

            /// <summary>Writes through HidSharp; throws on failure.</summary>
            void WriteStream(byte[] data);

            bool HasHandle { get; }

            /// <summary>Writes through WriteFile; on failure reports the Win32 error.</summary>
            bool WriteHandle(byte[] data, out uint written, out int win32Error);
        }

        bool ICol01Sink.HasStream => _displayStream != null;

        void ICol01Sink.WriteStream(byte[] data) => _displayStream.Write(data);

        bool ICol01Sink.HasHandle => _displayHandle != null && !_displayHandle.IsInvalid;

        bool ICol01Sink.WriteHandle(byte[] data, out uint written, out int win32Error)
        {
            bool ok = WriteFile(_displayHandle, data, (uint)data.Length, out written, IntPtr.Zero);
            win32Error = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }

        // ── IDeviceTransport implementation ──────────────────────────────

        bool IDeviceTransport.SendCol03(byte[] data)
        {
            lock (_writeLock)
            {
                return SendLedReport(data);
            }
        }

        IReportStream IDeviceTransport.IdentityReports => _identityReports;
        IReportStream IDeviceTransport.ItmReports => _itmReports;
        IReportStream IDeviceTransport.SrmReports => _srmReports;
        IReportStream IDeviceTransport.TuningReports => _tuningReports;

        // One queue set per connection, let go of only under _writeLock.
        object IConnectionIdentity.Connection => _col03Queues;

        // Stable per-family facade: delegates to the current session's queue,
        // or behaves as an empty closed stream while disconnected. Reads are
        // lock-free — single ownership per family is the concurrency model
        // (see IDeviceTransport docs).
        private sealed class FamilyStream : IStampedReportStream
        {
            private readonly FanatecTransport _owner;
            private readonly Col03Family _family;

            public FamilyStream(FanatecTransport owner, Col03Family family)
            {
                _owner = owner;
                _family = family;
            }

            public int TryRead(byte[] destination, int timeoutMs) => TryRead(destination, timeoutMs, out _);

            public int TryRead(byte[] destination, int timeoutMs, out long readAtMs)
            {
                readAtMs = 0;
                var queues = _owner._col03Queues;
                return queues == null ? -1 : queues.Get(_family).TryRead(destination, timeoutMs, out readAtMs);
            }

            public void Flush()
            {
                _owner._col03Queues?.Get(_family).Flush();
            }

            public IDisposable Tap(Action<byte[]> observer)
            {
                var queues = _owner._col03Queues;
                return queues == null ? (IDisposable)new NoopToken() : queues.Get(_family).Tap(observer);
            }

            private sealed class NoopToken : IDisposable
            {
                public void Dispose() { }
            }
        }

        /// <summary>
        /// Registers a non-consuming observer on col03 <c>FF 03</c> tuning reports when the
        /// col03 reader queue is live, or returns null when col03 isn't open.
        /// </summary>
        public IDisposable TapLiveTuningReports(Action<byte[]> observer)
        {
            if (observer == null) throw new ArgumentNullException(nameof(observer));
            lock (_writeLock)
            {
                var queues = _col03Queues;
                return queues == null || _col03Stopping || _col03ReaderFaulted
                    ? null
                    : queues.Get(Col03Family.Tuning).Tap(observer);
            }
        }

        // ── col01 input watches ────────────────────────────────────────────
        // Each watch reads the base's col01 input reports (buttons and axes, about 100 a
        // second) on a stream and thread of its own, so it takes nothing from ReadCol01.

        private readonly System.Collections.Generic.List<Col01Watch> _col01Watches =
            new System.Collections.Generic.List<Col01Watch>();   // under _writeLock

        /// <summary>
        /// Hands each col01 input report, report id first, to <paramref name="onReport"/> on a
        /// background thread until the watch is disposed or the base disconnects. Null when
        /// col01 isn't open.
        /// </summary>
        public Col01Watch WatchCol01Input(Action<byte[], int> onReport)
        {
            if (onReport == null) throw new ArgumentNullException(nameof(onReport));
            lock (_writeLock)
            {
                var device = _displayDevice;
                if (device == null || _displayStream == null)
                    return null;
                HidStream stream;
                try { stream = device.Open(); }
                catch { return null; }
                int len = SafeMaxInput(device);
                var watch = new Col01Watch(this, stream, onReport, len > 0 ? len : 34);
                try { watch.Start(); }
                catch
                {
                    watch.Close();
                    return null;
                }
                _col01Watches.Add(watch);
                return watch;
            }
        }

        /// <summary>
        /// Where HID Button <paramref name="buttonNumber"/> sits in the col01 input report, from
        /// its report descriptor; null when col01 isn't open or has no such button.
        /// </summary>
        public ButtonPlace? LocateCol01Button(int buttonNumber)
        {
            HidDevice device;
            lock (_writeLock)
                device = _displayDevice;
            if (device == null)
                return null;
            byte[] raw;
            try { raw = device.GetRawReportDescriptor(); }
            catch { return null; }
            return HidButtonLocator.Locate(raw, buttonNumber);
        }

        /// <summary>
        /// Where a byte-aligned 16-bit axis (<paramref name="usagePage"/>, <paramref name="usageId"/>)
        /// sits in the col01 input report, from its report descriptor; null when absent.
        /// </summary>
        public AxisPlace? LocateCol01Axis16(uint usagePage, uint usageId)
        {
            HidDevice device;
            lock (_writeLock)
                device = _displayDevice;
            if (device == null)
                return null;
            byte[] raw;
            try { raw = device.GetRawReportDescriptor(); }
            catch { return null; }
            return HidButtonLocator.LocateAxis16(raw, usagePage, usageId);
        }

        /// <summary>A running col01 input watch; see <see cref="WatchCol01Input"/>.</summary>
        public sealed class Col01Watch : IInputWatch
        {
            private readonly FanatecTransport _owner;
            private readonly HidStream _stream;
            private readonly Action<byte[], int> _onReport;
            private readonly int _length;
            private volatile bool _alive = true;

            internal Col01Watch(FanatecTransport owner, HidStream stream, Action<byte[], int> onReport, int length)
            {
                _owner = owner;
                _stream = stream;
                _onReport = onReport;
                _length = length;
            }

            /// <summary>False once the reads have stopped, for any reason.</summary>
            public bool IsAlive => _alive;

            internal void Start()
            {
                new Thread(Loop) { IsBackground = true, Name = "FanaBridge col01 watch" }.Start();
            }

            private void Loop()
            {
                var buf = new byte[_length];
                try { _stream.ReadTimeout = COL03_READER_TIMEOUT_MS; } catch { }
                try
                {
                    while (_alive)
                    {
                        int n;
                        try { n = _stream.Read(buf, 0, buf.Length); }
                        catch (TimeoutException) { continue; }
                        if (n <= 0)
                            break;
                        try { _onReport(buf, n); } catch { }
                    }
                }
                catch { }   // closed by Dispose or Disconnect, or the device went away
                finally { _alive = false; }
            }

            public void Dispose()
            {
                lock (_owner._writeLock)
                    _owner._col01Watches.Remove(this);
                Close();
            }

            // Closing the stream is what wakes a blocked read.
            internal void Close()
            {
                _alive = false;
                try { _stream.Close(); } catch { }
                try { _stream.Dispose(); } catch { }
            }
        }

        // ── col03 reader thread ────────────────────────────────────────────

        private void StartCol03Reader()
        {
            _col03Stopping = false;
            _col03ReaderFaulted = false;
            _col03Queues = new Col03QueueSet();

            var stream = _ledStream;
            var queues = _col03Queues;
            int bufLen = ((IDeviceTransport)this).Col03MaxInputReportLength;

            _col03Reader = new Thread(() => Col03ReadLoop(new HidStreamSource(stream), queues, bufLen))
            {
                IsBackground = true,
                Name = "FanaBridge col03 reader",
            };
            _col03Reader.Start();
        }

        /// <summary>
        /// The minimal read surface the col03 reader loop needs from the HID
        /// stream — seamed so the loop's retry/fault/teardown invariants (which
        /// otherwise exist only as comments) are unit-testable without hardware.
        /// </summary>
        internal interface ICol03Source
        {
            int Read(byte[] buffer, int offset, int count);
            int ReadTimeout { set; }
        }

        private sealed class HidStreamSource : ICol03Source
        {
            private readonly HidStream _stream;
            public HidStreamSource(HidStream stream) { _stream = stream; }
            public int Read(byte[] buffer, int offset, int count) => _stream.Read(buffer, offset, count);
            public int ReadTimeout { set { _stream.ReadTimeout = value; } }
        }

        // ── Reader-loop test hooks ─────────────────────────────────────────
        // The loop's invariants depend on instance state (_col03Stopping,
        // _col03ReaderFaulted, the _col03Queues session identity); these hooks
        // let tests arrange that state and run the loop synchronously.

        /// <summary>Test hook: installs a queue set as the current reader session.</summary>
        internal void BeginReaderSessionForTest(Col03QueueSet queues)
        {
            _col03Stopping = false;
            _col03ReaderFaulted = false;
            _col03Queues = queues;
        }

        /// <summary>Test hook: marks teardown in progress, as Disconnect does before disposing streams.</summary>
        internal void SignalStoppingForTest() => _col03Stopping = true;

        /// <summary>Test hook: whether the reader declared itself dead (drives IsConnected=false).</summary>
        internal bool ReaderFaultedForTest => _col03ReaderFaulted;

        internal void Col03ReadLoop(ICol03Source stream, Col03QueueSet queues, int bufLen)
        {
            var buf = new byte[bufLen];
            try { stream.ReadTimeout = COL03_READER_TIMEOUT_MS; } catch { }

            int consecutiveErrors = 0;
            while (true)
            {
                int n;
                long completed;
                try
                {
                    n = stream.Read(buf, 0, buf.Length);
                    completed = TraceSession.Timestamp();   // the read's completion, before anything else runs
                    consecutiveErrors = 0;
                }
                catch (TimeoutException)
                {
                    continue; // ~24 days idle; just park again
                }
                catch (Exception ex)
                {
                    // Intentional teardown: Disconnect sets the flag before
                    // disposing the stream (the dispose is what wakes us).
                    if (_col03Stopping) break;

                    // Transient read error with the device possibly still fine —
                    // retry before giving up, so one hiccup can't kill input for
                    // the whole session (the old per-call read self-healed).
                    if (++consecutiveErrors < COL03_READ_RETRY_MAX)
                    {
                        Thread.Sleep(COL03_READ_RETRY_DELAY_MS);
                        continue;
                    }

                    // Persistent failure. Mark the transport faulted so the
                    // ConnectionMonitor reconnects — but only if this thread is
                    // still the CURRENT session's reader (a stale thread from a
                    // torn-down session must not poison the new one).
                    if (ReferenceEquals(_col03Queues, queues))
                    {
                        _col03ReaderFaulted = true;
                        Log.Warn(
                            "FanatecTransport: col03 reader stopped after repeated read errors ("
                            + ex.GetType().Name + ": " + ex.Message + ") — flagging for reconnect");
                    }
                    break;
                }

                if (n > 0)
                {
                    HidTrace.Session?.Received(TraceChannel.Col03, buf, n, _instance, completed);
                    queues.Route(buf, n);
                }
            }

            queues.Close();
        }

        int IDeviceTransport.Col03MaxInputReportLength
        {
            get
            {
                if (_ledDevice == null) return 64;
                int len = SafeMaxInput(_ledDevice);
                return len > 0 ? len : 64;
            }
        }

        bool IDeviceTransport.SendCol01(byte[] data)
        {
            lock (_writeLock)
            {
                return SendDisplayReport(data);
            }
        }

        int IDeviceTransport.ReadCol01(byte[] buffer, int timeoutMs)
        {
            lock (_writeLock)
            {
                // col01 keeps the direct locked read (diagnostics-only today; a
                // pump would consume the gamepad axis stream for nothing).
                // Capture under the lock: Disconnect() nulls/disposes the stream
                // under the same lock, so a non-null local stays valid here.
                var stream = _displayStream;
                if (stream == null) return -1;
                return ReadCol01(buffer, timeoutMs, new HidStreamCol01(stream));
            }
        }

        /// <summary>
        /// The col01 read against <paramref name="stream"/>, so tests can drive
        /// it. The trace's completion time is sampled as soon as the read
        /// returns, before the timeout is restored.
        /// </summary>
        internal int ReadCol01(byte[] buffer, int timeoutMs, ICol01Source stream)
        {
            int saved = stream.ReadTimeout;
            int n;
            long completed;
            try
            {
                stream.ReadTimeout = timeoutMs;
                n = stream.Read(buffer, 0, buffer.Length);
                completed = TraceSession.Timestamp();
            }
            catch
            {
                return -1;
            }
            finally
            {
                try { stream.ReadTimeout = saved; } catch { }
            }
            if (n > 0) HidTrace.Session?.Received(TraceChannel.Col01, buffer, n, _instance, completed);
            return n;
        }

        /// <summary>The col01 read stream, as a seam for tests.</summary>
        internal interface ICol01Source
        {
            int Read(byte[] buffer, int offset, int count);
            int ReadTimeout { get; set; }
        }

        private sealed class HidStreamCol01 : ICol01Source
        {
            private readonly HidStream _stream;
            public HidStreamCol01(HidStream stream) { _stream = stream; }
            public int Read(byte[] buffer, int offset, int count) => _stream.Read(buffer, offset, count);
            public int ReadTimeout { get => _stream.ReadTimeout; set => _stream.ReadTimeout = value; }
        }

        int IDeviceTransport.Col01MaxInputReportLength
        {
            get
            {
                if (_displayDevice == null) return 34;
                int len = SafeMaxInput(_displayDevice);
                return len > 0 ? len : 34;
            }
        }

        IDisposable IDeviceTransport.BeginBatch()
        {
            Monitor.Enter(_writeLock);
            return new BatchToken(_writeLock);
        }

        private sealed class BatchToken : IDisposable
        {
            private readonly object _lock;
            private bool _released;

            public BatchToken(object @lock) { _lock = @lock; }

            public void Dispose()
            {
                if (!_released)
                {
                    _released = true;
                    Monitor.Exit(_lock);
                }
            }
        }

        // =====================================================================
        // LIFECYCLE
        // =====================================================================

        /// <summary>
        /// Closes all HID handles. Holds the write lock so teardown can't race
        /// an in-flight send (which captures its stream under the same lock).
        /// The col03 reader thread reads outside the lock by design: disposing
        /// the stream is HidSharp's sanctioned way to abort its blocked read
        /// (the close event wakes it with ObjectDisposedException).
        /// </summary>
        public void Disconnect()
        {
            // Wake any consumer blocked in an elicited stream read BEFORE taking
            // the write lock: an elicit holds the batch (= this lock) while it
            // waits, so closing the queues first is the only order that works —
            // the woken elicit returns -1, releases the batch, and we proceed.
            _col03Stopping = true;
            try { _col03Queues?.Close(); } catch { }

            bool wasOpen;
            lock (_writeLock)
            {
                wasOpen = _ledStream != null;
                foreach (var watch in _col01Watches)
                    watch.Close();
                _col01Watches.Clear();
                try { _displayStream?.Close(); } catch { }
                try { _displayStream?.Dispose(); } catch { }
                try { _ledStream?.Close(); } catch { }
                try { _ledStream?.Dispose(); } catch { }
                try { _displayHandle?.Close(); } catch { }
                try { _displayHandle?.Dispose(); } catch { }

                // Reader never takes _writeLock, so joining here can't deadlock.
                // Bounded wait: it's a background thread, a stuck join must not
                // hang teardown.
                try { _col03Reader?.Join(1000); } catch { }
                _col03Reader = null;
                _col03Queues = null;

                _displayStream = null;
                _ledStream = null;
                _displayHandle = null;
                _ledDevice = null;
                _displayDevice = null;
                _connectedProductId = 0;
                _devicePath = null;
                ProductName = null;

                // Re-arm the write-warning dedup: it suppresses repeats within one
                // connection session only — a new connection's first failure must
                // log even if its message matches the previous session's last one.
                _lastLedWriteWarn = null;
                _lastDisplayWriteWarn = null;
            }

            if (wasOpen)
                HidTrace.Session?.Mark("transport.disconnect", ("instance", _instance));
        }

        public void Dispose()
        {
            Disconnect();

            // Plugin teardown disposes the transport. When it is the trace's last
            // live transport, this asks the writer to write out what is recorded
            // and close the file; it does not wait for it.
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _traceRegistration?.TransportDisposed(_instance);
        }
    }
}
