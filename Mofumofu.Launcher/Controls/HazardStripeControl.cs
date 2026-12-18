using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using NekoUI.Services;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Controls;

public sealed class HazardStripeControl : Control
{
    public static readonly StyledProperty<IBrush?> BaseBrushProperty =
        AvaloniaProperty.Register<HazardStripeControl, IBrush?>(nameof(BaseBrush));

    public static readonly StyledProperty<IBrush?> StripeBrushProperty =
        AvaloniaProperty.Register<HazardStripeControl, IBrush?>(nameof(StripeBrush));

    public static readonly StyledProperty<double> StripeWidthProperty =
        AvaloniaProperty.Register<HazardStripeControl, double>(nameof(StripeWidth), 16);

    public static readonly StyledProperty<double> GapProperty =
        AvaloniaProperty.Register<HazardStripeControl, double>(nameof(Gap));

    /// <summary>条纹倾角（弧度）：0 是竖线，默认 45° 斜纹。</summary>
    public static readonly StyledProperty<double> AngleProperty =
        AvaloniaProperty.Register<HazardStripeControl, double>(nameof(Angle), Math.PI / 4);

    public static readonly StyledProperty<double> CornerRadiusProperty =
        AvaloniaProperty.Register<HazardStripeControl, double>(nameof(CornerRadius), NekoShape.Medium.TopLeft);

    /// <summary>条纹沿斜向的滚动量（像素），用于「解除保险」时的流动动画。</summary>
    public static readonly StyledProperty<double> OffsetProperty =
        AvaloniaProperty.Register<HazardStripeControl, double>(nameof(Offset));

    static HazardStripeControl()
    {
        AffectsRender<HazardStripeControl>(
            BaseBrushProperty, StripeBrushProperty, StripeWidthProperty, GapProperty, AngleProperty,
            CornerRadiusProperty, OffsetProperty);
    }

    public IBrush? BaseBrush
    {
        get => GetValue(BaseBrushProperty);
        set => SetValue(BaseBrushProperty, value);
    }

    public IBrush? StripeBrush
    {
        get => GetValue(StripeBrushProperty);
        set => SetValue(StripeBrushProperty, value);
    }

    public double StripeWidth
    {
        get => GetValue(StripeWidthProperty);
        set => SetValue(StripeWidthProperty, value);
    }

    /// <summary>相邻条纹的间隔；不大于 0 时与条纹等宽。</summary>
    public double Gap
    {
        get => GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    public double Angle
    {
        get => GetValue(AngleProperty);
        set => SetValue(AngleProperty, value);
    }

    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public double Offset
    {
        get => GetValue(OffsetProperty);
        set => SetValue(OffsetProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        var rect = new Rect(0, 0, width, height);
        using (context.PushGeometryClip(new RectangleGeometry(rect, CornerRadius, CornerRadius)))
        {
            if (BaseBrush is { } baseBrush) context.FillRectangle(baseBrush, rect);
            if (StripeBrush is not { } stripeBrush) return;

            var stripe = Math.Max(1, StripeWidth);
            var period = stripe + (Gap > 0 ? Gap : stripe);
            var extent = width + height;
            // 起点往前多铺一个周期，Offset 取模后仍在覆盖范围内，滚动时不会露底。
            var start = -extent - period + Offset % period;
            using (context.PushTransform(Matrix.CreateRotation(Angle)))
            {
                for (var x = start; x < extent; x += period)
                {
                    context.FillRectangle(stripeBrush, new Rect(x, -extent, stripe, extent * 2));
                }
            }
        }
    }
}
