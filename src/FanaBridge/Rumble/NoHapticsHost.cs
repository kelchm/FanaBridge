using System.Collections.Generic;
using System.Linq;
using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.Devices;

namespace FanaBridge.Rumble
{
    /// <summary>
    /// Stands in for the haptics host on a device without vibration motors, or
    /// on a SimHub that cannot host them. Stored haptics settings are left
    /// alone: it never has anything to say about them.
    /// </summary>
    internal sealed class NoHapticsHost : IFanatecHapticsHost
    {
        public void Apply(JToken stored, bool isDefault) { }

        public void LoadDefaults() { }

        public JToken Capture() => null;

        public bool Update(PluginManager pluginManager, ref GameData data) => false;

        public IEnumerable<DeviceSettingControl> SettingsControls() =>
            Enumerable.Empty<DeviceSettingControl>();

        public IEnumerable<DynamicButtonAction> GetDynamicActions() =>
            Enumerable.Empty<DynamicButtonAction>();

        public void End() { }
    }
}
