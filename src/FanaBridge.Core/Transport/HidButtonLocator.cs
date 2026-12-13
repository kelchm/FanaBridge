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

    /// <summary>Where one byte-aligned 16-bit unsigned axis sits in an input report.</summary>
    public struct AxisPlace
    {
        public byte ReportId;
        /// <summary>Byte index of the low byte in the report as read, report id at 0.</summary>
        public int ByteIndex;
        public int LogicalMin;
        public int LogicalMax;
    }

    /// <summary>Finds controls in an input report from the device's HID report descriptor.</summary>
    public static class HidButtonLocator
    {
        private const uint ButtonUsagePage = 0x0009;

        /// <summary>
        /// Where HID Button <paramref name="buttonNumber"/> (usage page 9, 1-based) sits in an
        /// input report, or null when the descriptor has no such one-bit button.
        /// </summary>
        public static ButtonPlace? Locate(byte[] rawDescriptor, int buttonNumber)
        {
            if (buttonNumber < 1)
                return null;
            uint usage = (ButtonUsagePage << 16) | (uint)buttonNumber;
            return FindInputItem(
                rawDescriptor,
                elementBits: 1,
                usage: usage,
                create: (reportId, bitOffset, item) => (ButtonPlace?)new ButtonPlace
                {
                    ReportId = reportId,
                    ByteIndex = bitOffset / 8,
                    Mask = (byte)(1 << (bitOffset % 8)),
                });
        }

        /// <summary>
        /// Where a byte-aligned 16-bit unsigned axis (<paramref name="usagePage"/>,
        /// <paramref name="usageId"/>) sits in an input report, or null when absent or signed.
        /// </summary>
        public static AxisPlace? LocateAxis16(byte[] rawDescriptor, uint usagePage, uint usageId)
        {
            uint usage = (usagePage << 16) | (usageId & 0xFFFF);
            return FindInputItem(
                rawDescriptor,
                elementBits: 16,
                usage: usage,
                create: (reportId, bitOffset, item) =>
                    (bitOffset % 8) == 0 && item.LogicalMinimum >= 0
                        ? (AxisPlace?)new AxisPlace
                        {
                            ReportId = reportId,
                            ByteIndex = bitOffset / 8,
                            LogicalMin = item.LogicalMinimum,
                            LogicalMax = item.LogicalMaximum,
                        }
                        : null);
        }

        private static T? FindInputItem<T>(
            byte[] rawDescriptor,
            int elementBits,
            uint usage,
            Func<byte, int, DataItem, T?> create) where T : struct
        {
            if (rawDescriptor == null || rawDescriptor.Length == 0)
                return null;
            ReportDescriptor descriptor;
            try { descriptor = new ReportDescriptor(rawDescriptor); }
            catch { return null; }

            foreach (var report in descriptor.InputReports)
            {
                int bit = report.ReportID != 0 ? 8 : 0;
                foreach (var item in report.DataItems)
                {
                    if (item.IsVariable && !item.IsConstant && item.ElementBits == elementBits)
                    {
                        int i = 0;
                        foreach (var u in item.Usages.GetAllValues())
                        {
                            if (i >= item.ElementCount)
                                break;
                            if (u == usage)
                            {
                                var found = create(report.ReportID, bit + i * elementBits, item);
                                if (found.HasValue)
                                    return found;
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
