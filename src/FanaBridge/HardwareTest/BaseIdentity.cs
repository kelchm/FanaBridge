#nullable enable
using System;
using FanaBridge.Core.Devices;

namespace FanaBridge.HardwareTest
{
    /// <summary>
    /// Which wheel base a hardware test started on, as well as the plugin can
    /// tell: its USB product id, where on this PC it is plugged in, and the
    /// base type it reports. A test borrows the plugin's connection, and that
    /// connection reconnects by itself to whatever Fanatec base it finds. A
    /// test that switched something off on one base must not carry on, or
    /// tidy up, on another.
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

        /// <summary>The base connected now, or nothing yet: the first base to connect is then the one.</summary>
        public static BaseIdentity Of(FanatecWheelbase wheelbase)
        {
            var identity = new BaseIdentity();
            identity.IsStill(wheelbase);
            return identity;
        }

        /// <summary>
        /// Whether the base on the connection is the one the test started
        /// on. False while nothing is connected, and while a reconnected
        /// base has not yet reported its type: it is not known to be the same
        /// until it has. What was not known at the start (nothing connected,
        /// or no base type reported yet) is taken from the first connection
        /// that has it. Safe from any thread.
        /// </summary>
        public bool IsStill(FanatecWheelbase wheelbase)
        {
            if (wheelbase == null) throw new ArgumentNullException(nameof(wheelbase));
            if (!wheelbase.IsConnected) return false;
            var snap = wheelbase.Snapshot;
            if (!snap.Connected || snap.ProductId == 0) return false;
            string? path = wheelbase.DevicePath;

            lock (_sync)
            {
                if (_productId == 0)
                {
                    _productId = snap.ProductId;
                    _devicePath = path;
                    _baseType = snap.BaseType;
                    return true;
                }

                if (snap.ProductId != _productId) return false;
                if (path != null && _devicePath != null && !string.Equals(path, _devicePath, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (_baseType != 0 && snap.BaseType != _baseType) return false;

                if (_devicePath == null) _devicePath = path;
                if (_baseType == 0) _baseType = snap.BaseType;
                return true;
            }
        }
    }
}
