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
        return new Border
        {
            // 对话框卡片也走 NekoUI 毛玻璃：NekoDialogBrush 只是半透明底，
            // 真正的模糊由 GlassEffects 在弹层挂进可视树后补上。
            Background = MofuDialogHost.Res("NekoDialogBrush", Color.FromArgb(0xFF, 0x12, 0x1A, 0x24)),
            BorderBrush = MofuDialogHost.Res("NekoBorderBrush", Color.FromArgb(0xFF, 0x26, 0x30, 0x3D)),
            BorderThickness = new Thickness(1),
            CornerRadius = NekoShape.Dialog,
            MaxWidth = 880,
            MaxHeight = 760,
            BoxShadow = new BoxShadows(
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
                }),
            Child = body,
        };
    }

    public static Border Popover(Control body, Thickness padding)
    {
        return new Border
        {
            Background = MofuDialogHost.Res("NekoDialogBrush", Color.FromArgb(0xFF, 0x12, 0x1A, 0x24)),
            BorderBrush = MofuDialogHost.Res("NekoBorderBrush", Color.FromArgb(0xFF, 0x26, 0x30, 0x3D)),
            BorderThickness = new Thickness(1),
            CornerRadius = NekoShape.Card,
            Padding = padding,
            BoxShadow = new BoxShadows(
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
                }),
            Child = body,
        };
    }
}
