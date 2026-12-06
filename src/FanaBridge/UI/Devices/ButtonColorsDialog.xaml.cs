using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using DColor = System.Drawing.Color;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// Edits a device's base colors on its photo. Works on a copy: OK hands
    /// the colors back, Cancel drops them, Reset puts back the factory colors.
    /// </summary>
    public partial class ButtonColorsDialog
    {
        private static readonly string[] Palette =
        {
            "#FFFFFF", "#FF0000", "#FF6600", "#FFBB00", "#FFFF00", "#BBFF00", "#00FF00",
            "#00FFFF", "#0088FF", "#0000FF", "#8800FF", "#FF00FF", "#FF0088", "#000000",
        };

        private readonly IReadOnlyList<LedDefinition> _leds;
        private readonly DColor[] _factory;
        private readonly ButtonLightingPhoto _photo;
        private int _selected;
        private bool _suppress;

        internal ButtonColorsDialog(
            System.Windows.Media.Imaging.BitmapSource photo, WheelProfile profile, IReadOnlyList<DColor> colors)
        {
            InitializeComponent();
            ShowOk = true;
            ShowCancel = true;
            ShowReset = true;

            _leds = ButtonLighting.ButtonLeds(profile);
            _factory = ButtonLighting.DefaultColors(profile);
            EditedColors = _factory.Select((c, i) => colors != null && i < colors.Count ? colors[i] : c).ToArray();

            _photo = new ButtonLightingPhoto(photo, _leds, 520, Select);
            photoHost.Content = _photo;
            BuildPalette();
            Refresh();
        }

        public override string Title => "Base colors";

        /// <summary>The colors as edited, one per button LED in profile order.</summary>
        internal DColor[] EditedColors { get; }

        public override void Reset()
        {
            Array.Copy(_factory, EditedColors, Math.Min(_factory.Length, EditedColors.Length));
            Refresh();
        }

        private void BuildPalette()
        {
            foreach (string hex in Palette)
            {
                var color = ButtonLighting.ParseColor(hex).Value;
                var swatch = new Border
                {
                    Width = 22,
                    Height = 22,
                    CornerRadius = new CornerRadius(11),
                    Margin = new Thickness(0, 0, 6, 6),
                    Background = new SolidColorBrush(ButtonLightingPhoto.ToMedia(color)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand,
                    ToolTip = color.ToArgb() == DColor.Black.ToArgb() ? "Off" : hex,
                };
                swatch.MouseLeftButtonUp += (s, e) => SetSelected(color);
                palette.Children.Add(swatch);
            }
        }

        private void Refresh()
        {
            _suppress = true;
            try
            {
                _photo.Show(EditedColors, _selected);
                if (_selected >= _leds.Count)
                    return;

                var led = _leds[_selected];
                var color = EditedColors[_selected];
                txtSelected.Text = (_selected + 1) + ". " + (led.Label ?? "LED");
                selectedChip.Fill = new SolidColorBrush(ButtonLightingPhoto.ToMedia(color));

                bool brightnessOnly = led.Channel == LedChannel.ButtonAuxIntensity;
                colorEditor.Visibility = brightnessOnly ? Visibility.Collapsed : Visibility.Visible;
                brightnessEditor.Visibility = brightnessOnly ? Visibility.Visible : Visibility.Collapsed;
                if (!txtHex.IsKeyboardFocused)
                    txtHex.Text = ButtonLightingSettings.ToHex(color);
                sldBrightness.Value = ColorHelper.ColorToIntensity(color);
            }
            finally
            {
                _suppress = false;
            }
        }

        private void Select(int index)
        {
            _selected = index;
            Keyboard.ClearFocus();
            Refresh();
        }

        private void SetSelected(DColor color)
        {
            if (_selected >= EditedColors.Length)
                return;
            EditedColors[_selected] = color;
            Refresh();
        }

        private void TxtHex_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
                ApplyHex();
        }

        private void TxtHex_LostFocus(object sender, RoutedEventArgs e) => ApplyHex();

        private void ApplyHex()
        {
            string text = (txtHex.Text ?? "").Trim();
            if (!text.StartsWith("#"))
                text = "#" + text;
            var color = ButtonLighting.ParseColor(text);
            if (color.HasValue)
                SetSelected(color.Value);
            else
                Refresh();
        }

        private void SldBrightness_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppress)
                return;
            int level = (int)Math.Round(sldBrightness.Value);
            int value = (int)Math.Round(level * 255.0 / 7.0);
            SetSelected(DColor.FromArgb(value, value, value));
        }
    }
}
