using System;

namespace FanaBridge.HardwareLab.Traces
{
    /// <summary>
    /// Names the channel a report belongs to (led.rev, display.7seg, itm.value,
    /// in.identity …) and spots blanks, from the bytes alone. The names follow
    /// docs/reference/protocol.md. The diff compares each channel separately,
    /// so an unrelated report in between does not count as a change.
    /// </summary>
    internal static class ReportClassifier
    {
        /// <summary>
        /// Channels the plugin sends on a timer whatever the step: the identity
        /// keep-alive (every 10 s) and the SRM query (every second while
        /// unidentified). They are left out of the steps and compared once per
        /// session by rate. identity.trigger is not one: a connect or an action sends it.
        /// </summary>
        public static bool IsPeriodic(string channel) =>
            channel == "identity.enable" || channel == "srm.query";

        /// <summary>
        /// Channels whose reports are re-sent on a timer while unchanged (ITM
        /// values, every 500 ms). Their changes are compared in order; their
        /// re-sends only by rate.
        /// </summary>
        public static bool IsRate(string channel) => channel == "itm.value";

        /// <summary>ITM control reports after which the same values again are a repaint, not a re-send.</summary>
        public static bool ResetsRate(string channel) =>
            channel == "itm.reset" || channel == "itm.page" || channel == "itm.mode" || channel == "itm.enable";

        /// <summary>
        /// Timer-driven channels that must keep running: the identity keep-alive
        /// stopping is a difference. The SRM query is sent only while a kit is
        /// unidentified, so whether it runs at all can vary between two runs.
        /// </summary>
        public static bool MustKeepRunning(string channel) => channel == "identity.enable";

        public static string Channel(TraceRecord r)
        {
            if (r.Kind == "in")
                return r.Ch == "col01" ? "in.col01" : "in." + (r.Family ?? "other");
            var b = HexUtil.FromHex(r.Hex);
            return r.Ch == "col01" ? Col01(b) : Col03(b);
        }

        private static string Col01(byte[] b)
        {
            if (b.Length < 4 || b[1] != 0xF8) return "col01.other";
            switch (b[2])
            {
                case 0x09:
                    switch (b[3])
                    {
                        case 0x01:
                            if (b.Length < 5) return "col01.ext";
                            switch (b[4])
                            {
                                case 0x02: return "display.7seg";
                                case 0x06: return "report.trigger";
                                case 0x17: return "cbp";
                                case 0x18: return "display.ownership";
                                default: return "col01.ext-" + b[4].ToString("X2");
                            }
                        case 0x02: return "legacy.white-led";
                        case 0x06: return "legacy.revstripe-enable";
                        case 0x07: return "legacy.rev-mode";
                        case 0x08: return "legacy.rev";
                        case 0x0A: return "legacy.rev-3bit";
                        case 0x0B: return "legacy.flag-3bit";
                        case 0x0C: return "legacy.brightness";
                        default: return "col01.09-" + b[3].ToString("X2");
                    }
                case 0x13: return "base.rev";
                case 0x14: return "base.rev-enable";
                default: return "col01." + b[2].ToString("X2");
            }
        }

        private static string Col03(byte[] b)
        {
            if (b.Length >= 5 && b[1] == 0x00 && b[2] == 0xDE && b[3] == 0xFA) return "srm.query";
            if (b.Length < 3 || b[0] != 0xFF) return "col03.other";
            switch (b[1])
            {
                case 0x01:
                    switch (b[2])
                    {
                        case 0x00: return "led.rev";
                        case 0x01: return "led.flag";
                        case 0x02: return "led.button-color";
                        case 0x03: return "led.button-intensity";
                        default: return "led." + b[2].ToString("X2");
                    }
                case 0x02: return "itm.enable";
                case 0x03: return "tuning";
                case 0x05:
                    switch (b[2])
                    {
                        case 0x01: return "itm.value";
                        case 0x02: return "itm.mode";
                        case 0x03: return "itm.paramdefs";
                        case 0x04: return "itm.page";
                        case 0x05: return "itm.reset";
                        default: return "itm." + b[2].ToString("X2");
                    }
                case 0x08:
                    return b[2] == 0x01 ? "identity.enable" : b[2] == 0x02 ? "identity.trigger" : "identity." + b[2].ToString("X2");
                default:
                    return "col03." + b[1].ToString("X2");
            }
        }

        /// <summary>"blank" when a report turns its output off, otherwise null.</summary>
        public static string? Label(string channel, string? hex)
        {
            var b = HexUtil.FromHex(hex);
            switch (channel)
            {
                case "led.rev":
                case "led.flag":
                    return AllZero(b, 3, b.Length) ? "blank" : null;
                case "led.button-color":
                    return AllZero(b, 3, Math.Min(27, b.Length)) ? "blank" : null;
                case "led.button-intensity":
                    return AllZero(b, 3, Math.Min(18, b.Length)) ? "blank" : null;
                case "display.7seg":
                    return AllZero(b, 5, b.Length) ? "blank" : null;
                case "legacy.rev":
                case "legacy.rev-3bit":
                case "legacy.flag-3bit":
                    return AllZero(b, 4, b.Length) ? "blank" : null;
                case "base.rev":
                    return AllZero(b, 3, b.Length) ? "blank" : null;
                case "itm.reset":
                    return "placeholders";
                case "itm.mode":
                    return b.Length > 3 ? (b[3] == 0 ? "off" : "on") : null;
                default:
                    return null;
            }
        }

        private static bool AllZero(byte[] b, int from, int to)
        {
            for (int i = from; i < to; i++)
                if (b[i] != 0) return false;
            return true;
        }
    }
}
