using System.Collections.Generic;
using System.Linq;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using FanaBridge.Tests.TestDoubles;
using Newtonsoft.Json;
using Xunit;

namespace FanaBridge.Tests.Core.Leds
{
    /// <summary>
    /// What the button LEDs are sent for each lighting choice, live and saved.
    /// The rule these pin: only a save sets a save flag, and a factory save
    /// never follows the reset with a colour report that would replace it.
    /// </summary>
    public class ButtonLightingTests
    {
        private static readonly byte[] FactoryLive = { 0x01, 0xF8, 0x09, 0x0D, 0x01, 0x00, 0x00, 0x00 };
        private static readonly byte[] FactorySaved = { 0x01, 0xF8, 0x09, 0x0D, 0x01, 0x00, 0x00, 0x01 };

        // 12 colour buttons (hw 0-11) and 3 brightness-only encoders (hw 12-14), like a PSWBMW.
        private static WheelCapabilities Caps(int buttons = 12, int encoders = 3)
        {
            var leds = new List<object>();
            for (int i = 0; i < buttons; i++)
                leds.Add(new { channel = "buttonRgb", hwIndex = i, role = "button", label = "b" + i });
            for (int i = 0; i < encoders; i++)
                leds.Add(new { channel = "buttonAuxIntensity", hwIndex = buttons + i, role = "encoder", label = "e" + i });
            var json = JsonConvert.SerializeObject(new { id = "TEST", name = "Test", leds });
            return new WheelCapabilities(JsonConvert.DeserializeObject<WheelProfile>(json));
        }

        private static byte[][] Run(WheelCapabilities caps, string choice, bool save, out bool ok)
        {
            var transport = new GatedTransport();
            ok = ButtonLighting.Apply(new LedEncoder(transport), caps, choice, save);
            return transport.Writes;
        }

        private static bool IsColours(byte[] r) => r.Length == 64 && r[2] == 0x02;
        private static bool IsBrightness(byte[] r) => r.Length == 64 && r[2] == 0x03;
        private static byte[] Brightness(byte[] r) => r.Skip(3).Take(15).ToArray();

        private static readonly byte[] ButtonsOnEncodersOn = Enumerable.Repeat((byte)7, 15).ToArray();
        private static readonly byte[] ButtonsOnEncodersOff =
            Enumerable.Repeat((byte)7, 12).Concat(new byte[] { 0, 0, 0 }).ToArray();

        [Fact]
        public void FactoryLive_BlanksThenShowsFactoryColours_EncodersOn_NothingSaved()
        {
            var writes = Run(Caps(), ButtonLighting.Factory, save: false, out bool ok);

            Assert.True(ok);
            Assert.Equal(3, writes.Length);
            Assert.True(IsColours(writes[0]));
            Assert.All(writes[0].Skip(3).Take(24), b => Assert.Equal(0, b));
            Assert.Equal(0, writes[0][27]);
            Assert.True(IsBrightness(writes[1]));
            Assert.Equal(ButtonsOnEncodersOn, Brightness(writes[1]));
            Assert.Equal(0, writes[1][18]);
            Assert.Equal(FactoryLive, writes[2]);
        }

        [Fact]
        public void OffLive_IsTheDarkFrame_NothingSaved()
        {
            var writes = Run(Caps(), ButtonLighting.Off, save: false, out bool ok);

            Assert.True(ok);
            Assert.Equal(2, writes.Length);
            Assert.True(IsColours(writes[0]));
            Assert.All(writes[0].Skip(3).Take(24), b => Assert.Equal(0, b));
            Assert.Equal(0, writes[0][27]);
            Assert.Equal(ButtonsOnEncodersOff, Brightness(writes[1]));
            Assert.Equal(0, writes[1][18]);
        }

        [Fact]
        public void FactorySave_SavesBrightnessThenTheFactoryReset_WithNoColourReport()
        {
            var writes = Run(Caps(), ButtonLighting.Factory, save: true, out bool ok);

            Assert.True(ok);
            Assert.Equal(2, writes.Length);
            Assert.True(IsBrightness(writes[0]));
            Assert.Equal(ButtonsOnEncodersOn, Brightness(writes[0]));
            Assert.Equal(1, writes[0][18]);
            Assert.Equal(FactorySaved, writes[1]);
        }

        [Fact]
        public void OffSave_SavesBlackColoursAndTheDarkBrightness()
        {
            var writes = Run(Caps(), ButtonLighting.Off, save: true, out bool ok);

            Assert.True(ok);
            Assert.Equal(2, writes.Length);
            Assert.True(IsColours(writes[0]));
            Assert.All(writes[0].Skip(3).Take(24), b => Assert.Equal(0, b));
            Assert.Equal(1, writes[0][27]);
            Assert.Equal(ButtonsOnEncodersOff, Brightness(writes[1]));
            Assert.Equal(1, writes[1][18]);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("preset:from-a-newer-build")]
        public void UnknownChoice_BehavesAsTheDefault(string choice)
        {
            Assert.Equal(ButtonLighting.Default, ButtonLighting.Resolve(choice));

            var writes = Run(Caps(), choice, save: false, out _);

            Assert.Equal(FactoryLive, writes.Last());
        }

        [Fact]
        public void ProfileWithoutColourButtons_GetsTheDarkFrame_AndNoFactoryReset()
        {
            var caps = Caps(buttons: 0, encoders: 3);
            Assert.False(ButtonLighting.AppliesTo(caps));

            var writes = Run(caps, ButtonLighting.Factory, save: false, out bool ok);

            Assert.True(ok);
            Assert.DoesNotContain(writes, w => w.Length == 8);
            Assert.Equal(new byte[15], Brightness(writes.Single(IsBrightness)));
        }

        [Fact]
        public void ShippedPswbmwProfile_LaysOutAsTwelveButtonsAndThreeEncoders()
        {
            var caps = new WheelCapabilities(WheelProfileStore.FindByWheelType("PSWBMW"));

            Assert.True(ButtonLighting.AppliesTo(caps));
            Assert.Equal(12, ButtonLighting.ButtonColorSlotCount(caps));
            Assert.Equal(ButtonsOnEncodersOff, ButtonLighting.Intensities(caps, auxLevel: 0));
        }
    }
}
