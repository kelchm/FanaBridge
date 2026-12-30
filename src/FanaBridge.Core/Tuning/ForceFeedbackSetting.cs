using System;
using System.Collections.Generic;

namespace FanaBridge.Core.Tuning
{
    /// <summary>
    /// One adjustable force feedback setting: a <see cref="TuningField"/> with
    /// the range, step and scale the wheel's own menu gives it. Values are in
    /// the menu's units (percent, degrees); only <see cref="Encode"/> deals in
    /// wire bytes.
    /// </summary>
    public sealed class ForceFeedbackSetting
    {
        /// <summary>
        /// Sensitivity's Auto, as a value one step past 2520 degrees. That is
        /// where the base has it too: its byte follows the one for 2520.
        /// </summary>
        public const int SensitivityAuto = 2530;

        private const int SensitivityMin = 90;
        private const int SensitivityMax = 2520;
        // Where a step from Auto lands: Auto has no angle to step from.
        private const int SensitivityFromAuto = 900;

        private readonly int _rawPerUnitDivisor;

        private ForceFeedbackSetting(
            TuningField field, string name, string label, int max, int step, int fineStep, int rawPerUnitDivisor = 1, int min = 0)
        {
            Field = field;
            Name = name;
            Label = label;
            Minimum = min;
            Maximum = max;
            Step = step;
            FineStep = fineStep;
            _rawPerUnitDivisor = rawPerUnitDivisor;
        }

        public TuningField Field { get; }

        /// <summary>The abbreviation the wheel's menu shows, for example "NDP".</summary>
        public string Name { get; }
        public string Label { get; }
        public int Minimum { get; }
        public int Maximum { get; }

        /// <summary>How far one button press moves the value.</summary>
        public int Step { get; }

        /// <summary>The smallest change the base stores.</summary>
        public int FineStep { get; }

        public static readonly ForceFeedbackSetting Strength =
            new ForceFeedbackSetting(TuningField.ForceFeedback, "FF", "Strength", 100, 5, 1);
        public static readonly ForceFeedbackSetting Sensitivity =
            new ForceFeedbackSetting(TuningField.Sensitivity, "SEN", "Sensitivity", SensitivityAuto, 90, 10, min: SensitivityMin);
        public static readonly ForceFeedbackSetting Scaling =
            new ForceFeedbackSetting(FieldNamed("FFS"), "FFS", "Scaling", 1, 1, 1);
        public static readonly ForceFeedbackSetting NaturalDamper =
            new ForceFeedbackSetting(FieldNamed("NDP"), "NDP", "Natural damper", 100, 5, 1);
        public static readonly ForceFeedbackSetting NaturalFriction =
            new ForceFeedbackSetting(FieldNamed("NFR"), "NFR", "Natural friction", 100, 5, 1);
        public static readonly ForceFeedbackSetting NaturalInertia =
            new ForceFeedbackSetting(FieldNamed("NIN"), "NIN", "Natural inertia", 100, 5, 1);
        public static readonly ForceFeedbackSetting Interpolation =
            new ForceFeedbackSetting(FieldNamed("INT"), "INT", "Interpolation", 20, 1, 1);
        public static readonly ForceFeedbackSetting EffectIntensity =
            new ForceFeedbackSetting(FieldNamed("FEI"), "FEI", "Force effect intensity", 100, 10, 10);
        public static readonly ForceFeedbackSetting ForceEffect =
            new ForceFeedbackSetting(FieldNamed("FOR"), "FOR", "Force effect", 120, 10, 10, rawPerUnitDivisor: 10);
        public static readonly ForceFeedbackSetting SpringEffect =
            new ForceFeedbackSetting(FieldNamed("SPR"), "SPR", "Spring effect", 120, 10, 10, rawPerUnitDivisor: 10);
        public static readonly ForceFeedbackSetting DamperEffect =
            new ForceFeedbackSetting(FieldNamed("DPR"), "DPR", "Damper effect", 120, 10, 10, rawPerUnitDivisor: 10);

        /// <summary>Every adjustable setting, in the order the controls step through them.</summary>
        public static readonly IReadOnlyList<ForceFeedbackSetting> All = Array.AsReadOnly(new[]
        {
            Strength, Sensitivity, Scaling, NaturalDamper, NaturalFriction, NaturalInertia,
            Interpolation, EffectIntensity, ForceEffect, SpringEffect, DamperEffect,
        });

        /// <summary>
        /// Whether the sensitivity scale is known for a wheelbase. It has been
        /// checked on the Podium DD1 and the ClubSport DD+ only, and bases that
        /// stop at 1080 degrees may use another one, where these bytes would
        /// set a different angle.
        /// </summary>
        public static bool IsSensitivityScaleKnown(string baseCode) =>
            baseCode == "PDD1" || baseCode == "CSDDPlus";

        /// <summary>The value a report holds, or null when the byte is outside the setting's range.</summary>
        public int? Read(byte[] report)
        {
            byte raw = Field.Raw(report);
            int value = this == Sensitivity
                ? SensitivityMin + 10 * ((raw - 0x8A) & 0xFF)
                : raw * _rawPerUnitDivisor;
            return value >= Minimum && value <= Maximum ? value : (int?)null;
        }

        /// <summary>The wire byte for a value.</summary>
        public byte Encode(int value)
        {
            if (value < Minimum || value > Maximum)
                throw new ArgumentOutOfRangeException(nameof(value));
            return this == Sensitivity
                ? (byte)(0x8A + (value - SensitivityMin) / 10)
                : (byte)(value / _rawPerUnitDivisor);
        }

        /// <summary>
        /// The value one press up (+1) or down (-1) from <paramref name="value"/>:
        /// the next multiple of <see cref="Step"/>, or of <see cref="FineStep"/>
        /// for a <paramref name="fine"/> press, held at the ends of the range.
        /// </summary>
        public int Next(int value, int direction, bool fine = false)
        {
            int step = fine ? FineStep : Step;
            int max = Maximum;
            if (this == Sensitivity)
            {
                if (value == SensitivityAuto) return SensitivityFromAuto;
                max = SensitivityMax;
            }

            int next = direction > 0
                ? (value / step + 1) * step
                : (value + step - 1) / step * step - step;
            return Math.Max(Minimum, Math.Min(max, next));
        }

        public string Format(int value)
        {
            if (this == Sensitivity) return value == SensitivityAuto ? "Auto" : value + "°";
            if (this == Scaling) return value == 0 ? "Linear" : "Peak";
            if (this == Interpolation) return value == 0 ? "Off" : value.ToString();
            return this == Strength || _rawPerUnitDivisor == 10 ? value + "%" : value.ToString();
        }

        private static TuningField FieldNamed(string name)
        {
            foreach (var field in TuningField.All)
                if (field.Name == name) return field;
            throw new ArgumentException("No tuning field " + name, nameof(name));
        }
    }
}
