using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using FanaBridge.Tests.TestDoubles;
using Newtonsoft.Json;
using Xunit;

namespace FanaBridge.Tests.Core.Leds
{
    /// <summary>
    /// Button lighting outside the running frames. The rule these pin: only
    /// the user's explicit writes set a save flag, and a factory save never
    /// follows the reset with a color report that would replace it.
    /// </summary>
    public class ButtonLightingTests
    {
        private static readonly byte[] ReloadSaved = { 0x01, 0xF8, 0x09, 0x0D, 0x02, 0x00, 0x00, 0x00 };
        private static readonly byte[] FactorySaved = { 0x01, 0xF8, 0x09, 0x0D, 0x01, 0x00, 0x00, 0x01 };

        // 12 color buttons (hw 0-11) and 3 brightness-only encoders (hw 12-14), like a PSWBMW.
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

        private static WheelCapabilities Shipped(string wheel, string? module = null) =>
            new WheelCapabilities(WheelProfileStore.FindByWheelType(wheel, module));

        private static bool IsColors(byte[] r) => r.Length == 64 && r[2] == 0x02;
        private static bool IsBrightness(byte[] r) => r.Length == 64 && r[2] == 0x03;
        private static byte[] Brightness(byte[] r) => r.Skip(3).Take(15).ToArray();

        private static readonly byte[] AllOn = Enumerable.Repeat((byte)7, 15).ToArray();

        [Fact]
        public void HandBack_BlanksThenReloadsTheSavedColors_EncodersOn_NothingSaved()
        {
            var transport = new GatedTransport();

            Assert.True(ButtonLighting.HandBack(new LedEncoder(transport), Caps()));

            var writes = transport.Writes;
            Assert.Equal(3, writes.Length);
            Assert.True(IsColors(writes[0]));
            Assert.All(writes[0].Skip(3).Take(24), b => Assert.Equal(0, b));
            Assert.Equal(0, writes[0][27]);
            Assert.Equal(AllOn, Brightness(writes[1]));
            Assert.Equal(0, writes[1][18]);
            Assert.Equal(ReloadSaved, writes[2]);
        }

        [Fact]
        public void HandBack_WithoutColorButtons_JustGoesDark()
        {
            var transport = new GatedTransport();

            ButtonLighting.HandBack(new LedEncoder(transport), Caps(buttons: 0, encoders: 3));

            Assert.DoesNotContain(transport.Writes, w => w.Length == 8);
            Assert.Equal(new byte[15], Brightness(transport.Writes.Single(IsBrightness)));
        }

        [Fact]
        public void RestoreFactory_SavesBrightnessThenTheFactoryReset_WithNoColorReport()
        {
            var transport = new GatedTransport();

            Assert.True(ButtonLighting.RestoreFactory(new LedEncoder(transport), Caps()));

            var writes = transport.Writes;
            Assert.Equal(2, writes.Length);
            Assert.Equal(AllOn, Brightness(writes[0]));
            Assert.Equal(1, writes[0][18]);
            Assert.Equal(FactorySaved, writes[1]);
        }

        [Fact]
        public void Save_WritesEachButtonsColorAndTheEncoderBrightness_WithBothSaveFlags()
        {
            var transport = new GatedTransport();
            var colors = Enumerable.Repeat(Color.Red, 12)
                .Concat(new[] { Color.White, Color.Black, Color.FromArgb(128, 128, 128) })
                .ToArray();
            colors[1] = Color.FromArgb(0, 0, 255);

            Assert.True(ButtonLighting.Save(new LedEncoder(transport), Caps(), colors));

            var writes = transport.Writes;
            Assert.Equal(2, writes.Length);
            Assert.True(IsColors(writes[0]));
            // The same conversion the running frames use, big-endian per button.
            ushort red = ColorHelper.ToRgb565Premultiplied(Color.Red);
            ushort blue = ColorHelper.ToRgb565Premultiplied(Color.FromArgb(0, 0, 255));
            Assert.Equal(new[] { (byte)(red >> 8), (byte)red, (byte)(blue >> 8), (byte)blue }, writes[0].Skip(3).Take(4));
            Assert.Equal(1, writes[0][27]);

            var levels = Brightness(writes[1]);
            Assert.All(levels.Take(12), b => Assert.Equal(7, b));
            Assert.Equal(7, levels[12]);
            Assert.Equal(0, levels[13]);
            Assert.InRange(levels[14], 1, 6);
            Assert.Equal(1, writes[1][18]);
        }

        [Fact]
        public void Writes_RefuseAProfileWithoutColorButtons()
        {
            var transport = new GatedTransport();
            var leds = new LedEncoder(transport);
            var caps = Caps(buttons: 0, encoders: 3);

            Assert.False(ButtonLighting.RestoreFactory(leds, caps));
            Assert.False(ButtonLighting.Save(leds, caps, new[] { Color.White }));
            Assert.Empty(transport.Writes);
        }

        [Fact]
        public void PswbmwDefaults_AreItsFactoryColors_InButtonOrder_EncodersWhite()
        {
            // The Fanatec app's defaults, which match the wheel and its product photo.
            var expected = new[]
            {
                "#FFFFFF", "#BBFF00", "#FF0000", "#00FF00", "#FFBB00", "#00FFFF",
                "#0000FF", "#FFFFFF", "#00FF00", "#444444", "#FF00FF", "#FFFFFF",
                "#FFFFFF", "#FFFFFF", "#FFFFFF",
            };

            var colors = ButtonLighting.DefaultColors(Shipped("PSWBMW").Profile);

            Assert.Equal(expected, colors.Select(c => "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2")));
        }

        [Fact]
        public void ShippedButtonProfiles_HaveOneDefaultPerButtonLed()
        {
            foreach (var caps in new[] { Shipped("PSWBMW"), Shipped("PHUB", "PBMR"), Shipped("CSUHV2", "PBMR"), Shipped("GTSWX") })
            {
                Assert.True(ButtonLighting.AppliesTo(caps), caps.Name);
                Assert.Equal(caps.ButtonLedCount, ButtonLighting.DefaultColors(caps.Profile).Length);
                Assert.All(ButtonLighting.ButtonLeds(caps.Profile), l => Assert.NotNull(ButtonLighting.ParseColor(l.DefaultColor)));
            }
        }

        [Fact]
        public void PhotoLayout_OnlyWhenEveryButtonLedIsPlaced()
        {
            var placed = new[] { Shipped("PSWBMW"), Shipped("PHUB", "PBMR"), Shipped("CSUHV2", "PBMR") };
            foreach (var caps in placed)
            {
                Assert.True(ButtonLighting.HasPhotoLayout(caps.Profile));
                Assert.All(ButtonLighting.ButtonLeds(caps.Profile), l =>
                {
                    Assert.InRange(l.EditorPosition!.X, 0, 1);
                    Assert.InRange(l.EditorPosition!.Y, 0, 1);
                });
            }
            Assert.False(ButtonLighting.HasPhotoLayout(Shipped("GTSWX").Profile));
            Assert.False(ButtonLighting.HasPhotoLayout(Caps().Profile));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("FFFFFF")]
        [InlineData("#GGGGGG")]
        [InlineData("#FFF")]
        public void DefaultColor_ThatDoesNotParse_IsWhite(string? value)
        {
            Assert.Null(ButtonLighting.ParseColor(value!));
        }
    }
}
