using Avalonia.Controls;

namespace Mofumofu.Launcher.Views.ControlGallery;

/// <summary>OreUI 控件展示窗口的内容。</summary>
public partial class OreGalleryView : UserControl
{
    public OreGalleryView()
    {
        InitializeComponent();
    }

    public void ApplyThemeLabel(bool light)
    {
        ThemeChipText.Text = light ? "THEME light" : "THEME dark";
    }
}
