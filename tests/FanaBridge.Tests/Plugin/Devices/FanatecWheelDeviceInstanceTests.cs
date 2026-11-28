using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FanaBridge;
using FanaBridge.Core.Devices;
using FanaBridge.Core.Devices.Identity;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Display.Protocol;
using FanaBridge.Devices;
using FanaBridge.Display;
using FanaBridge.Leds;
using FanaBridge.Settings;
using FanaBridge.UI.Devices;
using FanaBridge.UI.Settings;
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
            // Recorded col01 output (copied — the encoders reuse their buffers) so
            // display tests can assert exactly what reached the wire.
            public List<byte[]> Col01Sent { get; } = new List<byte[]>();
            public int Col03SentCount;
            public Action? OnSendCol01;
            public Action? OnReadIsConnected;
            public bool AcceptCol01 = true;
            public bool Connect(int productId) { Connected = true; return true; }
            public void Disconnect() => Connected = false;
            public void Dispose() => Disconnect();
            public bool IsConnected
            {
                get
                {
                    OnReadIsConnected?.Invoke();
                    return Connected;
                }
            }
            public bool IsDevicePresent => Connected;
            public FanatecTransport.TransportConnectStatus LastConnectStatus =>
                FanatecTransport.TransportConnectStatus.Connected;
            public bool SendCol03(byte[] data) { Col03SentCount++; return true; }
            public bool SendCol01(byte[] data)
            {
                var copy = new byte[data.Length];
                Array.Copy(data, copy, data.Length);
                Col01Sent.Add(copy);
                OnSendCol01?.Invoke();
                return AcceptCol01;
            }
            public IReportStream IdentityReports => Identity;
            public IReportStream ItmReports => FakeReportStream.Empty;
            public IReportStream SrmReports => FakeReportStream.Empty;
            public IReportStream TuningReports => FakeReportStream.Empty;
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
            if (overrideProfileId != null)
            {
                var matchKey = WheelProfileStore.MakeMatchKey(wheelCode, null);
                if (!string.IsNullOrEmpty(matchKey))
                {
                    wheelbase.SetProfileOverrides(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        [matchKey] = overrideProfileId,
                    });
                }
            }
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
            var monitor = new ConnectionMonitor(wheelbase, () => true);
            Assert.True(monitor.TryInitialConnect());
            plugin.InstallConnectionMonitorForTest(monitor);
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

            Assert.Equal(true, host.ReportedConnected);
            Assert.Equal(3, calls);
            Assert.Equal(0, host.DisplayCount);
        }

        [Fact]
        public void AnnounceEnabled_PluginUnpublishedBeforeNotifyThenRepublishedBeforeNextFrame_NotifiesEnabled()
        {
            // If the plugin is unpublished between top-of-frame capture and
            // AnnounceEnabled, then a new plugin is published before the next
            // frame, AnnounceEnabled must re-read Enabled at notification time
            // rather than caching top-of-frame presence; otherwise the binding
            // reads false on frame 1 and frame 2 sees no change, leaving the
            // device stuck greyed out.
            var inst = InstanceFor("PSWBMW");
            var pluginA = PluginWithWheel("PSWBMW", out _);
            var pluginB = PluginWithWheel("PSWBMW", out _);

            FanatecPlugin? live = pluginA;
            int topOfFrameReads = 0;
            inst.PluginResolver = () =>
            {
                if (++topOfFrameReads == 1)
                {
                    // Frame 1 captures pluginA at the top, then pluginA is unpublished
                    // before AnnounceEnabled runs.
                    live = null;
                    return pluginA;
                }
                return live;
            };

            var uiObservedEnabled = new List<bool>();
            ((System.ComponentModel.INotifyPropertyChanged)inst).PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(FanatecWheelDeviceInstance.Enabled))
                    uiObservedEnabled.Add(inst.Enabled);
            };

            var data = new GameData();
            inst.DataUpdate(null, ref data);

            Assert.Equal(new[] { false }, uiObservedEnabled);

            // A new plugin generation is published before frame 2.
            live = pluginB;
            inst.DataUpdate(null, ref data);

            Assert.Equal(new[] { false, true }, uiObservedEnabled);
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
        public void DataUpdate_TransportDroppedBeforeHeartbeatDisconnect_StopsDrivingWithinOneFrame()
        {
            var plugin = PluginWithWheel("PSWBMW", out var wheelbase, out var transport,
                withDisplayEncoder: true);
            var host = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", host);
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject
            {
                ["wheelType"] = "PSWBMW",
                ["displayMode"] = "Gear",
            }, isDefault: false);

            var data = RunningData("3");
            inst.DataUpdate(null, ref data);
            Assert.Equal(1, host.DisplayCount);
            Assert.NotEmpty(DisplayFrames(transport));

            // Fault the col03 reader (live transport health false while the
            // published snapshot still says Connected and col01 still accepts writes).
            transport.Col01Sent.Clear();
            transport.Connected = false;
            Assert.True(wheelbase.Snapshot.Connected);
            Assert.False(wheelbase.IsConnected);

            inst.DataUpdate(null, ref data);

            Assert.Equal(1, host.DisplayCount);       // no new LED frame
            Assert.Equal(1, host.StopDrivingCount);   // StopDrivingHardware ran within one frame
            var blank = Assert.Single(DisplayFrames(transport));
            Assert.Equal(SevenSegment.Blank, blank[5]);
            Assert.Equal(SevenSegment.Blank, blank[6]);
            Assert.Equal(SevenSegment.Blank, blank[7]);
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
        public void Registration_CapturesViewPerDescriptor_MatchingWheelArrivingMidLoopIsDetected()
        {
            // Main re-reads the plugin per descriptor in GetDevices rather than
            // capturing one view up front for the entire enumeration. A wheel that
            // attaches after earlier descriptors were checked must be detected when
            // its own descriptor is visited.
            var configs = FanatecDevicesRegistry.BuildConfigs().ToList();
            var secondWheel = configs
                .Where(c => c.ModuleCode == null && FanatecDeviceTables.Wheels.Values.Contains(c.WheelCode))
                .Skip(1).First();
            int targetIndex = configs.FindIndex(c => c.DeviceTypeId == secondWheel.DeviceTypeId);
            Assert.True(targetIndex > 0);

            var empty = PluginWithWheel(null, out _);
            var attached = PluginWithWheel(secondWheel.WheelCode, out _);
            int calls = 0;

            var descriptors = new FanatecDevicesRegistry()
                .GetDevices(() => calls++ < targetIndex ? empty : attached).ToList();

            Assert.True(calls > 1);
            var withUsbId = Assert.Single(descriptors, d => d.DetectionDescriptors.Any());
            Assert.Equal(secondWheel.DeviceTypeId, withUsbId.DeviceTypeID);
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
            ["itmEnabled"] = true,
            ["itmShowLapTotal"] = false,
            ["itmShowPositionTotal"] = true,
            ["itmDefaultPage"] = 3,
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
                DisplaySettings settings, DisplayType display, byte itmDeviceId, Action settingsChanged)
                => new System.Windows.Controls.ContentControl();

            public System.Windows.Controls.Control CreateTuningPanel(FanatecDeviceSettings settings)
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
            inst.SetSettings(doc, isDefault: false);

            Assert.Equal("Gear", inst.DisplaySettingsForTest.DisplayMode);
            Assert.Equal(5, inst.DisplaySettingsForTest.ItmDefaultPage);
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

        // ── Stage 1a: single-snapshot reads, LED driver construction, and restart notice (#137) ──

        [Fact]
        public void SwapSettling_DeviceStateAndResolveCapsFor_FollowCommittedAndSettlingStates()
        {
            // Serial state-transition test (not concurrent race coverage): verifies
            // GetDeviceState and ResolveCapsFor before, during, and after a swap settle.
            var t = new FakeTransport();
            var clock = new Clock();
            var wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());

            t.Identity.Enqueue(HubFrame("PHUB", "PBME"));
            clock.T += 10;
            wheelbase.UpdateIdentity();
            clock.T += 250;
            Assert.True(wheelbase.UpdateIdentity());

            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder: false);

            var hubProfile = WheelProfileStore.FindByWheelType("PHUB", "PBME");
            var bmwProfile = WheelProfileStore.FindByWheelType("PSWBMW");
            Assert.NotNull(hubProfile);
            Assert.NotNull(bmwProfile);
            var hubConfig = new DeviceConfig { Profile = hubProfile, Capabilities = new WheelCapabilities(hubProfile) };
            var bmwConfig = new DeviceConfig { Profile = bmwProfile, Capabilities = new WheelCapabilities(bmwProfile) };

            var hubInst = new FanatecWheelDeviceInstance(hubConfig);
            var bmwInst = new FanatecWheelDeviceInstance(bmwConfig);
            hubInst.PluginResolver = () => plugin;
            bmwInst.PluginResolver = () => plugin;
            Assert.Equal(DeviceState.Connected, hubInst.GetDeviceState());
            Assert.Equal(DeviceState.Scanning, bmwInst.GetDeviceState());

            // Start swap to PSWBMW: while settling, neither device reports Connected
            // and PSWBMW never receives PHUB_PBME's live capabilities.
            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 10;
            Assert.False(wheelbase.UpdateIdentity());

            Assert.Equal(DeviceState.Scanning, hubInst.GetDeviceState());
            Assert.Equal(DeviceState.Scanning, bmwInst.GetDeviceState());
            Assert.Same(bmwConfig.Capabilities, plugin.ResolveCapsFor(bmwConfig));
            Assert.Equal("PSWBMW", plugin.ResolveCapsFor(bmwConfig).Profile?.Id);

            // After settle commits, PSWBMW is Connected and PHUB_PBME is Scanning.
            clock.T += 250;
            Assert.True(wheelbase.UpdateIdentity());
            Assert.Equal(DeviceState.Scanning, hubInst.GetDeviceState());
            Assert.Equal(DeviceState.Connected, bmwInst.GetDeviceState());
            Assert.Same(wheelbase.CurrentCapabilities, plugin.ResolveCapsFor(bmwConfig));
            Assert.Same(hubConfig.Capabilities, plugin.ResolveCapsFor(hubConfig));
        }

        [Fact]
        public void LedManager_GetDriver_CapturesCurrentViewAtBuildTime()
        {
            using var profiles = new TempUserProfiles();
            profiles.Write("fb137-stage1a-led-driver.json", "PSWBMW_LED_TEST", "PSWBMW", revLeds: 5);
            profiles.Reload();

            var plugin = PluginWithWheel("PSWBMW", out var wheelbase, out _, withDisplayEncoder: false,
                overrideProfileId: "PSWBMW_LED_TEST:User");
            plugin.InstallLedEncodersForTest();

            var bmwConfig = ConfigFor("PSWBMW");
            var manager = new FanatecLedManager(bmwConfig, () => plugin);
            try
            {
                var firstDriver = manager.GetDriver();
                Assert.NotNull(firstDriver);
                try
                {
                    Assert.Equal("PSWBMW_LED_TEST", firstDriver!.Capabilities.Profile?.Id);
                    Assert.Equal(5, firstDriver.Capabilities.AllLedCount);
                    Assert.Same(plugin.Leds, firstDriver.LedsEncoderForTest);
                    Assert.Same(plugin.LegacyLeds, firstDriver.LegacyLedsEncoderForTest);
                }
                finally
                {
                    firstDriver!.Dispose();
                }

                // Change the live wheelbase override: the next GetDriver() captures
                // the current view at build time and sees the built-in profile.
                wheelbase.SetProfileOverrides(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["PSWBMW"] = "PSWBMW:BuiltIn",
                });
                wheelbase.RefreshCapabilities();

                var secondDriver = manager.GetDriver();
                Assert.NotNull(secondDriver);
                try
                {
                    Assert.Equal("PSWBMW", secondDriver!.Capabilities.Profile?.Id);
                    Assert.Same(plugin.Leds, secondDriver.LedsEncoderForTest);
                    Assert.Same(plugin.LegacyLeds, secondDriver.LegacyLedsEncoderForTest);
                }
                finally
                {
                    secondDriver!.Dispose();
                }
            }
            finally
            {
                manager.Dispose();
            }
        }

        [Fact]
        public void LedManager_GetDriver_CapturesOneViewPerBuild_NeverCrossesCores()
        {
            // A driver built by GetDriver() must resolve the plugin once and pair
            // that plugin's own encoders with that plugin's own snapshot — never
            // mixing plugin A's encoders with plugin B's snapshot or vice versa.
            using var profiles = new TempUserProfiles();
            profiles.Write("fb137-view-core-a.json", "PSWBMW_CORE_A", "PSWBMW", revLeds: 5);
            profiles.Reload();

            var pluginA = PluginWithWheel("PSWBMW", out _, out _, withDisplayEncoder: false,
                overrideProfileId: "PSWBMW_CORE_A:User");
            pluginA.InstallLedEncodersForTest();

            var pluginB = PluginWithWheel("PSWBMW", out _, out _, withDisplayEncoder: false);
            pluginB.InstallLedEncodersForTest();

            Assert.NotSame(pluginA.Leds, pluginB.Leds);
            Assert.NotSame(pluginA.LegacyLeds, pluginB.LegacyLeds);

            var bmwConfig = ConfigFor("PSWBMW");
            int resolveCalls = 0;
            // First resolve returns plugin A, every later resolve returns plugin B.
            // If GetDriver() resolved the plugin twice (once for encoders, once for
            // capabilities), it would mix plugin A's encoders with plugin B's profile.
            var manager = new FanatecLedManager(bmwConfig, () => ++resolveCalls == 1 ? pluginA : pluginB);
            try
            {
                var driverA = manager.GetDriver();
                Assert.Equal(1, resolveCalls);
                Assert.NotNull(driverA);
                try
                {
                    Assert.Equal("PSWBMW_CORE_A", driverA!.Capabilities.Profile?.Id);
                    Assert.Equal(5, driverA.Capabilities.AllLedCount);
                    Assert.Same(pluginA.Leds, driverA.LedsEncoderForTest);
                    Assert.Same(pluginA.LegacyLeds, driverA.LegacyLedsEncoderForTest);
                    Assert.NotSame(pluginB.Leds, driverA.LedsEncoderForTest);
                    Assert.NotSame(pluginB.LegacyLeds, driverA.LegacyLedsEncoderForTest);
                }
                finally
                {
                    driverA!.Dispose();
                }

                // Next build captures plugin B and pairs B's encoders with B's snapshot.
                var driverB = manager.GetDriver();
                Assert.Equal(2, resolveCalls);
                Assert.NotNull(driverB);
                try
                {
                    Assert.Equal("PSWBMW", driverB!.Capabilities.Profile?.Id);
                    Assert.Same(pluginB.Leds, driverB.LedsEncoderForTest);
                    Assert.Same(pluginB.LegacyLeds, driverB.LegacyLedsEncoderForTest);
                }
                finally
                {
                    driverB!.Dispose();
                }
            }
            finally
            {
                manager.Dispose();
            }
        }

        [Fact]
        public void LedManager_GetDriver_ThrowingPluginResolver_ReturnsNullAndReportsUnavailability()
        {
            var bmwConfig = ConfigFor("PSWBMW");
            var manager = new FanatecLedManager(bmwConfig, () => throw new InvalidOperationException("resolver boom"));
            try
            {
                Assert.False(manager.IsNoDriverReportedForTest);
                var driver = manager.GetDriver();
                Assert.Null(driver);
                Assert.True(manager.IsNoDriverReportedForTest);
            }
            finally
            {
                manager.Dispose();
            }
        }

        [Fact]
        public void DriveHardware_SamplesCapabilitiesAtDisplayAndLedPaths_MatchesMainReadPoints()
        {
            // Main samples capabilities at the display path and again at the LED
            // path. Refreshing the override during the display write must be visible
            // to the LED path's HotSwapIfNeeded in the same frame.
            using var profiles = new TempUserProfiles();
            profiles.Write("fb137-led-resample.json", "PSWBMW_LED_RESAMPLE", "PSWBMW", revLeds: 5);
            profiles.Reload();

            var plugin = PluginWithWheel("PSWBMW", out var wheelbase, out var transport,
                withDisplayEncoder: true);
            var ledHost = new FakeLedModuleHost("leds");
            var inst = InstanceWithHost("PSWBMW", ledHost);
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject
            {
                ["wheelType"] = "PSWBMW",
                ["displayMode"] = "Gear",
            }, isDefault: false);

            bool refreshedDuringDisplay = false;
            transport.OnSendCol01 = () =>
            {
                if (refreshedDuringDisplay) return;
                refreshedDuringDisplay = true;
                wheelbase.SetProfileOverrides(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["PSWBMW"] = "PSWBMW_LED_RESAMPLE:User",
                });
                wheelbase.RefreshCapabilities();
            };

            var data = RunningData("3");
            inst.DataUpdate(null, ref data);

            Assert.True(refreshedDuringDisplay);
            Assert.Equal(1, ledHost.DisplayCount);
            Assert.Equal("PSWBMW_LED_RESAMPLE", ledHost.LastHotSwapCaps?.Profile?.Id);
            Assert.Equal(5, ledHost.LastHotSwapCaps?.AllLedCount);
        }

        [Fact]
        public void DriveHardware_SamplesWheelChangeCountAtItmRestartCheck()
        {
            // Main reads WheelChangeCount at the ITM restart check inside DriveHardware,
            // not frozen from top-of-frame admission. A wheel-change commit that lands
            // after admission (during display-test handback) must trigger the ITM restart
            // check in that same frame.
            var t = new FakeTransport();
            var clock = new Clock();
            var wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());
            t.Identity.Enqueue(Ff08(0x0C, WheelWire("GTSWX")));
            clock.T += 10;
            wheelbase.UpdateIdentity();
            clock.T += 250;
            Assert.True(wheelbase.UpdateIdentity());

            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder: true);
            plugin.InstallItmEncoderForTest();
            var monitor = new ConnectionMonitor(wheelbase, () => true);
            Assert.True(monitor.TryInitialConnect());
            plugin.InstallConnectionMonitorForTest(monitor);

            var ledHost = new FakeLedModuleHost("leds");
            var inst = InstanceWithHost("GTSWX", ledHost);
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject
            {
                ["wheelType"] = "GTSWX",
                ["displayMode"] = "Gear",
                ["itmEnabled"] = true,
            }, isDefault: false);

            // Frame 1: creates display manager and ITM driver, baselines _itmWheelChangeCount.
            var data = RunningData("3");
            inst.DataUpdate(null, ref data);
            var itmDriver = (FanaBridge.Display.Drivers.ItmDisplayDriver)
                typeof(FanatecWheelDeviceInstance)
                    .GetField("_itmDisplay", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                    .GetValue(inst)!;
            Assert.NotNull(itmDriver);

            // Seed a subscription on the ITM lifecycle before frame 3 so an observable
            // cold restart (OnWheelChanged -> ColdEntry) clears the handle map and
            // re-emits bring-up commands on col03 in that same frame.
            itmDriver.Lifecycle.OnPush(new[] { new FanaBridge.Core.Display.Protocol.ItmSubscription(1, 0x0001) });

            // Enter display test on frame 2, then release it before frame 3 so frame 3
            // runs _displayManager.Clear() (col01) after admission and before the ITM check.
            plugin.DisplayTestActive = true;
            inst.DataUpdate(null, ref data);
            Assert.Equal(1, itmDriver.SubscriptionCount);
            int col03BeforeFrame3 = t.Col03SentCount;
            plugin.DisplayTestActive = false;

            // Bump WheelChangeCount via an identity commit (swap out and back to GTSWX)
            // inside the display-test handback Clear(), strictly after admission.
            bool swappedMidFrame = false;
            int beforeCount = wheelbase.WheelChangeCount;
            t.OnSendCol01 = () =>
            {
                if (swappedMidFrame) return;
                swappedMidFrame = true;
                t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
                clock.T += 10;
                wheelbase.UpdateIdentity();
                clock.T += 250;
                Assert.True(wheelbase.UpdateIdentity());

                t.Identity.Enqueue(Ff08(0x0C, WheelWire("GTSWX")));
                clock.T += 10;
                wheelbase.UpdateIdentity();
                clock.T += 250;
                Assert.True(wheelbase.UpdateIdentity());
            };

            inst.DataUpdate(null, ref data);

            Assert.True(swappedMidFrame);
            Assert.Equal(beforeCount + 2, wheelbase.WheelChangeCount);
            Assert.Equal(0, itmDriver.SubscriptionCount);
            Assert.True(t.Col03SentCount > col03BeforeFrame3,
                "Expected ITM OnWheelChanged() to trigger a cold bring-up restart in the same frame");
            int observedItmWheelChangeCount = (int)
                typeof(FanatecWheelDeviceInstance)
                    .GetField("_itmWheelChangeCount", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                    .GetValue(inst)!;
            Assert.Equal(wheelbase.WheelChangeCount, observedItmWheelChangeCount);
        }

        [Fact]
        public void DataUpdate_UnstablePublishedDuringAnnounceEnabled_ProducesNoOutput()
        {
            // Hold DataUpdate inside the AnnounceEnabled PropertyChanged callback,
            // publish an unstable snapshot (rim swap settling), then release the
            // callback. Because the output view is captured after callbacks at the
            // attachment admission point, neither 7-segment nor LED output may run.
            var plugin = PluginWithWheel("PSWBMW", out var wheelbase, out var transport,
                withDisplayEncoder: true);
            var ledHost = new FakeLedModuleHost();
            var inst = InstanceWithHost("PSWBMW", ledHost);
            inst.PluginResolver = () => plugin;
            inst.SetSettings(new JObject
            {
                ["wheelType"] = "PSWBMW",
                ["displayMode"] = "Gear",
            }, isDefault: false);

            using var inNotification = new ManualResetEventSlim(false);
            using var releaseNotification = new ManualResetEventSlim(false);
            bool notificationHit = false;

            inst.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(FanatecWheelDeviceInstance.Enabled))
                    return;
                notificationHit = true;
                inNotification.Set();
                Assert.True(releaseNotification.Wait(5000));
            };

            Exception? frameError = null;
            var frameThread = new Thread(() =>
            {
                try
                {
                    var data = RunningData("3");
                    inst.DataUpdate(null, ref data);
                }
                catch (Exception ex)
                {
                    frameError = ex;
                }
            })
            { IsBackground = true };

            bool frameStarted = false;
            try
            {
                frameStarted = true;
                frameThread.Start();
                Assert.True(inNotification.Wait(5000), "DataUpdate did not enter AnnounceEnabled notification");

                // Publish an unstable snapshot while DataUpdate is paused in PropertyChanged.
                transport.Identity.Enqueue(Ff08(0x0C, WheelWire("CSSWFORMV2")));
                Assert.False(wheelbase.UpdateIdentity());
                Assert.False(wheelbase.Snapshot.IdentityStable);

                releaseNotification.Set();
                Assert.True(frameThread.Join(5000), "DataUpdate did not finish after releasing notification");
            }
            finally
            {
                releaseNotification.Set();
                if (frameStarted && frameThread.IsAlive)
                    frameThread.Join(5000);
            }

            Assert.Null(frameError);
            Assert.True(notificationHit);
            Assert.Equal(0, ledHost.DisplayCount);
            Assert.Empty(DisplayFrames(transport));
        }

        private static void RunOnSta(Action action)
        {
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { failure = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        [Fact]
        public void UpdateRestartNotice_WheelSwapBetweenReads_NeverOpensModalRestartPrompt()
        {
            // #143 compared CurrentCapabilities with GetAttachedDeviceRegistrationCaps()
            // in two separate reads. If a different wheel (with a different LED count)
            // committed between those two reads, the mixed pair triggered the modal
            // restart prompt even though neither wheel's tabs were stale.
            var t = new FakeTransport();
            var clock = new Clock();
            var wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());

            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 10;
            wheelbase.UpdateIdentity();
            clock.T += 250;
            Assert.True(wheelbase.UpdateIdentity());

            var plugin = new FanatecPlugin { Settings = new FanatecPluginSettings() };
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder: false);

            var bmwInst = InstanceFor("PSWBMW");      // has LEDs
            var gt3Inst = InstanceFor("CSLSWGT3");    // 0 LEDs, basic display
            plugin.RegisterDeviceInstance(bmwInst);
            plugin.RegisterDeviceInstance(gt3Inst);

            // Force a full swap commit to CSLSWGT3 right between the two reads
            // UpdateRestartNotice used to make.
            bool swapFired = false;
            plugin.BetweenRestartNoticeReadsForTest = () =>
            {
                if (swapFired) return;
                swapFired = true;
                t.Identity.Enqueue(Ff08(0x0C, WheelWire("CSLSWGT3")));
                clock.T += 10;
                wheelbase.UpdateIdentity();
                clock.T += 250;
                Assert.True(wheelbase.UpdateIdentity());
            };

            bool prompted = false;
            string? promptReason = null;

            RunOnSta(() =>
            {
                var control = new SettingsControl(plugin);
                control.PromptRestartHandler = (reason, _) =>
                {
                    prompted = true;
                    promptReason = reason;
                };

                control.UpdateRestartNotice(prompt: true);
            });

            Assert.True(swapFired);
            Assert.Equal("CSLSWGT3", wheelbase.WheelCode);
            Assert.False(prompted, "Unexpected restart prompt: " + promptReason);
        }

        [Fact]
        public void UpdateRestartNotice_AfterSynchronousOverrideRefresh_PromptsWhenLayoutChanges()
        {
            // Confirms the single-snapshot path still reads the freshly refreshed
            // capabilities synchronously and prompts when the active profile's LED
            // layout genuinely diverges from the attached device's registration.
            using var profiles = new TempUserProfiles();
            profiles.Write("fb137-stage1a-restart.json", "PSWBMW_SMALL", "PSWBMW", revLeds: 4);
            profiles.Reload();

            var plugin = PluginWithWheel("PSWBMW", out var wheelbase, out _, withDisplayEncoder: false);
            plugin.Settings = new FanatecPluginSettings();
            var bmwInst = InstanceFor("PSWBMW");
            plugin.RegisterDeviceInstance(bmwInst);

            plugin.SetProfileOverrides(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PSWBMW"] = "PSWBMW_SMALL:User",
            });
            wheelbase.RefreshCapabilities();

            bool prompted = false;
            string? promptReason = null;

            RunOnSta(() =>
            {
                var control = new SettingsControl(plugin);
                control.PromptRestartHandler = (reason, _) =>
                {
                    prompted = true;
                    promptReason = reason;
                };

                control.UpdateRestartNotice(prompt: true);
            });

            Assert.True(prompted);
            Assert.Contains("LED count changed", promptReason);
        }

        [Fact]
        public void ProfilePicker_SelectionAfterWheelSwap_AppliesToRenderedAttachmentOnly()
        {
            // Render the picker for wheel A (PSWBMW), commit wheel B (CSSWFORMV2),
            // then select an item in the picker. The override must be stored under
            // A's match key and B's override must remain untouched — even if A is
            // later disconnected before another click arrives.
            using var profiles = new TempUserProfiles();
            profiles.Write("fb137-picker-a.json", "PSWBMW_PICKER_A", "PSWBMW", revLeds: 5);
            profiles.Reload();

            var t = new FakeTransport();
            var clock = new Clock();
            var wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());

            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 10;
            wheelbase.UpdateIdentity();
            clock.T += 250;
            Assert.True(wheelbase.UpdateIdentity());

            var plugin = new FanatecPlugin
            {
                Settings = new FanatecPluginSettings
                {
                    ProfileOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CSSWFORMV2"] = "keep-formv2:User",
                    },
                },
            };
            int saves = 0;
            plugin.SaveSettingsForTest = () => saves++;
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder: false);
            var monitor = new ConnectionMonitor(wheelbase, () => true);
            Assert.True(monitor.TryInitialConnect());
            plugin.InstallConnectionMonitorForTest(monitor);

            RunOnSta(() =>
            {
                var control = new SettingsControl(plugin);
                control.PromptRestartHandler = (_, __) => { };

                // Render for A (PSWBMW).
                control.UpdateStatus();
                Assert.True(control.cboProfile.Items.Count >= 2);

                int userIndex = -1;
                int builtInIndex = -1;
                for (int i = 0; i < control.cboProfile.Items.Count; i++)
                {
                    var tag = ((System.Windows.Controls.ComboBoxItem)control.cboProfile.Items[i]).Tag as ProfilePickerChoice;
                    Assert.NotNull(tag);
                    if (string.Equals(tag!.OverrideKey, "PSWBMW_PICKER_A:User", StringComparison.OrdinalIgnoreCase))
                        userIndex = i;
                    else if (string.Equals(tag.OverrideKey, "PSWBMW:BuiltIn", StringComparison.OrdinalIgnoreCase))
                        builtInIndex = i;
                }
                Assert.True(userIndex >= 0, "Expected custom profile in picker");
                Assert.True(builtInIndex >= 0, "Expected built-in profile in picker");

                // Commit B (CSSWFORMV2) without re-rendering the picker.
                t.Identity.Enqueue(Ff08(0x0C, WheelWire("CSSWFORMV2")));
                clock.T += 10;
                wheelbase.UpdateIdentity();
                clock.T += 250;
                Assert.True(wheelbase.UpdateIdentity());
                Assert.Equal("CSSWFORMV2", wheelbase.WheelCode);

                // Select A's custom profile while B is attached.
                control.cboProfile.SelectedIndex = userIndex;

                Assert.Equal("PSWBMW_PICKER_A:User", plugin.Settings.ProfileOverrides["PSWBMW"]);
                Assert.Equal("keep-formv2:User", plugin.Settings.ProfileOverrides["CSSWFORMV2"]);
                Assert.Equal(1, saves);

                // Disconnect completely, then select A's built-in profile: still applies to A.
                wheelbase.Disconnect();
                control.cboProfile.SelectedIndex = builtInIndex;

                Assert.False(plugin.Settings.ProfileOverrides.ContainsKey("PSWBMW"));
                Assert.Equal("keep-formv2:User", plugin.Settings.ProfileOverrides["CSSWFORMV2"]);
                Assert.Equal(2, saves);
            });
        }

        [Fact]
        public void ProfilePicker_AfterWheelSwapToStaleWheel_PromptsOnlyForEditedSubject_AndRefreshesBannerPassively()
        {
            // Render the picker for wheel A (PSWBMW), swap to wheel B (CSSWFORMV2)
            // whose registered device has stale tabs, then pick profiles for A:
            // - picking A's matching built-in profile must NOT prompt about B,
            //   while refreshing the banner passively to reflect B;
            // - picking A's 5-LED custom profile must prompt for A's LED count
            //   change (5), never B's (3).
            using var profiles = new TempUserProfiles();
            profiles.Write("fb137-prompt-a-small.json", "PSWBMW_PROMPT_5", "PSWBMW", revLeds: 5);
            profiles.Write("fb137-prompt-b-stale.json", "CSSWFORMV2_STALE_3", "CSSWFORMV2", revLeds: 3);
            profiles.Reload();

            var t = new FakeTransport();
            var clock = new Clock();
            var wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());

            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 10;
            wheelbase.UpdateIdentity();
            clock.T += 250;
            Assert.True(wheelbase.UpdateIdentity());

            var plugin = new FanatecPlugin
            {
                Settings = new FanatecPluginSettings
                {
                    ProfileOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["PSWBMW"] = "PSWBMW_PROMPT_5:User",
                        ["CSSWFORMV2"] = "CSSWFORMV2_STALE_3:User",
                    },
                },
            };
            plugin.SaveSettingsForTest = () => { };
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder: false);
            var monitor = new ConnectionMonitor(wheelbase, () => true);
            Assert.True(monitor.TryInitialConnect());
            plugin.InstallConnectionMonitorForTest(monitor);
            plugin.SetProfileOverrides(plugin.Settings.ProfileOverrides);
            wheelbase.RefreshCapabilities();

            // Register built-in device instances for both A and B.
            plugin.RegisterDeviceInstance(InstanceFor("PSWBMW"));
            plugin.RegisterDeviceInstance(InstanceFor("CSSWFORMV2"));

            var prompts = new List<string>();
            RunOnSta(() =>
            {
                var control = new SettingsControl(plugin);
                control.PromptRestartHandler = (reason, _) => prompts.Add(reason);

                // Render for A (currently showing PSWBMW_PROMPT_5).
                control.UpdateStatus();

                int userIndex = -1;
                int builtInIndex = -1;
                for (int i = 0; i < control.cboProfile.Items.Count; i++)
                {
                    var tag = ((System.Windows.Controls.ComboBoxItem)control.cboProfile.Items[i]).Tag as ProfilePickerChoice;
                    if (string.Equals(tag?.OverrideKey, "PSWBMW_PROMPT_5:User", StringComparison.OrdinalIgnoreCase))
                        userIndex = i;
                    else if (string.Equals(tag?.OverrideKey, "PSWBMW:BuiltIn", StringComparison.OrdinalIgnoreCase))
                        builtInIndex = i;
                }
                Assert.True(userIndex >= 0);
                Assert.True(builtInIndex >= 0);

                // Swap to stale wheel B without re-rendering A's picker.
                t.Identity.Enqueue(Ff08(0x0C, WheelWire("CSSWFORMV2")));
                clock.T += 10;
                wheelbase.UpdateIdentity();
                clock.T += 250;
                Assert.True(wheelbase.UpdateIdentity());
                Assert.Equal("CSSWFORMV2", wheelbase.WheelCode);

                // Pick A's built-in profile (matches A's registered device -> A needs no restart).
                control.cboProfile.SelectedIndex = builtInIndex;

                Assert.Empty(prompts);
                Assert.Equal(System.Windows.Visibility.Visible, control.txtRestartNotice.Visibility);

                // Now pick A's 5-LED profile: prompts for A's 5 LEDs, not B's 3 LEDs.
                control.cboProfile.SelectedIndex = userIndex;

                var reason = Assert.Single(prompts);
                Assert.Contains("5", reason);
                Assert.DoesNotContain("→ 3", reason);
            });
        }

        [Fact]
        public void ProfileDelete_AfterWheelSwapToStaleWheel_PromptsOnlyForDeletedSubject()
        {
            using var profiles = new TempUserProfiles();
            string deletedPath = profiles.Write("fb137-del-a.json", "PSWBMW_DEL_5", "PSWBMW", revLeds: 5);
            profiles.Write("fb137-del-b.json", "CSSWFORMV2_DEL_STALE_3", "CSSWFORMV2", revLeds: 3);
            profiles.Reload();
            Assert.True(File.Exists(deletedPath));

            var t = new FakeTransport();
            var clock = new Clock();
            var wheelbase = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wheelbase.AutoConnect());

            var plugin = new FanatecPlugin
            {
                Settings = new FanatecPluginSettings
                {
                    ProfileOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["PSWBMW"] = "PSWBMW_DEL_5:User",
                        ["CSSWFORMV2"] = "CSSWFORMV2_DEL_STALE_3:User",
                    },
                },
            };
            plugin.SaveSettingsForTest = () => { };
            plugin.InstallWheelbaseForTest(wheelbase, withDisplayEncoder: false);
            var monitor = new ConnectionMonitor(wheelbase, () => true);
            Assert.True(monitor.TryInitialConnect());
            plugin.InstallConnectionMonitorForTest(monitor);
            plugin.SetProfileOverrides(plugin.Settings.ProfileOverrides);

            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 10;
            wheelbase.UpdateIdentity();
            clock.T += 250;
            Assert.True(wheelbase.UpdateIdentity());

            plugin.RegisterDeviceInstance(InstanceFor("PSWBMW"));
            plugin.RegisterDeviceInstance(InstanceFor("CSSWFORMV2"));

            var prompts = new List<string>();
            RunOnSta(() =>
            {
                var control = new SettingsControl(plugin);
                control.PromptRestartHandler = (reason, _) => prompts.Add(reason);
                control.ConfirmDeleteHandler = (_, __) => System.Windows.MessageBoxResult.Yes;

                // Render for A (custom profile PSWBMW_DEL_5 is displayed).
                control.UpdateStatus();
                Assert.True(control.btnDeleteProfile.IsEnabled);

                // Swap to stale wheel B without re-rendering.
                t.Identity.Enqueue(Ff08(0x0C, WheelWire("CSSWFORMV2")));
                clock.T += 10;
                wheelbase.UpdateIdentity();
                clock.T += 250;
                Assert.True(wheelbase.UpdateIdentity());

                // Delete A's custom profile: falls back to built-in PSWBMW (matches
                // A's registered device), so must NOT prompt about stale B.
                control.btnDeleteProfile.RaiseEvent(
                    new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                Assert.Empty(prompts);
                Assert.Equal(System.Windows.Visibility.Visible, control.txtRestartNotice.Visibility);
                Assert.False(File.Exists(deletedPath));
                Assert.False(plugin.Settings.ProfileOverrides.ContainsKey("PSWBMW"));
                Assert.Equal("CSSWFORMV2_DEL_STALE_3:User", plugin.Settings.ProfileOverrides["CSSWFORMV2"]);
            });
        }

        [Fact]
        public void ProfilePicker_PersistsSettingsBeforeRefreshCapabilities_EvenWhenSubscriberThrows()
        {
            using var profiles = new TempUserProfiles();
            profiles.Write("fb137-persist-order.json", "PSWBMW_PERSIST", "PSWBMW", revLeds: 5);
            profiles.Reload();

            var plugin = PluginWithWheel("PSWBMW", out var wheelbase, out _, withDisplayEncoder: false);
            plugin.Settings = new FanatecPluginSettings();

            var order = new List<string>();
            plugin.SaveSettingsForTest = () => order.Add("save");
            wheelbase.WheelChanged += () =>
            {
                order.Add("refresh");
                throw new InvalidOperationException("subscriber boom");
            };

            RunOnSta(() =>
            {
                var control = new SettingsControl(plugin);
                control.PromptRestartHandler = (_, __) => { };
                control.UpdateStatus();

                int userIndex = -1;
                for (int i = 0; i < control.cboProfile.Items.Count; i++)
                {
                    var tag = ((System.Windows.Controls.ComboBoxItem)control.cboProfile.Items[i]).Tag as ProfilePickerChoice;
                    if (string.Equals(tag?.OverrideKey, "PSWBMW_PERSIST:User", StringComparison.OrdinalIgnoreCase))
                        userIndex = i;
                }
                Assert.True(userIndex >= 0);

                Assert.Throws<InvalidOperationException>(() => control.cboProfile.SelectedIndex = userIndex);
            });

            Assert.Equal(new[] { "save", "refresh" }, order);
            Assert.Equal("PSWBMW_PERSIST:User", plugin.Settings.ProfileOverrides["PSWBMW"]);
        }

        [Fact]
        public void DisplayTest_UsesMonitorBoundary_NotLiveTransportHealth()
        {
            // Main gates the settings display test on FanatecPlugin.IsDeviceConnected
            // (_connectionMonitor.IsConnected), not on live transport health. During a
            // col03 reader fault before the stream heartbeat runs, IsDisplayTestConnected
            // stays true and only turns false once the monitor disconnects.
            var t = new FakeTransport();
            var clock = new Clock();
            var wb = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            var monitor = new ConnectionMonitor(wb, wb.AutoConnect);
            Assert.True(monitor.TryInitialConnect());

            var plugin = new FanatecPlugin { Settings = new FanatecPluginSettings() };
            plugin.InstallWheelbaseForTest(wb, withDisplayEncoder: true);
            plugin.InstallConnectionMonitorForTest(monitor);

            RunOnSta(() =>
            {
                var control = new SettingsControl(plugin);
                Assert.True(control.IsDisplayTestConnected());

                // Fault the transport while the monitor has not yet disconnected.
                t.Connected = false;
                Assert.False(wb.IsConnected);
                Assert.True(monitor.IsConnected);
                Assert.True(plugin.IsDeviceConnected);
                Assert.True(control.IsDisplayTestConnected());

                // Pump through the 60-frame stream heartbeat check.
                for (int i = 0; i < 60; i++)
                    monitor.Update();

                Assert.False(monitor.IsConnected);
                Assert.False(plugin.IsDeviceConnected);
                Assert.False(control.IsDisplayTestConnected());
            });
        }

        [Fact]
        public void SettingsAndPluginConnectionStatus_StayFalseUntilTryConnectReturnsToMonitor()
        {
            // Main's host and settings connection status follow ConnectionMonitor.IsConnected,
            // which only flips true once TryConnect returns to the monitor — not as soon as
            // Adopt publishes the connected snapshot inside TryConnect.
            var t = new FakeTransport();
            var clock = new Clock();
            var wb = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            var plugin = new FanatecPlugin { Settings = new FanatecPluginSettings() };
            plugin.InstallWheelbaseForTest(wb, withDisplayEncoder: false);

            bool observedSnapshotConnected = false;
            bool observedPluginConnected = true;
            string? observedBaseTextBeforeReturn = null;
            string? observedBaseTextAfterReturn = null;

            RunOnSta(() =>
            {
                var control = new SettingsControl(plugin);
                ConnectionMonitor? monitor = null;
                monitor = new ConnectionMonitor(wb, () =>
                {
                    bool ok = wb.AutoConnect();
                    observedSnapshotConnected = wb.Snapshot.Connected;
                    observedPluginConnected = plugin.IsDeviceConnected;
                    control.UpdateStatus();
                    observedBaseTextBeforeReturn = control.txtBaseName.Text;
                    return ok;
                });
                plugin.InstallConnectionMonitorForTest(monitor);

                Assert.True(monitor.TryInitialConnect());
                Assert.True(plugin.IsDeviceConnected);
                control.UpdateStatus();
                observedBaseTextAfterReturn = control.txtBaseName.Text;
            });

            Assert.True(observedSnapshotConnected);
            Assert.False(observedPluginConnected);
            Assert.Equal("Not Connected", observedBaseTextBeforeReturn);
            Assert.Equal("Connecting…", observedBaseTextAfterReturn);
        }

        [Fact]
        public void AttachmentAndDetectionChecks_SampleLiveHealthBeforeSnapshot_ReopenedSessionNotAdmittedWithOldSnapshot()
        {
            // Main reads live transport health before taking identity state. If a
            // session faults, disconnects, and reopens during that check, the read
            // must observe the reopened session's snapshot rather than admitting
            // the old session's snapshot against the newly opened transport.
            var plugin = PluginWithWheel("PSWBMW", out var wb, out var transport, withDisplayEncoder: false);
            var inst = InstanceFor("PSWBMW");
            inst.PluginResolver = () => plugin;
            var config = ConfigFor("PSWBMW");

            // Baseline: all paths see the settled PSWBMW session.
            Assert.Equal(DeviceState.Connected, inst.GetDeviceState());
            var preDescriptor = Detect(config, () => plugin);
            Assert.True(Found(preDescriptor));
            Assert.Equal("CSDDPlus", FanatecPlugin.FormatBaseName(plugin.CaptureView()));

            // Helper that forces a disconnect + reopen on the first IsConnected read
            // (simulating a pause across a reader fault and session reopen).
            void ArmReopenOnNextHealthCheck()
            {
                bool reopened = false;
                transport.OnReadIsConnected = () =>
                {
                    if (reopened) return;
                    reopened = true;
                    wb.Disconnect();
                    Assert.True(wb.AutoConnect());
                };
            }

            // 1. GetDeviceState
            ArmReopenOnNextHealthCheck();
            Assert.Equal(DeviceState.Scanning, inst.GetDeviceState());

            // 2. Registry ApplyDetection
            plugin = PluginWithWheel("PSWBMW", out wb, out transport, withDisplayEncoder: false);
            ArmReopenOnNextHealthCheck();
            Assert.False(Found(Detect(config, () => plugin)));

            // 3. Registry CompatibilityTest
            plugin = PluginWithWheel("PSWBMW", out wb, out transport, withDisplayEncoder: false);
            var compatDescriptor = Detect(config, () => plugin);
            Assert.NotNull(compatDescriptor.CompatibilityTest);
            ArmReopenOnNextHealthCheck();
            Assert.False(compatDescriptor.CompatibilityTest!());

            // 4. BaseName
            plugin = PluginWithWheel("PSWBMW", out wb, out transport, withDisplayEncoder: false);
            ArmReopenOnNextHealthCheck();
            Assert.Equal("Unknown", FanatecPlugin.FormatBaseName(plugin.CaptureView()));
        }

        [Fact]
        public void Wizard_CapturesIdentityAtPreFillPointAfterWpfInitialization()
        {
            // Main reads the wheel identity inside the wizard constructor AFTER
            // InitializeComponent(), right at the pre-fill point. A reseat that
            // commits while WPF builds the controls must pre-fill the new wheel's
            // identity rather than saving the new wheel under the old identity.
            var t = new FakeTransport();
            var clock = new Clock();
            var wb = new FanatecWheelbase(t, new FakeBus(), clock.Now);
            Assert.True(wb.AutoConnect());
            t.Identity.Enqueue(Ff08(0x0C, WheelWire("PSWBMW")));
            clock.T += 10;
            wb.UpdateIdentity();
            clock.T += 250;
            Assert.True(wb.UpdateIdentity());
            Assert.Equal("PSWBMW", wb.WheelCode);

            var plugin = new FanatecPlugin();
            plugin.InstallWheelbaseForTest(wb, withDisplayEncoder: false);

            RunOnSta(() =>
            {
                var dialog = new FanaBridge.UI.Wizard.WheelProfileWizardDialog(
                    plugin,
                    afterInitializeForTest: () =>
                    {
                        // Simulate a reseat committing while WPF initializes the dialog.
                        t.Identity.Enqueue(Ff08(0x0C, WheelWire("CSSWFORMV2")));
                        clock.T += 10;
                        wb.UpdateIdentity();
                        clock.T += 250;
                        Assert.True(wb.UpdateIdentity());
                    });

                Assert.Equal("CSSWFORMV2", dialog.txtWizWheelType.Text);
                Assert.Equal("CSSWFORMV2", dialog.txtProfileName.Text);
                plugin.WizardActive = false;
            });
        }
    }
}
