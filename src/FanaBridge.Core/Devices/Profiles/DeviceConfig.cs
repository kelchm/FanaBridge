using System;
using System.Collections.Generic;

namespace FanaBridge.Core.Devices.Profiles
{
    /// <summary>
    /// Identifies a specific selectable device configuration — a standalone
    /// wheel or a hub + module combination — built from a <see cref="WheelProfile"/>.
    /// </summary>
    public class DeviceConfig
    {
        /// <summary>The wheel profile this config was built from.</summary>
        public WheelProfile Profile { get; set; }

        /// <summary>Resolved capabilities (computed view of the profile).</summary>
        public WheelCapabilities Capabilities { get; set; }

        /// <summary>
        /// Stable identifier for SimHub's DeviceTypeID.
        /// Derived from the profile's match criteria, whose codes
        /// <see cref="WheelProfileStore"/> canonicalizes on load, so every profile
        /// for the same attachment yields the same ID (SimHub matches a saved
        /// device by exact, case-sensitive DeviceTypeID).
        /// Format: "Fanatec_{wheelType}" or "Fanatec_{wheelType}_{moduleType}".
        /// </summary>
        public string DeviceTypeId
        {
            get
            {
                if (Profile?.Match == null)
                    return "Fanatec_" + (Profile?.Id ?? "Unknown");

                if (!string.IsNullOrEmpty(Profile.Match.ModuleType))
                    return "Fanatec_" + Profile.Match.WheelType + "_" + Profile.Match.ModuleType;

                return "Fanatec_" + Profile.Match.WheelType;
            }
        }

        /// <summary>
        /// Logo file names to try, most specific first: the device's own, then
        /// "Fanatec_Module_{moduleType}", which all hubs with that module share.
        /// Each as .png then .jpg, the order SimHub's own lookup uses.
        /// </summary>
        public IEnumerable<string> LogoFileNames
        {
            get
            {
                yield return DeviceTypeId + ".png";
                yield return DeviceTypeId + ".jpg";
                foreach (string name in ModuleLogoFileNames)
                    yield return name;
            }
        }

        /// <summary>The module's own logo, or nothing for a config without a module.</summary>
        public IEnumerable<string> ModuleLogoFileNames
        {
            get
            {
                if (ModuleCode == null)
                    yield break;
                yield return "Fanatec_Module_" + ModuleCode + ".png";
                yield return "Fanatec_Module_" + ModuleCode + ".jpg";
            }
        }

        /// <summary>The logo of the wheel or hub on its own, whatever module it carries.</summary>
        public IEnumerable<string> HubLogoFileNames
        {
            get
            {
                yield return "Fanatec_" + WheelCode + ".png";
                yield return "Fanatec_" + WheelCode + ".jpg";
            }
        }

        /// <summary>Profile-match wheel code (e.g. "PSWBMW", "PHUB").</summary>
        public string WheelCode => Profile?.Match?.WheelType;

        /// <summary>Button-module code, resolved from the profile's match criteria, or null.</summary>
        public string ModuleCode => string.IsNullOrEmpty(Profile?.Match?.ModuleType) ? null : Profile.Match.ModuleType;

        /// <summary>
        /// Whether this descriptor matches the wheel/hub + module currently
        /// attached to the wheelbase. Matching is EXACT on both wheel and
        /// module: a bare-hub descriptor (<see cref="ModuleCode"/> null) does
        /// NOT match a hub that has a module attached — that hub is represented
        /// by the corresponding hub+module descriptor instead. This is the
        /// single predicate shared by device-state reporting
        /// (<c>GetDeviceState</c>) and capability resolution
        /// (<c>FanatecPlugin.ResolveCapsFor</c>) so the two can never diverge:
        /// when they did, a module hot-attached to an already-connected hub was
        /// ignored until the hub was reseated.
        /// </summary>
        /// <remarks>
        /// Exact module matching means an attached module with no dedicated
        /// profile leaves the bare hub unmatched (no graceful fallback).
        /// Composing base ⊕ hub ⊕ module dynamically is tracked in issue #16.
        /// A config without a wheel code never matches: an unrecognized rim
        /// also has no code, and must not be driven by such a profile.
        /// </remarks>
        public bool MatchesAttachment(bool wheelDetected, string attachedWheelCode, string attachedModule)
        {
            return wheelDetected
                && !string.IsNullOrEmpty(WheelCode)
                && string.Equals(WheelCode, attachedWheelCode, StringComparison.OrdinalIgnoreCase)
                && string.Equals(ModuleCode, attachedModule, StringComparison.OrdinalIgnoreCase);
        }
    }
}
