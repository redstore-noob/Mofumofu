using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

public sealed class LanguageGlobe : Control
{
    private const double Radius = 44;
    private const double OrbitWidth = 81;
    private const double OrbitDepth = 25;
    private const double FullTurn = Math.PI * 2;
    private const double AxisTilt = 0.24;

    private static readonly Cursor Hand = new(StandardCursorType.Hand);
    private static readonly Cursor Grab = new(StandardCursorType.SizeWestEast);
    private static readonly Dictionary<string, Bitmap?> FlagCache = new(StringComparer.OrdinalIgnoreCase);

    // 简化的大陆轮廓用于生成点阵。旋转时只投影可见半球。
    private static readonly Point[][] Continents =
    [
        [new(-168, 65), new(-142, 59), new(-125, 47), new(-117, 31), new(-98, 19), new(-81, 24),
            new(-77, 36), new(-59, 51), new(-65, 63), new(-92, 74), new(-130, 71)],
        [new(-82, 11), new(-61, 9), new(-50, 0), new(-35, -7), new(-44, -23), new(-62, -40),
            new(-70, -55), new(-77, -40), new(-72, -17)],
        [new(-55, 60), new(-42, 62), new(-23, 74), new(-32, 82), new(-58, 82), new(-69, 72)],
        [new(-10, 36), new(-12, 47), new(4, 52), new(5, 60), new(22, 70), new(52, 69), new(78, 75),
            new(120, 72), new(161, 68), new(178, 63), new(151, 53), new(132, 43), new(122, 28),
            new(114, 21), new(102, 5), new(90, 21), new(78, 8), new(68, 25), new(55, 26), new(47, 13),
            new(36, 31), new(26, 39), new(13, 38), new(5, 44)],
        [new(-17, 15), new(-10, 29), new(1, 36), new(30, 33), new(37, 16), new(51, 11), new(41, -9),
            new(30, -31), new(19, -35), new(9, -4), new(-1, 4), new(-12, 6)],
        [new(113, -22), new(125, -14), new(138, -16), new(146, -11), new(153, -26), new(147, -39),
            new(132, -34), new(116, -35)],
    ];
    private static readonly (double X, double Y, double Z)[] LandDots = CreateLandDots();

    private readonly IReadOnlyList<L.LanguageOption> _options = L.Languages;
    private readonly List<(int Index, double Depth, Rect Bounds)> _flags = new();
    private readonly DispatcherTimer _timer;
    private readonly double _step;
    private readonly StreamGeometry _rearOrbit = CreateOrbit(false);
    private readonly StreamGeometry _frontOrbit = CreateOrbit(true);

    private enum SpinState { Idle, Pressed, Dragging, Inertia, Snap }

    private SpinState _state;
    private IPointer? _pointer;
    private Point _pressPoint;
    private double _lastX;
    private long _lastMove;
    private int _pressedFlag = -1;
    private double _rotation;
    private double _velocity;
    private double _snapTarget;
    private string? _appliedCode;
    private string? _resolvedName;

    private ThemeVariant? _theme;
    private Color _accent;
    private IBrush _ocean = Brushes.Transparent;
    private IBrush _light = Brushes.Transparent;
    private IBrush _land = Brushes.Transparent;
    private IBrush _flagFill = Brushes.Transparent;
    private IBrush _shadow = Brushes.Transparent;
    private Pen _rim = null!;
    private Pen _grid = null!;
    private Pen _frontOrbitPen = null!;
    private Pen _rearOrbitPen = null!;
    private Pen _flagBorder = null!;
    private Pen _selectedBorder = null!;
    private Pen _arrowPen = null!;
    private Pen _checkPen = null!;
    private FormattedText? _nameText;
    private string? _name;
    private bool _nameApplied;

    public LanguageGlobe()
    {
        _step = FullTurn / _options.Count;
        Width = 220;
        Height = 158;
        ClipToBounds = true;
        Focusable = true;
        Cursor = Hand;

        _timer = AmbientTimers.Create(TimeSpan.FromMilliseconds(16));
        _timer.Tick += (_, _) => Tick();
        AttachedToVisualTree += (_, _) =>
        {
            L.LanguageChanged += OnLanguageChanged;
            ThemeManager.ThemeChanged += OnThemeChanged;
            _appliedCode = LocalSettings.Current.Language;
            _theme = null;
            UpdateResolvedName();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            L.LanguageChanged -= OnLanguageChanged;
            ThemeManager.ThemeChanged -= OnThemeChanged;
            CancelInteraction();
        };
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        GotFocus += (_, _) => InvalidateVisual();
        LostFocus += (_, _) => InvalidateVisual();
    }

    public event Action<string>? LanguageSelected;

    private int FrontIndex => Wrap(-(int)Math.Round(_rotation / _step));
    private Point Center => new(Bounds.Width / 2, 54);

    private int Wrap(int index) => (index % _options.Count + _options.Count) % _options.Count;

    public void SetLanguage(string? code)
    {
        CancelInteraction();
        _appliedCode = code;
        int index = 0;
        for (int i = 0; i < _options.Count; i++)
        {
            if (!string.Equals(_options[i].Code, code, StringComparison.OrdinalIgnoreCase)) continue;
            index = i;
            break;
        }
        _rotation = -index * _step;
        UpdateResolvedName();
    }

    private void OnLanguageChanged() => Dispatcher.UIThread.Post(() =>
    {
        _appliedCode = LocalSettings.Current.Language;
        UpdateResolvedName();
    });

    private void OnThemeChanged()
    {
        _theme = null;
        InvalidateVisual();
    }

    private void UpdateResolvedName()
    {
        _resolvedName = _options.FirstOrDefault(option =>
            string.Equals(option.Code, L.CurrentLanguage, StringComparison.OrdinalIgnoreCase))?.Name ?? L.CurrentLanguage;
        _nameText = null;
        UpdateAutomationName();
        InvalidateVisual();
    }

    private string DisplayName(L.LanguageOption option) => option.Code == L.SystemLanguage
        ? $"{L.T("Settings.General.Language.System", option.Name)} · {_resolvedName}"
        : option.Name;

    private void UpdateAutomationName() => AutomationProperties.SetName(this, DisplayName(_options[FrontIndex]));

    private void RefreshBrushes()
    {
        Color accent = ThemeTokens.Color("NekoAccentBrush");
        if (_theme == ActualThemeVariant && _accent == accent) return;
        _theme = ActualThemeVariant;
        _accent = accent;
        _nameText = null;

        bool dark = _theme == ThemeVariant.Dark;
        Color surface = ThemeTokens.Color("NekoFieldBrush");
        Color ocean = ThemeTokens.Blend(surface, accent, dark ? 0.45 : 0.31);
        Color highlight = ThemeTokens.Blend(ocean, Colors.White, dark ? 0.26 : 0.65);
        Color shade = ThemeTokens.Blend(ocean, dark ? Colors.Black : accent, 0.44);
        _ocean = new RadialGradientBrush
        {
            Center = new RelativePoint(0.33, 0.26, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.29, 0.22, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.77, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.77, RelativeUnit.Relative),
            GradientStops = { new GradientStop(highlight, 0), new GradientStop(ocean, 0.64), new GradientStop(shade, 1) },
        };
        _light = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
        _land = new SolidColorBrush(dark ? Color.FromArgb(188, 235, 250, 255) : Color.FromArgb(172, 31, 57, 92));
        _grid = new Pen(new SolidColorBrush(dark ? Color.FromArgb(44, 235, 250, 255) : Color.FromArgb(42, 31, 57, 92)), 0.75);
        _rim = new Pen(new SolidColorBrush(ThemeTokens.Blend(ocean, Colors.White, 0.39)), 1.2);
        _frontOrbitPen = new Pen(ThemeTokens.WithAlpha("NekoAccentTextBrush", 0.58), 1.15, lineCap: PenLineCap.Round);
        _rearOrbitPen = new Pen(ThemeTokens.WithAlpha("NekoAccentTextBrush", 0.34), 1, DashStyle.Dot, PenLineCap.Round);
        _flagFill = new SolidColorBrush(ThemeTokens.Blend(surface, dark ? Colors.Black : Colors.White, 0.54));
        _shadow = new SolidColorBrush(Color.FromArgb(47, 0, 0, 0));
        _flagBorder = new Pen(ThemeTokens.Brush("NekoBorderStrongBrush"), 1);
        _selectedBorder = new Pen(new SolidColorBrush(accent), 1.6);
        _arrowPen = new Pen(ThemeTokens.Brush("NekoMutedBrush"), 1.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _checkPen = new Pen(ThemeTokens.Brush("NekoAccentTextBrush"), 1.65, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    }

    public override void Render(DrawingContext context)
    {
        RefreshBrushes();
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        Point center = Center;
        using (context.PushTransform(Matrix.CreateTranslation(center.X, center.Y)))
        {
            context.DrawGeometry(null, _rearOrbitPen, _rearOrbit);
            DrawGlobe(context);
            context.DrawGeometry(null, _frontOrbitPen, _frontOrbit);
        }

        LayoutFlags();
        foreach (var flag in _flags)
        {
            DrawFlag(context, flag.Index, flag.Depth, flag.Bounds);
        }
        DrawArrow(context, new Point(11, center.Y + 31), -1);
        DrawArrow(context, new Point(Bounds.Width - 11, center.Y + 31), 1);
        DrawName(context);
    }

    private void DrawGlobe(DrawingContext context)
    {
        context.DrawEllipse(_shadow, null, new Point(0, 4), Radius + 1, Radius);
        context.DrawEllipse(_ocean, null, default, Radius, Radius);
        for (int i = -2; i <= 2; i++)
        {
            double latitude = i * Math.PI / 8;
            double radius = Radius * Math.Cos(latitude);
            double offset = -Radius * Math.Sin(latitude) * Math.Cos(AxisTilt);
            context.DrawEllipse(null, _grid, new Point(0, offset), radius, radius * 0.23);
        }

        double cosine = Math.Cos(_rotation);
        double sine = Math.Sin(_rotation);
        double tiltCosine = Math.Cos(AxisTilt);
        double tiltSine = Math.Sin(AxisTilt);
        foreach (var (x, y, z) in LandDots)
        {
            double rotatedZ = z * cosine - x * sine;
            double depth = rotatedZ * tiltCosine + y * tiltSine;
            if (depth <= 0.04) continue;
            var point = new Point(
                Radius * (x * cosine + z * sine),
                Radius * (rotatedZ * tiltSine - y * tiltCosine));
            double size = 0.45 + depth * 0.59;
            context.DrawEllipse(_land, null, point, size, size);
        }
        context.DrawEllipse(_light, null, new Point(-16, -25), 13, 5);
        context.DrawEllipse(null, _rim, default, Radius, Radius);
    }

    private void LayoutFlags()
    {
        _flags.Clear();
        for (int i = 0; i < _options.Count; i++)
        {
            double angle = _rotation + i * _step;
            double depth = Math.Cos(angle);
            if (depth < 0.15) continue;
            Point center = Center + new Vector(OrbitWidth * Math.Sin(angle), 31 + OrbitDepth * depth);
            double scale = 0.68 + depth * 0.32;
            var bounds = new Rect(center.X - 23 * scale, center.Y - 15 * scale, 46 * scale, 30 * scale);
            _flags.Add((i, depth, bounds));
        }
        _flags.Sort(static (left, right) => left.Depth.CompareTo(right.Depth));
    }

    private void DrawFlag(DrawingContext context, int index, double depth, Rect bounds)
    {
        bool front = index == FrontIndex;
        using (context.PushOpacity(front ? 1 : 0.56 + depth * 0.38))
        {
            context.DrawRectangle(_shadow, null, bounds.Translate(new Vector(0, 2)), 7, 7);
            context.DrawRectangle(_flagFill, front ? _selectedBorder : _flagBorder, bounds, 7, 7);
            if (GetFlag(_options[index].FlagImage) is not { } bitmap) return;
            double scale = Math.Min((bounds.Width - 10) / bitmap.PixelSize.Width, (bounds.Height - 8) / bitmap.PixelSize.Height);
            double width = bitmap.PixelSize.Width * scale;
            double height = bitmap.PixelSize.Height * scale;
            var image = new Rect(bounds.Center.X - width / 2, bounds.Center.Y - height / 2, width, height);
            using (context.PushClip(new RoundedRect(image, 2, 2)))
                context.DrawImage(bitmap, image);
        }
    }

    private void DrawArrow(DrawingContext context, Point center, int direction)
    {
        context.DrawEllipse(_flagFill, _flagBorder, center, 9, 9);
        Point tip = center + new Vector(direction * 2, 0);
        context.DrawLine(_arrowPen, center + new Vector(-direction, -3), tip);
        context.DrawLine(_arrowPen, tip, center + new Vector(-direction, 3));
    }

    private void DrawName(DrawingContext context)
    {
        L.LanguageOption option = _options[FrontIndex];
        string name = DisplayName(option);
        bool applied = string.Equals(option.Code, _appliedCode, StringComparison.OrdinalIgnoreCase);
        if (_nameText is null || _name != name || _nameApplied != applied)
        {
            _nameText = new FormattedText(name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold), 12.5,
                ThemeTokens.Brush(applied ? "NekoTextBrush" : "NekoMutedBrush"))
            {
                MaxTextWidth = Math.Max(1, Bounds.Width - 30),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            _name = name;
            _nameApplied = applied;
        }

        double width = _nameText.Width + (applied ? 15 : 0);
        double x = Center.X - width / 2;
        double y = 133;
        if (IsFocused)
            context.DrawRectangle(null, _selectedBorder, new Rect(x - 6, y - 3, width + 12, _nameText.Height + 6), 6, 6);
        if (applied)
        {
            double middle = y + _nameText.Height / 2;
            context.DrawLine(_checkPen, new Point(x, middle), new Point(x + 3, middle + 3));
            context.DrawLine(_checkPen, new Point(x + 3, middle + 3), new Point(x + 9, middle - 3));
        }
        context.DrawText(_nameText, new Point(x + (applied ? 15 : 0), y));
    }

    private static Bitmap? GetFlag(string uri)
    {
        if (FlagCache.TryGetValue(uri, out Bitmap? bitmap)) return bitmap;
        try
        {
            using var stream = AssetLoader.Open(new Uri(uri));
            bitmap = new Bitmap(stream);
        }
        catch
        {
            bitmap = null;
        }
        FlagCache[uri] = bitmap;
        return bitmap;
    }

    private static StreamGeometry CreateOrbit(bool front)
    {
        var orbit = new StreamGeometry();
        using var path = orbit.Open();
        path.BeginFigure(OrbitPoint(0), false);
        for (int i = 1; i <= 30; i++) path.LineTo(OrbitPoint(Math.PI * i / 30));
        path.EndFigure(false);
        return orbit;

        Point OrbitPoint(double angle) =>
            new(OrbitWidth * Math.Cos(angle), 31 + (front ? 1 : -1) * OrbitDepth * Math.Sin(angle));
    }

    private static (double X, double Y, double Z)[] CreateLandDots()
    {
        var dots = new List<(double, double, double)>();
        for (int lat = -55; lat <= 82; lat += 5)
        {
            double latitude = lat * Math.PI / 180;
            double ringRadius = Math.Cos(latitude);
            double step = 5 / ringRadius;
            for (double lon = -180; lon < 180; lon += step)
            {
                if (!Continents.Any(outline => Contains(outline, lon, lat))) continue;
                double longitude = lon * Math.PI / 180;
                dots.Add((ringRadius * Math.Sin(longitude), Math.Sin(latitude), ringRadius * Math.Cos(longitude)));
            }
        }
        return dots.ToArray();
    }

    private static bool Contains(Point[] outline, double longitude, double latitude)
    {
        bool inside = false;
        Point previous = outline[^1];
        foreach (Point point in outline)
        {
            if ((point.Y > latitude) != (previous.Y > latitude) &&
                longitude < (previous.X - point.X) * (latitude - point.Y) / (previous.Y - point.Y) + point.X)
                inside = !inside;
            previous = point;
        }
        return inside;
    }

    private int HitFlag(Point point)
    {
        LayoutFlags();
        for (int i = _flags.Count - 1; i >= 0; i--)
        {
            if (_flags[i].Bounds.Inflate(3).Contains(point)) return _flags[i].Index;
        }
        return -1;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_pointer is not null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _timer.Stop();
        _state = SpinState.Pressed;
        _pressPoint = e.GetPosition(this);
        _lastX = _pressPoint.X;
        _lastMove = Environment.TickCount64;
        _velocity = 0;
        _pressedFlag = HitFlag(_pressPoint);
        _pointer = e.Pointer;
        e.Pointer.Capture(this);
        Focus();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer != _pointer) return;
        Point point = e.GetPosition(this);
        if (_state == SpinState.Pressed && Math.Abs(point.X - _pressPoint.X) < 5) return;

        _state = SpinState.Dragging;
        Cursor = Grab;
        long now = Environment.TickCount64;
        double delta = (point.X - _lastX) / OrbitWidth;
        _rotation = Math.IEEERemainder(_rotation + delta, FullTurn);
        _velocity = Math.Clamp(0.65 * _velocity + 0.35 * delta * 16 / Math.Max(now - _lastMove, 1), -0.24, 0.24);
        _lastX = point.X;
        _lastMove = now;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer != _pointer || e.InitialPressMouseButton != MouseButton.Left) return;

        bool dragged = _state == SpinState.Dragging;
        _pointer = null;
        _state = SpinState.Idle;
        Cursor = Hand;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (dragged)
        {
            if (Environment.TickCount64 - _lastMove <= 90 && Math.Abs(_velocity) >= 0.006)
            {
                _state = SpinState.Inertia;
                _timer.Start();
            }
            else
            {
                SnapToNearest();
            }
            return;
        }

        Point point = e.GetPosition(this);
        if (!new Rect(Bounds.Size).Contains(point) || Math.Abs(point.Y - _pressPoint.Y) > 8)
        {
            SnapToNearest();
            return;
        }
        if (_pressedFlag >= 0 && _pressedFlag == HitFlag(point))
            SnapTo(_pressedFlag);
        else if (point.Y is >= 65 and <= 94 && point.X < 24)
            Step(-1);
        else if (point.Y is >= 65 and <= 94 && point.X > Bounds.Width - 24)
            Step(1);
        else if (point.Y >= 128)
            SnapToNearest();
        else if (Math.Pow(point.X - Center.X, 2) + Math.Pow(point.Y - Center.Y, 2) <= Radius * Radius)
            Step(1);
        else
            SnapToNearest();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer != _pointer) return;
        _pointer = null;
        Cursor = Hand;
        SnapToNearest();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!IsFocused || _pointer is not null || e.Delta.Y == 0) return;
        Step(e.Delta.Y > 0 ? -1 : 1);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_pointer is not null) return;
        switch (e.Key)
        {
            case Key.Left: Step(-1); break;
            case Key.Right: Step(1); break;
            case Key.Enter:
            case Key.Space:
                SnapToNearest();
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void CancelInteraction()
    {
        IPointer? pointer = _pointer;
        _pointer = null;
        _timer.Stop();
        _state = SpinState.Idle;
        Cursor = Hand;
        if (pointer?.Captured == this) pointer.Capture(null);
    }

    private void Step(int direction)
    {
        double origin = _state == SpinState.Snap ? _snapTarget : _rotation;
        StartSnap((Math.Round(origin / _step) - direction) * _step);
    }

    private void SnapTo(int index)
    {
        double distance = Math.IEEERemainder(-index * _step - _rotation, FullTurn);
        StartSnap(_rotation + distance);
    }

    private void SnapToNearest() => StartSnap(Math.Round(_rotation / _step) * _step);

    private void StartSnap(double target)
    {
        _snapTarget = target;
        if (Math.Abs(_snapTarget - _rotation) < 0.003)
        {
            CompleteSnap();
            return;
        }
        _state = SpinState.Snap;
        _timer.Start();
    }

    private void CompleteSnap()
    {
        _rotation = Math.IEEERemainder(_snapTarget, FullTurn);
        _state = SpinState.Idle;
        _timer.Stop();
        UpdateAutomationName();
        InvalidateVisual();
        LanguageSelected?.Invoke(_options[FrontIndex].Code);
    }

    private void Tick()
    {
        if (_state == SpinState.Inertia)
        {
            _rotation = Math.IEEERemainder(_rotation + _velocity, FullTurn);
            _velocity *= 0.88;
            if (Math.Abs(_velocity) < 0.006) SnapToNearest();
        }
        else if (_state == SpinState.Snap)
        {
            double difference = _snapTarget - _rotation;
            if (Math.Abs(difference) < 0.003) CompleteSnap();
            else _rotation += difference * 0.26;
        }
        InvalidateVisual();
    }
}
