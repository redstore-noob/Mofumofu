using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Styling;
using Avalonia.Threading;
using NekoUI.Services;
using OreUI.Motion;

namespace Mofumofu.Launcher.Services;

public static class UiAnimations
{
    private const int LayoutSettleMs = 16;
    private const int TransitionPaddingMs = 30;

    // 动画里反复用到的固定变换：TransformOperations 不可变，解析一次共用即可，
    // 不必每次切页 / 每个控件都重新解析一遍字符串。
    // 转场期间把页面缓存成位图：缩放与淡入变成位图变换，
    // 不必每帧把整棵页面树重新栅格化（卡片毛玻璃的 backdrop 模糊也随之只算一次）。
    private static readonly CacheMode? BitmapCacheMode = CacheMode.Parse("BitmapCache");

    private static readonly TransformOperations TransformNone = TransformOperations.Parse("none");
    private static readonly TransformOperations Scale1 = TransformOperations.Parse("scale(1)");
    private static readonly TransformOperations Scale092 = TransformOperations.Parse("scale(0.92)");
    private static readonly TransformOperations TranslateIdentity = TransformOperations.Parse("translate(0px, 0px) scale(1)");
    private static readonly TransformOperations TranslateYIdentity = TransformOperations.Parse("translateY(0px) scale(1)");

    private static bool _enabled = true;
    private static bool _suspended;
    private static bool _windowActive = true;
    private static bool _engineOn = true;

    /// <summary>
    /// 主窗口当前是否处于激活状态。失焦时装饰性动画降到约 30fps，
    /// 页面 / 侧栏等交互动画不受影响（它们由 <see cref="Enabled"/> 控制）。
    /// </summary>
    public static bool WindowActive
    {
        get => _windowActive;
        set => _windowActive = value;
    }

    /// <summary>
    /// 装饰性动画的帧间隔（毫秒）：窗口失焦或性能策略不允许动效时下降到 33ms（约 30fps），
    /// 其余情况保持 16ms。持续旋转类控件按这个间隔跳帧即可，不必改计时器本身。
    /// </summary>
    public static int DecorativeFrameMilliseconds =>
        !_windowActive || !PerformancePolicy.AnimationsAllowed ? 33 : 16;

    /// <summary>动画总开关变化。持续动画控件用它暂停 / 恢复，避免关掉动画后仍在后台空转。</summary>
    public static event Action? EnabledChanged;

    /// <summary>
    /// 动画是否实际生效：用户开关、最小化挂起与性能策略三者都允许才会播放。
    /// 设置原始开关不会改写性能策略；关闭 / 动态档下读到的始终是 false。
    /// </summary>
    public static bool Enabled
    {
        get => _enabled && !_suspended && PerformancePolicy.AnimationsAllowed;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            RefreshEngines();
        }
    }

    /// <summary>
    /// 窗口最小化 / 收进托盘时的临时挂起：不改用户设置，恢复后按原设置继续。
    /// 持续动画控件订阅 <see cref="EnabledChanged"/> 就会跟着停表。
    /// </summary>
    public static bool Suspended
    {
        get => _suspended;
        set
        {
            if (_suspended == value) return;
            _suspended = value;
            RefreshEngines();
        }
    }

    /// <summary>性能策略变化后重新同步引擎与订阅者（由 PerformancePolicy 在 UI 线程调用）。</summary>
    internal static void RefreshPolicy() => RefreshEngines();

    private static void RefreshEngines()
    {
        bool on = Enabled;
        SyncEngines(on);
        if (on == _engineOn) return;
        _engineOn = on;
        EnabledChanged?.Invoke();
    }

    private static void SyncEngines(bool on)
    {
        NekoSwing.Enabled = on;
        NekoPush.Enabled = on;
        OreMotion.Enabled = on;
    }

    /// <summary>
    /// 每个控件的动画代次。用弱引用表，页面被回收后不会把整棵可视树留在静态字典里。
    /// 新动画开始时代次 +1，旧的收尾计时器看到代次不匹配就直接退出，避免两个动画抢写属性。
    /// </summary>
    private static readonly ConditionalWeakTable<Control, AnimationState> States = new();

    private sealed class AnimationState
    {
        public int Generation;
        public DispatcherTimer? Cleanup;

        /// <summary>本次动画是否给控件挂了位图缓存（转场缩放用）。</summary>
        public bool BitmapCached;

        /// <summary>挂缓存之前的原值，收尾时还原。</summary>
        public CacheMode? PreviousCache;
    }

    private static readonly Easing Md3EmphasizedDecelerate =
        new SplineEasing(new KeySpline(0.05, 0.7, 0.1, 1));

    private static readonly Easing Md3EmphasizedAccelerate =
        new SplineEasing(new KeySpline(0.3, 0, 0.8, 0.15));

    /// <summary>
    /// 入场时淡入只在前 45% 完成（旧观感），位移/缩放跑满全程。
    /// DoubleTransition 的缓动只能按属性分开配置，所以这里包一层。
    /// </summary>
    private sealed class LeadingFadeEasing(Easing inner) : Easing
    {
        public override double Ease(double progress) => Math.Min(1d, inner.Ease(progress) / 0.45d);
    }

    /// <summary>
    /// 欠阻尼弹簧：先冲过目标再回落，用于开始菜单这类"弹出来"的浮层。
    /// 阻尼 0.52 / 角频率 13 时过冲约 15%，progress 归一时强制回到 1，保证终值干净。
    /// </summary>
    private sealed class SpringCurve(double damping = 0.52d, double frequency = 13d) : Easing
    {
        public override double Ease(double progress)
        {
            if (progress <= 0d) return 0d;
            if (progress >= 1d) return 1d;

            double omegaD = frequency * Math.Sqrt(1d - damping * damping);
            double decay = Math.Exp(-damping * frequency * progress);
            double value = 1d - decay * (Math.Cos(omegaD * progress)
                                          + (damping * frequency / omegaD) * Math.Sin(omegaD * progress));
            return Math.Clamp(value, 0d, 1.2d);
        }
    }

    private static readonly Easing Spring = new SpringCurve();

    /// <summary>
    /// 给外部复用的弹簧缓动：过冲约 8% 后回落（阻尼 0.62 / 角频率 13）。
    /// 开始栏自动隐藏这类「弹出来」的位移用它，比 BackEaseOut 更有余韵。
    /// </summary>
    public static Easing SpringEasing { get; } = new SpringCurve(0.62d, 13d);

    /// <summary>
    /// 收敛更快的弹簧，给大位移用：过冲约 4%（阻尼 0.72 / 角频率 12）。
    /// 抽屉要滑 380px，用 <see cref="Spring"/> 的 15% 过冲会冲出去 57px，这里只留一点余韵。
    /// </summary>
    private static readonly Easing SoftSpring = new SpringCurve(0.72d, 12d);

    public static void FadeSlideIn(Control? target, double fromScale = 0.985, double offsetY = 8, int milliseconds = 190)
    {
        if (ThemeManager.IsOreUI) { OreMotion.PlayIn(target, offsetY, milliseconds); return; }
        PlayIn(target, 0, offsetY, fromScale, milliseconds, new CubicEaseOut());
    }

    public static void SlideInFromRight(Control? target, double offsetX = 56, int milliseconds = 260)
    {
        if (ThemeManager.IsOreUI) { OreMotion.PushIn(target, true, milliseconds); return; }
        PlayIn(target, offsetX, 0, 1, milliseconds, new SplineEasing(new KeySpline(0.16, 1, 0.3, 1)));
    }

    /// <summary>
    /// MD3 fade through：旧内容先 90ms 淡出（emphasized accelerate），新内容再 210ms
    /// 从 92% 缩放淡入（emphasized decelerate）。用于顶级页面与标签内容切换；
    /// 侧栏 NekoSideView 的切页用 SwingIn / SwingOut 的透视荡入荡出。
    /// 全程走 Avalonia Transitions（跟随渲染时钟逐帧插值），不再自己用定时器轮询写属性。
    /// </summary>
    public static void FadeThrough(Control? outgoing, Control? incoming, Action? finished = null)
    {
        if (ThemeManager.IsOreUI) { OreMotion.FadeThrough(outgoing, incoming, finished); return; }
        if (incoming is null)
        {
            finished?.Invoke();
            return;
        }

        incoming.Transitions = null;
        incoming.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);

        if (!Enabled || outgoing is null)
        {
            CancelPending(incoming);
            incoming.Opacity = 1;
            incoming.RenderTransform = TransformNone;
            finished?.Invoke();
            return;
        }

        // 旧页可能还挂着上一轮入场的收尾计时器，必须先作废，否则它会把旧页的淡出覆盖回 1。
        int outgoingGeneration = CancelPending(outgoing);

        AnimationState state = BeginAnimation(incoming);
        int generation = state.Generation;

        const int outMs = 90;
        const int inMs = 210;

        outgoing.Transitions = null;
        outgoing.Opacity = 1;
        outgoing.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(outMs),
                Easing = Md3EmphasizedAccelerate,
            },
        };

        incoming.Opacity = 0;
        incoming.RenderTransform = Scale092;

        // 转场期间用位图缓存：新页只栅格化一次，缩放/淡入走位图变换。
        // 记录原值：收尾或被打断时还原，避免把别人的缓存清掉、也避免留下冻住的页面。
        state.PreviousCache = incoming.CacheMode;
        state.BitmapCached = true;
        incoming.CacheMode = BitmapCacheMode;

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrent(outgoing, outgoingGeneration)) return;
            outgoing.Opacity = 0;
        }, DispatcherPriority.Render);

        // 旧内容淡出后再启动新内容，保持 MD3 fade through 的时序。
        DispatcherTimer.RunOnce(() =>
        {
            if (!IsCurrent(incoming, generation)) return;

            incoming.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = Visual.OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(inMs),
                    Easing = Md3EmphasizedDecelerate,
                },
                new TransformOperationsTransition
                {
                    Property = Visual.RenderTransformProperty,
                    Duration = TimeSpan.FromMilliseconds(inMs),
                    Easing = Md3EmphasizedDecelerate,
                },
            };
            incoming.Opacity = 1;
            incoming.RenderTransform = Scale1;
        }, TimeSpan.FromMilliseconds(outMs));

        ScheduleCleanup(outgoing, outgoingGeneration, outMs + inMs + TransitionPaddingMs, () =>
        {
            outgoing.Transitions = null;
            outgoing.Opacity = 0;
            // 旧页的移除挂在旧页自己的收尾上：连续快速切页时新页的入场收尾会被下一次
            // 导航作废，只有旧页这条计时器还认得住自己，不会把页面永久留在 PageHost。
            finished?.Invoke();
        });

        ScheduleCleanup(incoming, generation, outMs + inMs + TransitionPaddingMs, () =>
        {
            incoming.Transitions = null;
            incoming.Opacity = 1;
            incoming.RenderTransform = TransformNone;
            // 转场结束，撤掉位图缓存，页面回到正常渲染路径。
            RestoreCache(incoming, state);
            finished?.Invoke();
        });
    }

    /// <summary>
    /// MD3 fade through 的入场阶段（旧内容已隐藏时用）：内容 210ms 从 92% 缩放淡入，
    /// 对应 MD3 标签内容切换。顶级页面切换请用 FadeThrough。
    /// </summary>
    public static void FadeThroughIn(Control? target)
    {
        if (ThemeManager.IsOreUI) { OreMotion.FadeThroughIn(target); return; }
        if (target is null) return;
        target.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        PlayIn(target, 0, 0, 0.92, 210, Md3EmphasizedDecelerate, fullFade: true);
    }


    /// <summary>
    /// 整块内容淡出 → 执行 <paramref name="swap"/> 替换内容 → 整块淡入。
    /// 用于 OOBE 步骤切换：标题与表单一起淡出淡入，不做位移或缩放。
    /// 连续触发时以最后一次为准，尚未执行的 swap 会随代次作废。
    /// </summary>
    public static void FadeContentSwap(Control? target, Action swap, int milliseconds = 240)
    {
        if (target is null)
        {
            swap();
            return;
        }

        target.Transitions = null;

        if (!Enabled)
        {
            CancelPending(target);
            target.Opacity = 1;
            swap();
            return;
        }

        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        int total = Math.Max(120, milliseconds);
        int outMs = Math.Max(60, total * 2 / 5);
        int inMs = total - outMs;

        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(outMs),
                Easing = Md3EmphasizedAccelerate,
            },
        };

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrent(target, generation)) return;
            target.Opacity = 0;
        }, DispatcherPriority.Render);

        DispatcherTimer.RunOnce(() =>
        {
            if (!IsCurrent(target, generation)) return;

            swap();
            target.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = Visual.OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(inMs),
                    Easing = Md3EmphasizedDecelerate,
                },
            };
            target.Opacity = 1;
        }, TimeSpan.FromMilliseconds(outMs));

        ScheduleCleanup(target, generation, total + TransitionPaddingMs, () =>
        {
            target.Transitions = null;
            target.Opacity = 1;
        });
    }
    // 切页的荡入 / 荡出（标签面板、NekoTabControl 内容）：
    // 引擎在 NekoUI 的 NekoSwing 里，这里只是转发，让启动器侧沿用同一套调用名。
    // 荡入 / 荡出的参数（64px / 20° / 320ms、48px / 14° / 180ms、easeOutCubic、前 45% 淡入）见 NekoSwing。

    // 侧栏（NekoSideView）切页一律走 NekoPush 的推页动画：NekoSideView 内置内容区自己驱动，
    // 仍然自己管面板的宿主（设置页的分栏栈、音乐页的三栏）通过下面的转发走同一套引擎，
    // 保证全项目侧栏切页是同一个手感。参数见 NekoPush。

    /// <summary>
    /// 切页荡入：内容带透视地从侧面荡进来转向正面，前 45% 完成淡入，所以能看清"荡"的过程。320ms。
    /// 控件正在荡出时（荡出到一半被切回来）从当前姿态接力折返，不会先闪回正面再荡入。
    /// </summary>
    public static void SwingIn(Control? target, int direction = 1, int milliseconds = 320)
    {
        if (ThemeManager.IsOreUI) { OreMotion.SwingIn(target, direction >= 0, milliseconds); return; }
        NekoSwing.In(target, direction, milliseconds);
    }

    /// <summary>
    /// 切页荡出：内容顺着切页方向带透视地荡出去并淡出，180ms，位移和透明度同步走完。
    /// 正在荡入时被切走则从当前姿态接力。结束后保持隐藏姿态，
    /// <paramref name="finished"/> 用来把控件真正藏起来（IsVisible=false）。
    /// </summary>
    public static void SwingOut(Control? target, int direction = 1, Action? finished = null, int milliseconds = 180)
    {
        if (ThemeManager.IsOreUI) { OreMotion.SwingOut(target, direction >= 0, milliseconds, finished); return; }
        NekoSwing.Out(target, direction, finished, milliseconds);
    }

    /// <summary>
    /// 叠放在同一格的两个标签面板交叉切换：旧页顺着方向荡出淡出，新页从另一侧荡入淡入，两页叠在一起。
    /// 用于实例详情 / 服务器详情这类把所有面板放在同一个 Grid 格子里的标签页。
    /// 其它面板的隐藏与 ZIndex 归零由调用方负责。
    /// </summary>
    public static void SwingSwap(Control? outgoing, Control? incoming, int direction, int milliseconds = 320)
    {
        if (ThemeManager.IsOreUI) { OreMotion.SwingSwap(outgoing, incoming, direction >= 0); return; }
        NekoSwing.Swap(outgoing, incoming, direction, milliseconds);
    }

    /// <summary>侧栏切页推入：内容从导航方向推入并淡入，300ms。</summary>
    public static void PushIn(Control? target, int direction = 1, int milliseconds = 300)
    {
        if (ThemeManager.IsOreUI) { OreMotion.PushIn(target, direction >= 0, milliseconds); return; }
        NekoPush.In(target, direction, milliseconds);
    }

    /// <summary>侧栏切页推走：内容顺着导航方向被推走并淡出，180ms。</summary>
    public static void PushOut(Control? target, int direction = 1, Action? finished = null, int milliseconds = 180)
    {
        if (ThemeManager.IsOreUI) { OreMotion.PushOut(target, direction >= 0, milliseconds, finished); return; }
        NekoPush.Out(target, direction, finished, milliseconds);
    }

    /// <summary>叠放在同一格的两个侧栏页面交叉推页：旧页被推走并淡出，新页从导航方向推入。</summary>
    public static void PushSwap(Control? outgoing, Control? incoming, int direction, int milliseconds = 300,
        Action? outgoingHidden = null)
    {
        if (ThemeManager.IsOreUI) { OreMotion.PushSwap(outgoing, incoming, direction >= 0, outgoingHidden); return; }
        NekoPush.Swap(outgoing, incoming, direction, milliseconds, outgoingHidden);
    }

    private static void PlayIn(Control? target, double offsetX, double offsetY, double fromScale,
        int milliseconds, Easing easing, bool fullFade = false)
    {
        if (target is null) return;

        int duration = Math.Max(60, milliseconds);

        target.Transitions = null;

        if (!Enabled)
        {
            CancelPending(target);
            target.Opacity = 1;
            target.RenderTransform = TransformNone;
            return;
        }

        // 同一个控件上重启动画时，让上一轮的收尾计时器自行退出。
        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        // 起点必须和终点结构一致（translate + scale），TransformOperationsTransition 才能逐项插值。
        target.Opacity = 0;
        target.RenderTransform = MakeTransform(offsetX, offsetY, fromScale);

        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = fullFade ? easing : new LeadingFadeEasing(easing),
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = easing,
            },
        };

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrent(target, generation)) return;
            target.Opacity = 1;
            target.RenderTransform = MakeTransform(0, 0, 1);
        }, DispatcherPriority.Render);

        ScheduleCleanup(target, generation, duration + TransitionPaddingMs, () =>
        {
            target.Transitions = null;
            target.Opacity = 1;
            target.RenderTransform = TransformNone;
        });
    }

    private static TransformOperations MakeTransform(double offsetX, double offsetY, double scale) =>
        TransformOperations.Parse(
            $"translate({Number(offsetX)}px, {Number(offsetY)}px) scale({Number(scale)})");

    public static void PopIn(Control? target, double fromScale = 0.86, double offsetY = 18, int milliseconds = 220)
    {
        if (ThemeManager.IsOreUI) { OreMotion.PlayIn(target, offsetY, milliseconds); return; }
        PlayIn(target, 0, offsetY, fromScale, milliseconds, new CubicEaseOut());
    }

    /// <summary>
    /// 弹簧入场：整体从 <paramref name="fromScale"/> 带着 <paramref name="offsetY"/> 的位移弹到原位，
    /// 位移 / 缩放走满全程并带过冲回弹，透明度只用前 40% 的时间淡入（弹的过程始终看得见）。
    /// </summary>
    public static void PopInSpring(Control? target, double fromScale = 0.78, double offsetY = 30, int milliseconds = 460)
    {
        if (ThemeManager.IsOreUI) { OreMotion.PlayIn(target, offsetY, milliseconds); return; }
        if (target is null) return;

        int duration = Math.Max(160, milliseconds);
        target.Transitions = null;

        if (!Enabled)
        {
            CancelPending(target);
            target.Opacity = 1;
            target.RenderTransform = TransformNone;
            return;
        }

        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        target.Opacity = 0;
        target.RenderTransform = MakeTransform(0, offsetY, fromScale);

        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(Math.Max(60, (int)(duration * 0.4))),
                Easing = new CubicEaseOut(),
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = Spring,
            },
        };

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrent(target, generation)) return;
            target.Opacity = 1;
            target.RenderTransform = MakeTransform(0, 0, 1);
        }, DispatcherPriority.Render);

        ScheduleCleanup(target, generation, duration + TransitionPaddingMs, () =>
        {
            target.Transitions = null;
            target.Opacity = 1;
            target.RenderTransform = TransformNone;
        });
    }

    /// <summary>只淡入透明度（遮罩 / 辉光层用），结束后停在完全不透明。</summary>
    public static void FadeIn(Control? target, int milliseconds = 180)
    {
        if (ThemeManager.IsOreUI) { OreMotion.FadeIn(target, milliseconds); return; }
        if (target is null) return;

        int duration = Math.Max(60, milliseconds);
        target.Transitions = null;

        if (!Enabled)
        {
            CancelPending(target);
            target.Opacity = 1;
            return;
        }

        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        target.Opacity = 0;
        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = new CubicEaseOut(),
            },
        };

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrent(target, generation)) return;
            target.Opacity = 1;
        }, DispatcherPriority.Render);

        ScheduleCleanup(target, generation, duration + TransitionPaddingMs, () =>
        {
            target.Transitions = null;
            target.Opacity = 1;
        });
    }

    /// <summary>只淡出透明度，结束后保持 0（控件真正隐藏由调用方负责）。</summary>
    public static void FadeOut(Control? target, int milliseconds = 140)
    {
        if (ThemeManager.IsOreUI) { OreMotion.FadeOut(target, milliseconds); return; }
        if (target is null) return;

        int duration = Math.Max(60, milliseconds);
        target.Transitions = null;

        if (!Enabled)
        {
            CancelPending(target);
            target.Opacity = 0;
            return;
        }

        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = new CubicEaseIn(),
            },
        };
        target.Opacity = 0;

        ScheduleCleanup(target, generation, duration + TransitionPaddingMs, () =>
        {
            target.Transitions = null;
            target.Opacity = 0;
        });
    }

    /// <summary>
    /// 辉光层：先冲到全亮再慢慢落到 <paramref name="settle"/>，开场有一圈会呼吸的光。
    /// </summary>
    public static void GlowIn(Control? target, double settle = 0.5, int milliseconds = 520)
    {
        if (target is null) return;

        double rest = Math.Clamp(settle, 0d, 1d);
        target.Transitions = null;

        if (!Enabled)
        {
            CancelPending(target);
            target.Opacity = rest;
            return;
        }

        int total = Math.Max(180, milliseconds);
        int rise = Math.Max(60, total / 3);
        int fall = total - rise;

        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        target.Opacity = 0;
        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(rise),
                Easing = new CubicEaseOut(),
            },
        };

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrent(target, generation)) return;
            target.Opacity = 1;
        }, DispatcherPriority.Render);

        DispatcherTimer.RunOnce(() =>
        {
            if (!IsCurrent(target, generation)) return;

            target.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = Visual.OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(fall),
                    Easing = new CubicEaseInOut(),
                },
            };
            target.Opacity = rest;

            ScheduleCleanup(target, generation, fall + TransitionPaddingMs, () =>
            {
                target.Transitions = null;
                target.Opacity = rest;
            });
        }, TimeSpan.FromMilliseconds(rise));
    }

    /// <summary>
    /// 从左往右错峰滑入：每一项先停在左侧 <paramref name="offsetX"/> 处并透明，
    /// 到自己的拍点再带弹簧位移滑回原位。全部走 DispatcherTimer / 渲染优先级，不离开 UI 线程。
    /// <paramref name="initialDelay"/> 用来让内容等外层面板先到位。
    /// </summary>
    public static void StaggerFromLeft(IEnumerable<Control?> targets, int step = 28, int milliseconds = 320,
        double offsetX = -26, int initialDelay = 0, double offsetY = 0)
    {
        var items = new List<Control>();
        foreach (var target in targets)
        {
            if (target is not null) items.Add(target);
        }

        if (ThemeManager.IsOreUI) { OreMotion.StaggerFromLeft(items, step); return; }
        if (items.Count > 1) step = Math.Min(step, Math.Max(6, 420 / (items.Count - 1)));

        var delay = Math.Max(0, initialDelay);
        foreach (var target in items)
        {
            if (!Enabled)
            {
                CancelPending(target);
                target.Transitions = null;
                target.Opacity = 1;
                target.RenderTransform = TransformNone;
                continue;
            }

            AnimationState state = BeginAnimation(target);
            int generation = state.Generation;
            int startDelay = delay;

            target.Transitions = null;
            target.Opacity = 0;
            target.RenderTransform = ParseOrIdentity($"translate({Number(offsetX)}px, {Number(offsetY)}px) scale(0.96)");

            if (startDelay <= 0)
            {
                RevealRow(target, generation, milliseconds);
            }
            else
            {
                DispatcherTimer.RunOnce(() => RevealRow(target, generation, milliseconds),
                    TimeSpan.FromMilliseconds(startDelay));
            }

            delay += step;
        }
    }

    private static void RevealRow(Control target, int generation, int milliseconds)
    {
        if (!IsCurrent(target, generation)) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrent(target, generation)) return;

            target.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = Visual.OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(milliseconds),
                    Easing = new CubicEaseOut(),
                },
                new TransformOperationsTransition
                {
                    Property = Visual.RenderTransformProperty,
                    Duration = TimeSpan.FromMilliseconds(milliseconds),
                    Easing = Spring,
                },
            };
            target.Opacity = 1;
            target.RenderTransform = TranslateIdentity;

            ScheduleCleanup(target, generation, milliseconds + TransitionPaddingMs, () =>
            {
                target.Transitions = null;
                target.Opacity = 1;
                target.RenderTransform = TransformNone;
            });
        }, DispatcherPriority.Render);
    }

    /// <summary>
    /// 抽屉弹入：从右侧 <paramref name="offsetX"/> 处带着轻微缩小弹到原位，
    /// 位移 / 缩放走弹簧缓动（过冲后回落），透明度在前 40% 淡入。
    /// </summary>
    public static void DrawerPopIn(Control? target, double offsetX = 380, int milliseconds = 460)
    {
        if (ThemeManager.IsOreUI) { OreMotion.DrawerPopIn(target); return; }
        if (target is null) return;

        int duration = Math.Max(160, milliseconds);
        target.Transitions = null;

        if (!Enabled)
        {
            CancelPending(target);
            target.Opacity = 1;
            target.RenderTransform = TransformNone;
            return;
        }

        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        target.Opacity = 0;
        target.RenderTransform = ParseOrIdentity(
            $"translate({Number(offsetX)}px, 0px) scale(0.97)");

        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(Math.Max(60, (int)(duration * 0.4))),
                Easing = new CubicEaseOut(),
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = SoftSpring,
            },
        };

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrent(target, generation)) return;
            target.Opacity = 1;
            target.RenderTransform = TranslateIdentity;
        }, DispatcherPriority.Render);

        ScheduleCleanup(target, generation, duration + TransitionPaddingMs, () =>
        {
            target.Transitions = null;
            target.Opacity = 1;
            target.RenderTransform = TransformNone;
        });
    }

    /// <summary>抽屉缩回：往右退出并略微缩小、淡出。</summary>
    public static void DrawerPopOut(Control? target, double offsetX = 380, int milliseconds = 240)
    {
        if (ThemeManager.IsOreUI) { OreMotion.DrawerPopOut(target); return; }
        if (!Enabled || target is null) return;

        int duration = Math.Max(60, milliseconds);
        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = new CubicEaseIn(),
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = new CubicEaseIn(),
            },
        };

        target.Opacity = 0;
        target.RenderTransform = ParseOrIdentity(
            $"translate({Number(offsetX)}px, 0px) scale(0.97)");

        ScheduleTransitionCleanup(target, generation, duration);
    }

    public static void PopOut(Control? target, double toScale = 0.9, double offsetY = 14, int milliseconds = 150)
    {
        if (ThemeManager.IsOreUI) { OreMotion.PlayOut(target, offsetY, milliseconds); return; }
        if (!Enabled || target is null) return;

        int duration = Math.Max(60, milliseconds);
        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = new CubicEaseIn(),
            },
        };

        target.Opacity = 0;
        target.RenderTransform = TransformOperations.Parse(
            $"translate(0px, {offsetY.ToString(System.Globalization.CultureInfo.InvariantCulture)}px) scale({toScale.ToString(System.Globalization.CultureInfo.InvariantCulture)})");

        ScheduleTransitionCleanup(target, generation, duration);
    }

    public static void PopFrom(Control? target, RelativePoint origin, double fromScale = 0.82, int milliseconds = 220)
    {
        if (ThemeManager.IsOreUI) { OreMotion.PlayIn(target, 0, milliseconds); return; }
        if (target is null || !Enabled) return;

        target.RenderTransformOrigin = origin;
        PlayIn(target, 0, 0, fromScale, milliseconds, new CubicEaseOut());
    }

    public static void PopOutFrom(Control? target, RelativePoint origin, double toScale = 0.88, int milliseconds = 150)
    {
        if (ThemeManager.IsOreUI) { OreMotion.PlayOut(target, 0, milliseconds); return; }
        if (!Enabled || target is null) return;

        target.RenderTransformOrigin = origin;

        int duration = Math.Max(60, milliseconds);
        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = new CubicEaseIn(),
            },
        };

        target.Opacity = 0;
        target.RenderTransform = TransformOperations.Parse(
            $"translate(0px, 0px) scale({toScale.ToString(System.Globalization.CultureInfo.InvariantCulture)})");

        ScheduleTransitionCleanup(target, generation, duration);
    }

    public static void FadeSwap(Control? target, int milliseconds = 150)
    {
        if (ThemeManager.IsOreUI) { OreMotion.FadeIn(target, milliseconds); return; }
        PlayIn(target, 0, 0, 1, milliseconds, new CubicEaseOut());
    }

    public static void Reset(Control? target)
    {
        if (target is null) return;
        CancelPending(target);
        // 进行中的荡入 / 荡出、推页也要一起作废，否则它会继续往同一个控件上写姿态。
        NekoSwing.Reset(target);
        NekoPush.Reset(target);
        OreMotion.Reset(target);
        target.Transitions = null;
        target.Opacity = 1;
        target.RenderTransform = TransformNone;
    }

    public static void FadeSlideOut(Control? target, double toScale = 0.96, double offsetY = 6,
        int milliseconds = 150)
    {
        if (ThemeManager.IsOreUI) { OreMotion.PlayOut(target, offsetY, milliseconds); return; }
        if (target is null) return;

        if (!Enabled)
        {
            CancelPending(target);
            target.Transitions = null;
            target.Opacity = 0;
            return;
        }

        int duration = Math.Max(60, milliseconds);
        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        target.Transitions = BuildTransitions(duration, new CubicEaseIn());
        target.Opacity = 0;
        target.RenderTransform = ParseOrIdentity(
            $"translate(0px, {Number(offsetY)}px) scale({Number(toScale)})");

        ScheduleTransitionCleanup(target, generation, duration);
    }

    public static void Pulse(Control? target, double peak = 1.22, int milliseconds = 220)
    {
        if (!Enabled || target is null) return;

        int half = Math.Max(60, milliseconds / 2);
        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        target.Transitions = new Transitions
        {
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(half),
                Easing = new CubicEaseOut(),
            },
        };
        target.RenderTransform = ParseOrIdentity($"scale({Number(peak)})");

        DispatcherTimer.RunOnce(() =>
        {
            if (!IsCurrent(target, generation)) return;
            target.RenderTransform = Scale1;
            ScheduleCleanup(target, generation, half + TransitionPaddingMs, () =>
            {
                target.Transitions = null;
                target.RenderTransform = TransformNone;
            });
        }, TimeSpan.FromMilliseconds(half));
    }

    public static void Stagger(IEnumerable<Control?> targets, int step = 45, int milliseconds = 190,
        double offsetY = 8)
    {
        var items = new List<Control>();
        foreach (var target in targets)
        {
            if (target is not null) items.Add(target);
        }

        if (ThemeManager.IsOreUI) { OreMotion.Stagger(items, step); return; }
        if (items.Count > 1) step = Math.Min(step, Math.Max(6, 400 / (items.Count - 1)));

        var delay = 0;
        foreach (var target in items)
        {
            if (!Enabled)
            {
                CancelPending(target);
                target.Transitions = null;
                target.Opacity = 1;
                continue;
            }

            CancelPending(target);
            target.Transitions = null;
            target.Opacity = 0;
            target.RenderTransform = ParseOrIdentity(
                $"translateY({Number(offsetY)}px) scale(0.99)");
            // 即发即忘但观察异常，避免未观察异常；控件存活检查在 RevealLaterAsync 内部。
            // 记录调用时是否已上树：从未上树的控件仍要恢复可见，不能被存活检查误跳过。
            bool checkAlive = TopLevel.GetTopLevel(target) is not null;
            _ = RevealLaterAsync(target, delay, milliseconds, checkAlive).ContinueWith(
                static t => { _ = t.Exception; }, TaskScheduler.Default);
            delay += step;
        }
    }

    private static async Task RevealLaterAsync(
        Control target, int delay, int milliseconds, bool checkAlive)
    {
        try
        {
            if (delay > 0) await Task.Delay(delay);

            if (checkAlive && !IsAlive(target)) return;
            target.Transitions = BuildTransitions(milliseconds, new CubicEaseOut());
            target.Opacity = 1;
            target.RenderTransform = TranslateYIdentity;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine("[ui-animation] RevealLater: " + exception.Message);
        }
    }

    public static async Task SetExpandedAsync(Control? target, bool expanded, int milliseconds = 200)
    {
        if (target is null) return;

        if (!Enabled)
        {
            target.IsVisible = expanded;
            target.Height = double.NaN;
            return;
        }

        if (expanded)
        {
            target.IsVisible = true;
            target.Height = double.NaN;
            double full = target.Bounds.Height;
            if (full <= 0)
            {
                target.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                full = target.DesiredSize.Height;
            }

            if (full <= 0)
            {
                target.Height = double.NaN;
                return;
            }

            target.Height = 0;
            target.Transitions = BuildTransitions(milliseconds, new CubicEaseOut());
            await Task.Delay(LayoutSettleMs);
            target.Height = full;
            await Task.Delay(milliseconds + TransitionPaddingMs);
            target.Transitions = null;
            target.Height = double.NaN;
            return;
        }

        double current = target.Bounds.Height;
        if (current <= 0)
        {
            target.IsVisible = false;
            target.Height = double.NaN;
            return;
        }

        target.Height = current;
        target.Transitions = BuildTransitions(milliseconds, new CubicEaseIn());
        await Task.Delay(LayoutSettleMs);
        target.Height = 0;
        await Task.Delay(milliseconds + TransitionPaddingMs);
        target.Transitions = null;
        target.IsVisible = false;
        target.Height = double.NaN;
    }

    private static Transitions BuildTransitions(int milliseconds, Easing easing) => new()
    {
        new DoubleTransition
        {
            Property = Visual.OpacityProperty,
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            Easing = easing,
        },
        new TransformOperationsTransition
        {
            Property = Visual.RenderTransformProperty,
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            Easing = easing,
        },
    };

    private static TransformOperations ParseOrIdentity(string value)
    {
        try
        {
            return TransformOperations.Parse(value);
        }
        catch
        {
            return TranslateIdentity;
        }
    }

    private static string Number(double value) =>
        value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static bool IsAlive(Control? target) =>
        target is not null && TopLevel.GetTopLevel(target) is not null;

    /// <summary>作废该控件上排队中的收尾逻辑，并返回新的动画代次。</summary>
    private static int CancelPending(Control target)
    {
        AnimationState state = States.GetOrCreateValue(target);
        state.Generation++;
        state.Cleanup?.Stop();
        state.Cleanup = null;

        // 收尾被作废时位图缓存也必须还原：否则页面会永远停在缓存里，不再刷新内容。
        RestoreCache(target, state);
        return state.Generation;
    }

    /// <summary>把位图缓存还原成动画开始前的原值。</summary>
    private static void RestoreCache(Control target, AnimationState state)
    {
        if (!state.BitmapCached) return;
        state.BitmapCached = false;
        target.CacheMode = state.PreviousCache;
        state.PreviousCache = null;
    }

    private static AnimationState BeginAnimation(Control target)
    {
        CancelPending(target);
        return States.GetOrCreateValue(target);
    }

    private static bool IsCurrent(Control target, int generation) =>
        States.TryGetValue(target, out AnimationState? state) && state.Generation == generation;

    private static void ScheduleCleanup(Control target, int generation, int delayMilliseconds, Action cleanup)
    {
        if (!States.TryGetValue(target, out AnimationState? state)) return;

        // 动画收尾计时器每次动画都会新建一个、跑完即弃：不登记到诊断表里，
        // 否则高频动画会把登记表变成热点（这里只需要保证动画本身不被拖慢）。
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMilliseconds)),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!IsCurrent(target, generation)) return;
            state.Cleanup = null;
            cleanup();
        };
        state.Cleanup = timer;
        timer.Start();
    }

    /// <summary>出场动画结束后只摘掉 Transitions，保留动画终值（隐藏状态）。</summary>
    private static void ScheduleTransitionCleanup(Control target, int generation, int milliseconds)
    {
        ScheduleCleanup(target, generation, milliseconds + TransitionPaddingMs, () =>
        {
            target.Transitions = null;
        });
    }
}
