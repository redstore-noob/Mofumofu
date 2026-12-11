using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 关于页的「核弹按钮」：TNO 式方盒线框 —— 近黑底 + 暗蓝刻度线 + 亮蓝描边与四角角标，
/// 必须按住满 <see cref="HoldSeconds"/> 秒才会发射，松开（或指针捕获丢失）立即取消。
/// 按住期间刻度线越滚越快、亮蓝填充从左推满、填充前沿喷火花、屏幕边缘泛红；
/// 最后三秒变成 3-2-1 倒数 + 白蓝警报闪烁 + 越抖越狠；发射后整屏爆炸，演完才真的去重置。
/// </summary>
public sealed class NukeHoldButton : Border
{
    private static readonly IBrush TnoBlue = new SolidColorBrush(Color.Parse("#1AA3FF"));
    private static readonly IBrush TnoBlueDim = new SolidColorBrush(Color.Parse("#123C5C"));
    private static readonly IBrush TnoBlack = new SolidColorBrush(Color.Parse("#050B14"));
    private static readonly IBrush AlarmWhite = new SolidColorBrush(Color.Parse("#FFFFFF"));

    private const double RumbleSeconds = 3;
    private const double StripeSpeed = 26;
    private const double DrainMilliseconds = 180;
    private const double GlyphSize = 38;
    private const double CountdownGlyphSize = 46;

    private readonly HazardStripeControl _stripes;
    private readonly Border _fill;
    private readonly Grid _fillCopy;
    private readonly TextBlock _baseGlyph;
    private readonly TextBlock _fillGlyph;
    private readonly TextBlock _baseHint;
    private readonly TextBlock _fillHint;
    private readonly DispatcherTimer _holdTimer;
    private readonly Stopwatch _stopwatch = new();
    private readonly Random _random = new();

    private DispatcherTimer? _drainTimer;
    private NukeOverlay? _overlay;
    private NukeSound? _sound;
    private bool _holding;
    private bool _launched;
    private bool _launchedSignalled;
    private double _stripeOffset;
    private double _lastElapsed;
    private int _lastBeep = int.MaxValue;

    /// <summary>需要按住多少秒才发射。提示文案里的秒数由本地化键决定，改这里不会改文案。</summary>
    public double HoldSeconds { get; set; } = 10;

    public event Action? Launched;

    public NukeHoldButton()
    {
        CornerRadius = NekoShape.None;
        BorderBrush = TnoBlue;
        BorderThickness = new Thickness(1);
        Cursor = new Cursor(StandardCursorType.Hand);
        ClipToBounds = true;
        Margin = new Thickness(0, 4, 0, 0);
        RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);

        string idleHint = IdleHint();
        (_baseGlyph, _baseHint, Control basePanel) = BuildLabel(TnoBlue, TnoBlack, idleHint);
        (_fillGlyph, _fillHint, Control fillPanel) = BuildLabel(TnoBlack, null, idleHint);

        // 填充层里的文字要和底层同一位置：把拷贝层钉在轨道宽度上，裁剪只靠填充层自己的宽度。
        _fillCopy = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        _fillCopy.Children.Add(fillPanel);

        _fill = new Border
        {
            Background = TnoBlue,
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 0,
            Child = _fillCopy,
        };

        _stripes = new HazardStripeControl
        {
            BaseBrush = TnoBlack,
            StripeBrush = TnoBlueDim,
            StripeWidth = 2,
            Gap = 8,
            Angle = 0,
            CornerRadius = NekoShape.None.TopLeft,
        };

        var track = new Grid { MinHeight = 96, ClipToBounds = true };
        track.Children.Add(_stripes);
        track.Children.Add(basePanel);
        track.Children.Add(_fill);
        track.Children.Add(new TnoFrame { IsHitTestVisible = false });
        Child = track;

        _holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _holdTimer.Tick += OnHoldTick;

        PointerPressed += OnPointerPressed;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += (_, _) => CancelHold();
    }

    private static string IdleHint() =>
        L.T("Settings.About.ResetHoldHint", "按住 10 秒重置 · 松开即取消");

    private static (TextBlock Glyph, TextBlock Hint, Control Panel) BuildLabel(IBrush brush, IBrush? plate, string hintText)
    {
        var glyph = new TextBlock
        {
            Text = "☢",
            FontSize = GlyphSize,
            FontFamily = new FontFamily("Bahnschrift, Segoe UI Symbol, Segoe UI"),
            FontWeight = FontWeight.Bold,
            Foreground = brush,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var hint = new TextBlock
        {
            Text = hintText,
            FontSize = 11,
            FontFamily = new FontFamily("Bahnschrift, Segoe UI, Microsoft YaHei"),
            FontWeight = FontWeight.SemiBold,
            LetterSpacing = 1.6,
            Foreground = brush,
            Opacity = 0.9,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var panel = new StackPanel
        {
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { glyph, hint },
        };
        if (plate is null) return (glyph, hint, panel);

        return (glyph, hint, new Border
        {
            Background = plate,
            BorderBrush = brush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = panel,
        });
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (_launched || _holding || !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        _drainTimer?.Stop();
        _drainTimer = null;

        args.Pointer.Capture(this);
        _holding = true;
        _stopwatch.Restart();
        _lastElapsed = 0;
        _lastBeep = int.MaxValue;
        _fillCopy.Width = Bounds.Width;

        if (_overlay is null || _overlay.Parent is null) _overlay = NukeOverlay.Attach(this);
        _sound = new NukeSound();
        _sound.StartSiren();

        _holdTimer.Start();
        args.Handled = true;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs args)
    {
        CancelHold();
        args.Pointer.Capture(null);
        args.Handled = true;
    }

    private void OnHoldTick(object? sender, EventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is null)
        {
            _holdTimer.Stop();
            _holding = false;
            return;
        }

        double elapsed = _stopwatch.Elapsed.TotalSeconds;
        double delta = Math.Max(0, elapsed - _lastElapsed);
        _lastElapsed = elapsed;
        double progress = Math.Min(1, elapsed / HoldSeconds);
        double remaining = HoldSeconds * (1 - progress);

        _fill.Width = Math.Max(0, Bounds.Width * progress);
        // 条纹越滚越快：进度到头时速度是起步的四倍多。
        _stripeOffset += StripeSpeed * (1 + progress * 3.2) * delta;
        _stripes.Offset = _stripeOffset;
        SetHint(progress >= 1
            ? L.T("Settings.About.ResetHoldDone", "已授权 · 正在重置…")
            : L.T("Settings.About.ResetHoldCountdown", "{0:0.0} 秒", remaining));

        _sound?.SetSiren(progress);

        if (_overlay is not null)
        {
            if (progress < 1 && progress > 0.02
                && this.TranslatePoint(
                    new Point(Bounds.Width * progress, Bounds.Height * (0.15 + _random.NextDouble() * 0.7)),
                    _overlay) is { } origin)
            {
                _overlay.EmitSparks(origin, progress);
            }

            _overlay.SetDanger(progress < 0.5 ? 0 : (progress - 0.5) * 2);
        }

        // 最后三秒：倒数数字 + 红色警报闪烁 + 越抖越狠。
        if (progress < 1 && remaining <= RumbleSeconds)
        {
            int digit = (int)Math.Ceiling(remaining);
            SetGlyph(digit.ToString(), CountdownGlyphSize);

            bool alarmOn = (int)(elapsed * 9) % 2 == 0;
            BorderBrush = alarmOn ? AlarmWhite : TnoBlue;
            _fill.Background = alarmOn ? AlarmWhite : TnoBlue;

            double amplitude = 1.2 + (RumbleSeconds - remaining) * 1.6;
            Rumble(amplitude);
            _overlay?.SetTremor(amplitude * 0.35);

            if (digit != _lastBeep)
            {
                _lastBeep = digit;
                _sound?.Beep();
            }
        }

        if (progress < 1) return;

        Launch();
    }

    private void Launch()
    {
        _holdTimer.Stop();
        _holding = false;
        _launched = true;
        RenderTransform = null;
        BorderBrush = TnoBlue;
        _fill.Background = TnoBlue;
        SetGlyph("☢", GlyphSize);

        _sound?.StopSiren();
        _sound?.Boom();
        _sound = null;

        if (_overlay is not { } overlay)
        {
            DispatcherTimer.RunOnce(SignalLaunched, TimeSpan.FromMilliseconds(260));
            return;
        }

        overlay.SetDanger(0);
        overlay.SetTremor(0);
        overlay.ExplosionFinished += SignalLaunched;
        Point center = this.TranslatePoint(new Point(Bounds.Width / 2, Bounds.Height / 2), overlay)
            ?? new Point(overlay.Bounds.Width / 2, overlay.Bounds.Height / 2);
        overlay.Explode(center);
        overlay.Shake(1.1, 22);
    }

    private void SignalLaunched()
    {
        if (_launchedSignalled) return;

        _launchedSignalled = true;
        Launched?.Invoke();
    }

    private void Rumble(double amplitude)
    {
        RenderTransform = new TransformGroup
        {
            Children =
            {
                new TranslateTransform(
                    (_random.NextDouble() - 0.5) * 2 * amplitude,
                    (_random.NextDouble() - 0.5) * 2 * amplitude),
                new RotateTransform((_random.NextDouble() - 0.5) * amplitude * 0.9),
                new ScaleTransform(1 + amplitude * 0.004, 1 + amplitude * 0.004),
            },
        };
    }

    private void CancelHold()
    {
        if (_launched || !_holding) return;

        _holding = false;
        _holdTimer.Stop();
        _stopwatch.Reset();
        RenderTransform = null;
        BorderBrush = TnoBlue;
        _fill.Background = TnoBlue;
        SetGlyph("☢", GlyphSize);
        SetHint(IdleHint());

        _sound?.Dispose();
        _sound = null;
        _overlay?.Release();
        _overlay = null;

        DrainFill();
    }

    /// <summary>松手后填充条快速泄压回 0，而不是硬砍回去。条纹偏移量保持不动，避免跳帧。</summary>
    private void DrainFill()
    {
        double from = _fill.Width;
        if (from <= 0) return;

        var clock = Stopwatch.StartNew();
        _drainTimer?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _drainTimer = timer;
        timer.Tick += (_, _) =>
        {
            double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / DrainMilliseconds);
            _fill.Width = from * (1 - t);
            if (t < 1) return;

            timer.Stop();
            if (ReferenceEquals(_drainTimer, timer)) _drainTimer = null;
        };
        timer.Start();
    }

    private void SetHint(string text)
    {
        _baseHint.Text = text;
        _fillHint.Text = text;
    }

    private void SetGlyph(string text, double size)
    {
        if (_baseGlyph.Text != text) _baseGlyph.Text = text;
        if (_fillGlyph.Text != text) _fillGlyph.Text = text;
        if (Math.Abs(_baseGlyph.FontSize - size) > 0.01) _baseGlyph.FontSize = size;
        if (Math.Abs(_fillGlyph.FontSize - size) > 0.01) _fillGlyph.FontSize = size;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _holdTimer.Stop();
        _drainTimer?.Stop();
        _sound?.Dispose();
        _sound = null;
        if (!_launched)
        {
            _overlay?.Release();
            _overlay = null;
        }

        _holding = false;
    }

    /// <summary>TNO 式双层线框：内嵌一圈暗蓝细线，四角再压白色角标。</summary>
    private sealed class TnoFrame : Control
    {
        private const double Inset = 4.5;
        private const double Arm = 16;

        public override void Render(DrawingContext context)
        {
            double width = Bounds.Width;
            double height = Bounds.Height;
            if (width < Inset * 2 + Arm || height < Inset * 2 + Arm) return;

            double left = Inset;
            double top = Inset;
            double right = width - Inset;
            double bottom = height - Inset;
            context.DrawRectangle(null, new Pen(TnoBlueDim, 1), new Rect(left, top, right - left, bottom - top));

            var pen = new Pen(AlarmWhite, 1);
            (double X, double Y, double Dx, double Dy)[] corners =
            [
                (left, top, 1, 1),
                (right, top, -1, 1),
                (left, bottom, 1, -1),
                (right, bottom, -1, -1),
            ];
            foreach ((double x, double y, double dx, double dy) in corners)
            {
                context.DrawLine(pen, new Point(x, y), new Point(x + dx * Arm, y));
                context.DrawLine(pen, new Point(x, y), new Point(x, y + dy * Arm));
            }
        }
    }
}
