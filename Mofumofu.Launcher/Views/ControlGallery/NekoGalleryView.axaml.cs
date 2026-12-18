using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using NekoUI.Controls;
using NekoUI.Services;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Views.ControlGallery;

/// <summary>NekoUI 控件展示窗口的内容。</summary>
public partial class NekoGalleryView : UserControl
{
    public NekoGalleryView()
    {
        InitializeComponent();
        BuildIconGallery();

        SampleColorPicker.ColorChanged += color => SampleColorWheel.Color = color;
        SampleColorWheel.ColorChanged += color => SampleColorPicker.Color = color;
        if (SampleColorPicker.Color is { } pickerColor)
            SampleColorWheel.Color = pickerColor;

        AttachedToVisualTree += (_, _) =>
        {
            GlassEffects.ApplyToGlassSurface(GlassPreview);
            GlassEffects.Refresh();
        };
    }

    public void ApplyThemeLabel(bool light)
    {
        ThemeChipText.Text = light ? "THEME light" : "THEME dark";
    }

    private void BuildIconGallery()
    {
        IconGallery.Children.Clear();
        foreach (string key in IconParkGlyphs.ByKey.Keys.OrderBy(key => key, StringComparer.Ordinal))
        {
            var icon = new IconParkIcon
            {
                Kind = key,
                Width = 20,
                Height = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var tile = new Border
            {
                Child = icon,
                Classes = { "icon-park-tile" },
            };
            ToolTip.SetTip(tile, key);
            IconGallery.Children.Add(tile);
        }
    }
}
