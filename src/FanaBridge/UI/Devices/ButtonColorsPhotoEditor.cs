using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using FanaBridge.Core.Devices.Profiles;
using SimHub.Plugins.OutputPlugins.GraphicalDash.UI;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// SimHub's button lighting preset editor laid out on the device photo:
    /// SimHub's own color swatch control, one per button LED, placed where
    /// the profile's <c>editorPosition</c> puts it. The same shape as SimHub's
    /// own wheel editors, with the layout read from the profile instead of
    /// being built per device.
    /// </summary>
    internal sealed class ButtonColorsPhotoEditor : UserControl, IDefaultColorsEditor
    {
        private const double PhotoWidth = 520;
        private const double SwatchSize = 26;

        // Below this a swatch can't fit its number, so the tooltip carries it.
        private const double NumberedSize = 20;

        private readonly List<DefaultButtonColor> _swatches = new List<DefaultButtonColor>();

        public ButtonColorsPhotoEditor(BitmapSource photo, IReadOnlyList<LedDefinition> buttonLeds)
        {
            if (photo == null) throw new ArgumentNullException(nameof(photo));
            if (buttonLeds == null) throw new ArgumentNullException(nameof(buttonLeds));

            double height = PhotoWidth * photo.PixelHeight / Math.Max(1, photo.PixelWidth);
            var canvas = new Canvas { Width = PhotoWidth, Height = height };
            canvas.Children.Add(new Image { Source = photo, Width = PhotoWidth, Height = height });

            for (int i = 0; i < buttonLeds.Count; i++)
            {
                var led = buttonLeds[i];
                var position = led.EditorPosition ?? new EditorPosition();

                // Sized to cover the LED on the photo: size and height are
                // fractions of the photo's width, height only for LEDs that
                // aren't round.
                double width = position.Size.HasValue ? position.Size.Value * PhotoWidth : SwatchSize;
                double tall = position.Height.HasValue ? position.Height.Value * PhotoWidth : width;
                var swatch = new DefaultButtonColor
                {
                    Width = width,
                    Height = tall,
                    Text = Math.Min(width, tall) >= NumberedSize ? (i + 1).ToString() : null,
                    ToolTip = (i + 1) + ". " + led.Label,
                };
                Canvas.SetLeft(swatch, position.X * PhotoWidth - width / 2);
                Canvas.SetTop(swatch, position.Y * height - tall / 2);
                canvas.Children.Add(swatch);
                _swatches.Add(swatch);
            }

            // Shrinks with a narrow window, never grows past the photo's own layout.
            Content = new Viewbox
            {
                Child = canvas,
                StretchDirection = StretchDirection.DownOnly,
                MaxWidth = PhotoWidth,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            };
        }

        public void SetContext(List<DefaultLedModel> model, System.Drawing.Color[] defaultcolors)
        {
            int count = new[] { _swatches.Count, model?.Count ?? 0, defaultcolors?.Length ?? 0 }.Min();
            for (int i = 0; i < count; i++)
            {
                var swatch = _swatches[i];
                swatch.DefaultLedModel = model[i];
                swatch.LedModels = model;
                swatch.DefaultColors = defaultcolors;
                swatch.DefaultColor = defaultcolors[i];
            }
        }
    }
}
