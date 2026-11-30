using System;
using System.Threading;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using NekoUI.Services;

namespace NekoUI.Controls;

public class NekoExpander : Expander
{
    private Border? _contentBorder;
    private ContentPresenter? _presenter;
    private RotateTransform? _chevron;
    private CancellationTokenSource? _animation;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _contentBorder = e.NameScope.Find<Border>("PART_ContentBorder");
        _presenter = e.NameScope.Find<ContentPresenter>("PART_ContentPresenter");
        if (e.NameScope.Find<IconParkIcon>("PART_Chevron") is { } chevron)
        {
            _chevron = new RotateTransform { Angle = IsExpanded ? 180 : 0 };
            _chevron.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = RotateTransform.AngleProperty,
                    Duration = TimeSpan.FromSeconds(0.3)
                }
            };
            chevron.RenderTransform = _chevron;
        }
        if (_contentBorder is not null && IsExpanded)
        {
            _contentBorder.IsVisible = true;
            _contentBorder.Height = double.NaN;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsExpandedProperty)
        {
            if (_chevron is not null) _chevron.Angle = change.GetNewValue<bool>() ? 180 : 0;
            Animate(change.GetNewValue<bool>());
        }
    }

    private async void Animate(bool expand)
    {
        if (_contentBorder is null || _presenter is null) return;

        // UI 动画总开关关闭时，展开 / 收起直接到位，不播 0.5s 高度动画。
        if (!NekoSwing.Enabled)
        {
            _animation?.Cancel();
            _contentBorder.IsVisible = expand;
            _contentBorder.Height = double.NaN;
            return;
        }

        _animation?.Cancel();
        _animation = new CancellationTokenSource();
        var token = _animation.Token;

        if (expand)
        {
            _contentBorder.IsVisible = true;
            _presenter.Measure(new Size(Math.Max(_contentBorder.Bounds.Width, 1), double.PositiveInfinity));
            var target = _presenter.DesiredSize.Height;
            _contentBorder.Height = 0;
            await RunHeightAnimation(target, token);
            if (!token.IsCancellationRequested) _contentBorder.Height = double.NaN;
        }
        else
        {
            _contentBorder.Height = _contentBorder.Bounds.Height;
            await RunHeightAnimation(0, token);
            if (!token.IsCancellationRequested)
            {
                _contentBorder.IsVisible = false;
                _contentBorder.Height = double.NaN;
            }
        }
    }

    private static Animation CreateHeightAnimation(double target) => new()
    {
        Duration = TimeSpan.FromSeconds(0.5),
        FillMode = FillMode.Forward,
        Children =
        {
            new KeyFrame
            {
                KeyTime = TimeSpan.FromSeconds(0.5),
                KeySpline = new KeySpline(0.22, 1, 0.36, 1),
                Setters = { new Setter(HeightProperty, target) }
            }
        }
    };

    private async System.Threading.Tasks.Task RunHeightAnimation(double target, CancellationToken token)
    {
        try
        {
            await CreateHeightAnimation(target).RunAsync(_contentBorder!, token);
        }
        catch (OperationCanceledException)
        {
        }
    }
}