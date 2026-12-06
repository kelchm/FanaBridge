using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using FanaBridge.Devices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.OutputPlugins.GraphicalDash.LedModules;

namespace FanaBridge.Leds
{
    /// <summary>
    /// The real LED settings module, built from registered (override-resolved)
    /// capabilities: construction is plugin-free and hardware-free, and SimHub
    /// fixes the editor's slot count for the module's lifetime.
    /// </summary>
    internal sealed class FanatecLedModuleHost : IFanatecLedModuleHost
    {
        private readonly LedModuleSettings<FanatecLedManager> _module;
        private readonly FanatecLedManager _manager;
        private readonly WheelCapabilities _caps;
        private bool _disposed;

        public FanatecLedModuleHost(
            DeviceConfig config,
            Func<FanatecPlugin> pluginResolver,
            Func<WheelCapabilities> currentCapabilities,
            Func<PowerOnLightingStatus> powerOnStatus = null)
        {
            var caps = config.Capabilities;
            _caps = caps;
            _manager = new FanatecLedManager(config, pluginResolver);

            try
            {
                var options = new LedModuleOptions
                {
                    DeviceName = caps.ShortName ?? caps.Name,
                    LedCount = caps.RevFlagCount,
                    ButtonsCount = caps.ButtonLedCount,
                    EncodersCount = 0,  // all non-rev/flag LEDs are "buttons" in SimHub
                    RawLedCount = caps.AllLedCount,
                    LedDriver = _manager,
                    EnableBrightnessSection = true,
                    ShowConnectionStatus = true,
                    VID = FanatecWheelbase.FANATEC_VENDOR_ID,

                    // Wheels whose LEDs can't render the picker's range get a note
                    // in the LEDs tab. The picker stays stock — constraining it
                    // would break gradients and imported profiles without fixing
                    // anything, since those never pass through it. The notice
                    // resolves capabilities when the tab is opened, so it reflects
                    // the wheel that is actually connected.
                    ExtraSettingsControlFactory =
                        _ => new UI.Devices.LedColorLimitationNotice(currentCapabilities, pluginResolver),
                };

                if (ButtonLighting.AppliesTo(caps))
                    AddButtonLighting(options, config, powerOnStatus);

                _module = new LedModuleSettings<FanatecLedManager>(options)
                {
                    IsEmbedded = true,
                    IsEnabled = true,
                };
                _manager.ButtonPowerOnColors = ButtonPowerOnColors;
            }
            catch
            {
                // The manager has already subscribed to a static event; drop it
                // rather than leak it when the module cannot be built.
                _manager.Dispose();
                throw;
            }

            SimHub.Logging.Current.Info(
                "FanatecLedModuleHost[" + caps.Name + "]: LED module created (" +
                "revRgb=" + caps.RevRgbCount + ", flagRgb=" + caps.FlagRgbCount +
                ", buttonRgb=" + caps.ButtonRgbCount +
                ", buttonAuxIntensity=" + caps.ButtonAuxIntensityCount +
                ", total=" + caps.AllLedCount + ")");
        }

        /// <summary>
        /// Turns on SimHub's own default lighting section for wheels with color
        /// button LEDs: the profile's factory colors as the starting preset, an
        /// editor laid out on the device photo when the profile places every
        /// LED (SimHub's numbered one otherwise), and below SimHub's sections a
        /// note on what the buttons do once SimHub closes.
        /// </summary>
        private static void AddButtonLighting(
            LedModuleOptions options, DeviceConfig config, Func<PowerOnLightingStatus> powerOnStatus)
        {
            var profile = config.Capabilities.Profile;
            options.DefaultButtonsColor = ButtonLighting.DefaultColors(profile);

            var photo = ButtonLighting.HasPhotoLayout(profile)
                ? config.LogoFileNames
                    .Select(name => FanatecDeviceDescriptor.LoadLogo(FanatecDevicesRegistry.LogosDirectory, name))
                    .FirstOrDefault(image => image != null)
                : null;

            if (photo != null)
            {
                var leds = ButtonLighting.ButtonLeds(profile);
                options.DefaultButtonsColorEditorFactory = () => new UI.Devices.ButtonColorsPhotoEditor(photo, leds);
            }
            else
            {
                options.DefaultButtonsColorEditorType =
                    typeof(SimHub.Plugins.OutputPlugins.GraphicalDash.UI.DefaultColorsEditorStandard);
            }

            if (powerOnStatus != null)
            {
                bool hasEncoderRings = config.Capabilities.ButtonAuxIntensityCount > 0;
                options.ExtraSettingsControlBottomFactory = module => new UI.Devices.ButtonLightingNote(
                    () => module.UseButtonsDefaultColors, hasEncoderRings, powerOnStatus);
            }
        }

        public Control EditControl => _module.EditControl;

        public bool Apply(JObject source, bool isDefault)
        {
            // Snapshot for rollback: a rejected payload must not leave
            // module-level values (which nothing else resets) half-applied.
            var moduleLevelBefore = JToken.FromObject(_module);
            var driversBefore = ChannelDrivers();

            try
            {
                // Restore module-level state (brightness, IndividualLEDsMode, etc.)
                // before passing channel profiles, matching LedModuleDevice.SetSettings.
                var moduleToken = source["ledModuleSettings"];
                if (moduleToken != null)
                    JsonConvert.PopulateObject(moduleToken.ToString(), _module);

                // Per-channel profile data (leds, buttons, raw, …)
                var dict = source.Properties().ToDictionary(p => p.Name, p => p.Value);
                _module.SetSettings(dict, isDefault);

                DisposeReplacedDrivers(driversBefore);
                return true;
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn(
                    "FanatecLedModuleHost: applying LED settings failed: " + ex.Message);

                TryRestoreModuleLevelState(moduleLevelBefore);
                DisposeReplacedDrivers(driversBefore);
                return false;
            }
        }

        private void TryRestoreModuleLevelState(JToken snapshot)
        {
            try
            {
                JsonConvert.PopulateObject(snapshot.ToString(), _module);
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn(
                    "FanatecLedModuleHost: could not restore module state after a " +
                    "failed apply: " + ex.Message);
            }
        }

        /// <summary>
        /// The module's per-channel drivers. Each subscribes to a static update
        /// event and only its own disposal unsubscribes, so every one that gets
        /// replaced has to be disposed or it keeps being called forever.
        /// </summary>
        private IDisposable[] ChannelDrivers() => new IDisposable[]
        {
            _module.LedsDriver,
            _module.ButtonsDriver,
            _module.EncodersDriver,
            _module.RawDriver,
            _module.MatrixDriver,
        };

        private void DisposeReplacedDrivers(IDisposable[] before)
        {
            var after = ChannelDrivers();

            foreach (var driver in before)
            {
                if (driver == null || after.Any(a => ReferenceEquals(a, driver)))
                    continue;

                try
                {
                    driver.Dispose();
                }
                catch (Exception ex)
                {
                    SimHub.Logging.Current.Warn(
                        "FanatecLedModuleHost: disposing a replaced LED channel failed: " +
                        ex.Message);
                }
            }
        }

        public JObject Capture(bool forTemplate, bool forDefaultSettings)
        {
            var result = new JObject
            {
                // The module object itself (brightness, IndividualLEDsMode, …),
                // matching how LedModuleDevice persists it.
                ["ledModuleSettings"] = JToken.FromObject(_module),
            };

            // Per-channel profile data. SimHub emits every channel key, using
            // null for channels it has no driver for.
            var channels = _module.GetSettings(forTemplate, forDefaultSettings);
            if (channels != null)
            {
                foreach (var kvp in channels)
                    result[kvp.Key] = kvp.Value ?? JValue.CreateNull();
            }

            return result;
        }

        public void LoadDefaults()
        {
            var driversBefore = ChannelDrivers();
            try
            {
                _module.LoadDefaults();
            }
            finally
            {
                DisposeReplacedDrivers(driversBefore);
            }
        }

        public void Display() => _module.Display();

        public void SetStatus(bool canDrive, bool connected)
        {
            _module.IsEnabled = canDrive;

            // Pushed because the module only refreshes its copy from inside
            // Display(). IsConnected is [JsonIgnore]; IsEnabled round-trips
            // through the save (as stock does) but is overwritten next frame.
            _module.IsConnected = connected;
        }

        public void StopDriving()
        {
            // The SDK's own stop: blanks, disposes the driver (removing its
            // static-event subscription), drops the reference, resets backoff.
            try
            {
                _manager.Close();
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn(
                    "FanatecLedModuleHost: stopping LED output failed: " + ex.Message);
            }
        }

        public System.Drawing.Color[] ButtonPowerOnColors()
        {
            if (!ButtonLighting.AppliesTo(_caps))
                return null;

            // What SimHub shows on idle buttons: the active preset, or nothing
            // when default lighting is off.
            var colors = _module.UseButtonsDefaultColors ? _module.ButtonsColorManager?.GetActiveColors() : null;
            return colors?.ToArray() ?? new System.Drawing.Color[ButtonLighting.ButtonLeds(_caps.Profile).Count];
        }

        public void HotSwapIfNeeded(WheelCapabilities currentCaps) =>
            _manager.HotSwapIfNeeded(currentCaps);

        public IEnumerable<DynamicButtonAction> GetDynamicActions() =>
            _module.GetDynamicActions() ?? Enumerable.Empty<DynamicButtonAction>();

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            try
            {
                _module.FinalizeModule();
            }
            catch (Exception ex)
            {
                // Teardown stays quiet: End() calls this unguarded, and inside
                // GuardBeforePublication's catch a second throw would replace
                // the exception that actually explains the failure.
                SimHub.Logging.Current.Warn(
                    "FanatecLedModuleHost: flushing the LED module failed: " + ex.Message);
            }
            finally
            {
                // Must run even if flushing threw: these are the only calls that
                // remove subscriptions to static events -- the manager's to USB
                // changes, and each channel driver's to LED updates -- and
                // nothing in SimHub will do it for us.
                foreach (var driver in ChannelDrivers())
                {
                    try { driver?.Dispose(); }
                    catch (Exception ex)
                    {
                        SimHub.Logging.Current.Warn(
                            "FanatecLedModuleHost: disposing an LED channel failed: " + ex.Message);
                    }
                }

                // Isolated from each other: a throw disposing the driver must
                // not skip the manager, whose disposal is the only thing that
                // removes its static USB-change subscription.
                try { (_manager.GetDriverInstance() as IDisposable)?.Dispose(); }
                catch (Exception ex)
                {
                    SimHub.Logging.Current.Warn(
                        "FanatecLedModuleHost: disposing the LED driver failed: " + ex.Message);
                }

                _manager.Dispose();
            }
        }
    }
}
