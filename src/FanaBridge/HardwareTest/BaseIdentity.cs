#nullable enable
using System;
using FanaBridge.Core.Devices;

namespace FanaBridge.HardwareTest
{
    /// <summary>How the base on the plugin's connection compares with the one a hardware test started on.</summary>
    internal enum BaseMatch
    {
        /// <summary>It is that base, as far as can be told.</summary>
        Same,

        /// <summary>Nothing is connected.</summary>
        NotConnected,

        /// <summary>A base is connected and it is another one: a different product, port, or base type.</summary>
        Different,

        /// <summary>
        /// A base of the same product is connected, has not yet said which
        /// base type it is, and where it is plugged in cannot be compared:
        /// it is not known to be the same until it has.
        /// </summary>
        NotYetIdentified,
    }

    /// <summary>
    /// Which wheel base a hardware test started on, as well as the plugin can
    /// tell: its USB product id, where on this PC it is plugged in, and the
    /// base type it reports. A test borrows the plugin's connection, and that
    /// connection reconnects by itself to whatever Fanatec base it finds. A
    /// test that switched something off on one base must not carry on, or
    /// tidy up, on another.
    ///
    /// It is taken once, from one look at the connection
    /// (<see cref="StartedOn"/>), and everything a test decides about the
    /// base it is for is decided from that look.
    ///
    /// Two bases of the same model, swapped on the same USB port, cannot be
    /// told apart by any of this.
    /// </summary>
    internal sealed class BaseIdentity
    {
        private readonly object _sync = new object();
        private int _productId;
        private string? _devicePath;
        private byte _baseType;

        private BaseIdentity(WheelbaseSnapshot startedOn, bool reachable)
        {
            StartedOn = startedOn;
            Reachable = reachable;
        }

        /// <summary>The base connected now, or nothing yet: the first base to connect is then the one.</summary>
        public static BaseIdentity Of(FanatecWheelbase wheelbase)
        {
            if (wheelbase == null) throw new ArgumentNullException(nameof(wheelbase));
            // The place first, then the one snapshot everything else is read
            // from. If a reconnect falls between the two, the identity names
            // no base that exists, and nothing is sent anywhere.
            string? path = wheelbase.DevicePath;
            var snap = wheelbase.Snapshot;
            bool reachable = wheelbase.IsConnected && snap.Connected && snap.ProductId != 0;
            var identity = new BaseIdentity(snap, reachable);
            if (reachable)
            {
                identity._productId = snap.ProductId;
                identity._devicePath = path;
                identity._baseType = snap.BaseType;
            }
            return identity;
        }

        /// <summary>What the connection looked like when the identity was taken.</summary>
        public WheelbaseSnapshot StartedOn { get; }

        /// <summary>Whether a base was connected when the identity was taken.</summary>
        public bool Reachable { get; }

        /// <summary>
        /// Whether the base on the connection is the one the test started on.
        /// What was not known at the start (nothing connected, or no base
        /// type reported yet) is taken from the first connection that has it.
        ///
        /// A base that has only just reconnected has not yet said which base
        /// type it is. That alone does not make it a different base: with
        /// the same product in the same place it is the same one, and a test
        /// that is stopped at that moment still tidies up on it. A base type
        /// that has been reported and is another one always does.
        /// Safe from any thread.
        /// </summary>
        public BaseMatch Compare(FanatecWheelbase wheelbase)
        {
            if (wheelbase == null) throw new ArgumentNullException(nameof(wheelbase));
            if (!wheelbase.IsConnected) return BaseMatch.NotConnected;
            string? path = wheelbase.DevicePath;
            var snap = wheelbase.Snapshot;
            if (!snap.Connected || snap.ProductId == 0) return BaseMatch.NotConnected;

            lock (_sync)
            {
                if (_productId == 0)
                {
                    _productId = snap.ProductId;
                    _devicePath = path;
                    _baseType = snap.BaseType;
                    return BaseMatch.Same;
                }

                if (snap.ProductId != _productId) return BaseMatch.Different;
                bool placeKnown = path != null && _devicePath != null;
                if (placeKnown && !string.Equals(path, _devicePath, StringComparison.OrdinalIgnoreCase))
                    return BaseMatch.Different;
                if (_baseType != 0 && snap.BaseType != 0 && snap.BaseType != _baseType)
                    return BaseMatch.Different;
                // Not yet said which base type it is: the same product in the
                // same place is the same base. With no place to go by, it is
                // not known to be until it says.
                if (_baseType != 0 && snap.BaseType == 0 && !placeKnown)
                    return BaseMatch.NotYetIdentified;

                if (_devicePath == null) _devicePath = path;
                if (_baseType == 0) _baseType = snap.BaseType;
                return BaseMatch.Same;
            }
        }

        /// <summary>Whether the base on the connection is the one the test started on (<see cref="Compare"/>).</summary>
        public bool IsStill(FanatecWheelbase wheelbase) => Compare(wheelbase) == BaseMatch.Same;
    }
}
