using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using FanaBridge.Core.Tuning;

namespace FanaBridge.UI.Settings
{
    /// <summary>
    /// A slider per force feedback setting for the Tuning tab. A change is
    /// handed on once the slider is released or has rested, together with the
    /// setup it was made on, so it can't land on another one.
    /// </summary>
    internal sealed class ForceFeedbackSliders
    {
        private sealed class Row
        {
            public ForceFeedbackSetting Setting;
            public Slider Slider;
            public TextBlock Text;
            public bool Dragging;
            // The setup the drag began on. Null: the base has left it since, or the drag was
            // cancelled, so it no longer counts. It still lasts until the thumb is let go.
            public byte? DragSetup;
            // The setup an unsent change was made on. Null: there is none.
            public byte? PendingSetup;
        }

        private readonly Action<ForceFeedbackSetting, int, byte> _commit;
        private readonly Func<bool> _changing;
        private readonly List<Row> _rows = new List<Row>();
        private readonly DispatcherTimer _delay;
        private byte[] _state;
        private bool _sensitivityKnown;
        private bool _showing;

        /// <param name="commit">Sends a setting's new value to the setup it was chosen on.</param>
        /// <param name="changing">Whether a change is on its way, so that the values last shown may not hold.</param>
        public ForceFeedbackSliders(
            Panel host, IEnumerable<ForceFeedbackSetting> settings, Action<ForceFeedbackSetting, int, byte> commit,
            Func<bool> changing)
        {
            _commit = commit;
            _changing = changing;
            // Keyboard and track clicks have no drag to end.
            _delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _delay.Tick += (s, e) => CommitPending();
            foreach (var setting in settings)
                host.Children.Add(BuildRow(setting));
        }

        private UIElement BuildRow(ForceFeedbackSetting setting)
        {
            var row = new Row
            {
                Setting = setting,
                Slider = new Slider
                {
                    Width = 260,
                    Minimum = setting.Minimum,
                    Maximum = setting.Maximum,
                    SmallChange = setting.FineStep,
                    LargeChange = setting.Step,
                    TickFrequency = setting.FineStep,
                    IsSnapToTickEnabled = true,
                    IsEnabled = false,
                    VerticalAlignment = VerticalAlignment.Center,
                    Tag = setting.Name,
                },
                Text = new TextBlock { Width = 60, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center },
            };
            row.Slider.ValueChanged += (s, e) => OnValueChanged(row);
            row.Slider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((s, e) =>
            {
                row.Dragging = true;
                row.DragSetup = _state != null ? (byte?)TuningReport.SetupByte(_state) : null;
            }));
            row.Slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((s, e) =>
            {
                row.Dragging = false;
                if (e.Canceled || row.DragSetup == null)
                {
                    row.PendingSetup = null;
                    ShowRow(row);
                }
                else CommitPending();
            }));
            _rows.Add(row);

            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            line.Children.Add(new TextBlock
            {
                Text = setting.Name, Width = 40, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            });
            line.Children.Add(new TextBlock
            {
                Text = setting.Label, Width = 150, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center,
            });
            line.Children.Add(row.Slider);
            line.Children.Add(row.Text);
            return line;
        }

        private static int ValueOf(Row row) => (int)Math.Round(row.Slider.Value);

        private void OnValueChanged(Row row)
        {
            if (_showing || _state == null || (row.Dragging && row.DragSetup == null)) return;
            row.Text.Text = row.Setting.Format(ValueOf(row));
            // Kept from the first movement: the base may switch setups mid-drag.
            row.PendingSetup = row.PendingSetup ?? TuningReport.SetupByte(_state);
            _delay.Stop();
            if (!row.Dragging) _delay.Start();
        }

        /// <summary>Hands on every change that isn't still being dragged.</summary>
        internal void CommitPending()
        {
            _delay.Stop();
            foreach (var row in _rows)
            {
                if (row.PendingSetup == null || row.Dragging) continue;
                byte setup = row.PendingSetup.Value;
                int value = ValueOf(row);
                row.PendingSetup = null;
                if (_state != null && (_changing() || row.Setting.Read(_state) != value))
                    _commit(row.Setting, value, setup);
            }
        }

        /// <summary>
        /// Drops changes that haven't been handed on. A thumb still held stays
        /// a drag, and how it moves from here on doesn't count.
        /// </summary>
        public void Cancel()
        {
            _delay.Stop();
            foreach (var row in _rows)
            {
                row.DragSetup = null;
                row.PendingSetup = null;
            }
        }

        /// <summary>
        /// Shows a report, or none. A change still being made on the same
        /// setup is left alone; one made on another setup is dropped.
        /// </summary>
        public void Show(byte[] state, bool sensitivityKnown)
        {
            _state = state;
            _sensitivityKnown = sensitivityKnown;
            foreach (var row in _rows)
            {
                if (state == null || row.DragSetup != TuningReport.SetupByte(state))
                    row.DragSetup = null;
                if (state == null || (row.PendingSetup != null && row.PendingSetup != TuningReport.SetupByte(state)))
                    row.PendingSetup = null;
                if (row.PendingSetup == null) ShowRow(row);
            }
        }

        private void ShowRow(Row row)
        {
            bool usable = _sensitivityKnown || row.Setting != ForceFeedbackSetting.Sensitivity;
            int? value = _state != null && usable ? row.Setting.Read(_state) : null;
            _showing = true;
            try
            {
                row.Slider.IsEnabled = value != null;
                // WPF takes the mouse from a disabled thumb, which ends its drag.
                if (value == null) row.Dragging = false;
                row.Slider.Value = value ?? row.Setting.Minimum;
                row.Text.Text = value != null ? row.Setting.Format(value.Value) : _state != null ? "Unknown" : "";
            }
            finally { _showing = false; }
        }
    }
}
