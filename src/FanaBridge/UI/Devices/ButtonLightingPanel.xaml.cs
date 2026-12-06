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
using System.Windows.Threading;
using FanaBridge.Core.Devices.Profiles;
using FanaBridge.Core.Leds;
using FanaBridge.Devices;
using FanaBridge.Settings;
using DColor = System.Drawing.Color;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// The Button Lighting tab: each button LED's color, picked on the device
    /// photo, when SimHub shows them, and what the wheel shows once SimHub
    /// closes. Edits go straight to the device's settings; the device saves
    /// them to the wheel.
    /// </summary>
    public partial class ButtonLightingPanel : UserControl
    {
        private const double PhotoWidth = 520;
        private const double DefaultMarkerSize = 0.045;

        private static readonly string[] Palette =
        {
            "#FFFFFF", "#FF0000", "#FF6600", "#FFBB00", "#FFFF00", "#BBFF00", "#00FF00",
            "#00FFFF", "#0088FF", "#0000FF", "#8800FF", "#FF00FF", "#FF0088", "#000000",
        };

        private static readonly Brush SelectionBrush = new SolidColorBrush(Color.FromRgb(0x4D, 0xA3, 0xFF));
        private static readonly Brush SavedBrush = new SolidColorBrush(Color.FromRgb(0x7C, 0xC4, 0x7C));

        private readonly List<Marker> _markers = new List<Marker>();
        private readonly DispatcherTimer _statusTimer;

        private FanatecDeviceSettings _settings;
        private IReadOnlyList<LedDefinition> _leds = new List<LedDefinition>();
        private WheelProfile _profile;
        private bool _hasBrightnessOnly;
        private Func<bool> _isAttached;
        private Func<bool> _isSaved;
        private int _selected;
        private bool _suppress;

        public ButtonLightingPanel()
        {
            InitializeComponent();
            BuildPalette();

            // Saving happens on the frame thread and a wheel can come and go, so
            // the status line is re-read while the tab is on screen.
            _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _statusTimer.Tick += (s, e) => RefreshStatus();
            IsVisibleChanged += (s, e) =>
            {
                if ((bool)e.NewValue)
                {
                    Refresh();
                    _statusTimer.Start();
                }
                else
                {
                    _statusTimer.Stop();
                }
            };
        }

        /// <summary>Binds the tab to a device. Call once, before it is shown.</summary>
        internal void Bind(
            FanatecDeviceSettings settings, DeviceConfig config, Func<bool> isAttached, Func<bool> isSaved)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _isAttached = isAttached ?? (() => false);
            _isSaved = isSaved ?? (() => false);
            _profile = config.Capabilities.Profile;
            _leds = ButtonLighting.ButtonLeds(_profile);
            _hasBrightnessOnly = _leds.Any(IsBrightnessOnly);

            var photo = ButtonLighting.HasPhotoLayout(_profile)
                ? config.LogoFileNames
                    .Select(name => FanatecDeviceDescriptor.LoadLogo(FanatecDevicesRegistry.LogosDirectory, name))
                    .FirstOrDefault(image => image != null)
                : null;
            layoutHost.Content = photo != null ? BuildPhotoLayout(photo) : BuildRowLayout();

            _settings.Changed += (s, e) => Dispatcher.BeginInvoke(new Action(Refresh));
            Refresh();
        }

        // ── Layout ───────────────────────────────────────────────────────

        private UIElement BuildPhotoLayout(BitmapSource photo)
        {
            double height = PhotoWidth * photo.PixelHeight / Math.Max(1, photo.PixelWidth);
            var canvas = new Canvas { Width = PhotoWidth, Height = height };
            canvas.Children.Add(new Image { Source = photo, Width = PhotoWidth, Height = height });

            for (int i = 0; i < _leds.Count; i++)
            {
                var position = _leds[i].EditorPosition;
                double width = (position.Size ?? DefaultMarkerSize) * PhotoWidth;
                double? rectHeight = position.Height * PhotoWidth;
                var marker = new Marker(i, _leds[i], width, rectHeight, OnMarkerClicked);
                Canvas.SetLeft(marker.Root, position.X * PhotoWidth - marker.Root.Width / 2);
                Canvas.SetTop(marker.Root, position.Y * height - marker.Root.Height / 2);
                canvas.Children.Add(marker.Root);
                _markers.Add(marker);
            }

            // Shrinks with a narrow window, never grows past the photo's own layout.
            return new Viewbox
            {
                Child = canvas,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
        }

        private UIElement BuildRowLayout()
        {
            var row = new WrapPanel();
            for (int i = 0; i < _leds.Count; i++)
            {
                var marker = new Marker(i, _leds[i], 30, null, OnMarkerClicked);
                var cell = new StackPanel { Margin = new Thickness(0, 0, 12, 12), Width = 56 };
                marker.Root.HorizontalAlignment = HorizontalAlignment.Center;
                cell.Children.Add(marker.Root);
                cell.Children.Add(new TextBlock
                {
                    Text = _leds[i].Label ?? ("LED " + (i + 1)),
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
                    Background = new SolidColorBrush(ToMedia(color)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand,
                    ToolTip = color.ToArgb() == DColor.Black.ToArgb() ? "Off" : hex,
                };
                swatch.MouseLeftButtonUp += (s, e) => SetSelectedColor(color);
                palette.Children.Add(swatch);
            }
        }

        // ── Refresh ──────────────────────────────────────────────────────

        private void Refresh()
        {
            if (_settings == null)
                return;

            var lighting = _settings.Current.ButtonLighting;
            var colors = lighting.ResolveColors(_profile);

            _suppress = true;
            try
            {
                for (int i = 0; i < _markers.Count && i < colors.Length; i++)
                    _markers[i].Show(colors[i], i == _selected);

                if (_selected < _leds.Count && _selected < colors.Length)
                {
                    var led = _leds[_selected];
                    var color = colors[_selected];
                    txtSelected.Text = led.Label ?? ("LED " + (_selected + 1));
                    selectedChip.Fill = new SolidColorBrush(ToMedia(color));

                    bool brightnessOnly = IsBrightnessOnly(led);
                    colorEditor.Visibility = brightnessOnly ? Visibility.Collapsed : Visibility.Visible;
                    brightnessEditor.Visibility = brightnessOnly ? Visibility.Visible : Visibility.Collapsed;
                    if (!txtHex.IsKeyboardFocused)
                        txtHex.Text = ButtonLightingSettings.ToHex(color);
                    sldBrightness.Value = ColorHelper.ColorToIntensity(color);
                }

                rbAlways.IsChecked = lighting.ShowWhileRunning && !lighting.OnlyInGame;
                rbInGame.IsChecked = lighting.OnlyInGame;
                rbRunningOff.IsChecked = !lighting.ShowWhileRunning;
                rbKeep.IsChecked = lighting.KeepOnExit;
                rbExitOff.IsChecked = !lighting.KeepOnExit;

                string encoders = _hasBrightnessOnly ? " The encoder rings always power on bright." : "";
                txtExitHelp.Text = (lighting.KeepOnExit
                    ? "Saved to the wheel, so it powers on with these colors too."
                    : "Saved to the wheel, so it powers on dark too.") + encoders;
            }
            finally
            {
                _suppress = false;
            }

            RefreshStatus();
        }

        private void RefreshStatus()
        {
            if (_settings == null)
                return;

            bool saved = SafeRead(_isSaved);
            if (saved)
            {
                txtStatus.Text = "✓ Saved to the wheel";
                txtStatus.Foreground = SavedBrush;
                txtStatus.Opacity = 1;
            }
            else
            {
                txtStatus.Text = SafeRead(_isAttached)
                    ? "Saving to the wheel…"
                    : "Saved to the wheel the next time it's connected.";
                txtStatus.ClearValue(TextBlock.ForegroundProperty);
                txtStatus.Opacity = 0.6;
            }
        }

        // ── Edits ────────────────────────────────────────────────────────

        private void OnMarkerClicked(int index)
        {
            _selected = index;
            Keyboard.ClearFocus();
            Refresh();
        }

        private void SetSelectedColor(DColor color)
        {
            if (_settings == null || _selected >= _leds.Count)
                return;

            var lighting = _settings.Current.ButtonLighting;
            var colors = lighting.ResolveColors(_profile);
            if (_selected >= colors.Length || colors[_selected].ToArgb() == color.ToArgb())
                return;

            colors[_selected] = color;
            _settings.UpdateButtonLighting(lighting.WithColors(colors));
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
                SetSelectedColor(color.Value);
            else
                Refresh();
        }

        private void SldBrightness_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppress)
                return;
            int level = (int)Math.Round(sldBrightness.Value);
            int value = (int)Math.Round(level * 255.0 / 7.0);
            SetSelectedColor(DColor.FromArgb(value, value, value));
        }

        private void Running_Checked(object sender, RoutedEventArgs e)
        {
            if (_suppress || _settings == null)
                return;
            string choice = sender == rbInGame ? ButtonLightingSettings.InGame
                : sender == rbRunningOff ? ButtonLightingSettings.Off
                : ButtonLightingSettings.Always;
            var lighting = _settings.Current.ButtonLighting;
            if (lighting.WhileRunning != choice)
                _settings.UpdateButtonLighting(lighting.WithWhileRunning(choice));
        }

        private void Exit_Checked(object sender, RoutedEventArgs e)
        {
            if (_suppress || _settings == null)
                return;
            string choice = sender == rbExitOff ? ButtonLightingSettings.Off : ButtonLightingSettings.Keep;
            var lighting = _settings.Current.ButtonLighting;
            if (lighting.OnExit != choice)
                _settings.UpdateButtonLighting(lighting.WithOnExit(choice));
        }

        private void Reset_Click(object sender, RoutedEventArgs e)
        {
            if (_settings == null)
                return;
            var lighting = _settings.Current.ButtonLighting;
            if (lighting.Colors != null)
                _settings.UpdateButtonLighting(lighting.WithColors(null));
        }

        // ── Helpers ──────────────────────────────────────────────────────

        private static bool IsBrightnessOnly(LedDefinition led) => led.Channel == LedChannel.ButtonAuxIntensity;

        private static Color ToMedia(DColor color) => Color.FromRgb(color.R, color.G, color.B);

        private static bool SafeRead(Func<bool> read)
        {
            try
            {
                return read();
            }
            catch (Exception ex)
            {
                SimHub.Logging.Current.Warn("ButtonLightingPanel: reading the wheel's state failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// One LED on the photo: a ring in its color (a rounded rectangle for a
        /// window-shaped light), dashed when off, white when brightness-only.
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

                _shape = rect
                    ? (Shape)new Rectangle { RadiusX = 3, RadiusY = 3 }
                    : new Ellipse();
                _shape.Width = width;
                _shape.Height = h;
                _shape.StrokeThickness = rect ? 2 : Math.Max(2, Math.Min(4, width / 9));

                _selection = rect
                    ? (Shape)new Rectangle { RadiusX = 5, RadiusY = 5 }
                    : new Ellipse();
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
                    Cursor = Cursors.Hand,
                    ToolTip = led.Label,
                };
                Root.Children.Add(_selection);
                Root.Children.Add(_shape);
                Root.MouseLeftButtonUp += (s, e) => clicked(index);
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
                _shape.Stroke = new SolidColorBrush(Color.FromArgb(alpha, media.R, media.G, media.B));
                _shape.StrokeDashArray = null;
                _shape.Fill = new SolidColorBrush(Color.FromArgb((byte)(40 * strength), media.R, media.G, media.B));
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
