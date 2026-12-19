using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 长按进度：沿卡片自身的圆角边框走一圈描边。
///
/// 不新增浮层——控件铺在卡片上方、与卡片同尺寸同圆角，只在轮廓上画线：
/// 底下垫一圈淡的轨道线（提示"还差多少按满"），上面一条强调色进度线从左上角顺时针推进。
/// 只由 <see cref="Progress"/>（0~1）驱动重绘，不走动画系统，调用方按帧推进度即可。
/// </summary>
public sealed class HoldBorderProgress : Control
{
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<HoldBorderProgress, double>(nameof(Progress));

    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        AvaloniaProperty.Register<HoldBorderProgress, CornerRadius>(nameof(CornerRadius));

    public static readonly StyledProperty<IBrush?> StrokeBrushProperty =
        AvaloniaProperty.Register<HoldBorderProgress, IBrush?>(nameof(StrokeBrush));

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<HoldBorderProgress, IBrush?>(nameof(TrackBrush));

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<HoldBorderProgress, double>(nameof(StrokeThickness), 2);

    static HoldBorderProgress()
    {
        AffectsRender<HoldBorderProgress>(ProgressProperty, CornerRadiusProperty, StrokeBrushProperty,
            TrackBrushProperty, StrokeThicknessProperty);
    }

    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    /// <summary>要描的圆角；必须与被覆盖那张卡片的圆角一致，否则线会跑出卡片。</summary>
    public CornerRadius CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public IBrush? StrokeBrush
    {
        get => GetValue(StrokeBrushProperty);
        set => SetValue(StrokeBrushProperty, value);
    }

    public IBrush? TrackBrush
    {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var thickness = Math.Max(0.5, StrokeThickness);
        var width = Bounds.Width - thickness;
        var height = Bounds.Height - thickness;
        if (width <= 0 || height <= 0) return;

        // 线宽的一半收进控件内侧，整条线正好压在卡片自己的边框上
        var rect = new Rect(thickness / 2, thickness / 2, width, height);
        var radius = Clamp(CornerRadius, rect);

        if (TrackBrush is { } track)
        {
            context.DrawGeometry(null, new Pen(track, thickness), BuildOutline(rect, radius, 1));
        }

        var progress = Math.Clamp(Progress, 0, 1);
        if (progress <= 0 || StrokeBrush is not { } stroke) return;

        var pen = new Pen(stroke, thickness)
        {
            LineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        context.DrawGeometry(null, pen, BuildOutline(rect, radius, progress));
    }

    /// <summary>圆角不能超过边长的一半，否则四段弧会互相挤掉。</summary>
    private static CornerRadius Clamp(CornerRadius radius, Rect rect)
    {
        double max = Math.Min(rect.Width, rect.Height) / 2;
        return new CornerRadius(
            Math.Clamp(radius.TopLeft, 0, max),
            Math.Clamp(radius.TopRight, 0, max),
            Math.Clamp(radius.BottomRight, 0, max),
            Math.Clamp(radius.BottomLeft, 0, max));
    }

    /// <summary>
    /// 圆角矩形轮廓的前 <paramref name="fraction"/> 段：从上边左端出发，顺时针绕一圈。
    /// 分段累加长度，落在哪一段就截到哪一段，弧线按角度截断。
    /// </summary>
    private static PathGeometry BuildOutline(Rect rect, CornerRadius radius, double fraction)
    {
        double tl = radius.TopLeft;
        double tr = radius.TopRight;
        double br = radius.BottomRight;
        double bl = radius.BottomLeft;
        double left = rect.Left;
        double top = rect.Top;
        double right = rect.Right;
        double bottom = rect.Bottom;

        // 与下面八个片段一一对应：四条边 + 四个圆角
        double[] lengths =
        {
            Math.Max(0, rect.Width - tl - tr),
            Math.PI / 2 * tr,
            Math.Max(0, rect.Height - tr - br),
            Math.PI / 2 * br,
            Math.Max(0, rect.Width - bl - br),
            Math.PI / 2 * bl,
            Math.Max(0, rect.Height - bl - tl),
            Math.PI / 2 * tl,
        };

        double total = 0;
        foreach (double length in lengths) total += length;
        if (total <= 0) return new PathGeometry();

        double remaining = total * Math.Clamp(fraction, 0, 1);

        var figure = new PathFigure { StartPoint = new Point(left + tl, top), IsClosed = false };
        figure.Segments ??= [];

        void LineTo(double x, double y)
        {
            figure.Segments.Add(new LineSegment { Point = new Point(x, y) });
        }

        void CornerTo(double centerX, double centerY, double r, double startDegrees, double part)
        {
            if (r <= 0) return;
            double end = (startDegrees + 90 * part) * Math.PI / 180;
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(centerX + r * Math.Cos(end), centerY + r * Math.Sin(end)),
                Size = new Size(r, r),
                RotationAngle = 0,
                IsLargeArc = false,
                SweepDirection = SweepDirection.Clockwise,
            });
        }

        // 每段要么整段画完，要么画掉剩余长度对应的那一截
        double part = 0;
        for (var index = 0; index < lengths.Length && remaining > 0; index++)
        {
            double length = lengths[index];
            part = length <= remaining ? 1 : remaining / length;
            remaining -= length * part;

            switch (index)
            {
                case 0:
                    LineTo(left + tl + (rect.Width - tl - tr) * part, top);
                    break;
                case 1:
                    CornerTo(right - tr, top + tr, tr, -90, part);
                    break;
                case 2:
                    LineTo(right, top + tr + (rect.Height - tr - br) * part);
                    break;
                case 3:
                    CornerTo(right - br, bottom - br, br, 0, part);
                    break;
                case 4:
                    LineTo(right - br - (rect.Width - bl - br) * part, bottom);
                    break;
                case 5:
                    CornerTo(left + bl, bottom - bl, bl, 90, part);
                    break;
                case 6:
                    LineTo(left, bottom - bl - (rect.Height - bl - tl) * part);
                    break;
                case 7:
                    CornerTo(left + tl, top + tl, tl, 180, part);
                    break;
            }
        }

        // 走满一整圈时闭合，起止两段才能接成完整的圆角
        figure.IsClosed = fraction >= 1;

        var geometry = new PathGeometry();
        geometry.Figures ??= [];
        geometry.Figures.Add(figure);
        return geometry;
    }
}
