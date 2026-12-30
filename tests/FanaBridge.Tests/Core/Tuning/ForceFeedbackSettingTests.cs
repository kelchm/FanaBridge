using System;
using System.Linq;
using FanaBridge.Core.Tuning;
using Xunit;

namespace FanaBridge.Tests.Core.Tuning
{
    /// <summary>The scale, range and step of each force feedback setting.</summary>
    public class ForceFeedbackSettingTests
    {
        // Setups 1 and 2 as read from a Podium DD1; the rest of each report is zero.
        private static readonly byte[] Dd1Setup1 = Report(
            0xFF, 0x03, 0x02, 0xB7, 0x50, 0x0A, 0x65, 0x00, 0x00, 0x00, 0x0A, 0x0A, 0x0A,
            0x14, 0x05, 0x32, 0x32, 0x32, 0x03, 0x01, 0x02, 0x0A);
        private static readonly byte[] Dd1Setup2 = Report(
            0xFF, 0x03, 0x03, 0x7E, 0x64, 0x0A, 0x65, 0x01, 0x00, 0x00, 0x0A, 0x0A, 0x0A,
            0x19, 0x08, 0x32, 0x32, 0x64, 0x03, 0x01, 0x02, 0x00, 0x00, 0x01, 0x01);

        private static byte[] Report(params byte[] start)
        {
            Array.Resize(ref start, 64);
            return start;
        }

        private static string Shown(byte[] report) => string.Join(" ",
            ForceFeedbackSetting.All.Select(s => s.Name + "=" + s.Format(s.Read(report)!.Value)));

        [Fact]
        public void Read_DecodesSetupsCapturedFromAPodiumDd1()
        {
            Assert.Equal("FF=80% SEN=540° FFS=Linear NDP=20 NFR=5 NIN=10 INT=2 FEI=50 FOR=100% SPR=100% DPR=100%",
                Shown(Dd1Setup1));
            Assert.Equal("FF=100% SEN=Auto FFS=Peak NDP=25 NFR=8 NIN=0 INT=2 FEI=100 FOR=100% SPR=100% DPR=100%",
                Shown(Dd1Setup2));
        }

        [Fact]
        public void EveryValue_SurvivesEncodingAndReading()
        {
            foreach (var setting in ForceFeedbackSetting.All)
                for (int value = setting.Minimum; value <= setting.Maximum; value += setting.FineStep)
                {
                    var report = new byte[64];
                    report[setting.Field.Offset + 2] = setting.Encode(value);
                    Assert.Equal(value, setting.Read(report));
                }
        }

        [Fact]
        public void Read_GivesNothing_ForAByteOutsideTheRange()
        {
            var report = Enumerable.Repeat((byte)0xC8, 64).ToArray();
            foreach (var setting in ForceFeedbackSetting.All.Where(s => s != ForceFeedbackSetting.Sensitivity))
                Assert.Null(setting.Read(report));
            report[ForceFeedbackSetting.Sensitivity.Field.Offset + 2] = 0x80; // past Auto
            Assert.Null(ForceFeedbackSetting.Sensitivity.Read(report));
        }

        [Fact]
        public void Encode_RejectsValuesOutsideTheRange()
        {
            foreach (var setting in ForceFeedbackSetting.All)
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => setting.Encode(setting.Minimum - 1));
                Assert.Throws<ArgumentOutOfRangeException>(() => setting.Encode(setting.Maximum + 1));
            }
        }

        [Theory]
        [InlineData("FF", 80, 1, 85)]
        [InlineData("FF", 82, 1, 85)]
        [InlineData("FF", 82, -1, 80)]
        [InlineData("FF", 98, 1, 100)]
        [InlineData("FF", 100, 1, 100)]
        [InlineData("FF", 0, -1, 0)]
        [InlineData("FOR", 120, 1, 120)]
        [InlineData("SEN", 540, 1, 630)]
        [InlineData("SEN", 90, -1, 90)]
        [InlineData("SEN", 2520, 1, 2520)]
        [InlineData("SEN", ForceFeedbackSetting.SensitivityAuto, 1, 900)]
        [InlineData("SEN", ForceFeedbackSetting.SensitivityAuto, -1, 900)]
        [InlineData("FFS", 0, 1, 1)]
        [InlineData("FFS", 1, 1, 1)]
        [InlineData("FFS", 1, -1, 0)]
        public void Next_StepsToTheNextMultiple_AndStopsAtTheEnds(string name, int from, int direction, int expected)
        {
            var setting = ForceFeedbackSetting.All.Single(s => s.Name == name);
            Assert.Equal(expected, setting.Next(from, direction));
        }

        [Theory]
        [InlineData("PDD1", true)]
        [InlineData("CSDDPlus", true)]
        [InlineData("CSLDD", false)]
        [InlineData(null, false)]
        public void SensitivityScale_IsKnownOnlyWhereItWasChecked(string? baseCode, bool known)
        {
            Assert.Equal(known, ForceFeedbackSetting.IsSensitivityScaleKnown(baseCode));
        }

        [Theory]
        [InlineData(810, 1, 820)]
        [InlineData(810, -1, 800)]
        [InlineData(90, -1, 90)]
        [InlineData(2520, 1, 2520)] // never into Auto
        [InlineData(ForceFeedbackSetting.SensitivityAuto, -1, 900)]
        public void AFineSensitivityPress_MovesTenDegrees_WithinTheRange(int from, int direction, int expected) =>
            Assert.Equal(expected, ForceFeedbackSetting.Sensitivity.Next(from, direction, fine: true));
    }
}
