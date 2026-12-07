using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using FanaBridge.Core.Transport;

namespace FanaBridge.Core.Leds
{
    /// <summary>
    /// Encodes and sends LED control reports for Fanatec wheels.
    /// Handles Rev, Flag, and Button (color + intensity) LED channels
    /// with automatic dirty tracking to skip redundant HID writes.
    /// </summary>
    public class LedEncoder
    {
        // ── Protocol constants (col03 report format) ─────────────────────
        private const int REPORT_LENGTH = 64;
        private const int HEADER_SIZE = 3;   // [0xFF, 0x01, subcmd]
        private const int MAX_RGB565_PER_REPORT = (REPORT_LENGTH - HEADER_SIZE) / 2;  // 30

        // Col03 LED report sub-commands
        private const byte SUBCMD_REV_COLORS = 0x00;
        private const byte SUBCMD_FLAG_COLORS = 0x01;
        private const byte SUBCMD_BUTTON_COLORS = 0x02;
        private const byte SUBCMD_BUTTON_INTENSITIES = 0x03;

        // Button LED reports — fixed byte offsets in the 64-byte report. The
        // byte after each payload is a save flag: 1 asks the wheel to keep the
        // report as its power-on state (Fanatec's SDK sets it only from
        // FSLedColorsSave / FSLedBrightnessSave). Each report applies live on
        // its own with the flag at 0. Only SaveButtonLedState sets it, for a
        // save the user asked for.
        // The flag's position limits button LEDs to MAX_BUTTON_LEDS.
        private const int BUTTON_COLOR_SAVE_OFFSET = 27;
        private const int BUTTON_INTENSITY_SAVE_OFFSET = 18;
        private const int MAX_BUTTON_LEDS = (BUTTON_COLOR_SAVE_OFFSET - HEADER_SIZE) / 2;  // 12

        /// <summary>
        /// Total bytes in the subcmd 0x03 intensity payload.
        /// Includes per-button intensity slots plus additional slots whose
        /// meaning varies by wheel (e.g. encoder indicator LEDs).
        /// Derived from the save-flag offset: the payload occupies report
        /// offsets 3..17 and the save flag sits at offset 18, immediately after
        /// it, so the two constants must never drift apart.
        /// </summary>
        public const int INTENSITY_PAYLOAD_SIZE = BUTTON_INTENSITY_SAVE_OFFSET - HEADER_SIZE;  // 15

        // A PSWBMW's base forwards one LED report to the wheel at a time, and
        // while it is busy keeps only the newest waiting color report and the
        // newest waiting brightness report. A waiting color report goes first
        // and discards the waiting brightness report. So a color report sent
        // before the last brightness report has gone through loses it: the
        // buttons and encoder rings keep their old brightness. A colors and
        // brightness pair takes between 8 and 15 ms, and anything sent 16 ms
        // apart lands (hardware lab probes 6 to 9). After a save, colors and
        // brightness 7 ms later were both lost; 14 and 30 ms were safe. A
        // brightness report would also replace a saved one still waiting, so
        // after a save every button report waits.

        /// <summary>How long after a brightness report the next button color report waits.</summary>
        public static readonly TimeSpan ColorsAfterBrightnessDelay = TimeSpan.FromMilliseconds(16);

        /// <summary>How long after a save the next button report, of either kind, waits.</summary>
        public static readonly TimeSpan AfterSaveDelay = TimeSpan.FromMilliseconds(30);

        private readonly IDeviceTransport _transport;

        // Guards the pooled report buffer and the dirty-tracking state below.
        // The encoder is shared between the LED driver's write task and other
        // callers (the driver's Clear, the profile wizard), and the transport
        // lock only serializes each send — two callers interleaving buffer fills
        // would put a torn frame on the wire. Always taken before the transport
        // lock (BeginBatch / SendCol03), never inside it.
        private readonly object _sync = new object();

        // ── Dirty tracking — skip redundant HID writes ───────────────────
        // Color tracking keyed by subcmd; missing entry = dirty (forces send).
        // Only touched from send paths under _sync: ForceDirty is called cross-
        // thread (WheelChanged can fire from the settings UI while a driver send
        // task is in flight), so it must not mutate this dictionary directly — a
        // concurrent Clear against TryGetValue/insert corrupts it on net48.
        private readonly Dictionary<byte, ushort[]> _lastColors = new Dictionary<byte, ushort[]>();
        // Button intensity tracking (separate: byte[] payload)
        private byte[] _lastIntensities;
        // Set by ForceDirty (any thread), consumed at the top of each send path
        // (sender thread) — see ForceDirty.
        private volatile bool _forceDirty;

        // Stopwatch ticks before which a button color report would discard a
        // brightness report the base hasn't forwarded yet, and before which
        // any button report could disturb a save. 0 for none.
        private long _colorsHeldUntil;
        private long _allHeldUntil;

        /// <summary>The time, in <see cref="Stopwatch"/> ticks, and a wait. Replaced in tests.</summary>
        internal Func<long> Now = Stopwatch.GetTimestamp;
        internal Action<TimeSpan> Delay = Thread.Sleep;

        // ── Pooled report buffer — avoid per-frame heap allocations ──────
        private readonly byte[] _reportBuf = new byte[REPORT_LENGTH];

        public LedEncoder(IDeviceTransport transport)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        }

        /// <summary>
        /// Sets button LED colors (subcmd 0x02) and the full intensity report
        /// (subcmd 0x03). Each report applies on its own, so only the ones that
        /// changed are sent. Neither asks the wheel to save it: what FanaBridge
        /// shows never becomes the wheel's power-on state.
        /// </summary>
        /// <param name="colors">Per-button RGB565 values (max <see cref="MAX_BUTTON_LEDS"/>).</param>
        /// <param name="intensityPayload">Pre-composed intensity payload, exactly
        /// <see cref="INTENSITY_PAYLOAD_SIZE"/> bytes. The caller is responsible for
        /// placing button intensities, encoder intensities, etc. at the correct
        /// offsets for the current wheel configuration.</param>
        public bool SetButtonLedState(ushort[] colors, byte[] intensityPayload)
        {
            // colors may be null or empty for wheels that have mono LEDs but no color LEDs,
            // in which case we skip subcmd 0x02 and send only the subcmd 0x03 intensity report.
            if (colors != null && colors.Length > MAX_BUTTON_LEDS) return false;
            if (intensityPayload == null || intensityPayload.Length != INTENSITY_PAYLOAD_SIZE) return false;

            lock (_sync)
            {
                ConsumePendingForceDirty();

                bool hasColors = colors != null && colors.Length > 0;
                int ledCount = hasColors ? colors.Length : 0;

                ushort[] lastC = null;
                bool colorsChanged = false;
                if (hasColors)
                {
                    colorsChanged = true;
                    if (_lastColors.TryGetValue(SUBCMD_BUTTON_COLORS, out lastC) && lastC.Length == ledCount)
                    {
                        colorsChanged = false;
                        for (int i = 0; i < ledCount; i++)
                        {
                            if (colors[i] != lastC[i]) { colorsChanged = true; break; }
                        }
                    }
                }

                bool intensitiesChanged = true;
                if (_lastIntensities != null && _lastIntensities.Length == INTENSITY_PAYLOAD_SIZE)
                {
                    intensitiesChanged = false;
                    for (int i = 0; i < INTENSITY_PAYLOAD_SIZE; i++)
                    {
                        if (intensityPayload[i] != _lastIntensities[i]) { intensitiesChanged = true; break; }
                    }
                }

                if (!colorsChanged && !intensitiesChanged)
                    return true;

                WaitUntil(colorsChanged ? Math.Max(_colorsHeldUntil, _allHeldUntil) : _allHeldUntil);

                bool ok = true;
                using (_transport.BeginBatch())
                {
                    if (colorsChanged)
                    {
                        if (SendButtonColorReport(colors))
                        {
                            if (lastC == null || lastC.Length != ledCount)
                            {
                                lastC = new ushort[ledCount];
                                _lastColors[SUBCMD_BUTTON_COLORS] = lastC;
                            }
                            Array.Copy(colors, lastC, ledCount);
                        }
                        else
                        {
                            // The wheel's colors are now unknown: forget them so a
                            // return to the previous state isn't mistaken for no change.
                            _lastColors.Remove(SUBCMD_BUTTON_COLORS);
                            ok = false;
                        }
                    }

                    if (intensitiesChanged)
                    {
                        if (SendButtonIntensityReport(intensityPayload))
                        {
                            if (_lastIntensities == null)
                                _lastIntensities = new byte[INTENSITY_PAYLOAD_SIZE];
                            Array.Copy(intensityPayload, _lastIntensities, INTENSITY_PAYLOAD_SIZE);
                        }
                        else
                        {
                            _lastIntensities = null;
                            ok = false;
                        }
                    }
                }

                return ok;
            }
        }

        /// <summary>
        /// Shows the button LEDs as given and saves them as the wheel's
        /// power-on state: both reports go out with their save flag set,
        /// whether or not they changed. For an explicit user action only; the
        /// running frames go through <see cref="SetButtonLedState"/>.
        /// </summary>
        /// <param name="colors">Per-button RGB565 values, or null to leave the
        /// saved colors alone and save brightness only.</param>
        /// <param name="intensityPayload">Exactly <see cref="INTENSITY_PAYLOAD_SIZE"/> bytes.</param>
        public bool SaveButtonLedState(ushort[] colors, byte[] intensityPayload)
        {
            if (colors != null && colors.Length > MAX_BUTTON_LEDS) return false;
            if (intensityPayload == null || intensityPayload.Length != INTENSITY_PAYLOAD_SIZE) return false;

            lock (_sync)
            {
                ConsumePendingForceDirty();

                WaitUntil(colors != null && colors.Length > 0 ? Math.Max(_colorsHeldUntil, _allHeldUntil) : _allHeldUntil);

                bool ok = true;
                using (_transport.BeginBatch())
                {
                    if (colors != null && colors.Length > 0)
                    {
                        if (SendButtonColorReport(colors, save: true))
                            _lastColors[SUBCMD_BUTTON_COLORS] = (ushort[])colors.Clone();
                        else
                        {
                            _lastColors.Remove(SUBCMD_BUTTON_COLORS);
                            ok = false;
                        }
                    }

                    if (SendButtonIntensityReport(intensityPayload, save: true))
                        _lastIntensities = (byte[])intensityPayload.Clone();
                    else
                    {
                        _lastIntensities = null;
                        ok = false;
                    }
                }

                _allHeldUntil = Math.Max(_allHeldUntil, Now() + Ticks(AfterSaveDelay));
                return ok;
            }
        }

        /// <summary>
        /// Sets Rev LED colors via col03 (subcmd 0x00, per-LED RGB565).
        /// Color 0x0000 = off; non-zero = on with that color.
        /// Array length defines the LED count; dirty tracking is automatic.
        /// </summary>
        public bool SetRevLedColors(ushort[] colors)
        {
            return colors != null && SendSimpleLedColors(SUBCMD_REV_COLORS, colors);
        }

        /// <summary>
        /// Sets Flag LED colors via col03 (subcmd 0x01, per-LED RGB565).
        /// </summary>
        public bool SetFlagLedColors(ushort[] colors)
        {
            return colors != null && SendSimpleLedColors(SUBCMD_FLAG_COLORS, colors);
        }

        /// <summary>
        /// Marks LED state as dirty so the next send always writes to hardware.
        /// Call when the physical wheel changes — firmware resets LED state
        /// but our tracking arrays still hold the previous instance's output.
        /// Safe from any thread: sets a flag consumed on the sender's own thread,
        /// so the tracking state is never mutated concurrently with a send.
        /// </summary>
        public void ForceDirty()
        {
            _forceDirty = true;
        }

        // Applies a pending ForceDirty on the sender's thread, before the dirty
        // check. If ForceDirty lands mid-send, the flag simply stays set for the
        // next send — a forced resend is never lost.
        private void ConsumePendingForceDirty()
        {
            if (!_forceDirty) return;
            _forceDirty = false;
            _lastColors.Clear();
            _lastIntensities = null;
        }

        // ── Low-level report senders ─────────────────────────────────────

        /// <summary>
        /// Sends a rev or flag LED color report.
        /// Builds a col03 report: [0xFF, 0x01, subcmd, ...RGB565 big-endian...].
        /// Skips the HID write when colors haven't changed since the last send.
        /// Uses the pooled _reportBuf to avoid per-frame allocations.
        /// </summary>
        private bool SendSimpleLedColors(byte subcmd, ushort[] colors)
        {
            int count = colors.Length;
            if (count == 0 || count > MAX_RGB565_PER_REPORT) return false;

            lock (_sync)
            {
                ConsumePendingForceDirty();

                // Dirty check: missing entry or size mismatch forces a send
                ushort[] last;
                if (_lastColors.TryGetValue(subcmd, out last) && last.Length == count)
                {
                    bool changed = false;
                    for (int i = 0; i < count; i++)
                    {
                        if (colors[i] != last[i]) { changed = true; break; }
                    }
                    if (!changed) return true;
                }

                // Reuse pooled buffer — zero the payload region then fill
                Array.Clear(_reportBuf, 0, REPORT_LENGTH);
                _reportBuf[0] = 0xFF;
                _reportBuf[1] = 0x01;
                _reportBuf[2] = subcmd;

                for (int i = 0; i < count; i++)
                {
                    int offset = HEADER_SIZE + (i * 2);
                    _reportBuf[offset]     = (byte)((colors[i] >> 8) & 0xFF);
                    _reportBuf[offset + 1] = (byte)(colors[i] & 0xFF);
                }

                bool ok = _transport.SendCol03(_reportBuf);
                if (ok)
                {
                    if (last == null || last.Length != count)
                    {
                        last = new ushort[count];
                        _lastColors[subcmd] = last;
                    }
                    Array.Copy(colors, last, count);
                }
                return ok;
            }
        }

        private bool SendButtonColorReport(ushort[] colors, bool save = false)
        {
            Array.Clear(_reportBuf, 0, REPORT_LENGTH);
            _reportBuf[0] = 0xFF;
            _reportBuf[1] = 0x01;
            _reportBuf[2] = SUBCMD_BUTTON_COLORS;

            for (int i = 0; i < colors.Length; i++)
            {
                int offset = HEADER_SIZE + (i * 2);
                _reportBuf[offset]     = (byte)((colors[i] >> 8) & 0xFF);
                _reportBuf[offset + 1] = (byte)(colors[i] & 0xFF);
            }

            _reportBuf[BUTTON_COLOR_SAVE_OFFSET] = (byte)(save ? 1 : 0);
            return _transport.SendCol03(_reportBuf);
        }

        private bool SendButtonIntensityReport(byte[] intensities, bool save = false)
        {
            Array.Clear(_reportBuf, 0, REPORT_LENGTH);
            _reportBuf[0] = 0xFF;
            _reportBuf[1] = 0x01;
            _reportBuf[2] = SUBCMD_BUTTON_INTENSITIES;

            Array.Copy(intensities, 0, _reportBuf, HEADER_SIZE, intensities.Length);
            _reportBuf[BUTTON_INTENSITY_SAVE_OFFSET] = (byte)(save ? 1 : 0);
            bool ok = _transport.SendCol03(_reportBuf);

            // Held whether or not it was delivered: it may still have reached the base.
            _colorsHeldUntil = Math.Max(_colorsHeldUntil, Now() + Ticks(ColorsAfterBrightnessDelay));
            return ok;
        }

        private static long Ticks(TimeSpan time) => (long)(time.TotalSeconds * Stopwatch.Frequency);

        // Waits until a deadline above has passed. Called under _sync but
        // outside the transport's batch, so other senders aren't held up.
        private void WaitUntil(long deadline)
        {
            // A sleep can end early (one under a millisecond doesn't sleep at
            // all), so wait again until the deadline has passed.
            long remaining;
            while ((remaining = deadline - Now()) > 0)
            {
                var wait = TimeSpan.FromSeconds(remaining / (double)Stopwatch.Frequency);
                Delay(wait < OneMillisecond ? OneMillisecond : wait);
            }
        }

        private static readonly TimeSpan OneMillisecond = TimeSpan.FromMilliseconds(1);
    }
}
