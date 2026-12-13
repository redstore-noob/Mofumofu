using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 核弹按钮的全窗口特效层：按住期间从填充前沿喷出的火花、越来越红的屏幕边缘、越来越强的震屏，
/// 发射后的整屏爆炸（闪白 → 冲击波 → 火球 → 蘑菇云 → 碎片与浓烟），
/// 以及爆炸演完后的「热核战争」超事件窗口。
/// 挂在窗口最上层，平时不拦截输入；超事件期间才接管点击，闲置后自己摘掉。
/// </summary>
public sealed class NukeOverlay : Control
{
    private const int MaxParticles = 240;
    private const double ExplosionSeconds = 2.0;

    /// <summary>爆炸演完后切入的「热核战争」超事件窗口：淡入、EAS 广播文字逐行出现、点按钮或超时后收场。</summary>
    private const double SuperFadeSeconds = 0.5;
    private const double SuperContinueAfter = 2.6;
    private const double SuperEventSeconds = 14;
    private const string SuperEventImageUri = "avares://Mofumofu.Launcher/Assets/nuke-superevent.png";

    private static readonly Color EasPanel = Color.Parse("#0C0C0C");
    private static readonly Color EasBorder = Color.Parse("#8F8F8F");
    private static readonly Color EasScreen = Color.Parse("#000000");
    private static readonly Color EasFooter = Color.Parse("#3D3D3D");
    private static readonly Color EasButton = Color.Parse("#6E6E6E");
    private static readonly Color EasButtonBorder = Color.Parse("#2B2B2B");
    private static readonly Color EasTab = Color.Parse("#1B1B1B");
    private static readonly Color EasTabText = Color.Parse("#9C9C9C");
    private static readonly Color EasInk = Color.Parse("#F2F2F2");

    private static readonly Typeface EasTypeface =
        new(new FontFamily("Arial Black, Bahnschrift, Segoe UI, Microsoft YaHei"), FontStyle.Normal, FontWeight.Normal);

    private static readonly Typeface TitleTypeface =
        new(new FontFamily("Bahnschrift, Segoe UI, Microsoft YaHei"), FontStyle.Normal, FontWeight.Bold);

    private static readonly Typeface LabelTypeface =
        new(new FontFamily("Segoe UI, Microsoft YaHei"), FontStyle.Normal, FontWeight.Normal);

    private static readonly Color[] SparkColors =
    [
        Color.Parse("#FFF4C2"), Color.Parse("#FFD166"), Color.Parse("#FF9F43"), Colors.White,
    ];

    private static readonly Color[] EmberColors =
    [
        Color.Parse("#FF7A1A"), Color.Parse("#FF5E3A"), Color.Parse("#FFB347"),
    ];

    private static readonly Color[] SmokeColors =
    [
        Color.Parse("#6E6662"), Color.Parse("#857C77"), Color.Parse("#5A524E"),
    ];

    private static readonly Color[] DebrisColors =
    [
        Color.Parse("#241B18"), Color.Parse("#3B2A22"), Color.Parse("#1A1513"),
    ];

    private enum Kind : byte
    {
        Spark,
        Ember,
        Smoke,
        Debris,
    }

    private struct Particle
    {
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Size;
        public double Life;
        public double MaxLife;
        public Color Color;
        public Kind Kind;
    }

    private readonly List<Particle> _particles = new();
    private readonly Random _random = new();
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _explosionClock = new();
    private readonly Stopwatch _frameClock = new();
    private readonly Stopwatch _superClock = new();

    private double _danger;
    private bool _releasing;
    private bool _exploding;
    private bool _explosionFinished;
    private double _explosionTime;
    private Point _center;
    private double _lastFrame;

    private bool _superEvent;
    private bool _superSkip;
    private TopLevel? _superHost;
    private Bitmap? _superImage;
    private string _superTitle = string.Empty;
    private string _superContinue = string.Empty;

    private Control? _shakeTarget;
    private ITransform? _shakeOriginal;
    private double _tremor;
    private double _shakeLeft;
    private double _shakeTotal;
    private double _shakeAmplitude;

    /// <summary>爆炸演完（屏幕已经压黑）时触发，按钮收到后才真的去重置。</summary>
    public event Action? ExplosionFinished;

    public NukeOverlay()
    {
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        _timer = AmbientTimers.Create(TimeSpan.FromMilliseconds(16));
        _timer.Tick += OnTick;
    }

    /// <summary>把特效层挂到 anchor 所在窗口的最上层；实在找不到宿主时返回 null。</summary>
    public static NukeOverlay? Attach(Visual anchor)
    {
        Panel? host = OverlayLayer.GetOverlayLayer(anchor);
        if (host is null)
        {
            for (Visual? current = anchor; current is not null; current = current.GetVisualParent())
            {
                if (current is Panel panel) host = panel;
            }
        }

        if (host is null) return null;

        var overlay = new NukeOverlay();
        host.Children.Add(overlay);
        return overlay;
    }

    protected override Size MeasureOverride(Size availableSize) => availableSize;

    protected override Size ArrangeOverride(Size finalSize) => finalSize;

    /// <summary>屏幕边缘的红色警示强度 0..1。</summary>
    public void SetDanger(double value)
    {
        _releasing = false;
        _danger = Math.Clamp(value, 0, 1);
        if (_danger > 0) EnsureTimer();
        else InvalidateVisual();
    }

    /// <summary>持续的轻微震屏（按住最后几秒用）。</summary>
    public void SetTremor(double amplitude)
    {
        _tremor = Math.Max(0, amplitude);
        if (_tremor > 0) EnsureTimer();
    }

    /// <summary>从 origin 喷一把火花，intensity 0..1 越高喷得越猛。</summary>
    public void EmitSparks(Point origin, double intensity)
    {
        _releasing = false;
        double power = Math.Clamp(intensity, 0, 1);

        int count = 2 + (int)(power * 4);
        for (int i = 0; i < count; i++)
        {
            if (_particles.Count >= MaxParticles) break;

            double angle = -Math.PI / 2 + (_random.NextDouble() - 0.5) * 2.4;
            double speed = 70 + _random.NextDouble() * (170 + 330 * power);
            double life = 0.3 + _random.NextDouble() * 0.45;
            _particles.Add(new Particle
            {
                X = origin.X,
                Y = origin.Y,
                Vx = Math.Cos(angle) * speed,
                Vy = Math.Sin(angle) * speed,
                Size = 1.6 + _random.NextDouble() * 1.8,
                Life = life,
                MaxLife = life,
                Color = PickColor(Kind.Spark),
                Kind = Kind.Spark,
            });
        }

        if (_random.NextDouble() < 0.2 + power * 0.5 && _particles.Count < MaxParticles)
        {
            double life = 0.9 + _random.NextDouble() * 0.8;
            _particles.Add(new Particle
            {
                X = origin.X,
                Y = origin.Y,
                Vx = (_random.NextDouble() - 0.5) * 60,
                Vy = -40 - _random.NextDouble() * 70,
                Size = 1.6 + _random.NextDouble() * 1.8,
                Life = life,
                MaxLife = life,
                Color = PickColor(Kind.Ember),
                Kind = Kind.Ember,
            });
        }

        EnsureTimer();
    }

    /// <summary>松手：警示淡出，等残余粒子烧完就把自己摘掉。</summary>
    public void Release()
    {
        if (_exploding) return;

        _releasing = true;
        _tremor = 0;
        EnsureTimer();
    }

    public void Shake(double seconds, double amplitude)
    {
        _shakeLeft = seconds;
        _shakeTotal = seconds;
        _shakeAmplitude = amplitude;
        EnsureTimer();
    }

    /// <summary>在 center 处引爆：整屏压黑 + 闪白 + 冲击波 + 火球 + 蘑菇云 + 碎片浓烟。</summary>
    public void Explode(Point center)
    {
        _center = center;
        _exploding = true;
        _explosionFinished = false;
        _explosionTime = 0;
        _danger = 0;
        _releasing = false;
        _tremor = 0;
        _explosionClock.Restart();

        Burst(48, Kind.Spark, 180, 950, 0.45, 1.2, 1.6, 2.2, 0, Math.PI * 2, 16);
        Burst(22, Kind.Ember, 40, 260, 1.2, 2.1, 1.8, 2.4, Math.PI * 0.9, Math.PI * 2.1, 90);
        Burst(16, Kind.Smoke, 20, 120, 1.4, 2.3, 26, 30, Math.PI * 0.8, Math.PI * 2.2, 150);
        Burst(18, Kind.Debris, 240, 900, 0.9, 1.6, 3, 4, Math.PI * 0.85, Math.PI * 2.15, 20);

        // 兜底：万一发射流程没把窗口带走，特效层自己收场，不留一块黑屏。
        DispatcherTimer.RunOnce(Detach, TimeSpan.FromSeconds(ExplosionSeconds + SuperEventSeconds + 4));

        EnsureTimer();
    }

    /// <summary>爆炸演完：压黑全屏并弹出「热核战争」超事件窗口，直到点「再见」或超时才真正收场。</summary>
    private void BeginSuperEvent()
    {
        _superEvent = true;
        _superClock.Restart();
        IsHitTestVisible = true;

        _superTitle = L.T("Settings.About.NukeSuperTitle", "热核战争");
        _superContinue = L.T("Settings.About.NukeSuperContinue", "别了");

        if (TopLevel.GetTopLevel(this) is { } host)
        {
            _superHost = host;
            host.PointerPressed += OnSuperInput;
            host.KeyDown += OnSuperInput;
        }

        try
        {
            using Stream stream = AssetLoader.Open(new Uri(SuperEventImageUri));
            _superImage = new Bitmap(stream);
        }
        catch
        {
            _superImage = null;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (TrySkipSuperEvent()) e.Handled = true;
    }

    private void OnSuperInput(object? sender, RoutedEventArgs e)
    {
        if (TrySkipSuperEvent()) e.Handled = true;
    }

    private bool TrySkipSuperEvent()
    {
        if (!_superEvent || _explosionFinished) return false;
        if (_superClock.Elapsed.TotalSeconds < SuperContinueAfter) return false;

        _superSkip = true;
        return true;
    }

    private void DetachSuperInput()
    {
        if (_superHost is null) return;

        _superHost.PointerPressed -= OnSuperInput;
        _superHost.KeyDown -= OnSuperInput;
        _superHost = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
        RestoreShake();
        DetachSuperInput();
    }

    private void Burst(
        int count,
        Kind kind,
        double speedMin,
        double speedMax,
        double lifeMin,
        double lifeMax,
        double size,
        double sizeSpread,
        double angleMin,
        double angleMax,
        double jitter)
    {
        for (int i = 0; i < count; i++)
        {
            if (_particles.Count >= MaxParticles) return;

            double angle = angleMin + _random.NextDouble() * (angleMax - angleMin);
            double speed = speedMin + _random.NextDouble() * (speedMax - speedMin);
            double life = lifeMin + _random.NextDouble() * (lifeMax - lifeMin);
            _particles.Add(new Particle
            {
                X = _center.X + (_random.NextDouble() - 0.5) * jitter,
                Y = _center.Y + (_random.NextDouble() - 0.5) * jitter,
                Vx = Math.Cos(angle) * speed,
                Vy = Math.Sin(angle) * speed,
                Size = size + _random.NextDouble() * sizeSpread,
                Life = life,
                MaxLife = life,
                Color = PickColor(kind),
                Kind = kind,
            });
        }
    }

    private Color PickColor(Kind kind)
    {
        Color[] palette = kind switch
        {
            Kind.Spark => SparkColors,
            Kind.Ember => EmberColors,
            Kind.Smoke => SmokeColors,
            _ => DebrisColors,
        };

        return palette[_random.Next(palette.Length)];
    }

    private void EnsureTimer()
    {
        if (_timer.IsEnabled) return;

        _frameClock.Restart();
        _lastFrame = 0;
        _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        double now = _frameClock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastFrame, 0, 0.05);
        _lastFrame = now;

        if (_exploding) _explosionTime = _explosionClock.Elapsed.TotalSeconds;

        if (_releasing)
        {
            _danger *= Math.Pow(0.01, dt);
            if (_danger < 0.005) _danger = 0;
        }

        UpdateParticles(dt);
        UpdateShake(dt);
        InvalidateVisual();

        if (_exploding && !_superEvent && _explosionTime >= ExplosionSeconds) BeginSuperEvent();

        if (_superEvent && !_explosionFinished
            && (_superSkip || _superClock.Elapsed.TotalSeconds >= SuperEventSeconds))
        {
            _explosionFinished = true;
            ExplosionFinished?.Invoke();
        }

        if (_releasing && !_exploding && _danger <= 0 && _particles.Count == 0 && _shakeLeft <= 0)
        {
            Detach();
        }
    }

    private void UpdateParticles(double dt)
    {
        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            Particle p = _particles[i];
            p.Life -= dt;
            if (p.Life <= 0)
            {
                _particles.RemoveAt(i);
                continue;
            }

            (double gravity, double drag) = p.Kind switch
            {
                Kind.Spark => (420, 0.985),
                Kind.Ember => (-110, 0.965),
                Kind.Smoke => (-70, 0.95),
                _ => (1150, 0.995),
            };

            double damping = Math.Pow(drag, dt * 60);
            p.Vx *= damping;
            p.Vy = p.Vy * damping + gravity * dt;
            p.X += p.Vx * dt;
            p.Y += p.Vy * dt;
            _particles[i] = p;
        }
    }

    private void UpdateShake(double dt)
    {
        if (_shakeLeft > 0) _shakeLeft = Math.Max(0, _shakeLeft - dt);

        double amplitude = _tremor;
        if (_shakeLeft > 0 && _shakeTotal > 0)
        {
            amplitude = Math.Max(amplitude, _shakeAmplitude * (_shakeLeft / _shakeTotal));
        }

        if (amplitude <= 0.01)
        {
            RestoreShake();
            return;
        }

        if (_shakeTarget is null)
        {
            _shakeTarget = ResolveShakeTarget();
            _shakeOriginal = _shakeTarget?.RenderTransform;
        }

        if (_shakeTarget is null) return;

        _shakeTarget.RenderTransform = new TranslateTransform(
            (_random.NextDouble() - 0.5) * 2 * amplitude,
            (_random.NextDouble() - 0.5) * 2 * amplitude);
    }

    private Control? ResolveShakeTarget()
    {
        if (TopLevel.GetTopLevel(this) is not Window window) return null;
        if (window.Content is Control content) return content;

        Control? topmost = null;
        for (Visual? current = this; current is not null; current = current.GetVisualParent())
        {
            if (current is Control control && current is not TopLevel) topmost = control;
        }

        return topmost;
    }

    private void RestoreShake()
    {
        if (_shakeTarget is not null) _shakeTarget.RenderTransform = _shakeOriginal;
        _shakeTarget = null;
        _shakeOriginal = null;
    }

    private void Detach()
    {
        _timer.Stop();
        RestoreShake();
        DetachSuperInput();
        if (Parent is Panel host) host.Children.Remove(this);
    }

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 0 || height <= 0 || !double.IsFinite(width) || !double.IsFinite(height)) return;

        if (_exploding)
        {
            RenderScrim(context, width, height);
            RenderParticles(context, smoke: true);
            RenderBlast(context, width, height);
        }

        if (_danger > 0.005) RenderDanger(context, width, height);
        RenderParticles(context, smoke: false);
        if (_exploding) RenderFlash(context, width, height);
        if (_superEvent) RenderSuperEvent(context, width, height);
    }

    private void RenderSuperEvent(DrawingContext context, double width, double height)
    {
        double t = _superClock.Elapsed.TotalSeconds;
        double fade = Math.Clamp(t / SuperFadeSeconds, 0, 1);

        context.FillRectangle(
            new SolidColorBrush(Color.FromArgb((byte)(255 * fade), 0, 0, 0)), new Rect(0, 0, width, height));

        double panelWidth = Math.Min(width * 0.62, 780);
        double panelHeight = panelWidth * 0.75;
        double tabWidth = panelWidth * 0.36;
        double tabHeight = panelHeight * 0.095;
        double footerHeight = panelHeight * 0.14;
        const double padding = 6;

        var panel = new Rect(
            (width - panelWidth) / 2, (height - panelHeight + tabHeight) / 2, panelWidth, panelHeight);
        var tab = new Rect(panel.X + (panelWidth - tabWidth) / 2, panel.Y - tabHeight, tabWidth, tabHeight);
        var screen = new Rect(
            panel.X + padding, panel.Y + padding, panelWidth - padding * 2, panelHeight - footerHeight - padding);
        var footer = new Rect(panel.X, panel.Bottom - footerHeight, panelWidth, footerHeight);
        double centerX = panel.X + panelWidth / 2;

        using (context.PushOpacity(fade))
        {
            // 标题页签骑在面板上沿。
            context.FillRectangle(new SolidColorBrush(EasTab), tab);
            context.DrawRectangle(null, new Pen(new SolidColorBrush(EasBorder), 1.5), tab);
            DrawCenteredText(
                context, _superTitle.ToUpperInvariant(), TitleTypeface, tabHeight * 0.3, EasTabText,
                centerX, tab.Y + tabHeight * 0.3, 1);

            context.FillRectangle(new SolidColorBrush(EasPanel), panel);

            using (context.PushClip(screen))
            {
                context.FillRectangle(new SolidColorBrush(EasScreen), screen);
                if (_superImage is { } image) DrawCover(context, image, screen);
                RenderEasScreen(context, screen, t);
            }

            context.FillRectangle(new SolidColorBrush(EasFooter), footer);
            context.DrawRectangle(null, new Pen(new SolidColorBrush(EasBorder), 1.5), panel);

            double buttonAlpha = Math.Clamp((t - SuperContinueAfter) / 0.4, 0, 1);
            if (buttonAlpha <= 0) return;

            double buttonWidth = panelWidth * 0.61;
            double buttonHeight = footerHeight * 0.5;
            var button = new Rect(
                centerX - buttonWidth / 2,
                footer.Y + (footerHeight - buttonHeight) / 2,
                buttonWidth,
                buttonHeight);
            using (context.PushOpacity(buttonAlpha))
            {
                context.FillRectangle(new SolidColorBrush(EasButton), button);
                context.DrawRectangle(null, new Pen(new SolidColorBrush(EasButtonBorder), 2), button);
                DrawCenteredText(
                    context, _superContinue, LabelTypeface, buttonHeight * 0.45, EasInk,
                    centerX, button.Y + buttonHeight * 0.2, 1);
            }
        }
    }

    /// <summary>屏幕里的 EAS 广播文字：逐行出现，带录像带式的横向切片错位和一条噪点横线。</summary>
    private static void RenderEasScreen(DrawingContext context, Rect screen, double t)
    {
        double centerX = screen.X + screen.Width / 2;
        double unit = screen.Height;

        DrawEasLine(context, "EMERGENCY ALERT SYSTEM", unit * 0.085, centerX, screen.Y + unit * 0.10, t, 0.2);
        DrawStaticLine(
            context, new Rect(screen.X + screen.Width * 0.14, screen.Y + unit * 0.37, screen.Width * 0.72, 2), t);
        DrawEasLine(context, "EAN Network", unit * 0.075, centerX, screen.Y + unit * 0.44, t, 0.55);
        DrawEasLine(context, "Issued an", unit * 0.075, centerX, screen.Y + unit * 0.66, t, 0.9);
        DrawEasLine(context, "Emergency Action", unit * 0.085, centerX, screen.Y + unit * 0.78, t, 1.25);
        DrawEasLine(context, "Notification", unit * 0.085, centerX, screen.Y + unit * 0.875, t, 1.45);
    }

    private static void DrawEasLine(
        DrawingContext context, string text, double size, double centerX, double y, double t, double delay)
    {
        if (t < delay) return;

        var formatted = new FormattedText(
            text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, EasTypeface, size,
            new SolidColorBrush(EasInk));
        double x = centerX - formatted.Width / 2;

        // 大部分切片不动，少数切片左右抖一下；每 90ms 换一次错位组合。
        const int bands = 8;
        double bandHeight = formatted.Height / bands;
        int tick = (int)(t / 0.09);
        for (int i = 0; i < bands; i++)
        {
            var clip = new Rect(x - size, y + i * bandHeight, formatted.Width + size * 2, bandHeight + 0.5);
            using (context.PushClip(clip))
            {
                context.DrawText(formatted, new Point(x + GlitchOffset(tick, i) * size * 0.12, y));
            }
        }
    }

    private static void DrawStaticLine(DrawingContext context, Rect area, double t)
    {
        int tick = (int)(t / 0.06);
        var pen = new Pen(new SolidColorBrush(EasInk), area.Height);
        double x = area.X;
        for (int i = 0; x < area.Right; i++)
        {
            uint hash = ((uint)tick * 2654435761u) ^ ((uint)i * 40503u);
            double length = 8 + (hash & 0xFF) / 255.0 * 46;
            if (((hash >> 8) & 0xFF) > 90) context.DrawLine(pen, new Point(x, area.Y), new Point(x + length, area.Y));
            x += length + 6;
        }
    }

    private static double GlitchOffset(int tick, int band)
    {
        uint hash = ((uint)tick * 73856093u) ^ ((uint)band * 19349663u);
        hash ^= hash >> 13;
        hash *= 0x5bd1e995u;
        double unit = (hash & 0xFFFF) / 65535.0;
        return unit < 0.6 ? 0 : (unit - 0.6) / 0.4 * 2 - 1;
    }

    private static void DrawCover(DrawingContext context, Bitmap image, Rect dest)
    {
        double pixelWidth = image.PixelSize.Width;
        double pixelHeight = image.PixelSize.Height;
        if (pixelWidth <= 0 || pixelHeight <= 0) return;

        double scale = Math.Max(dest.Width / pixelWidth, dest.Height / pixelHeight);
        double sourceWidth = dest.Width / scale;
        double sourceHeight = dest.Height / scale;
        var source = new Rect(
            (pixelWidth - sourceWidth) / 2, (pixelHeight - sourceHeight) / 2, sourceWidth, sourceHeight);
        context.DrawImage(image, dest, source);
    }

    private static void DrawCenteredText(
        DrawingContext context, string text, Typeface typeface, double size, Color color,
        double centerX, double y, double alpha)
    {
        if (string.IsNullOrEmpty(text) || alpha <= 0) return;

        var formatted = new FormattedText(
            text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size,
            new SolidColorBrush(color));
        using (context.PushOpacity(alpha))
        {
            context.DrawText(formatted, new Point(centerX - formatted.Width / 2, y));
        }
    }

    private void RenderDanger(DrawingContext context, double width, double height)
    {
        double pulse = 0.72 + 0.28 * Math.Sin(_frameClock.Elapsed.TotalSeconds * 11);
        byte alpha = (byte)(255 * Math.Clamp(_danger, 0, 1) * 0.6 * pulse);
        if (alpha == 0) return;

        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.8, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.8, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.FromArgb(0, 229, 72, 77), 0.42),
                new GradientStop(Color.FromArgb(alpha, 229, 72, 77), 1),
            },
        };

        context.FillRectangle(brush, new Rect(0, 0, width, height));
    }

    private void RenderScrim(DrawingContext context, double width, double height)
    {
        byte scrim = (byte)(255 * 0.86 * Math.Clamp(_explosionTime / 0.08, 0, 1));
        context.FillRectangle(new SolidColorBrush(Color.FromArgb(scrim, 10, 7, 6)), new Rect(0, 0, width, height));
    }

    private void RenderBlast(DrawingContext context, double width, double height)
    {
        double t = _explosionTime;

        double groundY = Math.Min(height - 30, _center.Y + 90);
        Point center = _center;

        // 冲击波
        double wave = t / 0.75;
        if (wave < 1)
        {
            double radius = 30 + 1500 * (1 - Math.Pow(1 - wave, 2));
            var pen = new Pen(
                new SolidColorBrush(Color.FromArgb((byte)(255 * (1 - wave)), 255, 245, 220)),
                2 + 46 * (1 - wave));
            context.DrawEllipse(null, pen, center, radius, radius);
        }

        // 火球
        double fireAlpha = t < 0.45 ? 1 : Math.Clamp(1 - (t - 0.45) / 0.55, 0, 1);
        if (fireAlpha > 0)
        {
            double grow = Math.Clamp(t / 0.5, 0, 1);
            double radius = 36 + 250 * (1 - Math.Pow(1 - grow, 3));
            byte a = (byte)(255 * fireAlpha);
            var fireBrush = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb(a, 255, 255, 245), 0),
                    new GradientStop(Color.FromArgb(a, 255, 226, 150), 0.35),
                    new GradientStop(Color.FromArgb((byte)(a * 0.9), 255, 128, 40), 0.7),
                    new GradientStop(Color.FromArgb(0, 190, 40, 24), 1),
                },
            };
            context.DrawEllipse(fireBrush, null, center, radius, radius);
        }

        // 蘑菇云：火球之后才升起来，所以画在火球上面。
        double cloud = Math.Clamp((t - 0.22) / 0.9, 0, 1);
        if (cloud > 0)
        {
            double rise = 1 - Math.Pow(1 - cloud, 3);
            double stemHeight = Math.Min(330, Math.Max(120, groundY - 70)) * rise;
            double topY = groundY - stemHeight;
            double stemWidth = 44 + 52 * rise;

            var glowBrush = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb((byte)(150 * rise), 255, 150, 60), 0),
                    new GradientStop(Color.FromArgb(0, 190, 60, 24), 1),
                },
            };
            context.DrawEllipse(glowBrush, null, new Point(center.X, groundY), 150 * rise, 46 * rise);

            var stemBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb(240, 92, 64, 48), 0),
                    new GradientStop(Color.FromArgb(225, 62, 45, 38), 0.55),
                    new GradientStop(Color.FromArgb(0, 42, 32, 28), 1),
                },
            };
            context.FillRectangle(stemBrush, new Rect(center.X - stemWidth / 2, topY, stemWidth, stemHeight));

            var capBrush = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.4, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.3, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.64, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.64, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb(250, 255, 226, 150), 0),
                    new GradientStop(Color.FromArgb(245, 236, 120, 44), 0.5),
                    new GradientStop(Color.FromArgb(240, 120, 42, 30), 1),
                },
            };
            context.DrawEllipse(capBrush, null, new Point(center.X, topY), 70 + 150 * rise, 38 + 66 * rise);
        }
    }

    private void RenderFlash(DrawingContext context, double width, double height)
    {
        double alpha = Math.Clamp(1 - _explosionTime / 0.36, 0, 1);
        if (alpha <= 0) return;

        context.FillRectangle(
            new SolidColorBrush(Color.FromArgb((byte)(255 * alpha), 255, 250, 235)),
            new Rect(0, 0, width, height));
    }

    private void RenderParticles(DrawingContext context, bool smoke)
    {
        foreach (Particle p in _particles)
        {
            if ((p.Kind == Kind.Smoke) != smoke) continue;

            double life = Math.Clamp(p.Life / p.MaxLife, 0, 1);

            switch (p.Kind)
            {
                case Kind.Spark:
                {
                    byte alpha = (byte)(255 * Math.Min(1, life * 1.8));
                    var pen = new Pen(Tint(p.Color, alpha), p.Size);
                    context.DrawLine(pen, new Point(p.X, p.Y), new Point(p.X - p.Vx * 0.035, p.Y - p.Vy * 0.035));
                    break;
                }

                case Kind.Ember:
                {
                    byte alpha = (byte)(255 * Math.Min(1, life * 1.4));
                    context.DrawEllipse(Tint(p.Color, alpha), null, new Point(p.X, p.Y), p.Size, p.Size);
                    break;
                }

                case Kind.Smoke:
                {
                    double radius = p.Size * (1 + (1 - life) * 1.6);
                    context.DrawEllipse(Tint(p.Color, (byte)(130 * life)), null, new Point(p.X, p.Y), radius, radius);
                    break;
                }

                default:
                {
                    byte alpha = (byte)(255 * Math.Min(1, life * 2));
                    context.FillRectangle(
                        Tint(p.Color, alpha),
                        new Rect(p.X - p.Size / 2, p.Y - p.Size / 2, p.Size, p.Size));
                    break;
                }
            }
        }
    }

    private static IBrush Tint(Color color, byte alpha) =>
        new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
}
