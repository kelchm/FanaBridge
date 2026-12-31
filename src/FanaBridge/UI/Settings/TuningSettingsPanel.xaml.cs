using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using FanaBridge.Core.Tuning;
using FanaBridge.Settings;

namespace FanaBridge.UI.Settings
{
    public partial class TuningSettingsPanel : UserControl
    {
        private const string NotConnectedText =
            "The wheel base isn't connected, so its tuning settings can't be read or changed.";
        private const string HardwareTestActiveText =
            "A hardware test is running, so tuning settings can't be read or changed until it finishes.";

        private FanatecDeviceSettings _settings;
        private bool _suppressEvents;
        private byte[] _state;

        // Live updates: a tap lasts one connection, and a reconnect can fall
        // between two checks, so every check renews it.
        private IDisposable _observation;
        private object _observationToken;
        private readonly DispatcherTimer _connectionTimer;
        private bool _wasConnected;
        private bool _wasHardwareTestActive;

        private bool _draggingForceFeedback;
        private byte? _pendingForceFeedbackSetup;
        private readonly DispatcherTimer _forceFeedbackDelay;
        private readonly ForceFeedbackSliders _sliders;

        /// <summary>Where the panel gets the tuning controller. Replaced in tests.</summary>
        internal Func<FanatecTuningController> TuningSource = () => FanatecPlugin.Instance?.Tuning;

        /// <summary>Whether a hardware test has the base. Replaced in tests.</summary>
        internal Func<bool> HardwareTestActiveSource = () => FanatecPlugin.Instance?.HardwareTestActive == true;

        /// <summary>Whether the base's sensitivity scale is known. Replaced in tests.</summary>
        internal Func<bool> SensitivityKnownSource = () => FanatecPlugin.Instance?.IsSensitivityScaleKnown == true;

        /// <summary>What would undo the changes to a report's setup. Replaced in tests.</summary>
        internal Func<byte[], IReadOnlyList<KeyValuePair<TuningField, byte>>> UndoSource =
            state => FanatecPlugin.Instance?.ForceFeedback?.UndoFor(state)
                ?? new KeyValuePair<TuningField, byte>[0];

        /// <summary>
        /// Undoes the changes to a setup in turn with the Ffb actions, then says
        /// how it went, on any thread. Given the setup and the connection it is
        /// for. Replaced in tests.
        /// </summary>
        internal Action<byte, object, Action<TuningWriteResult>> UndoRunner =
            (setup, connection, done) => FanatecPlugin.Instance?.ForceFeedback?.Undo(setup, connection, done);

        /// <summary>
        /// Writes values in turn with the Ffb actions. Given the setup and the
        /// connection they are for. Replaced in tests.
        /// </summary>
        internal Action<IReadOnlyList<KeyValuePair<TuningField, byte>>, byte?, object, Action<TuningWriteResult>> WriteRunner =
            (changes, setup, connection, done) =>
                FanatecPlugin.Instance?.ForceFeedback?.Write(changes, setup, connection, done);

        /// <summary>Switches setups in turn with the Ffb actions. Replaced in tests.</summary>
        internal Action<byte, object, Action<TuningWriteResult>> SetupRunner =
            (setup, connection, done) => FanatecPlugin.Instance?.ForceFeedback?.SelectSetup(setup, connection, done);

        /// <summary>Saves a setup in turn with the Ffb actions, as <see cref="UndoRunner"/> undoes one. Replaced in tests.</summary>
        internal Action<byte, object, Action<TuningWriteResult>> SaveRunner =
            (setup, connection, done) => FanatecPlugin.Instance?.ForceFeedback?.Save(setup, connection, done);

        // The change, undo or save whose outcome is still to be shown. Null:
        // there is none, or something newer has replaced what the page shows.
        private object _awaited;

        // While a change is on its way, reports are kept back: the first ones
        // still hold the old value, which would make its slider jump back.
        private bool _holdReports;
        private byte[] _heldReport;

        // What the base held when it was last saved from here.
        private byte[] _saved;

        // Set by any change the base didn't confirm.
        private bool _changeFailed;

        // The connection the shown values were read on.
        private object _connection;

        /// <summary>The sliders for every force feedback setting but strength, which has its own.</summary>
        internal ForceFeedbackSliders Sliders => _sliders;

        public TuningSettingsPanel()
        {
            InitializeComponent();
            IsVisibleChanged += OnVisibleChanged;
            Loaded += (s, e) => UpdateEnabledState();
            Unloaded += (s, e) => StopLive();

            _connectionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _connectionTimer.Tick += (s, e) => CheckConnection();

            // Keyboard and track clicks have no drag to end, so they write
            // once the value has settled.
            _forceFeedbackDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _forceFeedbackDelay.Tick += (s, e) => CommitForceFeedback();

            sldForceFeedback.AddHandler(Thumb.DragStartedEvent,
                new DragStartedEventHandler((s, e) =>
                {
                    _forceFeedbackDelay.Stop();
                    _draggingForceFeedback = true;
                    _pendingForceFeedbackSetup = _state != null
                        ? (byte?)TuningReport.SetupByte(_state)
                        : null;
                }));
            sldForceFeedback.AddHandler(Thumb.DragCompletedEvent,
                new DragCompletedEventHandler((s, e) =>
                {
                    _draggingForceFeedback = false;
                    if (e.Canceled)
                    {
                        CancelPendingForceFeedback();
                        SyncForceFeedbackFromState();
                        return;
                    }
                    CommitForceFeedback();
                }));

            _sliders = new ForceFeedbackSliders(
                panelForceFeedbackSettings,
                ForceFeedbackSetting.All.Where(s => s != ForceFeedbackSetting.Strength),
                (setting, value, setup) => StartWrite(setting.Field, setting.Encode(value), setup),
                () => _holdReports);

            Show(null);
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

        /// <summary>
        /// For a page that shows the base's settings with no device to go with
        /// them: leaves out the encoder mode, which is saved with a device, and
        /// this panel's own scrolling, which would catch the page's mouse wheel.
        /// </summary>
        internal void UseWithoutDevice()
        {
            secEncoderMode.Visibility = Visibility.Collapsed;
            var content = scroller.Content;
            scroller.Content = null;
            Content = content;
        }

        private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if ((bool)e.NewValue)
                UpdateEnabledState();
            else
                StopLive();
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

            if (enabled && IsVisible)
            {
                if (!_connectionTimer.IsEnabled)
                {
                    _connectionTimer.Start();
                    Refresh();
                }
            }
            else
            {
                StopLive();
            }
        }

        // ── Reading ──────────────────────────────────────────────────────

        /// <summary>Reads the tuning state from the base, shows it, and follows its changes.</summary>
        internal void Refresh()
        {
            StopAwaiting();
            CancelPendingForceFeedback();
            if (HardwareTestActiveSource())
            {
                ShowHardwareTestActive();
                return;
            }
            _wasHardwareTestActive = false;

            var tuning = TuningSource();
            if (tuning == null || !tuning.IsConnected)
            {
                ShowNotConnected();
                return;
            }

            _wasConnected = true;
            if (ConnectionReplaced(tuning)) _saved = null;
            _connection = tuning.Connection;
            StartObserving(tuning);

            var state = tuning.ReadTuningStateRaw();
            // The read takes up to a second, and the base can go in that time.
            if (state == null && !tuning.IsConnected)
            {
                ShowNotConnected();
                return;
            }

            // Re-tap so any BeginInvoke callback queued during the read cannot
            // overwrite the state we are about to show.
            if (_observation != null && tuning.IsConnected)
                StartObserving(tuning);

            ShowProblem(state != null
                ? null
                : "The base is connected but didn't return a complete tuning report. " +
                  "Press Refresh from device to try again.");
            Show(state);
        }

        /// <summary>Says the base is gone. The next check that finds it connected reads it again.</summary>
        private void ShowNotConnected()
        {
            _wasConnected = false;
            StopAwaiting();
            _connection = null;
            _saved = null;
            CancelPendingForceFeedback();
            StopObserving();
            ShowProblem(NotConnectedText);
            Show(null);
        }

        private void ShowHardwareTestActive()
        {
            _wasHardwareTestActive = true;
            StopAwaiting();
            CancelPendingForceFeedback();
            StopObserving();
            ShowProblem(HardwareTestActiveText);
            Show(null);
        }

        internal void CheckConnection()
        {
            bool heldForTest = HardwareTestActiveSource();
            if (heldForTest)
            {
                if (!_wasHardwareTestActive)
                    ShowHardwareTestActive();
                return;
            }
            if (_wasHardwareTestActive)
            {
                Refresh();
                return;
            }

            var tuning = TuningSource();
            bool connected = tuning != null && tuning.IsConnected;
            // A reconnect can fall between two checks, with reports missed meanwhile.
            if (connected != _wasConnected || (connected && ConnectionReplaced(tuning)))
                Refresh();
            else if (connected)
                StartObserving(tuning);
        }

        private bool ConnectionReplaced(FanatecTuningController tuning) =>
            _connection != null && !ReferenceEquals(_connection, tuning.Connection);

        private void StartObserving(FanatecTuningController tuning)
        {
            // Tap before letting go of the old one, so no report falls between.
            // Each tap carries a fresh token so queued BeginInvoke callbacks from an
            // earlier tap (or from before a completed Run/Refresh) are ignored.
            var token = new object();
            var previous = _observation;
            _observationToken = token;
            _observation = tuning.Observe(report => OnReport(report, token));
            previous?.Dispose();
        }

        private void StopObserving()
        {
            _observationToken = null;
            _observation?.Dispose();
            _observation = null;
        }

        /// <summary>Stops following the base and drops any pending edit.</summary>
        internal void StopLive()
        {
            _connectionTimer.Stop();
            StopAwaiting();
            StopObserving();
            CancelPendingForceFeedback();
        }

        // A thumb still held stays a drag until it is let go, but with no setup
        // to go with it nothing comes of it.
        private void CancelPendingForceFeedback()
        {
            _sliders.Cancel();
            _forceFeedbackDelay.Stop();
            _pendingForceFeedbackSetup = null;
        }

        // Reader thread in production; the UI thread in tests.
        private void OnReport(byte[] report, object token)
        {
            if (Dispatcher.CheckAccess())
                ShowLive(report, token);
            else
                Dispatcher.BeginInvoke(new Action(() => ShowLive(report, token)));
        }

        private void ShowLive(byte[] report, object token)
        {
            if (!ReferenceEquals(token, _observationToken)) return;
            if (_holdReports)
            {
                _heldReport = report;
                return;
            }
            // The tap also sees replies to our own writes. Only the write
            // result can tell whether a reply confirmed the original setup.
            ShowProblem(null);
            Show(report, saveMode: false);
        }

        // ── Writing ──────────────────────────────────────────────────────

        /// <summary>
        /// Sends one change in turn with the Ffb actions. The page keeps showing
        /// what was chosen until it is known what the base holds.
        /// </summary>
        private void Start(Action<Action<TuningWriteResult>> send)
        {
            var tuning = TuningSource();
            bool testActive = HardwareTestActiveSource();
            if (testActive || tuning == null || !tuning.IsConnected || ConnectionReplaced(tuning))
            {
                _changeFailed = true;
                if (testActive) ShowHardwareTestActive();
                else if (tuning == null || !tuning.IsConnected) ShowNotConnected();
                else Refresh(); // The change was made looking at another connection's values.
                return;
            }

            var request = Await(holdReports: true);
            send(result => OnUiThread(() => OnChanged(result, request)));
        }

        private void StartWrite(TuningField field, byte value, byte? expectedSetup) => Start(done => WriteRunner(
            new[] { new KeyValuePair<TuningField, byte>(field, value) }, expectedSetup, _connection, done));

        private void OnChanged(TuningWriteResult result, object request)
        {
            if (result.Status != TuningWriteStatus.Applied) _changeFailed = true;
            if (!ReferenceEquals(request, _awaited)) return;
            // Any report the base sent after the result's own is newer than it.
            var state = result.State == null ? null : _heldReport ?? result.State;
            StopAwaiting();

            var tuning = TuningSource();
            bool connected = tuning != null && tuning.IsConnected;
            if (result.Status == TuningWriteStatus.ReadFailed && !connected)
            {
                ShowNotConnected();
                return;
            }
            if (RefusedByNewConnection(result, tuning))
            {
                Refresh();
                return;
            }

            // Reports still on their way are from before the base went quiet.
            if (state == null && _observation != null && connected)
                StartObserving(tuning);

            ShowProblem(ProblemFor(result));
            Show(state, saveMode: state != null && TuningReport.SameValues(state, result.State)
                && result.Status != TuningWriteStatus.NotConfirmed
                && result.Status != TuningWriteStatus.SetupChanged);
        }

        /// <summary>Starts waiting for an outcome in place of any other, and returns what stands for it.</summary>
        private object Await(bool holdReports)
        {
            var held = holdReports ? null : _heldReport;
            _holdReports = holdReports;
            if (!holdReports) _heldReport = null;
            var request = _awaited = new object();
            if (held != null) Show(held, saveMode: false);
            return request;
        }

        private void StopAwaiting()
        {
            _awaited = null;
            _holdReports = false;
            _heldReport = null;
        }

        private void OnUiThread(Action action)
        {
            if (Dispatcher.CheckAccess()) action();
            else Dispatcher.BeginInvoke(action);
        }

        // Refused because the connection it was for has ended, yet the base is there.
        private static bool RefusedByNewConnection(TuningWriteResult result, FanatecTuningController tuning) =>
            result.Status == TuningWriteStatus.NotConnected && tuning != null && tuning.IsConnected;

        private static string ProblemFor(TuningWriteResult result)
        {
            switch (result.Status)
            {
                case TuningWriteStatus.Applied:
                    return null;
                case TuningWriteStatus.NotConnected:
                    return NotConnectedText;
                case TuningWriteStatus.ReadFailed:
                    return "Nothing was changed. The base is connected but didn't return a complete tuning report.";
                case TuningWriteStatus.Refused:
                    return "Nothing was changed. In the Standard tuning menu only Auto Setup and Custom can be selected.";
                case TuningWriteStatus.SetupChanged:
                    return "Nothing was changed. The base switched to a different setup before the change could be sent.";
                case TuningWriteStatus.SendFailed:
                    return "The change couldn't be sent to the base in full. " +
                           "Press Refresh from device to check what it holds.";
                case TuningWriteStatus.NotApplied:
                    return "The base didn't take the change. The values shown are what it holds now.";
                default:
                    return result.State != null
                        ? "The setup changed before the base could confirm the change. " +
                          "Switch back to the original setup and press Refresh from device to check."
                        : "The change was sent, but no complete tuning report came back to confirm it. " +
                          "Press Refresh from device to check.";
            }
        }

        /// <summary>Sends the slider's value, if it differs from what the base holds.</summary>
        internal void CommitForceFeedback()
        {
            _forceFeedbackDelay.Stop();
            var expectedSetup = _pendingForceFeedbackSetup;
            _pendingForceFeedbackSetup = null;
            if (_state == null) return;

            // A setup switch arrived while the edit was pending: drop the
            // stale slider value instead of writing it onto the new setup.
            if (expectedSetup == null || TuningReport.SetupByte(_state) != expectedSetup.Value)
            {
                SyncForceFeedbackFromState();
                return;
            }

            int percent = (int)Math.Round(sldForceFeedback.Value);
            // With a change on its way, what the base holds may not be what is shown.
            if (!_holdReports && percent == TuningField.ForceFeedback.Raw(_state)) return;

            StartWrite(TuningField.ForceFeedback, (byte)percent, expectedSetup);
        }

        private void SyncForceFeedbackFromState()
        {
            _suppressEvents = true;
            try
            {
                bool known = _state != null;
                sldForceFeedback.Value = known ? TuningField.ForceFeedback.Raw(_state) : 0;
                txtForceFeedback.Text = known ? (int)Math.Round(sldForceFeedback.Value) + "%" : "";
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        // ── Showing ──────────────────────────────────────────────────────

        private void ShowProblem(string problem)
        {
            txtProblem.Text = problem ?? "";
            panelProblem.Visibility = problem != null ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// Shows a tuning report, or that none is known. The saved encoder
        /// mode is only ever written here, from what the base reported, so a
        /// choice the base didn't take is never stored.
        /// </summary>
        private void Show(byte[] state, bool saveMode = true)
        {
            _suppressEvents = true;
            try
            {
                _state = state;
                bool known = state != null;

                string modeTag = known ? TuningReport.EncoderModeOf(state)?.ToString() : null;
                if (modeTag != null && saveMode)
                    _settings?.UpdateEncoderMode(modeTag);

                txtSource.Text = !known
                    ? "Not read from the base."
                    : _observation != null
                        ? "Following the base: changes made at the wheel show here."
                        : "Read from the base.";

                txtSetup.Text = known ? TuningReport.Describe(state) : "Setup not known";
                BuildSetupButtons(state);
                txtAutoSetup.Visibility = known && TuningReport.IsAutoSetup(state)
                    ? Visibility.Visible : Visibility.Collapsed;

                if (_pendingForceFeedbackSetup != null &&
                    (!known || TuningReport.SetupByte(state) != _pendingForceFeedbackSetup.Value))
                {
                    _forceFeedbackDelay.Stop();
                    _pendingForceFeedbackSetup = null;
                }

                sldForceFeedback.IsEnabled = known;
                // WPF takes the mouse from a disabled thumb, which ends its drag.
                if (!known) _draggingForceFeedback = false;
                if (_pendingForceFeedbackSetup == null)
                    sldForceFeedback.Value = known ? TuningField.ForceFeedback.Raw(state) : 0;
                txtForceFeedback.Text = known ? (int)Math.Round(sldForceFeedback.Value) + "%" : "";

                bool sensitivityKnown = SensitivityKnownSource();
                _sliders.Show(state, sensitivityKnown);
                txtSensitivityUnknown.Visibility = known && !sensitivityKnown
                    ? Visibility.Visible : Visibility.Collapsed;

                btnUndo.IsEnabled = known && UndoSource(state).Count > 0;
                btnSave.IsEnabled = known && !TuningReport.IsAutoSetup(state);
                txtSaved.Visibility = known && _saved != null && TuningReport.SameValues(state, _saved)
                    ? Visibility.Visible : Visibility.Collapsed;

                cmbEncoderMode.IsEnabled = known;
                cmbEncoderMode.SelectedItem = ItemFor(modeTag);

                lstFields.ItemsSource = known
                    ? TuningField.All.Select(f => new FieldRow(f, state)).ToList()
                    : null;

                txtTuningDump.Text = known ? FormatHexDump(state) : "(no tuning report read)";
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        private void BuildSetupButtons(byte[] state)
        {
            panelSetupButtons.Children.Clear();
            if (state == null) return;

            bool standard = TuningReport.IsStandardMenu(state);
            byte current = TuningReport.SetupNumber(state);
            byte last = standard ? (byte)0x02 : (byte)0x06;
            for (byte n = 0x01; n <= last; n++)
            {
                byte setup = n;
                var button = new Button
                {
                    Content = TuningReport.SetupName(standard, setup),
                    Tag = setup,
                    Margin = new Thickness(0, 0, 6, 6),
                    Padding = new Thickness(10, 3, 10, 3),
                    IsEnabled = setup != current,
                    FontWeight = setup == current ? FontWeights.Bold : FontWeights.Normal,
                };
                button.Click += (s, e) =>
                {
                    CancelPendingForceFeedback();
                    Start(done => SetupRunner(setup, _connection, done));
                };
                panelSetupButtons.Children.Add(button);
            }
        }

        private ComboBoxItem ItemFor(string modeTag) =>
            cmbEncoderMode.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == modeTag);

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

        /// <summary>One row of the read-only value table.</summary>
        internal sealed class FieldRow
        {
            public FieldRow(TuningField field, byte[] state)
            {
                Name = field.Name;
                Description = field.Description;
                Value = field.Format(state);
                Raw = "0x" + field.Raw(state).ToString("X2");
                Note = field.Confirmed ? "" : "unconfirmed";
            }

            public string Name { get; }
            public string Description { get; }
            public string Value { get; }
            public string Raw { get; }
            public string Note { get; }
        }

        // ── Events ───────────────────────────────────────────────────────

        private void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            Refresh();
        }

        internal void BtnUndo_Click(object sender, RoutedEventArgs e)
        {
            // A slider change still waiting to be sent would land after the undo.
            CancelPendingForceFeedback();
            if (_state == null) return;
            if (HardwareTestActiveSource())
            {
                ShowHardwareTestActive();
                return;
            }
            // Through the actions' queue, so a button press on its way can't land after it.
            byte setup = TuningReport.SetupByte(_state);
            var request = Await(holdReports: false);
            Show(_state, saveMode: false);
            UndoRunner(setup, _connection,
                result => OnUiThread(() => OnUndone(result, request)));
        }

        // What the base reported on the way was shown as it came in, so only
        // the outcome is missing.
        private void OnUndone(TuningWriteResult result, object request)
        {
            if (!ReferenceEquals(request, _awaited)) return;
            StopAwaiting();
            if (RefusedByNewConnection(result, TuningSource()))
            {
                Refresh();
                return;
            }
            if (result.State == null) Show(null);
            ShowProblem(ProblemFor(result));
        }

        internal void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            if (HardwareTestActiveSource())
            {
                ShowHardwareTestActive();
                return;
            }
            // What the sliders show is what gets saved, so a change still waiting goes first.
            _changeFailed = false;
            CommitForceFeedback();
            _sliders.CommitPending();
            if (_changeFailed || _state == null) return;

            byte setup = TuningReport.SetupByte(_state);
            var request = Await(holdReports: false);
            SaveRunner(setup, _connection,
                result => OnUiThread(() => OnSaved(result, request)));
        }

        private void OnSaved(TuningWriteResult result, object request)
        {
            if (!ReferenceEquals(request, _awaited)) return;
            StopAwaiting();
            if (RefusedByNewConnection(result, TuningSource()))
            {
                Refresh();
                return;
            }
            _saved = result.Status == TuningWriteStatus.Applied ? result.State : null;
            // Reports were shown as they came in, and the last may be newer than the save's own.
            Show(result.State == null ? null : _state ?? result.State, saveMode: false);
            ShowProblem(SaveProblemFor(result.Status));
        }

        private static string SaveProblemFor(TuningWriteStatus status)
        {
            switch (status)
            {
                case TuningWriteStatus.Applied:
                    return null;
                case TuningWriteStatus.NotConnected:
                    return NotConnectedText;
                case TuningWriteStatus.ReadFailed:
                    return "Nothing was saved. The base is connected but didn't return a complete tuning report.";
                case TuningWriteStatus.SetupChanged:
                    return "Nothing was saved. The base switched to a different setup first.";
                case TuningWriteStatus.Refused:
                    return "Nothing was saved, because a change made just before it didn't go through.";
                default:
                    return "The save couldn't be confirmed. Press Refresh from device to check the values, then save again.";
            }
        }

        private void SldForceFeedback_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (txtForceFeedback == null) return; // during InitializeComponent
            txtForceFeedback.Text = (int)Math.Round(e.NewValue) + "%";
            if (_suppressEvents || _draggingForceFeedback || _state == null) return;

            _pendingForceFeedbackSetup = TuningReport.SetupByte(_state);
            _forceFeedbackDelay.Stop();
            _forceFeedbackDelay.Start();
        }

        private void CmbEncoderMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || _settings == null) return;

            var selected = cmbEncoderMode.SelectedItem as ComboBoxItem;
            if (selected == null) return;

            if (!Enum.TryParse((string)selected.Tag, true, out EncoderMode mode)) return;

            byte? expectedSetup = _state != null ? (byte?)TuningReport.SetupByte(_state) : null;
            StartWrite(TuningField.EncoderMode, (byte)mode, expectedSetup);
        }
    }
}
