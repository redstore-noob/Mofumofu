using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Mofumofu.Launcher.Services;
using NekoUI.Services;

namespace Mofumofu.Launcher.Controls;

public static class MofuCard
{
    /// <summary>
    /// 居中弹窗的卡片底板：大圆角 + 重投影（窗口级遮罩上唯一的主角）。
    /// 尺寸上限与弹窗宿主保持一致（880×760），超了会被宿主的布局压住。
    /// </summary>
    public static Border Dialog(Control body)
    {
        bool ore = ThemeManager.IsOreUI;
        var border = new Border
        {
            // 对话框卡片也走 NekoUI 毛玻璃：NekoDialogBrush 只是半透明底，
            // 真正的模糊由 GlassEffects 在弹层挂进可视树后补上。
            // OreUI 下同一个键桥接到官方实色底板，同时改成 2px 硬描边 + 无投影 + 直角。
            Background = MofuDialogHost.Res("NekoDialogBrush", Color.FromArgb(0xFF, 0x12, 0x1A, 0x24)),
            BorderThickness = new Thickness(ore ? 2 : 1),
            MaxWidth = 880,
            MaxHeight = 760,
            Child = body,
        };
        UiShapes.BindCorner(border, Border.CornerRadiusProperty, "ShapeDialog");
        if (ore)
        {
            UiShapes.BindResource(border, Border.BorderBrushProperty, "OreButtonBorderBrush");
        }
        else
        {
            UiShapes.BindResource(border, Border.BorderBrushProperty, "NekoBorderBrush");
            border.BoxShadow = new BoxShadows(
                new BoxShadow
                {
                    OffsetY = 18,
                    Blur = 36,
                    Color = Color.FromArgb(0x66, 0, 0, 0),
                },
                new BoxShadow[]
                {
                    new()
                    {
                        OffsetY = 2,
                        Blur = 8,
                        Color = Color.FromArgb(0x22, 0, 0, 0),
                    },
                });
        }

        return border;
    }

    public static Border Popover(Control body, Thickness padding)
    {
        bool ore = ThemeManager.IsOreUI;
        var border = new Border
        {
            Background = MofuDialogHost.Res("NekoDialogBrush", Color.FromArgb(0xFF, 0x12, 0x1A, 0x24)),
            BorderThickness = new Thickness(ore ? 2 : 1),
            Padding = padding,
            Child = body,
        };
        UiShapes.BindCorner(border, Border.CornerRadiusProperty, "ShapeCard");
        if (ore)
        {
            UiShapes.BindResource(border, Border.BorderBrushProperty, "OreButtonBorderBrush");
        }
        else
        {
            UiShapes.BindResource(border, Border.BorderBrushProperty, "NekoBorderBrush");
            border.BoxShadow = new BoxShadows(
                new BoxShadow
                {
                    OffsetY = 12,
                    Blur = 24,
                    Color = Color.FromArgb(0x44, 0, 0, 0),
                },
                new BoxShadow[]
                {
                    new()
                    {
                        OffsetY = 1,
                        Blur = 4,
                        Color = Color.FromArgb(0x1A, 0, 0, 0),
                    },
                });
        }

        return border;
    }
}
