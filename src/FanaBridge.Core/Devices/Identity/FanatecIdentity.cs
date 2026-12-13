namespace FanaBridge.Core.Devices.Identity
{
    /// <summary>
    /// Decodes wheelbase + attachment + module identity from the col03 <c>FF 08</c>
    /// system report — fully over HID, with no Fanatec driver, service, or
    /// SimHub.FanatecManaged.dll.
    ///
    /// Every decode returns a FanaBridge code (the identifier used by profiles) or
    /// null — no human-readable names (those belong to the matched profile). The
    /// code tables live in <see cref="FanatecDeviceTables"/>.
    ///
    /// Report layout (offsets relative to the leading 0xFF):
    ///   byte 0x02 = BaseType, byte 0x18 = attachment wire code, byte 0x1F = module.
    /// </summary>
    public static class FanatecIdentity
    {
        public const int OffBaseType = 0x02;
        public const int OffWireCode = 0x18;
        public const int OffModule   = 0x1F;

        /// <summary>
        /// Decode the attachment wire byte (0x18) into a FanaBridge wheel/hub code,
        /// or null when nothing is attached / the code is unrecognized.
        /// </summary>
        public static string DecodeCode(byte wire)
            => FanatecDeviceTables.Wheels.TryGetValue(wire, out var w) ? w
             : FanatecDeviceTables.Hubs.TryGetValue(wire, out var h) ? h
             : null;

        /// <summary>True when the attached device is a hub (and may carry a module).</summary>
        public static bool IsHub(byte wire) => FanatecDeviceTables.Hubs.ContainsKey(wire);

        /// <summary>
        /// Decode the module byte (0x1F) into a FanaBridge module code, or null when
        /// no module is present. Only meaningful on hubs. A module the table doesn't
        /// know gets a placeholder code (<see cref="IsUnknownModule"/>), so its hub
        /// is never taken for a hub with no module.
        /// </summary>
        public static string DecodeModule(byte raw)
            => raw == 0 ? null
             : FanatecDeviceTables.Modules.TryGetValue(raw, out var m) ? m
             : UnknownModulePrefix + raw.ToString("X2");

        private const string UnknownModulePrefix = "UNKNOWN";

        /// <summary>
        /// Whether a module code is the placeholder <see cref="DecodeModule"/>
        /// gives a module the table doesn't know.
        /// </summary>
        public static bool IsUnknownModule(string moduleCode)
            => TryGetUnknownModuleByte(moduleCode, out _);

        private static bool TryGetUnknownModuleByte(string moduleCode, out byte raw)
        {
            raw = 0;
            return moduleCode != null
                && moduleCode.Length == UnknownModulePrefix.Length + 2
                && moduleCode.StartsWith(UnknownModulePrefix, System.StringComparison.OrdinalIgnoreCase)
                && byte.TryParse(
                    moduleCode.Substring(UnknownModulePrefix.Length),
                    System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out raw)
                && raw != 0
                && !FanatecDeviceTables.Modules.ContainsKey(raw);
        }

        /// <summary>
        /// Decode the BaseType byte (0x02) into a FanaBridge wheelbase code, or null
        /// for a wheelbase newer than the table.
        /// </summary>
        public static string DecodeBaseCode(byte baseType)
            => FanatecDeviceTables.Wheelbases.TryGetValue(baseType, out var b) ? b : null;

        /// <summary>
        /// Every wheelbase code <see cref="DecodeBaseCode"/> can return, for a
        /// caller that has to check a code someone wrote down.
        /// </summary>
        public static System.Collections.Generic.IReadOnlyCollection<string> KnownBaseCodes { get; } =
            new System.Collections.Generic.List<string>(FanatecDeviceTables.Wheelbases.Values).AsReadOnly();

        // ── Friendly display names (UI only) ──────────────────────────────

        /// <summary>Friendly display name for a wheelbase code, or null if unmapped.</summary>
        public static string FriendlyBase(string baseCode)
            => baseCode != null && FanatecDeviceTables.WheelbaseNames.TryGetValue(baseCode, out var n) ? n : null;

        /// <summary>Friendly display name for a wheel/hub code, or null if unmapped.</summary>
        public static string FriendlyAttachment(string wheelCode)
            => wheelCode != null && FanatecDeviceTables.AttachmentNames.TryGetValue(wheelCode, out var n) ? n : null;

        /// <summary>
        /// Friendly display name for a module code, or null if unmapped. A module
        /// the table doesn't know is named by its byte.
        /// </summary>
        public static string FriendlyModule(string moduleCode)
            => moduleCode == null ? null
             : FanatecDeviceTables.ModuleNames.TryGetValue(moduleCode, out var n) ? n
             : TryGetUnknownModuleByte(moduleCode, out byte raw) ? "Unknown module (0x" + raw.ToString("X2") + ")"
             : null;
    }
}
