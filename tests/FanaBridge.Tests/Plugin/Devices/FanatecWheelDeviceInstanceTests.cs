using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FanaBridge;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Devices;
using FanaBridge.Display;
using FanaBridge.Leds;
using FanaBridge.Settings;
using FanaBridge.UI.Devices;
using FanaBridge.Tests.TestDoubles;
using FanaBridge.Core.Transport;
using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins.Devices;
using Xunit;

namespace FanaBridge.Tests.Plugin.Devices
{
    /// <summary>
    /// The issue-#37 transition matrix: how a DeviceInstance's state and driver
    /// generation respond as the plugin singleton appears, matches, mismatches,
    /// and is replaced. The original bug (game change → in-process plugin
    /// restart → instances writing through a disposed transport) was hardware-
    /// diagnosed and shipped with no regression tests; this pins the guard.
    /// Runs against the PluginResolver seam plus a wheelbase built on the
    /// injected-transport seam — no SimHub host, no hardware.
    /// </summary>
    public class FanatecWheelDeviceInstanceTests
    {
        static FanatecWheelDeviceInstanceTests()
        {
            // SimHub's Profile static initializer wants a JavascriptExtensions
            // directory next to the binary (present in every SimHub install,
            // absent in the test bin) — and a failed type initializer is sticky
            // for the whole process.
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory, "JavascriptExtensions"));
        }

        // ── Wheelbase harness (same fakes as FanatecWheelbaseTests) ───────

        private sealed class FakeTransport : IConnectableTransport
        {
            public bool Connected;
            public FakeReportStream Identity { get; } = new FakeReportStream();
            public FakeReportStream Itm { get; } = new FakeReportStream();
            public FakeReportStream Tuning { get; } = new FakeReportStream();
            // Recorded col01/col03 output (copied — the encoders reuse their buffers)
            // so display and ITM tests can assert exactly what reached the wire.
            public List<byte[]> Col01Sent { get; } = new List<byte[]>();
            public List<byte[]> Col03Sent { get; } = new List<byte[]>();
            public bool AcceptCol01 = true;
            public bool AcceptCol03 = true;
            public bool Connect(int productId) { Connected = true; return true; }
            public void Disconnect() => Connected = false;
            public void Dispose() => Disconnect();
            public bool IsConnected => Connected;
            public bool IsDevicePresent => Connected;
            public FanatecTransport.TransportConnectStatus LastConnectStatus =>
                FanatecTransport.TransportConnectStatus.Connected;
            public bool SendCol03(byte[] data)
            {
                var copy = new byte[data.Length];
                Array.Copy(data, copy, data.Length);
                Col03Sent.Add(copy);
                return AcceptCol03;
            }
            public bool SendCol01(byte[] data)
            {
                var copy = new byte[data.Length];
                Array.Copy(data, copy, data.Length);
                Col01Sent.Add(copy);
                return AcceptCol01;
            }
            public IReportStream IdentityReports => Identity;
            public IReportStream ItmReports => Itm;
            public IReportStream SrmReports => FakeReportStream.Empty;
            public IReportStream TuningReports => Tuning;
            public int ReadCol01(byte[] buffer, int timeoutMs) => -1;
            public int Col03MaxInputReportLength => 64;
            public int Col01MaxInputReportLength => 34;
            public IDisposable BeginBatch() => new NoOp();
            private sealed class NoOp : IDisposable { public void Dispose() { } }
        }

        private sealed class FakeBus : IHidBusEnumerator
        {
            public IReadOnlyList<HidDeviceInfo> GetDevices(ushort vendorId) =>
                new[] { new HidDeviceInfo(0x0020, 64, 64, "Base") };
        }

        private sealed class Clock { public long T; public long Now() => T; }

        private static byte WheelWire(string code) =>
            FanatecDeviceTables.Wheels.First(kv => kv.Value == code).Key;

        private static byte[] Ff08(byte baseType, byte wire)
        {
            var b = new byte[64];
            b[0] = 0xFF; b[1] = 0x08;
            b[FanatecIdentity.OffBaseType] = baseType;
            b[FanatecIdentity.OffWireCode] = wire;
            return b;
        }

        // A plugin generation whose core is a wheelbase with a committed,
        // settled identity for the given wheel code (or none when null).
        private static FanatecPlugin PluginWithWheel(
            string? wheelCode, out FanatecWheelbase wheelbase, string? overrideProfileId = null)
            => PluginWithWheel(wheelCode, out wheelbase, out _, overrideProfileId,
                withDisplayEncoder: false);

        // The transport-exposing overload also installs a display encoder by
        // default — it exists for the display tests, which assert on the col01
        // frames that encoder emits.
        private static FanatecPlugin PluginWithWheel(
            string? wheelCode, out FanatecWheelbase wheelbase, out FakeTransport transport,
            string? overrideProfileId = null, bool withDisplayEncoder = true)
        {
            var t = new FakeTransport();
            transport = t;
            var clock = new Clock();
            wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            if (overrideProfileId != null && wheelCode != null)
                wheelbase.SetProfileOverrides(new Dictionary<string, string> { { wheelCode, overrideProfileId } });
            Assert.True(wheelbase.AutoConnect());

            if (wheelCode != null)
            {
                t.Identity.Enqueue(Ff08(0x0C, WheelWire(wheelCode)));
                clock.T += 10;
                wheelbase.UpdateIdentity();
                clock.T += 250;
                Assert.True(wheelbase.UpdateIdentity());
            }

            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder);
            return plugin;
        }

        private static FanatecWheelDeviceInstance InstanceFor(string wheelCode)
        {
            var profile = WheelProfileStore.FindByWheelType(wheelCode);
            Assert.NotNull(profile);
            var config = new DeviceConfig
            {
                Profile = profile,
                Capabilities = new WheelCapabilities(profile),
            };
            return new FanatecWheelDeviceInstance(config);
        }

        // Same device, but with the LED module stood in for so a test can see
        // whether output was driven or blanked.
        private static FanatecWheelDeviceInstance InstanceWithHost(
            string wheelCode, IFanatecLedModuleHost host)
        {
            var profile = WheelProfileStore.FindByWheelType(wheelCode);
            Assert.NotNull(profile);
            var config = new DeviceConfig
            {
                Profile = profile,
                Capabilities = new WheelCapabilities(profile),
            };
            return new FanatecWheelDeviceInstance(config, null, host);
        }

        // ── GetDeviceState rows ────────────────────────────────────────────

        [Fact]
        public void NoPlugin_ReportsScanning_NotDisabled()
        {
            // Disabled is SimHub's word for "the user switched this device off",
            // and it overrides anything else claiming it: an enabled device
            // reporting Disabled is moved to Scanning every frame and asked
            // again, so the pair never settles and every flip is logged.
            var inst = InstanceFor("PSWBMW");
            inst.PluginResolver = () => null;

            Assert.Equal(DeviceState.Scanning, inst.GetDeviceState());
        }

        [Fact]
        public void NoPlugin_ReportsTheSameStateEveryFrame()
        {
            // The flood was not the state itself but its instability: whatever
            // is reported has to survive SimHub re-asking after it has forced
            // the device to Scanning.
            var inst = InstanceFor("PSWBMW");
            inst.PluginResolver = () => null;

            var first = inst.GetDeviceState();
            for (int frame = 0; frame < 5; frame++)
                Assert.Equal(first, inst.GetDeviceState());

            Assert.NotEqual(DeviceState.Disabled, first);
        }

        [Fact]
        public void NoPlugin_PresentsAsNotEnabled_ToTheUiOnly()
        {
            // SimHub greys the settings pane from this property, so it reports
            // false while nothing can drive the device -- but persistence reads
            // it through a DeviceInstance-typed reference and must still see the
            // user's own choice, or their device would come back switched off.
            var inst = InstanceFor("PSWBMW");
            inst.PluginResolver = () => null;

            Assert.False(inst.Enabled);
            Assert.True(((DeviceInstance)inst).Enabled);
        }

        [Fact]
        public void PluginPresent_PresentsAsEnabled()
        {
            var inst = InstanceFor("PSWBMW");
            inst.PluginResolver = () => PluginWithWheel("PSWBMW", out _);

            Assert.True(inst.Enabled);
        }

        [Fact]
        public void DeviceSwitchedOffByTheUser_StaysOff_EvenWithAPlugin()
        {
            // Hiding the property must not override the user's own choice.
            var inst = InstanceFor("PSWBMW");
            inst.PluginResolver = () => PluginWithWheel("PSWBMW", out _);

            inst.Enabled = false;

            Assert.False(inst.Enabled);
            Assert.False(((DeviceInstance)inst).Enabled);   // and it is what gets stored
        }

        [Fact]
        public void PluginGoingAway_TellsTheUiToLookAgain()
        {
            // Enabled answers from something SimHub knows nothing about, so
            // without this every binding already made keeps showing the old
            // answer -- the device tiles and their toggles stay as they were,
            // and an open pane only greys once re-selecting it rebuilds it.
            var inst = InstanceFor("PSWBMW");
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => plugin;

            var announced = new List<string>();
            ((System.ComponentModel.INotifyPropertyChanged)inst).PropertyChanged +=
                (_, e) => announced.Add(e.PropertyName);

            var data = new GameData();
            inst.DataUpdate(null, ref data);   // establishes the baseline
            announced.Clear();

            inst.DataUpdate(null, ref data);
            Assert.Empty(announced);           // nothing moved, nothing said

            inst.PluginResolver = () => null;
            inst.DataUpdate(null, ref data);
            Assert.Contains(nameof(FanatecWheelDeviceInstance.Enabled), announced);

            // Once per transition, not once per frame -- this runs at frame rate.
            announced.Clear();
            inst.DataUpdate(null, ref data);
            Assert.Empty(announced);
        }

        [Fact]
        public void SwitchingOnWithNothingToDriveIt_MakesTheToggleSpringBack()
        {
            // The base only notifies when its own value moves, and it is already
            // true here, so without an unconditional announcement the toggle
            // would sit in the "on" position the user just put it in.
            var inst = InstanceFor("PSWBMW");
            inst.PluginResolver = () => null;

            var announced = new List<string>();
            ((System.ComponentModel.INotifyPropertyChanged)inst).PropertyChanged +=
                (_, e) => announced.Add(e.PropertyName);

            inst.Enabled = true;

            Assert.Contains(nameof(FanatecWheelDeviceInstance.Enabled), announced);
            Assert.False(inst.Enabled);
        }

        [Fact]
        public void ClickingTheToggleWithNothingToDriveIt_LeavesTheStoredChoiceAlone()
        {
            // Only WPF reaches this setter, so a click the UI is going to refuse
            // must not change what is stored. While nothing can drive the device
            // the toggle reads false whatever the user chose, so honouring the
            // click would write true -- switching on a device they deliberately
            // switched off, and making it impossible to switch one off at all.
            var inst = InstanceFor("PSWBMW");
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => plugin;
            inst.Enabled = false;                 // the user switches it off

            inst.PluginResolver = () => null;     // ...then disables the plugin
            inst.Enabled = true;                  // ...and clicks the toggle

            Assert.False(((DeviceInstance)inst).Enabled);   // the stored choice stands
        }

        [Fact]
        public void ClickingTheToggleWithAPluginPresent_StillStores()
        {
            var inst = InstanceFor("PSWBMW");
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => plugin;

            inst.Enabled = false;
            Assert.False(((DeviceInstance)inst).Enabled);

            inst.Enabled = true;
            Assert.True(((DeviceInstance)inst).Enabled);
        }

        [Fact]
        public void SimHubsOwnNotifications_StillReachTheUi()
        {
            // Intercepting the subscription must not cost us everything SimHub
            // raises -- the device list binds to those.
            var inst = InstanceFor("PSWBMW");

            var announced = new List<string>();
            ((System.ComponentModel.INotifyPropertyChanged)inst).PropertyChanged +=
                (_, e) => announced.Add(e.PropertyName);

            inst.SuspendWhenMonitorIsOff = !inst.SuspendWhenMonitorIsOff;

            Assert.Contains(nameof(DeviceInstance.SuspendWhenMonitorIsOff), announced);
        }

        // ── Honouring the device's own on/off switch ───────────────────────

        [Fact]
        public void SwitchedOffDevice_StopsDrivingItsLeds()
        {
            // SimHub calls DataUpdate on every device whatever the switch says,
            // so a device that keeps driving hardware when switched off is one
            // the user cannot actually turn off.
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => plugin;

            var data = new GameData();
            inst.DataUpdate(null, ref data);
            Assert.True(host.DisplayCount > 0);

            var drivenWhileOn = host.DisplayCount;
            inst.Enabled = false;
            inst.DataUpdate(null, ref data);

            Assert.Equal(drivenWhileOn, host.DisplayCount);
            // and the wheel is darkened rather than left on the last frame
            Assert.Equal(1, host.StopDrivingCount);

            // The blanking is an edge, not a per-frame write.
            inst.DataUpdate(null, ref data);
            Assert.Equal(1, host.StopDrivingCount);
        }

        [Theory]
        [InlineData(true, true, true)]     // switched on, plugin present
        [InlineData(true, false, false)]   // switched on, but nothing to drive it
        [InlineData(false, true, false)]   // switched off by the user
        public void TheModuleIsToldWhetherItIsDrivingAnything(
            bool switchedOn, bool pluginPresent, bool expected)
        {
            // SimHub hides the LEDs tab's connection badge while this is false,
            // rather than claiming to search for hardware nobody is looking for.
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => pluginPresent ? plugin : null;
            inst.Enabled = switchedOn;

            var data = new GameData();
            inst.DataUpdate(null, ref data);

            Assert.Equal(expected, host.CanDrive);
        }

        [Fact]
        public void LosingTheWheel_TellsTheModuleItIsNoLongerConnected()
        {
            // The module caches this and only refreshes it from inside its own
            // output path -- which stops the moment the wheel goes -- so left
            // alone it reports a wheel as connected long after it was
            // unplugged, while the header correctly says otherwise.
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            var withWheel = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => withWheel;

            var data = new GameData();
            inst.DataUpdate(null, ref data);
            Assert.Equal(true, host.ReportedConnected);

            // The wheel goes away while FanaBridge keeps running.
            var withoutWheel = PluginWithWheel(null, out _);
            inst.PluginResolver = () => withoutWheel;
            inst.DataUpdate(null, ref data);

            Assert.Equal(false, host.ReportedConnected);
            // ...and the badge stays visible to say so, rather than vanishing:
            // FanaBridge really is looking for the wheel in this state.
            Assert.Equal(true, host.CanDrive);
        }

        [Fact]
        public void AThrowingTeardown_FiresTheEdgeOnce_AndTheFrameSurvives()
        {
            // Nothing enforces that a host's StopDriving cannot throw. If one
            // did, the edge must not stay armed -- re-detecting the same
            // disconnect every frame, logging and failing forever -- and the
            // frame itself must come back for the next update.
            var host = new FakeLedModuleHost { ThrowOnStopDriving = true };
            var inst = InstanceWithHost("PSWBMW", host);
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => plugin;

            var data = new GameData();
            inst.DataUpdate(null, ref data);          // connected

            inst.Enabled = false;                     // take the edge, throwing
            inst.DataUpdate(null, ref data);
            Assert.Equal(1, host.StopDrivingCount);

            inst.DataUpdate(null, ref data);          // edge must not re-fire
            Assert.Equal(1, host.StopDrivingCount);
        }

        [Fact]
        public async System.Threading.Tasks.Task BlankOutput_WaitsOutAFrameAlreadyDrawing_AndBlanksAfterIt()
        {
            // The sharper half of the finalize race: a frame that captured the
            // generation BEFORE it was unpublished and is mid-draw when the
            // blank arrives. Without the output gate the blank lands first and
            // the frame relights the wheel on a transport about to die.
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => plugin;
            var data = new GameData();
            inst.DataUpdate(null, ref data);          // connected, drew once

            var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var frameDrawing = new System.Threading.ManualResetEventSlim();
            var releaseFrame = new System.Threading.ManualResetEventSlim();
            host.OnDisplay = () =>
            {
                frameDrawing.Set();
                releaseFrame.Wait(5000);
                order.Enqueue("draw");
            };
            host.OnStopDriving = () => order.Enqueue("blank");

            var frame = System.Threading.Tasks.Task.Run(() =>
            {
                var d = new GameData();
                inst.DataUpdate(null, ref d);
            });
            Assert.True(frameDrawing.Wait(5000));

            inst.PluginResolver = () => null;         // finalize unpublishes...
            var blank = System.Threading.Tasks.Task.Run(() => inst.BlankOutput());

            releaseFrame.Set();
            var both = System.Threading.Tasks.Task.WhenAll(frame, blank);
            Assert.Same(both, await System.Threading.Tasks.Task.WhenAny(
                both, System.Threading.Tasks.Task.Delay(5000)));

            Assert.Equal(new[] { "draw", "blank" }, order.ToArray());
        }

        [Fact]
        public void AFrameThatCapturedADyingGeneration_DoesNotRelightTheWheel()
        {
            // The other interleaving: the blank already ran, and a frame that
            // captured the old generation reaches the output gate afterwards.
            // The gate revalidates against the live singleton and skips.
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            var plugin = PluginWithWheel("PSWBMW", out _);

            // Alive for the frame's first two reads (top-of-frame capture and
            // the Enabled announcement), unpublished by the revalidation.
            int calls = 0;
            inst.PluginResolver = () => ++calls <= 2 ? plugin : null;

            var data = new GameData();
            inst.DataUpdate(null, ref data);

            Assert.Equal(0, host.DisplayCount);
        }

        [Fact]
        public void FinalizeRace_TheFrameThatSeesThePluginGone_StillDarkensTheWheel()
        {
            // FinalizePlugin unpublishes the singleton before it blanks. A
            // frame landing in that window takes the disconnect edge itself --
            // and must blank, because BlankOutput afterwards sees the device as
            // no longer driven and correctly does nothing. Whichever side wins
            // the race, the wheel goes dark exactly once.
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => plugin;

            var data = new GameData();
            inst.DataUpdate(null, ref data);          // connected, driving

            inst.PluginResolver = () => null;         // finalize has unpublished
            inst.DataUpdate(null, ref data);          // the in-flight frame
            Assert.Equal(1, host.StopDrivingCount);   // ...darkens the wheel

            inst.BlankOutput();                       // finalize's own pass
            Assert.Equal(1, host.StopDrivingCount);   // nothing left to do
        }

        [Fact]
        public void PluginGoingAway_DarkensTheDeviceItWasDriving()
        {
            // Disabling FanaBridge should leave the wheel the way switching the
            // device off does. The device cannot notice on its own: by teardown
            // its updates have stopped, so the plugin has to ask.
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => plugin;

            var data = new GameData();
            inst.DataUpdate(null, ref data);
            Assert.True(host.DisplayCount > 0);

            inst.BlankOutput();

            Assert.Equal(1, host.StopDrivingCount);
        }

        [Fact]
        public void PluginGoingAway_LeavesAnUndrivenDeviceAlone()
        {
            // Nothing was lit, so there is nothing to darken -- and blanking it
            // anyway would make teardown wait on a driver that never ran.
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            inst.PluginResolver = () => null;

            inst.BlankOutput();

            Assert.Equal(0, host.StopDrivingCount);
        }

        [Fact]
        public void SwitchedBackOn_ResumesDrivingItsLeds()
        {
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => plugin;

            var data = new GameData();
            inst.Enabled = false;
            inst.DataUpdate(null, ref data);
            Assert.Equal(0, host.DisplayCount);

            inst.Enabled = true;
            inst.DataUpdate(null, ref data);

            Assert.True(host.DisplayCount > 0);
        }

        [Fact]
        public void PluginWithoutCore_ReportsScanning()
        {
            var inst = InstanceFor("PSWBMW");
            var bare = new FanatecPlugin();   // Init never ran — no wheelbase
            inst.PluginResolver = () => bare;

            Assert.Equal(DeviceState.Scanning, inst.GetDeviceState());
        }

        [Fact]
        public void MatchingSettledIdentity_ReportsConnected()
        {
            var inst = InstanceFor("PSWBMW");
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => plugin;

            Assert.Equal(DeviceState.Connected, inst.GetDeviceState());
        }

        [Theory]
        [InlineData(0x00, DeviceState.Connected)]
        // A module with a device of its own on this hub.
        [InlineData(0x01, DeviceState.Scanning)]
        // A module nobody knows.
        [InlineData(0x03, DeviceState.Scanning)]
        public void AHubsOwnDevice_ConnectsOnlyWithNoModuleFitted(byte module, DeviceState expected)
        {
            var inst = InstanceFor("CSUHV2");
            var t = new FakeTransport();
            var clock = new Clock();
            var wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());
            var frame = Ff08(0x0C, FanatecDeviceTables.Hubs.First(kv => kv.Value == "CSUHV2").Key);
            frame[FanatecIdentity.OffModule] = module;
            t.Identity.Enqueue(frame);
            clock.T += 10;
            wheelbase.UpdateIdentity();
            clock.T += 250;
            Assert.True(wheelbase.UpdateIdentity());
            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wheelbase, false);
            inst.PluginResolver = () => plugin;

            Assert.Equal(expected, inst.GetDeviceState());
        }

        // A module goes onto a hub that has a display of its own. SimHub runs
        // the two devices on separate threads, so the hub's own device can
        // blank after the hub + module device has drawn.
        [Fact]
        public void AModuleFittedToAHub_TheDisplayIsNotLeftBlank()
        {
            var t = new FakeTransport();
            var clock = new Clock();
            var wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());
            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder: true);

            void Attach(byte[] frame)
            {
                t.Identity.Enqueue(frame);
                clock.T += 10;
                wheelbase.UpdateIdentity();
                clock.T += 250;
                Assert.True(wheelbase.UpdateIdentity());
            }

            FanatecWheelDeviceInstance Device(string? module)
            {
                var profile = WheelProfileStore.Resolve("CSUHV2", module, null, out _);
                Assert.NotNull(profile);
                var config = new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) };
                return new FanatecWheelDeviceInstance(config) { PluginResolver = () => plugin };
            }

            var hub = Device(null);
            var hubWithModule = Device("PBMR");
            var data = RunningData("3");

            Attach(Ff08(0x0C, FanatecDeviceTables.Hubs.First(kv => kv.Value == "CSUHV2").Key));
            hub.DataUpdate(null, ref data);
            byte[] gear = DisplayFrames(t).Last();
            Assert.NotEqual(SevenSegment.Blank, gear[6]);

            Attach(HubFrame("CSUHV2", "PBMR"));
            hubWithModule.DataUpdate(null, ref data);
            hub.DataUpdate(null, ref data);
            Assert.Equal(SevenSegment.Blank, DisplayFrames(t).Last()[6]);

            hubWithModule.DataUpdate(null, ref data);

            Assert.Equal(gear, DisplayFrames(t).Last());
        }

        [Fact]
        public void MismatchedIdentity_ReportsScanning()
        {
            var inst = InstanceFor("PSWBMW");
            // Any other recognized wheel — resolved from the table, not guessed.
            string other = FanatecDeviceTables.Wheels.Values.First(v => v != "PSWBMW");
            var plugin = PluginWithWheel(other, out _);
            inst.PluginResolver = () => plugin;

            Assert.Equal(DeviceState.Scanning, inst.GetDeviceState());
        }

        [Fact]
        public void ProfileWithoutWheelCode_DoesNotClaimAnUnrecognizedRim()
        {
            byte unknownWire = Enumerable.Range(1, 254).Select(i => (byte)i)
                .First(w => !FanatecDeviceTables.Wheels.ContainsKey(w)
                         && !FanatecDeviceTables.Hubs.ContainsKey(w));
            var t = new FakeTransport();
            var clock = new Clock();
            var wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());
            t.Identity.Enqueue(Ff08(0x0C, unknownWire));
            clock.T += 10;
            wheelbase.UpdateIdentity();
            clock.T += 250;
            wheelbase.UpdateIdentity();
            Assert.True(wheelbase.WheelDetected);
            Assert.Null(wheelbase.WheelCode);

            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wheelbase);
            var builtIn = WheelProfileStore.FindByWheelType("PSWBMW");
            Assert.NotNull(builtIn);
            var noMatch = new WheelProfile { Id = "hand-written", Match = null, Leds = builtIn!.Leds };
            var inst = new FanatecWheelDeviceInstance(new DeviceConfig
            {
                Profile = noMatch,
                Capabilities = new WheelCapabilities(noMatch),
            });
            inst.PluginResolver = () => plugin;

            Assert.Equal(DeviceState.Scanning, inst.GetDeviceState());
        }

        [Fact]
        public void SettlingIdentity_ReportsScanning_UntilCommitted()
        {
            // Mid-transition output suppression: while a changed reading is still
            // settling the device must NOT present as Connected, or LED/display
            // writes would land on a half-(re)connected wheel.
            var t = new FakeTransport();
            var clock = new Clock();
            var wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());
            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wheelbase);

            var inst = InstanceFor("PSWBMW");
            inst.PluginResolver = () => plugin;

            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 10;
            wheelbase.UpdateIdentity();              // offered — still settling
            Assert.Equal(DeviceState.Scanning, inst.GetDeviceState());

            clock.T += 250;
            wheelbase.UpdateIdentity();              // committed
            Assert.Equal(DeviceState.Connected, inst.GetDeviceState());
        }

        // ── Add-device picker detection (issue #139) ───────────────────────

        private static DeviceConfig ConfigFor(string wheelType, string? moduleType = null) =>
            new DeviceConfig
            {
                Profile = new WheelProfile
                {
                    Id = wheelType + (moduleType == null ? "" : "_" + moduleType),
                    Match = new ProfileMatch { WheelType = wheelType, ModuleType = moduleType },
                },
            };

        // A plugin whose wheelbase has read one FF 08 frame, settled or not.
        private static FanatecPlugin PluginWithFrame(byte[] frame, bool settle = true)
        {
            var t = new FakeTransport();
            var clock = new Clock();
            var wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());
            t.Identity.Enqueue(frame);
            clock.T += 10;
            wheelbase.UpdateIdentity();
            if (settle)
            {
                clock.T += 250;
                Assert.True(wheelbase.UpdateIdentity());
            }
            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder: false);
            return plugin;
        }

        private static byte[] HubFrame(string hub, string module)
        {
            var frame = Ff08(0x0C, FanatecDeviceTables.Hubs.First(kv => kv.Value == hub).Key);
            frame[FanatecIdentity.OffModule] =
                FanatecDeviceTables.Modules.First(kv => kv.Value == module).Key;
            return frame;
        }

        private static DeviceDescriptor Detect(DeviceConfig config, Func<FanatecPlugin?> resolve)
        {
            var descriptor = new DeviceDescriptor();
            FanatecDevicesRegistry.ApplyDetection(descriptor, config, resolve!);
            return descriptor;
        }

        // SimHub's rule for "Devices found on your system", given the base's USB
        // ID is present: a matching detection ID, and CompatibilityTest (if set).
        private static bool Found(DeviceDescriptor d) =>
            d.DetectionDescriptors.Any(u => u.iVID == 0x0EB7 && u.iPID == 0x0020)
            && (d.CompatibilityTest?.Invoke() ?? true);

        [Fact]
        public void Detection_NoPlugin_IsNeverFound()
        {
            var d = Detect(ConfigFor("PSWBMW"), () => null);

            Assert.Empty(d.DetectionDescriptors);
            Assert.False(Found(d));
        }

        [Fact]
        public void Detection_NoBaseConnected_IsNeverFound()
        {
            var bare = new FanatecPlugin();   // Init never ran — no wheelbase
            var d = Detect(ConfigFor("PSWBMW"), () => bare);

            Assert.Empty(d.DetectionDescriptors);
            Assert.False(Found(d));
        }

        [Fact]
        public void Detection_UsesTheConnectedBasesUsbId()
        {
            var plugin = PluginWithWheel("PSWBMW", out _);
            var d = Detect(ConfigFor("PSWBMW"), () => plugin);

            var usb = Assert.Single(d.DetectionDescriptors);
            Assert.Equal(0x0EB7, usb.iVID);
            Assert.Equal(0x0020, usb.iPID);   // FakeBus's base
            Assert.True(usb.IgnoreForArduino);
        }

        [Fact]
        public void Detection_OnlyTheAttachedWheelIsFound()
        {
            var plugin = PluginWithWheel("PSWBMW", out _);
            string other = FanatecDeviceTables.Wheels.Values.First(v => v != "PSWBMW");

            Assert.True(Found(Detect(ConfigFor("PSWBMW"), () => plugin)));
            var otherDevice = Detect(ConfigFor(other), () => plugin);
            Assert.Empty(otherDevice.DetectionDescriptors);
            Assert.False(Found(otherDevice));
        }

        [Fact]
        public void Detection_HubWithModule_OnlyTheExactPairIsFound()
        {
            var plugin = PluginWithFrame(HubFrame("PHUB", "PBME"));

            Assert.True(Found(Detect(ConfigFor("PHUB", "PBME"), () => plugin)));
            Assert.False(Found(Detect(ConfigFor("PHUB"), () => plugin)));
            Assert.False(Found(Detect(ConfigFor("PHUB", "PBMR"), () => plugin)));
        }

        [Fact]
        public void Detection_FirstIdentityStillSettling_IsNotFound()
        {
            var plugin = PluginWithFrame(Ff08(0x0C, WheelWire("PSWBMW")), settle: false);

            Assert.False(Found(Detect(ConfigFor("PSWBMW"), () => plugin)));
        }

        [Fact]
        public void Detection_ChangeAfterThePickerOpens_ListsNeitherWheel()
        {
            // A wheel swapped while the picker scans must not add a second entry:
            // only the wheel attached at registration has a USB ID, and the live
            // check drops it once it's gone.
            string other = FanatecDeviceTables.Wheels.Values.First(v => v != "PSWBMW");
            FanatecPlugin? current = PluginWithWheel("PSWBMW", out _);
            var registered = Detect(ConfigFor("PSWBMW"), () => current);
            var swappedTo = Detect(ConfigFor(other), () => current);
            Assert.True(Found(registered));

            current = PluginWithWheel(other, out _);
            Assert.False(Found(registered));
            Assert.False(Found(swappedTo));

            current = null;
            Assert.False(Found(registered));
        }

        [Fact]
        public void Detection_ThrowingResolver_IsNotFound_AndDoesNotThrow()
        {
            var d = Detect(ConfigFor("PSWBMW"), () => throw new InvalidOperationException());

            Assert.Empty(d.DetectionDescriptors);
            Assert.False(Found(d));
        }

        [Fact]
        public void Detection_ThrowingResolverAfterRegistration_FailsTheCheck()
        {
            bool fail = false;
            var plugin = PluginWithWheel("PSWBMW", out _);
            var d = Detect(ConfigFor("PSWBMW"),
                () => fail ? throw new InvalidOperationException() : plugin);

            fail = true;
            Assert.False(d.CompatibilityTest());
        }

        // Both guards are tested from a committed match, so the old identity is
        // still cached and only the guard can turn the answer.
        [Fact]
        public void AttachedWheel_SwapStillSettling_IsScanning_AndNotFound()
        {
            var plugin = PluginWithWheel("PSWBMW", out var wheelbase, out var transport,
                withDisplayEncoder: false);
            var inst = InstanceFor("PSWBMW");
            inst.PluginResolver = () => plugin;
            var d = Detect(ConfigFor("PSWBMW"), () => plugin);
            Assert.Equal(DeviceState.Connected, inst.GetDeviceState());
            Assert.True(Found(d));

            string other = FanatecDeviceTables.Wheels.Values.First(v => v != "PSWBMW");
            transport.Identity.Enqueue(Ff08(0x0C, WheelWire(other)));
            wheelbase.UpdateIdentity();
            Assert.False(wheelbase.IdentityStable);
            Assert.Equal("PSWBMW", wheelbase.WheelCode);

            Assert.Equal(DeviceState.Scanning, inst.GetDeviceState());
            Assert.False(Found(d));
        }

        [Fact]
        public void AttachedWheel_TransportDropped_IsScanning_AndNotFound()
        {
            var plugin = PluginWithWheel("PSWBMW", out var wheelbase, out var transport,
                withDisplayEncoder: false);
            var inst = InstanceFor("PSWBMW");
            inst.PluginResolver = () => plugin;
            var d = Detect(ConfigFor("PSWBMW"), () => plugin);
            Assert.True(Found(d));

            transport.Connected = false;
            Assert.Equal("PSWBMW", wheelbase.WheelCode);

            Assert.Equal(DeviceState.Scanning, inst.GetDeviceState());
            Assert.False(Found(d));
        }

        [Fact]
        public void Registration_ListsOnlyTheAttachedDevice()
        {
            var plugin = PluginWithWheel("PSWBMW", out _);

            var descriptors = new FanatecDevicesRegistry().GetDevices(() => plugin).ToList();

            Assert.True(descriptors.Count > 1);
            var withUsbId = Assert.Single(descriptors, d => d.DetectionDescriptors.Any());
            Assert.Equal("Fanatec_PSWBMW", withUsbId.DeviceTypeID);
            Assert.True(Found(withUsbId));
        }

        [Fact]
        public void Registration_AttachmentChangingMidLoop_StillListsOneDevice()
        {
            // Registration reads the plugin once per device, in BuildConfigs order.
            var configs = FanatecDevicesRegistry.BuildConfigs().ToList();
            var wheels = configs
                .Where(c => c.ModuleCode == null && FanatecDeviceTables.Wheels.Values.Contains(c.WheelCode))
                .Take(2).ToList();
            int firstIndex = configs.FindIndex(c => c.DeviceTypeId == wheels[0].DeviceTypeId);
            var first = PluginWithWheel(wheels[0].WheelCode, out _);
            var second = PluginWithWheel(wheels[1].WheelCode, out _);
            int calls = 0;

            var descriptors = new FanatecDevicesRegistry()
                .GetDevices(() => calls++ <= firstIndex ? first : second).ToList();

            var withUsbId = Assert.Single(descriptors, d => d.DetectionDescriptors.Any());
            Assert.Equal(wheels[0].DeviceTypeId, withUsbId.DeviceTypeID);
        }

        [Fact]
        public void Registration_WithoutAPlugin_ListsNothing()
        {
            var descriptors = new FanatecDevicesRegistry().GetDevices(() => null).ToList();

            Assert.NotEmpty(descriptors);
            Assert.All(descriptors, d => Assert.Empty(d.DetectionDescriptors));
        }

        // ── Generation guard (DataUpdate) ──────────────────────────────────

        [Fact]
        public void FirstDataUpdate_BindsTheCurrentGeneration()
        {
            var inst = InstanceFor("PSWBMW");
            var pluginA = PluginWithWheel(null, out _);   // no wheel → Scanning path
            inst.PluginResolver = () => pluginA;

            var data = new GameData();
            inst.DataUpdate(null, ref data);

            Assert.Same(pluginA, inst.BoundPluginForTest);
        }

        [Fact]
        public void PluginReplaced_RebindsToTheNewGeneration()
        {
            // The issue-#37 core case: SimHub keeps the DeviceInstance alive while
            // the plugin is replaced; cached drivers bound to the old (disposed)
            // core must be dropped and the instance re-bound to the new one.
            var inst = InstanceFor("PSWBMW");
            var pluginA = PluginWithWheel(null, out _);
            var pluginB = PluginWithWheel(null, out _);

            var data = new GameData();
            inst.PluginResolver = () => pluginA;
            inst.DataUpdate(null, ref data);
            Assert.Same(pluginA, inst.BoundPluginForTest);

            inst.PluginResolver = () => pluginB;
            inst.DataUpdate(null, ref data);
            Assert.Same(pluginB, inst.BoundPluginForTest);
        }

        [Fact]
        public void ResolveCurrentCapabilities_PluginReplacedBeforeDataUpdate_UsesNewGeneration()
        {
            var inst = InstanceFor("PSWBMW");
            var pluginA = PluginWithWheel(null, out _);
            var pluginB = PluginWithWheel("PSWBMW", out _);

            var data = new GameData();
            inst.PluginResolver = () => pluginA;
            inst.DataUpdate(null, ref data);
            Assert.Same(pluginA, inst.BoundPluginForTest);

            // SimHub can build the LEDs tab after the singleton changes but before
            // its next DataUpdate. The notice must resolve through the new singleton,
            // not through the generation that still owns the cached drivers.
            inst.PluginResolver = () => pluginB;

            // pluginA has no wheel, so it would answer with the registered
            // capabilities; only pluginB's live resolution is this instance.
            var caps = inst.ResolveCurrentCapabilities();
            Assert.Same(pluginB.CurrentCapabilities, caps);
            Assert.Equal("PSWBMW", caps.Profile?.Id);
        }

        [Fact]
        public void SameIdUserProfile_WinsInEveryResolutionPath()
        {
            // Issue #81: the id index, runtime resolution, registration and the
            // per-device capability lookup must all pick the same profile. The
            // user profile spells the wheel code in lower case, so it also shows
            // the code is canonicalized on load and the DeviceTypeID stays the
            // canonical one.
            using var profiles = new TempUserProfiles();
            using var settings = NoPersistedSettings();
            profiles.Write("fb81-same-id.json", "PSWBMW", "pswbmw", revLeds: 5);
            profiles.Reload();
            var user = WheelProfileStore.GetById("PSWBMW", ProfileSource.User);
            Assert.NotNull(user);

            Assert.Same(user, WheelProfileStore.GetById("PSWBMW"));
            Assert.Same(user, WheelProfileStore.FindByWheelType("PSWBMW"));

            var config = Assert.Single(FanatecDevicesRegistry.BuildConfigs(),
                c => c.WheelCode == "PSWBMW");
            Assert.Equal("Fanatec_PSWBMW", config.DeviceTypeId);
            Assert.Same(user, config.Profile);
            Assert.Equal(5, config.Capabilities.AllLedCount);

            var attached = PluginWithWheel("PSWBMW", out _);
            Assert.Same(user, attached.ResolveCapsFor(config).Profile);
            var detached = PluginWithWheel(null, out _);
            Assert.Same(user, detached.ResolveCapsFor(config).Profile);
        }

        // Points the registration-time settings reader at a file that doesn't
        // exist, so no persisted override from the machine leaks into a test.
        private static IDisposable NoPersistedSettings()
        {
            PersistedPluginSettings.SettingsPathResolver =
                () => Path.Combine(Path.GetTempPath(), "fanabridge-no-settings-" + Guid.NewGuid() + ".json");
            return new RestoreSettingsPath();
        }

        private sealed class RestoreSettingsPath : IDisposable
        {
            public void Dispose() =>
                PersistedPluginSettings.SettingsPathResolver = PersistedPluginSettings.DefaultSettingsPath;
        }

        [Fact]
        public void AttachedDeviceRegistrationCaps_AreTheAttachedDevicesOwn()
        {
            // #134: the restart notice compares the active profile with what the
            // attached device's tabs were built from: that device's registration
            // capabilities, not the live ones, and not another device's.
            var plugin = PluginWithWheel("PSWBMW", out _);
            var other = InstanceFor("CSLSWGT3");
            var attached = InstanceFor("PSWBMW");
            plugin.RegisterDeviceInstance(other);
            plugin.RegisterDeviceInstance(attached);

            var registered = plugin.GetAttachedDeviceRegistrationCaps();

            Assert.Same(attached.Config.Capabilities, registered);
            Assert.NotSame(plugin.CurrentCapabilities, registered);
        }

        [Fact]
        public void AttachedDeviceRegistrationCaps_AreNull_WhenTheAttachedDeviceIsNotAdded()
        {
            var plugin = PluginWithWheel("PSWBMW", out _);
            plugin.RegisterDeviceInstance(InstanceFor("CSLSWGT3"));

            Assert.Null(plugin.GetAttachedDeviceRegistrationCaps());
        }

        [Fact]
        public void AttachedDeviceRegistrationCaps_AreNull_WithNoWheelAttached()
        {
            var plugin = PluginWithWheel(null, out _);
            plugin.RegisterDeviceInstance(InstanceFor("PSWBMW"));

            Assert.Null(plugin.GetAttachedDeviceRegistrationCaps());
        }

        [Fact]
        public void PluginGoneThenBack_KeepsLastBinding_WhileGone()
        {
            // The A → null → A sequence (plugin torn down mid-restart): with no
            // current generation there is nothing to rebind against — the guard
            // must neither rebind nor clear, and the state reports Scanning
            // (never Disabled; see NoPlugin_ReportsScanning_NotDisabled).
            var inst = InstanceFor("PSWBMW");
            var pluginA = PluginWithWheel(null, out _);

            var data = new GameData();
            inst.PluginResolver = () => pluginA;
            inst.DataUpdate(null, ref data);

            inst.PluginResolver = () => null;
            inst.DataUpdate(null, ref data);
            Assert.Same(pluginA, inst.BoundPluginForTest);   // unchanged while gone
            Assert.Equal(DeviceState.Scanning, inst.GetDeviceState());

            inst.PluginResolver = () => pluginA;
            inst.DataUpdate(null, ref data);
            Assert.Same(pluginA, inst.BoundPluginForTest);   // same generation — no rebind
        }

        [Fact]
        public void SameGeneration_RepeatedUpdates_DoNotRebind()
        {
            var inst = InstanceFor("PSWBMW");
            var pluginA = PluginWithWheel(null, out _);
            inst.PluginResolver = () => pluginA;

            var data = new GameData();
            inst.DataUpdate(null, ref data);
            inst.DataUpdate(null, ref data);
            inst.DataUpdate(null, ref data);

            Assert.Same(pluginA, inst.BoundPluginForTest);
        }


        // ── Settings persistence (device settings wipe) ────────────────────
        //
        // SimHub rewrites each device's settings file from GetSettings() on every
        // save, wholesale, and it does so even while the plugin is disabled.
        // These cover the device's part of that: it must be able to describe its
        // settings with no runtime at all, and must never hand SimHub a document
        // it knows is incomplete. The composition rules themselves are pinned in
        // FanatecDeviceSettingsTests.

        private static JObject FullDocument() => new JObject
        {
            ["ledModuleSettings"] = new JObject { ["Brightness"] = 80.0 },
            ["leds"] = new JObject { ["activeProfileId"] = "profile-abc" },
            ["buttons"] = new JObject { ["activeProfileId"] = "buttons-1" },
            ["encoders"] = JValue.CreateNull(),
            ["matrix"] = JValue.CreateNull(),
            ["raw"] = new JObject { ["activeProfileId"] = "raw-1" },
            ["wheelType"] = "PSWBMW",
            ["moduleType"] = "",
            ["displayMode"] = "Speed",
            ["idleDisplayMode"] = "Blank",
            ["idleDisplayMinutes"] = 15,
            ["itmEnabled"] = true,
            ["itmShowLapTotal"] = false,
            ["itmShowPositionTotal"] = true,
            ["itmShowClassPosition"] = false,
            ["itmDefaultPage"] = 3,
            ["itmKeepOnDuringGame"] = true,
            ["futureExtension"] = new JObject { ["nested"] = "keep-me" },
        };

        private static FanatecWheelDeviceInstance InstanceWith(
            FakeLedModuleHost host, string wheelCode = "PSWBMW")
        {
            var profile = WheelProfileStore.FindByWheelType(wheelCode);
            Assert.NotNull(profile);
            var config = new DeviceConfig
            {
                Profile = profile,
                Capabilities = new WheelCapabilities(profile),
            };
            return new FanatecWheelDeviceInstance(config, null, host);
        }

        [Fact]
        public void PluginUnavailable_StillSerializesTheWholeDocument()
        {
            // The wipe: SimHub saved a device while FanaBridge was disabled and
            // got back a document with no LED data, which replaced the file.
            var inst = InstanceWith(new FakeLedModuleHost());
            inst.PluginResolver = () => null;
            var doc = FullDocument();

            inst.SetSettings(doc, isDefault: false);
            var saved = inst.GetSettings(false, false);

            Assert.True(JToken.DeepEquals(doc, saved),
                "saving with no runtime must reproduce the loaded document, got: " + saved);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void PluginUnavailable_EveryFlagCombination_IsComplete(
            bool forTemplate, bool forDefaultSettings)
        {
            var inst = InstanceWith(new FakeLedModuleHost());
            inst.PluginResolver = () => null;

            inst.SetSettings(FullDocument(), isDefault: false);
            var saved = (JObject)inst.GetSettings(forTemplate, forDefaultSettings)!;

            Assert.NotNull(saved["ledModuleSettings"]);
            Assert.Equal("keep-me", (string?)saved["futureExtension"]?["nested"]);
        }

        // ── Wheel power-on lighting ────────────────────────────────────────

        // Button reports sent with the save flag: colors (byte 27) or brightness (byte 18).
        private static int PowerOnSaves(FakeTransport t) =>
            t.Col03Sent.Count(r => r.Length == 64 && r[0] == 0xFF && r[1] == 0x01
                && ((r[2] == 0x02 && r[27] == 1) || (r[2] == 0x03 && r[18] == 1)));

        [Fact]
        public void PowerOnLighting_IsSavedOnce_WhenTheWheelFirstConnects()
        {
            // A wheel FanaBridge has never saved to may still hold the black an
            // older build left there, so the setting is written on first sight.
            var inst = InstanceWithHost("PSWBMW", new FakeLedModuleHost());
            var plugin = PluginWithWheel("PSWBMW", out _, out var transport, withDisplayEncoder: false);
            plugin.InstallEncodersForTest();
            inst.PluginResolver = () => plugin;
            inst.PowerOnLightingSaveDelay = TimeSpan.Zero;

            var data = new GameData();
            inst.DataUpdate(null, ref data);
            inst.DataUpdate(null, ref data);

            Assert.Equal(2, PowerOnSaves(transport));
            Assert.NotNull(inst.SettingsForTest.Current.ButtonLighting.SavedToWheel);
            Assert.Equal(PowerOnLightingStatus.Saved, inst.GetPowerOnLightingStatus());
        }

        [Fact]
        public void PowerOnLighting_WaitsForEditsToSettle_ThenSavesTheNewColors()
        {
            var inst = InstanceWithHost("PSWBMW", new FakeLedModuleHost());
            var plugin = PluginWithWheel("PSWBMW", out _, out var transport, withDisplayEncoder: false);
            plugin.InstallEncodersForTest();
            inst.PluginResolver = () => plugin;
            inst.PowerOnLightingSaveDelay = TimeSpan.Zero;
            var data = new GameData();
            inst.DataUpdate(null, ref data);
            int initial = PowerOnSaves(transport);

            inst.PowerOnLightingSaveDelay = TimeSpan.FromHours(1);
            var settings = inst.SettingsForTest;
            var current = settings.Current.ButtonLighting;
            settings.UpdateButtonLighting(new ButtonLightingSettings(
                new[] { "#0000FF" }, null, current.WhileRunning, current.OnExit, current.SavedToWheel));
            inst.DataUpdate(null, ref data);
            Assert.Equal(initial, PowerOnSaves(transport));
            Assert.Equal(PowerOnLightingStatus.Saving, inst.GetPowerOnLightingStatus());

            inst.PowerOnLightingSaveDelay = TimeSpan.Zero;
            inst.DataUpdate(null, ref data);
            Assert.Equal(initial + 2, PowerOnSaves(transport));
            Assert.Equal(PowerOnLightingStatus.Saved, inst.GetPowerOnLightingStatus());

            // The first button's new color is what was saved.
            var savedColors = transport.Col03Sent.Last(r => r[0] == 0xFF && r[1] == 0x01 && r[2] == 0x02 && r[27] == 1);
            ushort blue = ColorHelper.ToRgb565Premultiplied(System.Drawing.Color.FromArgb(0, 0, 255));
            Assert.Equal(new[] { (byte)(blue >> 8), (byte)blue }, savedColors.Skip(3).Take(2));
        }

        [Fact]
        public void PowerOnLighting_AsksForTheNextFrameToBeDrawn_AfterASave()
        {
            // The save shows live, so SimHub's unchanged next frame must still go out.
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            var plugin = PluginWithWheel("PSWBMW", out _, out _, withDisplayEncoder: false);
            plugin.InstallEncodersForTest();
            inst.PluginResolver = () => plugin;
            inst.PowerOnLightingSaveDelay = TimeSpan.Zero;

            var data = new GameData();
            inst.DataUpdate(null, ref data);

            Assert.Equal(1, host.RepaintCount);
        }

        [Fact]
        public void PowerOnLighting_FailedSave_ForgetsWhatTheWheelHolds_AndIsRetried()
        {
            var inst = InstanceWithHost("PSWBMW", new FakeLedModuleHost());
            var plugin = PluginWithWheel("PSWBMW", out _, out var transport, withDisplayEncoder: false);
            plugin.InstallEncodersForTest();
            inst.PluginResolver = () => plugin;
            inst.PowerOnLightingSaveDelay = TimeSpan.Zero;
            var data = new GameData();
            inst.DataUpdate(null, ref data);
            var saved = inst.SettingsForTest.Current.ButtonLighting.SavedToWheel;
            Assert.NotNull(saved);

            // A change whose save isn't delivered may still have reached the
            // wheel in part, so the old record can't stand either.
            transport.AcceptCol03 = false;
            var settings = inst.SettingsForTest;
            settings.UpdateButtonLighting(settings.Current.ButtonLighting.WithOnExit(ButtonLightingSettings.Off));
            inst.DataUpdate(null, ref data);
            Assert.Null(settings.Current.ButtonLighting.SavedToWheel);
            Assert.Equal(PowerOnLightingStatus.Saving, inst.GetPowerOnLightingStatus());

            // Not retried until the retry delay has passed.
            transport.AcceptCol03 = true;
            int failed = PowerOnSaves(transport);
            inst.DataUpdate(null, ref data);
            Assert.Equal(failed, PowerOnSaves(transport));

            inst.PowerOnLightingRetryDelay = TimeSpan.Zero;
            inst.DataUpdate(null, ref data);
            Assert.Equal(PowerOnLightingStatus.Saved, inst.GetPowerOnLightingStatus());
        }

        [Fact]
        public void PowerOnLighting_IsNotSaving_WhileTheDeviceIsSwitchedOff()
        {
            var inst = InstanceWithHost("PSWBMW", new FakeLedModuleHost());
            var plugin = PluginWithWheel("PSWBMW", out _, out var transport, withDisplayEncoder: false);
            plugin.InstallEncodersForTest();
            inst.PluginResolver = () => plugin;
            inst.PowerOnLightingSaveDelay = TimeSpan.Zero;
            inst.Enabled = false;

            var data = new GameData();
            inst.DataUpdate(null, ref data);

            Assert.Equal(0, PowerOnSaves(transport));
            Assert.Equal(PowerOnLightingStatus.WaitingForWheel, inst.GetPowerOnLightingStatus());
        }

        [Fact]
        public void PowerOnLighting_IsNotSaved_ToAnotherWheel()
        {
            var inst = InstanceWithHost("PSWBMW", new FakeLedModuleHost());
            var plugin = PluginWithWheel("GTSWX", out _, out var transport, withDisplayEncoder: false);
            plugin.InstallEncodersForTest();
            inst.PluginResolver = () => plugin;
            inst.PowerOnLightingSaveDelay = TimeSpan.Zero;

            var data = new GameData();
            inst.DataUpdate(null, ref data);

            Assert.Equal(0, PowerOnSaves(transport));
            Assert.Null(inst.SettingsForTest.Current.ButtonLighting.SavedToWheel);
            Assert.Equal(PowerOnLightingStatus.WaitingForWheel, inst.GetPowerOnLightingStatus());
        }

        [Fact]
        public void ButtonLighting_ReachesTheLedModule_OnLoadAndOnEdit()
        {
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            Assert.Same(ButtonLightingSettings.Default, host.AppliedButtonLighting);

            var settings = inst.SettingsForTest;
            var edited = settings.Current.ButtonLighting.WithWhileRunning(ButtonLightingSettings.InGame);
            settings.UpdateButtonLighting(edited);

            Assert.Same(edited, host.AppliedButtonLighting);
        }

        [Fact]
        public void PluginUnavailable_TheDeviceStillOwnsItsSettings()
        {
            // Editing what a device stores does not need its hardware. Hiding
            // the settings while disabled left users unable to see settings
            // that were still being saved.
            var inst = InstanceWith(new FakeLedModuleHost());
            inst.PluginResolver = () => null;

            Assert.NotNull(inst.SettingsForTest);
            Assert.Equal(DeviceState.Scanning, inst.GetDeviceState());
        }

        // A panel factory that yields placeholder controls, so tab composition
        // can be asserted without standing up the real WPF panels.
        private sealed class StubPanelFactory : IDevicePanelFactory
        {
            public System.Windows.Controls.Control CreateScreenPanel(
                DisplaySettings settings, DisplayType display, byte itmDeviceId, bool hasLogoScreens, Action settingsChanged)
                => new System.Windows.Controls.ContentControl();

            public System.Windows.Controls.Control CreateTuningPanel(FanatecDeviceSettings settings)
                => new System.Windows.Controls.ContentControl();

            public System.Windows.Controls.Control CreateButtonLightingSection(
                FanatecDeviceSettings settings, DeviceConfig config, Func<PowerOnLightingStatus> status)
                => new System.Windows.Controls.ContentControl();
        }

        [Fact]
        public void PluginUnavailable_StillOffersEveryTab()
        {
            // SimHub composes a device's settings pane once and caches it for
            // the instance's lifetime, with nothing to rebuild it. A pane built
            // while the plugin was away therefore used to stay empty for the
            // rest of the session -- re-enabling did not bring the tabs back,
            // only restarting SimHub did. Composition must not depend on the
            // plugin at all.
            //
            // Runs on its own STA thread: the tabs are real WPF controls, and
            // xUnit hands tests whichever pooled thread is free.
            var titles = OnStaThread(() =>
            {
                var host = new FakeLedModuleHost
                {
                    EditControlForTest = new System.Windows.Controls.ContentControl(),
                };
                var profile = WheelProfileStore.FindByWheelType("PSWBMW");
                var inst = new FanatecWheelDeviceInstance(
                    new DeviceConfig
                    {
                        Profile = profile,
                        Capabilities = new WheelCapabilities(profile),
                    },
                    new StubPanelFactory(),
                    host);
                inst.PluginResolver = () => null;

                return inst.GetSettingsControls().Select(c => c.Title).ToList();
            });

            Assert.Contains("LEDs", titles);
            Assert.Contains("Screen", titles);
        }

        /// <summary>Runs <paramref name="body"/> on a fresh STA thread, rethrowing anything it threw.</summary>
        private static T OnStaThread<T>(Func<T> body)
        {
            T result = default!;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;

            var thread = new System.Threading.Thread(() =>
            {
                try { result = body(); }
                catch (Exception ex)
                { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
            });
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            thread.Join();

            failure?.Throw();
            return result;
        }

        [Fact]
        public void RejectedSettings_BlockTheSave()
        {
            // A module that could not take its settings holds partial state, so
            // the stored file keeps the last complete copy instead.
            var inst = InstanceWith(new FakeLedModuleHost { AcceptSettings = false });
            inst.PluginResolver = () => null;

            Assert.Throws<InvalidOperationException>(
                () => inst.SetSettings(FullDocument(), isDefault: false));
            Assert.Throws<InvalidOperationException>(() => inst.GetSettings(false, false));
        }

        [Fact]
        public void RejectedSettings_AlsoPauseLedOutput()
        {
            // Driving LEDs from half-applied settings would show the user
            // something they never chose.
            var host = new FakeLedModuleHost { AcceptSettings = false };
            var inst = InstanceWith(host);
            var plugin = PluginWithWheel("PSWBMW", out _);
            inst.PluginResolver = () => plugin;

            Assert.Throws<InvalidOperationException>(
                () => inst.SetSettings(FullDocument(), isDefault: false));

            var data = new GameData();
            inst.DataUpdate(null, ref data);

            Assert.True(inst.SettingsForTest.IsFaulted);
            Assert.Equal(0, host.DisplayCount);
        }

        [Fact]
        public void Defaults_AfterRejectedSettings_MakeTheDeviceSaveableAgain()
        {
            var host = new FakeLedModuleHost { AcceptSettings = false };
            var inst = InstanceWith(host);
            inst.PluginResolver = () => null;
            Assert.Throws<InvalidOperationException>(
                () => inst.SetSettings(FullDocument(), isDefault: false));

            host.AcceptSettings = true;
            inst.LoadDefaultSettings();

            Assert.NotNull(inst.GetSettings(false, false));
        }

        [Fact]
        public void DataUpdate_WithoutEncoders_DoesNotThrowIntoSimHubsFrameLoop()
        {
            // The base class asks for a driver outside its own try/catch, so a
            // driver that cannot be built must return nothing rather than throw.
            var inst = InstanceWith(new FakeLedModuleHost());
            var plugin = PluginWithWheel("PSWBMW", out _);   // connected, but no encoders
            inst.PluginResolver = () => plugin;

            inst.SetSettings(FullDocument(), isDefault: false);

            var data = new GameData();
            inst.DataUpdate(null, ref data);   // must not throw
        }

        [Fact]
        public void DisplayOnlyDevice_SerializesWithoutAnLedModule()
        {
            var profile = WheelProfileStore.FindByWheelType("CSLSWGT3");
            Assert.NotNull(profile);
            var inst = new FanatecWheelDeviceInstance(new DeviceConfig
            {
                Profile = profile,
                Capabilities = new WheelCapabilities(profile),
            });
            inst.PluginResolver = () => null;

            inst.SetSettings(new JObject
            {
                ["wheelType"] = "CSLSWGT3",
                ["displayMode"] = "Speed",
                ["itmDefaultPage"] = 2,
            }, isDefault: false);

            var saved = (JObject)inst.GetSettings(false, false)!;
            Assert.Equal("Speed", (string?)saved["displayMode"]);
            Assert.Equal(2, (int?)saved["itmDefaultPage"]);
        }

        [Fact]
        public void LoadedSettings_ReachTheLiveDisplayView()
        {
            // The display and ITM drivers read a live settings object every
            // frame; settings that only landed in the document would never
            // reach the hardware — so this asserts on that live object, not
            // on what GetSettings re-serializes.
            var inst = InstanceWith(new FakeLedModuleHost());
            inst.PluginResolver = () => null;

            var doc = FullDocument();
            doc["displayMode"] = "Gear";
            doc["itmDefaultPage"] = 5;
            doc["itmShowClassPosition"] = true;
            doc["itmKeepOnDuringGame"] = true;
            doc["idleDisplayMode"] = "ItmPage";
            inst.SetSettings(doc, isDefault: false);

            Assert.Equal("Gear", inst.DisplaySettingsForTest.DisplayMode);
            Assert.Equal(5, inst.DisplaySettingsForTest.ItmDefaultPage);
            Assert.True(inst.DisplaySettingsForTest.ItmShowClassPosition);
            Assert.True(inst.DisplaySettingsForTest.ItmKeepOnDuringGame);
            Assert.Equal("ItmPage", inst.DisplaySettingsForTest.IdleDisplayMode);
        }

        [Fact]
        public void SavedDeviceWithoutClassPosition_LoadsWithSettingOff()
        {
            var inst = InstanceWith(new FakeLedModuleHost());
            inst.PluginResolver = () => null;

            var doc = FullDocument();
            doc.Remove("itmShowClassPosition");
            inst.SetSettings(doc, isDefault: false);

            Assert.False(inst.DisplaySettingsForTest.ItmShowClassPosition);
            var saved = (JObject)inst.GetSettings(false, false)!;
            Assert.Equal(false, (bool?)saved["itmShowClassPosition"]);
        }

        [Fact]
        public void KeepOnDuringGame_DefaultsOff_AndReachesLiveLifecycleWithoutRestart()
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            WriteHubProfile(profiles, "wh-itm-keepon.json", "WH_ITM_KEEPON", display: "itm", revLeds: 0);
            profiles.Reload();

            var profile = WheelProfileStore.GetById("WH_ITM_KEEPON");
            Assert.NotNull(profile);
            var inst = new FanatecWheelDeviceInstance(
                new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) });
            var plugin = PluginWithHub("WHEELHUB", out _, out _,
                withDisplayEncoder: true, withAllEncoders: true);
            inst.PluginResolver = () => plugin;

            // Default is off, and a saved document without the key loads with it off.
            Assert.False(inst.DisplaySettingsForTest.ItmKeepOnDuringGame);
            inst.SetSettings(new JObject
            {
                ["wheelType"] = "WHEELHUB",
                ["displayMode"] = "Gear",
                ["itmEnabled"] = true,
            }, isDefault: false);

            var data = RunningData("2");
            inst.DataUpdate(null, ref data);
            var driver = inst.ItmDisplayForTest;
            Assert.NotNull(driver);
            Assert.False(driver!.KeepOnDuringGame);
            Assert.False(driver.Lifecycle.KeepOnDuringGame);

            // Turning it on takes effect on the same live lifecycle without rebuilding the driver.
            inst.DisplaySettingsForTest.ItmKeepOnDuringGame = true;
            inst.SettingsForTest.UpdateDisplay(inst.DisplaySettingsForTest);
            inst.DataUpdate(null, ref data);

            Assert.Same(driver, inst.ItmDisplayForTest);
            Assert.True(driver.KeepOnDuringGame);
            Assert.True(driver.Lifecycle.KeepOnDuringGame);
            Assert.Equal(true, (bool?)((JObject)inst.GetSettings(false, false)!)["itmKeepOnDuringGame"]);
        }

        private static bool ItmSwitch(byte[] r, byte on) =>
            r.Length > 3 && r[1] == 0x05 && r[2] == 0x02 && r[3] == on;

        // An ITM hub with no game running and ITM switched off until one starts.
        private static FanatecWheelDeviceInstance IdleBlankedItmInstance(
            TempUserProfiles profiles, out FanatecWheelbase wheelbase, out FakeTransport transport,
            out string profilePath, string displayMode = "Gear")
        {
            var inst = ItmInstanceWithoutAGame(profiles, out wheelbase, out transport, out profilePath,
                displayMode, "Blank");
            Assert.Contains(transport.Col03Sent, r => ItmSwitch(r, 0));
            Assert.DoesNotContain(transport.Col03Sent, r => ItmSwitch(r, 1));
            return inst;
        }

        private static FanatecWheelDeviceInstance ItmInstanceWithoutAGame(
            TempUserProfiles profiles, out FanatecWheelbase wheelbase, out FakeTransport transport,
            out string profilePath, string displayMode, string idleMode)
        {
            profilePath = WriteHubProfile(profiles, "wh-itm-idle.json", "WH_ITM_IDLE", display: "itm", revLeds: 0);
            profiles.Reload();

            var profile = WheelProfileStore.GetById("WH_ITM_IDLE");
            Assert.NotNull(profile);
            var inst = new FanatecWheelDeviceInstance(
                new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) });
            var plugin = PluginWithHub("WHEELHUB", out wheelbase, out transport,
                withDisplayEncoder: true, withAllEncoders: true);
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject
            {
                ["wheelType"] = "WHEELHUB",
                ["displayMode"] = displayMode,
                ["itmEnabled"] = true,
                ["idleDisplayMode"] = idleMode,
            }, isDefault: false);

            var data = new GameData();                // no game running
            inst.DataUpdate(null, ref data);
            return inst;
        }

        [Fact]
        public void NoGameItmPage_KeepsItmOnWithoutAGame()
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            ItmInstanceWithoutAGame(profiles, out _, out var transport, out _, "Gear", "ItmPage");

            // Brought up as usual: its gate-off is followed by the gate-on.
            Assert.True(ItmSwitch(transport.Col03Sent.Last(r => ItmSwitch(r, 0) || ItmSwitch(r, 1)), 1));
        }

        [Fact]
        public void BlankWhenIdle_SwitchesItmOffWithoutAGame_AndBackOnWhenThePluginGoesAway()
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            var inst = IdleBlankedItmInstance(profiles, out _, out var transport, out _);

            // The wheel keeps the switch, so it must not be left off behind us.
            inst.BlankOutput();

            Assert.Single(transport.Col03Sent, r => ItmSwitch(r, 1));
        }

        [Theory]
        [InlineData("Gear")]
        [InlineData("None")]
        public void BlankWhenIdle_BlanksWhatSwitchingItmOffBringsIntoView_Once(string displayMode)
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            var inst = IdleBlankedItmInstance(profiles, out _, out var transport, out _, displayMode);

            // Nothing of ours is on the basic display, but something else's may be.
            var data = new GameData();
            for (int i = 0; i < 5; i++)
                inst.DataUpdate(null, ref data);

            var blank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, blank[5]);
            Assert.Equal(SevenSegment.Blank, blank[6]);
            Assert.Equal(SevenSegment.Blank, blank[7]);
        }

        [Fact]
        public void BlankWhenIdle_ProfileNoLongerItm_SwitchesItmBackOn()
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            var inst = IdleBlankedItmInstance(profiles, out var wheelbase, out var transport, out string path);

            File.Delete(path);
            profiles.Reload();
            wheelbase.RefreshCapabilities();
            var data = new GameData();
            inst.DataUpdate(null, ref data);

            Assert.Single(transport.Col03Sent, r => ItmSwitch(r, 1));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BlankWhenIdle_AnotherWheelOnTheBase_IsNotSwitchedOnAtTheWayOut(bool end)
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            var inst = IdleBlankedItmInstance(profiles, out var wheelbase, out var transport, out _);

            // The wheel is swapped, and the plugin goes away before another frame runs.
            transport.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            wheelbase.UpdateIdentity();

            if (end) inst.End(); else inst.BlankOutput();

            Assert.DoesNotContain(transport.Col03Sent, r => ItmSwitch(r, 1));
        }

        [Fact]
        public void SettingsRejectedBeforePublication_DisposeTheLedHost()
        {
            // SimHub abandons a device that throws on the way up without ever
            // calling End(), so the host's subscription to a static event would
            // outlive it -- once per failed attempt.
            var host = new FakeLedModuleHost { AcceptSettings = false };
            var inst = InstanceWith(host);
            inst.PluginResolver = () => null;

            Assert.Throws<InvalidOperationException>(
                () => inst.SetSettings(FullDocument(), isDefault: false));

            Assert.Equal(1, host.DisposeCount);
        }

        [Fact]
        public void SettingsRejectedAfterPublication_KeepTheLedHost()
        {
            // Once SimHub owns the device it stays in the list and will call
            // End() later, so a rejected reload must not tear its editor down --
            // it only stops the device saving.
            var host = new FakeLedModuleHost();
            var inst = InstanceWith(host);
            inst.PluginResolver = () => null;
            inst.SetSettings(FullDocument(), isDefault: false);
            inst.Init(null);

            host.AcceptSettings = false;
            Assert.Throws<InvalidOperationException>(
                () => inst.SetSettings(FullDocument(), isDefault: false));

            Assert.Equal(0, host.DisposeCount);
        }

        [Fact]
        public void End_DisposesTheLedHost()
        {
            // Only disposal removes the LED manager's subscription to a static
            // event, and SimHub never disposes it for us.
            var host = new FakeLedModuleHost();
            var inst = InstanceWith(host);
            inst.PluginResolver = () => null;

            inst.End();

            Assert.Equal(1, host.DisposeCount);
        }

        [Fact]
        public void End_DisposesTheLedHost_EvenIfEarlierCleanupFails()
        {
            var host = new FakeLedModuleHost();
            var inst = InstanceWith(host);
            inst.PluginResolver = () => throw new InvalidOperationException("boom");

            inst.End();

            Assert.Equal(1, host.DisposeCount);
        }

        // ── Display mode "None" (basic 7-segment wheels) ───────────────────
        //
        // "None" hands the 7-segment display to the firmware or another
        // application while FanaBridge keeps driving the LEDs: no display writes
        // while a game runs, one blank on the transition into "None" (retried
        // until the transport accepts it), and no exit blank on End.
        // Runs on CSLSWGT3 — a basic-display wheel with no LEDs, so the col01
        // stream carries display frames only.

        // StatusDataBase is abstract with internal setters (see
        // FanatecDisplayDriverTests) — close StatusData<T> over object and drive
        // the internal setters via reflection.
        private static readonly Type StatusDataType =
            typeof(GameData).Assembly
                .GetType("GameReaderCommon.StatusData`1")
                .MakeGenericType(typeof(object));

        private static GameData RunningData(string gear)
        {
            var status = System.Runtime.Serialization.FormatterServices
                .GetUninitializedObject(StatusDataType);
            StatusDataType.GetProperty("Gear")!.GetSetMethod(true)!
                .Invoke(status, new object[] { gear });
            var d = new GameData { NewData = (StatusDataBase)status };
            typeof(GameData).GetProperty("GameRunning")!.GetSetMethod(true)!
                .Invoke(d, new object[] { true });
            return d;
        }

        /// <summary>Display control frames (01 F8 09 01 02 s1 s2 s3) on the wire.</summary>
        private static List<byte[]> DisplayFrames(FakeTransport t) =>
            t.Col01Sent.Where(r => r.Length == 8 && r[1] == 0xF8 && r[2] == 0x09
                                   && r[3] == 0x01 && r[4] == 0x02).ToList();

        private static FanatecWheelDeviceInstance ConnectedGt3Instance(out FakeTransport transport)
        {
            var plugin = PluginWithWheel("CSLSWGT3", out _, out transport);
            var inst = InstanceFor("CSLSWGT3");
            inst.PluginResolver = () => plugin;
            return inst;
        }

        private static JObject Gt3Settings(string displayMode) => new JObject
        {
            ["wheelType"] = "CSLSWGT3",
            ["displayMode"] = displayMode,
        };

        [Fact]
        public void BasicWheel_ModeNone_WritesNothingWhileGameRuns()
        {
            var inst = ConnectedGt3Instance(out var transport);
            inst.SetSettings(Gt3Settings("None"), isDefault: false);

            foreach (var gear in new[] { "1", "2", "3" })
            {
                var data = RunningData(gear);
                inst.DataUpdate(null, ref data);
            }

            Assert.Empty(DisplayFrames(transport));
        }

        [Fact]
        public void BasicWheel_ActiveMode_DrivesTheDisplay()
        {
            // Sanity for the fixture: the same harness DOES write in Gear mode,
            // so the empty assertions above can't pass vacuously.
            var inst = ConnectedGt3Instance(out var transport);
            inst.SetSettings(Gt3Settings("Gear"), isDefault: false);

            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            Assert.NotEmpty(DisplayFrames(transport));
        }

        [Fact]
        public void BasicWheel_SwitchingToNone_BlanksOnceThenStaysSilent()
        {
            var inst = ConnectedGt3Instance(out var transport);
            inst.SetSettings(Gt3Settings("Gear"), isDefault: false);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            inst.SetSettings(Gt3Settings("None"), isDefault: false);
            transport.Col01Sent.Clear();
            inst.DataUpdate(null, ref data);
            inst.DataUpdate(null, ref data);
            inst.DataUpdate(null, ref data);

            var blank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, blank[5]);
            Assert.Equal(SevenSegment.Blank, blank[6]);
            Assert.Equal(SevenSegment.Blank, blank[7]);
        }

        [Fact]
        public void BasicWheel_NoneBlank_RetriesUntilTheTransportAccepts()
        {
            var inst = ConnectedGt3Instance(out var transport);
            inst.SetSettings(Gt3Settings("Gear"), isDefault: false);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            inst.SetSettings(Gt3Settings("None"), isDefault: false);
            transport.AcceptCol01 = false;
            transport.Col01Sent.Clear();
            inst.DataUpdate(null, ref data);   // declined — must not latch
            inst.DataUpdate(null, ref data);
            Assert.Equal(2, DisplayFrames(transport).Count);

            transport.AcceptCol01 = true;
            inst.DataUpdate(null, ref data);   // accepted — latches
            inst.DataUpdate(null, ref data);
            Assert.Equal(3, DisplayFrames(transport).Count);
        }

        [Fact]
        public void BasicWheel_ModeNone_EndDoesNotBlankTheDisplay()
        {
            var inst = ConnectedGt3Instance(out var transport);
            inst.SetSettings(Gt3Settings("Gear"), isDefault: false);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);   // creates the display manager

            inst.SetSettings(Gt3Settings("None"), isDefault: false);
            inst.DataUpdate(null, ref data);   // transition blank
            transport.Col01Sent.Clear();

            inst.End();

            Assert.Empty(DisplayFrames(transport));
        }

        [Fact]
        public void BasicWheel_SwitchingToNone_ReleasesDisplayOwnership()
        {
            // The accepted handoff blank must clear HasWritten so the plugin's
            // shutdown cleanup no longer blanks the (now foreign) display content.
            var plugin = PluginWithWheel("CSLSWGT3", out _, out var transport);
            var inst = InstanceFor("CSLSWGT3");
            inst.PluginResolver = () => plugin;

            inst.SetSettings(Gt3Settings("Gear"), isDefault: false);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);
            Assert.True(plugin.Display.HasWritten);    // gear content is ours

            inst.SetSettings(Gt3Settings("None"), isDefault: false);
            inst.DataUpdate(null, ref data);           // accepted handoff blank

            Assert.False(plugin.Display.HasWritten);
        }

        [Fact]
        public void BasicWheel_SwitchingToNoneAfterTheGameEnded_ReleasesDisplayOwnership()
        {
            // The exit blank has already gone out, so there is nothing left to
            // blank, but the display still has to be given up or the plugin's
            // shutdown cleanup blanks whatever another application draws next.
            var plugin = PluginWithWheel("CSLSWGT3", out _, out var transport);
            var inst = InstanceFor("CSLSWGT3");
            inst.PluginResolver = () => plugin;

            inst.SetSettings(Gt3Settings("Gear"), isDefault: false);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);
            var idle = IdleData();
            inst.DataUpdate(null, ref idle);           // exit blank
            Assert.True(plugin.Display.HasWritten);
            transport.Col01Sent.Clear();

            inst.SetSettings(Gt3Settings("None"), isDefault: false);
            inst.DataUpdate(null, ref idle);

            Assert.Empty(DisplayFrames(transport));
            Assert.False(plugin.Display.HasWritten);
        }

        [Fact]
        public void BasicWheel_AlwaysNone_DisplayTestResidueIsBlankedAndTheDisplayGivenUp()
        {
            // FanaBridge has drawn nothing of its own here, so only the end of
            // the display test says there is something to blank.
            var plugin = PluginWithWheel("CSLSWGT3", out _, out var transport);
            var inst = InstanceFor("CSLSWGT3");
            inst.PluginResolver = () => plugin;

            inst.SetSettings(Gt3Settings("None"), isDefault: false);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);
            Assert.Empty(DisplayFrames(transport));

            plugin.DisplayTestActive = true;
            plugin.Display.DisplayText("123");
            inst.DataUpdate(null, ref data);
            transport.Col01Sent.Clear();

            plugin.DisplayTestActive = false;
            inst.DataUpdate(null, ref data);
            inst.DataUpdate(null, ref data);

            var blank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, blank[5]);
            Assert.False(plugin.Display.HasWritten);
        }

        [Fact]
        public void BasicWheel_EndDuringADisplayTest_BlanksTheTestText()
        {
            // Nothing of the driver's own is showing with no game, so only the
            // running test says there is something to blank.
            var plugin = PluginWithWheel("CSLSWGT3", out _, out var transport);
            var inst = InstanceFor("CSLSWGT3");
            inst.PluginResolver = () => plugin;

            inst.SetSettings(Gt3Settings("Gear"), isDefault: false);
            var idle = IdleData();
            inst.DataUpdate(null, ref idle);

            plugin.DisplayTestActive = true;
            plugin.Display.DisplayText("123");
            inst.DataUpdate(null, ref idle);
            transport.Col01Sent.Clear();

            inst.End();

            var blank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, blank[5]);
        }

        [Fact]
        public void BasicWheel_DisplayTestEndingInNone_BlanksExactlyOnce()
        {
            // The handback edge and the blank-once path both run in the frame the
            // test is released; only one of them may write.
            var plugin = PluginWithWheel("CSLSWGT3", out _, out var transport);
            var inst = InstanceFor("CSLSWGT3");
            inst.PluginResolver = () => plugin;

            inst.SetSettings(Gt3Settings("Gear"), isDefault: false);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);        // builds the display manager

            plugin.DisplayTestActive = true;
            inst.SetSettings(Gt3Settings("None"), isDefault: false);
            inst.DataUpdate(null, ref data);        // test owns the display
            transport.Col01Sent.Clear();

            plugin.DisplayTestActive = false;
            inst.DataUpdate(null, ref data);        // handback frame
            inst.DataUpdate(null, ref data);

            var blank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, blank[5]);
            Assert.False(plugin.Display.HasWritten);   // ownership handed off
        }

        [Fact]
        public void BasicWheel_DisplayTestHandback_KeepsOwnershipWhenTheClearIsDeclined()
        {
            // Releasing on a declined clear would drop ownership while our own
            // test residue is still on the display.
            var plugin = PluginWithWheel("CSLSWGT3", out _, out var transport);
            var inst = InstanceFor("CSLSWGT3");
            inst.PluginResolver = () => plugin;

            inst.SetSettings(Gt3Settings("Gear"), isDefault: false);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            plugin.DisplayTestActive = true;
            inst.SetSettings(Gt3Settings("None"), isDefault: false);
            inst.DataUpdate(null, ref data);

            transport.AcceptCol01 = false;
            plugin.DisplayTestActive = false;
            inst.DataUpdate(null, ref data);        // handback blank declined
            Assert.True(plugin.Display.HasWritten); // still ours

            transport.AcceptCol01 = true;
            inst.DataUpdate(null, ref data);        // retry accepted
            Assert.False(plugin.Display.HasWritten);
        }

        [Fact]
        public void BasicWheel_ActiveMode_EndBlanksTheDisplay()
        {
            var inst = ConnectedGt3Instance(out var transport);
            inst.SetSettings(Gt3Settings("Gear"), isDefault: false);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);
            transport.Col01Sent.Clear();

            inst.End();

            var blank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, blank[5]);
        }

        // ── Snapshot-based capability & attachment resolution ────────────

        [Fact]
        public void ResolveCapsFor_Snapshot_ReturnsLiveCapsOnlyWhenConnectedAndMatching()
        {
            var bmwProfile = WheelProfileStore.FindByWheelType("PSWBMW");
            Assert.NotNull(bmwProfile);
            var registrationCaps = new WheelCapabilities(bmwProfile);
            var config = new DeviceConfig { Profile = bmwProfile, Capabilities = registrationCaps };

            var liveProfile = new WheelProfile
            {
                Id = "custom-bmw",
                Name = "Custom BMW",
                Match = new ProfileMatch { WheelType = "PSWBMW" },
            };
            var liveCaps = new WheelCapabilities(liveProfile);

            var matching = new WheelbaseSnapshot(
                connected: true, productId: 0x0020, productName: "Base", wheelChangeCount: 1,
                identityStable: true, baseType: 0x0C, baseCode: "CSDDPlus",
                wheelDetected: true, wheelCode: "PSWBMW", wheelWireCode: 0x16,
                isHub: false, moduleCode: null, moduleWireCode: 0,
                isSrmConverter: false, srmKitFirmware: null, capabilities: liveCaps);

            Assert.Same(liveCaps, FanatecPlugin.ResolveCapsFor(config, matching));

            // Matching connected snapshot with empty capabilities (e.g. last profile
            // deleted) must return WheelCapabilities.None rather than falling back to
            // registration capabilities.
            var matchingEmpty = new WheelbaseSnapshot(
                connected: true, productId: 0x0020, productName: "Base", wheelChangeCount: 1,
                identityStable: true, baseType: 0x0C, baseCode: "CSDDPlus",
                wheelDetected: true, wheelCode: "PSWBMW", wheelWireCode: 0x16,
                isHub: false, moduleCode: null, moduleWireCode: 0,
                isSrmConverter: false, srmKitFirmware: null, capabilities: WheelCapabilities.None);

            Assert.Same(WheelCapabilities.None, FanatecPlugin.ResolveCapsFor(config, matchingEmpty));

            var disconnected = new WheelbaseSnapshot(
                connected: false, productId: 0, productName: null, wheelChangeCount: 1,
                identityStable: true, baseType: 0x0C, baseCode: "CSDDPlus",
                wheelDetected: true, wheelCode: "PSWBMW", wheelWireCode: 0x16,
                isHub: false, moduleCode: null, moduleWireCode: 0,
                isSrmConverter: false, srmKitFirmware: null, capabilities: liveCaps);

            Assert.Same(registrationCaps, FanatecPlugin.ResolveCapsFor(config, disconnected));

            var otherWheel = new WheelbaseSnapshot(
                connected: true, productId: 0x0020, productName: "Base", wheelChangeCount: 2,
                identityStable: true, baseType: 0x0C, baseCode: "CSDDPlus",
                wheelDetected: true, wheelCode: "GTSWX", wheelWireCode: 0x1A,
                isHub: false, moduleCode: null, moduleWireCode: 0,
                isSrmConverter: false, srmKitFirmware: null, capabilities: liveCaps);

            Assert.Same(registrationCaps, FanatecPlugin.ResolveCapsFor(config, otherWheel));
            Assert.Same(registrationCaps, FanatecPlugin.ResolveCapsFor(config, null));
        }

        [Fact]
        public void IsAttached_Snapshot_RequiresConnectedStableAndMatchingAttachment()
        {
            var config = ConfigFor("PSWBMW");
            var attached = new WheelbaseSnapshot(
                connected: true, productId: 0x0020, productName: "Base", wheelChangeCount: 1,
                identityStable: true, baseType: 0x0C, baseCode: "CSDDPlus",
                wheelDetected: true, wheelCode: "PSWBMW", wheelWireCode: 0x16,
                isHub: false, moduleCode: null, moduleWireCode: 0,
                isSrmConverter: false, srmKitFirmware: null, capabilities: WheelCapabilities.None);

            Assert.True(FanatecWheelDeviceInstance.IsAttached(attached, config));
            Assert.False(FanatecWheelDeviceInstance.IsAttached(attached.WithIdentityStable(false), config));
            Assert.False(FanatecWheelDeviceInstance.IsAttached(WheelbaseSnapshot.Empty, config));
            Assert.False(FanatecWheelDeviceInstance.IsAttached((WheelbaseSnapshot)null!, config));
        }

        // ── Empty capabilities / deleted profile (issue #137) ──────────────
        //
        // Uses WHEELHUB (a hub code with no built-in profile) plus TempUserProfiles
        // so deleting the user profile genuinely drives WheelProfileStore →
        // FanatecWheelbase.RefreshCapabilities() → WheelCapabilities.None end to end.

        private static FanatecPlugin PluginWithHub(
            string hubCode, out FanatecWheelbase wheelbase, out FakeTransport transport,
            bool withDisplayEncoder = true, bool withAllEncoders = false)
        {
            var t = new FakeTransport();
            transport = t;
            var clock = new Clock();
            wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());

            byte hubWire = FanatecDeviceTables.Hubs.First(kv => kv.Value == hubCode).Key;
            t.Identity.Enqueue(Ff08(0x0C, hubWire));
            clock.T += 10;
            wheelbase.UpdateIdentity();
            clock.T += 250;
            Assert.True(wheelbase.UpdateIdentity());

            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder);
            if (withAllEncoders)
                plugin.InstallEncodersForTest();
            return plugin;
        }

        private static string WriteHubProfile(
            TempUserProfiles profiles, string fileName, string id, string display, int revLeds = 3)
        {
            var leds = new List<string>();
            for (int i = 0; i < revLeds; i++)
                leds.Add("{ \"channel\": \"revRgb\", \"hwIndex\": " + i +
                    ", \"role\": \"rev\", \"label\": \"Rev " + (i + 1) + "\" }");

            return profiles.WriteJson(fileName,
                "{ \"schemaVersion\": 2, \"id\": \"" + id + "\", " +
                "\"name\": \"" + id + "\", " +
                "\"match\": { \"wheelType\": \"WHEELHUB\" }, " +
                "\"display\": \"" + display + "\", " +
                "\"leds\": [ " + string.Join(", ", leds) + " ] }");
        }

        [Fact]
        public void DeletedLastProfile_StopsLedsBlanksAndReleasesDisplay_KeepsDeviceAndSettingsIntact()
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            string path = WriteHubProfile(profiles, "wh-137.json", "WH_137", display: "basic", revLeds: 3);
            profiles.Reload();

            var profile = WheelProfileStore.GetById("WH_137");
            Assert.NotNull(profile);
            var host = new FakeLedModuleHost();
            var inst = new FanatecWheelDeviceInstance(
                new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) },
                null,
                host);
            var plugin = PluginWithHub("WHEELHUB", out var wheelbase, out var transport);
            inst.PluginResolver = () => plugin;

            var doc = FullDocument();
            doc["wheelType"] = "WHEELHUB";
            doc["displayMode"] = "Gear";
            inst.SetSettings(doc, isDefault: false);

            var data = RunningData("3");
            inst.DataUpdate(null, ref data);
            Assert.Equal(DeviceState.Connected, inst.GetDeviceState());
            Assert.Equal(1, host.DisplayCount);
            Assert.Equal("WH_137", host.LastHotSwapCaps?.Profile?.Id);
            Assert.NotEmpty(DisplayFrames(transport));
            Assert.True(plugin.Display.HasWritten);

            // Delete the wheel's only profile and refresh capabilities.
            File.Delete(path);
            profiles.Reload();
            wheelbase.RefreshCapabilities();
            Assert.Same(WheelCapabilities.None, wheelbase.CurrentCapabilities);

            transport.Col01Sent.Clear();
            inst.DataUpdate(null, ref data);
            inst.DataUpdate(null, ref data);

            // Device stays Connected and its persisted settings stay intact.
            Assert.Equal(DeviceState.Connected, inst.GetDeviceState());
            var saved = (JObject)inst.GetSettings(false, false)!;
            Assert.Equal("Gear", (string?)saved["displayMode"]);
            Assert.Equal("keep-me", (string?)saved["futureExtension"]?["nested"]);

            // LED host received the empty-caps hot-swap notification and Display() stopped.
            Assert.Same(WheelCapabilities.None, host.LastHotSwapCaps);
            Assert.Equal(1, host.DisplayCount);

            // 7-segment display was blanked exactly once and ownership was released.
            var blank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, blank[5]);
            Assert.Equal(SevenSegment.Blank, blank[6]);
            Assert.Equal(SevenSegment.Blank, blank[7]);
            Assert.False(plugin.Display.HasWritten);

            // End() must not re-blank the already-released display.
            transport.Col01Sent.Clear();
            inst.End();
            Assert.Empty(DisplayFrames(transport));
        }

        [Fact]
        public void DeletedLastProfile_DisplayBlankRetriesUntilAccepted_AndRepaintsIfProfileReturns()
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            string path = WriteHubProfile(profiles, "wh-retry.json", "WH_RETRY", display: "basic", revLeds: 3);
            profiles.Reload();

            var profile = WheelProfileStore.GetById("WH_RETRY");
            Assert.NotNull(profile);
            var host = new FakeLedModuleHost();
            var inst = new FanatecWheelDeviceInstance(
                new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) },
                null,
                host);
            var plugin = PluginWithHub("WHEELHUB", out var wheelbase, out var transport);
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject { ["wheelType"] = "WHEELHUB", ["displayMode"] = "Gear" }, isDefault: false);

            var data = RunningData("4");
            inst.DataUpdate(null, ref data);
            Assert.Equal(1, host.DisplayCount);
            Assert.True(plugin.Display.HasWritten);

            File.Delete(path);
            profiles.Reload();
            wheelbase.RefreshCapabilities();

            // Declined writes must keep retrying and keep ownership until accepted.
            transport.AcceptCol01 = false;
            transport.Col01Sent.Clear();
            inst.DataUpdate(null, ref data);
            inst.DataUpdate(null, ref data);
            Assert.Equal(2, DisplayFrames(transport).Count);
            Assert.True(plugin.Display.HasWritten);

            transport.AcceptCol01 = true;
            inst.DataUpdate(null, ref data);   // accepted — latches and releases
            inst.DataUpdate(null, ref data);   // stays silent
            Assert.Equal(3, DisplayFrames(transport).Count);
            Assert.False(plugin.Display.HasWritten);
            Assert.Equal(1, host.DisplayCount);

            // Restoring a profile resumes both display (repainting the same gear) and LEDs.
            WriteHubProfile(profiles, "wh-retry.json", "WH_RETRY_2", display: "basic", revLeds: 3);
            profiles.Reload();
            wheelbase.RefreshCapabilities();

            transport.Col01Sent.Clear();
            inst.DataUpdate(null, ref data);
            Assert.NotEmpty(DisplayFrames(transport));
            Assert.True(plugin.Display.HasWritten);
            Assert.Equal(2, host.DisplayCount);
        }

        [Fact]
        public void DeletedLastProfile_ItmDisplay_StopsDrivingAndClearsStatus_WithoutTurningItmModeOff()
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            string path = WriteHubProfile(profiles, "wh-itm.json", "WH_ITM", display: "itm", revLeds: 0);
            profiles.Reload();

            var profile = WheelProfileStore.GetById("WH_ITM");
            Assert.NotNull(profile);
            var inst = new FanatecWheelDeviceInstance(
                new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) });
            var plugin = PluginWithHub("WHEELHUB", out var wheelbase, out var transport,
                withDisplayEncoder: true, withAllEncoders: true);
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject
            {
                ["wheelType"] = "WHEELHUB",
                ["displayMode"] = "Gear",
                ["itmEnabled"] = true,
            }, isDefault: false);

            var data = RunningData("2");
            inst.DataUpdate(null, ref data);
            Assert.NotNull(inst.ItmStatusDescription);
            Assert.NotEmpty(transport.Col03Sent);
            Assert.True(plugin.Display.HasWritten);

            File.Delete(path);
            profiles.Reload();
            wheelbase.RefreshCapabilities();

            transport.Col03Sent.Clear();
            transport.Col01Sent.Clear();
            var nextData = RunningData("3");
            inst.DataUpdate(null, ref nextData);
            inst.DataUpdate(null, ref nextData);

            // ITM driver stopped and status cleared; no persistent ITM-off (FF 05 02 00)
            // or DisplayReset (FF 05 05 01) sent.
            Assert.Null(inst.ItmStatusDescription);
            Assert.Empty(transport.Col03Sent);

            // The legacy 7-segment display (which was also active) blanked once and released.
            var blank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, blank[5]);
            Assert.False(plugin.Display.HasWritten);
        }

        [Fact]
        public void DisplayTestEndingAfterCapabilitiesDroppedDisplay_BlanksOnceAndReleases()
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            string path = WriteHubProfile(profiles, "wh-test.json", "WH_TEST", display: "basic", revLeds: 0);
            profiles.Reload();

            var profile = WheelProfileStore.GetById("WH_TEST");
            Assert.NotNull(profile);
            var inst = new FanatecWheelDeviceInstance(
                new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) });
            var plugin = PluginWithHub("WHEELHUB", out var wheelbase, out var transport);
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject { ["wheelType"] = "WHEELHUB", ["displayMode"] = "Gear" }, isDefault: false);

            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            plugin.DisplayTestActive = true;
            File.Delete(path);
            profiles.Reload();
            wheelbase.RefreshCapabilities();
            inst.DataUpdate(null, ref data);        // test owns the display
            transport.Col01Sent.Clear();

            plugin.DisplayTestActive = false;
            inst.DataUpdate(null, ref data);        // handback frame
            inst.DataUpdate(null, ref data);

            var blank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, blank[5]);
            Assert.False(plugin.Display.HasWritten);
        }

        [Fact]
        public void DeletedLastProfile_DisableReenableAndEnd_DoesNotReblankReleasedDisplay()
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            string path = WriteHubProfile(profiles, "wh-release.json", "WH_REL", display: "basic", revLeds: 0);
            profiles.Reload();

            var profile = WheelProfileStore.GetById("WH_REL");
            Assert.NotNull(profile);
            var inst = new FanatecWheelDeviceInstance(
                new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) });
            var plugin = PluginWithHub("WHEELHUB", out var wheelbase, out var transport);
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject { ["wheelType"] = "WHEELHUB", ["displayMode"] = "Gear" }, isDefault: false);

            var data = RunningData("3");
            inst.DataUpdate(null, ref data);
            Assert.True(plugin.Display.HasWritten);

            // Capabilities drop display -> blank once and release ownership.
            File.Delete(path);
            profiles.Reload();
            wheelbase.RefreshCapabilities();
            inst.DataUpdate(null, ref data);
            Assert.False(plugin.Display.HasWritten);

            // Switching the device off, back on, and ending while still released must
            // not blank again (which would stomp another application's content).
            transport.Col01Sent.Clear();
            inst.Enabled = false;
            inst.DataUpdate(null, ref data);
            inst.Enabled = true;
            inst.DataUpdate(null, ref data);
            inst.End();

            Assert.Empty(DisplayFrames(transport));
        }

        [Fact]
        public void DisplayTestRunAfterCapabilitiesDroppedDisplay_BlanksTestTextAndReleases()
        {
            using var profiles = new TempUserProfiles();
            using var noSettings = NoPersistedSettings();
            string path = WriteHubProfile(profiles, "wh-test-after.json", "WH_TA", display: "basic", revLeds: 0);
            profiles.Reload();

            var profile = WheelProfileStore.GetById("WH_TA");
            Assert.NotNull(profile);
            var inst = new FanatecWheelDeviceInstance(
                new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) });
            var plugin = PluginWithHub("WHEELHUB", out var wheelbase, out var transport);
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject { ["wheelType"] = "WHEELHUB", ["displayMode"] = "Gear" }, isDefault: false);

            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            // Drop display capabilities and complete the initial blank-and-release.
            File.Delete(path);
            profiles.Reload();
            wheelbase.RefreshCapabilities();
            inst.DataUpdate(null, ref data);
            Assert.False(plugin.Display.HasWritten);

            // User runs the settings Display Test after capabilities already dropped,
            // then ends the test by leaving the settings page (only clears DisplayTestActive).
            plugin.DisplayTestActive = true;
            plugin.Display.DisplayText("123");
            Assert.True(plugin.Display.HasWritten);
            inst.DataUpdate(null, ref data);

            transport.Col01Sent.Clear();
            plugin.DisplayTestActive = false;
            inst.DataUpdate(null, ref data);
            inst.DataUpdate(null, ref data);

            var blank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, blank[5]);
            Assert.Equal(SevenSegment.Blank, blank[6]);
            Assert.Equal(SevenSegment.Blank, blank[7]);
            Assert.False(plugin.Display.HasWritten);
        }

        // ── Built-in screens (device instance integration) ─────────────────

        private static GameData IdleData()
        {
            var d = RunningData("3");
            typeof(GameData).GetProperty("GameRunning")!.GetSetMethod(true)!
                .Invoke(d, new object[] { false });
            return d;
        }

        private static List<byte[]> ScreenFrames(FakeTransport t) =>
            t.Col01Sent.Where(r => r.Length == 8 && r[1] == 0xF8 && r[2] == 0x09
                                   && r[3] == 0x01 && r[4] == 0x50).ToList();

        [Fact]
        public void BuiltInScreenSettings_ReachTheDriverLive()
        {
            var plugin = PluginWithWheel("PSWBMW", out _, out var transport);
            var inst = InstanceWith(new FakeLedModuleHost(), "PSWBMW");
            inst.PluginResolver = () => plugin;

            var doc = FullDocument();
            doc["displayMode"] = "LogoInverted";
            doc["idleDisplayMode"] = "Logo";
            doc["idleDisplayMinutes"] = 5;
            inst.SetSettings(doc, isDefault: false);

            Assert.Equal("LogoInverted", inst.DisplaySettingsForTest.DisplayMode);
            Assert.Equal("Logo", inst.DisplaySettingsForTest.IdleDisplayMode);
            Assert.Equal(5, inst.DisplaySettingsForTest.IdleDisplayMinutes);

            var idle = IdleData();
            inst.DataUpdate(null, ref idle);
            var logoFrame = Assert.Single(ScreenFrames(transport));
            Assert.Equal(DisplayEncoder.ScreenLogo, logoFrame[5]);

            transport.Col01Sent.Clear();
            var running = RunningData("3");
            inst.DataUpdate(null, ref running);
            var invertedFrame = Assert.Single(ScreenFrames(transport));
            Assert.Equal(DisplayEncoder.ScreenLogoInverted, invertedFrame[5]);
        }

        [Fact]
        public void BuiltInScreen_DisplayTestHandback_BringsLogoBackAtOnce()
        {
            var plugin = PluginWithWheel("PSWBMW", out _, out var transport);
            var inst = InstanceWith(new FakeLedModuleHost(), "PSWBMW");
            inst.PluginResolver = () => plugin;

            var doc = FullDocument();
            doc["displayMode"] = "Gear";
            doc["idleDisplayMode"] = "Logo";
            doc["idleDisplayMinutes"] = 15;
            inst.SetSettings(doc, isDefault: false);

            var idle = IdleData();
            inst.DataUpdate(null, ref idle);
            Assert.Single(ScreenFrames(transport));

            // Display test takes over: driver must not write while test is active.
            transport.Col01Sent.Clear();
            plugin.DisplayTestActive = true;
            plugin.Display.DisplayText("123");
            inst.DataUpdate(null, ref idle);
            Assert.Empty(ScreenFrames(transport));

            // Handback: logo returns on the very first frame, not waiting 15 s.
            transport.Col01Sent.Clear();
            plugin.DisplayTestActive = false;
            inst.DataUpdate(null, ref idle);
            var restored = Assert.Single(ScreenFrames(transport));
            Assert.Equal(DisplayEncoder.ScreenLogo, restored[5]);
        }

        [Fact]
        public void WheelWithoutBuiltInScreen_NeverSendsScreenCommand_EvenWithLogoSaved()
        {
            // CSSWBMWV2 has a physical 7-segment LED display ("displayPanel": "segment"),
            // so saved Logo/LogoInverted values must fall back and never emit op 0x50.
            var plugin = PluginWithWheel("CSSWBMWV2", out _, out var transport);
            var inst = InstanceWith(new FakeLedModuleHost(), "CSSWBMWV2");
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject
            {
                ["wheelType"] = "CSSWBMWV2",
                ["displayMode"] = "Logo",
                ["idleDisplayMode"] = "LogoInverted",
                ["idleDisplayMinutes"] = 15,
            }, isDefault: false);

            var idle = IdleData();
            inst.DataUpdate(null, ref idle);
            Assert.Empty(ScreenFrames(transport));
            Assert.Empty(DisplayFrames(transport));

            var running = RunningData("4");
            inst.DataUpdate(null, ref running);
            Assert.Empty(ScreenFrames(transport));
            var gear = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Digit4, gear[6]);
        }

        [Fact]
        public void BuiltInScreen_InGameNonePlusIdleLogo_BlanksOnEndWhileIdle_AndReleasesInGame()
        {
            var plugin = PluginWithWheel("PSWBMW", out _, out var transport);
            var inst = InstanceWith(new FakeLedModuleHost(), "PSWBMW");
            inst.PluginResolver = () => plugin;

            var doc = FullDocument();
            doc["displayMode"] = "None";
            doc["idleDisplayMode"] = "Logo";
            doc["idleDisplayMinutes"] = 15;
            inst.SetSettings(doc, isDefault: false);

            // Idle: shows logo.
            var idle = IdleData();
            inst.DataUpdate(null, ref idle);
            Assert.Single(ScreenFrames(transport));
            Assert.True(plugin.Display.HasWritten);

            // Game starts: blanks once and releases display.
            transport.Col01Sent.Clear();
            var running = RunningData("2");
            inst.DataUpdate(null, ref running);
            var handoffBlank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, handoffBlank[5]);
            Assert.False(plugin.Display.HasWritten);

            // Game stops: logo returns.
            transport.Col01Sent.Clear();
            inst.DataUpdate(null, ref idle);
            Assert.Single(ScreenFrames(transport));
            Assert.True(plugin.Display.HasWritten);

            // End while idle logo is showing: must blank the logo.
            transport.Col01Sent.Clear();
            inst.End();
            var exitBlank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, exitBlank[5]);
        }

        // ── ITM page action routing (FanatecPlugin → DeviceInstance → ITM driver) ──

        private static byte[] HexBytes(string hex)
        {
            var b = new byte[hex.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return b;
        }

        // Page 1 (Lap Info) subscription push for device 3 (PBME/GTSWX).
        private static readonly byte[] ItmLapInfoPushDev3 = HexBytes(
            "ff0501" + "0300010034" + "0301040012" + "0382f90132" + "0383f50132" + "0304fd012a" + "0305fe012a");

        private static bool IsItmPageSetTo(byte[] r, byte deviceId, byte page) =>
            r.Length > 4 && r[0] == 0xFF && r[1] == 0x05 && r[2] == 0x04 && r[3] == deviceId && r[4] == page;

        [Fact]
        public void PluginItmActions_RouteToConnectedItmDevice_AndLeaveSavedDefaultPageUntouched()
        {
            using var noSettings = NoPersistedSettings();
            var profile = WheelProfileStore.FindByWheelType("GTSWX");
            Assert.NotNull(profile);
            var config = new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) };
            var inst = new FanatecWheelDeviceInstance(config, null, new FakeLedModuleHost());
            var clock = new Clock();
            inst.ItmClockForTest = clock.Now;

            var plugin = PluginWithWheel("GTSWX", out var wheelbase, out var transport, withDisplayEncoder: true);
            plugin.InstallEncodersForTest();
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject
            {
                ["wheelType"] = "GTSWX",
                ["itmEnabled"] = true,
                ["itmDefaultPage"] = 1,
            }, isDefault: false);

            var data = RunningData("2");
            inst.DataUpdate(null, ref data);   // registers instance, starts ITM bring-up

            // Deliver page 1 confirmation push through the wheelbase's ITM stream and let
            // its accumulation window close so the lifecycle reaches Synced.
            transport.Itm.Enqueue(ItmLapInfoPushDev3);
            wheelbase.UpdateIdentity();
            inst.DataUpdate(null, ref data);   // drains ITM report, opens accumulation window
            clock.T += 50;
            inst.DataUpdate(null, ref data);   // closes accumulation window → Synced on page 1
            Assert.Contains("Synced", inst.ItmStatusDescription);
            transport.Col03Sent.Clear();

            // Trigger Next via the plugin action entry point.
            plugin.RequestItmNextPage();
            clock.T += 200;
            inst.DataUpdate(null, ref data);   // drains action → Switching
            clock.T += 60;
            inst.DataUpdate(null, ref data);   // sends PageSet(dev 3, page 2)

            Assert.Contains(transport.Col03Sent, r => IsItmPageSetTo(r, 3, 2));
            Assert.Equal(1, inst.DisplaySettingsForTest.ItmDefaultPage);
            var saved = (JObject)inst.GetSettings(forTemplate: false, forDefaultSettings: false);
            Assert.Equal(1, (int?)saved["itmDefaultPage"]);
        }

        [Fact]
        public void PluginItmActions_IgnoredWhileDisconnectedOrWizardActive_AndNotReplayed()
        {
            using var noSettings = NoPersistedSettings();
            var profile = WheelProfileStore.FindByWheelType("GTSWX");
            Assert.NotNull(profile);
            var config = new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) };
            var inst = new FanatecWheelDeviceInstance(config, null, new FakeLedModuleHost());
            var clock = new Clock();
            inst.ItmClockForTest = clock.Now;

            var plugin = PluginWithWheel("GTSWX", out var wheelbase, out var transport, withDisplayEncoder: true);
            plugin.InstallEncodersForTest();
            inst.PluginResolver = () => plugin;

            // Connect and sync on page 1.
            var data = RunningData("2");
            inst.DataUpdate(null, ref data);
            transport.Itm.Enqueue(ItmLapInfoPushDev3);
            wheelbase.UpdateIdentity();
            inst.DataUpdate(null, ref data);
            clock.T += 50;
            inst.DataUpdate(null, ref data);
            Assert.Contains("Synced", inst.ItmStatusDescription);
            transport.Col03Sent.Clear();

            // Wizard active: action is dropped and does not fire once wizard ends.
            plugin.WizardActive = true;
            plugin.RequestItmPage(ItmPage.TyreTemps);
            plugin.WizardActive = false;
            clock.T += 200;
            inst.DataUpdate(null, ref data);
            clock.T += 60;
            inst.DataUpdate(null, ref data);
            Assert.DoesNotContain(transport.Col03Sent, r => IsItmPageSetTo(r, 3, 5));

            // Disconnect: action is dropped and does not replay after reconnect.
            transport.Disconnect();
            inst.DataUpdate(null, ref data);   // loses connection → stops ITM
            plugin.RequestItmNextPage();

            transport.Connect(0x0020);
            transport.Col03Sent.Clear();
            clock.T += 200;
            inst.DataUpdate(null, ref data);   // cold bring-up to DefaultPage (1)
            transport.Itm.Enqueue(ItmLapInfoPushDev3);
            wheelbase.UpdateIdentity();
            inst.DataUpdate(null, ref data);
            clock.T += 50;
            inst.DataUpdate(null, ref data);
            clock.T += 200;
            inst.DataUpdate(null, ref data);

            Assert.Contains("Synced", inst.ItmStatusDescription);
            Assert.DoesNotContain(transport.Col03Sent, r => IsItmPageSetTo(r, 3, 2));
        }

        [Fact]
        public void PluginItmActions_OnlyReachConnectedItmDevice_NotDisconnectedRegisteredDevices()
        {
            using var noSettings = NoPersistedSettings();
            var gtswxProfile = WheelProfileStore.FindByWheelType("GTSWX");
            var bentleyProfile = WheelProfileStore.FindByWheelType("PSWBENT");
            Assert.NotNull(gtswxProfile);
            Assert.NotNull(bentleyProfile);

            var gtswx = new FanatecWheelDeviceInstance(
                new DeviceConfig { Profile = gtswxProfile, Capabilities = new WheelCapabilities(gtswxProfile) },
                null, new FakeLedModuleHost());
            var bentley = new FanatecWheelDeviceInstance(
                new DeviceConfig { Profile = bentleyProfile, Capabilities = new WheelCapabilities(bentleyProfile) },
                null, new FakeLedModuleHost());
            var clock = new Clock();
            gtswx.ItmClockForTest = clock.Now;
            bentley.ItmClockForTest = clock.Now;

            var plugin = PluginWithWheel("GTSWX", out var wheelbase, out var transport, withDisplayEncoder: true);
            plugin.InstallEncodersForTest();
            gtswx.PluginResolver = () => plugin;
            bentley.PluginResolver = () => plugin;

            // Both devices register with the plugin; only GTSWX is attached.
            var data = RunningData("2");
            bentley.DataUpdate(null, ref data);
            gtswx.DataUpdate(null, ref data);
            transport.Itm.Enqueue(ItmLapInfoPushDev3);
            wheelbase.UpdateIdentity();
            gtswx.DataUpdate(null, ref data);
            clock.T += 50;
            gtswx.DataUpdate(null, ref data);
            Assert.Contains("Synced", gtswx.ItmStatusDescription);
            Assert.Null(bentley.ItmStatusDescription);
            transport.Col03Sent.Clear();

            plugin.RequestItmNextPage();
            clock.T += 200;
            gtswx.DataUpdate(null, ref data);
            bentley.DataUpdate(null, ref data);
            clock.T += 60;
            gtswx.DataUpdate(null, ref data);
            bentley.DataUpdate(null, ref data);

            Assert.Contains(transport.Col03Sent, r => IsItmPageSetTo(r, 3, 2));
            Assert.DoesNotContain(transport.Col03Sent, r => r.Length > 4 && r[1] == 0x05 && r[2] == 0x04 && r[3] == 4);
        }

        [Fact]
        public void PluginItmJumpActions_CoverEveryItmPageWithUniqueNames()
        {
            var names = FanatecPlugin.ItmPageJumpActions.Select(kv => kv.Key).ToList();
            var pages = FanatecPlugin.ItmPageJumpActions.Select(kv => kv.Value).ToHashSet();

            Assert.Equal(names.Count, names.Distinct().Count());
            foreach (ItmPage page in Enum.GetValues(typeof(ItmPage)))
                Assert.Contains(page, pages);
        }

        // ── Built-in logo tuning-menu pause (issue #214) ─────────────────

        private sealed class FakeInputWatch : IInputWatch
        {
            public bool IsAlive { get; set; } = true;
            public bool Disposed;
            public void Dispose() { Disposed = true; IsAlive = false; }
        }

        [Fact]
        public void BasicOledLogo_PausesDuringTuningMenu_RepaintsOnClose_AndCleansUpWatch()
        {
            using var noSettings = NoPersistedSettings();
            var plugin = PluginWithWheel("PSWBMW", out var wheelbase, out var transport, withDisplayEncoder: true);
            plugin.InstallEncodersForTest();

            var inst = InstanceFor("PSWBMW");
            inst.PluginResolver = () => plugin;

            long tuningNowMs = 10_000;
            DateTime displayNow = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
            var watches = new List<FakeInputWatch>();
            Action<byte[], int>? feedInput = null;
            var btn28 = new ButtonPlace { ReportId = 1, ByteIndex = 4, Mask = 0x80 };

            inst.LocateTuningButtonForTest = _ => btn28;
            inst.WatchCol01ForTest = (_, cb) =>
            {
                feedInput = cb;
                var w = new FakeInputWatch();
                watches.Add(w);
                return w;
            };
            inst.TuningClockForTest = () => tuningNowMs;
            inst.DisplayClockForTest = () => displayNow;

            var idleData = new GameData();

            // Non-logo modes must not open a col01 watch.
            inst.DisplaySettingsForTest.DisplayMode = "Gear";
            inst.DisplaySettingsForTest.IdleDisplayMode = DisplaySettings.IdleModeBlank;
            inst.DataUpdate(null, ref idleData);
            Assert.Empty(watches);

            // Switch to idle logo: watch starts, initial 0x50 logo is sent.
            inst.DisplaySettingsForTest.IdleDisplayMode = DisplaySettings.IdleModeLogo;
            inst.DataUpdate(null, ref idleData);
            Assert.Single(watches);
            Assert.Single(transport.Col01Sent);
            Assert.Equal(0x50, transport.Col01Sent[0][4]);

            // Short tap on Button 28 opens tuning menu.
            var pressed = new byte[34]; pressed[0] = 1; pressed[4] = 0x80;
            var released = new byte[34]; released[0] = 1;
            feedInput!(pressed, 34);
            tuningNowMs += 120;
            feedInput!(released, 34);

            // Stay in tuning menu for 60 s: zero 0x50 resends.
            for (int i = 0; i < 4; i++)
            {
                displayNow = displayNow.AddSeconds(16);
                tuningNowMs += 16_000;
                inst.DataUpdate(null, ref idleData);
            }
            Assert.Single(transport.Col01Sent);

            // Short tap on Button 28 closes menu: next frame immediately repaints 0x50.
            feedInput!(pressed, 34);
            tuningNowMs += 130;
            feedInput!(released, 34);
            inst.DataUpdate(null, ref idleData);
            Assert.Equal(2, transport.Col01Sent.Count);
            Assert.Equal(0x50, transport.Col01Sent[1][4]);

            // Open + close completing entirely between two frames still repaints on next frame.
            displayNow = displayNow.AddSeconds(1);
            tuningNowMs += 1_000;
            feedInput!(pressed, 34);
            tuningNowMs += 100;
            feedInput!(released, 34);
            tuningNowMs += 100;
            feedInput!(pressed, 34);
            tuningNowMs += 100;
            feedInput!(released, 34);
            inst.DataUpdate(null, ref idleData);
            Assert.Equal(3, transport.Col01Sent.Count);
            Assert.Equal(0x50, transport.Col01Sent[2][4]);

            // External FF 03 edits (e.g. Fanatec App / FanaLab) while closed must never
            // pause scheduled 0x50 resends or invert Button 28 tracking.
            var ff03 = new byte[64]; ff03[0] = 0xFF; ff03[1] = 0x03; ff03[2] = 0x02;
            transport.Tuning.Enqueue(ff03);
            var edit = (byte[])ff03.Clone();
            edit[18] = 1;
            transport.Tuning.Enqueue(edit);
            displayNow = displayNow.AddSeconds(20);
            tuningNowMs += 20_000;
            inst.DataUpdate(null, ref idleData);
            Assert.Equal(4, transport.Col01Sent.Count);

            // Display test ending repaints the logo cleanly when the menu is closed.
            plugin.DisplayTestActive = true;
            inst.DataUpdate(null, ref idleData);
            plugin.DisplayTestActive = false;
            inst.DataUpdate(null, ref idleData);
            Assert.Equal(5, transport.Col01Sent.Count);
            Assert.Equal(0x50, transport.Col01Sent[4][4]);

            // Display test ending while the tuning menu is open preserves the open state
            // so logo refreshes remain paused until the user closes the menu.
            feedInput!(pressed, 34);
            tuningNowMs += 120;
            feedInput!(released, 34);
            plugin.DisplayTestActive = true;
            inst.DataUpdate(null, ref idleData);
            plugin.DisplayTestActive = false;
            inst.DataUpdate(null, ref idleData);
            Assert.Equal(5, transport.Col01Sent.Count);

            feedInput!(pressed, 34);
            tuningNowMs += 120;
            feedInput!(released, 34);
            inst.DataUpdate(null, ref idleData);
            Assert.Equal(6, transport.Col01Sent.Count);
            Assert.Equal(0x50, transport.Col01Sent[5][4]);

            // Leaving logo modes disposes the watch cleanly.
            inst.DisplaySettingsForTest.IdleDisplayMode = DisplaySettings.IdleModeBlank;
            inst.DataUpdate(null, ref idleData);
            Assert.True(watches[0].Disposed);
        }

        [Fact]
        public void BasicOledLogo_PausesDuringClutchBitePoint_HoldsThroughSettle_AndRepaintsOnce()
        {
            using var noSettings = NoPersistedSettings();
            var plugin = PluginWithWheel("PSWBMW", out var wheelbase, out var transport, withDisplayEncoder: true);
            plugin.InstallEncodersForTest();

            var inst = InstanceWith(new FakeLedModuleHost(), "PSWBMW");
            inst.PluginResolver = () => plugin;

            long tuningNowMs = 10_000;
            DateTime displayNow = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
            Action<byte[], int>? feedInput = null;
            var btn28 = new ButtonPlace { ReportId = 1, ByteIndex = 4, Mask = 0x80 };
            var clutchAxis = new AxisPlace { ReportId = 1, ByteIndex = 23, LogicalMin = 0, LogicalMax = 65535 };

            inst.LocateTuningButtonForTest = _ => btn28;
            inst.LocateClutchAxisForTest = _ => clutchAxis;
            inst.WatchCol01ForTest = (_, cb) =>
            {
                feedInput = cb;
                return new FakeInputWatch();
            };
            inst.TuningClockForTest = () => tuningNowMs;
            inst.DisplayClockForTest = () => displayNow;

            var doc = FullDocument();
            doc["displayMode"] = "Gear";
            doc["idleDisplayMode"] = DisplaySettings.IdleModeLogo;
            doc["idleDisplayMinutes"] = 0;
            inst.SetSettings(doc, isDefault: false);

            var idleData = new GameData();
            inst.DataUpdate(null, ref idleData);
            Assert.Single(transport.Col01Sent);
            Assert.Equal(0x50, transport.Col01Sent[0][4]);

            byte[] ClutchReport(ushort y)
            {
                var buf = new byte[34];
                buf[0] = 1;
                buf[23] = (byte)(y & 0xFF);
                buf[24] = (byte)(y >> 8);
                return buf;
            }

            // Seed rest, then pull both clutch paddles for 20 s: zero 0x50 resends while held.
            feedInput!(ClutchReport(65535), 34);
            feedInput!(ClutchReport(0), 34);
            displayNow = displayNow.AddSeconds(20);
            tuningNowMs += 20_000;
            inst.DataUpdate(null, ref idleData);
            Assert.Single(transport.Col01Sent);

            // Release paddles: stay paused through the 300 ms settle window.
            feedInput!(ClutchReport(65535), 34);
            int settleMs = FanaBridge.Core.Display.Session.TuningMenuTracker.DefaultClutchReleaseSettleMs;
            displayNow = displayNow.AddMilliseconds(settleMs - 1);
            tuningNowMs += settleMs - 1;
            inst.DataUpdate(null, ref idleData);
            Assert.Single(transport.Col01Sent);

            // Once settle elapses, next frame repaints 0x50 exactly once, and the following frame stays quiet.
            displayNow = displayNow.AddMilliseconds(1);
            tuningNowMs += 1;
            inst.DataUpdate(null, ref idleData);
            Assert.Equal(2, transport.Col01Sent.Count);
            Assert.Equal(0x50, transport.Col01Sent[1][4]);

            displayNow = displayNow.AddSeconds(1);
            tuningNowMs += 1_000;
            inst.DataUpdate(null, ref idleData);
            Assert.Equal(2, transport.Col01Sent.Count);
        }

        // ── Rim vibration motors ───────────────────────────────────────────

        private const string RumbleWheel = "CSSWPORSCHE";

        private static readonly byte[] RumbleStop = { 0x01, 0xF8, 0x09, 0x01, 0x03, 0x00, 0x00, 0x00 };

        private static DeviceConfig BuiltInConfig(string wheelCode)
        {
            var profile = WheelProfileStore.FindByWheelType(wheelCode);
            Assert.NotNull(profile);
            return new DeviceConfig { Profile = profile, Capabilities = new WheelCapabilities(profile) };
        }

        /// <summary>Wheel vibration reports (01 F8 09 01 03 m1 m2 00) on the wire.</summary>
        private static List<byte[]> RumbleFrames(FakeTransport t) =>
            t.Col01Sent.Where(r => r.Length == 8 && r[1] == 0xF8 && r[2] == 0x09
                                   && r[3] == 0x01 && r[4] == 0x03).ToList();

        // A rim with motors on the base, its device, and a haptics host that
        // sets a level every frame until the test says otherwise.
        private static FanatecWheelDeviceInstance RumblingDevice(
            out FanatecPlugin plugin, out FakeTransport transport, out FakeHapticsHost haptics)
        {
            var p = PluginWithWheel(RumbleWheel, out _, out transport);
            p.InstallEncodersForTest();
            plugin = p;
            var config = BuiltInConfig(RumbleWheel);
            var host = new FakeHapticsHost { OnUpdate = () => p.Rumble.Set(config, 0x40, 0x80) };
            haptics = host;
            return new FanatecWheelDeviceInstance(config, null, new FakeLedModuleHost(), host)
            {
                PluginResolver = () => p,
            };
        }

        [Fact]
        public void Rumble_AFrameSetsTheLevelsTheHapticsHostAskedFor()
        {
            var inst = RumblingDevice(out _, out var transport, out _);
            var data = RunningData("3");

            inst.DataUpdate(null, ref data);

            Assert.Equal(new byte[] { 0x01, 0xF8, 0x09, 0x01, 0x03, 0x40, 0x80, 0x00 }, RumbleFrames(transport).Single());
        }

        [Fact]
        public void Rumble_AFrameInWhichNoLevelWasSet_StopsTheMotors()
        {
            var inst = RumblingDevice(out _, out var transport, out var haptics);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            haptics.OnUpdate = () => false;
            inst.DataUpdate(null, ref data);

            Assert.Equal(RumbleStop, RumbleFrames(transport).Last());
            Assert.Equal(2, RumbleFrames(transport).Count);
        }

        [Fact]
        public void Rumble_HapticsThrowing_StopsTheMotorsAndTheFrameSurvives()
        {
            var inst = RumblingDevice(out _, out var transport, out var haptics);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            haptics.OnUpdate = () => throw new InvalidOperationException("effects failed");
            inst.DataUpdate(null, ref data);

            Assert.Equal(RumbleStop, RumbleFrames(transport).Last());
        }

        [Fact]
        public void Rumble_TheWizard_StopsTheMotorsAndKeepsHapticsOut()
        {
            var inst = RumblingDevice(out var plugin, out var transport, out var haptics);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            plugin.WizardActive = true;
            inst.DataUpdate(null, ref data);

            Assert.Equal(RumbleStop, RumbleFrames(transport).Last());
            Assert.Equal(1, haptics.UpdateCount);
        }

        [Theory]
        [InlineData("switched off")]
        [InlineData("blanked")]
        [InlineData("ended")]
        public void Rumble_EveryWayOutputStops_StopsTheMotorsFirst(string how)
        {
            var inst = RumblingDevice(out _, out var transport, out var haptics);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);
            transport.Col01Sent.Clear();

            switch (how)
            {
                case "switched off":
                    ((DeviceInstance)inst).Enabled = false;
                    inst.DataUpdate(null, ref data);
                    break;
                case "blanked":
                    inst.BlankOutput();
                    break;
                default:
                    inst.End();
                    Assert.Equal(1, haptics.EndCount);
                    break;
            }

            Assert.Equal(RumbleStop, transport.Col01Sent.First());
        }

        [Fact]
        public void Rumble_AStopThatWasNotDelivered_IsSentAgainByTheNextStop()
        {
            var inst = RumblingDevice(out _, out var transport, out _);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            transport.AcceptCol01 = false;
            inst.BlankOutput();
            transport.AcceptCol01 = true;
            transport.Col01Sent.Clear();
            inst.End();

            Assert.Contains(transport.Col01Sent, r => r.SequenceEqual(RumbleStop));
        }

        // Switched off, a device gets no more frames and so no second chance of
        // its own. The stop it could not deliver is still owed in the encoder,
        // where the plugin's update thread finds it.
        [Fact]
        public void Rumble_AStopLostWhenTheDeviceIsSwitchedOff_StaysOwedForThePluginToSend()
        {
            var inst = RumblingDevice(out var plugin, out var transport, out _);
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            transport.AcceptCol01 = false;
            ((DeviceInstance)inst).Enabled = false;
            inst.DataUpdate(null, ref data);
            transport.AcceptCol01 = true;
            Assert.True(plugin.Rumble.IsActive);

            // What the plugin's update thread runs every tick, on the real clock.
            plugin.ServiceRumble();
            Assert.True(plugin.Rumble.IsActive);   // not stale yet
            System.Threading.Thread.Sleep(FanatecPlugin.RumbleStaleMs + 150);
            plugin.ServiceRumble();

            Assert.False(plugin.Rumble.IsActive);
            Assert.Equal(RumbleStop, RumbleFrames(transport).Last());
        }

        [Fact]
        public void Rumble_ADeviceThatIsNotDriving_DoesNotStopTheOneThatIs()
        {
            var driving = RumblingDevice(out var plugin, out var transport, out _);
            var data = RunningData("3");
            driving.DataUpdate(null, ref data);

            // Another rim with motors, added in SimHub but not on the base.
            var idle = new FanatecWheelDeviceInstance(
                BuiltInConfig(RumbleWheel), null, new FakeLedModuleHost(), new FakeHapticsHost())
            {
                PluginResolver = () => plugin,
            };
            idle.BlankOutput();
            idle.End();

            Assert.Single(RumbleFrames(transport));
            Assert.True(plugin.Rumble.IsActive);
        }

        [Fact]
        public void Rumble_AFrameWhoseLevelWasNotDelivered_DoesNotCountAsSet()
        {
            var plugin = PluginWithWheel(RumbleWheel, out _, out var transport);
            plugin.InstallEncodersForTest();
            var driver = new FanaBridge.Rumble.FanatecRumbleDriver(BuiltInConfig(RumbleWheel), () => plugin);

            transport.AcceptCol01 = false;
            Assert.False(driver.SendMotors(Motors(1.0, 1.0), false));

            Assert.Equal(0, driver.AcceptedCount);
        }

        [Fact]
        public void Rumble_AfterThePluginRetiresTheEncoder_AFrameStillInFlightStartsNothing()
        {
            var plugin = PluginWithWheel(RumbleWheel, out _, out var transport);
            plugin.InstallEncodersForTest();
            var driver = new FanaBridge.Rumble.FanatecRumbleDriver(BuiltInConfig(RumbleWheel), () => plugin);
            driver.SendMotors(Motors(1.0, 1.0), false);

            Assert.True(plugin.Rumble.Retire());
            Assert.False(driver.SendMotors(Motors(1.0, 1.0), false));

            Assert.Equal(RumbleStop, RumbleFrames(transport).Last());
            Assert.Equal(2, RumbleFrames(transport).Count);
        }

        [Fact]
        public void Rumble_ADeviceWithoutMotors_NeverRunsHaptics()
        {
            var plugin = PluginWithWheel("PSWBMW", out _, out var transport);
            plugin.InstallEncodersForTest();
            var haptics = new FakeHapticsHost { OnUpdate = () => true };
            var inst = new FanatecWheelDeviceInstance(BuiltInConfig("PSWBMW"), null, new FakeLedModuleHost(), haptics)
            {
                PluginResolver = () => plugin,
            };
            var data = RunningData("3");

            inst.DataUpdate(null, ref data);
            inst.BlankOutput();

            Assert.Equal(0, haptics.UpdateCount);
            Assert.Empty(RumbleFrames(transport));
        }

        [Fact]
        public void HapticsSettings_AreHandedToTheHostFromTheirOwnRoot()
        {
            var haptics = new FakeHapticsHost();
            var inst = new FanatecWheelDeviceInstance(BuiltInConfig(RumbleWheel), null, new FakeLedModuleHost(), haptics);

            inst.SetSettings(new JObject { ["haptics"] = new JObject { ["GlobalGain"] = 40 } }, false);
            inst.SetSettings(new JObject(), false);

            Assert.Equal(40, (int)haptics.Applied[0]!["GlobalGain"]!);
            Assert.Null(haptics.Applied[1]);
        }

        [Fact]
        public void HapticsSettings_TheStoredOnesAreKept_WhenTheHostHasNothingToSay()
        {
            var haptics = new FakeHapticsHost();
            var inst = new FanatecWheelDeviceInstance(BuiltInConfig(RumbleWheel), null, new FakeLedModuleHost(), haptics);
            inst.SetSettings(new JObject { ["haptics"] = new JObject { ["GlobalGain"] = 40 } }, false);

            var saved = (JObject)inst.GetSettings(false, false);

            Assert.Equal(40, (int)saved["haptics"]!["GlobalGain"]!);
        }

        [Fact]
        public void HapticsSettings_TheLiveOnesReplaceTheStoredOnes()
        {
            var haptics = new FakeHapticsHost();
            var inst = new FanatecWheelDeviceInstance(BuiltInConfig(RumbleWheel), null, new FakeLedModuleHost(), haptics);
            inst.SetSettings(new JObject { ["haptics"] = new JObject { ["GlobalGain"] = 40 } }, false);

            haptics.Live = new JObject { ["GlobalGain"] = 75 };
            var saved = (JObject)inst.GetSettings(false, false);

            Assert.Equal(75, (int)saved["haptics"]!["GlobalGain"]!);
        }

        // The stored copy is only as fresh as the last load. A save that falls
        // back to it after the user's edits were saved would undo them.
        [Fact]
        public void HapticsSettings_ASaveTheHostCannotAnswer_KeepsWhatTheLastSaveWrote()
        {
            var haptics = new FakeHapticsHost();
            var inst = new FanatecWheelDeviceInstance(BuiltInConfig(RumbleWheel), null, new FakeLedModuleHost(), haptics);
            inst.SetSettings(new JObject { ["haptics"] = new JObject { ["GlobalGain"] = 40 } }, false);
            haptics.Live = new JObject { ["GlobalGain"] = 75 };
            inst.GetSettings(false, false);

            haptics.Live = null;   // the editor is mid-edit
            var saved = (JObject)inst.GetSettings(false, false);

            Assert.Equal(75, (int)saved["haptics"]!["GlobalGain"]!);
        }

        [Fact]
        public void HapticsSettings_FirstSavedByThisBuild_AreNotDroppedByASaveTheHostCannotAnswer()
        {
            var haptics = new FakeHapticsHost();
            var inst = new FanatecWheelDeviceInstance(BuiltInConfig(RumbleWheel), null, new FakeLedModuleHost(), haptics);
            inst.SetSettings(new JObject(), false);
            haptics.Live = new JObject { ["GlobalGain"] = 75 };
            inst.GetSettings(false, false);

            haptics.Live = null;
            var saved = (JObject)inst.GetSettings(false, false);

            Assert.Equal(75, (int)saved["haptics"]!["GlobalGain"]!);
        }

        [Fact]
        public void HapticsSettings_AfterAReset_ASaveTheHostCannotAnswer_DoesNotBringTheOldOnesBack()
        {
            var haptics = new FakeHapticsHost();
            var inst = new FanatecWheelDeviceInstance(BuiltInConfig(RumbleWheel), null, new FakeLedModuleHost(), haptics);
            inst.SetSettings(new JObject { ["haptics"] = new JObject { ["IsMuted"] = false } }, false);

            haptics.Live = new JObject { ["IsMuted"] = true };   // what the host holds after its reset
            inst.LoadDefaultSettings();
            haptics.Live = null;
            var saved = (JObject)inst.GetSettings(false, false);

            Assert.True((bool)saved["haptics"]!["IsMuted"]!);
        }

        [Fact]
        public void HapticsSettings_InAFormThisBuildCannotRead_AreWrittenBackUntouched()
        {
            var haptics = new FakeHapticsHost();
            var inst = new FanatecWheelDeviceInstance(BuiltInConfig(RumbleWheel), null, new FakeLedModuleHost(), haptics);

            inst.SetSettings(new JObject { ["haptics"] = new JArray(1, 2, 3) }, false);
            var saved = (JObject)inst.GetSettings(false, false);

            Assert.Equal("[1,2,3]", saved["haptics"]!.ToString(Newtonsoft.Json.Formatting.None));
        }

        [Fact]
        public void HapticsSettings_AResetReachesTheHost_AndADeviceWithoutMotorsStoresNone()
        {
            var haptics = new FakeHapticsHost();
            var inst = new FanatecWheelDeviceInstance(BuiltInConfig(RumbleWheel), null, new FakeLedModuleHost(), haptics);
            inst.LoadDefaultSettings();
            Assert.Equal(1, haptics.DefaultsCount);

            var plain = InstanceWithHost("PSWBMW", new FakeLedModuleHost());
            plain.LoadDefaultSettings();
            Assert.Null(((JObject)plain.GetSettings(false, false))["haptics"]);
        }

        // ── The driver SimHub's haptics hands levels to ────────────────────

        private static BA63Driver.MotorStates Motors(double first, double second)
        {
            var states = new BA63Driver.MotorStates();
            states.States[0] = new BA63Driver.MotorState { Gain = first };
            states.States[1] = new BA63Driver.MotorState { Gain = second };
            return states;
        }

        [Theory]
        [InlineData(0.0, 0x00)]
        [InlineData(0.004, 0x00)]
        [InlineData(0.086, 0x16)]   // 9 percent
        [InlineData(0.090, 0x16)]   // a neighbour of the one above: same step
        [InlineData(0.5, 0x7F)]
        [InlineData(1.0, 0xFF)]
        [InlineData(1.7, 0xFF)]
        [InlineData(-0.2, 0x00)]
        [InlineData(double.NaN, 0x00)]
        public void RumbleDriver_GainBecomesAWholePercentStep(double gain, byte level)
        {
            Assert.Equal(level, FanaBridge.Rumble.FanatecRumbleDriver.Level(Motors(gain, 0).States, 0));
        }

        [Fact]
        public void RumbleDriver_SendsTheFirstTwoMotors_WhileItsWheelIsAttached()
        {
            var plugin = PluginWithWheel(RumbleWheel, out _, out var transport);
            plugin.InstallEncodersForTest();
            var driver = new FanaBridge.Rumble.FanatecRumbleDriver(BuiltInConfig(RumbleWheel), () => plugin);

            Assert.True(driver.IsConnected);
            Assert.True(driver.SendMotors(Motors(1.0, 0.5), false));

            Assert.Equal(new byte[] { 0x01, 0xF8, 0x09, 0x01, 0x03, 0xFF, 0x7F, 0x00 }, RumbleFrames(transport).Single());
            Assert.Equal(1, driver.AcceptedCount);
        }

        [Fact]
        public void RumbleDriver_ForAWheelThatIsNotAttached_NeitherStartsNorStopsAnything()
        {
            var plugin = PluginWithWheel(RumbleWheel, out _, out var transport);
            plugin.InstallEncodersForTest();
            plugin.Rumble.Set(new object(), 0x40, 0x40);   // the attached wheel's device is driving
            var other = new FanaBridge.Rumble.FanatecRumbleDriver(BuiltInConfig("PSWBMW"), () => plugin);

            Assert.False(other.IsConnected);
            other.SendMotors(Motors(1.0, 1.0), false);
            other.SendMotors(Motors(0, 0), false);
            other.Clear();

            Assert.Single(RumbleFrames(transport));
            Assert.True(plugin.Rumble.IsActive);
        }

        [Fact]
        public void RumbleDriver_WritesThroughThePluginPublishedNow()
        {
            var first = PluginWithWheel(RumbleWheel, out _, out var firstTransport);
            first.InstallEncodersForTest();
            var second = PluginWithWheel(RumbleWheel, out _, out var secondTransport);
            second.InstallEncodersForTest();
            var current = first;
            var driver = new FanaBridge.Rumble.FanatecRumbleDriver(BuiltInConfig(RumbleWheel), () => current);
            driver.SendMotors(Motors(0.5, 0.5), false);

            current = second;
            driver.SendMotors(Motors(1.0, 1.0), false);

            Assert.Single(RumbleFrames(firstTransport));
            Assert.Equal(0xFF, RumbleFrames(secondTransport).Single()[5]);
        }

        [Fact]
        public void RumbleDriver_WithNoPlugin_DoesNothing()
        {
            var driver = new FanaBridge.Rumble.FanatecRumbleDriver(BuiltInConfig(RumbleWheel), () => null!);

            Assert.False(driver.IsConnected);
            Assert.False(driver.SendMotors(Motors(1.0, 1.0), false));
            driver.Clear();
        }

        [Fact]
        public void RumbleDriver_TheWizard_StopsWhatIsRunning()
        {
            var plugin = PluginWithWheel(RumbleWheel, out _, out var transport);
            plugin.InstallEncodersForTest();
            var driver = new FanaBridge.Rumble.FanatecRumbleDriver(BuiltInConfig(RumbleWheel), () => plugin);
            driver.SendMotors(Motors(1.0, 1.0), false);

            plugin.WizardActive = true;
            driver.SendMotors(Motors(1.0, 1.0), false);

            Assert.Equal(RumbleStop, RumbleFrames(transport).Last());
        }
    }
}
