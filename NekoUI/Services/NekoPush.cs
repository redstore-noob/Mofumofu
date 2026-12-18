using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Transformation;

namespace NekoUI.Services;

/// <summary>
/// 侧栏切页统一使用的「推页」动画：两层内容沿导航方向同向推进——新页从导航方向推入，
/// 旧页被同一方向推走并淡出（旧页位移只有新页的一半，形成视差）。
///
/// 和标签页的 <see cref="NekoSwing"/>（带透视的横向「门」）刻意做成两种手感：
/// 侧栏导航项是上下排列的，内容跟着导航方向上下走，视觉上才连得上；全程只有平面变换，
/// 文字不会走纹理路径发糊。
///
/// 性能要点：
/// <list type="bullet">
/// <item>一次交叉切换只跑一个帧循环（TopLevel.RequestAnimationFrame），两层共用一条时间线，
/// 不再每层各起一个循环、每帧各读一次时钟。</item>
/// <item>整轮动画复用同一个变换组，逐帧只改子变换的数值，不分配、不解析字符串。</item>
/// <item>被推走的旧页在过渡期间挂位图缓存：它只是淡出 + 位移，内容不再变化，
/// 整页（含卡片毛玻璃的 backdrop 模糊）只栅格化一次；收尾 / 被打断时一定还原。</item>
/// <item>中途再次切页时从当前姿态接力，不会先闪回起点。</item>
/// </list>
/// </summary>
public static class NekoPush
{
    /// <summary>总开关。关掉时所有入口立即摆到终态（推走的收尾回调同步触发）。</summary>
    public static bool Enabled { get; set; } = true;

    public const int DefaultInMilliseconds = 300;
    public const int DefaultOutMilliseconds = 180;

    /// <summary>新页从导航方向推入的距离（像素）。</summary>
    private const double InTravel = 28d;

    /// <summary>旧页被推走的距离：只有新页的一半，两层速度不同才有纵深。</summary>
    private const double OutTravel = 16d;

    private const double InScale = 0.982d;
    private const double OutScale = 0.992d;

    /// <summary>推入时淡入只走缓动进度的前 50%，位移 / 缩放跑满全程。</summary>
    private const double InFadePortion = 0.5d;

    /// <summary>推走时淡出跑满全程：旧页必须在新页盖上来之前让出位置。</summary>
    private const double OutFadePortion = 1d;

    // MD3 emphasized decelerate：起步快、收尾稳，推入的落点干净。
    private static readonly Easing Ease = new SplineEasing(new KeySpline(0.05, 0.7, 0.1, 1));

    /// <summary>推页姿态：竖向位移、缩放、透明度。</summary>
    private readonly record struct Pose(double OffsetY, double Scale, double Opacity);

    private static readonly Pose IdentityPose = new(0d, 1d, 1d);
    private static readonly TransformOperations TransformNone = TransformOperations.Parse("none");

    /// <summary>过渡期间给被推走的旧页挂的位图缓存。</summary>
    private static readonly CacheMode? BitmapCache = CacheMode.Parse("BitmapCache");

    /// <summary>
    /// 每个控件的动画状态。用弱引用表，页面被回收后不会把整棵可视树留在静态字典里。
    /// </summary>
    private sealed class State
    {
        /// <summary>进行中的这一轮动画；同一控件上起新动画时旧的会被取消。</summary>
        public PushRun? Run;

        /// <summary>最近一帧写下去的姿态，被打断时下一轮从这里接力。</summary>
        public Pose? Pose;

        /// <summary>本控件当前是否挂着位图缓存。</summary>
        public bool Cached;

        /// <summary>交叉推页期间旧页的命中测试被临时关闭，收尾 / 重置时只还原这一种情况。</summary>
        public bool HitTestSuppressed;

        /// <summary>挂缓存之前的原值，收尾时还原。</summary>
        public CacheMode? PreviousCache;
    }

    private static readonly ConditionalWeakTable<Control, State> States = new();

    /// <summary>
    /// 推入：内容从导航方向推入并淡入，缩放由 98.2% 回到 100%。
    /// 正在被推走的控件被切回来时，从当前姿态接力折返，不会先闪回原位。
    /// </summary>
    public static void In(Control? target, int direction = 1, int milliseconds = DefaultInMilliseconds)
    {
        if (target is null) return;
        if (!Enabled)
        {
            Reset(target);
            return;
        }

        double sign = direction >= 0 ? 1d : -1d;
        State state = States.GetOrCreateValue(target);
        Pose from = CurrentPose(state) ?? new Pose(sign * InTravel, InScale, 0d);

        var layer = new Layer
        {
            Target = target,
            State = state,
            From = from,
            To = IdentityPose,
            Milliseconds = Math.Max(60, milliseconds),
            FadePortion = InFadePortion,
            RestoreIdentity = true,
        };

        new PushRun([layer]).Start();
    }

    /// <summary>
    /// 推走：内容顺着导航方向被推走并淡出。结束后保持隐藏姿态，
    /// <paramref name="finished"/> 用来把控件真正藏起来（IsVisible=false）。
    /// </summary>
    public static void Out(Control? target, int direction = 1, Action? finished = null,
        int milliseconds = DefaultOutMilliseconds)
    {
        if (target is null)
        {
            finished?.Invoke();
            return;
        }
        if (!Enabled)
        {
            Reset(target);
            finished?.Invoke();
            return;
        }

        double sign = direction >= 0 ? 1d : -1d;
        State state = States.GetOrCreateValue(target);
        Pose from = CurrentPose(state) ?? IdentityPose;

        var layer = new Layer
        {
            Target = target,
            State = state,
            From = from,
            To = new Pose(-sign * OutTravel, OutScale, 0d),
            Milliseconds = Math.Max(60, milliseconds),
            FadePortion = OutFadePortion,
            RestoreIdentity = false,
            Cache = true,
            Finished = finished,
        };

        new PushRun([layer]).Start();
    }

    /// <summary>
    /// 两个叠放在同一格的面板交叉切换：旧页垫在下面被推走，新页从上面推入。
    /// <paramref name="outgoingHidden"/> 在旧页推完、被藏起来之后触发；被打断时不触发。
    /// </summary>
    public static void Swap(Control? outgoing, Control? incoming, int direction,
        int milliseconds = DefaultInMilliseconds, Action? outgoingHidden = null)
    {
        if (incoming is null) return;

        if (outgoing is null || ReferenceEquals(outgoing, incoming))
        {
            In(incoming, direction, milliseconds);
            return;
        }

        outgoing.ZIndex = 0;
        incoming.ZIndex = 1;
        incoming.IsHitTestVisible = true;

        if (!Enabled || !outgoing.IsVisible)
        {
            outgoing.IsVisible = false;
            In(incoming, direction, milliseconds);
            return;
        }

        // 推走的旧页不再响应点击：新页半透明且带位移，边缘露出的旧页按钮不该被误触。
        outgoing.IsHitTestVisible = false;

        double sign = direction >= 0 ? 1d : -1d;
        State incomingState = States.GetOrCreateValue(incoming);
        State outgoingState = States.GetOrCreateValue(outgoing);
        incomingState.HitTestSuppressed = false;
        outgoingState.HitTestSuppressed = true;

        var incomingLayer = new Layer
        {
            Target = incoming,
            State = incomingState,
            From = CurrentPose(incomingState) ?? new Pose(sign * InTravel, InScale, 0d),
            To = IdentityPose,
            Milliseconds = Math.Max(60, milliseconds),
            FadePortion = InFadePortion,
            RestoreIdentity = true,
        };

        var outgoingLayer = new Layer
        {
            Target = outgoing,
            State = outgoingState,
            From = CurrentPose(outgoingState) ?? IdentityPose,
            To = new Pose(-sign * OutTravel, OutScale, 0d),
            Milliseconds = Math.Max(60, Math.Min(milliseconds, DefaultOutMilliseconds)),
            FadePortion = OutFadePortion,
            RestoreIdentity = false,
            Cache = true,
            Finished = () =>
            {
                outgoing.IsVisible = false;
                outgoing.IsHitTestVisible = true;
                outgoingState.HitTestSuppressed = false;
                outgoingHidden?.Invoke();
            },
        };

        // 两层交给同一轮动画：一个帧循环、一条时间线。
        new PushRun([incomingLayer, outgoingLayer]).Start();
    }

    /// <summary>取消进行中的推入 / 推走并立即恢复原位。推走的收尾回调不再触发。</summary>
    public static void Reset(Control? target)
    {
        if (target is null) return;
        bool restoreHitTest = false;
        if (States.TryGetValue(target, out State? state))
        {
            state.Run?.Cancel();
            state.Run = null;
            state.Pose = null;
            RestoreCache(target, state);
            restoreHitTest = state.HitTestSuppressed;
            state.HitTestSuppressed = false;
        }

        target.Opacity = 1;
        target.RenderTransform = TransformNone;
        // 交叉推页期间被推走的旧页是关掉点击的：被打断后没人负责把它打开，这里还原。
        // 没被推页关过点击的控件保持原样，避免把遮罩 / 装饰层刻意设成 false 的命中测试重新打开。
        if (restoreHitTest) target.IsHitTestVisible = true;
    }

    /// <summary>只有动画还在跑时才从当前姿态接力；跑完的控件一律从起点开始。</summary>
    private static Pose? CurrentPose(State state) =>
        state.Run is not null && state.Pose is { } current ? current : null;

    private static void RestoreCache(Control target, State state)
    {
        if (!state.Cached) return;
        state.Cached = false;
        target.CacheMode = state.PreviousCache;
        state.PreviousCache = null;
    }

    /// <summary>一轮推页动画里的一个图层（新页或旧页）。</summary>
    private sealed class Layer
    {
        public required Control Target { get; init; }
        public required State State { get; init; }
        public required Pose From { get; init; }
        public required Pose To { get; init; }
        public required int Milliseconds { get; init; }
        public required double FadePortion { get; init; }
        public required bool RestoreIdentity { get; init; }

        /// <summary>过渡期间是否挂位图缓存（只有内容不再变化的旧页才挂）。</summary>
        public bool Cache { get; init; }

        public Action? Finished { get; set; }

        public bool Done { get; set; }

        public readonly TranslateTransform Translate = new();
        public readonly ScaleTransform Scale = new();
        public readonly TransformGroup Transform;

        public Layer()
        {
            Transform = new TransformGroup
            {
                Children = { Translate, Scale },
            };
        }
    }

    /// <summary>一轮推页动画：一个帧循环驱动一或两个图层。</summary>
    private sealed class PushRun
    {
        private readonly Layer[] _layers;
        private FrameLoop? _loop;
        private long _started;
        private bool _stopped;

        public PushRun(Layer[] layers) => _layers = layers;

        public void Start()
        {
            // 同一控件上起新动画：先取消旧的（不收尾、不回调），避免两轮动画抢写属性。
            foreach (Layer layer in _layers)
            {
                layer.State.Run?.Cancel();
            }
            foreach (Layer layer in _layers)
            {
                layer.State.Run = this;
            }

            foreach (Layer layer in _layers)
            {
                Control target = layer.Target;
                target.Transitions = null;
                target.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
                // 整轮动画复用同一个变换组；逐帧只改子变换，避免每帧分配并替换 RenderTransform。
                target.RenderTransform = layer.Transform;
                Apply(layer, layer.From);
            }

            bool detached = false;
            foreach (Layer layer in _layers)
            {
                if (TopLevel.GetTopLevel(layer.Target) is null)
                {
                    detached = true;
                    break;
                }
            }

            if (!Enabled || detached)
            {
                Finish();
                return;
            }

            foreach (Layer layer in _layers)
            {
                if (layer.Cache && !layer.State.Cached)
                {
                    layer.State.PreviousCache = layer.Target.CacheMode;
                    layer.State.Cached = true;
                    layer.Target.CacheMode = BitmapCache;
                }

                // 动画中途控件被摘下树（切到别的页面 / 模板重建）时帧循环会停摆，
                // 必须立刻收尾，否则它会永远停在半透明、收尾回调也永远不触发。
                layer.Target.DetachedFromVisualTree += OnDetached;
            }

            _started = Stopwatch.GetTimestamp();
            _loop = new FrameLoop(_layers[0].Target, Tick, Finish);
            _loop.Request();
        }

        /// <summary>被打断：停帧循环、退订事件、还原位图缓存，不收尾也不回调。</summary>
        public void Cancel()
        {
            if (_stopped) return;
            Stop();

            foreach (Layer layer in _layers)
            {
                RestoreCache(layer.Target, layer.State);
                if (ReferenceEquals(layer.State.Run, this)) layer.State.Run = null;
            }
        }

        private void Stop()
        {
            _stopped = true;
            _loop?.Dispose();
            _loop = null;
            foreach (Layer layer in _layers) layer.Target.DetachedFromVisualTree -= OnDetached;
        }

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Finish();

        private void Tick()
        {
            if (_stopped) return;

            double elapsed = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
            bool alive = false;

            for (int i = 0; i < _layers.Length; i++)
            {
                Layer layer = _layers[i];
                if (layer.Done) continue;
                // 收尾回调可能已经作废了这一轮（它在别的图层上起了新动画）：剩下的图层不再推进。
                if (_stopped) return;

                if (elapsed >= layer.Milliseconds)
                {
                    // 到点的图层就地收尾：旧页的位图缓存与隐藏回调不必等整轮结束。
                    CompleteLayer(layer);
                    continue;
                }

                alive = true;
                double p = Ease.Ease(elapsed / layer.Milliseconds);
                double fade = layer.FadePortion >= 1d ? p : Math.Min(1d, p / layer.FadePortion);
                Apply(layer, new Pose(
                    layer.From.OffsetY + (layer.To.OffsetY - layer.From.OffsetY) * p,
                    layer.From.Scale + (layer.To.Scale - layer.From.Scale) * p,
                    layer.From.Opacity + (layer.To.Opacity - layer.From.Opacity) * fade));
            }

            if (!_stopped && !alive) Finish();
        }

        private void Apply(Layer layer, Pose pose)
        {
            layer.Translate.Y = pose.OffsetY;
            layer.Scale.ScaleX = pose.Scale;
            layer.Scale.ScaleY = pose.Scale;
            layer.Target.Opacity = pose.Opacity;
            layer.State.Pose = pose;
        }

        private void CompleteLayer(Layer layer)
        {
            layer.Done = true;
            if (ReferenceEquals(layer.State.Run, this)) layer.State.Run = null;
            RestoreCache(layer.Target, layer.State);

            if (layer.RestoreIdentity)
            {
                // 动画期间用推页姿态；结束后一定还原成普通变换。
                layer.Target.Opacity = 1;
                layer.Target.RenderTransform = TransformNone;
                layer.State.Pose = null;
            }
            else
            {
                Apply(layer, layer.To);
            }

            layer.Finished?.Invoke();
        }

        private void Finish()
        {
            if (_stopped) return;

            foreach (Layer layer in _layers)
            {
                // 收尾回调可能作废了这一轮：剩下的图层交给新一轮动画，这里不再写它们。
                if (_stopped) return;
                if (!layer.Done) CompleteLayer(layer);
            }

            Stop();
        }
    }

    /// <summary>跟着渲染时钟逐帧回调（TopLevel.RequestAnimationFrame），Dispose 后不再请求下一帧。</summary>
    private sealed class FrameLoop : IDisposable
    {
        private readonly Control _target;
        private readonly Action _tick;
        private readonly Action _lost;
        private bool _stopped;

        public FrameLoop(Control target, Action tick, Action lost)
        {
            _target = target;
            _tick = tick;
            _lost = lost;
        }

        public void Request()
        {
            if (_stopped) return;
            if (TopLevel.GetTopLevel(_target) is not { } top)
            {
                // 已经不在任何 TopLevel 下，渲染时钟不会再来：交给 lost 立即收尾。
                _stopped = true;
                _lost();
                return;
            }

            top.RequestAnimationFrame(_ =>
            {
                if (_stopped) return;
                _tick();
                Request();
            });
        }

        public void Dispose() => _stopped = true;
    }
}
