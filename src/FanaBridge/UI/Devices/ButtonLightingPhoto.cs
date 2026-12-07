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

        private static readonly Brush SelectionBrush = Frozen(Color.FromRgb(0x4D, 0xA3, 0xFF));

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

        // Shared brushes are frozen, so any thread can use them and WPF doesn't watch them for changes.
        internal static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        /// <summary>
        /// One LED, covering the button in its color: a disc, or a rounded
        /// rectangle for a window-shaped light. Solid, since a button's cap can
        /// be swapped and the photo's may not be the one fitted. A brightness-only
        /// encoder ring is drawn as a ring around its knob, in its fixed color. Dashed when off.
        /// </summary>
        private sealed class Marker
        {
            private const double Pad = 6;

            // Below this a marker can't fit its number, so the tooltip carries it.
            private const double NumberedSize = 20;

            private static readonly Brush OffFill = Frozen(Color.FromRgb(0x1A, 0x1A, 0x1A));
            private static readonly Brush EdgeBrush = Frozen(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));

            private readonly LedDefinition _led;
            private readonly Shape _shape;
            private readonly Shape _selection;
            private readonly TextBlock _number;
            private readonly Effect _numberShadow =
                new DropShadowEffect { Color = Colors.Black, ShadowDepth = 0, BlurRadius = 4, Opacity = 0.9 };

            public Marker(int index, LedDefinition led, double width, double? height, Action<int> clicked)
            {
                _led = led;
                bool rect = height.HasValue;
                double h = height ?? width;

                _shape = rect ? (Shape)new Rectangle { RadiusX = 3, RadiusY = 3 } : new Ellipse();
                _shape.Width = width;
                _shape.Height = h;
                _shape.StrokeThickness = led.Channel == LedChannel.ButtonAuxIntensity
                    ? Math.Max(2, Math.Min(4, width / 9))
                    : 1.5;

                _selection = rect ? (Shape)new Rectangle { RadiusX = 5, RadiusY = 5 } : new Ellipse();
                _selection.Width = width + Pad * 2;
                _selection.Height = h + Pad * 2;
                _selection.Stroke = SelectionBrush;
                _selection.StrokeThickness = 3;
                _selection.Effect = new DropShadowEffect
                {
                    Color = ((SolidColorBrush)SelectionBrush).Color,
                    ShadowDepth = 0,
                    BlurRadius = 12,
                    Opacity = 1,
                };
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

                // Numbered like SimHub's effects, whose start positions count
                // the button LEDs in this order.
                double smaller = Math.Min(width, h);
                if (smaller >= NumberedSize)
                {
                    _number = new TextBlock
                    {
                        Text = (index + 1).ToString(),
                        FontSize = Math.Min(16, Math.Max(9, smaller * 0.45)),
                        FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        IsHitTestVisible = false,
                    };
                    Root.Children.Add(_number);
                }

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
                    // Its color is fixed; only how bright it is changes.
                    strength = ColorHelper.ColorToIntensity(color) / (double)ButtonLighting.FullBrightness;
                    media = ToMedia(ButtonLighting.FixedColor(_led));
                }
                else
                {
                    media = ToMedia(color);
                    strength = Math.Max(color.R, Math.Max(color.G, color.B)) / 255.0;
                }

                bool ring = _led.Channel == LedChannel.ButtonAuxIntensity;
                if (_number != null)
                {
                    // Over a solid color, dark on light colors and light on dark
                    // ones; over a ring, the knob shows through, so light.
                    bool light = !ring && strength > 0
                        && (0.299 * media.R + 0.587 * media.G + 0.114 * media.B) / 255 > 0.6;
                    _number.Foreground = light ? Brushes.Black : Brushes.White;
                    _number.Effect = light ? null : _numberShadow;
                }

                if (strength <= 0)
                {
                    _shape.Stroke = new SolidColorBrush(Color.FromArgb(0xAA, 0x99, 0x99, 0x99));
                    _shape.StrokeDashArray = new DoubleCollection { 2, 2 };
                    _shape.Fill = ring ? new SolidColorBrush(Color.FromArgb(0x55, 0, 0, 0)) : OffFill;
                    _shape.Effect = null;
                    return;
                }

                _shape.StrokeDashArray = null;
                if (ring)
                {
                    _shape.Stroke = new SolidColorBrush(Color.FromArgb((byte)(80 + 175 * strength), media.R, media.G, media.B));
                    _shape.Fill = new SolidColorBrush(Color.FromArgb((byte)(40 * strength), media.R, media.G, media.B));
                }
                else
                {
                    // The color as the LED shows it, so a dim color looks dim,
                    // with a light edge to set dark colors off the photo.
                    _shape.Fill = new SolidColorBrush(media);
                    _shape.Stroke = EdgeBrush;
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
