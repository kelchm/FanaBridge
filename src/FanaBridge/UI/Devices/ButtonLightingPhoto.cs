using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using FanaBridge.Devices;
using DColor = System.Drawing.Color;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// A device's button LEDs drawn in their colors: over the device photo,
    /// where the profile places them, or in a labelled row when it doesn't.
    /// Read-only unless given a click handler, which makes each LED selectable.
    /// </summary>
    internal sealed class ButtonLightingPhoto : ContentControl
    {
        // The layout is built at this width and scaled to fit.
        private const double LayoutWidth = 520;
        private const double DefaultMarkerSize = 0.045;

        private static readonly Brush SelectionBrush = new SolidColorBrush(Color.FromRgb(0x4D, 0xA3, 0xFF));

        private readonly List<Marker> _markers = new List<Marker>();

        public ButtonLightingPhoto(
            BitmapSource photo, IReadOnlyList<LedDefinition> leds, double maxWidth, Action<int> clicked = null)
        {
            if (leds == null) throw new ArgumentNullException(nameof(leds));

            Focusable = false;
            Content = photo != null
                ? BuildPhotoLayout(photo, leds, maxWidth, clicked)
                : BuildRowLayout(leds, clicked);
        }

        /// <summary>The device photo for <paramref name="config"/>, when its profile places every button LED on it.</summary>
        public static BitmapSource LoadPhoto(DeviceConfig config)
        {
            var profile = config.Capabilities.Profile;
            return ButtonLighting.HasPhotoLayout(profile)
                ? config.LogoFileNames
                    .Select(name => FanatecDeviceDescriptor.LoadLogo(FanatecDevicesRegistry.LogosDirectory, name))
                    .FirstOrDefault(image => image != null)
                : null;
        }

        /// <summary>Draws each LED in its color, and outlines <paramref name="selected"/> (-1 for none).</summary>
        public void Show(IReadOnlyList<DColor> colors, int selected = -1)
        {
            for (int i = 0; i < _markers.Count; i++)
                _markers[i].Show(colors != null && i < colors.Count ? colors[i] : DColor.Black, i == selected);
        }

        private UIElement BuildPhotoLayout(
            BitmapSource photo, IReadOnlyList<LedDefinition> leds, double maxWidth, Action<int> clicked)
        {
            double height = LayoutWidth * photo.PixelHeight / Math.Max(1, photo.PixelWidth);
            var canvas = new Canvas { Width = LayoutWidth, Height = height };
            canvas.Children.Add(new Image { Source = photo, Width = LayoutWidth, Height = height });

            // Under each LED the photo is shown in gray, so a button's printed
            // color doesn't tint the color drawn over it.
            var ledAreas = new GeometryGroup();
            var grayUnderLeds = new Image
            {
                Source = new FormatConvertedBitmap(photo, PixelFormats.Gray8, null, 0),
                Width = LayoutWidth,
                Height = height,
                Clip = ledAreas,
            };
            canvas.Children.Add(grayUnderLeds);

            for (int i = 0; i < leds.Count; i++)
            {
                var position = leds[i].EditorPosition ?? new EditorPosition();
                double width = (position.Size ?? DefaultMarkerSize) * LayoutWidth;
                double? rectHeight = position.Height * LayoutWidth;
                var marker = new Marker(i, leds[i], width, rectHeight, clicked);
                Canvas.SetLeft(marker.Root, position.X * LayoutWidth - marker.Root.Width / 2);
                Canvas.SetTop(marker.Root, position.Y * height - marker.Root.Height / 2);
                canvas.Children.Add(marker.Root);
                _markers.Add(marker);

                var area = new Rect(
                    position.X * LayoutWidth - width / 2, position.Y * height - (rectHeight ?? width) / 2,
                    width, rectHeight ?? width);
                ledAreas.Children.Add(rectHeight.HasValue
                    ? (Geometry)new RectangleGeometry(area, 3, 3)
                    : new EllipseGeometry(area));
            }

            // Shrinks with a narrow window, never grows past maxWidth.
            return new Viewbox
            {
                Child = canvas,
                MaxWidth = maxWidth,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
        }

        private UIElement BuildRowLayout(IReadOnlyList<LedDefinition> leds, Action<int> clicked)
        {
            var row = new WrapPanel();
            for (int i = 0; i < leds.Count; i++)
            {
                var marker = new Marker(i, leds[i], 30, null, clicked);
                var cell = new StackPanel { Margin = new Thickness(0, 0, 12, 12), Width = 56 };
                marker.Root.HorizontalAlignment = HorizontalAlignment.Center;
                cell.Children.Add(marker.Root);
                cell.Children.Add(new TextBlock
                {
                    Text = leds[i].Label ?? ("LED " + (i + 1)),
                    FontSize = 10,
                    Opacity = 0.7,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0),
                });
                row.Children.Add(cell);
                _markers.Add(marker);
            }
            return row;
        }

        internal static Color ToMedia(DColor color) => Color.FromRgb(color.R, color.G, color.B);

        /// <summary>
        /// One LED: a tinted disc ringed in its color (a solid rounded rectangle for a window-shaped
        /// light), dashed when off, white when brightness-only.
        /// </summary>
        private sealed class Marker
        {
            private const double Pad = 5;

            private readonly LedDefinition _led;
            private readonly Shape _shape;
            private readonly Shape _selection;

            public Marker(int index, LedDefinition led, double width, double? height, Action<int> clicked)
            {
                _led = led;
                bool rect = height.HasValue;
                double h = height ?? width;

                _shape = rect ? (Shape)new Rectangle { RadiusX = 3, RadiusY = 3 } : new Ellipse();
                _shape.Width = width;
                _shape.Height = h;
                _shape.StrokeThickness = rect ? 2 : Math.Max(2, Math.Min(4, width / 9));

                _selection = rect ? (Shape)new Rectangle { RadiusX = 5, RadiusY = 5 } : new Ellipse();
                _selection.Width = width + Pad * 2;
                _selection.Height = h + Pad * 2;
                _selection.Stroke = SelectionBrush;
                _selection.StrokeThickness = 2;
                _selection.StrokeDashArray = new DoubleCollection { 3, 2 };
                _selection.Visibility = Visibility.Hidden;

                Root = new Grid
                {
                    Width = width + Pad * 2,
                    Height = h + Pad * 2,
                    Background = Brushes.Transparent,
                    ToolTip = (index + 1) + ". " + (led.Label ?? "LED"),
                };
                Root.Children.Add(_selection);
                Root.Children.Add(_shape);
                if (clicked != null)
                {
                    Root.Cursor = Cursors.Hand;
                    Root.MouseLeftButtonUp += (s, e) => clicked(index);
                }
            }

            public Grid Root { get; }

            public void Show(DColor color, bool selected)
            {
                _selection.Visibility = selected ? Visibility.Visible : Visibility.Hidden;

                Color media;
                double strength;
                if (_led.Channel == LedChannel.ButtonAuxIntensity)
                {
                    // No color: white, as bright as its level.
                    strength = ColorHelper.ColorToIntensity(color) / 7.0;
                    media = Colors.White;
                }
                else
                {
                    media = ToMedia(color);
                    strength = Math.Max(color.R, Math.Max(color.G, color.B)) / 255.0;
                }

                if (strength <= 0)
                {
                    _shape.Stroke = new SolidColorBrush(Color.FromArgb(0xAA, 0x99, 0x99, 0x99));
                    _shape.StrokeDashArray = new DoubleCollection { 2, 2 };
                    _shape.Fill = new SolidColorBrush(Color.FromArgb(0x55, 0, 0, 0));
                    _shape.Effect = null;
                    return;
                }

                byte alpha = (byte)(80 + 175 * strength);
                _shape.StrokeDashArray = null;
                if (_shape is Rectangle)
                {
                    // A window-shaped light is too small for a ring to read,
                    // so it is filled solid, with a light edge for dark colors.
                    _shape.Fill = new SolidColorBrush(Color.FromArgb(alpha, media.R, media.G, media.B));
                    _shape.Stroke = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
                    _shape.StrokeThickness = 1;
                }
                else
                {
                    _shape.Stroke = new SolidColorBrush(Color.FromArgb(alpha, media.R, media.G, media.B));
                    // Strong enough to read as the color, light enough to
                    // leave the button's printed label visible.
                    _shape.Fill = new SolidColorBrush(Color.FromArgb((byte)(150 * strength), media.R, media.G, media.B));
                }
                _shape.Effect = new DropShadowEffect
                {
                    Color = media,
                    ShadowDepth = 0,
                    BlurRadius = 10,
                    Opacity = 0.9 * strength,
                };
            }
        }
    }
}
