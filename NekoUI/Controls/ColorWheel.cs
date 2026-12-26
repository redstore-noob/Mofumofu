using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace NekoUI.Controls;

/// <summary>
/// 色轮：外圈色相环 + 内圈饱和度圆盘 + 右侧明度条。
/// 布局按实际尺寸自适应（色环靠左、随高度缩放，右侧留给明度条），基准尺寸 340x300。
/// </summary>
public class ColorWheel : Control
{
    private const int RingSegments = 72;

    public static readonly StyledProperty<Color> ColorProperty =
        AvaloniaProperty.Register<ColorWheel, Color>(nameof(Color), Avalonia.Media.Colors.White);

    private readonly List<(Geometry Geometry, IBrush Brush)> _ringSegments = new();
    private double _builtWidth = -1;
    private double _builtHeight = -1;
    private int _dragMode;
    private double _hue;
    private double _sat;
    private double _val = 1;

    // 圆盘手柄的方位角（弧度）。饱和度只由半径决定，手柄要跟手就得单独记角度，
    // 不能直接用色相角——否则点哪儿手柄都不在指针下面。
    private double _discAngle;

    public ColorWheel()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        Focusable = true;
        var initial = Avalonia.Media.Colors.White;
        var (h, s, v) = ToHsv(initial);
        _hue = h;
        _sat = s;
        _val = v;
    }

    /// <summary>颜色变化（拖动、键盘微调、外部设色都会触发）。</summary>
    public event Action<Color>? ColorChanged;

    public Color Color
    {
        get => GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ColorProperty) return;
        if (change.NewValue is not Color color) return;

        var (h, s, v) = ToHsv(color);
        _hue = h;
        _sat = s;
        _val = v;
        // 外部设色时手柄回到色相方向；拖动中由指针决定
        if (_dragMode == 0) _discAngle = h * Math.PI / 180;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var layout = ComputeLayout();
        EnsureRing(layout);

        foreach (var (geometry, brush) in _ringSegments)
        {
            context.DrawGeometry(brush, null, geometry);
        }

        var hueBrush = new SolidColorBrush(FromHsv(_hue, 1, 1));
        context.DrawEllipse(hueBrush, null, layout.Center, layout.DiscRadius, layout.DiscRadius);

        var whiteCenter = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(255, 255, 255, 255), 0),
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 1),
            },
        };
        context.DrawEllipse(whiteCenter, null, layout.Center, layout.DiscRadius, layout.DiscRadius);

        var dark = (byte)Math.Clamp(Math.Round((1 - _val) * 255), 0, 255);
        if (dark > 0)
        {
            context.DrawEllipse(new SolidColorBrush(Color.FromArgb(dark, 0, 0, 0)), null,
                layout.Center, layout.DiscRadius, layout.DiscRadius);
        }

        context.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)), 1),
            layout.Center, layout.DiscRadius, layout.DiscRadius);

        var sliderBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(FromHsv(_hue, 1, 1), 0),
                new GradientStop(Color.FromArgb(255, 0, 0, 0), 1),
            },
        };
        context.DrawRectangle(sliderBrush, null, layout.SliderRect, 13, 13);

        var ringAngle = _hue * Math.PI / 180;
        var ringPos = new Point(
            layout.Center.X + Math.Sin(ringAngle) * layout.RingKnobRadius,
            layout.Center.Y - Math.Cos(ringAngle) * layout.RingKnobRadius);
        DrawKnob(context, ringPos, 9, FromHsv(_hue, 1, 1));

        var satPos = new Point(
            layout.Center.X + Math.Sin(_discAngle) * _sat * layout.DiscRadius,
            layout.Center.Y - Math.Cos(_discAngle) * _sat * layout.DiscRadius);
        DrawKnob(context, satPos, 7.5, FromHsv(_hue, _sat, _val));

        var sliderY = layout.SliderRect.Y + (1 - _val) * layout.SliderRect.Height;
        var sliderKnob = new Rect(
            layout.SliderRect.X - 4, sliderY - 8, layout.SliderRect.Width + 8, 16);
        context.DrawRectangle(Brushes.White, new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0, 0, 0)), 1),
            sliderKnob, 8, 8);
    }

    // 外圈压一层半透明黑描边：浅色（黄/青）上纯白手柄几乎看不见
    private static void DrawKnob(DrawingContext context, Point center, double radius, Color color)
    {
        context.DrawEllipse(new SolidColorBrush(color),
            new Pen(new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)), 4), center, radius, radius);
        context.DrawEllipse(null, new Pen(Brushes.White, 2), center, radius, radius);
    }

    private void EnsureRing(Layout layout)
    {
        if (Math.Abs(layout.OuterRadius - _builtWidth) < 0.5
            && Math.Abs(layout.Center.Y * 2 - _builtHeight) < 0.5
            && _ringSegments.Count > 0)
        {
            return;
        }

        _builtWidth = layout.OuterRadius;
        _builtHeight = layout.Center.Y * 2;
        _ringSegments.Clear();

        var step = 360.0 / RingSegments;
        for (var i = 0; i < RingSegments; i++)
        {
            var start = i * step;
            var end = start + step + 0.6; // 稍微重叠，避免缝隙
            var hueColor = FromHsv((start + step / 2) % 360, 1, 1);
            _ringSegments.Add((BuildSegment(layout, start, end), new SolidColorBrush(hueColor)));
        }
    }

    private static Geometry BuildSegment(Layout layout, double startDeg, double endDeg)
    {
        var outerStart = Polar(layout.Center, layout.OuterRadius, startDeg);
        var outerEnd = Polar(layout.Center, layout.OuterRadius, endDeg);
        var innerEnd = Polar(layout.Center, layout.InnerRadius, endDeg);
        var innerStart = Polar(layout.Center, layout.InnerRadius, startDeg);

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(outerStart, true);
            ctx.LineTo(outerEnd);
            ctx.LineTo(innerEnd);
            ctx.LineTo(innerStart);
            ctx.EndFigure(true);
        }

        return geometry;
    }

    private static Point Polar(Point center, double radius, double angleDeg)
    {
        var angle = angleDeg * Math.PI / 180;
        return new Point(center.X + Math.Sin(angle) * radius, center.Y - Math.Cos(angle) * radius);
    }

    private Layout ComputeLayout()
    {
        var width = Bounds.Width > 1 ? Bounds.Width : 340;
        var height = Bounds.Height > 1 ? Bounds.Height : 300;
        var outer = Math.Max(60, Math.Min(126, height / 2 - 4));
        var center = new Point(outer + 4, height / 2);
        var slider = new Rect(width - 56, 40, 26, Math.Max(80, height - 80));
        return new Layout(center, outer, outer * 104 / 126, outer * 98 / 126, outer * 115 / 126, slider);
    }

    private readonly record struct Layout(
        Point Center, double OuterRadius, double InnerRadius, double DiscRadius,
        double RingKnobRadius, Rect SliderRect);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var point = e.GetPosition(this);
        var layout = ComputeLayout();

        if (layout.SliderRect.Inflate(10).Contains(point))
        {
            _dragMode = 3;
            UpdateValue(point, layout);
        }
        else
        {
            var distance = Distance(point, layout.Center);
            if (distance <= layout.DiscRadius)
            {
                _dragMode = 2;
                UpdateSaturation(point, layout);
            }
            else if (distance <= layout.OuterRadius + 10)
            {
                _dragMode = 1;
                UpdateHue(point, layout);
            }
            else
            {
                return;
            }
        }

        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
        RaiseColorChanged();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragMode == 0) return;

        var point = e.GetPosition(this);
        var layout = ComputeLayout();
        switch (_dragMode)
        {
            case 1: UpdateHue(point, layout); break;
            case 2: UpdateSaturation(point, layout); break;
            case 3: UpdateValue(point, layout); break;
        }

        InvalidateVisual();
        RaiseColorChanged();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragMode == 0) return;

        _dragMode = 0;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        // 捕获被抢走 / 窗口失活 / 控件被摘下时不会收到 PointerReleased，必须在这里结束拖动，
        // 否则之后只是把鼠标移过控件也会继续改色。
        _dragMode = 0;
    }

    // 键盘微调：左右=色相，上下=明度，Ctrl+左右=饱和度；按住 Shift 步进放大
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
        var fine = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.2 : 0.05;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        switch (e.Key)
        {
            case Key.Left when ctrl:
                _sat = Math.Clamp(_sat - fine, 0, 1);
                break;
            case Key.Right when ctrl:
                _sat = Math.Clamp(_sat + fine, 0, 1);
                break;
            case Key.Left:
                _hue = ((_hue - step) % 360 + 360) % 360;
                break;
            case Key.Right:
                _hue = (_hue + step) % 360;
                break;
            case Key.Up:
                _val = Math.Clamp(_val + fine, 0, 1);
                break;
            case Key.Down:
                _val = Math.Clamp(_val - fine, 0, 1);
                break;
            default:
                return;
        }

        e.Handled = true;
        InvalidateVisual();
        RaiseColorChanged();
    }

    private void UpdateHue(Point point, Layout layout)
    {
        var dx = point.X - layout.Center.X;
        var dy = layout.Center.Y - point.Y;
        var angle = Math.Atan2(dx, dy) * 180 / Math.PI;
        _hue = (angle + 360) % 360;
    }

    private void UpdateSaturation(Point point, Layout layout)
    {
        var distance = Math.Clamp(Distance(point, layout.Center) / layout.DiscRadius, 0, 1);
        _sat = distance;
        _discAngle = Math.Atan2(point.X - layout.Center.X, layout.Center.Y - point.Y);
    }

    private void UpdateValue(Point point, Layout layout)
    {
        var ratio = (point.Y - layout.SliderRect.Y) / Math.Max(1, layout.SliderRect.Height);
        _val = Math.Clamp(1 - ratio, 0, 1);
    }

    private void RaiseColorChanged()
    {
        var color = FromHsv(_hue, _sat, _val);
        SetCurrentValue(ColorProperty, color);
        ColorChanged?.Invoke(color);
    }

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public static (double H, double S, double V) ToHsv(Color color)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;

        double hue;
        if (delta < 1e-6) hue = 0;
        else if (max == r) hue = 60 * (((g - b) / delta) % 6);
        else if (max == g) hue = 60 * ((b - r) / delta + 2);
        else hue = 60 * ((r - g) / delta + 4);

        if (hue < 0) hue += 360;
        var sat = max <= 0 ? 0 : delta / max;
        return (hue, sat, max);
    }

    public static Color FromHsv(double hue, double sat, double val)
    {
        hue = ((hue % 360) + 360) % 360;
        sat = Math.Clamp(sat, 0, 1);
        val = Math.Clamp(val, 0, 1);

        var c = val * sat;
        var x = c * (1 - Math.Abs((hue / 60) % 2 - 1));
        var m = val - c;

        var (r, g, b) = hue switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };

        return Color.FromArgb(255,
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }
}
