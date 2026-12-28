using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace NekoUI.Controls;

/// <summary>
/// 自绘标题栏的可复用窗口。自带一组动效：
/// 打开时内容淡入并从 96% 缩放到 100%，关闭时反向收束后再真正关窗，
/// 最大化 / 还原时内容像果冻一样 Q 弹地晃两下落定（约 0.5 秒），标题栏按钮的 SVG 图标按下会缩放、松手回弹。
/// 动画全部打在模板根节点上，不碰 <see cref="Window.Opacity"/>（留给宿主做窗口透明度）。
/// </summary>
public class NekoWindow : Window
{
    public static readonly StyledProperty<IImage?> TitleIconProperty =
        AvaloniaProperty.Register<NekoWindow, IImage?>(nameof(TitleIcon));

    public IImage? TitleIcon
    {
        get => GetValue(TitleIconProperty);
        set => SetValue(TitleIconProperty, value);
    }

    public static readonly StyledProperty<object?> TitleBarExtraProperty =
        AvaloniaProperty.Register<NekoWindow, object?>(nameof(TitleBarExtra));

    public object? TitleBarExtra
    {
        get => GetValue(TitleBarExtraProperty);
        set => SetValue(TitleBarExtraProperty, value);
    }

    public static readonly StyledProperty<object?> TitleBarContentProperty =
        AvaloniaProperty.Register<NekoWindow, object?>(nameof(TitleBarContent));

    /// <summary>
    /// 标题栏中段的整行内容：宿主把自己的工具栏并进标题栏（二合一）时用。
    /// 为空时标题栏保持原样；内容里空白处仍可拖拽窗口，按钮照常响应。
    /// </summary>
    public object? TitleBarContent
    {
        get => GetValue(TitleBarContentProperty);
        set => SetValue(TitleBarContentProperty, value);
    }

    public static readonly StyledProperty<double> TitleBarLeadMaxWidthProperty =
        AvaloniaProperty.Register<NekoWindow, double>(nameof(TitleBarLeadMaxWidth), double.PositiveInfinity);

    /// <summary>
    /// 标题栏左侧（图标 + 标题 + TitleBarExtra）的最大宽度。并入整行内容时用它给标题封顶，
    /// 否则长标题会把中段内容整个挤没；超出部分以省略号收尾。
    /// </summary>
    public double TitleBarLeadMaxWidth
    {
        get => GetValue(TitleBarLeadMaxWidthProperty);
        set => SetValue(TitleBarLeadMaxWidthProperty, value);
    }

    public static readonly StyledProperty<double> TitleBarHeightProperty =
        AvaloniaProperty.Register<NekoWindow, double>(nameof(TitleBarHeight), 40);

    /// <summary>自绘标题栏高度；并入内容后宿主可以调高这一行。</summary>
    public double TitleBarHeight
    {
        get => GetValue(TitleBarHeightProperty);
        set => SetValue(TitleBarHeightProperty, value);
    }

    /// <summary>
    /// 当前平台是否支持窗口自绘动画。Linux（尤其 KDE / KWin）下窗口入场缩放、最大化果冻与延迟关窗动画
    /// 会干扰窗口管理器的几何与最大化状态同步（窗口尺寸异常、位置漂移、缩放/任务栏判断失真），统一关闭。
    /// 不影响控件级 UI 动效（<c>UiAnimations</c>）。
    /// </summary>
    public static bool WindowAnimationsSupported => !OperatingSystem.IsLinux();

    public static readonly StyledProperty<bool> AnimationsEnabledProperty =
        AvaloniaProperty.Register<NekoWindow, bool>(nameof(AnimationsEnabled), true);

    /// <summary>关掉后窗口直接出现 / 关闭，标题栏按钮不再缩放；供宿主接"减少动态效果"一类的设置。Linux 下始终为 false。</summary>
    public bool AnimationsEnabled
    {
        get => GetValue(AnimationsEnabledProperty);
        set => SetValue(AnimationsEnabledProperty, value);
    }

    public static readonly StyledProperty<bool> CustomChromeProperty =
        AvaloniaProperty.Register<NekoWindow, bool>(nameof(CustomChrome), true);

    /// <summary>
    /// true 使用 NekoUI 自绘标题栏；false 切回系统原生标题栏与边框。
    /// 模板里的 PART_TitleBar 会随这个属性折叠。
    /// </summary>
    public bool CustomChrome
    {
        get => GetValue(CustomChromeProperty);
        set => SetValue(CustomChromeProperty, value);
    }

    private static readonly List<WeakReference<NekoWindow>> Instances = [];
    private static bool _globalAnimationsEnabled = true;
    private static bool _globalCustomChrome = true;

    /// <summary>
    /// 窗口动画全局开关。设置页切换时广播到所有已存在的 NekoWindow，
    /// 后续新建窗口在构造时从静态默认值继承。
    /// </summary>
    public static bool GlobalAnimationsEnabled
    {
        get => _globalAnimationsEnabled;
        set
        {
            if (_globalAnimationsEnabled == value) return;
            _globalAnimationsEnabled = value;
            Broadcast(window => window.AnimationsEnabled = value && WindowAnimationsSupported);
        }
    }

    /// <summary>自绘窗口栏全局开关，逻辑与 <see cref="GlobalAnimationsEnabled"/> 相同。</summary>
    public static bool GlobalCustomChrome
    {
        get => _globalCustomChrome;
        set
        {
            if (_globalCustomChrome == value) return;
            _globalCustomChrome = value;
            Broadcast(window => window.CustomChrome = value);
        }
    }

    // MD3 emphasized 两条缓动曲线，与 UiAnimations / NekoTabControl 保持一致
    private static readonly Easing Decelerate = new SplineEasing(new KeySpline(0.05, 0.7, 0.1, 1));
    private static readonly Easing Accelerate = new SplineEasing(new KeySpline(0.3, 0, 0.8, 0.15));

    private const int OpenMs = 210;
    private const int CloseMs = 140;
    private const int PaddingMs = 40;

    // 果冻弹簧：约 4.5Hz、阻尼 6/s，从满幅起步晃两下后在半秒内停住
    private const double JellyLambda = 6;
    private const double JellyOmega = 2 * Math.PI * 4.5;
    private const int JellyMs = 500;
    private const int JellyLagMs = 40;
    private const int JellyTotalMs = JellyMs + JellyLagMs;

    private CaptionIcon? _maximizeIcon;
    private Panel? _root;
    private readonly List<IDisposable> _templateSubscriptions = new();
    private DispatcherTimer? _settleTimer;
    private readonly Stopwatch _settleClock = new();

    // 动画代次：新的动效开始时 +1，旧的收尾回调看到代次不对就直接退出
    private int _motionGeneration;
    private bool _opened;
    private bool _closed;
    private bool _exitPlayed;

    // Window 基类把样式键固定为 typeof(Window)，不覆盖就会落到内置 Window 主题上
    protected override Type StyleKeyOverride => typeof(NekoWindow);

    public NekoWindow()
    {
        AnimationsEnabled = _globalAnimationsEnabled && WindowAnimationsSupported;
        CustomChrome = _globalCustomChrome;
        ApplyChrome();
        lock (Instances)
        {
            Instances.Add(new WeakReference<NekoWindow>(this));
        }
    }

    /// <summary>静态开关广播；顺手清掉已经关闭窗口的弱引用。</summary>
    private static void Broadcast(Action<NekoWindow> apply)
    {
        lock (Instances)
        {
            for (int i = Instances.Count - 1; i >= 0; i--)
            {
                if (!Instances[i].TryGetTarget(out NekoWindow? window))
                {
                    Instances.RemoveAt(i);
                    continue;
                }

                apply(window);
            }
        }
    }

    private void ApplyChrome()
    {
        if (CustomChrome)
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = -1;
            WindowDecorations = WindowDecorations.BorderOnly;
        }
        else
        {
            ExtendClientAreaToDecorationsHint = false;
            ExtendClientAreaTitleBarHeightHint = 0;
            WindowDecorations = WindowDecorations.Full;
        }
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        foreach (var subscription in _templateSubscriptions) subscription.Dispose();
        _templateSubscriptions.Clear();

        _maximizeIcon = e.NameScope.Find<CaptionIcon>("PART_MaximizeIcon");
        _root = e.NameScope.Find<Panel>("PART_Root");

        if (e.NameScope.Find<Button>("PART_MinimizeButton") is { } minimize)
        {
            minimize.Click += (_, _) => WindowState = WindowState.Minimized;
            TrackPressScale(minimize);
        }
        if (e.NameScope.Find<Button>("PART_MaximizeButton") is { } maximize)
        {
            maximize.Click += (_, _) => ToggleMaximize();
            TrackPressScale(maximize);
        }
        if (e.NameScope.Find<Button>("PART_CloseButton") is { } close)
        {
            close.Click += (_, _) => Close();
            TrackPressScale(close);
        }

        if (e.NameScope.Find<Border>("PART_TitleBar") is { } titleBar)
        {
            titleBar.AddHandler(PointerPressedEvent, OnTitleBarPressed, RoutingStrategies.Tunnel);
            titleBar.AddHandler(DoubleTappedEvent, OnTitleBarDoubleTapped);
        }

        foreach (var name in new[]
                 {
                     "PART_ResizeTop", "PART_ResizeBottom", "PART_ResizeLeft", "PART_ResizeRight",
                     "PART_ResizeTopLeft", "PART_ResizeTopRight", "PART_ResizeBottomLeft", "PART_ResizeBottomRight"
                 })
        {
            if (e.NameScope.Find<Border>(name) is { } grip)
                grip.AddHandler(PointerPressedEvent, OnResizePressed, RoutingStrategies.Tunnel);
        }

        _templateSubscriptions.Add(this.GetObservable(WindowStateProperty).Subscribe(new Avalonia.Reactive.AnonymousObserver<WindowState>(_ =>
        {
            UpdateMaximizeIcon();
            PlaySettle();
        })));
        UpdateMaximizeIcon();

        if (_root is { } root)
        {
            root.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
            // 模板首次应用时窗口还没显示：先把根节点摆到入场起点，避免第一帧闪一下完整内容
            if (!_opened) PrepareOpen(root);
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _opened = true;
        PlayOpen();
    }

    protected override void OnClosed(EventArgs e)
    {
        // 收尾回调看到这个标记就不会再对已关闭的窗口调 Close()
        _closed = true;
        ++_motionGeneration;
        StopSettle();
        lock (Instances)
        {
            Instances.RemoveAll(reference =>
                !reference.TryGetTarget(out NekoWindow? window) || ReferenceEquals(window, this));
        }
        base.OnClosed(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CustomChromeProperty)
            ApplyChrome();
        else if (change.Property == AnimationsEnabledProperty)
        {
            // Linux 下即便 XAML 或代码显式写入 true，也立即压回 false。
            if (!WindowAnimationsSupported && AnimationsEnabled)
            {
                SetCurrentValue(AnimationsEnabledProperty, false);
                return;
            }

            if (!AnimationsEnabled)
                ResetMotionState();
        }
    }

    /// <summary>动画关闭时立即收干净根节点变换与进行中的动画计时，不留半路缩放或透明状态。</summary>
    private void ResetMotionState()
    {
        ++_motionGeneration;
        StopSettle();
        if (_root is not { } root) return;

        root.Transitions = null;
        root.IsHitTestVisible = true;
        root.Opacity = 1;
        root.RenderTransform = null;
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // 宿主的 Closing 处理（托盘 / 询问弹窗）先跑；它们取消了就不播。退出动画放完后的那次 Close() 直接放行。
        if (e.Cancel || _exitPlayed || !AnimationsEnabled || _root is not { } root) return;
        // 跟着宿主窗口一起关、或系统关机 / 注销时不拖时间
        if (e.CloseReason != WindowCloseReason.WindowClosing) return;

        e.Cancel = true;
        _exitPlayed = true;
        int generation = ++_motionGeneration;
        StopSettle();

        root.IsHitTestVisible = false;
        root.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(CloseMs),
                Easing = Accelerate,
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(CloseMs),
                Easing = Accelerate,
            },
        };
        root.Opacity = 0;
        root.RenderTransform = Scale(0.975);

        try
        {
            await Task.Delay(CloseMs + PaddingMs);
        }
        catch
        {
            // 被取消就按原样关
        }

        if (generation != _motionGeneration || _closed) return;
        try
        {
            Close();
        }
        catch (InvalidOperationException)
        {
            // 极端竞态下窗口已被关掉
        }
    }

    private void PrepareOpen(Panel root)
    {
        root.Transitions = null;
        root.IsHitTestVisible = true;
        if (!AnimationsEnabled)
        {
            root.Opacity = 1;
            root.RenderTransform = null;
            return;
        }

        root.Opacity = 0;
        root.RenderTransform = Scale(0.96);
    }

    private void PlayOpen()
    {
        if (_root is not { } root || !AnimationsEnabled) return;
        int generation = ++_motionGeneration;
        StopSettle();

        root.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(OpenMs),
                Easing = Decelerate,
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(OpenMs),
                Easing = Decelerate,
            },
        };

        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _motionGeneration) return;
            root.Opacity = 1;
            root.RenderTransform = Scale(1);
        }, DispatcherPriority.Render);

        DispatcherTimer.RunOnce(() =>
        {
            if (generation != _motionGeneration) return;
            root.Transitions = null;
        }, TimeSpan.FromMilliseconds(OpenMs + PaddingMs));
    }

    /// <summary>
    /// 最大化 / 还原的内容"果冻"抖动：一根欠阻尼弹簧从起始缩放弹回 100%，
    /// 横轴先动、纵轴晚 40ms 跟上，于是会先"横胖竖瘦"再"横瘦竖胖"地晃两下停住。
    /// 最大化时从 90% 弹开（跟着窗口框一起"长开"）；还原时从 108% 弹回来（溢出部分被窗口裁掉）。
    /// 逐帧驱动而不是 Transition：一条 Transition 只能对一个标量做缓动，做不出两轴错相的 Q 弹。
    /// </summary>
    private void PlaySettle()
    {
        if (!_opened || _exitPlayed || WindowState == WindowState.Minimized) return;
        if (_root is not { } root || !AnimationsEnabled) return;
        int generation = ++_motionGeneration;

        StopSettle();
        root.Transitions = null;
        root.Opacity = 1;

        double amplitude = WindowState == WindowState.Maximized ? -0.1 : 0.08;
        root.RenderTransform = Scale(1 + amplitude);

        _settleClock.Restart();
        _settleTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) =>
        {
            if (generation != _motionGeneration)
            {
                StopSettle();
                return;
            }

            double t = _settleClock.Elapsed.TotalSeconds;
            if (t >= JellyTotalMs / 1000.0)
            {
                root.RenderTransform = Scale(1);
                StopSettle();
                return;
            }

            double sx = 1 + amplitude * JellyWave(t);
            double sy = 1 + amplitude * JellyWave(t - JellyLagMs / 1000.0);
            root.RenderTransform = TransformOperations.Parse(
                $"scale({sx.ToString(CultureInfo.InvariantCulture)}, {sy.ToString(CultureInfo.InvariantCulture)})");
        });
        _settleTimer.Start();
    }

    private void StopSettle()
    {
        _settleTimer?.Stop();
        _settleTimer = null;
    }

    /// <summary>
    /// 零初速的欠阻尼弹簧位移：e^(−λt)·(cos ωt + (λ/ω)·sin ωt)，t=0 时为 1、斜率为 0，
    /// 之后越过 0 反向弹起再回来，幅度逐次衰减到 0。
    /// </summary>
    private static double JellyWave(double seconds)
    {
        if (seconds <= 0) return 1;
        return Math.Exp(-JellyLambda * seconds) *
               (Math.Cos(JellyOmega * seconds) + JellyLambda / JellyOmega * Math.Sin(JellyOmega * seconds));
    }

    private static TransformOperations Scale(double value) =>
        TransformOperations.Parse($"scale({value.ToString(CultureInfo.InvariantCulture)})");

    /// <summary>超出终点再弹回来的 ease-out；Avalonia 自带的 BackEaseOut 不能调幅度。</summary>
    private sealed class OvershootEase(double amplitude) : Easing
    {
        public override double Ease(double progress)
        {
            // 标准 back-out：1 + (s + 1)·(t − 1)³ + s·(t − 1)²
            double x = progress - 1;
            return 1 + (amplitude + 1) * x * x * x + amplitude * x * x;
        }
    }

    /// <summary>标题栏按钮：按下时图标缩到 76%，松手带一点回弹。走 IsPressed，键盘触发同样有效。</summary>
    private void TrackPressScale(Button button)
    {
        // 模板刚应用时按钮自己的模板还没展开，图标要到第一次按下才找得到
        CaptionIcon? icon = null;

        _templateSubscriptions.Add(button.GetObservable(Button.IsPressedProperty).Subscribe(new Avalonia.Reactive.AnonymousObserver<bool>(pressed =>
        {
            if (AnimationsEnabled)
            {
                icon ??= button.GetVisualDescendants().OfType<CaptionIcon>().FirstOrDefault();
                if (icon is { } target)
                {
                    target.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
                    target.Transitions = new Transitions
                    {
                        new TransformOperationsTransition
                        {
                            Property = Visual.RenderTransformProperty,
                            Duration = TimeSpan.FromMilliseconds(pressed ? 70 : 180),
                            Easing = pressed ? new CubicEaseOut() : new OvershootEase(1.4),
                        },
                    };
                    target.RenderTransform = Scale(pressed ? 0.76 : 1);
                    return;
                }
            }

            if (icon is { } reset)
            {
                reset.Transitions = null;
                reset.RenderTransform = null;
            }
        })));
    }

    /// <summary>最大化 ⇄ 还原图标切换时的小弹跳，避免两个图标生硬对切。</summary>
    private static void PopIcon(CaptionIcon icon)
    {
        // 等 30ms 让"松手回弹"那一帧先落地，再从半尺寸弹起新图标
        DispatcherTimer.RunOnce(() =>
        {
            icon.Transitions = null;
            icon.RenderTransform = Scale(0.5);
            Dispatcher.UIThread.Post(() =>
            {
                icon.Transitions = new Transitions
                {
                    new TransformOperationsTransition
                    {
                        Property = Visual.RenderTransformProperty,
                        Duration = TimeSpan.FromMilliseconds(200),
                        Easing = new OvershootEase(1.8),
                    },
                };
                icon.RenderTransform = Scale(1);
            }, DispatcherPriority.Render);
            DispatcherTimer.RunOnce(() => icon.Transitions = null, TimeSpan.FromMilliseconds(240));
        }, TimeSpan.FromMilliseconds(30));
    }

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (IsButtonSource(e.Source)) return;

        if (WindowState == WindowState.Maximized)
            WindowState = WindowState.Normal;

        BeginMoveDrag(e);
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (IsButtonSource(e.Source)) return;
        ToggleMaximize();
    }

    private static bool IsButtonSource(object? source) =>
        source is Avalonia.Visual visual &&
        (visual is Button || visual.FindAncestorOfType<Button>(true) is not null);

    private void ToggleMaximize()
    {
        if (!CanMaximize) return;
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) return;
        if (sender is Border { Tag: string tag } &&
            Enum.TryParse<WindowEdge>(tag, out var edge) &&
            CanResize &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginResizeDrag(edge, e);
        }
    }

    private void UpdateMaximizeIcon()
    {
        if (_maximizeIcon is null) return;
        var kind = WindowState == WindowState.Maximized ? CaptionIconKind.Restore : CaptionIconKind.Maximize;
        if (_maximizeIcon.Kind == kind) return;

        _maximizeIcon.Kind = kind;
        if (_opened && AnimationsEnabled) PopIcon(_maximizeIcon);
    }
}
