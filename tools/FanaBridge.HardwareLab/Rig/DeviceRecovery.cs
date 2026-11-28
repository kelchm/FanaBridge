using System;
using System.IO;

namespace FanaBridge.HardwareLab.Rig
{
    /// <summary>
    /// Remembers a USB device the lab disabled, in a file outside the session,
    /// so it can be re-enabled after a crash. A disabled base drops off the HID
    /// bus, so without this the lab could not find it again. The file is
    /// written before pnputil disables the device and deleted only after
    /// /enable-device exits 0.
    /// </summary>
    internal static class DeviceRecovery
    {
        public static string DefaultPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanaBridge Lab", "disabled-device.txt");

        /// <summary>Where the file lives (tests point it elsewhere).</summary>
        internal static string FilePath { get; set; } = DefaultPath;

        /// <summary>The instance id of a device still to re-enable, or null.</summary>
        public static string? Pending()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                string id = File.ReadAllText(FilePath).Trim();
                return id.Length > 0 ? id : null;
            }
            catch
            {
                return null;
            }
        }

        public static void Record(string instanceId)
        {
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, instanceId);
        }

        public static void Clear()
        {
            try { File.Delete(FilePath); } catch { }
        }

        /// <summary>The command that re-enables the device by hand.</summary>
        public static string Command(string instanceId) => "pnputil /enable-device \"" + instanceId + "\"";

        public static string FailureText(string instanceId, string? error) =>
            "The lab could not re-enable the Fanatec base's USB device" + (error != null ? " (" + error + ")" : "") +
            ". It stays disabled until you run this in an administrator terminal:" + Environment.NewLine + Command(instanceId);

        /// <summary>
        /// Re-enables a pending device without a session: at startup, or from
        /// an unhandled exception or process exit. Returns null when nothing
        /// was pending or it worked, otherwise the failure text.
        /// </summary>
        public static string? RestorePending(Action<string>? log = null)
        {
            string? id = Pending();
            if (id == null) return null;
            var run = SoftwareActions.RunPnputil("/enable-device \"" + id + "\"", log ?? (_ => { }));
            if (run.Ran && run.Error == null && run.Code == 0)
            {
                Clear();
                return null;
            }
            return FailureText(id, run.Error ?? (run.Ran ? "pnputil exited with " + run.Code : null));
        }
    }
}
