using System;
using System.Collections.Generic;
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

namespace Mofumofu.Launcher.Services;

public static class UiAnimations
{
    private const int LayoutSettleMs = 16;
    private const int TransitionPaddingMs = 30;

    public static bool Enabled { get; set; } = true;

    /// <summary>
    /// 每个控件的动画代次。用弱引用表，页面被回收后不会把整棵可视树留在静态字典里。
    /// 新动画开始时代次 +1，旧的收尾计时器看到代次不匹配就直接退出，避免两个动画抢写属性。
    /// </summary>
    private static readonly ConditionalWeakTable<Control, AnimationState> States = new();

    private sealed class AnimationState
    {
        public int Generation;
        public DispatcherTimer? Cleanup;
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

    public static void FadeSlideIn(Control? target, double fromScale = 0.985, double offsetY = 8, int milliseconds = 190)
    {
        PlayIn(target, 0, offsetY, fromScale, milliseconds, new CubicEaseOut());
    }

    public static void SlideInFromRight(Control? target, double offsetX = 56, int milliseconds = 260)
    {
        PlayIn(target, offsetX, 0, 1, milliseconds, new SplineEasing(new KeySpline(0.16, 1, 0.3, 1)));
    }

    /// <summary>
    /// MD3 fade through：旧内容先 90ms 淡出（emphasized accelerate），新内容再 210ms
    /// 从 92% 缩放淡入（emphasized decelerate）。用于顶级页面与标签内容切换；
    /// 侧栏 NekoSideView 的切页保留 SlideTiltIn 的偏转动画。
    /// 全程走 Avalonia Transitions（跟随渲染时钟逐帧插值），不再自己用定时器轮询写属性。
    /// </summary>
    public static void FadeThrough(Control? outgoing, Control? incoming, Action? finished = null)
    {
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
            incoming.RenderTransform = TransformOperations.Parse("none");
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
        incoming.RenderTransform = TransformOperations.Parse("scale(0.92)");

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
            incoming.RenderTransform = TransformOperations.Parse("scale(1)");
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
            incoming.RenderTransform = TransformOperations.Parse("none");
            finished?.Invoke();
        });
    }

    /// <summary>
    /// MD3 fade through 的入场阶段（旧内容已隐藏时用）：内容 210ms 从 92% 缩放淡入，
    /// 对应 MD3 标签内容切换。顶级页面切换请用 FadeThrough。
    /// </summary>
    public static void FadeThroughIn(Control? target)
    {
        if (target is null) return;
        target.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        PlayIn(target, 0, 0, 0.92, 210, Md3EmphasizedDecelerate, fullFade: true);
    }

    private static TransformOperations MakeCardTransform(double offsetX, double degrees) =>
        TransformOperations.Parse(
            $"translate({Number(offsetX)}px, 0px) rotate({Number(degrees)}deg)");

    /// <summary>
    /// 侧栏开页（仅 NekoSideView 使用）：内容面板保留左右横移并带 20° 偏转切入，
    /// 侧栏本身不动。其他场景请用 MD3 的 FadeThrough / FadeThroughIn。
    /// </summary>
    public static void SlideTiltIn(Control? target, int direction = 1, int milliseconds = 240)
    {
        if (target is null) return;

        target.Transitions = null;
        target.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);

        if (!Enabled)
        {
            CancelPending(target);
            target.Opacity = 1;
            target.RenderTransform = TransformOperations.Parse("none");
            return;
        }

        AnimationState state = BeginAnimation(target);
        int generation = state.Generation;

        double sign = direction >= 0 ? 1 : -1;
        int duration = Math.Max(60, milliseconds);

        target.Opacity = 0;
        target.RenderTransform = MakeCardTransform(sign * 22, sign * 20);
        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = new CubicEaseOut(),
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(duration),
                Easing = new CubicEaseOut(),
            },
        };

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrent(target, generation)) return;
            target.Opacity = 1;
            target.RenderTransform = MakeCardTransform(0, 0);
        }, DispatcherPriority.Render);

        ScheduleCleanup(target, generation, duration + TransitionPaddingMs, () =>
        {
            target.Transitions = null;
            target.Opacity = 1;
            target.RenderTransform = TransformOperations.Parse("none");
        });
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
            target.RenderTransform = TransformOperations.Parse("none");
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
            target.RenderTransform = TransformOperations.Parse("none");
        });
    }

    private static TransformOperations MakeTransform(double offsetX, double offsetY, double scale) =>
        TransformOperations.Parse(
            $"translate({Number(offsetX)}px, {Number(offsetY)}px) scale({Number(scale)})");

    public static void PopIn(Control? target, double fromScale = 0.86, double offsetY = 18, int milliseconds = 220)
    {
        PlayIn(target, 0, offsetY, fromScale, milliseconds, new CubicEaseOut());
    }

    public static void PopOut(Control? target, double toScale = 0.9, double offsetY = 14, int milliseconds = 150)
    {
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
        if (target is null || !Enabled) return;

        target.RenderTransformOrigin = origin;
        PlayIn(target, 0, 0, fromScale, milliseconds, new CubicEaseOut());
    }

    public static void PopOutFrom(Control? target, RelativePoint origin, double toScale = 0.88, int milliseconds = 150)
    {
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
        PlayIn(target, 0, 0, 1, milliseconds, new CubicEaseOut());
    }

    public static void Reset(Control? target)
    {
        if (target is null) return;
        CancelPending(target);
        target.Transitions = null;
        target.Opacity = 1;
        target.RenderTransform = TransformOperations.Parse("none");
    }

    public static void FadeSlideOut(Control? target, double toScale = 0.96, double offsetY = 6,
        int milliseconds = 150)
    {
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
            target.RenderTransform = ParseOrIdentity("scale(1)");
            ScheduleCleanup(target, generation, half + TransitionPaddingMs, () =>
            {
                target.Transitions = null;
                target.RenderTransform = ParseOrIdentity("none");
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
            target.RenderTransform = ParseOrIdentity("translateY(0px) scale(1)");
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
            return TransformOperations.Parse("translate(0px, 0px) scale(1)");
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
        return state.Generation;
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
