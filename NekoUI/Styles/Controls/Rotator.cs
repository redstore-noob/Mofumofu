using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;

// ReSharper disable ConvertToLambdaExpression

namespace NekoUI.Controls;

public class Rotator : Panel {
    public static readonly DirectProperty<Rotator, double> SpeedProperty =
        AvaloniaProperty.RegisterDirect(nameof(Speed),
            rotator => rotator._speed,
            (Rotator rotator, double v) => {
                // 速度是纯数据属性：模板赋值 / 隐藏状态下也必须立刻生效，是否需要起帧循环交给 RequestAnimationIfNeeded 判断。
                rotator._speed = v;
                rotator.RequestAnimationIfNeeded();
            });

    private readonly RotateTransform _renderTransform;
    private readonly List<Visual> _visibilityWatchers = new();
    private bool _isAnimationActionRunning;
    private bool _hasLastRenderTime;
    private int _animationGeneration;
    private TimeSpan _lastRenderTime = TimeSpan.Zero;
    private double _rotateDegree;
    private double _speed = 0.4;

    static Rotator() {
        IsEffectivelyEnabledProperty.Changed.AddClassHandler<Rotator>((o, _) => o.RequestAnimationIfNeeded());
    }

    public Rotator() {
        RenderTransform = _renderTransform = new RotateTransform();
    }

    public double Speed {
        get => _speed;
        set => SetAndRaise(SpeedProperty, ref _speed, value);
    }

    private void RequestAnimationIfNeeded() {
        if (_isAnimationActionRunning) return;
        if (IsEffectivelyVisible == false || IsEffectivelyEnabled == false || _speed == 0) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;

        _isAnimationActionRunning = true;
        ScheduleFrame(top, _animationGeneration);
    }

    private void ScheduleFrame(TopLevel top, int generation) {
        top.RequestAnimationFrame(renderTime => {
            if (generation != _animationGeneration || !_isAnimationActionRunning) return;
            OnAnimationFrame(renderTime);
        });
    }

    private void StopAnimation() {
        _isAnimationActionRunning = false;
        _hasLastRenderTime = false;
    }

    private void OnAnimationFrame(TimeSpan renderTime) {
        if (IsEffectivelyVisible == false || IsEffectivelyEnabled == false || _speed == 0) {
            StopAnimation();
            return;
        }

        var delta = _hasLastRenderTime ? renderTime - _lastRenderTime : TimeSpan.Zero;
        _rotateDegree += _speed * delta.TotalMilliseconds;

        _lastRenderTime = renderTime;
        _hasLastRenderTime = true;
        _rotateDegree %= 360;
        _renderTransform.Angle = _rotateDegree;

        if (TopLevel.GetTopLevel(this) is not { } top) {
            StopAnimation();
            return;
        }

        ScheduleFrame(top, _animationGeneration);
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        // 自身或任一祖先从隐藏变可见（所在页面 / 页签切换）时重新启动旋转；只在可见性变化时触发，不进入逐帧路径。
        WatchVisibility();
        RequestAnimationIfNeeded();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        // 摘下树后旧 TopLevel 的帧回调不会再续；作废旧代次并清掉运行标记，
        // 否则重新挂载时 RequestAnimationIfNeeded 会以为循环还在跑而永远不重启。
        UnwatchVisibility();
        _animationGeneration++;
        StopAnimation();
        base.OnDetachedFromVisualTree(e);
    }

    private void WatchVisibility() {
        UnwatchVisibility();
        for (Visual? visual = this; visual is not null; visual = visual.GetVisualParent()) {
            visual.PropertyChanged += OnVisualPropertyChanged;
            _visibilityWatchers.Add(visual);
        }
    }

    private void UnwatchVisibility() {
        foreach (var visual in _visibilityWatchers) visual.PropertyChanged -= OnVisualPropertyChanged;
        _visibilityWatchers.Clear();
    }

    private void OnVisualPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e) {
        if (e.Property == Visual.IsVisibleProperty) RequestAnimationIfNeeded();
    }
}
