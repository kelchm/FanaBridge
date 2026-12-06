using System;
using HidSharp.Reports;

namespace FanaBridge.Core.Transport
{
    /// <summary>Where one button sits in an input report.</summary>
    public struct ButtonPlace
    {
        public byte ReportId;
        /// <summary>Byte index in the report as read, report id at 0.</summary>
        public int ByteIndex;
        public byte Mask;
    }

    /// <summary>Finds a button in an input report from the device's HID report descriptor.</summary>
    public static class HidButtonLocator
    {
        private const uint ButtonUsagePage = 0x0009;

        /// <summary>
        /// Where HID Button <paramref name="buttonNumber"/> (usage page 9, 1-based) sits in an
        /// input report, or null when the descriptor has no such one-bit button.
        /// </summary>
        public static ButtonPlace? Locate(byte[] rawDescriptor, int buttonNumber)
        {
            if (rawDescriptor == null || rawDescriptor.Length == 0 || buttonNumber < 1)
                return null;
            ReportDescriptor descriptor;
            try { descriptor = new ReportDescriptor(rawDescriptor); }
            catch { return null; }

            uint usage = (ButtonUsagePage << 16) | (uint)buttonNumber;
            foreach (var report in descriptor.InputReports)
            {
                int bit = report.ReportID != 0 ? 8 : 0;
                foreach (var item in report.DataItems)
                {
                    if (item.IsVariable && !item.IsConstant && item.ElementBits == 1)
                    {
                        int i = 0;
                        foreach (var u in item.Usages.GetAllValues())
                        {
                            if (i >= item.ElementCount)
                                break;
                            if (u == usage)
                            {
                                int at = bit + i;
                                return new ButtonPlace
                                {
                                    ReportId = report.ReportID,
                                    ByteIndex = at / 8,
                                    Mask = (byte)(1 << (at % 8)),
                                };
                            }
                            i++;
                        }
                    }
                    bit += item.ElementCount * item.ElementBits;
                }
            }
            return null;
        }
    }
}
