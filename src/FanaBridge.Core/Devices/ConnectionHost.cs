using FanaBridge.Core.Devices.Identity;

namespace FanaBridge.Core.Devices
{
    /// <summary>What kind of thing the PC is talking to.</summary>
    public enum HostKind
    {
        /// <summary>Not said yet, or nothing is connected.</summary>
        Unknown,

        /// <summary>A Fanatec wheelbase, whether or not its model is one FanaBridge knows.</summary>
        Wheelbase,

        /// <summary>A converter standing in for a wheelbase.</summary>
        Converter,
    }

    /// <summary>
    /// What the PC is talking to: a wheelbase, or a converter standing in for one, and what it
    /// lets through to the wheel. Anything that depends on the host reads this rather than
    /// testing for one product.
    /// </summary>
    public sealed class ConnectionHost
    {
        /// <summary>A host that has not said what it is. Nothing is held back on its account.</summary>
        public static readonly ConnectionHost Unknown =
            new ConnectionHost(HostKind.Unknown, 0, null, null, null, carriesItm: true);

        public HostKind Kind { get; }

        /// <summary>A wheelbase's raw BaseType byte from the FF 08 report (byte 0x02). 0 for anything else.</summary>
        public byte BaseType { get; }

        /// <summary>A wheelbase's FanaBridge code (e.g. "CSDDPlus"). Null for anything else, and when unrecognized.</summary>
        public string BaseCode { get; }

        /// <summary>Its product name, a wheelbase's code when it has no name, or null when unrecognized.</summary>
        public string Name { get; }

        /// <summary>A converter's own firmware (e.g. "6.12"). Null for anything else.</summary>
        public string ConverterFirmware { get; }

        /// <summary>Whether ITM commands and replies get through to the wheel.</summary>
        public bool CarriesItm { get; }

        private ConnectionHost(
            HostKind kind, byte baseType, string baseCode, string name, string converterFirmware, bool carriesItm)
        {
            Kind = kind;
            BaseType = baseType;
            BaseCode = baseCode;
            Name = name;
            ConverterFirmware = converterFirmware;
            CarriesItm = carriesItm;
        }

        /// <summary>The wheelbase an FF 08 report names. A base type of 0 names none.</summary>
        internal static ConnectionHost ForWheelbase(byte baseType)
        {
            if (baseType == 0)
                return Unknown;
            string code = FanatecIdentity.DecodeBaseCode(baseType);
            return new ConnectionHost(
                HostKind.Wheelbase, baseType, code, FanatecIdentity.FriendlyBase(code) ?? code, null, carriesItm: true);
        }

        /// <summary>An SRM Conversion Kit. The base type it may report is that of the base it emulates, so it has none.</summary>
        internal static ConnectionHost ForSrmConverter(string firmware, bool carriesItm) =>
            new ConnectionHost(HostKind.Converter, 0, null, "SRM Conversion Kit", firmware, carriesItm);
    }
}
