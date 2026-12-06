using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FanaBridge.Leds;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// One line under SimHub's default lighting section saying what the
    /// buttons do once SimHub closes, which SimHub's own section doesn't, and
    /// whether the wheel already powers on that way.
    /// </summary>
    internal sealed class ButtonLightingNote : UserControl
    {
        private readonly Func<bool> _defaultLightingOn;
        private readonly bool _hasEncoderRings;
        private readonly Func<PowerOnLightingStatus> _status;
        private readonly TextBlock _text;
        private readonly DispatcherTimer _timer;

        public ButtonLightingNote(
            Func<bool> defaultLightingOn, bool hasEncoderRings, Func<PowerOnLightingStatus> status)
        {
            _defaultLightingOn = defaultLightingOn ?? throw new ArgumentNullException(nameof(defaultLightingOn));
            _hasEncoderRings = hasEncoderRings;
            _status = status ?? throw new ArgumentNullException(nameof(status));

            // Side margins match the color notice at the top of the tab, which
            // lines it up with SimHub's section headings.
            _text = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12 };
            Content = new Border { Margin = new Thickness(20, 4, 20, 8), Child = _text };

            // Both halves change from elsewhere (SimHub's checkbox, the save on
            // the frame thread), so the line refreshes while it's on screen.
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (s, e) => Refresh();
            Loaded += (s, e) => { Refresh(); _timer.Start(); };
            Unloaded += (s, e) => _timer.Stop();
        }

        private void Refresh()
        {
            string text;
            try
            {
                text = Describe(_defaultLightingOn(), _hasEncoderRings, _status());
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("ButtonLightingNote: refresh failed: " + ex.Message);
                return;
            }

            if (_text.Text != text)
                _text.Text = text;
        }

        internal static string Describe(bool defaultLightingOn, bool hasEncoderRings, PowerOnLightingStatus status)
        {
            string text = defaultLightingOn
                ? "When SimHub closes, the buttons keep the active preset's colors, and the wheel powers on with them."
                : "With default lighting off, the buttons go dark when SimHub closes, and the wheel powers on dark.";
            if (hasEncoderRings)
                text += " The encoder rings always power on bright.";

            switch (status)
            {
                case PowerOnLightingStatus.Saved:
                    return text + " ✓ Saved to the wheel.";
                case PowerOnLightingStatus.Saving:
                    return text + " Saving to the wheel…";
                default:
                    return text + " Saved to the wheel the next time it's connected.";
            }
        }
    }
}
