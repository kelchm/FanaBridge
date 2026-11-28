using FanaBridge.Core.Devices.Identity;

namespace FanaBridge.HardwareLab.Traces
{
    /// <summary>
    /// A decoded FF 08 system report: what the base says is attached.
    /// Offsets follow docs/reference/protocol.md (relative to the leading FF).
    /// </summary>
    internal readonly struct IdentityReading
    {
        public IdentityReading(byte baseType, byte wire, byte module)
        {
            BaseType = baseType;
            Wire = wire;
            ModuleRaw = module;
        }

        public byte BaseType { get; }
        public byte Wire { get; }
        public byte ModuleRaw { get; }

        public bool WheelPresent => Wire != 0;

        /// <summary>Wheel or hub code, "none" when nothing is attached.</summary>
        public string Wheel => Wire == 0 ? "none" : FanatecIdentity.DecodeCode(Wire) ?? "0x" + Wire.ToString("X2");

        /// <summary>Module code on a hub, "none" otherwise.</summary>
        public string Module => FanatecIdentity.IsHub(Wire) && ModuleRaw != 0 ? FanatecIdentity.DecodeModule(ModuleRaw) ?? "0x" + ModuleRaw.ToString("X2") : "none";

        /// <summary>"PHUB + PBME", "PSWBMW", "none".</summary>
        public string Attachment => Module == "none" ? Wheel : Wheel + " + " + Module;

        public string Key => Wire.ToString("X2") + "/" + (FanatecIdentity.IsHub(Wire) ? ModuleRaw : (byte)0).ToString("X2");

        public static bool TryDecode(byte[]? buf, out IdentityReading reading)
        {
            reading = default;
            if (buf == null) return false;
            for (int sig = 0; sig <= 2 && sig + 1 < buf.Length; sig++)
            {
                if (buf[sig] != 0xFF || buf[sig + 1] != 0x08) continue;
                if (buf.Length < sig + FanatecIdentity.OffModule + 1) return false;
                reading = new IdentityReading(buf[sig + FanatecIdentity.OffBaseType], buf[sig + FanatecIdentity.OffWireCode], buf[sig + FanatecIdentity.OffModule]);
                return true;
            }
            return false;
        }
    }
}
