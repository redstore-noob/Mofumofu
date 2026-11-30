using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using NekoUI.Services;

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
    private int _previousIndex = -1;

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

        // 模板重建时作废还没执行的切页动画（旧层的荡出收尾会随摘树自动结束），并重新铺设初始内容。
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
                int direction = SelectedIndex >= _previousIndex ? 1 : -1;
                _previousIndex = SelectedIndex;
                // 等 SelectedContent / ContentTemplate 更新完再取新内容，避免读到上一项。
                Dispatcher.UIThread.Post(() => BeginContentTransition(generation, direction),
                    DispatcherPriority.Loaded);
            }
            else
            {
                _previousIndex = SelectedIndex;
            }
        }
    }

    private void InitializeContent()
    {
        if (_contentA is null || _contentB is null) return;

        NekoSwing.Reset(_contentA);
        NekoSwing.Reset(_contentB);
        _contentA.Transitions = null;
        _contentA.ContentTemplate = SelectedContentTemplate;
        _contentA.Content = SelectedContent;
        _contentA.IsVisible = SelectedContent is not null;

        _contentB.Transitions = null;
        _contentB.Content = null;
        _contentB.IsVisible = false;

        _activePresenter = _contentA;
        _inactivePresenter = _contentB;
        _previousIndex = SelectedIndex;
        _contentReady = true;
    }

    /// <summary>
    /// 标签内容切换：和侧栏切页同一套带透视的荡入 / 荡出（<see cref="NekoSwing"/>），按标签顺序决定方向——
    /// 往右切时新内容从右侧荡入、旧内容向左荡出，往左切则相反。两页叠在一起交叉过渡，不露空白帧。
    /// 用两个始终存在的 ContentPresenter 交替承载新旧内容，避免重新挂载控件；
    /// 来回快速切换时如果目标内容还在另一层里（荡出还没完），直接复用那一层从当前姿态接力荡回来。
    /// </summary>
    private void BeginContentTransition(int generation, int direction)
    {
        if (generation != _contentGeneration) return;
        if (_contentA is null || _contentB is null) return;

        if (Classes.Contains("strip"))
        {
            // 纯指示器模式：内容区由样式隐藏，只需要保持承载内容正确。
            NekoSwing.Reset(_contentA);
            NekoSwing.Reset(_contentB);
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

            // 目标内容还停留在旧层里：交换两层角色，它从当前姿态接力荡回来。
            incoming = holder;
            outgoing = _activePresenter ?? Other(incoming);
        }
        else
        {
            outgoing = _activePresenter ?? _contentA;
            incoming = ReferenceEquals(outgoing, _contentA) ? _contentB : _contentA;
            // 这一层可能还在荡上一轮的出，先作废并把姿态归位，再换上新内容。
            NekoSwing.Reset(incoming);
            incoming.IsHitTestVisible = true;
            incoming.Content = null;
        }

        if (ReferenceEquals(incoming, outgoing))
        {
            outgoing = Other(incoming);
        }

        incoming.ContentTemplate = SelectedContentTemplate;
        incoming.Content = newContent;
        incoming.IsVisible = true;

        bool hasOutgoing = outgoing.Content is not null;
        outgoing.IsVisible = hasOutgoing;

        _activePresenter = incoming;
        _inactivePresenter = outgoing;

        if (hasOutgoing)
        {
            // 荡出结束后才清掉旧内容。新一切切页总会同时动到两层，这轮回调若被打断就不会触发，
            // 所以不会把已经被重新启用的那一层藏起来。
            NekoSwing.Swap(outgoing, incoming, direction, outgoingHidden: () =>
            {
                if (generation != _contentGeneration) return;
                outgoing.IsVisible = false;
                outgoing.Content = null;
            });
        }
        else
        {
            incoming.ZIndex = 0;
            NekoSwing.In(incoming, direction);
        }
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
            NekoSwing.Reset(_contentA);
            _contentA.Transitions = null;
            _contentA.Content = null;
            _contentA.IsVisible = false;
        }

        if (_contentB is not null)
        {
            NekoSwing.Reset(_contentB);
            _contentB.Transitions = null;
            _contentB.Content = null;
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
