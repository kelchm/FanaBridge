using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using FanaBridge.Core.Devices.Profiles;
using SimHub.Plugins.OutputPlugins.GraphicalDash.UI;
using DColor = System.Drawing.Color;

namespace FanaBridge.UI.Devices
{
    /// <summary>
    /// The device photo SimHub's button effects editor previews its effects
    /// on. SimHub only takes this from a color manager with an editor, and
    /// hands it one model per button LED whose color it keeps up to date. It
    /// is drawn by <see cref="ButtonLightingPhoto"/>, so it looks the same as
    /// the Base lighting section. Display only: SimHub's preview ignores
    /// clicks, and the base colors are edited in that section.
    /// </summary>
    internal sealed class ButtonColorsPhotoEditor : UserControl, IDefaultColorsEditor
    {
        private const double PhotoWidth = 520;

        private readonly ButtonLightingPhoto _photo;
        private List<DefaultLedModel> _models = new List<DefaultLedModel>();
        private bool _attached;
        private bool _refreshQueued;

        public ButtonColorsPhotoEditor(BitmapSource photo, IReadOnlyList<LedDefinition> buttonLeds)
        {
            if (photo == null) throw new ArgumentNullException(nameof(photo));
            if (buttonLeds == null) throw new ArgumentNullException(nameof(buttonLeds));

            _photo = new ButtonLightingPhoto(photo, buttonLeds, PhotoWidth);
            Content = _photo;

            // SimHub's models outlive the editor, so follow them only while it's on screen.
            Loaded += (s, e) => { Attach(); Refresh(); };
            Unloaded += (s, e) => Detach();
        }

        public void SetContext(List<DefaultLedModel> model, DColor[] defaultcolors)
        {
            Detach();
            _models = model?.ToList() ?? new List<DefaultLedModel>();
            if (IsLoaded)
                Attach();
            Refresh();
        }

        private void Attach()
        {
            if (_attached) return;
            foreach (var led in _models)
                led.PropertyChanged += OnModelChanged;
            _attached = true;
        }

        private void Detach()
        {
            if (!_attached) return;
            foreach (var led in _models)
                led.PropertyChanged -= OnModelChanged;
            _attached = false;
        }

        // An effect changes every LED each frame, so the changes are drawn
        // together once the dispatcher gets to them.
        private void OnModelChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(DefaultLedModel.Color) || _refreshQueued)
                return;
            _refreshQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(Refresh));
        }

        private void Refresh()
        {
            _refreshQueued = false;
            _photo.Show(_models.Select(m => Opaque(m.Color.A, m.Color.R, m.Color.G, m.Color.B)).ToList());
        }

        // The wheel dims a color by its alpha (see ColorHelper), so the preview does too.
        private static DColor Opaque(byte a, byte r, byte g, byte b) =>
            DColor.FromArgb(r * a / 255, g * a / 255, b * a / 255);
    }
}
