namespace FanaBridge.Core.Devices.Identity
{
    /// <summary>
    /// What an SRM Conversion Kit lets through to the wheel. The one place for it, since it goes by
    /// the kit's firmware and the USB identity that firmware uses.
    /// </summary>
    internal static class SrmKitCapabilities
    {
        /// <summary>
        /// Whether the kit carries ITM. No known firmware does (#74), so it is only where
        /// <paramref name="switchedOn"/> says to try it (<see cref="FanatecWheelbase.ItmBehindConverterVariable"/>).
        /// </summary>
        public static bool CarriesItm(
            int vendorId, int productId, int firmwareMajor, int firmwareMinor, bool switchedOn) => switchedOn;
    }
}
