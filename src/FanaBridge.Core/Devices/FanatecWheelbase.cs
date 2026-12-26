using System;
using System.Collections.Generic;
using System.Linq;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Diagnostics;
using FanaBridge.Core.Display.Session;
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
            ConvertersCarryItm = EnvironmentSwitch.IsOn(ItmBehindConverterVariable);
            if (ConvertersCarryItm)
                Log.Info("FanatecWheelbase: " + ItmBehindConverterVariable + " is on — ITM will be used behind an SRM Conversion Kit");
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
            _itmSession = new ItmSession(_transport, ItmRepliesWithheld);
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
        // Converter identity: a connection FF 08 is silent on is asked over the SRM DE FA channel
        // whether it is a kit, and so is one FF 08 answers for on a USB identity kits are known to use
        // (SrmKitUsb), because a kit can answer FF 08 as the base it emulates. Only a kit replies; its
        // 0xDD reply arrives on the transport's SRM stream into _ingestSrm. The reply settles what the
        // HOST is. What is attached comes from FF 08 where that answers, else from the reply.
        private const int SrmQueryMs = 1000;              // between queries
        private const int SrmQueryTries = 3;              // per connection, once FF 08 has identified a base
        private long _lastSrmQueryMs;
        private int _srmQueriesSent;                      // since connecting
        private SrmConverterIdentity.Result? _pendingSrm;  // a 0xDD reply not yet committed; waits out an FF 08 settle
        private readonly IdentitySettler _settler = new IdentitySettler(IdentitySettleMs);
        private readonly Action<SystemReportReader.Reading> _ingest;
        private readonly Action<byte[]> _ingestSrm;
        private long _lastEnableMs;
        private long _drainNow;

        // ── ITM ───────────────────────────────────────────────────────────
        // The connection's ITM channel. It sends every ITM command and reads the
        // firmware's replies (col03-IN FF 05 pushes) itself, on the update thread
        // of the device that is driving a display. This class only tells it when
        // what is waiting has gone stale: on a committed wheel change and on
        // disconnect.
        private readonly ItmSession _itmSession;

        /// <summary>
        /// The connection's ITM channel: one for the life of this wheelbase, shared
        /// by every display driven through it.
        /// </summary>
        public ItmSession ItmSession => _itmSession;

        /// <summary>
        /// Set to 1 before SimHub starts to use ITM behind an SRM Conversion Kit, for trying kit
        /// firmware that implements it. No known release does (#74), so ITM is otherwise held back
        /// there. Docs: docs/displays.md.
        /// </summary>
        internal const string ItmBehindConverterVariable = "FANABRIDGE_SRM_ITM";

        /// <summary>What <see cref="ItmBehindConverterVariable"/> says. Set before connecting.</summary>
        internal bool ConvertersCarryItm { get; set; }

        // Where the host doesn't carry ITM no display is driven over it, and nothing reads replies.
        private bool ItmRepliesWithheld() => !_snapshot.Host.CarriesItm;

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
        /// identified via its <c>DE FA</c> channel whether or not it also answers <c>FF 08</c>.
        /// False for a genuine Fanatec base.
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
                _lastSrmQueryMs = connectNow - SrmQueryMs;   // due at once
                _pendingSrm = null;
                _srmQueriesSent = 0;
                bool answered = _reportReader.ReadInitial(_transport, out var reading);
                // Timed from here, not from before the read, so a kit has the whole settle window to
                // reply in and is announced as one from the start.
                long readNow = _nowMs();
                if (answered)
                    IngestReading(reading, readNow);
                if (!Ff08Answers || IsKnownKitUsb(productId))
                    QuerySrm(productId, readNow);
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

            // A converter that named its wheel itself, FF 08 being silent, is identified for the
            // life of the connection.
            if (IsSrmConverter && _snapshot.WheelDetected && !Ff08Answers)
                return false;

            long now = _nowMs();

            // Keep the push-on-change subscription alive (the enable can lapse).
            if (now - _lastEnableMs >= IdentityReEnableMs)
            {
                _lastEnableMs = now;
                try { _reportReader.Enable(_transport); }
                catch { /* transient; the next tick retries */ }
            }

            // Drain this device's two input streams (the transport's reader thread
            // routes frames by signature). Lock-free: the wheelbase is the single
            // owner of both, and reads never touch the write lock. ITM replies are
            // not read here: the ITM session reads them.
            // FF 08 second: a report that came in ahead of a kit's reply is then never left
            // behind by it, and FF 08 keeps the say over what is attached.
            _drainNow = now;
            DrainFamily(Transport.SrmReports, _ingestSrm);
            _reportReader.DrainIdentity(_transport, _ingest);

            // First, so nothing announced below shows the identity a new reading put in doubt as stable.
            if (!_settler.IsStable)
                PublishSettleStarted();

            // Where FF 08 answers, a reply only corrects the host, and only where a kit is known to
            // pass for a base.
            if (Ff08Answers && !IsKnownKitUsb(_snapshot.ProductId))
                _pendingSrm = null;

            // Commit outside the drain, so WheelChanged isn't raised mid-drain. A kit's reply waits
            // while an FF 08 reading settles, so that the kit and what is attached to it are
            // announced together, whether or not the reading turns out to be a change.
            bool changed = false;
            if (_settler.Tick(now, out _, out _))
            {
                changed = CommitIdentity(TakePendingSrm());
            }
            else if (_settler.IsStable)
            {
                if (TakePendingSrm() is SrmConverterIdentity.Result srm)
                    changed = Ff08Answers ? CommitSrmHost(srm) : CommitSrmIdentity(srm);
                if (!_snapshot.IdentityStable)
                    PublishSettleEndedUnchanged();
            }

            // Ask again until something has said what is attached, and a few times where FF 08 has
            // answered as a base a kit may be posing as. Those are counted per CONNECTION, so a later
            // wheel pull does not start the queries again.
            var snap = _snapshot;
            bool ask = Ff08Answers
                ? !snap.IsSrmConverter && !_pendingSrm.HasValue
                    && _srmQueriesSent < SrmQueryTries && IsKnownKitUsb(snap.ProductId)
                : !snap.WheelDetected;
            if (ask && now - _lastSrmQueryMs >= SrmQueryMs)
                QuerySrm(snap.ProductId, now);

            return changed;
        }

        // Whether an FF 08 report has been read since connecting.
        private bool Ff08Answers => LastRawReport != null;

        private static bool IsKnownKitUsb(int productId) => SrmKitUsb.IsKnown(FANATEC_VENDOR_ID, productId);

        private SrmConverterIdentity.Result? TakePendingSrm()
        {
            var srm = _pendingSrm;
            _pendingSrm = null;
            return srm;
        }

        private void QuerySrm(int productId, long now)
        {
            _lastSrmQueryMs = now;
            _srmQueriesSent++;
            try { _srmReader.SendQuery(_transport, SrmKitUsb.ReportId(FANATEC_VENDOR_ID, productId)); }
            catch { /* transient */ }
        }

        // Bounded, non-blocking drain of one raw-frame stream (SRM). Each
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
        // It counts whoever asked for it: the diagnostics probe sends the same query. The first reply that names a wheel stands; one that names
        // none gives way to it, and is no news from a kit already known to have none.
        private void OnDrainSrm(byte[] frame)
        {
            if (_pendingSrm.HasValue && _pendingSrm.Value.WheelId != 0)
                return;
            if (SrmConverterIdentity.TryDecodeFrame(frame, frame.Length, out var srm)
                && (srm.WheelId != 0 || !_snapshot.IsSrmConverter))
                _pendingSrm = srm;
        }

        /// <summary>
        /// Passes each ITM reply the firmware has sent since the last call to
        /// <paramref name="handler"/>, whole. For a host that feeds an ITM display
        /// itself; a display on <see cref="ItmSession"/> gets its replies from the
        /// session, and the two must not be mixed on one connection.
        /// </summary>
        public void DrainItmReports(Action<byte[]> handler)
        {
            if (handler == null) return;
            _itmSession.ReadReplies((report, readAtMs) => handler(report));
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
                (previous, _) => (!previous.Connected || !previous.IdentityStable)
                    ? previous
                    : previous.WithIdentityStable(false),
                out _);
        }

        // End a settle window that reverted to the previously committed identity:
        // restore stability under _stateLock while carrying previous.Capabilities
        // forward, without bumping WheelChangeCount, discarding ITM replies, or
        // raising WheelChanged.
        private void PublishSettleEndedUnchanged()
        {
            PublishSnapshot(
                (previous, _) => (!previous.Connected || previous.IdentityStable)
                    ? previous
                    : previous.WithIdentityStable(true),
                out _);
        }

        // Commit the latest (settled) reading together with its resolved capabilities
        // in one immutable snapshot under _stateLock. kit is a reply that came while it
        // settled, if one did: the reading then says what is attached, not what the host is.
        private bool CommitIdentity(SrmConverterIdentity.Result? kit)
        {
            byte wire = _lastReading.Wire;
            bool isHub = FanatecIdentity.IsHub(wire);
            bool wheelDetected = wire != 0;
            string wheelCode = FanatecIdentity.DecodeCode(wire);
            string moduleCode = isHub ? FanatecIdentity.DecodeModule(_lastReading.ModRaw) : null;
            byte moduleWireCode = isHub ? _lastReading.ModRaw : (byte)0;   // 0x1F is only meaningful on a hub
            byte baseType = _lastReading.BaseType;

            // A kit's own reply said the same before FF 08 spoke up: nothing changed.
            var current = _snapshot;
            if (current.IsSrmConverter && current.WheelWireCode == wire && current.ModuleWireCode == moduleWireCode)
            {
                PublishSettleEndedUnchanged();
                return false;
            }

            // Ensure profiles are loaded before taking the leaf state lock so
            // resolution under _stateLock is pure in-memory.
            WheelProfileStore.EnsureLoaded();

            // An identity change makes the ITM replies still waiting to be read stale:
            // they were pushed by the PREVIOUS attachment, and feeding them to the
            // restarted ITM lifecycle could falsely confirm the new wheel's bring-up
            // against the old wheel's page. Discarded before publishing, so a device
            // that sees the change reads only what came after it.
            _itmSession.DiscardReplies();

            ResolutionOutcome resolution = default;
            if (!PublishSnapshot((previous, overrides) =>
            {
                if (!previous.Connected)
                    return previous;

                // Once a kit, a kit for the life of the connection.
                var host = previous.IsSrmConverter ? previous.Host
                    : kit.HasValue ? KitHost(previous.ProductId, kit.Value)
                    : ConnectionHost.ForWheelbase(baseType);
                resolution = ResolveCapabilities(overrides, wheelDetected, wheelCode, moduleCode);
                return new WheelbaseSnapshot(
                    connected: true,
                    productId: previous.ProductId,
                    productName: previous.ProductName,
                    wheelChangeCount: previous.WheelChangeCount + 1,
                    identityStable: true,
                    host: host,
                    wheelDetected: wheelDetected,
                    wheelCode: wheelCode,
                    wheelWireCode: wire,
                    isHub: isHub,
                    moduleCode: moduleCode,
                    moduleWireCode: moduleWireCode,
                    capabilities: resolution.Capabilities);
            }, out var published))
            {
                return false;
            }

            LogIgnoredOverride(resolution);
            if (kit.HasValue && !current.IsSrmConverter)
                LogKitAnsweringFf08(published);
            if (published.WheelDetected)
                LogCapabilities("Wheel changed", published, resolution.OverrideId);

            WheelChanged?.Invoke();
            return true;
        }

        // A kit that also answers FF 08, with nothing settling: only the host is news. The wheel and
        // module stay with FF 08, which goes on following wheel swaps, so this is not a wheel change.
        private bool CommitSrmHost(SrmConverterIdentity.Result srm)
        {
            if (!PublishSnapshot(
                    (previous, _) => previous.Connected
                        ? previous.ThroughConverter(KitHost(previous.ProductId, srm))
                        : previous,
                    out var published))
                return false;

            LogKitAnsweringFf08(published);
            WheelChanged?.Invoke();
            return true;
        }

        private ConnectionHost KitHost(int productId, SrmConverterIdentity.Result srm) =>
            ConnectionHost.ForSrmConverter(srm.KitFirmware, SrmKitCapabilities.CarriesItm(
                FANATEC_VENDOR_ID, productId, srm.FirmwareMajor, srm.FirmwareMinor, switchedOn: ConvertersCarryItm));

        private static void LogKitAnsweringFf08(WheelbaseSnapshot snap) =>
            Log.Info("FanatecWheelbase: SRM Conversion Kit that also answers FF 08 — KitFw=" + snap.SrmKitFirmware);

        // Commit an SRM converter identity from the DE FA channel (no settler). Rim + module come from
        // DE FA, FF 08 being silent; BaseType is 0 (the emulated base is not a real model).
        private bool CommitSrmIdentity(SrmConverterIdentity.Result srm)
        {
            byte wire = srm.WheelId;
            bool isHub = FanatecIdentity.IsHub(wire);
            bool wheelDetected = wire != 0;
            string wheelCode = srm.WheelCode;                      // SRM map (handles 0x17); null when unknown id
            string moduleCode = isHub ? srm.ModuleCode : null;     // module only meaningful on a hub
            byte moduleWireCode = isHub ? srm.ModuleRaw : (byte)0;

            WheelProfileStore.EnsureLoaded();

            // As for any identity change: what was pushed before it is stale.
            _itmSession.DiscardReplies();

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
                    host: KitHost(previous.ProductId, srm),
                    wheelDetected: wheelDetected,
                    wheelCode: wheelCode,
                    wheelWireCode: wire,
                    isHub: isHub,
                    moduleCode: moduleCode,
                    moduleWireCode: moduleWireCode,
                    capabilities: resolution.Capabilities);
            }, out var published))
            {
                return false;
            }

            LogIgnoredOverride(resolution);
            if (published.WheelDetected)
                LogCapabilities("SRM converter identified", published, resolution.OverrideId);

            WheelChanged?.Invoke();
            Log.Info(string.Format(
                "FanatecWheelbase: SRM Conversion Kit — Wheel={0} (id 0x{1:X2}), Module={2}, KitFw={3}",
                published.WheelCode ?? "unknown", wire, published.ModuleCode ?? "(none)", published.SrmKitFirmware ?? "?"));
            return true;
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
            _itmSession.DiscardReplies();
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
