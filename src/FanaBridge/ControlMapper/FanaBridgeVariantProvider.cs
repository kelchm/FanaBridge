using System;
using System.Collections.Generic;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Identity;
using SimHub.Plugins.OutputPlugins.ControlRemapper.Variants;

namespace FanaBridge.ControlMapper
{
    /// <summary>
    /// Reports the currently-attached Fanatec rim to SimHub's Control Mapper as an
    /// <see cref="IVariantProvider"/> variant string, so Control Mapper can key
    /// per-rim button mappings off <c>(VID, PID, Variant)</c> instead of
    /// <c>(VID, PID)</c> alone.
    ///
    /// Every Fanatec rim connects through one wheelbase USB endpoint and shares the
    /// base's product id, so DirectInput sees them all as the same controller —
    /// without a variant, swapping rims inherits the previous rim's mappings.
    /// SimHub's bundled providers handle this for gear the stale
    /// <c>SimHub.FanatecManaged.dll</c> recognizes; FanaBridge fills the gap for what
    /// it can't — Podium DD bases and newer wheels (e.g. ClubSport Formula V3) it has
    /// never heard of.
    ///
    /// <para><b>Identity vs display.</b> The variant is a stable, opaque-ish ID, not a
    /// display name: the rim's <em>stock-compatible</em> <c>"FS_WHEEL_SWTYPE_&lt;code&gt;"</c>
    /// string — the same identifier SimHub's own provider uses (or would use once its
    /// DLL learns the wheel). Emitting the SAME id as stock means a wheel mapped via
    /// FanaBridge shares ONE key with stock: no fragmentation, and the mapping keeps
    /// working if SimHub is later updated to recognize the wheel. The human-readable
    /// name is applied separately, as the controller's <c>CustomName</c> (see
    /// <see cref="ControlMapperBridge"/>), keeping the match key stable while the UI
    /// still shows something friendly.</para>
    ///
    /// <para><b>Registration.</b> <see cref="ControlMapperBridge"/> appends this provider
    /// AFTER the stock Fanatec provider. Control Mapper takes the first non-null answer,
    /// so stock wins for any wheel it recognizes and this provider answers only where
    /// stock returns <c>null</c> — filling the gap without disturbing anything stock
    /// already handles. Once added, the provider stays in Control Mapper's list; turning
    /// the integration off clears <see cref="IsActive"/> instead of removing it.</para>
    /// </summary>
    public class FanaBridgeVariantProvider : IVariantProvider
    {
        /// <summary>
        /// Fanatec USB vendor id (0x0EB7 = 3767). Matches the value the stock
        /// <c>FanatecVariantProvider</c> gates on, and
        /// <see cref="FanaBridge.Core.Devices.FanatecWheelbase.FANATEC_VENDOR_ID"/>.
        /// </summary>
        public const int FanatecVendorId = 0x0EB7;

        /// <summary>The prefix SimHub's <c>M_FS_WHEEL_SWTYPE</c> enum members carry; we
        /// reproduce the full member-name string so our ids match stock's byte-for-byte.</summary>
        private const string StockPrefix = "FS_WHEEL_SWTYPE_";

        /// <summary>
        /// FanaBridge wheel/hub codes equal stock's <c>M_FS_WHEEL_SWTYPE</c> member
        /// suffixes 1:1, except these. Codes stock never had (e.g. CSSWFORMV3, CSSWPVGT,
        /// CSLSWGT3, WHEELHUB) have no stock equivalent and are emitted as-is in stock
        /// format. Module codes (PBME/PBMR) already match stock's submodule suffixes.
        /// </summary>
        private static readonly IReadOnlyDictionary<string, string> StockWheelSuffixOverrides =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "PSWBENT", "BENTLEY" },   // FanaBridge code -> stock enum member suffix
            };

        /// <summary>
        /// Raised when the resolved variant changes. The stock <c>VariantHelper</c> only
        /// subscribes to providers present when its list is first built, so a late-added
        /// provider's event isn't propagated automatically — the bridge drives Control
        /// Mapper re-enumeration directly off FanaBridge's <c>WheelChanged</c> signal.
        /// Kept for interface completeness and any future subscriber.
        /// </summary>
        public event EventHandler VariantChanged;

        private string _lastVariant;

        private volatile bool _isActive = true;

        /// <summary>
        /// Whether the provider answers at all. <see cref="ControlMapperBridge"/> never
        /// removes the provider from Control Mapper's list (doing so can make a lookup in
        /// progress read past the end, #132); it clears this flag instead. While false,
        /// <see cref="GetVariant"/> returns <c>null</c>, which Control Mapper treats the
        /// same as an absent provider. Read from Control Mapper's polling thread.
        /// </summary>
        public bool IsActive
        {
            get => _isActive;
            set => _isActive = value;
        }

        /// <summary>
        /// Control Mapper's entry point. Returns the stable per-rim id for the Fanatec
        /// base FanaBridge is actively driving; <c>null</c> otherwise (which lets the next
        /// provider, or no variant at all, decide).
        ///
        /// <para>Gated on the Fanatec vendor id AND the connected wheelbase's product id
        /// (<see cref="FanaBridge.Core.Devices.FanatecWheelbase.ConnectedProductId"/>): we only speak for
        /// the device we actually have open over HID. A standalone Fanatec peripheral on
        /// its own PID (pedals, handbrake) — or another Fanatec base we aren't driving —
        /// is therefore left alone and falls through to SimHub instead of being tagged with
        /// this wheel's variant.</para>
        /// </summary>
        public string GetVariant(int vendorid, int productid)
        {
            if (!_isActive)
                return null;
            return ResolveVariant(vendorid, productid);
        }

        /// <summary>
        /// Resolves the live plugin generation for <see cref="GetVariant"/> and
        /// <see cref="Poll"/>. Production reads <see cref="FanatecPlugin.Instance"/>;
        /// tests inject a plugin to exercise the public <see cref="GetVariant"/> path.
        /// </summary>
        internal Func<FanatecPlugin> PluginResolver { get; set; }

        /// <summary>
        /// What <see cref="GetVariant"/> answers once past the <see cref="IsActive"/>
        /// gate. Defaults to <see cref="ResolveForConnectedWheel"/>; tests swap it to
        /// prove the gate without a live <see cref="FanatecPlugin"/>.
        /// </summary>
        internal Func<int, int, string> ResolveVariant { get; set; }

        private readonly Func<int, int, string> _defaultResolveVariant;

        public FanaBridgeVariantProvider()
            : this(null)
        {
        }

        internal FanaBridgeVariantProvider(Func<FanatecPlugin> pluginResolver)
        {
            PluginResolver = pluginResolver ?? (() => FanatecPlugin.Instance);
            _defaultResolveVariant = ResolveForConnectedWheel;
            ResolveVariant = _defaultResolveVariant;
        }

        /// <summary>
        /// Evaluates this provider against a pre-captured <see cref="PluginView"/>
        /// (respecting <see cref="IsActive"/>, live transport health as captured in
        /// the view, and any test <see cref="ResolveVariant"/> override) so
        /// diagnostics can probe this provider from the same view as the rest of
        /// the report without re-reading the live wheelbase.
        /// </summary>
        internal string GetVariantForView(PluginView view, int vendorid, int productid)
        {
            if (!_isActive)
                return null;
            if (!ReferenceEquals(ResolveVariant, _defaultResolveVariant))
                return ResolveVariant(vendorid, productid);
            return ResolveForView(view, vendorid, productid);
        }

        private string ResolveForConnectedWheel(int vendorid, int productid)
        {
            var view = PluginResolver()?.CaptureView() ?? default;
            if (!view.IsTransportConnected)
                return null;
            var snap = view.Snapshot;
            if (snap == null || !ShouldClaim(vendorid, productid, snap.Connected, snap.ProductId))
                return null;
            // Keep main's second live-health check (ComputeCurrentVariant re-checked
            // the live singleton and wheelbase.IsConnected after ShouldClaim) while
            // keeping the PID gate and variant string on the same snapshot.
            if (!ReferenceEquals(PluginResolver(), view.Plugin)
                || view.Wheelbase == null || !view.Wheelbase.IsConnected)
                return null;
            return FormatCurrentVariant(snap);
        }

        /// <summary>
        /// Single-view resolution for <see cref="GetVariant"/>: respects live
        /// transport health (matching main until step 4) and reads connection
        /// state, product id, and wheel/module identity from the view's snapshot.
        /// </summary>
        internal static string ResolveForView(PluginView view, int vendorid, int productid)
        {
            if (!view.IsTransportConnected)
                return null;
            return ResolveForSnapshot(view.Snapshot, vendorid, productid);
        }

        /// <summary>
        /// Pure single-snapshot resolution for <see cref="GetVariant"/>: reads
        /// connection state, product id, and wheel/module identity from one
        /// <see cref="WheelbaseSnapshot"/> so the PID gate and variant string can
        /// never come from two different connections or attachments.
        /// </summary>
        internal static string ResolveForSnapshot(WheelbaseSnapshot snap, int vendorid, int productid)
        {
            if (snap == null)
                return null;
            if (!ShouldClaim(vendorid, productid, snap.Connected, snap.ProductId))
                return null;
            return FormatCurrentVariant(snap);
        }

        /// <summary>
        /// Pure gate for <see cref="GetVariant"/>: claim a controller only when it carries
        /// the Fanatec vendor id AND its product id matches the wheelbase FanaBridge
        /// currently has connected. Extracted (no singleton access) so the PID gate is unit
        /// testable. Returns <c>false</c> when no base is connected, so we never speak for a
        /// device we aren't driving. (Two identical-model bases share a PID and can't be
        /// told apart here — that's the converged-architecture device-key problem.)
        /// </summary>
        internal static bool ShouldClaim(int vendorid, int productid, bool baseConnected, int connectedProductId)
        {
            if (vendorid != FanatecVendorId)
                return false;
            if (!baseConnected || connectedProductId == 0)
                return false;
            return productid == connectedProductId;
        }

        /// <summary>
        /// The variant id FanaBridge emits for <paramref name="view"/>, respecting
        /// live transport health as main did until step 4.
        /// </summary>
        internal static string ComputeCurrentVariant(PluginView view)
        {
            if (!view.IsTransportConnected)
                return null;
            return ComputeCurrentVariant(view.Snapshot);
        }

        /// <summary>
        /// The variant id FanaBridge emits for the wheel in <paramref name="snap"/> —
        /// stock-compatible <c>"FS_WHEEL_SWTYPE_&lt;code&gt;"</c> — or <c>null</c>
        /// when no base/wheel is present. Shared by <see cref="GetVariant"/> and the bridge.
        /// </summary>
        internal static string ComputeCurrentVariant(WheelbaseSnapshot snap)
        {
            if (snap == null || !snap.Connected)
                return null;
            return FormatCurrentVariant(snap);
        }

        private static string FormatCurrentVariant(WheelbaseSnapshot snap)
        {
            if (!snap.WheelDetected)
                return null;
            return FormatStockVariant(snap.WheelCode, snap.ModuleCode);
        }

        /// <summary>
        /// The human-readable name for <paramref name="view"/>, respecting live
        /// transport health as main did until step 4.
        /// </summary>
        internal static string ComputeFriendlyName(PluginView view)
        {
            if (!view.IsTransportConnected)
                return null;
            return ComputeFriendlyName(view.Snapshot);
        }

        /// <summary>
        /// The human-readable name for the wheel in <paramref name="snap"/> (applied
        /// as the controller's <c>CustomName</c> for display), or <c>null</c> when
        /// no wheel is present.
        /// </summary>
        internal static string ComputeFriendlyName(WheelbaseSnapshot snap)
        {
            if (snap == null || !snap.Connected || !snap.WheelDetected)
                return null;
            // Normalize on the short name FanaBridge shows elsewhere (the device's
            // DeviceDescriptor.Name = caps.ShortName ?? caps.Name). Cheap (no device
            // lookup) so it's safe per-frame. Falls back to a composed friendly name,
            // then the raw code. (The SimHub device's own name — incl. a user rename —
            // is preferred at stamp time; see ControlMapperBridge.StampFriendlyNames.)
            var caps = snap.Capabilities;
            string shortName = caps?.ShortName ?? caps?.Name;
            if (!string.IsNullOrEmpty(shortName))
                return shortName;
            return FormatFriendlyName(snap.WheelCode, snap.ModuleCode);
        }

        /// <summary>
        /// Builds the stock-compatible variant id: <c>"FS_WHEEL_SWTYPE_&lt;wheel&gt;[_&lt;module&gt;]"</c>.
        /// Wheel codes map to stock enum suffixes 1:1 except
        /// <see cref="StockWheelSuffixOverrides"/>; codes stock never had are emitted
        /// as-is. Pure and side-effect-free for unit testing. Returns <c>null</c> for a
        /// missing wheel code. Hubs append the module; bare rims do not.
        /// </summary>
        internal static string FormatStockVariant(string wheelCode, string moduleCode)
        {
            if (string.IsNullOrEmpty(wheelCode))
                return null;
            string suffix = StockWheelSuffixOverrides.TryGetValue(wheelCode, out var mapped)
                ? mapped
                : wheelCode;
            return string.IsNullOrEmpty(moduleCode)
                ? StockPrefix + suffix
                : StockPrefix + suffix + "_" + moduleCode;
        }

        /// <summary>
        /// Builds the human-readable name (for <c>CustomName</c> / display): friendly
        /// wheel name, plus <c>" + "</c> friendly module for a hub. Falls back to the raw
        /// code when a name isn't in the tables. Pure and side-effect-free. Returns
        /// <c>null</c> for a missing wheel code.
        /// </summary>
        internal static string FormatFriendlyName(string wheelCode, string moduleCode)
        {
            if (string.IsNullOrEmpty(wheelCode))
                return null;
            string wheel = FanatecIdentity.FriendlyAttachment(wheelCode) ?? wheelCode;
            if (string.IsNullOrEmpty(moduleCode))
                return wheel;
            string module = FanatecIdentity.FriendlyModule(moduleCode) ?? moduleCode;
            return wheel + " + " + module;
        }

        /// <summary>
        /// True if <paramref name="candidate"/> is a name FanaBridge itself would have
        /// stamped for the wheel in <paramref name="snap"/> — its short name
        /// (<c>caps.ShortName</c> / <c>caps.Name</c>) or the composed friendly name. Lets
        /// the Control Mapper stamp refresh a prior FanaBridge default (so a device rename
        /// propagates, and older composed stamps migrate to the short name) while never
        /// touching a name the user typed in Control Mapper.
        /// </summary>
        internal static bool IsFanaBridgeDefaultName(WheelbaseSnapshot snap, string candidate)
        {
            if (string.IsNullOrEmpty(candidate))
                return false;
            if (snap == null || !snap.Connected || !snap.WheelDetected)
                return false;
            var caps = snap.Capabilities;
            return NameEquals(candidate, caps?.ShortName)
                || NameEquals(candidate, caps?.Name)
                || NameEquals(candidate, FormatFriendlyName(snap.WheelCode, snap.ModuleCode));
        }

        private static bool NameEquals(string a, string b)
            => !string.IsNullOrEmpty(b) && string.Equals(a, b, StringComparison.Ordinal);

        /// <summary>
        /// Re-resolves the current variant and fires <see cref="VariantChanged"/> on a
        /// transition. Cheap; safe to call when no wheel is present.
        /// </summary>
        internal void Poll()
        {
            var view = PluginResolver()?.CaptureView() ?? default;
            string current = ComputeCurrentVariant(view);
            if (current == _lastVariant)
                return;
            _lastVariant = current;
            try
            {
                VariantChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn(
                    "FanaBridge: Control Mapper VariantChanged subscriber threw: " + ex.Message);
            }
        }
    }
}
