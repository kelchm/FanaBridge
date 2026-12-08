using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Core.Leds;
using FanaBridge.Core.Rumble;
using FanaBridge.Core.Transport;
using FanaBridge.HardwareLab.Scenarios;

namespace FanaBridge.HardwareLab.Rig
{
    /// <summary>
    /// Turns set and blank steps into encoder calls. Every call is sent, even
    /// when it repeats the last state: the encoders' dirty tracking is forced
    /// first, because a lab step that silently sends nothing would measure
    /// nothing. ITM is not here; it needs a running lifecycle (see <see cref="LabItm"/>).
    /// </summary>
    internal sealed class OutputCommands
    {
        private const int ButtonColorSlots = 12;
        private const int DefaultRevCount = 9;
        private const int DefaultFlagCount = 6;

        private readonly IDeviceTransport _io;
        private readonly LedEncoder _leds;
        private readonly LegacyLedEncoder _legacy;
        private readonly DisplayEncoder _display;
        private readonly HashSet<string> _touched = new HashSet<string>();
        private readonly Dictionary<string, int> _lastCount = new Dictionary<string, int>();
        private string _buttonFormat = "rgb565";

        public OutputCommands(IDeviceTransport io)
        {
            _io = io ?? throw new ArgumentNullException(nameof(io));
            _leds = new LedEncoder(io);
            _legacy = new LegacyLedEncoder(io);
            _display = new DisplayEncoder(io);
        }

        /// <summary>Outputs written since the last full blank, for "blank all".</summary>
        public IReadOnlyCollection<string> Touched => _touched;

        /// <summary>The lab took the 7-segment from the firmware (displayOwnership host: true) and has not handed it back.</summary>
        public bool HostOwnsDisplay { get; private set; }

        /// <summary>Hands the 7-segment back to the firmware if the lab took it. Returns false when that report was not delivered.</summary>
        public bool ReleaseDisplay()
        {
            if (!HostOwnsDisplay) return true;
            bool ok = _io.SendCol01(OwnershipReport(host: false));
            if (ok) HostOwnsDisplay = false;
            return ok;
        }

        private static byte[] OwnershipReport(bool host) =>
            new byte[] { 0x01, 0xF8, 0x09, 0x01, 0x18, (byte)(host ? 0x02 : 0x01), 0x00, 0x00 };

        /// <summary>Sends a set step. Returns false when a report was not delivered.</summary>
        public bool Set(Step s)
        {
            Validate(s);
            string output = s.Output!;
            bool ok;
            switch (output)
            {
                case "revLeds":
                {
                    var colors = Colors(s, DefaultRevCount, "rgb565");
                    _leds.ForceDirty();
                    ok = _leds.SetRevLedColors(colors);
                    _lastCount[output] = colors.Length;
                    break;
                }
                case "flagLeds":
                {
                    var colors = Colors(s, DefaultFlagCount, "rgb565");
                    _leds.ForceDirty();
                    ok = _leds.SetFlagLedColors(colors);
                    _lastCount[output] = colors.Length;
                    break;
                }
                case "buttonLeds":
                {
                    _buttonFormat = s.ColorFormat ?? "rgb565";
                    var colors = Colors(s, ButtonColorSlots, _buttonFormat);
                    _leds.ForceDirty();
                    ok = _leds.SetButtonLedState(colors, Intensities(s));
                    break;
                }
                case "legacyRev":
                    _legacy.ForceDirty();
                    ok = _legacy.SetLegacyRevOnOff(s.Leds!.ToArray());
                    break;
                case "baseRev":
                    ok = _io.SendCol01(BaseRevReport(s.Leds!));
                    break;
                case "display":
                    ok = _display.DisplayText(s.Text ?? "");
                    break;
                case "displayOwnership":
                    ok = _io.SendCol01(OwnershipReport(host: s.Host != false));
                    if (ok) HostOwnsDisplay = s.Host != false;
                    break;
                case "raw":
                {
                    // Several reports, split by '|', go out back to back, or
                    // with a "wait <ms>" part between them.
                    ok = true;
                    foreach (var part in (s.Hex ?? "").Split('|'))
                    {
                        int waitMs = RawWaitMs(part);
                        if (waitMs >= 0)
                        {
                            var clock = System.Diagnostics.Stopwatch.StartNew();
                            while (clock.Elapsed.TotalMilliseconds < waitMs) System.Threading.Thread.SpinWait(100);
                            continue;
                        }
                        var bytes = RawReport(s, part);
                        // A raw report that starts a motor is stopped like a
                        // rumble step would be: blank all and cleanup send the stop.
                        if (StartsRumble(s.Ch!, bytes)) _touched.Add("rumble");
                        ok &= s.Ch == "col01" ? _io.SendCol01(bytes) : _io.SendCol03(bytes);
                    }
                    break;
                }
                case "rumble":
                {
                    var levels = RumbleLevels(s);
                    ok = _io.SendCol01(RumbleEncoder.BuildReport(levels[0], levels[1]));
                    break;
                }
                default:
                    throw new ArgumentException("Output '" + output + "' is not driven here.");
            }
            if (output != "raw" && output != "displayOwnership") _touched.Add(output);
            return ok;
        }

        /// <summary>
        /// Sends one frame of the button LED animation, <paramref name="elapsedMs"/>
        /// into it: a rainbow chase on the 12 button colors and a breathing
        /// 0–7 sweep on the three brightness-only slots (12–14), each a third
        /// of a cycle apart. Both reports go out with their save byte (27 on
        /// the color report, 18 on the brightness report) at 0, so nothing
        /// is written to the wheel's power-on state. Written raw, not through
        /// <see cref="LedEncoder"/>, which sets those bytes. Returns false when
        /// a report was not delivered.
        /// </summary>
        public bool ButtonAnimationFrame(long elapsedMs)
        {
            double t = elapsedMs / 1000.0;
            var colors = new byte[64];
            colors[0] = 0xFF; colors[1] = 0x01; colors[2] = 0x02;
            for (int i = 0; i < ButtonColorSlots; i++)
            {
                double hue = (t * 0.5 + i / (double)ButtonColorSlots) % 1.0;
                HueToRgb(hue, out byte r, out byte g, out byte b);
                ushort c = ColorHelper.RgbToRgb565(r, g, b);
                colors[3 + i * 2] = (byte)(c >> 8);
                colors[4 + i * 2] = (byte)c;
            }
            // colors[27], the save byte, stays 0.

            var levels = new byte[64];
            levels[0] = 0xFF; levels[1] = 0x01; levels[2] = 0x03;
            for (int i = 0; i < ButtonColorSlots; i++) levels[3 + i] = 7;
            for (int e = 0; e < 3; e++)
            {
                // Triangle wave over 2 s, so each encoder spends a moment fully off.
                double phase = (t / 2.0 + e / 3.0) % 1.0;
                double tri = phase < 0.5 ? phase * 2 : 2 - phase * 2;
                levels[3 + ButtonColorSlots + e] = (byte)Math.Round(tri * 7);
            }
            // levels[18], the save byte, stays 0.

            // Blanked as buttonLeds, so blank all and cleanup turn it off.
            _touched.Add("buttonLeds");
            bool ok = _io.SendCol03(colors);
            return _io.SendCol03(levels) && ok;
        }

        private static void HueToRgb(double hue, out byte r, out byte g, out byte b)
        {
            double h = hue * 6;
            double x = 1 - Math.Abs(h % 2 - 1);
            double rr, gg, bb;
            switch ((int)h)
            {
                case 0: rr = 1; gg = x; bb = 0; break;
                case 1: rr = x; gg = 1; bb = 0; break;
                case 2: rr = 0; gg = 1; bb = x; break;
                case 3: rr = 0; gg = x; bb = 1; break;
                case 4: rr = x; gg = 0; bb = 1; break;
                default: rr = 1; gg = 0; bb = x; break;
            }
            r = (byte)(rr * 255); g = (byte)(gg * 255); b = (byte)(bb * 255);
        }

        /// <summary>Blanks one output (not ITM, not "all"). Returns false when a report was not delivered.</summary>
        public bool Blank(string output)
        {
            bool ok;
            switch (output)
            {
                case "revLeds":
                    _leds.ForceDirty();
                    ok = _leds.SetRevLedColors(new ushort[Count(output, DefaultRevCount)]);
                    break;
                case "flagLeds":
                    _leds.ForceDirty();
                    ok = _leds.SetFlagLedColors(new ushort[Count(output, DefaultFlagCount)]);
                    break;
                case "buttonLeds":
                    _leds.ForceDirty();
                    ok = _leds.SetButtonLedState(new ushort[ButtonColorSlots], new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE]);
                    break;
                case "legacyRev":
                    _legacy.ForceDirty();
                    ok = _legacy.SetLegacyRevOnOff(new bool[9]);
                    break;
                case "baseRev":
                    ok = _io.SendCol01(BaseRevReport(new bool[9]));
                    break;
                case "display":
                    ok = _display.ClearDisplay();
                    break;
                case "rumble":
                    ok = _io.SendCol01(RumbleEncoder.BuildReport(0, 0));
                    break;
                default:
                    throw new ArgumentException("Output '" + output + "' cannot be blanked here.");
            }
            // A motor whose stop was not delivered is still running: it stays
            // on the list, so blank all and the way out try again.
            if (ok || output != "rumble") _touched.Remove(output);
            return ok;
        }

        private int Count(string output, int fallback) => _lastCount.TryGetValue(output, out int n) ? n : fallback;

        // ── Parsing (also used by scenario validation) ───────────────────

        /// <summary>Checks a set step's parameters. Throws <see cref="ArgumentException"/>.</summary>
        public static void Validate(Step s)
        {
            switch (s.Output)
            {
                case "revLeds":
                    Colors(s, DefaultRevCount, "rgb565");
                    break;
                case "flagLeds":
                    Colors(s, DefaultFlagCount, "rgb565");
                    break;
                case "buttonLeds":
                    if (s.ColorFormat != null && s.ColorFormat != "rgb565" && s.ColorFormat != "rgb555")
                        throw new ArgumentException("colorFormat must be rgb565 or rgb555.");
                    if (s.Colors == null && s.Color == null && s.Intensities == null && s.Intensity == null)
                        throw new ArgumentException("buttonLeds needs colors, color or intensities.");
                    if (s.Colors != null || s.Color != null) Colors(s, ButtonColorSlots, s.ColorFormat ?? "rgb565");
                    Intensities(s);
                    break;
                case "legacyRev":
                case "baseRev":
                    if (s.Leds == null || s.Leds.Count == 0 || s.Leds.Count > 9)
                        throw new ArgumentException(s.Output + " needs leds: 1 to 9 booleans.");
                    break;
                case "display":
                    if (s.Text == null) throw new ArgumentException("display needs text (\"\" blanks it).");
                    break;
                case "displayOwnership":
                    if (s.Host == null) throw new ArgumentException("displayOwnership needs host: true or false.");
                    break;
                case "itm":
                    LabItm.Validate(s);
                    break;
                case "buttonAnimation":
                    if (s.Ms == null || s.Ms < 1000 || s.Ms > 120000)
                        throw new ArgumentException("buttonAnimation needs ms, from 1000 to 120000.");
                    break;
                case "rumble":
                    RumbleLevels(s);
                    if (s.Ms != null && (s.Ms < 100 || s.Ms > 60000))
                        throw new ArgumentException("rumble takes ms from 100 to 60000, or none to leave the motors running.");
                    break;
                case "raw":
                    var reports = RawReports(s).ToList();
                    if (reports.Count == 0)
                        throw new ArgumentException("raw needs at least one report, not only waits.");
                    foreach (var raw in reports)
                    {
                        string? persistent = PersistentWrite(s.Ch!, raw);
                        if (persistent != null && s.AllowPersistent != true)
                            throw new ArgumentException("raw " + HexUtilShort(raw) + " writes " + persistent +
                                                        ", which outlives the session. Add \"allowPersistent\": true to send it on purpose.");
                    }
                    break;
            }
        }

        private static string HexUtilShort(byte[] b) => BitConverter.ToString(b, 0, Math.Min(4, b.Length)).Replace("-", " ");

        internal static ushort[] Colors(Step s, int defaultCount, string format)
        {
            List<string> list;
            if (s.Colors != null)
                list = s.Colors;
            else if (s.Color != null)
                list = Enumerable.Repeat(s.Color, s.Count ?? defaultCount).ToList();
            else if (s.Output == "buttonLeds")
                return Array.Empty<ushort>();
            else
                throw new ArgumentException(s.Output + " needs colors, or color and count.");

            if (list.Count == 0 || list.Count > 30)
                throw new ArgumentException(s.Output + " needs 1 to 30 colors.");
            if (s.Output == "buttonLeds" && list.Count > ButtonColorSlots)
                throw new ArgumentException("buttonLeds takes at most " + ButtonColorSlots + " colors.");
            return list.Select(c => ParseColor(c, format)).ToArray();
        }

        internal static ushort ParseColor(string color, string format)
        {
            string hex = (color ?? "").Trim().TrimStart('#');
            if (hex.Length != 6 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
                throw new ArgumentException("'" + color + "' is not a #RRGGBB color.");
            byte r = (byte)(rgb >> 16), g = (byte)(rgb >> 8), b = (byte)rgb;
            return format == "rgb555" ? ColorHelper.RgbToRgb555(r, g, b) : ColorHelper.RgbToRgb565(r, g, b);
        }

        internal static byte[] Intensities(Step s)
        {
            var payload = new byte[LedEncoder.INTENSITY_PAYLOAD_SIZE];
            if (s.Intensities != null)
            {
                if (s.Intensities.Count > payload.Length)
                    throw new ArgumentException("intensities takes at most " + payload.Length + " values.");
                for (int i = 0; i < s.Intensities.Count; i++)
                    payload[i] = CheckIntensity(s.Intensities[i]);
            }
            else
            {
                byte all = CheckIntensity(s.Intensity ?? 7);
                for (int i = 0; i < payload.Length; i++) payload[i] = all;
            }
            return payload;
        }

        private static byte CheckIntensity(int v)
        {
            if (v < 0 || v > 7) throw new ArgumentException("Intensities run from 0 to 7.");
            return (byte)v;
        }

        /// <summary>A rumble step's two motor levels, as sent: 0 to 255 each.</summary>
        internal static byte[] RumbleLevels(Step s)
        {
            if (s.Levels == null || s.Levels.Count != RumbleEncoder.MotorCount)
                throw new ArgumentException("rumble needs levels: two values from 0 to 255, one per motor.");
            if (s.Levels.Any(v => v < 0 || v > 255))
                throw new ArgumentException("Rumble levels run from 0 to 255.");
            return s.Levels.Select(v => (byte)v).ToArray();
        }

        /// <summary>Whether a raw report is the wheel vibration command with anything but zeros after it.</summary>
        internal static bool StartsRumble(string ch, byte[] b) =>
            ch == "col01" && b.Length == 8 && b[1] == 0xF8 && b[2] == 0x09 && b[3] == 0x01 && b[4] == 0x03
            && (b[5] != 0 || b[6] != 0 || b[7] != 0);

        // 0x13 packs LEDs in natural order: byte 3 = LEDs 0-7, byte 4 bit 0 = LED 8.
        internal static byte[] BaseRevReport(IReadOnlyList<bool> leds)
        {
            int bits = 0;
            for (int i = 0; i < leds.Count && i < 9; i++)
                if (leds[i]) bits |= 1 << i;
            return new byte[] { 0x01, 0xF8, 0x13, (byte)(bits & 0xFF), (byte)(bits >> 8), 0x00, 0x00, 0x00 };
        }

        /// <summary>The reports in a raw step's hex: one, or several split by '|'.</summary>
        internal static List<byte[]> RawReports(Step s) =>
            (s.Hex ?? "").Split('|').Where(part => RawWaitMs(part) < 0).Select(hex => RawReport(s, hex)).ToList();

        /// <summary>The milliseconds a "wait &lt;ms&gt;" part of a raw step waits (up to 1000), or -1 for a report.</summary>
        private static int RawWaitMs(string part)
        {
            var words = part.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length != 2 || words[0] != "wait") return -1;
            if (!int.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out int ms) || ms > 1000)
                throw new ArgumentException("raw 'wait' takes whole milliseconds, up to 1000.");
            return ms;
        }

        private static byte[] RawReport(Step s, string text)
        {
            if (s.Ch != "col01" && s.Ch != "col03") throw new ArgumentException("raw needs ch: col01 or col03.");
            string hex = text.Replace(" ", "");
            if (hex.Length == 0 || hex.Length % 2 != 0) throw new ArgumentException("raw needs hex with whole bytes.");
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                if (!byte.TryParse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                    throw new ArgumentException("raw hex '" + s.Hex + "' is not hexadecimal.");
            }
            if (s.Ch == "col01")
            {
                if (bytes.Length != 8) throw new ArgumentException("A col01 report is exactly 8 bytes.");
                return bytes;
            }
            if (bytes.Length > 64) throw new ArgumentException("A col03 report is at most 64 bytes.");
            var padded = new byte[64];
            Array.Copy(bytes, padded, bytes.Length);
            return padded;
        }

        /// <summary>
        /// Names the persistent setting a raw report would write, or null. These
        /// outlive the session (and power cycles), so a raw step may send one
        /// only with <c>"allowPersistent": true</c>.
        /// </summary>
        internal static string? PersistentWrite(string ch, byte[] b)
        {
            if (ch == "col03" && b.Length >= 3 && b[0] == 0xFF)
            {
                if (b[1] == 0x03 && (b[2] == 0x00 || b[2] == 0x03 || b[2] == 0x04))
                    return b[2] == 0x00 ? "a tuning write (FF 03 00)" : b[2] == 0x03 ? "a tuning save (FF 03 03)" : "a tuning factory reset (FF 03 04)";
                if (b[1] == 0x05 && b[2] == 0x02)
                    return "the persistent ITM gate (FF 05 02)";
                if (b[1] == 0x01 && b[2] == 0x02 && b.Length > 27 && b[27] != 0)
                    return "the wheel's power-on button colors (FF 01 02 with byte 27 set)";
                if (b[1] == 0x01 && b[2] == 0x03 && b.Length > 18 && b[18] != 0)
                    return "the wheel's power-on button brightness (FF 01 03 with byte 18 set)";
            }
            if (ch == "col01" && b.Length >= 4 && b[1] == 0xF8 && b[2] == 0x09 && b[3] == 0x06)
                return "the RevStripe enable setting (01 F8 09 06)";
            if (ch == "col01" && b.Length >= 8 && b[1] == 0xF8 && b[2] == 0x09 && b[3] == 0x0D && b[7] != 0)
                return "the wheel's power-on button colors (01 F8 09 0D with the save byte set)";
            return null;
        }
    }
}
