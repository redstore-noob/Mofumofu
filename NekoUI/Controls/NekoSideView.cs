using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NekoUI.Services;

namespace NekoUI.Controls;

public class NekoSideView : TabControl
{
    public static readonly StyledProperty<bool> ShowContentProperty =
        AvaloniaProperty.Register<NekoSideView, bool>(nameof(ShowContent), true);

    public bool ShowContent
    {
        get => GetValue(ShowContentProperty);
        set => SetValue(ShowContentProperty, value);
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

    /// <summary>切页动画的代次：模板重建或新一次切页都会让它前进，旧回调据此作废。</summary>
    private int _contentGeneration;

    private bool _contentReady;
    private int _previousIndex = -1;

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

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _rootGrid = e.NameScope.Find<Grid>("PART_RootGrid");
        _contentHost = e.NameScope.Find<Grid>("PART_ContentHost");
        _contentA = e.NameScope.Find<ContentPresenter>("PART_SelectedContentPresenter");
        _contentB = e.NameScope.Find<ContentPresenter>("PART_OldContentPresenter");
        _navHost = e.NameScope.Find<Control>("PART_NavHost");
        _selectionIndicator = e.NameScope.Find<Border>("PART_SelectionIndicator");
        _selectionRing = e.NameScope.Find<Border>("PART_SelectionRing");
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
        if (change.Property == ShowContentProperty) ApplyLayout();
        if (change.Property == SelectedIndexProperty)
        {
            UpdateSelectionIndicator();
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
        else if (change.Property == SelectedContentProperty && _contentReady)
        {
            // 选中项没变但内容被外部换掉了（比如页面是选中之后才懒构建的）：
            // 同样走一次交叉漂移，内容没变时 BeginContentTransition 自己会短路。
            int generation = ++_contentGeneration;
            Dispatcher.UIThread.Post(() => BeginContentTransition(generation, 1), DispatcherPriority.Loaded);
        }
        else if (change.Property == SelectedContentTemplateProperty && _contentReady && _activePresenter is not null)
        {
            _activePresenter.ContentTemplate = SelectedContentTemplate;
        }
    }

    private void ApplyLayout()
    {
        if (_rootGrid is null || _contentHost is null) return;
        // 导航模式列宽跟随宿主插槽（固定 236 会在宿主留 margin 时溢出被裁）
        _rootGrid.ColumnDefinitions = new ColumnDefinitions(ShowContent ? "236,*" : "*");
        _contentHost.IsVisible = ShowContent;
    }

    private void InitializeContent()
    {
        if (_contentA is null || _contentB is null) return;

        NekoDrift.Reset(_contentA);
        NekoDrift.Reset(_contentB);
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
    /// 侧栏切页：新内容顺着导航方向竖直漂入、旧内容反向漂出，两层叠在一起交叉过渡，不露空白帧。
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

            // 目标内容还停留在旧层里：交换两层角色，它从当前姿态接力漂回来。
            incoming = holder;
            outgoing = _activePresenter ?? Other(incoming);
        }
        else
        {
            outgoing = _activePresenter ?? _contentA;
            incoming = ReferenceEquals(outgoing, _contentA) ? _contentB : _contentA;
            // 这一层可能还在漂上一轮的出，先作废并把姿态归位，再换上新内容。
            NekoDrift.Reset(incoming);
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
            // 漂出结束后才清掉旧内容。新一次切页总会同时动到两层，这轮回调若被打断就不会触发，
            // 所以不会把已经被重新启用的那一层藏起来。
            NekoDrift.Swap(outgoing, incoming, direction, outgoingHidden: () =>
            {
                if (generation != _contentGeneration) return;
                outgoing.IsVisible = false;
                outgoing.Content = null;
            });
        }
        else
        {
            incoming.ZIndex = 0;
            NekoDrift.In(incoming, direction);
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
            NekoDrift.Reset(presenter);
            presenter.Transitions = null;
            presenter.Content = null;
            presenter.IsVisible = false;
        }

        _activePresenter = null;
        _inactivePresenter = null;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => UpdateSelectionIndicator();

    /// <summary>
    /// 把选中边框圈和左缘指示条挪到当前选中项上：位置 / 尺寸都走过渡，所以点击切换时两者一起在导航项之间滑动，
    /// 而不是靠 :selected 样式瞬切。首次落位不播动画。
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
            // 第一次落位：先关过渡直接摆好，再在下一轮布局后把过渡挂回去。
            _indicatorPlaced = true;
            _selectionIndicator.Transitions = null;
            _selectionRing.Transitions = null;

            _selectionRing.Width = width;
            _selectionRing.Height = height;
            _selectionRing.Margin = ringMargin;
            _selectionRing.Opacity = 1;
            _selectionRing.RenderTransform = TransformOperations.Parse("scale(1)");
            _selectionIndicator.Margin = barMargin;
            _selectionIndicator.Opacity = 1;
            _selectionIndicator.RenderTransform = TransformOperations.Parse("scaleY(1)");

            Border indicator = _selectionIndicator;
            Border ring = _selectionRing;
            Transitions? indicatorTransitions = _indicatorTransitions;
            Transitions? ringTransitions = _ringTransitions;
            Dispatcher.UIThread.Post(() =>
            {
                indicator.Transitions = indicatorTransitions;
                ring.Transitions = ringTransitions;
            }, DispatcherPriority.Loaded);
            return;
        }

        // 选中项换了：位置一步到位（不走 Margin 过渡），再用淡入 + 放大点亮。
        bool moved = !CloseEnough(_selectionRing.Margin, ringMargin)
            || Math.Abs(_selectionRing.Width - width) > 0.5
            || Math.Abs(_selectionRing.Height - height) > 0.5
            || !CloseEnough(_selectionIndicator.Margin, barMargin);

        if (moved)
        {
            _selectionRing.Transitions = null;
            _selectionIndicator.Transitions = null;

            _selectionRing.Width = width;
            _selectionRing.Height = height;
            _selectionRing.Margin = ringMargin;
            _selectionIndicator.Margin = barMargin;

            _selectionRing.RenderTransform = TransformOperations.Parse("scale(0.97)");
            _selectionIndicator.RenderTransform = TransformOperations.Parse("scaleY(0.35)");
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
                ring.RenderTransform = TransformOperations.Parse("scale(1)");
                indicator.RenderTransform = TransformOperations.Parse("scaleY(1)");
                ring.Opacity = 1;
                indicator.Opacity = 1;
            }, DispatcherPriority.Loaded);
            return;
        }

        // 位置没变：只保证亮度是满的。
        if (_selectionRing.Opacity != 1) _selectionRing.Opacity = 1;
        if (_selectionIndicator.Opacity != 1) _selectionIndicator.Opacity = 1;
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
    private double _iconOffset;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _root = e.NameScope.Find<Border>("PART_Root");
        _iconHost = e.NameScope.Find<Control>("PART_IconHost");
        _iconOffset = 0;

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
        if (_root?.Child is not StackPanel stack || _iconHost is null) return;

        TextBlock? text = null;
        foreach (Visual descendant in _root.GetVisualDescendants())
        {
            if (descendant is TextBlock block)
            {
                text = block;
                break;
            }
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
        baseline += text.Padding.Top;

        double stackHeight = stack.Bounds.Height;
        if (stackHeight <= 0) return;

        // StackPanel 横向排列：两个子项都 VerticalAlignment=Center，位置可以直接算出来。
        double iconTop = (stackHeight - iconHeight) / 2;
        double textTop = (stackHeight - textHeight) / 2;

        double textOpticalCenter = textTop + baseline - fontSize * OpticalCenterRatio;
        double iconCenter = iconTop + iconHeight / 2;

        double offset = Math.Clamp(textOpticalCenter - iconCenter, -MaxIconOffset, MaxIconOffset);
        ApplyIconOffset(offset);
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

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Press(true);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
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
        _root.RenderTransform = TransformOperations.Parse(down ? "scale(0.96)" : "scale(1)");
    }
}
