using System;

namespace FanaBridge.Core.Transport
{
    /// <summary>
    /// The connect-lifecycle surface of a device transport, layered on top of
    /// <see cref="IDeviceTransport"/> (the send/read surface the encoders and
    /// protocol readers use). <see cref="FanaBridge.Core.Devices.FanatecWheelbase"/> orchestrates against
    /// this interface rather than the concrete <see cref="FanatecTransport"/>,
    /// so its identity state machine (drain → settle → commit, SRM precedence,
    /// disconnect reset) is unit-testable with a fake transport — the layer where
    /// field bugs have historically lived.
    /// </summary>
    internal interface IConnectableTransport : IDeviceTransport, IDisposable
    {
        /// <summary>Opens the HID interfaces for the given product ID.</summary>
        bool Connect(int productId);

        /// <summary>Closes the HID interfaces and stops the reader.</summary>
        void Disconnect();

        /// <summary>Whether the connected device is still present on the HID bus.</summary>
        bool IsDevicePresent { get; }

        /// <summary>Categorised outcome of the most recent <see cref="Connect"/> attempt.</summary>
        FanatecTransport.TransportConnectStatus LastConnectStatus { get; }
    }

    /// <summary>
    /// A transport that can tell one connection from the next, for work that
    /// must only reach the base it was meant for. Optional: a transport
    /// without it is taken to have a single connection.
    /// </summary>
    public interface IConnectionIdentity
    {
        /// <summary>
        /// An object that stands for the current connection and is replaced
        /// with it, or null while there is none. Inside a batch it can't change
        /// from one connection to another.
        /// </summary>
        object Connection { get; }
    }

    /// <summary>
    /// A transport that can say where on this PC its device is plugged in.
    /// Optional: a transport without it is taken to have no location to give.
    /// </summary>
    internal interface IDeviceLocation
    {
        /// <summary>
        /// The operating system's path of the connected device's control
        /// interface, or null while disconnected. It names the device's
        /// place on this PC, so two bases of the same model on different
        /// ports have different paths. For telling one connection's device
        /// from another's, in memory: it is never logged or recorded.
        /// </summary>
        string DevicePath { get; }
    }
}
