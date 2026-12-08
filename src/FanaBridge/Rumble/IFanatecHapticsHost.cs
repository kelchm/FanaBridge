using System.Collections.Generic;
using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.Devices;

namespace FanaBridge.Rumble
{
    /// <summary>
    /// SimHub's device haptics for a rim with vibration motors: the effects
    /// editor, its settings, and the frame that turns telemetry into motor
    /// levels. Behind an interface because the real one needs a running
    /// SimHub as soon as it has settings.
    /// </summary>
    internal interface IFanatecHapticsHost
    {
        /// <summary>
        /// Applies the stored haptics settings, or the defaults when
        /// <paramref name="stored"/> is null. Never throws: settings it cannot
        /// take leave it silent, and <see cref="Capture"/> then returns null so
        /// the stored copy is kept.
        /// </summary>
        void Apply(JToken stored, bool isDefault);

        /// <summary>Resets to defaults, which start muted.</summary>
        void LoadDefaults();

        /// <summary>
        /// The settings to store, or null when it has nothing to say and the
        /// stored copy must be kept as it is.
        /// </summary>
        JToken Capture();

        /// <summary>
        /// One frame. Returns whether a motor level was set during it; when
        /// none was, nothing vouches for a level still in force.
        /// </summary>
        bool Update(PluginManager pluginManager, ref GameData data);

        /// <summary>The haptics tabs, or none.</summary>
        IEnumerable<DeviceSettingControl> SettingsControls();

        IEnumerable<DynamicButtonAction> GetDynamicActions();

        /// <summary>Lets go of what SimHub holds for it. Safe to call twice.</summary>
        void End();
    }
}
