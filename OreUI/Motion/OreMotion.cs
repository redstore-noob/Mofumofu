using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace OreUI.Motion;

/// <summary>
/// OreUI 动效原语：快淡入淡出、带台阶感的位移动画、逐个错峰的列表入场。
/// 与 NekoUI 的弹簧/缩放风格不同，位移与变换一律用 <see cref="OreSteppedEasing"/> 做量化台阶。
/// </summary>
public static class OreMotion
{
    public const int FastMs = 100;
    public const int NormalMs = 160;
    public const int SlowMs = 240;
    public const int PageMs = 220;
    public const int StaggerStepMs = 24;

    public static bool Enabled { get; set; } = true;

    private const string IdentityTransform = "translate(0px, 0px)";
    private static readonly TransformOperations Identity = TransformOperations.Parse(IdentityTransform);

    private static readonly ConditionalWeakTable<Visual, AnimationHandle> Handles = new();

    private sealed class AnimationHandle
    {
        public int Version;
        public DispatcherTimer? Timer;
        public bool HitTestSuppressed;
    }

    private static AnimationHandle HandleOf(Visual target) => Handles.GetOrCreateValue(target);

    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static TransformOperations Parse(string value) =>
        string.IsNullOrEmpty(value) ? Identity : TransformOperations.Parse(value);

    /// <summary>取消控制上未完成的 Ore 动效并恢复终态（不碰可见性）。</summary>
    public static void Reset(Visual? target)
    {
        if (target is null) return;

        var handle = HandleOf(target);
        handle.Version++;
        handle.Timer?.Stop();
        handle.Timer = null;
        target.Transitions = null;
        target.Opacity = 1;
        target.RenderTransform = Identity;
        // 交叉推页期间旧页被临时关闭命中测试；Reset 打断后必须还原，否则下次显示出来点不动。
        if (handle.HitTestSuppressed)
        {
            handle.HitTestSuppressed = false;
            SetHitTestVisible(target, true);
        }
    }

    private static void SetHitTestVisible(Visual target, bool value)
    {
        if (target is InputElement input) input.IsHitTestVisible = value;
    }

    public static void PlayIn(Visual? target, double offsetY = 8, int? milliseconds = null, Action? finished = null)
    {
        if (target is null)
        {
            finished?.Invoke();
            return;
        }

        Run(target, milliseconds ?? NormalMs, 0, 1,
            $"translateY({F(offsetY)}px)", IdentityTransform, null, 0, finished);
    }

    public static void PlayOut(Visual? target, double offsetY = 8, int? milliseconds = null, Action? finished = null)
    {
        if (target is null)
        {
            finished?.Invoke();
            return;
        }

        Run(target, milliseconds ?? NormalMs, target.Opacity, 0,
            IdentityTransform, $"translateY({F(offsetY)}px)", null, 0, finished);
    }

    public static void FadeIn(Visual? target, int? milliseconds = null, Action? finished = null)
    {
        if (target is null) { finished?.Invoke(); return; }
        Run(target, milliseconds ?? FastMs, 0, 1, IdentityTransform, IdentityTransform, null, 0, finished);
    }

    public static void FadeOut(Visual? target, int? milliseconds = null, Action? finished = null)
    {
        if (target is null) { finished?.Invoke(); return; }
        Run(target, milliseconds ?? FastMs, target.Opacity, 0, IdentityTransform, IdentityTransform, null, 0, finished);
    }

    /// <summary>旧页面先快速淡出，新页面滞后 70ms 以台阶位移动画进场。</summary>
    public static void FadeThrough(Visual? outgoing, Visual? incoming, Action? finished = null)
    {
        if (!Enabled)
        {
            Reset(outgoing);
            Reset(incoming);
            finished?.Invoke();
            return;
        }

        if (outgoing is not null)
        {
            Run(outgoing, 90, outgoing.Opacity, 0, IdentityTransform, IdentityTransform, null, 0, null);
        }

        if (incoming is not null)
        {
            Run(incoming, NormalMs, 0, 1,
                $"translateY(10px) scale(0.99)", IdentityTransform, null, 70, finished);
        }
        else
        {
            finished?.Invoke();
        }
    }

    public static void FadeThroughIn(Visual? incoming, Action? finished = null) =>
        FadeThrough(null, incoming, finished);

    public static void FadeSwap(Visual? outgoing, Visual? incoming, Action? finished = null) =>
        FadeThrough(outgoing, incoming, finished);

    public static void PushIn(Visual? target, bool fromRight = true, int? milliseconds = null, Action? finished = null)
    {
        if (target is null) { finished?.Invoke(); return; }
        var direction = fromRight ? 1 : -1;
        Run(target, milliseconds ?? PageMs, 0, 1,
            $"translateX({F(36 * direction)}px)", IdentityTransform, null, 0, finished);
    }

    public static void PushOut(Visual? target, bool toLeft = true, int? milliseconds = null, Action? finished = null)
    {
        if (target is null) { finished?.Invoke(); return; }
        var direction = toLeft ? -1 : 1;
        Run(target, milliseconds ?? PageMs, target.Opacity, 0,
            IdentityTransform, $"translateX({F(36 * direction)}px)", null, 0, finished);
    }

    public static void PushSwap(Visual? outgoing, Visual? incoming, bool forward = true, Action? finished = null)
    {
        if (incoming is null) return;

        if (outgoing is null || ReferenceEquals(outgoing, incoming))
        {
            HandleOf(incoming).HitTestSuppressed = false;
            SetHitTestVisible(incoming, true);
            PushIn(incoming, forward, PageMs, null);
            return;
        }

        outgoing.ZIndex = 0;
        incoming.ZIndex = 1;
        HandleOf(incoming).HitTestSuppressed = false;
        SetHitTestVisible(incoming, true);

        if (!Enabled || !outgoing.IsVisible)
        {
            Reset(outgoing);
            outgoing.IsVisible = false;
            PushIn(incoming, forward, PageMs, null);
            return;
        }

        // 推走的旧页在过渡期间不接收指针输入：新页带位移且半透明，边缘露出的旧页按钮不应被误触。
        SetHitTestVisible(outgoing, false);
        var outgoingHandle = HandleOf(outgoing);
        outgoingHandle.HitTestSuppressed = true;

        PushOut(outgoing, forward, PageMs, () =>
        {
            outgoing.IsVisible = false;
            SetHitTestVisible(outgoing, true);
            outgoingHandle.HitTestSuppressed = false;
            finished?.Invoke();
        });
        PushIn(incoming, forward, PageMs, null);
    }

    public static void SwingIn(Visual? target, bool fromRight = true, int? milliseconds = null, Action? finished = null) =>
        PushIn(target, fromRight, milliseconds, finished);

    public static void SwingOut(Visual? target, bool toLeft = true, int? milliseconds = null, Action? finished = null) =>
        PushOut(target, toLeft, milliseconds, finished);

    public static void SwingSwap(Visual? outgoing, Visual? incoming, bool forward = true, Action? finished = null) =>
        PushSwap(outgoing, incoming, forward, finished);

    public static void DrawerPopIn(Visual? target, Action? finished = null)
    {
        if (target is null) { finished?.Invoke(); return; }
        Run(target, PageMs, 0, 1, "translateX(-24px) scale(0.98)", IdentityTransform, null, 0, finished);
    }

    public static void DrawerPopOut(Visual? target, Action? finished = null)
    {
        if (target is null) { finished?.Invoke(); return; }
        Run(target, FastMs + 40, target.Opacity, 0, IdentityTransform, "translateX(-24px) scale(0.98)", null, 0, finished);
    }

    public static void GlowIn(Visual? target, Action? finished = null)
    {
        if (target is null) { finished?.Invoke(); return; }
        Run(target, NormalMs, 0, 1, "scale(1.04)", IdentityTransform, null, 0, finished);
    }

    public static void Stagger(IEnumerable<Visual>? items, int stepMs = StaggerStepMs, Action? finished = null) =>
        RunStaggered(items, stepMs, "translateY(8px)", finished);

    public static void StaggerFromLeft(IEnumerable<Visual>? items, int stepMs = StaggerStepMs, Action? finished = null) =>
        RunStaggered(items, stepMs, "translateX(-10px)", finished);

    private static void RunStaggered(IEnumerable<Visual>? items, int stepMs, string fromTransform, Action? finished)
    {
        if (items is null)
        {
            finished?.Invoke();
            return;
        }

        var list = new List<Visual>(items);
        if (list.Count == 0)
        {
            finished?.Invoke();
            return;
        }

        // 每一项都要完成后才能触发收尾：不可见 / 未挂载的项会同步完成，
        // 不能因为末项提前收尾就打断仍在播放的前面几项。
        var remaining = list.Count;
        void OnItemFinished()
        {
            remaining--;
            if (remaining == 0) finished?.Invoke();
        }

        for (var i = 0; i < list.Count; i++)
        {
            Run(list[i], NormalMs, 0, 1,
                fromTransform, IdentityTransform, null, i * stepMs, OnItemFinished);
        }
    }

    private static void Run(
        Visual target,
        int durationMs,
        double fromOpacity,
        double toOpacity,
        string fromTransform,
        string toTransform,
        Easing? easing,
        int delayMs,
        Action? finished)
    {
        var handle = HandleOf(target);
        var version = ++handle.Version;
        handle.Timer?.Stop();
        handle.Timer = null;

        void Complete()
        {
            if (handle.Version != version) return;
            target.Transitions = null;
            target.Opacity = toOpacity;
            target.RenderTransform = Parse(toTransform);
            target.RenderTransformOrigin = RelativePoint.Center;
            finished?.Invoke();
        }

        if (!Enabled || durationMs <= 0 || !target.IsAttachedToVisualTree() || !target.IsVisible)
        {
            Complete();
            return;
        }

        target.Transitions = null;
        target.RenderTransformOrigin = RelativePoint.Center;
        target.Opacity = fromOpacity;
        target.RenderTransform = Parse(fromTransform);
        if (target is Layoutable layoutable) layoutable.UpdateLayout();
        target.Transitions = CreateTransitions(durationMs, easing);

        void Start()
        {
            if (handle.Version != version) return;

            target.Opacity = toOpacity;
            target.RenderTransform = Parse(toTransform);

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(durationMs + 50) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (ReferenceEquals(handle.Timer, timer)) handle.Timer = null;
                Complete();
            };
            handle.Timer = timer;
            timer.Start();
        }

        if (delayMs > 0)
        {
            var delayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
            delayTimer.Tick += (_, _) =>
            {
                delayTimer.Stop();
                if (handle.Version == version) Start();
            };
            handle.Timer = delayTimer;
            delayTimer.Start();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (handle.Version == version) Start();
            }, DispatcherPriority.Render);
        }
    }

    private static Transitions CreateTransitions(int durationMs, Easing? easing)
    {
        var transitions = new Transitions();
        transitions.Add(new DoubleTransition
        {
            Property = Visual.OpacityProperty,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            Easing = new CubicEaseOut(),
        });
        transitions.Add(new TransformOperationsTransition
        {
            Property = Visual.RenderTransformProperty,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            Easing = easing ?? new OreSteppedEasing(5),
        });
        return transitions;
    }
}
