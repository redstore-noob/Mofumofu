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

public sealed class GradientSpinner : UserControl
{
    private readonly Avalonia.Controls.Shapes.Ellipse _ring;
    private readonly DispatcherTimer _timer;
    private readonly RotateTransform _rotation = new();
    private double _angle;
    private long _lastFrameAt;
    private bool _isAttached;
    private readonly List<IDisposable> _visibilitySubscriptions = new();

    public GradientSpinner()
    {
        Width = 30;
        Height = 30;
        IsHitTestVisible = false;

        _ring = new Avalonia.Controls.Shapes.Ellipse
        {
            StrokeThickness = 3,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = _rotation,
        };

        Content = _ring;
        ApplyBrush();

        _timer = AmbientTimers.Create(TimeSpan.FromMilliseconds(16));
        _timer.Tick += (_, _) =>
        {
            if (!ShouldAnimate)
            {
                _timer.Stop();
                return;
            }

            // 失焦 / 轻量档 / 游戏模式下装饰动画降帧：按策略间隔跳帧，计时器本身不动。
            long now = Environment.TickCount64;
            if (now - _lastFrameAt < UiAnimations.DecorativeFrameMilliseconds) return;
            _lastFrameAt = now;
            Rotate();
        };
        AttachedToVisualTree += (_, _) =>
        {
            _isAttached = true;
            UiAnimations.EnabledChanged += OnAnimationsChanged;
            ApplyBrush();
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

    private bool ShouldAnimate =>
        _isAttached && IsEffectivelyVisible && IsEffectivelyEnabled && UiAnimations.Enabled;

    private void OnAnimationsChanged() => UpdateTimer();

    private void UpdateTimer()
    {
        if (ShouldAnimate) _timer.Start();
        else _timer.Stop();
    }

    private void TrackVisibility()
    {
        ClearVisibilitySubscriptions();

        // IsEffectivelyVisible 没有可订阅的属性通知：父面板隐藏时，子控件自己的 IsVisible 不会变。
        // 因此监听自身到 TopLevel 整条祖先链，隐藏页面里的加载圈才能真正停表。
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

    private void Rotate()
    {
        _angle = (_angle + 7) % 360;
        _rotation.Angle = _angle;
    }

    private void ApplyBrush()
    {
        Color accent = ThemeTokens.Color("NekoAccentBrush");
        Color clear = Color.FromArgb(0, accent.R, accent.G, accent.B);

        _ring.Stroke = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(accent, 0),
                new GradientStop(Color.FromArgb(140, accent.R, accent.G, accent.B), 0.55),
                new GradientStop(clear, 1),
            },
        };
    }
}
