using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Core.Display.Session;
using FanaBridge.Lab.Scenarios;
using Newtonsoft.Json.Linq;

namespace FanaBridge.Lab.Rig
{
    /// <summary>
    /// Brings ITM up and writes known field values, using the product's own
    /// lifecycle state machine for bring-up and page confirmation. Unlike the
    /// plugin's driver it never repaints on its own: after a wheel change or a
    /// disconnect it goes idle and sends nothing, because the lab is measuring
    /// what the display keeps by itself. Runs on the rig thread only.
    /// </summary>
    internal sealed class LabItm
    {
        private readonly ItmEncoder _encoder;
        private readonly ItmLifecycleController _lifecycle;
        private readonly byte _deviceId;
        private byte _page;
        private Dictionary<string, JToken>? _values;
        private bool _pending;

        // The lab's own word for it. Start() only asks for the cold start, and the
        // lifecycle stays idle until its next tick runs it, so its state cannot say
        // whether it has been started.
        private bool _running;

        public LabItm(ItmEncoder encoder, Func<long> nowMs, Action<string> log, byte deviceId = ItmEncoder.DefaultDeviceId)
        {
            _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
            _deviceId = deviceId;
            _lifecycle = new ItmLifecycleController(encoder, deviceId, nowMs, log);
        }

        public bool Active => _running;
        public bool Pending => _pending;

        /// <summary>
        /// The lifecycle was stopped (a wheel change, the base going away)
        /// while a step was still waiting for its page, so that step's page and
        /// values never went out.
        /// </summary>
        public bool Interrupted { get; private set; }
        public string Describe() => _lifecycle.Describe() + " " + _lifecycle.DescribeMap();

        /// <summary>Parameters that the last write could not place on the page.</summary>
        public IReadOnlyList<string> NotOnPage { get; private set; } = Array.Empty<string>();

        /// <summary>Starts (or retargets) ITM and queues the values for when the page is confirmed.</summary>
        public void Begin(Step s)
        {
            Validate(s);
            _page = (byte)(s.Page ?? 1);
            _values = s.Values ?? new Dictionary<string, JToken>();
            _pending = true;
            Interrupted = false;
            _lifecycle.DefaultPage = _page;
            if (!_running)
                _lifecycle.Start();
            else
                _lifecycle.RequestPage(_page);
            _running = true;
        }

        /// <summary>Drops the lifecycle without sending anything (wheel change, disconnect).</summary>
        public void Stop()
        {
            _lifecycle.Stop();
            // A wheel change and a disconnect can both stop it before the step
            // looks: the second stop must not take back what the first one said.
            Interrupted |= _pending;
            _pending = false;
            _running = false;
        }

        /// <summary>Clears every field to placeholders (the DisplayReset command).</summary>
        public bool Reset() => _encoder.ResetDisplay();

        public void OnReport(byte[] report)
        {
            if (!Active) return;
            var subs = ItmTelemetry.ParseSubscriptionReport(report, report.Length, _deviceId);
            if (subs.Count > 0) _lifecycle.OnPush(subs);
        }

        /// <summary>
        /// One rig tick. Returns true when queued values were just delivered.
        /// Values go out once the page the step asked for is confirmed by a push.
        /// </summary>
        public bool Tick()
        {
            if (!Active) return false;
            _lifecycle.Tick(telemetryLive: true);
            if (!_pending || !_lifecycle.ValuesAllowed || _lifecycle.CurrentPage != _page)
                return false;

            var subs = _lifecycle.Subscriptions;
            var send = new List<ItmValue>();
            var missing = new List<string>();
            foreach (var kv in _values!)
            {
                ushort id = ParamId(kv.Key);
                var sub = subs.FirstOrDefault(x => x.Value.ParamId == id);
                if (sub.Value.ParamId != id)
                {
                    missing.Add(kv.Key);
                    continue;
                }
                send.Add(Encode(sub.Key, sub.Value, kv.Value));
            }
            NotOnPage = missing;
            if (send.Count > 0 && !_encoder.SendValues(send, _deviceId))
                return false;   // declined: try again next tick
            _pending = false;
            return true;
        }

        public static void Validate(Step s)
        {
            if (s.Page != null && (s.Page < 1 || s.Page > 6)) throw new ArgumentException("itm page runs from 1 to 6.");
            if (s.Values == null) return;
            foreach (var kv in s.Values)
            {
                ParamId(kv.Key);
                if (kv.Value.Type != JTokenType.Integer && kv.Value.Type != JTokenType.Float && kv.Value.Type != JTokenType.String)
                    throw new ArgumentException("itm value '" + kv.Key + "' must be a number or text.");
            }
        }

        private static readonly Dictionary<string, ushort> Names = typeof(ItmParam)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(ushort) && f.Name != nameof(ItmParam.Unsubscribe))
            .ToDictionary(f => f.Name, f => (ushort)f.GetRawConstantValue(), StringComparer.OrdinalIgnoreCase);

        /// <summary>A parameter by name (<c>Speed</c>, <c>Lap</c>, as in ItmParam) or by number.</summary>
        internal static ushort ParamId(string key)
        {
            if (Names.TryGetValue(key, out ushort id)) return id;
            if (ushort.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out id)) return id;
            throw new ArgumentException("Unknown ITM parameter '" + key + "'. Use a name from ItmParam or a number.");
        }

        /// <summary>Encodes a value by the type the firmware declared for the slot.</summary>
        internal static ItmValue Encode(byte handle, ItmSubscription sub, JToken value)
        {
            switch (sub.DataType & 0x0F)
            {
                case 1:
                    return ItmValue.Ascii(handle, sub.ParamId, (string?)value ?? "");
                case 2:
                case 3:
                    return ItmValue.UInt8(handle, sub.ParamId, (byte)Number(value));
                case 4:
                case 5:
                    return ItmValue.Int16(handle, sub.ParamId, (short)Number(value));
                case 8:
                case 10:
                    return ItmValue.Float32(handle, sub.ParamId, (float)Number(value));
                default:
                    return ItmValue.Int32(handle, sub.ParamId, (int)Number(value));
            }
        }

        private static double Number(JToken value) =>
            value.Type == JTokenType.String
                ? double.Parse((string)value!, CultureInfo.InvariantCulture)
                : (double)value;
    }
}
