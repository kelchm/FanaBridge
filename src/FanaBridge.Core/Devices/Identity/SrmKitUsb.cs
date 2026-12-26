using System.Collections.Generic;

namespace FanaBridge.Core.Devices.Identity
{
    /// <summary>
    /// The USB identities SRM Conversion Kits are known to use, and how each takes the
    /// <c>DE FA AD</c> query. The one place to add another. An identity here says only that a kit
    /// may be behind it, since they are also those of genuine bases: the kit's reply decides
    /// (<see cref="SrmConverterIdentity"/>). See docs/reference/srm-conversion-kits.md.
    /// </summary>
    internal static class SrmKitUsb
    {
        private const int FanatecVid = FanatecWheelbase.FANATEC_VENDOR_ID;
        private const byte NumberedReports = 0xFF;   // the report id of a Fanatec base's col03
        private const byte UnnumberedReports = 0x00;

        private static readonly Dictionary<(int Vid, int Pid), byte> ReportIds =
            new Dictionary<(int Vid, int Pid), byte>
            {
                [(FanatecVid, 0x0005)] = NumberedReports,     // 5.x and 6.x, as a CSL Elite
                [(FanatecVid, 0x0020)] = NumberedReports,     // 7.x, as a newer direct-drive base
                [(FanatecVid, 0x0E03)] = UnnumberedReports,   // older kits
            };

        /// <summary>
        /// Whether a kit may be behind this identity even when <c>FF 08</c> answers as a base.
        /// Any other is asked only while <c>FF 08</c> is silent.
        /// </summary>
        public static bool IsKnown(int vendorId, int productId) => ReportIds.ContainsKey((vendorId, productId));

        /// <summary>The report id the query is sent with.</summary>
        public static byte ReportId(int vendorId, int productId) =>
            ReportIds.TryGetValue((vendorId, productId), out byte id) ? id : NumberedReports;
    }
}
