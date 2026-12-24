using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Reactive;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 圣诞贺卡里的飘雪。雪片沿各自的轨迹缓慢落下，窗口失焦或关闭动效时随装饰动画一起停表。
/// </summary>
public sealed class ChristmasSnowfall : Control
{
    private sealed record Flake(double X, double Phase, double Speed, double Drift, double Radius, double Opacity, double Sway);

    private readonly List<IDisposable> _visibilitySubscriptions = [];
    private readonly DispatcherTimer _timer;
    private Flake[] _flakes = [];
    private bool _isAttached;
    private long _lastFrameAt;
    private double _elapsedSeconds;

    public static readonly StyledProperty<int> FlakeCountProperty =
        AvaloniaProperty.Register<ChristmasSnowfall, int>(nameof(FlakeCount), 64);

    public int FlakeCount
    {
        get => GetValue(FlakeCountProperty);
        set => SetValue(FlakeCountProperty, value);
    }

    public ChristmasSnowfall()
    {
        IsHitTestVisible = false;
        BuildFlakes();

        _timer = AmbientTimers.Create(TimeSpan.FromMilliseconds(16));
        _timer.Tick += (_, _) =>
        {
            if (!ShouldAnimate)
            {
                _timer.Stop();
                return;
            }

            long now = Environment.TickCount64;
            if (now - _lastFrameAt < UiAnimations.DecorativeFrameMilliseconds) return;

            // 窗口刚从后台回来时补上少量时间，避免雪片瞬移；正常 60 帧时步长约 16ms。
            double delta = Math.Min(0.05, Math.Max(0, (now - _lastFrameAt) / 1000d));
            _lastFrameAt = now;
            _elapsedSeconds += delta;
            InvalidateVisual();
        };

        AttachedToVisualTree += (_, _) =>
        {
            _isAttached = true;
            UiAnimations.EnabledChanged += OnAnimationsChanged;
            TrackVisibility();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _isAttached = false;
            UiAnimations.EnabledChanged -= OnAnimationsChanged;
            ClearVisibilitySubscriptions();
            _timer.Stop();
        };
    }

    static ChristmasSnowfall()
    {
        AffectsRender<ChristmasSnowfall>(FlakeCountProperty);
    }

    private bool ShouldAnimate =>
        _isAttached && IsEffectivelyVisible && IsEffectivelyEnabled && UiAnimations.Enabled;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FlakeCountProperty)
        {
            BuildFlakes();
            InvalidateVisual();
        }
    }

    private void BuildFlakes()
    {
        int count = Math.Clamp(FlakeCount, 1, 180);
        var random = new Random(1225 + count * 17);
        var flakes = new Flake[count];
        for (int i = 0; i < count; i++)
        {
            flakes[i] = new Flake(
                X: random.NextDouble(),
                Phase: random.NextDouble(),
                Speed: 15 + random.NextDouble() * 29,
                Drift: 8 + random.NextDouble() * 25,
                Radius: 1.1 + random.NextDouble() * 2.3,
                Opacity: 0.38 + random.NextDouble() * 0.54,
                Sway: 0.55 + random.NextDouble() * 1.1);
        }

        _flakes = flakes;
    }

    private void OnAnimationsChanged()
    {
        if (UiAnimations.Enabled) _lastFrameAt = Environment.TickCount64;
        UpdateTimer();
        InvalidateVisual();
    }

    private void UpdateTimer()
    {
        if (ShouldAnimate)
        {
            if (!_timer.IsEnabled) _lastFrameAt = Environment.TickCount64;
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void TrackVisibility()
    {
        ClearVisibilitySubscriptions();

        // IsEffectivelyVisible 不会通知到子控件：沿祖先链监听，贺卡关掉后计时器马上停下来。
        for (Visual? visual = this; visual is not null; visual = visual.GetVisualParent())
        {
            _visibilitySubscriptions.Add(visual.GetObservable(IsVisibleProperty)
                .Subscribe(new AnonymousObserver<bool>(_ => UpdateTimer())));
        }
        _visibilitySubscriptions.Add(this.GetObservable(InputElement.IsEffectivelyEnabledProperty)
            .Subscribe(new AnonymousObserver<bool>(_ => UpdateTimer())));
        UpdateTimer();
    }

    private void ClearVisibilitySubscriptions()
    {
        foreach (IDisposable subscription in _visibilitySubscriptions) subscription.Dispose();
        _visibilitySubscriptions.Clear();
    }

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width < 2 || height < 2 || _flakes.Length == 0) return;

        // 浅色背景上白雪几乎看不见，用偏冷的蓝仍然保持轻盈的雪片轮廓。
        Color color = ThemeManager.IsLight
            ? Color.FromRgb(109, 140, 190)
            : Color.FromRgb(244, 250, 255);
        double travel = height + 36;

        using (context.PushClip(new Rect(0, 0, width, height)))
        {
            foreach (Flake flake in _flakes)
            {
                double y = ((flake.Phase * travel + _elapsedSeconds * flake.Speed) % travel) - 18;
                double x = flake.X * (width + 44) - 22
                    + Math.Sin(_elapsedSeconds * flake.Sway + flake.Phase * Math.PI * 2) * flake.Drift;

                byte alpha = (byte)Math.Clamp(Math.Round(flake.Opacity * 255), 0, 255);
                var brush = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
                double radius = flake.Radius;

                if (radius > 2.7)
                {
                    // 大片的雪用六瓣轮廓，比圆点更有冬天的呼吸感。
                    var pen = new Pen(brush, Math.Max(0.75, radius * 0.34), lineCap: PenLineCap.Round);
                    for (int spoke = 0; spoke < 3; spoke++)
                    {
                        double angle = spoke * Math.PI / 3 + flake.Phase;
                        var delta = new Vector(Math.Cos(angle), Math.Sin(angle)) * radius * 1.18;
                        context.DrawLine(pen, new Point(x - delta.X, y - delta.Y), new Point(x + delta.X, y + delta.Y));
                    }
                }
                else
                {
                    context.DrawEllipse(brush, null, new Point(x, y), radius, radius);
                }
            }
        }
    }
}
