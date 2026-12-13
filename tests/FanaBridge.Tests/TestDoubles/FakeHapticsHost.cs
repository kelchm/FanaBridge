using System;
using System.Collections.Generic;
using System.Linq;
using FanaBridge.Rumble;
using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.Devices;

namespace FanaBridge.Tests.TestDoubles
{
    /// <summary>
    /// A haptics host whose frames the test drives. SimHub's real one needs a
    /// running SimHub as soon as it has settings.
    /// </summary>
    internal sealed class FakeHapticsHost : IFanatecHapticsHost
    {
        /// <summary>What a frame does; returns whether it set a motor level.</summary>
        public Func<bool> OnUpdate { get; set; } = () => false;

        /// <summary>What <see cref="Capture"/> returns; null for nothing to say.</summary>
        public JToken? Live { get; set; }

        public List<JToken?> Applied { get; } = new List<JToken?>();
        public int UpdateCount { get; private set; }
        public int DefaultsCount { get; private set; }
        public int EndCount { get; private set; }

        public void Apply(JToken stored, bool isDefault) => Applied.Add(stored);

        public void LoadDefaults() => DefaultsCount++;

        public JToken Capture() => Live!;

        public bool Update(PluginManager pluginManager, ref GameData data)
        {
            UpdateCount++;
            return OnUpdate();
        }

        public IEnumerable<DeviceSettingControl> SettingsControls() =>
            Enumerable.Empty<DeviceSettingControl>();

        public IEnumerable<DynamicButtonAction> GetDynamicActions() =>
            Enumerable.Empty<DynamicButtonAction>();

        public void End() => EndCount++;
    }
}
