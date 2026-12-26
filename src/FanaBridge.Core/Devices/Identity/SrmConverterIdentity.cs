using System;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Devices.Identity
{
    /// <summary>
    /// SRM Conversion Kit identity, recovered from the kit's private <c>DE FA AD</c> → <c>0xDD</c>
    /// channel on col03. A converter emulates a Fanatec base, so neither its USB descriptor nor an
    /// <c>FF 08</c> report (which some kits send) tells it from a genuine one. This reply does: a
    /// genuine base never sends it. Read/identify-only.
    /// </summary>
    internal sealed class SrmConverterIdentity
    {
        /// <summary>A decoded <c>0xDD</c> identity reply.</summary>
        internal struct Result
        {
            public byte WheelId;       // == the Fanatec wire byte (except 0x17)
            public string WheelCode;   // FanaBridge/SWTYPE code ("CSSWFORMV2", "PHUB", …), or null if unknown id
            public byte ModuleRaw;     // 0/1/2 — the SAME encoding as FF 08 byte 0x1F
            public string ModuleCode;  // "PBME"/"PBMR", a placeholder for an unknown module, or null
            public string KitFirmware; // e.g. "6.12"
            public int FirmwareMajor;  // 6
            public int FirmwareMinor;  // 12
            public byte[] Raw;         // the 0xDD reply frame, for diagnostics
        }

        private const int Col03Len = 64;

        /// <summary>
        /// Sends the <c>DE FA AD</c> query on col03. Send-only: the reply arrives on the transport's
        /// SRM stream (<see cref="IDeviceTransport.SrmReports"/>), so it can never consume a genuine
        /// FF 08 frame. A genuine base does not answer. <paramref name="reportId"/> is the kit's
        /// (<see cref="SrmKitUsb.ReportId"/>).
        /// </summary>
        public void SendQuery(IDeviceTransport io, byte reportId)
        {
            if (io == null) return;
            var outRep = new byte[Col03Len];
            outRep[0] = reportId;
            outRep[1] = 0x00;                                       // channel/sub byte
            outRep[2] = 0xDE; outRep[3] = 0xFA; outRep[4] = 0xAD;   // magic + cmd AD (get-wheel)
            io.SendCol03(outRep);
        }

        /// <summary>
        /// Decode a col03 frame if it is a <c>0xDD</c> reply. The signature rule lives in
        /// <see cref="Col03FrameClassifier.IsSrm"/> (offset 0 or 1 only, so an FF 08 / FF 05
        /// frame can never be mistaken for a converter reply).
        /// </summary>
        public static bool TryDecodeFrame(byte[] buf, int n, out Result result)
        {
            result = default;
            if (buf == null) return false;
            if (!Col03FrameClassifier.IsSrm(buf, n, out int sig)) return false;
            result = Decode(buf, sig, n);
            return true;
        }

        // 0xDD reply: DD [kitMaj] [kitMin BCD] [wheelId] [wheelFw] [module 1=PBME,2=PBMR].
        internal static Result Decode(byte[] buf, int sig, int n)
        {
            byte major = buf[sig + 1], minor = buf[sig + 2], wheelId = buf[sig + 3], module = buf[sig + 5];
            var raw = new byte[n];
            Array.Copy(buf, raw, n);
            return new Result
            {
                WheelId = wheelId,
                WheelCode = DecodeSrmWheel(wheelId),
                ModuleRaw = module,
                ModuleCode = FanatecIdentity.DecodeModule(module), // 1=PBME, 2=PBMR (1:1 with FF 08 0x1F)
                KitFirmware = major + "." + minor.ToString("X2"),
                FirmwareMajor = major,
                FirmwareMinor = (minor >> 4) * 10 + (minor & 0x0F),
                Raw = raw,
            };
        }

        /// <summary>
        /// SRM wheelId → FanaBridge code, or null (0 = no rim; unmapped = unknown id). The SRM id is
        /// the Fanatec wire byte, so this delegates to the shared wire table (wheels and hubs) — the
        /// one exception is 0x17 (SRM = CSL WRC V2, where the Fanatec wire 0x17 = PSWBMW).
        /// TODO: validate the SRM 0x17 = CSL WRC V2 claim; it is documented but untested.
        /// </summary>
        internal static string DecodeSrmWheel(byte wheelId)
            => wheelId == 0x00 ? null
             : wheelId == 0x17 ? "CSLESWWRC"
             : FanatecIdentity.DecodeCode(wheelId);
    }
}
