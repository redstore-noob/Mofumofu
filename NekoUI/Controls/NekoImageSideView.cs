using Avalonia;
using Avalonia.Media;

namespace NekoUI.Controls;

/// <summary>
/// 图标换成图片的 NekoSideView：选中圈 / 指示条 / 按压回弹全部沿用基类，只有导航项的图标从 IconPark 字形换成位图。
/// </summary>
public class NekoImageSideView : NekoSideView;

public class NekoImageSideViewItem : NekoSideViewItem
{
    public static readonly StyledProperty<IImage?> IconSourceProperty =
        AvaloniaProperty.Register<NekoImageSideViewItem, IImage?>(nameof(IconSource));

    public IImage? IconSource
    {
        get => GetValue(IconSourceProperty);
        set => SetValue(IconSourceProperty, value);
    }

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<NekoImageSideViewItem, double>(nameof(IconSize), 16);

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }
}
