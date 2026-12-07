using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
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

        // The lighting last applied, and the profile its factory colors came
        // from: the attached wheel's, once the frame has seen one.
        private volatile ButtonLightingSettings _lighting;
        private volatile WheelProfile _profile;

        public FanatecLedModuleHost(
            DeviceConfig config,
            Func<FanatecPlugin> pluginResolver,
            Func<WheelCapabilities> currentCapabilities,
            Func<Control> buttonLightingSection = null)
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
                    //
                    // Below it, on wheels with color button LEDs, the Base lighting
                    // section takes the place of SimHub's own lighting presets.
                    ExtraSettingsControlFactory = _ => TopOfTab(
                        new UI.Devices.LedColorLimitationNotice(currentCapabilities, pluginResolver),
                        ButtonLighting.AppliesTo(caps) ? buttonLightingSection?.Invoke() : null),
                };

                // The button LEDs' idle colors. No color editor, so SimHub shows
                // none of its own lighting sections: the Base lighting section
                // sets these through ApplyButtonLighting.
                if (ButtonLighting.AppliesTo(caps))
                {
                    options.DefaultButtonsColor = ButtonLighting.DefaultColors(caps.Profile);
                    _effectsPreview = EffectsPreview(config);
                }

                _module = new LedModuleSettings<FanatecLedManager>(options)
                {
                    IsEmbedded = true,
                    IsEnabled = true,
                };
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

        private static Control TopOfTab(Control notice, Control buttonLighting)
        {
            if (buttonLighting == null)
                return notice;
            var stack = new StackPanel();
            stack.Children.Add(notice);
            stack.Children.Add(buttonLighting);
            return new ContentControl { Content = stack, Focusable = false };
        }

        /// <summary>
        /// The base colors on the device photo, for SimHub's button effects
        /// editor to draw its preview on. SimHub takes that from the module's
        /// own color manager only when it has an editor, which would also bring
        /// back SimHub's lighting sections, so this separate one stands in.
        /// Null when the profile doesn't place the LEDs on a photo.
        /// </summary>
        private static DefaultColorManager EffectsPreview(DeviceConfig config)
        {
            var photo = UI.Devices.ButtonLightingPhoto.LoadPhoto(config);
            if (photo == null)
                return null;
            var leds = ButtonLighting.ButtonLeds(config.Capabilities.Profile);
            return new DefaultColorManager
            {
                ColorEditorFactory = () => new UI.Devices.ButtonColorsPhotoEditor(photo, leds),
            };
        }

        private readonly DefaultColorManager _effectsPreview;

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

        public void ApplyButtonLighting(ButtonLightingSettings lighting)
        {
            if (lighting == null)
                return;

            _lighting = lighting;
            _manager.ButtonLighting = lighting;
            if (!ButtonLighting.AppliesTo(_caps))
                return;

            // The colors SimHub draws under its effects while no effect lights a
            // button. Set on the active preset too: SimHub reads that once it
            // exists, and creates it from the defaults only the first time.
            var colors = lighting.ResolveColors(_profile ?? _caps.Profile);
            SetColors(_module.ButtonsColorManager, colors);

            // SimHub hands the effects editor its preview whenever it rebuilds
            // the buttons driver, and skips one without an editor, so ours is
            // handed over again each time the settings are applied.
            if (_effectsPreview != null && _module.ButtonsDriver != null)
            {
                SetColors(_effectsPreview, colors);
                _module.ButtonsDriver.SetTopPreviewManager(_effectsPreview);
            }

            _module.UseButtonsDefaultColors = lighting.ShowWhileRunning;
            _module.LedModuleSettingsButtonsMode = lighting.OnlyInGame
                ? LedModuleSettingsButtonsMode.OnWhenInGame
                : LedModuleSettingsButtonsMode.AlwaysOn;
        }

        private static void SetColors(DefaultColorManager colorManager, System.Drawing.Color[] colors)
        {
            colorManager.DefaultColors = colors;
            var preset = colorManager.ActivePreset;
            if (preset != null)
                preset.CurrentColor = colors.ToArray();
        }

        public void RepaintNextFrame() => (_manager.GetDriverInstance() as FanatecLedDriver)?.RepaintNextFrame();

        public void HotSwapIfNeeded(WheelCapabilities currentCaps)
        {
            _manager.HotSwapIfNeeded(currentCaps);

            // Base colors left at the factory colors come from the profile, and
            // the exit lighting and the save already use the attached wheel's.
            // Follow a switch to another profile with the same button LEDs (with
            // others, SimHub's slots no longer fit until it restarts). Applied on
            // the UI thread, where the settings apply it.
            var profile = currentCaps?.Profile;
            var lighting = _lighting;
            if (profile == null || lighting == null || ReferenceEquals(profile, _profile ?? _caps.Profile)
                || !ButtonLighting.AppliesTo(_caps)
                || ButtonLighting.ButtonLeds(profile).Count != ButtonLighting.ButtonLeds(_caps.Profile).Count)
                return;

            _profile = profile;
            var app = System.Windows.Application.Current;
            if (app == null)
                ApplyButtonLighting(lighting);
            else
                app.Dispatcher.BeginInvoke(new Action(() => ApplyButtonLighting(_lighting)));
        }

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
