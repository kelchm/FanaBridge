using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Controls;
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

        public ButtonColorsPhotoEditor(BitmapSource photo, IReadOnlyList<LedDefinition> buttonLeds)
        {
            if (photo == null) throw new ArgumentNullException(nameof(photo));
            if (buttonLeds == null) throw new ArgumentNullException(nameof(buttonLeds));

            _photo = new ButtonLightingPhoto(photo, buttonLeds, PhotoWidth);
            Content = _photo;
        }

        public void SetContext(List<DefaultLedModel> model, DColor[] defaultcolors)
        {
            foreach (var old in _models)
                old.PropertyChanged -= OnModelChanged;

            _models = model?.ToList() ?? new List<DefaultLedModel>();
            foreach (var led in _models)
                led.PropertyChanged += OnModelChanged;

            Refresh();
        }

        private void OnModelChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(DefaultLedModel.Color))
                return;

            if (Dispatcher.CheckAccess())
                Refresh();
            else
                Dispatcher.BeginInvoke(new Action(Refresh));
        }

        private void Refresh() =>
            _photo.Show(_models.Select(m => DColor.FromArgb(m.Color.R, m.Color.G, m.Color.B)).ToList());
    }
}
