using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 长按进度指示：一枚猫爪印章。
/// 轮廓先画好，四个趾垫从左到右依次"鼓"成实心，最后鼓起掌心；按住时整只爪子会轻微呼吸。
/// 只由 <see cref="Progress"/>（0~1）驱动重绘，不走动画系统，调用方按帧推进度即可。
/// </summary>
public sealed class HoldPawIndicator : Control
{
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<HoldPawIndicator, double>(nameof(Progress));

    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<HoldPawIndicator, IBrush?>(nameof(FillBrush));

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<HoldPawIndicator, IBrush?>(nameof(TrackBrush));

    public static readonly StyledProperty<IBrush?> ChipBrushProperty =
        AvaloniaProperty.Register<HoldPawIndicator, IBrush?>(nameof(ChipBrush));

    public static readonly StyledProperty<IBrush?> ChipBorderBrushProperty =
        AvaloniaProperty.Register<HoldPawIndicator, IBrush?>(nameof(ChipBorderBrush));

    /// <summary>几何采用 100x100 设计坐标，渲染时整体缩放到控件尺寸。</summary>
    private const double DesignSize = 100;

    /// <summary>按住时的呼吸幅度与周期数（整个长按期间起伏两圈半）。</summary>
    private const double BreatheAmplitude = 0.035;
    private const double BreatheCycles = 2.5;

    private sealed record Pad(Geometry Geometry, double Start, double Weight);

    // 每个肉垫占进度的区段：四个趾垫各 17%，掌心占 32%，顺序左→右再到掌心。
    private static readonly Pad[] Pads = BuildPads();

    /// <summary>肉垫刚开始鼓时的起始比例（之后长到 100% 填满轮廓）。</summary>
    private const double PadStartScale = 0.25;

    static HoldPawIndicator()
    {
        AffectsRender<HoldPawIndicator>(ProgressProperty, FillBrushProperty, TrackBrushProperty,
            ChipBrushProperty, ChipBorderBrushProperty);
    }

    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public IBrush? FillBrush
    {
        get => GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public IBrush? TrackBrush
    {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public IBrush? ChipBrush
    {
        get => GetValue(ChipBrushProperty);
        set => SetValue(ChipBrushProperty, value);
    }

    public IBrush? ChipBorderBrush
    {
        get => GetValue(ChipBorderBrushProperty);
        set => SetValue(ChipBorderBrushProperty, value);
    }

    private static Pad[] BuildPads()
    {
        // 趾垫：中心 / 长短半轴 / 倾斜角（外侧两个更歪一点，像猫前爪）
        var toes = new[]
        {
            Ellipse(21.5, 39, 9, 12, -27),
            Ellipse(39.5, 26, 9, 12.5, -10),
            Ellipse(60.5, 26, 9, 12.5, 10),
            Ellipse(78.5, 39, 9, 12, 27),
        };

        // 掌心：上宽下窄、底边两瓣带中凹的心形肉垫
        var palm = PathGeometry.Parse(
            "M29.5,55 C36,50.5 64,50.5 70.5,55 C76.5,59.5 77,68 72.5,75 " +
            "C68.5,81.5 63,86.5 56.5,86.5 C53.5,86.5 51.5,85 50,82.5 " +
            "C48.5,85 46.5,86.5 43.5,86.5 C37,86.5 31.5,81.5 27.5,75 " +
            "C23,68 23.5,59.5 29.5,55 Z");

        var pads = new Pad[toes.Length + 1];
        for (var index = 0; index < toes.Length; index++)
        {
            pads[index] = new Pad(toes[index], index * 0.17, 0.17);
        }

        pads[toes.Length] = new Pad(palm, toes.Length * 0.17, 1 - toes.Length * 0.17);
        return pads;
    }

    private static Geometry Ellipse(double cx, double cy, double rx, double ry, double degrees)
    {
        var radians = degrees * Math.PI / 180;
        var dx = rx * Math.Cos(radians);
        var dy = rx * Math.Sin(radians);
        var start = new Point(cx - dx, cy - dy);
        var end = new Point(cx + dx, cy + dy);
        // ArcSegment.Size 是半径不是直径
        var size = new Size(rx, ry);

        var figure = new PathFigure { StartPoint = start, IsClosed = true };
        figure.Segments.Add(new ArcSegment
        {
            Point = end, Size = size, RotationAngle = degrees,
            IsLargeArc = false, SweepDirection = SweepDirection.Clockwise,
        });
        figure.Segments.Add(new ArcSegment
        {
            Point = start, Size = size, RotationAngle = degrees,
            IsLargeArc = false, SweepDirection = SweepDirection.Clockwise,
        });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    /// <summary>第 index 个肉垫自身的灌满比例（0~1）。</summary>
    private static double PadFill(double progress, Pad pad) =>
        Math.Clamp((progress - pad.Start) / pad.Weight, 0, 1);

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) return;

        var progress = Math.Clamp(Progress, 0, 1);

        // 圆形底片：保证爪印压在壁纸 / 卡片上都看得清
        var disc = new Rect((Bounds.Width - size) / 2, (Bounds.Height - size) / 2, size, size);
        if (ChipBrush is { } chip) context.DrawEllipse(chip, null, disc);
        if (ChipBorderBrush is { } chipBorder) context.DrawEllipse(null, new Pen(chipBorder, 1), disc);

        // 行向量约定：A * B 先应用 A。设计坐标原点移到中心 → 缩放 → 挪到底片中心
        var breathe = 1 + BreatheAmplitude * Math.Sin(progress * Math.PI * 2 * BreatheCycles);
        var scale = size / DesignSize * breathe;
        var center = disc.Center;
        using (context.PushTransform(
                   Matrix.CreateTranslation(new Vector(-DesignSize / 2, -DesignSize / 2))
                   * Matrix.CreateScale(new Vector(scale, scale))
                   * Matrix.CreateTranslation(new Vector(center.X, center.Y))))
        {
            // 爪印整体缩到 72% 居中摆放，四周留出底片边距（设计中心 (50,50) 保持不动）
            const double Inset = 0.72;
            var margin = DesignSize * (1 - Inset) / 2;
            using (context.PushTransform(Matrix.CreateScale(new Vector(Inset, Inset)) * Matrix.CreateTranslation(new Vector(margin, margin))))
            {
                Pen? trackPen = TrackBrush is { } track ? new Pen(track, 2.6) : null;
                foreach (var pad in Pads)
                {
                    var fill = PadFill(progress, pad);
                    if (trackPen is { }) context.DrawGeometry(null, trackPen, pad.Geometry);
                    if (fill <= 0 || FillBrush is not { } fillBrush) continue;

                    // 肉垫从轮廓底边"鼓"出来：以底边中点为锚点，从 25% 长到 100%（ease-out，前快后慢）
                    var bounds = pad.Geometry.Bounds;
                    var eased = 1 - (1 - fill) * (1 - fill) * (1 - fill);
                    var padScale = PadStartScale + (1 - PadStartScale) * eased;
                    var anchor = new Vector(bounds.Center.X, bounds.Bottom);

                    using (context.PushTransform(
                               Matrix.CreateTranslation(-anchor)
                               * Matrix.CreateScale(new Vector(padScale, padScale))
                               * Matrix.CreateTranslation(anchor)))
                    {
                        context.DrawGeometry(fillBrush, null, pad.Geometry);
                    }
                }
            }
        }
    }
}
