using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;

namespace NekoUI.Controls;

public class NekoTabControl : TabControl
{
    private Border? _indicator;
    private Panel? _stripPanel;
    private ContentPresenter? _contentA;
    private ContentPresenter? _contentB;
    private ContentPresenter? _activePresenter;
    private ContentPresenter? _inactivePresenter;
    private int _contentGeneration;
    private bool _contentReady;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _indicator = e.NameScope.Find<Border>("PART_Indicator");
        _stripPanel = e.NameScope.Find<Panel>("PART_StripPanel");
        _contentA = e.NameScope.Find<ContentPresenter>("PART_SelectedContentPresenter");
        _contentB = e.NameScope.Find<ContentPresenter>("PART_OldContentPresenter");

        if (_indicator is not null)
        {
            _indicator.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = WidthProperty,
                    Duration = TimeSpan.FromSeconds(0.25),
                    Easing = new CubicEaseOut()
                },
                new ThicknessTransition
                {
                    Property = MarginProperty,
                    Duration = TimeSpan.FromSeconds(0.25),
                    Easing = new CubicEaseOut()
                }
            };
        }

        // 模板可能因换主题重建，先退订再订阅，避免重复挂同一个 handler
        LayoutUpdated -= OnLayoutUpdated;
        LayoutUpdated += OnLayoutUpdated;
        UpdateIndicator();

        // 模板重建时取消上一轮的收尾计时器，并重新铺设初始内容。
        int generation = ++_contentGeneration;
        _contentReady = false;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _contentGeneration) return;
            InitializeContent();
        }, DispatcherPriority.Loaded);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SelectedIndexProperty)
        {
            UpdateIndicator();
            if (_contentReady)
            {
                int generation = ++_contentGeneration;
                // 等 SelectedContent / ContentTemplate 更新完再取新内容，避免读到上一项。
                Dispatcher.UIThread.Post(() => BeginContentTransition(generation),
                    DispatcherPriority.Loaded);
            }
        }
    }

    private void InitializeContent()
    {
        if (_contentA is null || _contentB is null) return;

        _contentA.Transitions = null;
        _contentA.ContentTemplate = SelectedContentTemplate;
        _contentA.Content = SelectedContent;
        _contentA.Opacity = 1;
        _contentA.RenderTransform = TransformOperations.Parse("none");
        _contentA.IsVisible = SelectedContent is not null;

        _contentB.Transitions = null;
        _contentB.Content = null;
        _contentB.Opacity = 0;
        _contentB.RenderTransform = TransformOperations.Parse("none");
        _contentB.IsVisible = false;

        _activePresenter = _contentA;
        _inactivePresenter = _contentB;
        _contentReady = true;
    }

    /// <summary>
    /// 标签内容切换遵循 MD3 fade through：旧内容 90ms 淡出（emphasized accelerate），
    /// 新内容 210ms 从 92% 缩放淡入（emphasized decelerate）。
    /// 用两个始终存在的 ContentPresenter 交替承载新旧内容，避免重新挂载控件；
    /// 来回快速切换时如果目标内容还在另一层里，直接复用那一层反向播放。
    /// </summary>
    private void BeginContentTransition(int generation)
    {
        if (generation != _contentGeneration) return;
        if (_contentA is null || _contentB is null) return;

        if (Classes.Contains("strip"))
        {
            // 纯指示器模式：内容区由样式隐藏，只需要保持承载内容正确。
            _contentA.Transitions = null;
            _contentA.ContentTemplate = SelectedContentTemplate;
            _contentA.Content = SelectedContent;
            _contentB.Content = null;
            _contentB.IsVisible = false;
            _activePresenter = _contentA;
            _inactivePresenter = _contentB;
            return;
        }

        object? newContent = SelectedContent;
        if (newContent is null)
        {
            HideAllContent();
            return;
        }

        ContentPresenter? holder = FindPresenter(newContent);
        ContentPresenter incoming;
        ContentPresenter outgoing;

        if (holder is not null)
        {
            if (ReferenceEquals(holder, _activePresenter))
            {
                // 内容没变（或程序重设了同一项），不播放动画。
                holder.ContentTemplate = SelectedContentTemplate;
                return;
            }

            // 目标内容还停留在旧层里：交换两层角色，反向交叉淡入。
            incoming = holder;
            outgoing = _activePresenter ?? Other(incoming);
        }
        else
        {
            outgoing = _activePresenter ?? _contentA;
            incoming = ReferenceEquals(outgoing, _contentA) ? _contentB : _contentA;
            incoming.Transitions = null;
            incoming.Content = null;
        }

        if (ReferenceEquals(incoming, outgoing))
        {
            outgoing = Other(incoming);
        }

        incoming.ContentTemplate = SelectedContentTemplate;
        incoming.Content = newContent;
        incoming.IsVisible = true;
        incoming.Opacity = 0;
        incoming.RenderTransformOrigin = RelativePoint.Center;
        incoming.RenderTransform = TransformOperations.Parse("scale(0.92)");
        incoming.ZIndex = 2;

        bool hasOutgoing = outgoing.Content is not null;
        outgoing.IsVisible = hasOutgoing;
        outgoing.Transitions = null;
        outgoing.Opacity = hasOutgoing ? 1 : 0;
        outgoing.RenderTransform = TransformOperations.Parse("none");
        outgoing.ZIndex = 1;

        _activePresenter = incoming;
        _inactivePresenter = outgoing;

        Easing decelerate = new SplineEasing(new KeySpline(0.05, 0.7, 0.1, 1));
        Easing accelerate = new SplineEasing(new KeySpline(0.3, 0, 0.8, 0.15));

        incoming.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(210),
                Easing = decelerate,
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(210),
                Easing = decelerate,
            },
        };

        outgoing.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(90),
                Easing = accelerate,
            },
        };

        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _contentGeneration) return;
            incoming.Opacity = 1;
            incoming.RenderTransform = TransformOperations.Parse("scale(1)");
            outgoing.Opacity = 0;
        }, DispatcherPriority.Render);

        DispatcherTimer.RunOnce(() =>
        {
            if (generation != _contentGeneration) return;

            incoming.Transitions = null;
            incoming.Opacity = 1;
            incoming.RenderTransform = TransformOperations.Parse("none");

            outgoing.Transitions = null;
            outgoing.Opacity = 0;
            outgoing.IsVisible = false;
            outgoing.Content = null;
        }, TimeSpan.FromMilliseconds(240));
    }

    private ContentPresenter? FindPresenter(object content)
    {
        if (_contentA is not null && SameContent(_contentA.Content, content)) return _contentA;
        if (_contentB is not null && SameContent(_contentB.Content, content)) return _contentB;
        return null;
    }

    private ContentPresenter Other(ContentPresenter presenter) =>
        ReferenceEquals(presenter, _contentA) ? _contentB! : _contentA!;

    private static bool SameContent(object? left, object? right) =>
        ReferenceEquals(left, right) || (left is not null && left.Equals(right));

    private void HideAllContent()
    {
        if (_contentA is not null)
        {
            _contentA.Transitions = null;
            _contentA.Content = null;
            _contentA.Opacity = 0;
            _contentA.IsVisible = false;
        }

        if (_contentB is not null)
        {
            _contentB.Transitions = null;
            _contentB.Content = null;
            _contentB.Opacity = 0;
            _contentB.IsVisible = false;
        }

        _activePresenter = null;
        _inactivePresenter = null;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => UpdateIndicator();

    private void UpdateIndicator()
    {
        if (_indicator is null || _stripPanel is null) return;

        if (SelectedIndex < 0)
        {
            _indicator.Width = 0;
            return;
        }

        var container = ContainerFromIndex(SelectedIndex);
        if (container is null) return;
        var point = container.TranslatePoint(new Point(0, 0), _stripPanel);
        if (point is null) return;

        var width = container.Bounds.Width;
        if (Math.Abs(_indicator.Width - width) > 0.5) _indicator.Width = width;
        var margin = new Thickness(point.Value.X, 0, 0, 0);
        if (_indicator.Margin != margin) _indicator.Margin = margin;
    }
}
