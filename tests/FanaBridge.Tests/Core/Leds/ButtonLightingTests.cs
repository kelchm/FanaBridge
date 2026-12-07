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
    /// Button lighting outside SimHub's effects. The rule these pin: showing
    /// the exit frame never sets a save flag, and only a save does.
    /// </summary>
    public class ButtonLightingTests
    {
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
        public void Show_WritesTheColorsLive_WithoutSaving()
        {
            var transport = new GatedTransport();
            var colors = Enumerable.Repeat(Color.Red, 12).Concat(Enumerable.Repeat(Color.White, 3)).ToArray();

            Assert.True(ButtonLighting.Show(new LedEncoder(transport), Caps(), colors));

            var writes = transport.Writes;
            Assert.Equal(2, writes.Length);
            ushort red = ColorHelper.ToRgb565Premultiplied(Color.Red);
            Assert.True(IsColors(writes[0]));
            Assert.Equal(new[] { (byte)(red >> 8), (byte)red }, writes[0].Skip(3).Take(2));
            Assert.Equal(0, writes[0][27]);
            Assert.True(IsBrightness(writes[1]));
            Assert.Equal(AllOn, Brightness(writes[1]));
            Assert.Equal(0, writes[1][18]);
            Assert.DoesNotContain(writes, w => w.Length == 8);
        }

        [Fact]
        public void Show_WithNoColors_IsDark_EncodersOff()
        {
            var transport = new GatedTransport();

            Assert.True(ButtonLighting.Show(new LedEncoder(transport), Caps(), null));

            var writes = transport.Writes;
            Assert.All(writes[0].Skip(3).Take(24), b => Assert.Equal(0, b));
            var levels = Brightness(writes[1]);
            Assert.All(levels.Take(12), b => Assert.Equal(7, b));
            Assert.All(levels.Skip(12), b => Assert.Equal(0, b));
        }

        [Fact]
        public void PowerOnSignature_ChangesWithTheColorsAndTheProfile()
        {
            var white = Enumerable.Repeat(Color.White, 15).ToArray();
            var red = Enumerable.Repeat(Color.Red, 15).ToArray();

            Assert.Equal(ButtonLighting.PowerOnSignature(Caps(), white), ButtonLighting.PowerOnSignature(Caps(), white));
            Assert.NotEqual(ButtonLighting.PowerOnSignature(Caps(), white), ButtonLighting.PowerOnSignature(Caps(), red));
            Assert.NotEqual(
                ButtonLighting.PowerOnSignature(Shipped("PSWBMW"), white),
                ButtonLighting.PowerOnSignature(Caps(), white));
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

            Assert.True(IsBrightness(writes[1]));
            var levels = Brightness(writes[1]);
            Assert.All(levels.Take(12), b => Assert.Equal(7, b));
            Assert.Equal(7, levels[12]);
            Assert.Equal(0, levels[13]);
            Assert.InRange(levels[14], 1, 6);
            Assert.Equal(1, writes[1][18]);
        }

        [Fact]
        public void Save_RefusesAProfileWithoutColorButtons()
        {
            var transport = new GatedTransport();
            var leds = new LedEncoder(transport);
            var caps = Caps(buttons: 0, encoders: 3);

            Assert.False(ButtonLighting.Save(leds, caps, new[] { Color.White }));
            Assert.Empty(transport.Writes);
        }

        [Fact]
        public void PswbmwDefaults_AreItsFactoryColors_InButtonOrder_EncodersInTheirOwnColorsAtFull()
        {
            // The Fanatec app's defaults, which match the wheel and its product
            // photo, then the encoder rings' fixed green, red and blue.
            var expected = new[]
            {
                "#FFFFFF", "#BBFF00", "#FF0000", "#00FF00", "#FFBB00", "#00FFFF",
                "#0000FF", "#FFFFFF", "#00FF00", "#444444", "#FF00FF", "#FFFFFF",
                "#44FF00", "#FF0022", "#00BBFF",
            };

            var colors = ButtonLighting.DefaultColors(Shipped("PSWBMW").Profile);

            Assert.Equal(expected, colors.Select(c => "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2")));
        }

        [Fact]
        public void ShippedButtonProfiles_DescribeEachButtonLed()
        {
            // A color LED has a default color; a brightness-only LED has a fixed
            // color, which can't be set, and no default color.
            foreach (var caps in new[] { Shipped("PSWBMW"), Shipped("PHUB", "PBMR"), Shipped("CSUHV2", "PBMR"), Shipped("GTSWX") })
            {
                Assert.True(ButtonLighting.AppliesTo(caps), caps.Name);
                Assert.Equal(caps.ButtonLedCount, ButtonLighting.DefaultColors(caps.Profile).Length);
                Assert.All(ButtonLighting.ButtonLeds(caps.Profile), l =>
                {
                    bool fixedColor = l.Channel == LedChannel.ButtonAuxIntensity;
                    Assert.Equal(fixedColor, ButtonLighting.ParseColor(l.FixedColor) != null);
                    Assert.Equal(!fixedColor, ButtonLighting.ParseColor(l.DefaultColor) != null);
                });
            }
        }

        [Theory]
        [InlineData("#00C000", 0x00, 0xFF, 0x00)]   // brought up to full strength
        [InlineData("#804000", 0xFF, 0x80, 0x00)]
        [InlineData("#00FF00", 0x00, 0xFF, 0x00)]
        [InlineData(null, 0xFF, 0xFF, 0xFF)]        // none given: white
        public void FixedColor_IsAtFullStrength_SoBrightnessAloneDimsIt(string? given, int r, int g, int b)
        {
            var led = new LedDefinition { FixedColor = given };
            Assert.Equal(Color.FromArgb(r, g, b).ToArgb(), ButtonLighting.FixedColor(led).ToArgb());
        }

        [Fact]
        public void Settings_ResolveColorsAndRingBrightness_FromTheirOwnLists()
        {
            var profile = Shipped("PSWBMW").Profile;
            var lighting = new ButtonLightingSettings(
                new[] { "#123456" }, new int?[] { 3, null, 9 }, null, null, null);

            var shown = lighting.ResolveColors(profile);

            Assert.Equal(Color.FromArgb(0x12, 0x34, 0x56).ToArgb(), shown[0].ToArgb());
            Assert.Equal(Color.FromArgb(0xBB, 0xFF, 0x00).ToArgb(), shown[1].ToArgb());  // factory
            Assert.Equal(3, ColorHelper.ColorToIntensity(shown[12]));
            Assert.Equal(ButtonLighting.AtLevel(ButtonLighting.FixedColor(ButtonLighting.ButtonLeds(profile)[12]), 3).ToArgb(), shown[12].ToArgb());
            Assert.Equal(7, ColorHelper.ColorToIntensity(shown[13]));  // missing: full
            Assert.Equal(7, ColorHelper.ColorToIntensity(shown[14]));  // out of range: full
        }

        [Fact]
        public void Settings_StoreEachPartOnlyWhenItDiffersFromTheFactory()
        {
            var profile = Shipped("PSWBMW").Profile;
            var factory = ButtonLighting.DefaultColors(profile);

            var untouched = ButtonLightingSettings.Default.WithButtonLeds(profile, factory);
            Assert.Null(untouched.Colors);
            Assert.Null(untouched.Brightness);

            var dimmed = (Color[])factory.Clone();
            dimmed[13] = ButtonLighting.AtLevel(ButtonLighting.FixedColor(ButtonLighting.ButtonLeds(profile)[13]), 2);
            var ringOnly = ButtonLightingSettings.Default.WithButtonLeds(profile, dimmed);
            Assert.Null(ringOnly.Colors);
            Assert.Equal(new int?[] { 7, 2, 7 }, ringOnly.Brightness);

            var recolored = (Color[])factory.Clone();
            recolored[0] = Color.Red;
            var colorOnly = ButtonLightingSettings.Default.WithButtonLeds(profile, recolored);
            Assert.Equal(12, colorOnly.Colors!.Count);
            Assert.Equal("#FF0000", colorOnly.Colors[0]);
            Assert.Null(colorOnly.Brightness);
        }

        [Fact]
        public void PhotoLayout_OnlyWhenEveryButtonLedIsPlaced()
        {
            var placed = new[] { Shipped("PSWBMW"), Shipped("PHUB", "PBMR"), Shipped("CSUHV2", "PBMR"), Shipped("GTSWX") };
            foreach (var caps in placed)
            {
                Assert.True(ButtonLighting.HasPhotoLayout(caps.Profile));
                Assert.All(ButtonLighting.ButtonLeds(caps.Profile), l =>
                {
                    Assert.InRange(l.EditorPosition!.X, 0, 1);
                    Assert.InRange(l.EditorPosition!.Y, 0, 1);
                });
            }
            Assert.False(ButtonLighting.HasPhotoLayout(Caps().Profile));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("FFFFFF")]
        [InlineData("#GGGGGG")]
        [InlineData("#FFF")]
        [InlineData("#00000 ")]
        [InlineData("# 00000")]
        public void DefaultColor_ThatDoesNotParse_IsWhite(string? value)
        {
            Assert.Null(ButtonLighting.ParseColor(value!));

            var json = JsonConvert.SerializeObject(new
            {
                id = "TEST", name = "Test",
                leds = new[] { new { channel = "buttonRgb", hwIndex = 0, role = "button", label = "b0", defaultColor = value } },
            });
            var profile = JsonConvert.DeserializeObject<WheelProfile>(json);
            Assert.Equal(Color.White.ToArgb(), Assert.Single(ButtonLighting.DefaultColors(profile)).ToArgb());
        }
    }
}
