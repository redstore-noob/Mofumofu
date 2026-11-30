using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 关于页顶部的装饰背景：不铺底色，只用当前强调色画几道低透明度光晕和斜向色带。
/// 放在半透明玻璃卡片里会随主题 / 强调色一起变化，不会像写死的 macOS 壁纸那样脱离整体风格。
/// </summary>
public sealed class AboutHeroArtwork : Control
{
    static AboutHeroArtwork()
    {
        AffectsRender<AboutHeroArtwork>(BoundsProperty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // 强调色 / 明暗主题切换后重画光带，否则关于页会一直停留在旧颜色。
        ThemeManager.ThemeChanged += OnThemeChanged;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged() => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        Color accent = ResolveColor("NekoAccentBrush", Color.Parse("#3B6EF6"));
        Color info = ResolveColor("NekoInfoBrush", Color.Parse("#5AA9E6"));

        // 左侧主光晕 + 右下副光晕，透明度压得很低，保证文字始终可读。
        DrawGlow(context, new Point(w * 0.16, h * 0.20), Math.Max(w, h) * 0.62, accent, 0.30);
        DrawGlow(context, new Point(w * 0.92, h * 1.02), Math.Max(w, h) * 0.55, info, 0.16);

        // 三道自左下到右上的流动色带。
        DrawWave(context, w, h, 0.58, 0.34, 0.10, accent, 0.16);
        DrawWave(context, w, h, 0.78, 0.56, 0.12, info, 0.10);
        DrawWave(context, w, h, 0.96, 0.82, 0.06, accent, 0.08);

        // 顶部一层极淡的玻璃高光。
        var sheen = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF), 0),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.5),
            },
        };
        context.DrawRectangle(sheen, null, new Rect(0, 0, w, h));
    }

    private static Color ResolveColor(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key, out var value) == true &&
            value is ISolidColorBrush brush)
        {
            return brush.Color;
        }

        return fallback;
    }

    private static void DrawGlow(DrawingContext dc, Point center, double radius, Color color, double alpha)
    {
        byte a = (byte)(0xFF * alpha);
        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(center, RelativeUnit.Absolute),
            GradientOrigin = new RelativePoint(center, RelativeUnit.Absolute),
            RadiusX = new RelativeScalar(radius, RelativeUnit.Absolute),
            RadiusY = new RelativeScalar(radius, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(a, color.R, color.G, color.B), 0),
                new GradientStop(Color.FromArgb((byte)(a * 0.5), color.R, color.G, color.B), 0.55),
                new GradientStop(Color.FromArgb(0x00, color.R, color.G, color.B), 1),
            },
        };
        dc.DrawEllipse(brush, null, center, radius, radius);
    }

    /// <summary>一条从左侧 y0 流向右侧 y1 的色带，向下填满到底边，边缘用横向渐变做柔和过渡。</summary>
    private static void DrawWave(DrawingContext dc, double w, double h,
        double y0, double y1, double bulge, Color color, double alpha)
    {
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(-2, h * y0), true);
            g.CubicBezierTo(
                new Point(w * 0.33, h * (y0 - bulge)),
                new Point(w * 0.66, h * (y1 + bulge)),
                new Point(w + 2, h * y1));
            g.LineTo(new Point(w + 2, h + 2));
            g.LineTo(new Point(-2, h + 2));
            g.EndFigure(true);
        }

        byte a = (byte)(0xFF * alpha);
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb((byte)(a * 0.5), color.R, color.G, color.B), 0),
                new GradientStop(Color.FromArgb(a, color.R, color.G, color.B), 0.45),
                new GradientStop(Color.FromArgb((byte)(a * 0.75), color.R, color.G, color.B), 1),
            },
        };
        dc.DrawGeometry(brush, null, geometry);
    }
}
