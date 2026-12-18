using Avalonia;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;
using NekoUI.Services;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 形状令牌的运行时入口：小组件、时间轴这类用代码搭出来的控件没法走 XAML 的
/// {StaticResource Shape*}，只能在这里按当前界面风格取直角或 Neko 圆角。
/// 界面风格切换会触发 ThemeManager.ThemeChanged，HomeView 会重建小组件卡片。
/// </summary>
public static class UiShapes
{
    private static bool Ore => ThemeManager.IsOreUI;

    public static CornerRadius None => Ore ? default : NekoShape.None;
    public static CornerRadius Small => Ore ? default : NekoShape.Small;
    public static CornerRadius Medium => Ore ? default : NekoShape.Medium;
    public static CornerRadius Card => Ore ? default : NekoShape.Card;
    public static CornerRadius Chip => Ore ? default : NekoShape.Chip;
    public static CornerRadius Button => Ore ? default : NekoShape.Button;
    public static CornerRadius IconButton => Ore ? default : NekoShape.IconButton;
    public static CornerRadius IconContainer => Ore ? default : NekoShape.IconContainer;
    public static CornerRadius Thumbnail => Ore ? default : NekoShape.Thumbnail;
    public static CornerRadius Panel => Ore ? default : NekoShape.Panel;
    public static CornerRadius Dialog => Ore ? default : NekoShape.Dialog;
    public static CornerRadius Menu => Ore ? default : NekoShape.Menu;
    public static CornerRadius TextField => Ore ? default : NekoShape.TextField;
    public static CornerRadius ListItem => Ore ? default : NekoShape.ListItem;
    public static CornerRadius Indicator => Ore ? default : NekoShape.Indicator;
    public static CornerRadius Snackbar => Ore ? default : NekoShape.Snackbar;
    public static CornerRadius Progress => Ore ? default : NekoShape.Progress;
    public static CornerRadius Full => Ore ? default : NekoShape.Full;
    public static CornerRadius BottomRightSmall => Ore ? default : NekoShape.BottomRightSmall;

    public static double Scale(double value) => Ore ? 0 : NekoShape.Scale(value);

    /// <summary>把代码搭出来的控件属性绑定到资源键：界面风格切换时自动更新圆角，不留下固化值。</summary>
    public static void BindResource<T>(AvaloniaObject target, StyledProperty<T> property, string key)
    {
        target.Bind(property, new DynamicResourceExtension(key));
    }

    /// <summary>把代码搭出来的控件属性绑定到形状令牌（Shape*），与 XAML 里的 DynamicResource 一致。</summary>
    public static void BindCorner(AvaloniaObject target, StyledProperty<CornerRadius> property, string shapeKey)
    {
        target.Bind(property, new DynamicResourceExtension(shapeKey));
    }

    public static Thickness CardBorder => Ore ? new Thickness(2) : new Thickness(1);
    public static IBrush? CardBackground => ThemeTokens.Brush(Ore ? "OrePanelBrush" : "NekoCardBrush");
    public static IBrush? CardBorderBrush => ThemeTokens.Brush(Ore ? "OreButtonBorderBrush" : "NekoBorderBrush");
    public static IBrush? CardLiveBorderBrush => ThemeTokens.Brush(Ore ? "OreAccentBrush" : "NekoAccentLineBrush");
}
