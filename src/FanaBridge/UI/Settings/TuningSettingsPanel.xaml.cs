using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using FanaBridge.Core.Tuning;
using FanaBridge.Settings;

namespace FanaBridge.UI.Settings
{
    public partial class TuningSettingsPanel : UserControl
    {
        private const string NotConnectedText =
            "The wheel base isn't connected, so the encoder mode can't be read or changed.";
        private const string HardwareTestActiveText =
            "A hardware test is running, so the encoder mode can't be read or changed until it finishes.";

        private FanatecDeviceSettings _settings;
        private bool _suppressEvents;

        /// <summary>Where the panel gets the tuning controller. Replaced in tests.</summary>
        internal Func<FanatecTuningController> TuningSource = () => FanatecPlugin.Instance?.Tuning;

        /// <summary>Whether a hardware test has the base. Replaced in tests.</summary>
        internal Func<bool> HardwareTestActiveSource = () => FanatecPlugin.Instance?.HardwareTestActive == true;

        public TuningSettingsPanel()
        {
            InitializeComponent();
            IsVisibleChanged += OnVisibleChanged;
        }

        /// <summary>
        /// Binds the panel to the device's settings owner.
        /// Call once after construction, before the panel is displayed.
        /// </summary>
        internal void Bind(FanatecDeviceSettings settings)
        {
            _settings = settings;
            UpdateEnabledState();
        }

        private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if ((bool)e.NewValue)
                UpdateEnabledState();
        }

        /// <summary>
        /// Toggles between the disabled hint and the live controls based
        /// on the EnableTuning feature flag, then syncs with the device.
        /// </summary>
        private void UpdateEnabledState()
        {
            var plugin = FanatecPlugin.Instance;
            bool enabled = plugin?.Settings?.EnableTuning == true;

            // Without a plugin the flag reads false whether or not the user set
            // it, so the stock hint would send someone to a settings page that
            // is not there to tell them to turn on something already on.
            txtDisabledHint.Text = plugin == null
                ? "FanaBridge is not running, so these settings cannot be read from or " +
                  "written to the wheel. Enable the plugin to use them."
                : "Tuning features are disabled. Enable them in the FanaBridge plugin " +
                  "settings under Experimental Features.";

            panelDisabled.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            panelEnabled.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

            if (enabled)
                Refresh();
        }

        /// <summary>Reads the tuning state from the base and shows it.</summary>
        internal void Refresh()
        {
            if (HardwareTestActiveSource())
            {
                Show(null, HardwareTestActiveText);
                return;
            }

            var tuning = TuningSource();
            if (tuning == null || !tuning.IsConnected)
            {
                Show(null, NotConnectedText);
                return;
            }

            var state = tuning.ReadTuningStateRaw();
            // The read takes up to a second, and the base can go in that time.
            if (state == null && !tuning.IsConnected)
            {
                Show(null, NotConnectedText);
                return;
            }

            Show(state, state != null
                ? null
                : "The base is connected but didn't return a complete tuning report. " +
                  "Press Refresh from device to try again.");
        }

        /// <summary>Asks the base to change mode, then shows what it holds.</summary>
        private void Apply(EncoderMode mode)
        {
            if (HardwareTestActiveSource())
            {
                Show(null, HardwareTestActiveText);
                return;
            }

            var tuning = TuningSource();
            if (tuning == null || !tuning.IsConnected)
            {
                Show(null, NotConnectedText);
                return;
            }

            var result = tuning.SetEncoderMode(mode);
            bool lostDuringRead = result.Status == EncoderModeWriteStatus.ReadFailed && !tuning.IsConnected;
            Show(result.State, lostDuringRead ? NotConnectedText : ProblemFor(result), saveMode: result.Status != EncoderModeWriteStatus.NotConfirmed);
        }

        private string ProblemFor(EncoderModeWriteResult result)
        {
            switch (result.Status)
            {
                case EncoderModeWriteStatus.Applied:
                    return null;
                case EncoderModeWriteStatus.NotConnected:
                    return NotConnectedText;
                case EncoderModeWriteStatus.ReadFailed:
                    return "Nothing was changed. The base is connected but didn't return a complete tuning report.";
                case EncoderModeWriteStatus.SendFailed:
                    return "The change couldn't be sent to the base in full. " +
                           "Press Refresh from device to check what it holds.";
                case EncoderModeWriteStatus.NotApplied:
                    return "The base didn't take the change. It still reports "
                        + DescribeMode(result.State) + ".";
                default:
                    return result.State != null
                        ? "The setup changed before the base could confirm the change. " +
                          "Switch back to the original setup and press Refresh from device to check."
                        : "The change was sent, but no complete tuning report came back to confirm it. " +
                          "Press Refresh from device to check.";
            }
        }

        /// <summary>
        /// Shows a tuning report (or its absence) and any problem. The saved
        /// mode is only ever written here, from what the base reported, so a
        /// choice the base didn't take is never stored.
        /// </summary>
        private void Show(byte[] state, string problem, bool saveMode = true)
        {
            _suppressEvents = true;
            try
            {
                string modeTag;
                if (state != null)
                {
                    modeTag = TuningReport.EncoderModeOf(state)?.ToString();
                    if (modeTag != null && saveMode)
                        _settings?.UpdateEncoderMode(modeTag);
                    else if (modeTag == null && problem == null)
                        problem = "The base reports " + DescribeMode(state) + ".";

                    txtSource.Text = "Read from the base (tuning setup byte 0x"
                        + TuningReport.SetupByte(state).ToString("X2") + ").";
                }
                else
                {
                    modeTag = _settings?.Current.EncoderMode;
                    txtSource.Text = modeTag != null
                        ? "Not read from the base. Showing the mode saved earlier."
                        : "Not read from the base.";
                }

                cmbEncoderMode.SelectedItem = ItemFor(modeTag);

                txtAutoSetup.Visibility = state != null && TuningReport.IsAutoSetup(state)
                    ? Visibility.Visible : Visibility.Collapsed;
                txtProblem.Text = problem ?? "";
                panelProblem.Visibility = problem != null ? Visibility.Visible : Visibility.Collapsed;
                txtTuningDump.Text = state != null ? FormatHexDump(state) : "(no tuning report read)";
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        private ComboBoxItem ItemFor(string modeTag) =>
            cmbEncoderMode.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == modeTag);

        private string DescribeMode(byte[] state)
        {
            var item = ItemFor(TuningReport.EncoderModeOf(state)?.ToString());
            return item != null
                ? (string)item.Content
                : "an encoder mode this version doesn't know (0x"
                  + TuningReport.EncoderModeByte(state).ToString("X2") + ")";
        }

        private static string FormatHexDump(byte[] data)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < data.Length; i += 16)
            {
                sb.AppendFormat("{0:X4}  ", i);
                int end = Math.Min(i + 16, data.Length);
                for (int j = i; j < end; j++)
                {
                    sb.AppendFormat("{0:X2} ", data[j]);
                    if (j == i + 7) sb.Append(' ');
                }
                sb.AppendLine();
            }
            return sb.ToString().TrimEnd();
        }

        private void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            Refresh();
        }

        private void CmbEncoderMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            var selected = cmbEncoderMode.SelectedItem as ComboBoxItem;
            if (selected == null) return;

            if (!Enum.TryParse((string)selected.Tag, true, out EncoderMode mode)) return;

            try
            {
                Apply(mode);
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("TuningSettingsPanel: Encoder mode error: " + ex.Message);
                Show(null, "The change failed: " + ex.Message);
            }
        }
    }
}
