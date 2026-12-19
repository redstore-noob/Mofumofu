using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 下载总进度环：显示「所有下载任务的总进度」，点开可以看到全部当前下载任务。
///
/// 放在开始栏「启动游戏」按钮左边：一个小圆环，不占地方，
/// 但玩家随时能看到「还有东西在下」以及下到哪儿了。
/// </summary>
public sealed class DownloadProgressRing : Control
{
    public static readonly StyledProperty<double> PercentProperty =
        AvaloniaProperty.Register<DownloadProgressRing, double>(nameof(Percent), 0d);

    /// <summary>还在进行中的任务数量（下载中 / 已暂停）。</summary>
    public static readonly StyledProperty<int> ActiveCountProperty =
        AvaloniaProperty.Register<DownloadProgressRing, int>(nameof(ActiveCount), 0);

    /// <summary>圆环直径（设备无关像素）。</summary>
    public static readonly StyledProperty<double> RingSizeProperty =
        AvaloniaProperty.Register<DownloadProgressRing, double>(nameof(RingSize), 30d);

    /// <summary>轨道粗细。</summary>
    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<DownloadProgressRing, double>(nameof(StrokeThickness), 3d);

    static DownloadProgressRing()
    {
        AffectsRender<DownloadProgressRing>(PercentProperty, ActiveCountProperty, RingSizeProperty, StrokeThicknessProperty);
        AffectsMeasure<DownloadProgressRing>(RingSizeProperty);
    }

    public DownloadProgressRing()
    {
        Width = RingSize;
        Height = RingSize;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public double Percent
    {
        get => GetValue(PercentProperty);
        set => SetValue(PercentProperty, value);
    }

    public int ActiveCount
    {
        get => GetValue(ActiveCountProperty);
        set => SetValue(ActiveCountProperty, value);
    }

    public double RingSize
    {
        get => GetValue(RingSizeProperty);
        set => SetValue(RingSizeProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    /// <summary>点击圆环：宿主据此打开下载任务面板。</summary>
    public event EventHandler? Clicked;

    protected override Size MeasureOverride(Size availableSize)
    {
        double size = RingSize;
        return new Size(size, size);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        // 只有点在圆环上才算点击，空白处不响应。
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        double radius = Math.Min(Bounds.Width, Bounds.Height) / 2;
        double dx = e.GetPosition(this).X - center.X;
        double dy = e.GetPosition(this).Y - center.Y;
        if (dx * dx + dy * dy > radius * radius) return;

        Clicked?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    /// <summary>
    /// 从正上方开始顺时针画一段圆弧。
    /// 用 PathGeometry + ArcSegment 而不是 StreamGeometry：ArcSegment 在各版本 Avalonia 里签名稳定。
    /// </summary>
    private static PathGeometry BuildArc(Point center, double radius, double sweepDegrees)
    {
        var geometry = new PathGeometry();
        if (radius <= 0 || sweepDegrees <= 0) return geometry;

        const double startAngle = -90d;
        double endAngle = startAngle + sweepDegrees;
        const double toRadians = Math.PI / 180d;

        var start = new Point(
            center.X + radius * Math.Cos(startAngle * toRadians),
            center.Y + radius * Math.Sin(startAngle * toRadians));
        var end = new Point(
            center.X + radius * Math.Cos(endAngle * toRadians),
            center.Y + radius * Math.Sin(endAngle * toRadians));

        var figure = new PathFigure { StartPoint = start, IsClosed = false };
        figure.Segments ??= [];
        figure.Segments.Add(new ArcSegment
        {
            Point = end,
            Size = new Size(radius, radius),
            RotationAngle = 0,
            // 扫过一半以上时必须走大弧，否则画出来的永远是短弧。
            IsLargeArc = sweepDegrees > 180d,
            SweepDirection = SweepDirection.Clockwise,
        });

        geometry.Figures ??= [];
        geometry.Figures.Add(figure);
        return geometry;
    }

    public override void Render(DrawingContext context)
    {
        double size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 1) return;

        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        double stroke = Math.Max(1.5, StrokeThickness);
        double radius = Math.Max(1, size / 2 - stroke / 2 - 0.5);

        // 轨道
        var track = new Pen(ThemeTokens.Brush("NekoBorderBrush"), stroke);
        context.DrawEllipse(null, track, center, radius, radius);

        double percent = Math.Clamp(Percent, 0, 100);
        if (percent > 0.01)
        {
            var pen = new Pen(ThemeTokens.Brush("NekoAccentBrush"), stroke)
            {
                LineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };

            context.DrawGeometry(null, pen, BuildArc(center, radius, 360d * percent / 100d));
        }

        // 圆环中心写活动任务数：一眼看出「还有几个在跑」。
        if (ActiveCount > 0)
        {
            var text = new FormattedText(
                ActiveCount.ToString(),
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                11,
                ThemeTokens.Brush("NekoTextBrush"));

            context.DrawText(text, new Point(
                center.X - text.Width / 2,
                center.Y - text.Height / 2));
        }
    }
}
