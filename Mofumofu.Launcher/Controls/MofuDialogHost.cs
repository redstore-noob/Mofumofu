using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

public class MofuDialogHost : Panel
{
    private static readonly IBrush PopoverScrimBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x00, 0x00, 0x00));

    private Control? _card;
    private Control? _scrimDim;
    private bool _dismissOnBackdrop;
    private bool _closing;
    private bool _popover;
    // 每次展示 / 开始关闭都递增；延迟收尾只在版本仍匹配时生效，
    // 防止旧弹层的 160ms 收尾计时器把紧接着弹出的新弹层一起清掉。
    private int _lifecycle;
    private RelativePoint _origin = new(0.5, 0.5, RelativeUnit.Relative);

    public DialogManager Manager { get; }

    public bool IsOpen => IsVisible && !_closing;

    public MofuDialogHost()
    {
        Manager = new DialogManager(this);
        IsVisible = false;
        ClipToBounds = true;
        Focusable = true;
    }

    internal void Present(Control card, bool dismissOnBackdrop, Control? anchor = null)
    {
        // 旧弹窗被直接替换时不会走 Dismiss/CompleteDismiss，必须在这里补发一次收尾通知，
        // 否则监听方（WebView2 挂起计数等）会永久多算一次。
        bool replacing = IsVisible;
        Children.Clear();
        _lifecycle++;
        _closing = false;
        _dismissOnBackdrop = dismissOnBackdrop;
        _card = card;
        _popover = false;

        // 兜底：卡片里手写的弹窗操作按钮（dialog-action / dialog-secondary 等）如果还是纯文字，进宿主前统一补成图标+文字。
        MofuDialog.DecorateActionButtons(card);

        // 居中弹窗的遮罩走 NekoOverlayBrush 令牌：深色下仍是 40% 压暗，浅色下减到 20%，不会把整个窗口压成一片黑。
        var scrim = CreateScrim(Res("NekoOverlayBrush", Color.FromArgb(0x66, 0x00, 0x00, 0x00)), blur: true);

        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        card.Margin = new Thickness(25);

        // 卡片高度不能超过窗口可用高度：系统缩放 200% 时窗口逻辑高度只有六百多像素，
        // 而卡片默认上限是 760，底部就会被窗口裁掉（弹窗下半部分看不见）。
        // 这里按窗口客户区高度重新压一次上限，内容自己滚动。
        double availableHeight = 0;
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            availableHeight = window.ClientSize.Height;
        }
        else if (Bounds.Height > 0)
        {
            availableHeight = Bounds.Height;
        }

        if (availableHeight > 0)
        {
            double limit = Math.Max(200, availableHeight - 50);
            if (card.MaxHeight <= 0 || card.MaxHeight > limit)
            {
                card.MaxHeight = limit;
            }
        }

        // 关键：先把卡片挂进可视树，再测量。
        // 脱离可视树时控件拿不到 Application 里的主题，Avalonia 会给 ToggleSwitch 这类
        // 控件套上内置的兜底模板；而 12.2 的 ToggleSwitch.OnApplyTemplate 用 NameScope.Get
        // 强取 PART_MovingKnobs，兜底模板里没有这个部件就会抛 KeyNotFoundException，
        // 直接把整个应用带崩（弹窗一开即崩）。
        Children.Add(scrim);
        Children.Add(card);
        IsVisible = true;

        _origin = ResolvePopOrigin(anchor, card);
        UiAnimations.PopFrom(card, _origin, 0.86, 220);

        if (replacing) Manager.RaiseDismissed();
        Manager.RaiseShown();

        // 先以 0 透明度入树，下一帧再赋值，Transition 才会真的跑起来
        Dispatcher.UIThread.Post(
            () =>
            {
                if (_scrimDim is not null) _scrimDim.Opacity = 1;
                card.Opacity = 1;
                card.RenderTransform = TransformOperations.Parse("scale(1)");
                // 弹层是动态挂进可视树的：补一次毛玻璃扫描，卡片 / 内部普通 Border 都会跟上全局开关。
                GlassEffects.Refresh();
            },
            DispatcherPriority.Background);

        Focus();
    }

    private static RelativePoint ResolvePopOrigin(Control? anchor, Control card)
    {
        var center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        if (anchor is null) return center;

        var top = TopLevel.GetTopLevel(anchor);
        if (top is null) return center;

        var anchorCenter = anchor.TranslatePoint(
            new Point(anchor.Bounds.Width / 2, anchor.Bounds.Height / 2), top);
        if (anchorCenter is not { } point) return center;

        var available = top is Window window ? window.ClientSize : new Size(1280, 800);
        if (available.Width <= 0 || available.Height <= 0) return center;

        card.Measure(new Size(Math.Max(120, available.Width - 48), Math.Max(120, available.Height - 48)));
        var size = card.DesiredSize;
        if (size.Width <= 0 || size.Height <= 0) return center;

        var x = (available.Width - size.Width) / 2;
        var y = (available.Height - size.Height) / 2;

        return new RelativePoint(
            Math.Clamp((point.X - x) / size.Width, 0, 1),
            Math.Clamp((point.Y - y) / size.Height, 0, 1),
            RelativeUnit.Relative);
    }

    internal bool PresentPopover(Control anchor, Control card, bool dismissOnBackdrop)
    {
        // 宿主在关闭状态是 IsVisible=false，不参与布局，Bounds 恒为 0；
        // 所以尺寸取窗口客户区、锚点也换算到窗口，再按同一坐标系摆位。
        // （宿主铺满整个客户区，二者原点一致。）
        var top = TopLevel.GetTopLevel(anchor);
        if (top is null) return false;

        bool replacing = IsVisible;
        var available = top is Window window ? window.ClientSize : top.Bounds.Size;
        var anchorPoint = anchor.TranslatePoint(new Point(0, 0), top);
        if (anchorPoint is null) return false;

        var hostWidth = available.Width;
        var hostHeight = available.Height;
        if (hostWidth <= 0 || hostHeight <= 0) return false;

        Children.Clear();
        _lifecycle++;
        _closing = false;
        _dismissOnBackdrop = dismissOnBackdrop;
        _card = card;
        _popover = true;

        var scrim = CreateScrim(PopoverScrimBrush, blur: false);

        const double gap = 8;
        const double edge = 12;

        var anchorTop = anchorPoint.Value.Y;
        var anchorBottom = anchorTop + anchor.Bounds.Height;
        var anchorRight = anchorPoint.Value.X + anchor.Bounds.Width;

        var spaceAbove = anchorTop - gap - edge;
        var spaceBelow = hostHeight - anchorBottom - gap - edge;

        // 底栏锚点优先向上展开；只有上方确实更挤时才落到下方。
        var placeAbove = spaceAbove >= spaceBelow;

        // 关键：不再对「还没入树」的卡片做 Measure 再按 DesiredSize 定位
        // （脱离可视树的控件量出来的高度不准，会把面板顶出窗口底部）。
        // 改成贴边对齐 + 外边距兜住上下边界，高度只由 MaxHeight 约束。
        card.MaxHeight = Math.Max(120, placeAbove ? spaceAbove : spaceBelow);

        var cardWidth = double.IsNaN(card.Width) ? 320 : card.Width;
        var right = Math.Max(edge, hostWidth - anchorRight);
        right = Math.Min(right, Math.Max(edge, hostWidth - edge - cardWidth));

        card.HorizontalAlignment = HorizontalAlignment.Right;
        card.VerticalAlignment = placeAbove ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        card.Margin = placeAbove
            ? new Thickness(0, 0, right, hostHeight - anchorTop + gap)
            : new Thickness(0, anchorBottom + gap, right, 0);

        // 从锚点那一侧长出来：向上展开就从右下角起，向下就是右上角。
        var origin = new RelativePoint(1, placeAbove ? 1 : 0, RelativeUnit.Relative);
        UiAnimations.PopFrom(card, origin, 0.82, 220);

        var stage = new Grid();
        stage.Children.Add(card);

        Children.Add(scrim);
        Children.Add(stage);

        IsVisible = true;
        if (replacing) Manager.RaiseDismissed();
        Manager.RaiseShown();

        // 先以初始缩放入树，下一帧再切到终态，Transition 才会真的跑起来
        Dispatcher.UIThread.Post(
            () =>
            {
                if (_scrimDim is not null) _scrimDim.Opacity = 1;
                card.Opacity = 1;
                card.RenderTransform = TransformOperations.Parse("scale(1)");
                // 弹层是动态挂进可视树的：补一次毛玻璃扫描，卡片 / 内部普通 Border 都会跟上全局开关。
                GlassEffects.Refresh();
            },
            DispatcherPriority.Background);

        Focus();
        return true;
    }

    /// <summary>
    /// 自写遮罩：模糊层保持静态，只让上面的纯色压暗层做 150ms 淡入淡出。
    /// 之前整层 Opacity 动画会让整屏 backdrop 模糊逐帧重算，弹窗一开就掉帧；
    /// 拆开之后弹窗卡片动画期间模糊层不再变化，合成器可以复用已有结果。
    /// </summary>
    /// <remarks>
    /// 显式指定 Retained 缓存：默认由合成器挑，落到 Volatile 时脏区一命中就整块 AABB 失效。
    /// </remarks>
    private Control CreateScrim(IBrush brush, bool blur)
    {
        var scrim = new Panel { Background = Brushes.Transparent };

        if (blur && GlassEffects.BlurActive)
        {
            scrim.Children.Add(new Border
            {
                IsHitTestVisible = false,
                BackdropEffect = new BlurEffect { Radius = GlassEffects.BlurRadius },
                BackdropEffectCache = BackdropEffectCache.Parse("Retained"),
            });
        }

        var dim = new Border
        {
            Background = brush,
            Opacity = 0,
            Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(150),
                },
            },
        };
        scrim.Children.Add(dim);
        _scrimDim = dim;

        scrim.PointerPressed += (_, _) =>
        {
            if (_dismissOnBackdrop) Dismiss();
        };

        return scrim;
    }

    internal void Dismiss()
    {
        if (!IsVisible || _closing) return;
        _closing = true;
        int lifecycle = ++_lifecycle;

        // 简单淡出：只淡出压暗层，让模糊层保持稳定；浮层与居中弹窗都缩回弹出原点。
        if (_scrimDim is not null) _scrimDim.Opacity = 0;
        if (_card is not null)
        {
            if (_popover)
            {
                UiAnimations.PopOut(_card, 0.9, 4, 140);
            }
            else
            {
                UiAnimations.PopOutFrom(_card, _origin, 0.88, 150);
            }
        }

        // 关闭动画被总开关关掉时直接收尾，不再空等 160ms 的收起计时器。
        if (!UiAnimations.Enabled)
        {
            CompleteDismiss(lifecycle);
            return;
        }

        DispatcherTimer.RunOnce(() => CompleteDismiss(lifecycle), TimeSpan.FromMilliseconds(160));
    }

    private void CompleteDismiss(int lifecycle)
    {
        // 关闭动画期间宿主已被新弹层复用：这次收尾作废，不能清掉新内容。
        if (lifecycle != _lifecycle || !_closing) return;

        Children.Clear();
        _card = null;
        _scrimDim = null;
        _popover = false;
        IsVisible = false;
        _closing = false;
        Manager.RaiseDismissed();
    }

    /// <summary>
    /// 宿主窗口关闭时同步收起弹窗并补发关闭通知（不等 160ms 收起动画），
    /// 让依赖 OnDialogDismissed 做配对的订阅方（WebView2 挂起计数）不会悬空。
    /// </summary>
    internal void CloseImmediately()
    {
        if (!IsVisible) return;

        _lifecycle++;
        _closing = false;
        Children.Clear();
        _card = null;
        _scrimDim = null;
        _popover = false;
        IsVisible = false;
        Manager.RaiseDismissed();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _dismissOnBackdrop)
        {
            Dismiss();
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    internal static IBrush Res(string key, Color fallback)
    {
        if (Application.Current is { } app
            && app.TryFindResource(key, out var v)
            && v is IBrush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
}

public class DialogManager
{
    private readonly MofuDialogHost _host;

    internal DialogManager(MofuDialogHost host) => _host = host;

    public event EventHandler? OnDialogShown;

    public event EventHandler? OnDialogDismissed;

    public DialogBuilder CreateDialog() => new(_host);

    public void DismissDialog() => _host.Dismiss();

    internal void RaiseShown() => OnDialogShown?.Invoke(this, EventArgs.Empty);

    internal void RaiseDismissed() => OnDialogDismissed?.Invoke(this, EventArgs.Empty);
}

public class DialogBuilder
{
    private readonly MofuDialogHost _host;
    private string _title = string.Empty;
    private object? _content;
    private bool _showCloseButton;
    private bool _dismissOnBackdrop;
    private Control? _anchor;

    internal DialogBuilder(MofuDialogHost host) => _host = host;

    public DialogBuilder From(Control? anchor)
    {
        _anchor = anchor;
        return this;
    }

    public DialogBuilder WithTitle(string title)
    {
        _title = title ?? string.Empty;
        return this;
    }

    public DialogBuilder WithContent(object? content)
    {
        _content = content;
        return this;
    }

    public DialogBuilder Dismiss()
    {
        _showCloseButton = true;
        return this;
    }

    public DialogBuilder ByClickingBackground()
    {
        _dismissOnBackdrop = true;
        return this;
    }

    public void TryShow()
    {
        _host.Present(BuildCard(), _dismissOnBackdrop, _anchor);
    }

    private Control BuildCard()
    {
        var body = new StackPanel { Spacing = 0 };
        var hasTitle = !string.IsNullOrEmpty(_title);

        var selfChrome = _showCloseButton && !hasTitle;

        // 自绘标题的弹窗（标题留空、内容自带标题）不该再画一条只剩关闭按钮的空标题栏：
        // 那条空栏会白占 40 多像素高，还把内容的标题挤到下面一层，看起来像两层标题叠在一起。
        if (hasTitle)
        {
            var header = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Margin = new Thickness(24, 16, 14, 14),
            };

            header.Children.Add(new TextBlock
            {
                Text = _title,
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                Foreground = MofuDialogHost.Res("NekoTextBrush", Colors.White),
            });

            if (_showCloseButton)
            {
                var close = MofuDialog.TitleBarClose(L.T("Common.Close", "关闭"), () => _host.Dismiss());
                Grid.SetColumn(close, 1);
                header.Children.Add(close);
            }

            body.Children.Add(header);

            body.Children.Add(new Border
            {
                Height = 1,
                Background = MofuDialogHost.Res("NekoBorderBrush", Color.FromArgb(0xFF, 0x26, 0x30, 0x3D)),
            });
        }
        else if (_showCloseButton)
        {
            // 没有标题文字时，关闭按钮单独浮在内容右上角，不占整行高度
            var close = MofuDialog.TitleBarClose(L.T("Common.Close", "关闭"), () => _host.Dismiss());
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.Margin = new Thickness(0, 8, 10, 0);
            body.Children.Add(close);
        }

        switch (_content)
        {
            case null:
                break;
            case Control control:
                body.Children.Add(Frame(control, selfChrome));
                break;
            case string text:
                body.Children.Add(new TextBlock
                {
                    Text = text,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                    LineHeight = 21,
                    Margin = new Thickness(24, 16, 24, 22),
                    Foreground = MofuDialogHost.Res("NekoTextBrush", Colors.White),
                });
                break;
            default:
                body.Children.Add(new TextBlock
                {
                    Text = _content.ToString(),
                    Margin = new Thickness(24, 16, 24, 22),
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                });
                break;
        }

        return MofuCard.Dialog(body);
    }

    private static Control Frame(Control content, bool selfChrome)
    {
        var hasOwnMargin = content.Margin != default;
        if (selfChrome || hasOwnMargin) return content;

        return new Border
        {
            Padding = new Thickness(24, 18, 24, 22),
            Child = content,
        };
    }
}
