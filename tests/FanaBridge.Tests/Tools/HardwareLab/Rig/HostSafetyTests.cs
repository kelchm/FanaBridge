using System;
using System.Collections.Generic;
using System.IO;
using FanaBridge.Core.Devices;
using FanaBridge.HardwareLab.Rig;
using FanaBridge.Tests.TestDoubles;
using Xunit;

namespace FanaBridge.Tests.Tools.HardwareLab.Rig
{
    /// <summary>
    /// What keeps the developer exe from leaving the hardware worse than it
    /// found it, in the parts only it has: a disabled base can always be found
    /// again, an ambiguous device is never picked, and the lab's own
    /// connection is not closed with the ITM gate left off.
    /// </summary>
    public class HostSafetyTests : IDisposable
    {
        private readonly string _recoveryFile =
            Path.Combine(Path.GetTempPath(), "fanabridge-lab-test-" + Guid.NewGuid().ToString("N"), "disabled-device.txt");
        private readonly string _savedPath = DeviceRecovery.FilePath;

        public HostSafetyTests() { DeviceRecovery.FilePath = _recoveryFile; }

        public void Dispose()
        {
            DeviceRecovery.FilePath = _savedPath;
            try { Directory.Delete(Path.GetDirectoryName(_recoveryFile)!, recursive: true); } catch { }
        }

        private const string Base = @"USB\VID_0EB7&PID_0020";

        [Fact]
        public void A_disabled_device_is_remembered_outside_the_session_until_it_is_enabled()
        {
            Assert.Null(DeviceRecovery.Pending());
            DeviceRecovery.Record(Base + @"\ABC123");
            Assert.Equal(Base + @"\ABC123", DeviceRecovery.Pending());

            string text = DeviceRecovery.FailureText(Base + @"\ABC123", "pnputil exited with 5");
            Assert.Contains("pnputil /enable-device \"" + Base + "\\ABC123\"", text);

            DeviceRecovery.Clear();
            Assert.Null(DeviceRecovery.Pending());
        }

        [Fact]
        public void The_base_is_picked_only_when_exactly_one_working_device_matches()
        {
            var one = new List<(string, int)> { (Base + @"\A1", 0), (Base + @"&MI_00\7&1", 0), (@"USB\VID_0EB7&PID_0E03\X", 0) };
            Assert.Equal(Base + @"\A1", SoftwareActions.PickInstanceId(one, Base, requireWorking: true, out _));

            var two = new List<(string, int)> { (Base + @"\A1", 0), (Base + @"\B2", 0) };
            Assert.Null(SoftwareActions.PickInstanceId(two, Base, requireWorking: true, out string why));
            Assert.Contains("more than one", why);

            var broken = new List<(string, int)> { (Base + @"\A1", 22) };
            Assert.Null(SoftwareActions.PickInstanceId(broken, Base, requireWorking: true, out why));
            Assert.Contains("not working", why);
            // Enabling is exactly for a device that is not working.
            Assert.Equal(Base + @"\A1", SoftwareActions.PickInstanceId(broken, Base, requireWorking: false, out _));
        }

        [Fact]
        public void Disconnecting_turns_a_gate_the_lab_left_off_back_on_before_the_handles_close()
        {
            var io = new RigTransport();
            var connection = new StandaloneConnection(_ => { }, new FanatecWheelbase(io, new NoBus(), () => 0));
            Assert.True(connection.LabRig.Gate!.SendCol03(Report(0xFF, 0x05, 0x02, 0x00)));   // an interrupted gate cycle

            Assert.True(connection.DisconnectNow().Ok);
            int gateOn = io.Log.IndexOf("FF050201");
            Assert.True(gateOn >= 0, "no gate-on was sent");
            Assert.True(gateOn < io.Log.IndexOf("disconnect"), "the gate-on came after the handles closed");
            Assert.False(connection.LabRig.Gate.GatedOff);
        }

        private static byte[] Report(params byte[] head)
        {
            var b = new byte[64];
            Array.Copy(head, b, head.Length);
            return b;
        }
    }
}
