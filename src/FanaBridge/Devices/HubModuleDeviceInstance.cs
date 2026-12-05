using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Leds;
using FanaBridge.UI.Devices;
using SimHub.Plugins;
using SimHub.Plugins.Devices;

namespace FanaBridge.Devices
{
    /// <summary>
    /// The device for a hub + button module. SimHub hands a new device the
    /// descriptor it was added from; when that is a
    /// <see cref="ModuleCatalogDescriptor"/>, this takes the real device's
    /// descriptor instead, so SimHub saves and limits it under the device's own id.
    /// </summary>
    /// <remarks>
    /// A class of its own, built only when <see cref="ModuleCatalog.SwapSupported"/>:
    /// were SimHub to seal the property, a class overriding it would fail to
    /// load, and that must not be the class every wheel uses.
    /// </remarks>
    internal sealed class HubModuleDeviceInstance : FanatecWheelDeviceInstance
    {
        internal HubModuleDeviceInstance(
            DeviceConfig config, IDevicePanelFactory panels, IFanatecLedModuleHost ledHost)
            : base(config, panels, ledHost)
        {
        }

        // Only the setter, which is all ModuleCatalog.SwapSupported vouches for.
        public override DeviceDescriptor DeviceDescriptor
        {
            set => base.DeviceDescriptor = ModuleCatalogDescriptor.Unwrap(value);
        }

        public override void Init(PluginManager pluginManager)
        {
            // Again before SimHub lists the device, in case the descriptor ever
            // arrives without passing through the setter.
            DeviceDescriptor = base.DeviceDescriptor;
            base.Init(pluginManager);
        }
    }
}
