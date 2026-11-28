using System;
using System.Globalization;

namespace FanaBridge.HardwareLab.Traces
{
    internal static class HexUtil
    {
        private static readonly char[] Digits = "0123456789ABCDEF".ToCharArray();

        public static string ToHex(byte[]? data)
        {
            if (data == null || data.Length == 0) return "";
            var chars = new char[data.Length * 2];
            for (int i = 0; i < data.Length; i++)
            {
                chars[i * 2] = Digits[data[i] >> 4];
                chars[i * 2 + 1] = Digits[data[i] & 0xF];
            }
            return new string(chars);
        }

        public static byte[] FromHex(string? hex)
        {
            if (string.IsNullOrEmpty(hex)) return Array.Empty<byte>();
            var bytes = new byte[hex!.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return bytes;
        }

        /// <summary>The hex with trailing zero padding cut, e.g. "FF0100F800…".</summary>
        public static string Trim(string hex)
        {
            int end = hex.Length;
            while (end >= 2 && hex[end - 2] == '0' && hex[end - 1] == '0') end -= 2;
            if (end == hex.Length) return hex;
            return (end == 0 ? "00" : hex.Substring(0, end)) + "…";
        }
    }
}
