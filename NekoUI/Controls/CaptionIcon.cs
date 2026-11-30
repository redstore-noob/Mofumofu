using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace NekoUI.Controls;

public enum CaptionIconKind
{
    Minimize,
    Maximize,
    Restore,
    Close,
}

/// <summary>
/// 标题栏按钮用的自绘 SVG 图标（最小化 / 最大化 / 还原 / 关闭）。
/// 图形按 10×10 的 viewBox 用 SVG path 描述，笔画 1 单位，等比缩放到控件尺寸；
/// 颜色跟随继承下来的 <see cref="TextElement.Foreground"/>，所以按钮悬停换色时图标自动跟着变。
/// </summary>
public sealed class CaptionIcon : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<CaptionIcon>();

    public static readonly StyledProperty<CaptionIconKind> KindProperty =
        AvaloniaProperty.Register<CaptionIcon, CaptionIconKind>(nameof(Kind));

    private const double ViewBox = 10;

    // 都是 SVG path data：笔画 1，外沿贴着 0.5 ~ 9.5，缩放后正好填满控件
    private static readonly Geometry MinimizeGeometry = Geometry.Parse("M0.5,5.5 L9.5,5.5");
    private static readonly Geometry MaximizeGeometry = Geometry.Parse("M0.5,0.5 L9.5,0.5 L9.5,9.5 L0.5,9.5 Z");
    private static readonly Geometry RestoreGeometry = Geometry.Parse(
        "M2.5,2.5 L2.5,0.8 L9.2,0.8 L9.2,7.5 L7.5,7.5 M0.8,2.5 L7.5,2.5 L7.5,9.2 L0.8,9.2 Z");
    private static readonly Geometry CloseGeometry = Geometry.Parse("M0.8,0.8 L9.2,9.2 M9.2,0.8 L0.8,9.2");

    static CaptionIcon()
    {
        AffectsRender<CaptionIcon>(KindProperty, ForegroundProperty);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public CaptionIconKind Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Foreground is not { } brush) return;
        var geometry = Kind switch
        {
            CaptionIconKind.Minimize => MinimizeGeometry,
            CaptionIconKind.Maximize => MaximizeGeometry,
            CaptionIconKind.Restore => RestoreGeometry,
            _ => CloseGeometry,
        };

        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) return;
        var scale = size / ViewBox;
        var offset = new Vector((Bounds.Width - size) / 2, (Bounds.Height - size) / 2);

        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offset)))
        {
            // 圆头圆角：和 NekoUI 其余控件的圆润感一致；外沿留 0.5 正好被圆头补满
            context.DrawGeometry(null, new Pen(brush, 1, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
        }
    }
}
