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
        /// Applies the stored haptics settings, or the defaults when there are
        /// none. Never throws: settings it cannot take leave it silent, and
        /// <see cref="Capture"/> then returns null so the caller keeps what was
        /// stored.
        /// </summary>
        void Apply(JToken stored, bool isDefault);

        /// <summary>Resets to defaults, which start muted.</summary>
        void LoadDefaults();

        /// <summary>
        /// The settings to store, or null when it has nothing to say and the
        /// caller must keep the last ones it knows of.
        /// </summary>
        JToken Capture();

        /// <summary>
        /// One frame. Returns whether a motor level was put in force during
        /// it; when none was, nothing vouches for one still in force. May wait
        /// on the UI thread, so it is never called under a FanaBridge lock.
        /// </summary>
        bool Update(PluginManager pluginManager, ref GameData data);

        /// <summary>The haptics tabs, or none.</summary>
        IEnumerable<DeviceSettingControl> SettingsControls();

        IEnumerable<DynamicButtonAction> GetDynamicActions();

        /// <summary>Lets go of what SimHub holds for it. Safe to call twice.</summary>
        void End();
    }
}
