using System;
using System.Collections.Generic;
using System.Linq;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Devices
{
    /// <summary>
    /// Represents a connected Fanatec wheelbase — the root of all communication.
    /// The PC only ever talks to the wheelbase; the attached wheel/hub and any
    /// button module are state the base reports, not independent connections.
    ///
    /// Owns the wheelbase's identity (base model) and its current attachment
    /// (wheel or hub, + optional module), read entirely over HID via the col03
    /// <c>FF 08</c> system report — no Fanatec driver/service and no
    /// SimHub.FanatecManaged.dll. The identity DECODE is transport-agnostic (it
    /// parses whatever FF 08 frame it is handed), but discovery and connection are
    /// currently scoped to the Fanatec VID (0x0EB7) in <see cref="FanatecTransport"/>,
    /// so a base enumerating under a different VID (e.g. an SRM kit on its own VID)
    /// is not yet connected here.
    ///
    /// This is the natural home for wheelbase-native capabilities (e.g. a CSL
    /// Elite base's own rev LEDs) and the seam for compositional capability
    /// resolution (base ⊕ wheel/hub ⊕ module) — see <see cref="ResolveCapabilities"/>.
    /// It is also instantiable per base, so supporting multiple wheelbases later
    /// is a matter of holding a collection rather than unwinding singletons.
    /// </summary>
    // ARCHITECTURE: this class is base-specific — it directly owns the FF 08
    // exchange + the base/wheel/module model. The future device model SPLITS it
    // (a generic Device/manager holding a transport + a bound per-class driver
    // carrying the FF 08 logic), it does not simply rename. See the device-
    // architecture direction note (Connection / IIdentitySource / Device).
    public class FanatecWheelbase : IDisposable, IWheelbaseConnection
    {
        public const ushort FANATEC_VENDOR_ID = 0x0EB7;

        // The wheelbase OWNS its HID transport (col01 + col03 I/O). Identity is
        // read through it, and encoders reach it via Transport.
        private readonly IConnectableTransport _transport;
        private readonly IHidBusEnumerator _bus;
        private readonly Func<long> _nowMs;
        private bool _disposed;

        public FanatecWheelbase()
            : this(new FanatecTransport(), new HidSharpBusEnumerator(), null)
        {
        }

        /// <summary>
        /// Test seam: the identity state machine (drain → settle → commit, SRM
        /// precedence, disconnect reset) runs against these injected dependencies.
        /// Production uses the parameterless constructor.
        /// </summary>
        internal FanatecWheelbase(IConnectableTransport transport, IHidBusEnumerator bus, Func<long> nowMs)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _bus = bus ?? throw new ArgumentNullException(nameof(bus));
            _nowMs = nowMs ?? DefaultClock();
            _ingest = OnDrainReading;
            _ingestSrm = OnDrainSrm;
        }

        private static Func<long> DefaultClock()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            return () => sw.ElapsedMilliseconds;
        }

        /// <summary>The wheelbase's HID transport — used by LED/display/tuning encoders.</summary>
        public IDeviceTransport Transport => _transport;

        // ── Identity acquisition (enable-once, then listen) ────────────────
        // The base PUSHES the FF 08 system report on every attachment change after
        // a single enable, and is silent otherwise. We enable + read once on
        // connect, then UpdateIdentity drains pushed reports via the reader — no
        // polling. A changed reading is held by the settler until it goes quiet
        // (riding out the firmware's transient reconnect flap), then committed.
        private const int IdentitySettleMs = 200;
        private const int IdentityReEnableMs = 10000;   // keep the push subscription alive

        private readonly SystemReportReader _reportReader = new SystemReportReader();
        private readonly SrmConverterIdentity _srmReader = new SrmConverterIdentity();
        // Converter identity: while unidentified we ping the SRM DE FA channel (harmless — a genuine
        // base does not answer). Its 0xDD reply arrives on the transport's SRM stream into _ingestSrm.
        private const int SrmQueryMs = 1000;              // re-ping cadence while unidentified
        private long _lastSrmQueryMs;
        private SrmConverterIdentity.Result? _pendingSrm;  // a 0xDD reply seen in the drain, committed after it
        private readonly IdentitySettler _settler = new IdentitySettler(IdentitySettleMs);
        private readonly Action<SystemReportReader.Reading> _ingest;
        private readonly Action<byte[]> _ingestSrm;
        private long _lastEnableMs;
        private long _drainNow;

        // ── ITM subscription reports (col03-IN FF 05 pushes) ──────────────
        // The firmware pushes these on ITM page changes; they tell the host which
        // params to display at which handles. Buffered here during the identity
        // drain and consumed by the ITM display driver each frame.
        private readonly object _itmLock = new object();
        // Held while reports move from the transport's ITM queue into the buffer
        // below, and while both are emptied, so a report is never between the two
        // when DiscardItmReports empties them. Taken before _itmLock, never after.
        private readonly object _itmIntakeLock = new object();
        // Each report with when it was read off the device, on ReportClock.
        private readonly List<KeyValuePair<byte[], long>> _itmReports = new List<KeyValuePair<byte[], long>>();
        private const int ItmReportBufferCap = 32;
        private bool _itmDropWarned;

        // Most recent drained reading; decoded into a new snapshot on commit.
        private SystemReportReader.Reading _lastReading;

        // Leaf lock guarding read-previous, pure in-memory resolution, and
        // publication of _snapshot, plus swapping the immutable _profileOverrides map.
        // Never held across I/O, logging, events, callbacks, or any other lock.
        private readonly object _stateLock = new object();
        private volatile WheelbaseSnapshot _snapshot = WheelbaseSnapshot.Empty;

        private static readonly IReadOnlyDictionary<string, string> EmptyOverrides =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Immutable copy-on-write map of profile overrides (matchKey -> overrideKey).
        // Swapped whole under _stateLock; never mutated in place.
        private IReadOnlyDictionary<string, string> _profileOverrides = EmptyOverrides;

        // ── Connection state ─────────────────────────────────────────────

        /// <summary>
        /// Whether the wheelbase's HID transport is healthy (streams open and reader
        /// thread alive). Stays backed by the transport rather than the snapshot so
        /// <see cref="ConnectionMonitor"/> detects a faulted stream immediately.
        /// </summary>
        public bool IsConnected => _transport.IsConnected;

        /// <summary>Whether the wheelbase's HID device is still present on the bus.</summary>
        public bool IsDevicePresent => _transport.IsDevicePresent;

        /// <summary>
        /// Immutable snapshot of the published connection state, committed
        /// wheelbase/attachment identity, stability flag, and resolved capabilities.
        /// Cross-thread readers that inspect more than one field should capture this
        /// once per decision.
        /// </summary>
        public WheelbaseSnapshot Snapshot => _snapshot;

        /// <summary>The USB product ID of the connected wheelbase, or 0 if not connected.</summary>
        public int ConnectedProductId => _snapshot.ProductId;

        /// <summary>
        /// Where on this PC the connected base is plugged in, as the operating
        /// system names it, or null when disconnected or when the transport
        /// cannot say. For telling one connection's base from another's; it is
        /// never logged or recorded.
        /// </summary>
        public string DevicePath => (_transport as IDeviceLocation)?.DevicePath;

        /// <summary>Product name from the HID descriptor of the connected device.</summary>
        public string ProductName => _snapshot.ProductName;

        // ── Wheelbase identity ───────────────────────────────────────────

        /// <summary>Raw BaseType byte from the FF 08 report (byte 0x02).</summary>
        public byte BaseType => _snapshot.BaseType;

        /// <summary>FanaBridge wheelbase code (e.g. "CSDDPlus"), or null if unrecognized.</summary>
        public string BaseCode => _snapshot.BaseCode;

        // ── Attachment (wheel or hub) identity ───────────────────────────

        /// <summary>Whether a wheel or hub is currently attached.</summary>
        public bool WheelDetected => _snapshot.WheelDetected;

        /// <summary>
        /// Stable profile-match code for the attached wheel/hub (e.g. "PSWBMW",
        /// "PHUB"), or null when nothing is attached / the wire code is unrecognized.
        /// </summary>
        public string WheelCode => _snapshot.WheelCode;

        /// <summary>
        /// Raw attachment wire code (FF 08 byte 0x18) — the deepest, firmware-defined
        /// identifier. 0 when nothing is attached.
        /// </summary>
        public byte WheelWireCode => _snapshot.WheelWireCode;

        /// <summary>Whether the attachment is a hub (accepts a button module).</summary>
        public bool IsHub => _snapshot.IsHub;

        /// <summary>
        /// FanaBridge button-module code ("PBME"/"PBMR"), or null when none. A module
        /// not in the decode table has a placeholder code
        /// (<see cref="FanatecIdentity.IsUnknownModule"/>).
        /// </summary>
        public string ModuleCode => _snapshot.ModuleCode;

        /// <summary>
        /// Raw module wire byte (FF 08 byte 0x1F) — the deepest module identifier.
        /// 0 when no module.
        /// </summary>
        public byte ModuleWireCode => _snapshot.ModuleWireCode;

        /// <summary>
        /// Whether the connected device is an SRM Conversion Kit (a wheel-side base impersonator),
        /// identified via its <c>DE FA</c> channel rather than <c>FF 08</c>. Its wheel is hard-wired,
        /// so this identity is fixed for the connection. False for a genuine Fanatec base.
        /// </summary>
        public bool IsSrmConverter => _snapshot.IsSrmConverter;

        /// <summary>SRM Conversion Kit firmware (e.g. "6.12") when <see cref="IsSrmConverter"/>, else null.</summary>
        public string SrmKitFirmware => _snapshot.SrmKitFirmware;

        /// <summary>Resolved capability profile for the current wheel + module combination.</summary>
        public WheelCapabilities CurrentCapabilities => _snapshot.Capabilities;

        /// <summary>
        /// Whether a wheel/hub is identified (attached AND recognized, not just transitional).
        /// </summary>
        public bool WheelIdentified => _snapshot.WheelIdentified;

        /// <summary>
        /// Whether the attachment identity is settled (not mid-transition). False
        /// while a changed reading is still settling — consumers should treat the
        /// device as not-yet-connected and suppress output during that window.
        /// </summary>
        public bool IdentityStable => _snapshot.IdentityStable;

        /// <summary>
        /// Whether the base's FF 08 identity has been read since connecting. False
        /// in the brief window between the HID transport opening and the first
        /// identity commit — connected but not yet identified. Derived from
        /// <see cref="BaseType"/> (0 until the first commit, reset to 0 on
        /// disconnect), so there is no separate flag to keep in sync.
        /// </summary>
        public bool HasIdentity => _snapshot.HasIdentity;

        /// <summary>
        /// Display name for the current wheel/hub: the matched profile's name, else
        /// the FanaBridge code (or an EXT_INFO / unknown marker for unmapped bytes).
        /// </summary>
        public string DisplayName => _snapshot.DisplayName;

        // ── Friendly display names (UI only) ──────────────────────────────

        /// <summary>Friendly wheelbase name (e.g. "ClubSport DD+"), or null if unrecognized.</summary>
        public string BaseFriendlyName => _snapshot.BaseFriendlyName;

        /// <summary>Friendly attached wheel/hub name (e.g. "Podium Hub"), or null if unrecognized.</summary>
        public string AttachmentFriendlyName => _snapshot.AttachmentFriendlyName;

        /// <summary>Friendly button-module name (e.g. "Button Module Rally"), or null when none/unrecognized.</summary>
        public string ModuleFriendlyName => _snapshot.ModuleFriendlyName;

        // ── Diagnostics ──────────────────────────────────────────────────

        /// <summary>
        /// The full bytes of the most recently drained FF 08 system report (a
        /// private copy), or null if none has been received. Updated on every
        /// reading — not just committed changes — so a capture taken on a
        /// sitting-still unrecognized wheel still reflects the live frame.
        /// </summary>
        public byte[] LastRawReport
        {
            get => _lastRawReport;
            private set => _lastRawReport = value;
        }
        private volatile byte[] _lastRawReport;

        /// <summary>
        /// Why the most recent connect attempt failed (no Fanatec device, no col03
        /// interface, HID open failure, …), or null after a successful connect.
        /// Surfaced so a "device not detected" regression is diagnosable without
        /// opening the SimHub log.
        /// </summary>
        public string LastConnectError
        {
            get => _lastConnectError;
            private set => _lastConnectError = value;
        }
        private volatile string _lastConnectError;

        // De-dupes connect-failure logging: ConnectionMonitor retries every few seconds,
        // so a given failure is logged once (until it changes or a connect succeeds),
        // while LastConnectError is still updated every attempt for the live UI/status.
        private string _lastLoggedConnectError;

        // ── Events ───────────────────────────────────────────────────────

        /// <summary>
        /// Fired after an identity commit (FF 08 or SRM) that changed the attachment,
        /// or after <see cref="RefreshCapabilities"/>. Raised after the state lock is
        /// released and carries no state — handlers read <see cref="Snapshot"/>.
        /// </summary>
        public event Action WheelChanged;

        /// <summary>
        /// Monotonic count of committed identity changes (FF 08 settles and SRM converter
        /// identification) — a poll-friendly change signal for per-frame consumers (e.g. the
        /// ITM lifecycle treats every wheel change as a cold start) that must not hold event
        /// subscriptions across plugin generations (see issue #37). Deliberately NOT bumped
        /// by <see cref="RefreshCapabilities"/>: a profile-store re-resolution fires
        /// <see cref="WheelChanged"/> too, but the physical attachment (and thus the display
        /// state) is unchanged — treating it as a hot-swap would cold-restart the ITM display
        /// because the user saved an unrelated settings override.
        /// </summary>
        public int WheelChangeCount => _snapshot.WheelChangeCount;

        // ── Configuration ────────────────────────────────────────────────

        /// <summary>
        /// Replaces the profile-override map used by capability resolution.
        /// Copies the supplied entries into a private case-insensitive dictionary
        /// outside the state lock and swaps the reference under it, so no caller
        /// can mutate the map that resolution reads. Safe to call with no wheel
        /// attached or while disconnected: the next commit will honour it.
        /// </summary>
        public void SetProfileOverrides(IReadOnlyDictionary<string, string> overrides)
        {
            IReadOnlyDictionary<string, string> snapshot;
            if (overrides == null || overrides.Count == 0)
            {
                snapshot = EmptyOverrides;
            }
            else
            {
                var copy = new Dictionary<string, string>(overrides.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in overrides)
                {
                    if (!string.IsNullOrEmpty(kv.Key))
                        copy[kv.Key] = kv.Value;
                }
                snapshot = copy.Count == 0 ? EmptyOverrides : copy;
            }

            lock (_stateLock)
                _profileOverrides = snapshot;
        }

        // ── Discovery ────────────────────────────────────────────────────

        /// <summary>
        /// Scans the HID bus for a Fanatec wheelbase (a device exposing the
        /// 64-byte col03 interface) and records its PID + name.
        /// </summary>
        public bool AutoConnect()
        {
            if (_disposed) return false;
            Disconnect();

            try
            {
                var fanatecDevices = _bus.GetDevices(FANATEC_VENDOR_ID);

                if (fanatecDevices.Count == 0)
                    return FailConnect("No Fanatec devices (VID 0x0EB7) found on the HID bus.");

                // The wheelbase is the device that exposes the col03 (64-byte)
                // control interface; accessories (pedals, etc.) do not.
                int basePid = PickBasePid(fanatecDevices);
                if (basePid == 0)
                    return FailConnect("Fanatec device(s) present, but no col03 (64-byte) interface found.");

                return Adopt(basePid, fanatecDevices);
            }
            catch (Exception ex)
            {
                Log.Error("FanatecWheelbase: AutoConnect error: " + ex.Message);
                LastConnectError = "AutoConnect error: " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Connects to a specific product ID. Use this when the user has
        /// overridden auto-detection in settings.
        /// </summary>
        public bool Connect(int productId)
        {
            if (_disposed) return false;
            Disconnect();

            try
            {
                return Adopt(productId, _bus.GetDevices(FANATEC_VENDOR_ID));
            }
            catch (Exception ex)
            {
                Log.Error("FanatecWheelbase: Connect error: " + ex.Message);
                LastConnectError = "Connect error: " + ex.Message;
                return false;
            }
        }

        private bool Adopt(int productId, IReadOnlyList<HidDeviceInfo> fanatecDevices)
        {
            var device = fanatecDevices.FirstOrDefault(d => d.ProductId == productId);
            string productName = device?.ProductName ?? "Fanatec Device";

            // Open the HID transport for this base — identity + all I/O flow through it.
            if (!_transport.Connect(productId))
                return FailConnect(DescribeConnectFailure(_transport.LastConnectStatus, productName, productId));

            LastConnectError = null;          // connected successfully
            _lastLoggedConnectError = null;   // re-arm failure logging for the next drop

            Log.Info(string.Format(
                "FanatecWheelbase: {0} (PID 0x{1:X4})", productName, productId));

            // Enable the system report (turns on the firmware's push-on-change) and
            // read the initial identity once. From here on UpdateIdentity only
            // listens for pushes — no triggering.
            try
            {
                long connectNow = _nowMs();
                _lastEnableMs = connectNow;
                _lastSrmQueryMs = connectNow - SrmQueryMs;   // allow an immediate SRM ping if FF 08 is silent
                _pendingSrm = null;
                if (_reportReader.ReadInitial(_transport, out var reading))
                    IngestReading(reading, connectNow);
                // If FF 08 was silent this might be an SRM kit (or a slow genuine base). No probe here:
                // UpdateIdentity keeps reading FF 08 and pings DE FA while unidentified; whichever wins.
            }
            catch (Exception ex)
            {
                Log.Warn("FanatecWheelbase: Initial identity read failed: " + ex.Message);
            }

            // Publish the connected snapshot with stability from the settler: if ReadInitial
            // offered a reading, IdentityStable is already false until that reading settles.
            bool initialStable = _settler.IsStable;
            PublishSnapshot(
                (previous, _) => WheelbaseSnapshot.CreateConnected(
                    wheelChangeCount: previous.WheelChangeCount,
                    productId: productId,
                    productName: productName,
                    identityStable: initialStable),
                out _);
            return true;
        }

        // Pick the wheelbase PID: prefer a Fanatec device exposing a 64-byte report.
        // Deliberately looser than the transport's col03 check (which requires a 64-byte
        // OUTPUT): matching a 64-byte INPUT too lets an input-only base still be adopted,
        // so the transport can report NoCol03Interface rather than the base vanishing here.
        internal static int PickBasePid(IReadOnlyList<HidDeviceInfo> devices)
        {
            foreach (var d in devices)
            {
                // -1 means the descriptor query threw on a busy handle — treat
                // as unknown, not as a mismatch, and keep scanning.
                if (d.MaxOutputReportLength >= 64 || d.MaxInputReportLength >= 64)
                    return d.ProductId;
            }
            return devices.Select(d => d.ProductId).FirstOrDefault();
        }

        // Records the connect-failure reason for the live UI/status, logging it only when
        // it changes — ConnectionMonitor retries every few seconds, so logging every
        // attempt would spam identical lines.
        private bool FailConnect(string message)
        {
            LastConnectError = message;
            if (!string.Equals(message, _lastLoggedConnectError, StringComparison.Ordinal))
            {
                Log.Warn("FanatecWheelbase: " + message);
                _lastLoggedConnectError = message;
            }
            return false;
        }

        // Maps the transport's categorised connect outcome to a concise reason (used for
        // both the UI status line and the de-duped log). Only Col03OpenFailed is genuine
        // exclusive-access contention.
        internal static string DescribeConnectFailure(
            FanatecTransport.TransportConnectStatus status, string productName, int productId)
        {
            switch (status)
            {
                case FanatecTransport.TransportConnectStatus.NoDeviceForPid:
                    return string.Format("No HID device for {0} (PID 0x{1:X4}) — powered off, unplugged, or mode change.",
                        productName, productId);
                case FanatecTransport.TransportConnectStatus.NoCol03Interface:
                    return string.Format("No col03 (64-byte) interface for {0} (PID 0x{1:X4}) — console mode or no col03 wheel; set PC mode (red LED).",
                        productName, productId);
                case FanatecTransport.TransportConnectStatus.Col03OpenFailed:
                    return string.Format("col03 interface for {0} (PID 0x{1:X4}) held by another process (Fanatec app / another sim?).",
                        productName, productId);
                default:
                    return string.Format("HID open failed for {0} (PID 0x{1:X4}).", productName, productId);
            }
        }

        // ── Identity ──────────────────────────────────────────────────────

        /// <summary>
        /// Drains pushed FF 08 system reports and advances the settle timer. Called
        /// each frame by <see cref="ConnectionMonitor"/>. The base pushes on every
        /// attachment change (no polling); a changed reading is committed only once
        /// it has settled. Returns true when a new identity was committed this call.
        /// </summary>
        public bool UpdateIdentity()
        {
            if (!IsConnected)
                return false;

            // An SRM converter's identity is a fixed one-shot — nothing to drain or re-settle once
            // committed. Genuine bases fall through to the unchanged FF 08 path.
            if (IsSrmConverter)
                return false;

            long now = _nowMs();

            // Keep the push-on-change subscription alive (the enable can lapse).
            if (now - _lastEnableMs >= IdentityReEnableMs)
            {
                _lastEnableMs = now;
                try { _reportReader.Enable(_transport); }
                catch { /* transient; the next tick retries */ }
            }

            // Drain this device's three input streams (the transport's reader thread
            // routes frames by signature). Lock-free: the wheelbase is the single
            // owner of all three, and reads never touch the write lock.
            _drainNow = now;
            _reportReader.DrainIdentity(_transport, _ingest);
            lock (_itmIntakeLock)
                DrainItmFamily(Transport.ItmReports);
            DrainFamily(Transport.SrmReports, _ingestSrm);

            // Commit a converter identity the drain routed to us — outside the drain,
            // so WheelChanged isn't raised mid-drain.
            if (_pendingSrm.HasValue)
            {
                var srm = _pendingSrm.Value;
                _pendingSrm = null;
                CommitSrmIdentity(srm);
            }

            bool changed = false;
            if (!_snapshot.IsSrmConverter)
            {
                bool settledChanged = _settler.Tick(now, out _, out _);
                if (!_settler.IsStable)
                {
                    PublishSettleStarted();
                }
                else if (settledChanged)
                {
                    changed = CommitIdentity();
                }
                else if (!_snapshot.IdentityStable)
                {
                    PublishSettleEndedUnchanged();
                }
            }

            // Still unidentified and idle? Ping the DE FA channel (harmless to a genuine base). Any 0xDD
            // reply is picked up by the next drain. Gated on the CONNECTION being unidentified
            // (!HasIdentity), not on the wheel: once FF 08 has answered, the base has proven it is
            // not a converter kit for the life of this connection — a later rim pull makes
            // WheelDetected false again, but must NOT re-arm the ping loop. (Besides being
            // pointless, the query's report-id-0x00 frame is rejected by some bases' HID driver,
            // so re-armed pings logged a write warning every second until a wheel came back.)
            var snap = _snapshot;
            if (!snap.WheelDetected && !snap.HasIdentity && snap.IdentityStable && now - _lastSrmQueryMs >= SrmQueryMs)
            {
                _lastSrmQueryMs = now;
                try { _srmReader.SendQuery(_transport); }
                catch { /* transient */ }
            }

            return changed;
        }

        // Bounded, non-blocking drain of one raw-frame stream (ITM / SRM). Each
        // frame is copied before the handler runs — handlers retain the bytes.
        private const int FamilyDrainMaxReports = 16;
        private byte[] _familyDrainBuf;

        private void DrainFamily(IReportStream stream, Action<byte[]> handler)
        {
            int bufLen = Transport.Col03MaxInputReportLength;
            if (bufLen < 64) bufLen = 64;
            if (_familyDrainBuf == null || _familyDrainBuf.Length < bufLen)
                _familyDrainBuf = new byte[bufLen];

            for (int i = 0; i < FamilyDrainMaxReports; i++)
            {
                int n = stream.TryRead(_familyDrainBuf, 0);
                if (n <= 0) break;

                var copy = new byte[n];
                Array.Copy(_familyDrainBuf, copy, n);
                handler(copy);
            }
        }

        // Drain callback: record the reading and offer it to the settler. _drainNow
        // carries the current clock so the cached delegate needs no per-frame closure.
        private void OnDrainReading(SystemReportReader.Reading r) => IngestReading(r, _drainNow);

        // Drain callback for a 0xDD frame: decode + stash; UpdateIdentity commits it after the drain.
        // The guards keep "FF 08 wins if it answered" true even for 0xDD replies we didn't
        // elicit — the diagnostics probe sends DE FA on demand, and its reply must not
        // overwrite an identity the FF 08 path already committed (a read-only diagnostics run
        // must never mutate runtime identity). HasIdentity (not just WheelDetected) closes the
        // rim-pulled window: an identified base with no wheel attached is still a genuine base,
        // and a diagnostics run in that state must not convert it into an SRM kit.
        private void OnDrainSrm(byte[] frame)
        {
            var snap = _snapshot;
            if (snap.WheelDetected || snap.HasIdentity || _pendingSrm.HasValue)
                return;
            if (SrmConverterIdentity.TryDecodeFrame(frame, frame.Length, out var srm))
                _pendingSrm = srm;
        }

        // Like DrainFamily, keeping when each report was read. A stream that can't tell is
        // taken to have read it now.
        private void DrainItmFamily(IReportStream stream)
        {
            int bufLen = Transport.Col03MaxInputReportLength;
            if (bufLen < 64) bufLen = 64;
            if (_familyDrainBuf == null || _familyDrainBuf.Length < bufLen)
                _familyDrainBuf = new byte[bufLen];
            var stamped = stream as IStampedReportStream;

            for (int i = 0; i < FamilyDrainMaxReports; i++)
            {
                long readAt = 0;
                int n = stamped != null
                    ? stamped.TryRead(_familyDrainBuf, 0, out readAt)
                    : stream.TryRead(_familyDrainBuf, 0);
                if (n <= 0) break;
                if (stamped == null) readAt = ReportClock.NowMs;

                var copy = new byte[n];
                Array.Copy(_familyDrainBuf, copy, n);
                BufferItmReport(copy, readAt);
            }
        }

        // Buffers an ITM subscription report for the ITM driver.
        private void BufferItmReport(byte[] report, long readAtMs)
        {
            bool warnDrop = false;
            lock (_itmLock)
            {
                // Bound the buffer so a consumer that stalls (e.g. during the setup wizard)
                // can't grow it without limit. Evict the OLDEST when full — only the latest
                // subscription state matters, so keeping the newest reports is what the
                // driver needs. Warn once (outside the lock) so a stall is diagnosable.
                if (_itmReports.Count >= ItmReportBufferCap)
                {
                    _itmReports.RemoveAt(0);
                    if (!_itmDropWarned)
                    {
                        _itmDropWarned = true;
                        warnDrop = true;
                    }
                }
                _itmReports.Add(new KeyValuePair<byte[], long>(report, readAtMs));
            }

            if (warnDrop)
            {
                Log.Warn(
                    "FanatecWheelbase: ITM subscription buffer full (" + ItmReportBufferCap +
                    ") — dropping oldest reports; is the ITM driver draining?");
            }
        }

        /// <summary>
        /// Passes each ITM subscription report the firmware has pushed since the last
        /// call to <paramref name="handler"/>, then clears the buffer. Called each frame
        /// by the ITM display driver so it can follow the wheel's current page.
        /// </summary>
        public void DrainItmReports(Action<byte[]> handler)
        {
            if (handler == null) return;
            var batch = TakeItmReports();
            if (batch != null)
                foreach (var r in batch)
                    handler(r.Key);
        }

        /// <summary>
        /// As <see cref="DrainItmReports(Action{byte[]})"/>, also giving when each report was
        /// read off the device, on <see cref="ReportClock"/>.
        /// </summary>
        public void DrainItmReports(Action<byte[], long> handler)
        {
            if (handler == null) return;
            var batch = TakeItmReports();
            if (batch != null)
                foreach (var r in batch)
                    handler(r.Key, r.Value);
        }

        /// <summary>
        /// Drops every ITM report the base has sent that nobody has taken yet:
        /// the ones buffered here, and the ones still in the transport's own
        /// queue, which the next <see cref="UpdateIdentity"/> would otherwise
        /// buffer. For when the display changes hands: a reply to the previous
        /// owner's traffic must not be read as an answer to the next owner's.
        /// Safe from any thread.
        /// </summary>
        public void DiscardItmReports()
        {
            lock (_itmIntakeLock)
            {
                try { Transport.ItmReports.Flush(); }
                catch { /* a stream that is closing has nothing left to drop */ }
                lock (_itmLock)
                    _itmReports.Clear();
            }
        }

        // The buffered ITM reports, emptying the buffer; null when there are none.
        private KeyValuePair<byte[], long>[] TakeItmReports()
        {
            lock (_itmLock)
            {
                if (_itmReports.Count == 0) return null;
                var batch = _itmReports.ToArray();
                _itmReports.Clear();
                return batch;
            }
        }

        private void IngestReading(SystemReportReader.Reading r, long now)
        {
            _lastReading = r;
            LastRawReport = r.Raw;   // retain per-reading, even before/without a settled commit
            byte effModule = FanatecIdentity.IsHub(r.Wire) ? r.ModRaw : (byte)0;
            _settler.Offer(r.Wire, effModule, now);
        }

        private delegate WheelbaseSnapshot SnapshotTransition(
            WheelbaseSnapshot previous,
            IReadOnlyDictionary<string, string> overrides);

        /// <summary>
        /// Single publish entry point for <see cref="_snapshot"/>: acquires the
        /// leaf <see cref="_stateLock"/>, hands the previous snapshot and the
        /// immutable override map to <paramref name="transition"/>, and stores
        /// the returned snapshot when it differs from <c>previous</c>.
        /// </summary>
        private bool PublishSnapshot(SnapshotTransition transition, out WheelbaseSnapshot published)
        {
            lock (_stateLock)
            {
                var previous = _snapshot;
                var next = transition(previous, _profileOverrides);
                if (ReferenceEquals(next, previous))
                {
                    published = previous;
                    return false;
                }

                _snapshot = next;
                published = next;
                return true;
            }
        }

        private void PublishSettleStarted()
        {
            if (!_snapshot.IdentityStable)
                return;

            PublishSnapshot(
                (previous, _) => (!previous.Connected || previous.IsSrmConverter || !previous.IdentityStable)
                    ? previous
                    : previous.WithIdentityStable(false),
                out _);
        }

        // End a settle window that reverted to the previously committed identity:
        // restore stability under _stateLock while carrying previous.Capabilities
        // forward, without bumping WheelChangeCount, clearing ITM reports, or
        // raising WheelChanged.
        private void PublishSettleEndedUnchanged()
        {
            PublishSnapshot(
                (previous, _) => (!previous.Connected || previous.IsSrmConverter || previous.IdentityStable)
                    ? previous
                    : previous.WithIdentityStable(true),
                out _);
        }

        // Commit the latest (settled) reading together with its resolved capabilities
        // in one immutable snapshot under _stateLock.
        private bool CommitIdentity()
        {
            byte wire = _lastReading.Wire;
            bool isHub = FanatecIdentity.IsHub(wire);
            bool wheelDetected = wire != 0;
            string wheelCode = FanatecIdentity.DecodeCode(wire);
            string moduleCode = isHub ? FanatecIdentity.DecodeModule(_lastReading.ModRaw) : null;
            byte moduleWireCode = isHub ? _lastReading.ModRaw : (byte)0;   // 0x1F is only meaningful on a hub
            byte baseType = _lastReading.BaseType;
            string baseCode = FanatecIdentity.DecodeBaseCode(baseType);

            // Ensure profiles are loaded before taking the leaf state lock so
            // resolution under _stateLock is pure in-memory.
            WheelProfileStore.EnsureLoaded();

            // An identity change invalidates any buffered ITM subscription reports: they
            // were pushed by the PREVIOUS attachment, and feeding them to the restarted
            // ITM lifecycle could falsely confirm the new wheel's bring-up against the
            // old wheel's page. Clear before publishing (never nesting _itmLock and _stateLock).
            lock (_itmLock)
                _itmReports.Clear();

            ResolutionOutcome resolution = default;
            if (!PublishSnapshot((previous, overrides) =>
            {
                if (!previous.Connected)
                    return previous;

                resolution = ResolveCapabilities(overrides, wheelDetected, wheelCode, moduleCode);
                return new WheelbaseSnapshot(
                    connected: true,
                    productId: previous.ProductId,
                    productName: previous.ProductName,
                    wheelChangeCount: previous.WheelChangeCount + 1,
                    identityStable: true,
                    baseType: baseType,
                    baseCode: baseCode,
                    wheelDetected: wheelDetected,
                    wheelCode: wheelCode,
                    wheelWireCode: wire,
                    isHub: isHub,
                    moduleCode: moduleCode,
                    moduleWireCode: moduleWireCode,
                    isSrmConverter: false,
                    srmKitFirmware: null,
                    capabilities: resolution.Capabilities);
            }, out var published))
            {
                return false;
            }

            LogIgnoredOverride(resolution);
            if (published.WheelDetected)
                LogCapabilities("Wheel changed", published, resolution.OverrideId);

            WheelChanged?.Invoke();
            return true;
        }

        // Commit a fixed SRM converter identity from the DE FA channel (a one-shot — no settler). Rim +
        // module come from DE FA, not FF 08; BaseType stays 0 (the emulated base is not a real model).
        private void CommitSrmIdentity(SrmConverterIdentity.Result srm)
        {
            byte wire = srm.WheelId;
            bool isHub = FanatecIdentity.IsHub(wire);
            bool wheelDetected = wire != 0;
            string wheelCode = srm.WheelCode;                      // SRM map (handles 0x17); null when unknown id
            string moduleCode = isHub ? srm.ModuleCode : null;     // module only meaningful on a hub
            byte moduleWireCode = isHub ? srm.ModuleRaw : (byte)0;

            WheelProfileStore.EnsureLoaded();

            lock (_itmLock)
                _itmReports.Clear();

            ResolutionOutcome resolution = default;
            if (!PublishSnapshot((previous, overrides) =>
            {
                if (!previous.Connected)
                    return previous;

                resolution = ResolveCapabilities(overrides, wheelDetected, wheelCode, moduleCode);
                return new WheelbaseSnapshot(
                    connected: true,
                    productId: previous.ProductId,
                    productName: previous.ProductName,
                    wheelChangeCount: previous.WheelChangeCount + 1,
                    identityStable: true,                          // fixed identity — always settled
                    baseType: 0,
                    baseCode: null,
                    wheelDetected: wheelDetected,
                    wheelCode: wheelCode,
                    wheelWireCode: wire,
                    isHub: isHub,
                    moduleCode: moduleCode,
                    moduleWireCode: moduleWireCode,
                    isSrmConverter: true,
                    srmKitFirmware: srm.KitFirmware,
                    capabilities: resolution.Capabilities);
            }, out var published))
            {
                return;
            }

            LogIgnoredOverride(resolution);
            if (published.WheelDetected)
                LogCapabilities("SRM converter identified", published, resolution.OverrideId);

            WheelChanged?.Invoke();
            Log.Info(string.Format(
                "FanatecWheelbase: SRM Conversion Kit — Wheel={0} (id 0x{1:X2}), Module={2}, KitFw={3}",
                published.WheelCode ?? "unknown", wire, published.ModuleCode ?? "(none)", published.SrmKitFirmware ?? "?"));
        }

        /// <summary>
        /// Synchronously re-evaluates capabilities against the current profile store
        /// and override map under the state lock, preserving stability and
        /// <see cref="WheelChangeCount"/>. Call after <see cref="WheelProfileStore.Reload"/>
        /// or <see cref="SetProfileOverrides"/> so callers see the updated snapshot
        /// immediately on return.
        /// </summary>
        public void RefreshCapabilities()
        {
            WheelProfileStore.EnsureLoaded();

            ResolutionOutcome resolution = default;
            if (!PublishSnapshot((previous, overrides) =>
            {
                if (!previous.Connected || !previous.WheelDetected)
                    return previous;

                resolution = ResolveCapabilities(
                    overrides, previous.WheelDetected, previous.WheelCode, previous.ModuleCode);
                return previous.WithCapabilities(resolution.Capabilities);
            }, out var published))
            {
                return;
            }

            LogIgnoredOverride(resolution);
            LogCapabilities("RefreshCapabilities", published, resolution.OverrideId);
            WheelChanged?.Invoke();
        }

        private readonly struct ResolutionOutcome
        {
            public readonly WheelCapabilities Capabilities;
            public readonly string MatchKey;
            public readonly string OverrideId;
            public readonly WheelProfile IgnoredOverride;

            public ResolutionOutcome(
                WheelCapabilities capabilities, string matchKey, string overrideId, WheelProfile ignoredOverride)
            {
                Capabilities = capabilities;
                MatchKey = matchKey;
                OverrideId = overrideId;
                IgnoredOverride = ignoredOverride;
            }
        }

        /// <summary>
        /// Pure, in-memory capability resolution for the given attachment using
        /// the immutable override map handed in by <see cref="PublishSnapshot"/>
        /// and the loaded profile catalog. Static so it can never touch live
        /// wheelbase fields; runs under <see cref="_stateLock"/>: never logs,
        /// never does I/O, never calls an external delegate.
        ///
        /// COMPOSITION SEAM: today this resolves a single profile for the attached
        /// wheel/hub(+module). The full model is compositional —
        ///   EffectiveCapabilities = wheelbase-native ⊕ wheel/hub ⊕ module
        /// (e.g. a CSL Elite base contributes its own rev LEDs; a hub contributes
        /// native features plus the module's). The base currently contributes
        /// nothing, so single-source resolution is equivalent — but new sources
        /// should be merged here rather than bolted on elsewhere. Tracked in #16.
        /// </summary>
        private static ResolutionOutcome ResolveCapabilities(
            IReadOnlyDictionary<string, string> overrides,
            bool wheelDetected, string wheelCode, string moduleCode)
        {
            if (!wheelDetected)
                return new ResolutionOutcome(WheelCapabilities.None, null, null, null);

            string matchKey = WheelProfileStore.MakeMatchKey(wheelCode, moduleCode);
            string overrideId = null;
            if (!string.IsNullOrEmpty(matchKey))
                overrides.TryGetValue(matchKey, out overrideId);

            // The same resolver device registration uses, so the active profile
            // is the one the device's LED editor was sized from.
            var profile = WheelProfileStore.Resolve(wheelCode, moduleCode, overrideId, out var overridden);
            var ignored = (overridden != null && !ReferenceEquals(overridden, profile)) ? overridden : null;

            var caps = profile != null
                ? new WheelCapabilities(profile)
                : WheelCapabilities.None;

            return new ResolutionOutcome(caps, matchKey, overrideId, ignored);
        }

        private static void LogIgnoredOverride(ResolutionOutcome resolution)
        {
            if (resolution.IgnoredOverride == null)
                return;

            var overridden = resolution.IgnoredOverride;
            Log.Warn(
                "FanatecWheelbase: override '" + resolution.OverrideId + "' matches " +
                (WheelProfileStore.MakeMatchKey(overridden.Match?.WheelType, overridden.Match?.ModuleType) ?? "nothing") +
                " but was stored for " + resolution.MatchKey + " — ignoring.");
        }

        private static void LogCapabilities(string logContext, WheelbaseSnapshot snap, string overrideId)
        {
            Log.Info(string.Format(
                "FanatecWheelbase: {0} — Base={1} (0x{2:X2}), Detected={3}, Wheel={4} (wire 0x{5:X2}), Module={6} (0x{7:X2}), Override={8}, Caps={9}",
                logContext,
                snap.BaseCode ?? "(unknown)",
                snap.BaseType,
                snap.WheelDetected,
                snap.WheelCode ?? "(unrecognized)",
                snap.WheelWireCode,
                snap.ModuleCode ?? "(none)",
                snap.ModuleWireCode,
                overrideId ?? "(auto)",
                snap.Capabilities.Name ?? "(none)"));
        }

        // ── Lifecycle ────────────────────────────────────────────────────

        /// <summary>Closes the owned HID transport and publishes a disconnected snapshot.</summary>
        public void Disconnect()
        {
            _transport.Disconnect();
            _settler.Reset();
            _lastReading = default;
            _pendingSrm = null;
            lock (_itmLock) _itmReports.Clear();
            LastRawReport = null;

            PublishSnapshot(
                (previous, _) =>
                    previous.Connected
                        ? WheelbaseSnapshot.CreateDisconnected(previous.WheelChangeCount)
                        : previous,
                out _);
            // LastConnectError is intentionally left intact — it reflects the most
            // recent connect attempt and is cleared on the next successful connect.
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                Disconnect();
                _transport.Dispose();
            }
        }
    }
}
