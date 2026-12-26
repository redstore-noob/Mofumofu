using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NekoUI.Services;

namespace NekoUI.Controls;

[PseudoClasses(":pane-open", ":pane-collapsed")]
public class NekoSideView : TabControl
{
    public static readonly StyledProperty<bool> ShowContentProperty =
        AvaloniaProperty.Register<NekoSideView, bool>(nameof(ShowContent), true);

    public bool ShowContent
    {
        get => GetValue(ShowContentProperty);
        set => SetValue(ShowContentProperty, value);
    }

    public static readonly StyledProperty<bool> IsPaneOpenProperty =
        AvaloniaProperty.Register<NekoSideView, bool>(
            nameof(IsPaneOpen), true, defaultBindingMode: BindingMode.TwoWay);

    /// <summary>侧栏是展开成带文字的完整导航，还是收成只留图标的紧凑轨道。</summary>
    public bool IsPaneOpen
    {
        get => GetValue(IsPaneOpenProperty);
        set => SetValue(IsPaneOpenProperty, value);
    }

    public static readonly StyledProperty<double> ExpandedWidthProperty =
        AvaloniaProperty.Register<NekoSideView, double>(nameof(ExpandedWidth), 236d);

    /// <summary>展开时导航栏的宽度。</summary>
    public double ExpandedWidth
    {
        get => GetValue(ExpandedWidthProperty);
        set => SetValue(ExpandedWidthProperty, value);
    }

    public static readonly StyledProperty<double> CollapsedWidthProperty =
        AvaloniaProperty.Register<NekoSideView, double>(nameof(CollapsedWidth), 56d);

    /// <summary>收起时导航栏的宽度；56 刚好容纳展开按钮与居中图标。</summary>
    public double CollapsedWidth
    {
        get => GetValue(CollapsedWidthProperty);
        set => SetValue(CollapsedWidthProperty, value);
    }

    public static readonly StyledProperty<string> CollapseHintProperty =
        AvaloniaProperty.Register<NekoSideView, string>(
            nameof(CollapseHint), "Collapse sidebar");

    /// <summary>展开状态下收起按钮的提示文字，宿主可绑定到本地化资源。</summary>
    public string CollapseHint
    {
        get => GetValue(CollapseHintProperty);
        set => SetValue(CollapseHintProperty, value);
    }

    public static readonly StyledProperty<string> ExpandHintProperty =
        AvaloniaProperty.Register<NekoSideView, string>(
            nameof(ExpandHint), "Expand sidebar");

    /// <summary>收起状态下展开按钮的提示文字，宿主可绑定到本地化资源。</summary>
    public string ExpandHint
    {
        get => GetValue(ExpandHintProperty);
        set => SetValue(ExpandHintProperty, value);
    }

    public static readonly StyledProperty<double> PaneWidthProperty =
        AvaloniaProperty.Register<NekoSideView, double>(nameof(PaneWidth), 236d);

    /// <summary>
    /// 当前侧栏宽度。列宽跟着它走，动画也挂在这个双精度属性上。
    /// 对外只读：宿主把详情浮层之类的覆盖物对齐到内容区时，用它当左边界。
    /// </summary>
    public double PaneWidth
    {
        get => GetValue(PaneWidthProperty);
        private set => SetValue(PaneWidthProperty, value);
    }

    public static readonly StyledProperty<object?> FooterProperty =
        AvaloniaProperty.Register<NekoSideView, object?>(nameof(Footer));

    public object? Footer
    {
        get => GetValue(FooterProperty);
        set => SetValue(FooterProperty, value);
    }

    private Grid? _rootGrid;
    private Grid? _contentHost;
    private ContentPresenter? _contentA;
    private ContentPresenter? _contentB;
    private ContentPresenter? _activePresenter;
    private ContentPresenter? _inactivePresenter;
    private Control? _navHost;
    private ToggleButton? _paneToggle;

    /// <summary>只包含侧栏宽度这一项的过渡；收起 / 展开时由它逐帧推进列宽。</summary>
    private Transitions? _paneTransitions;

    /// <summary>切页动画的代次：模板重建或新一次切页都会让它前进，旧回调据此作废。</summary>
    private int _contentGeneration;

    private bool _contentReady;
    private int _previousIndex = -1;

    /// <summary>正在把选中项从禁用项纠正回可用项；避免纠正过程中再次触发禁用校验。</summary>
    private bool _enforcingEnabledSelection;

    /// <summary>左缘的细指示条。</summary>
    private Border? _selectionIndicator;

    /// <summary>选中项外面那一圈描边。</summary>
    private Border? _selectionRing;

    private Transitions? _indicatorTransitions;
    private Transitions? _ringTransitions;

    /// <summary>指示条是否已经落过位。首次落位要关掉过渡，否则会从左上角滑过来。</summary>
    private bool _indicatorPlaced;

    /// <summary>指示条高度，必须和模板里 PART_SelectionIndicator 的 Height 一致。</summary>
    private const double IndicatorHeight = 18;

    /// <summary>选中项是不是刚换过。只有换过才值得播「就地点亮」那套过渡；纯几何变化只挪位置。</summary>
    private bool _indicatorNeedsLightUp;

    /// <summary>上一次应用的布局形态。形态没变就不重设列定义，省下一轮白跑的测量。</summary>
    private bool? _layoutShowsContent;

    // 落位 / 点亮用的变换都是定值，解析一次复用，不在每帧的路径上反复分配。
    private static readonly TransformOperations RingResting = TransformOperations.Parse("scale(1)");
    private static readonly TransformOperations RingEnter = TransformOperations.Parse("scale(0.97)");
    private static readonly TransformOperations BarResting = TransformOperations.Parse("scaleY(1)");
    private static readonly TransformOperations BarEnter = TransformOperations.Parse("scaleY(0.35)");

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        ContentPresenter? previousContentA = _contentA;
        ContentPresenter? previousContentB = _contentB;
        _rootGrid = e.NameScope.Find<Grid>("PART_RootGrid");
        _contentHost = e.NameScope.Find<Grid>("PART_ContentHost");
        _contentA = e.NameScope.Find<ContentPresenter>("PART_SelectedContentPresenter");
        _contentB = e.NameScope.Find<ContentPresenter>("PART_OldContentPresenter");
        // 模板重建（深浅翻转 / 显式主题重求值）会换一批 ContentPresenter；旧模板的呈现器
        // 仍持有旧内容作为视觉子级，直接让新呈现器接管会因「已有视觉父级」抛异常。先摘掉旧内容。
        if (previousContentA is not null && !ReferenceEquals(previousContentA, _contentA))
        {
            previousContentA.ContentTemplate = null;
            previousContentA.Content = null;
        }
        if (previousContentB is not null && !ReferenceEquals(previousContentB, _contentB))
        {
            previousContentB.ContentTemplate = null;
            previousContentB.Content = null;
        }
        _activePresenter = null;
        _inactivePresenter = null;
        _navHost = e.NameScope.Find<Control>("PART_NavHost");
        _selectionIndicator = e.NameScope.Find<Border>("PART_SelectionIndicator");
        _selectionRing = e.NameScope.Find<Border>("PART_SelectionRing");
        _paneToggle = e.NameScope.Find<ToggleButton>("PART_PaneToggle");

        // 模板重建后先把宽度直接摆到终态，再重建过渡，避免新模板从旧宽度动画过来。
        _paneTransitions = new Transitions
        {
            new DoubleTransition
            {
                Property = PaneWidthProperty,
                Duration = TimeSpan.FromMilliseconds(200),
                Easing = new CubicEaseOut(),
            },
        };
        UpdatePaneState();
        SetPaneWidth(animate: false);

        // 模板重建换了一批部件，布局形态与点灯状态都要重新来一次。
        // 先标记内容未就绪，避免 ApplyLayout 在新呈现器上同步重铺内容（旧的尚未摘完）。
        _contentReady = false;
        _layoutShowsContent = null;
        _indicatorNeedsLightUp = false;
        ApplyLayout();

        // 模板可能因换主题重建，先退订再订阅，避免重复挂同一个 handler
        LayoutUpdated -= OnLayoutUpdated;
        LayoutUpdated += OnLayoutUpdated;
        _indicatorPlaced = false;

        // 侧栏的选中态不学标签页那样「沿着导航滑过去」：位置直接落到新的一项，
        // 再用淡入 + 轻微放大点亮它。位置不参与过渡，指示条就不会在两个导航项之间横跳，
        // 和 NekoTabControl 的横向滑动指示条形成明确区分。
        _indicatorTransitions = new Transitions
        {
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(140),
                Easing = new CubicEaseOut(),
            },
            new TransformOperationsTransition
            {
                Property = RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(220),
                Easing = new CubicEaseOut(),
            },
        };

        _ringTransitions = new Transitions
        {
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(170),
                Easing = new CubicEaseOut(),
            },
            new TransformOperationsTransition
            {
                Property = RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(240),
                Easing = new CubicEaseOut(),
            },
        };

        UpdateSelectionIndicator();

        // 模板重建时作废还没执行的切页动画，并重新铺设初始内容（不带动画）。
        // 同步重挂避免内容在逻辑树已挂载、视觉树尚未接好的空窗期被解析隐式主题。
        _contentGeneration++;
        _contentReady = false;
        InitializeContent();
        // 模板重建时新模板的导航项容器可能先于样式继承链接好就被加入逻辑树，Avalonia 会在那一刻
        // 对子控件重求值隐式主题并因查不到资源缓存 InvalidTheme（例如 ToggleSwitch 拿到缺少
        // PART_MovingKnobs 的兜底模板，随后测量崩溃）。此时新模板已完整挂载，对内容子树补一次
        // 求值即可把被误判为无效的主题恢复回来。
        ImplicitThemeRefresh.RefreshTree(this, includeRoot: false);
    }

    /// <summary>方向键 / Home / End 在可用项之间移动，跳过被禁用的导航项。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        int targetIndex;
        switch (e.Key)
        {
            case Key.Up:
            case Key.Left:
            case Key.PageUp:
                targetIndex = FindEnabledIndex(SelectedIndex - 1, -1);
                break;
            case Key.Down:
            case Key.Right:
            case Key.PageDown:
                targetIndex = FindEnabledIndex(SelectedIndex + 1, 1);
                break;
            case Key.Home:
                targetIndex = FindEnabledIndex(0, 1);
                break;
            case Key.End:
                targetIndex = FindEnabledIndex(ItemCount - 1, -1);
                break;
            default:
                base.OnKeyDown(e);
                return;
        }

        e.Handled = true;
        if (targetIndex < 0 || targetIndex == SelectedIndex) return;

        SelectedIndex = targetIndex;
        if (IsKeyboardFocusWithin && ContainerFromIndex(targetIndex) is InputElement container)
        {
            container.Focus();
        }
    }

    /// <summary>某个导航项的 IsEnabled 变化后由 NekoSideViewItem 通知：选中项被禁用时立刻回退到可用项。</summary>
    internal void NotifyItemEnabledChanged()
    {
        if (_enforcingEnabledSelection) return;
        int index = SelectedIndex;
        if (index < 0 || index >= ItemCount || !IsItemDisabled(index)) return;

        _enforcingEnabledSelection = true;
        try
        {
            SelectedIndex = FindEnabledIndex(0, 1);
        }
        finally
        {
            _enforcingEnabledSelection = false;
        }
    }

    /// <summary>直接挂载的导航项被禁用（IsEnabled=false）时视为不可选；数据项或可用项返回 false。</summary>
    private bool IsItemDisabled(int index)
        => index >= 0 && index < ItemCount && Items[index] is InputElement { IsEnabled: false };

    /// <summary>从 start 起按 step 方向找第一个可用项；找不到返回 -1。</summary>
    private int FindEnabledIndex(int start, int step)
    {
        if (step == 0) return -1;
        for (int i = start; i >= 0 && i < ItemCount; i += step)
        {
            if (!IsItemDisabled(i)) return i;
        }
        return -1;
    }

    /// <summary>被拒绝的选中请求应该回到哪里：上一个仍然可用的选中项，没有就取第一个可用项。</summary>
    private int ResolveFallbackIndex(int oldIndex)
    {
        if (oldIndex >= 0 && oldIndex < ItemCount && !IsItemDisabled(oldIndex)) return oldIndex;
        return FindEnabledIndex(0, 1);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        // 禁用项不能被选中：不管选中请求来自键盘、指针还是代码，都退回上一个可用项（没有就找第一个可用项）。
        // 必须赶在基类广播选中变化之前纠正，否则宿主会收到一次指向禁用项的假选中事件。
        if (!_enforcingEnabledSelection &&
            change.Property == SelectedIndexProperty &&
            change.NewValue is int requestedIndex &&
            IsItemDisabled(requestedIndex))
        {
            int fallbackIndex = ResolveFallbackIndex(change.OldValue is int oldIndex ? oldIndex : -1);
            _enforcingEnabledSelection = true;
            try
            {
                SelectedIndex = fallbackIndex;
            }
            finally
            {
                _enforcingEnabledSelection = false;
            }
            return;
        }

        base.OnPropertyChanged(change);
        if (change.Property == IsPaneOpenProperty)
        {
            UpdatePaneState();
            SetPaneWidth(animate: true);
        }
        else if (change.Property == PaneWidthProperty)
        {
            SyncPaneColumn();
        }
        else if (change.Property == ExpandedWidthProperty || change.Property == CollapsedWidthProperty)
        {
            SetPaneWidth(animate: false);
        }
        else if (change.Property == CollapseHintProperty || change.Property == ExpandHintProperty)
        {
            UpdatePaneState();
        }

        if (change.Property == ShowContentProperty) ApplyLayout();
        if (change.Property == SelectedIndexProperty)
        {
            // 选中项换了才值一次「就地点亮」；后面布局跟进时只挪位置，不再重复播。
            _indicatorNeedsLightUp = true;
            UpdateSelectionIndicator();
            // 导航模式下内容区本来就不可见，不为它挂内容、也不播交叉推页。
            if (_contentReady && ShowContent)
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
        else if (change.Property == SelectedContentProperty && _contentReady && ShowContent)
        {
            // 选中项没变但内容被外部换掉了（比如页面是选中之后才懒构建的）：
            // 同样走一次交叉推页，内容没变时 BeginContentTransition 自己会短路。
            int generation = ++_contentGeneration;
            Dispatcher.UIThread.Post(() => BeginContentTransition(generation, 1), DispatcherPriority.Loaded);
        }
        else if (change.Property == SelectedContentTemplateProperty && _contentReady && ShowContent &&
                 _activePresenter is not null)
        {
            _activePresenter.ContentTemplate = SelectedContentTemplate;
        }
    }

    private void ApplyLayout()
    {
        if (_rootGrid is null || _contentHost is null) return;
        _contentHost.IsVisible = ShowContent;

        // 形态没变就不重铺内容：整体替换 ColumnDefinitions 会让整块面板重新测量一次。
        if (_layoutShowsContent == ShowContent) return;
        _layoutShowsContent = ShowContent;

        // 导航模式只保留侧栏这一列；直接改第二列的宽度，避免重建整个 ColumnDefinitions。
        if (_rootGrid.ColumnDefinitions.Count > 1)
        {
            _rootGrid.ColumnDefinitions[1].Width = ShowContent
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
        }

        if (!ShowContent)
        {
            // 导航模式的内容区永远看不见：把那棵内容树摘掉，省下建树与后续的交叉推页。
            HideAllContent();
        }
        else if (_contentReady)
        {
            InitializeContent();
        }
    }

    /// <summary>
    /// 更新侧栏状态类与按钮提示。状态类由主题里的紧凑项样式消费，
    /// 按钮提示在展开 / 收起之间切换。
    /// </summary>
    private void UpdatePaneState()
    {
        bool open = IsPaneOpen;
        PseudoClasses.Set(":pane-open", open);
        PseudoClasses.Set(":pane-collapsed", !open);

        if (_paneToggle is null) return;

        string hint = open ? CollapseHint : ExpandHint;
        ToolTip.SetTip(_paneToggle, hint);
        AutomationProperties.SetName(_paneToggle, hint);
    }

    /// <summary>
    /// 设置侧栏目标宽度。动画开启时通过挂在本控件上的 PaneWidth 过渡逐帧推进列宽；
    /// 关闭动画或由模板 / 属性强制改宽时直接落位。
    /// </summary>
    private void SetPaneWidth(bool animate)
    {
        // 模板还没应用时也要更新 PaneWidth：宿主可能已经把浮层位置绑定到它上面。
        // 列宽与过渡依赖模板部件，SyncPaneColumn 内部会自行判断 _rootGrid 是否就绪。
        Transitions = animate && NekoSwing.Enabled ? _paneTransitions : null;
        PaneWidth = TargetPaneWidth();
        SyncPaneColumn();
    }

    private double TargetPaneWidth()
    {
        double width = IsPaneOpen ? ExpandedWidth : CollapsedWidth;
        return double.IsFinite(width) ? Math.Max(0, width) : 0;
    }

    private void SyncPaneColumn()
    {
        if (_rootGrid is null || _rootGrid.ColumnDefinitions.Count == 0) return;
        _rootGrid.ColumnDefinitions[0].Width = new GridLength(PaneWidth);
    }

    private void InitializeContent()
    {
        if (_contentA is null || _contentB is null) return;

        _contentReady = true;
        _previousIndex = SelectedIndex;

        if (!ShowContent)
        {
            // 导航模式：内容区不可见，不铺设内容，自然也没有切页动画可播。
            HideAllContent();
            return;
        }

        NekoPush.Reset(_contentA);
        NekoPush.Reset(_contentB);
        _contentA.Transitions = null;
        _contentA.ContentTemplate = SelectedContentTemplate;
        _contentA.Content = SelectedContent;
        _contentA.IsVisible = SelectedContent is not null;

        _contentB.Transitions = null;
        _contentB.Content = null;
        _contentB.IsVisible = false;

        _activePresenter = _contentA;
        _inactivePresenter = _contentB;
    }

    /// <summary>
    /// 侧栏切页：新内容顺着导航方向推入、旧内容被同一方向推走，两层叠在一起交叉过渡，不露空白帧。
    /// 用两个始终存在的 ContentPresenter 交替承载新旧内容，避免重新挂载控件；
    /// 来回快速切换时如果目标内容还在另一层里（漂出还没完），直接复用那一层从当前姿态接力漂回来。
    /// </summary>
    private void BeginContentTransition(int generation, int direction)
    {
        if (generation != _contentGeneration) return;
        if (_contentA is null || _contentB is null) return;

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

            // 目标内容还停留在旧层里：交换两层角色，它从当前姿态接力推回来。
            incoming = holder;
            outgoing = _activePresenter ?? Other(incoming);
        }
        else
        {
            outgoing = _activePresenter ?? _contentA;
            incoming = ReferenceEquals(outgoing, _contentA) ? _contentB : _contentA;
            // 这一层可能还在推上一轮的出，先作废并把姿态归位，再换上新内容。
            NekoPush.Reset(incoming);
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
            // 推走结束后才清掉旧内容。新一次切页总会同时动到两层，这轮回调若被打断就不会触发，
            // 所以不会把已经被重新启用的那一层藏起来。
            if (!IsEffectivelyVisible)
            {
                // 整页都看不见（宿主页面已停用）时不播动画：看不见的过渡只会白跑帧循环。
                outgoing.IsVisible = false;
                outgoing.Content = null;
                NekoPush.Reset(incoming);
            }
            else
            {
                NekoPush.Swap(outgoing, incoming, direction, outgoingHidden: () =>
                {
                    if (generation != _contentGeneration) return;
                    outgoing.IsVisible = false;
                    outgoing.Content = null;
                });
            }
        }
        else
        {
            incoming.ZIndex = 0;
            if (IsEffectivelyVisible) NekoPush.In(incoming, direction);
            else NekoPush.Reset(incoming);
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
        foreach (ContentPresenter? presenter in new[] { _contentA, _contentB })
        {
            if (presenter is null) continue;
            NekoPush.Reset(presenter);
            presenter.Transitions = null;
            presenter.Content = null;
            presenter.IsVisible = false;
        }

        _activePresenter = null;
        _inactivePresenter = null;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        // 多页常驻时隐藏页面里的侧栏也会收到整窗的布局通知，看不见就不必算位置。
        if (!IsEffectivelyVisible) return;
        UpdateSelectionIndicator();
    }

    /// <summary>
    /// 把选中边框圈和左缘指示条就位到当前选中项上。位置 / 尺寸直接落位（过渡只覆盖透明度与变换），
    /// 所以点击切换时两者是在原地淡入点亮，而不是沿着导航滑过去；首次落位与纯几何变化都不播动画。
    /// 每轮布局都会调用，因此这里按「几何变了才写、选中项变了才点亮」分成两档，避免无谓的失效与回调。
    /// </summary>
    private void UpdateSelectionIndicator()
    {
        if (_selectionIndicator is null || _selectionRing is null || _navHost is null) return;

        if (SelectedIndex < 0)
        {
            if (_selectionIndicator.Opacity != 0) _selectionIndicator.Opacity = 0;
            if (_selectionRing.Opacity != 0) _selectionRing.Opacity = 0;
            return;
        }

        Control? container = ContainerFromIndex(SelectedIndex);
        if (container is null || !container.IsVisible) return;

        Point? point = container.TranslatePoint(new Point(0, 0), _navHost);
        if (point is null) return;

        double width = container.Bounds.Width;
        double height = container.Bounds.Height;
        if (width <= 0 || height <= 0) return;

        // 边框圈和选中项一样大；指示条高度固定（模板里 18px），竖直方向对齐到选中项中线。
        var ringMargin = new Thickness(point.Value.X, point.Value.Y, 0, 0);
        var barMargin = new Thickness(
            point.Value.X,
            point.Value.Y + Math.Max(0, (height - IndicatorHeight) / 2),
            0,
            0);

        if (!_indicatorPlaced)
        {
            PlaceIndicator(ringMargin, width, height, barMargin);
            return;
        }

        bool moved = !CloseEnough(_selectionRing.Margin, ringMargin)
            || Math.Abs(_selectionRing.Width - width) > 0.5
            || Math.Abs(_selectionRing.Height - height) > 0.5
            || !CloseEnough(_selectionIndicator.Margin, barMargin);

        // 只有「选中项真的换了」才点亮一次：拆挂过渡 + 发一个 Dispatcher 回调都很贵，
        // 而窗口缩放、导航项改尺寸这类纯几何变化每帧都会进来，只该挪位置。
        if (_indicatorNeedsLightUp && moved)
        {
            _indicatorNeedsLightUp = false;
            MoveIndicator(ringMargin, width, height, barMargin);
            LightUpIndicator();
            return;
        }
        _indicatorNeedsLightUp = false;

        if (moved) MoveIndicator(ringMargin, width, height, barMargin);

        // 位置没变：只保证亮度是满的。
        if (_selectionRing.Opacity != 1) _selectionRing.Opacity = 1;
        if (_selectionIndicator.Opacity != 1) _selectionIndicator.Opacity = 1;
    }

    /// <summary>
    /// 把指示条与边框圈的尺寸 / 位置一步挪到位。过渡只覆盖透明度与变换，
    /// 所以位置和尺寸永远是直接落位，不会在两个导航项之间滑动。
    /// </summary>
    private void MoveIndicator(Thickness ringMargin, double width, double height, Thickness barMargin)
    {
        if (_selectionIndicator is null || _selectionRing is null) return;

        _selectionRing.Width = width;
        _selectionRing.Height = height;
        _selectionRing.Margin = ringMargin;
        _selectionIndicator.Margin = barMargin;
    }

    /// <summary>首次落位：先摘掉过渡直接摆好，再在下一轮布局后把过渡挂回去。</summary>
    private void PlaceIndicator(Thickness ringMargin, double width, double height, Thickness barMargin)
    {
        if (_selectionIndicator is null || _selectionRing is null) return;

        _indicatorPlaced = true;
        _selectionIndicator.Transitions = null;
        _selectionRing.Transitions = null;

        MoveIndicator(ringMargin, width, height, barMargin);
        _selectionRing.Opacity = 1;
        _selectionRing.RenderTransform = RingResting;
        _selectionIndicator.Opacity = 1;
        _selectionIndicator.RenderTransform = BarResting;

        Border indicator = _selectionIndicator;
        Border ring = _selectionRing;
        Transitions? indicatorTransitions = _indicatorTransitions;
        Transitions? ringTransitions = _ringTransitions;
        Dispatcher.UIThread.Post(() =>
        {
            indicator.Transitions = indicatorTransitions;
            ring.Transitions = ringTransitions;
        }, DispatcherPriority.Loaded);
    }

    /// <summary>就地点亮：姿态瞬间打回起点（暂时摘掉过渡），下一轮布局再挂回过渡放大到满。</summary>
    private void LightUpIndicator()
    {
        if (_selectionIndicator is null || _selectionRing is null) return;

        _selectionRing.Transitions = null;
        _selectionIndicator.Transitions = null;

        _selectionRing.RenderTransform = RingEnter;
        _selectionIndicator.RenderTransform = BarEnter;
        _selectionRing.Opacity = 0;
        _selectionIndicator.Opacity = 0;

        Border indicator = _selectionIndicator;
        Border ring = _selectionRing;
        Transitions? indicatorTransitions = _indicatorTransitions;
        Transitions? ringTransitions = _ringTransitions;
        Dispatcher.UIThread.Post(() =>
        {
            indicator.Transitions = indicatorTransitions;
            ring.Transitions = ringTransitions;
            ring.RenderTransform = RingResting;
            indicator.RenderTransform = BarResting;
            ring.Opacity = 1;
            indicator.Opacity = 1;
        }, DispatcherPriority.Loaded);
    }

    private static bool CloseEnough(Thickness current, Thickness target) =>
        Math.Abs(current.Left - target.Left) <= 0.5 &&
        Math.Abs(current.Top - target.Top) <= 0.5 &&
        Math.Abs(current.Right - target.Right) <= 0.5 &&
        Math.Abs(current.Bottom - target.Bottom) <= 0.5;
}

public class NekoSideViewItem : TabItem
{
    public static readonly StyledProperty<string> IconKindProperty =
        AvaloniaProperty.Register<NekoSideViewItem, string>(nameof(IconKind), string.Empty);

    public string IconKind
    {
        get => GetValue(IconKindProperty);
        set => SetValue(IconKindProperty, value);
    }

    /// <summary>文字光学中线相对基线的位置：大写高度中点（0.35em）和汉字字面中线（0.38em）之间取 0.36em。</summary>
    private const double OpticalCenterRatio = 0.36;

    /// <summary>图标竖直偏移的上限。超出说明测量不可信，宁可不动。</summary>
    private const double MaxIconOffset = 3;

    private Border? _root;
    private Control? _iconHost;
    private TextBlock? _text;
    private double _iconOffset;
    private NekoSideView? _sideView;

    /// <summary>侧栏收起时只留图标，且文字隐藏后不再做图标对轴。</summary>
    private bool IsCompact => _sideView is { IsPaneOpen: false };

    /// <summary>上一轮参与计算的那几个实测值。全部相同说明算出来的偏移也一定相同。</summary>
    private AlignMetrics _metrics;
    private bool _hasMetrics;

    // 按压两端都是定值，解析一次复用。
    private static readonly TransformOperations PressedTransform = TransformOperations.Parse("scale(0.96)");
    private static readonly TransformOperations RestingTransform = TransformOperations.Parse("scale(1)");

    /// <summary>决定图标竖直偏移的全部输入。</summary>
    private readonly record struct AlignMetrics(
        double StackHeight,
        double IconHeight,
        double TextHeight,
        double FontSize,
        double Baseline,
        double PaddingTop);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FollowSideView(this.FindAncestorOfType<NekoSideView>());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        FollowSideView(null);
    }

    /// <summary>
    /// 跟随所属 NekoSideView 的展开状态。只挂一个属性变更订阅，收起时 O(1) 切类，
    /// 不需要每轮布局去查祖先。
    /// </summary>
    private void FollowSideView(NekoSideView? sideView)
    {
        if (ReferenceEquals(_sideView, sideView))
        {
            UpdateCompact();
            return;
        }

        if (_sideView is not null) _sideView.PropertyChanged -= OnSideViewPropertyChanged;
        _sideView = sideView;
        if (_sideView is not null) _sideView.PropertyChanged += OnSideViewPropertyChanged;
        UpdateCompact();
    }

    private void OnSideViewPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == NekoSideView.IsPaneOpenProperty) UpdateCompact();
    }

    private void UpdateCompact()
    {
        bool compact = IsCompact;
        if (Classes.Contains("compact") == compact) return;

        Classes.Set("compact", compact);
        // 收起 / 展开都会改变文字是否参与布局，旧的对轴实测值必须作废。
        _hasMetrics = false;
        if (compact) ApplyIconOffset(0);
        else AlignIcon();
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _root = e.NameScope.Find<Border>("PART_Root");
        _iconHost = e.NameScope.Find<Control>("PART_IconHost");
        _iconOffset = 0;
        // 模板重建会换掉整棵子树，缓存的文字块与实测值都作废。
        _text = null;
        _hasMetrics = false;

        // 模板可能因换主题重建，先退订再订阅，避免重复挂同一个 handler
        LayoutUpdated -= OnLayoutUpdated;
        LayoutUpdated += OnLayoutUpdated;
        AlignIcon();
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => AlignIcon();

    /// <summary>
    /// 图标对轴：图标和文字在横向 StackPanel 里各自几何居中，但文字的"光学中线"（基线上方约 0.36em）
    /// 并不在行盒正中，所以图标看起来会偏上 / 偏下。这里按文字块实测的基线算出光学中线，
    /// 把图标宿主竖直平移过去。测量全部走布局尺寸，不读 RenderTransform，所以不会自己推着自己跑。
    /// </summary>
    private void AlignIcon()
    {
        if (IsCompact)
        {
            ApplyIconOffset(0);
            return;
        }
        if (_root?.Child is not StackPanel stack || _iconHost is null) return;
        // 看不见的时候量出来的尺寸没有意义，等重新可见的那轮布局再算。
        if (!IsEffectivelyVisible) return;

        // 文字块在模板结构里是固定的：缓存住，别每次布局都把整棵子树翻一遍。
        TextBlock? text = _text;
        if (text is null || text.GetVisualParent() is null)
        {
            text = FindText(_root);
            _text = text;
        }

        double iconHeight = _iconHost.Bounds.Height;
        double textHeight = text?.Bounds.Height ?? 0;
        if (iconHeight <= 0 || textHeight <= 0) return;

        double fontSize = text!.FontSize;
        if (double.IsNaN(fontSize) || fontSize <= 0) return;

        // 优先用 TextLayout 报告的基线（布局完成后一定有值），退回到附加属性 BaselineOffset。
        double baseline = text.TextLayout?.Baseline ?? double.NaN;
        if (double.IsNaN(baseline) || baseline <= 0) baseline = TextBlock.GetBaselineOffset(text);
        // 基线拿不到或不可信（0 / NaN / 越界）就退回几何居中，不做偏移。
        if (double.IsNaN(baseline) || baseline <= 0 || baseline >= textHeight) return;
        double paddingTop = text.Padding.Top;
        baseline += paddingTop;

        double stackHeight = stack.Bounds.Height;
        if (stackHeight <= 0) return;

        // 每轮布局都会进来：这些实测值一个都没变，算出来的偏移也一定没变，直接跳过。
        var metrics = new AlignMetrics(stackHeight, iconHeight, textHeight, fontSize, baseline, paddingTop);
        if (_hasMetrics && metrics == _metrics) return;
        _metrics = metrics;
        _hasMetrics = true;

        // StackPanel 横向排列：两个子项都 VerticalAlignment=Center，位置可以直接算出来。
        double iconTop = (stackHeight - iconHeight) / 2;
        double textTop = (stackHeight - textHeight) / 2;

        double textOpticalCenter = textTop + baseline - fontSize * OpticalCenterRatio;
        double iconCenter = iconTop + iconHeight / 2;

        double offset = Math.Clamp(textOpticalCenter - iconCenter, -MaxIconOffset, MaxIconOffset);
        ApplyIconOffset(offset);
    }

    /// <summary>
    /// 在模板子树里找第一个 TextBlock。只在缓存失效时才会走到这里（模板重建 / 标题换掉），
    /// 不在每轮布局的路径上，所以这里用现成的遍历就够。
    /// </summary>
    private static TextBlock? FindText(Visual root)
    {
        foreach (Visual descendant in root.GetVisualDescendants())
        {
            if (descendant is TextBlock block) return block;
        }

        return null;
    }

    private void ApplyIconOffset(double offset)
    {
        if (_iconHost is null) return;
        // 布局每轮都会进来，只在真的变了才写，避免无谓的失效重绘。
        if (Math.Abs(offset - _iconOffset) <= 0.25) return;
        _iconOffset = offset;
        _iconHost.RenderTransform = TransformOperations.Parse(
            $"translateY({offset.ToString(System.Globalization.CultureInfo.InvariantCulture)}px)");
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsEnabledProperty && _sideView is not null)
        {
            _sideView.NotifyItemEnabledChanged();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        // 禁用项不参与按压 / 选中：提前吞掉事件，避免基类或 TabControl 把选中切过来。
        if (!IsEffectivelyEnabled)
        {
            e.Handled = true;
            Press(false);
            return;
        }

        base.OnPointerPressed(e);
        Press(true);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (!IsEffectivelyEnabled)
        {
            e.Handled = true;
            Press(false);
            return;
        }

        base.OnPointerReleased(e);
        Press(false);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        Press(false);
    }

    /// <summary>按压回弹：按下时缩到 96%，松开后由模板里的过渡弹回 100%。</summary>
    private void Press(bool down)
    {
        if (_root is null) return;
        // 起点和终点结构一致（都是 scale），TransformOperationsTransition 才能插值。
        _root.RenderTransform = down ? PressedTransform : RestingTransform;
    }
}
