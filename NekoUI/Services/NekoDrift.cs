using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;

namespace NekoUI.Services;

/// <summary>
/// 侧栏切页用的「漂移」动画：内容沿竖直方向滑入 / 滑出，同时淡入淡出并带一点缩放。
///
/// 和 <see cref="NekoSwing"/>（标签页用的透视荡入）刻意做成两种手感：
/// 标签页是横向的、带近大远小的「门」，侧栏是纵向的、纯平面的「纸」——
/// 侧栏导航项是上下排列的，内容跟着导航项的方向上下走，视觉上才连得上；
/// 平面变换不会走纹理路径，文字全程保持清晰。
///
/// 走渲染时钟逐帧驱动（TopLevel.RequestAnimationFrame + Stopwatch），而不是 Transitions：
/// 两层内容交叉过渡时，中途被再次切页必须能从当前姿态接力，不能先闪回起点。
/// </summary>
public static class NekoDrift
{
    /// <summary>总开关。关掉时所有入口立即摆到终态（滑出的收尾回调同步触发）。</summary>
    public static bool Enabled { get; set; } = true;

    public const int DefaultInMilliseconds = 280;
    public const int DefaultOutMilliseconds = 160;

    /// <summary>滑入的起始位移：往下切时内容从下方升上来，往上切时从上方落下来。</summary>
    private const double Travel = 22;

    private const double InScale = 0.985;
    private const double OutScale = 1.008;

    private static readonly Easing Ease = new SplineEasing(new KeySpline(0.2, 0, 0, 1));

    /// <summary>漂移姿态：竖向位移、缩放、透明度。</summary>
    private readonly record struct Pose(double OffsetY, double Scale, double Opacity);

    private static readonly Pose IdentityPose = new(0, 1, 1);
    private static readonly TransformOperations TransformNone = TransformOperations.Parse("none");

    private sealed class State
    {
        public DriftRun? Run;

        /// <summary>最近一帧写下去的姿态，被打断时下一轮从这里接力。</summary>
        public Pose? Pose;
    }

    private static readonly ConditionalWeakTable<Control, State> States = new();

    /// <summary>
    /// 漂入：内容从导航方向滑入并淡入，缩放由 97.5% 回到 100%。300ms。
    /// 正在漂出的控件被切回来时，从当前姿态接力折返，不会先闪回原位。
    /// </summary>
    public static void In(Control? target, int direction = 1, int milliseconds = DefaultInMilliseconds)
    {
        if (target is null) return;
        if (!Enabled)
        {
            Reset(target);
            return;
        }

        double sign = direction >= 0 ? 1 : -1;
        State state = States.GetOrCreateValue(target);
        Pose from = state.Run is not null && state.Pose is { } current
            ? current
            : new Pose(sign * Travel, InScale, 0);

        new DriftRun(target, state, from, IdentityPose, Math.Max(60, milliseconds), Ease,
            p => Math.Min(1d, p / 0.55d), restoreIdentity: true, null).Start();
    }

    /// <summary>
    /// 漂出：内容逆着导航方向滑走并淡出，170ms。结束后保持隐藏姿态，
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

        double sign = direction >= 0 ? 1 : -1;
        State state = States.GetOrCreateValue(target);
        Pose from = state.Run is not null && state.Pose is { } current ? current : IdentityPose;

        new DriftRun(target, state, from, new Pose(-sign * Travel * 0.55, OutScale, 0),
            Math.Max(60, milliseconds), Ease, p => p, restoreIdentity: false, finished).Start();
    }

    /// <summary>
    /// 两个叠放在同一格的面板交叉切换：旧页垫在下面漂出淡出，新页从上面漂入淡入。
    /// <paramref name="outgoingHidden"/> 在旧页漂完、被藏起来之后触发；被打断时不触发。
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

        if (Enabled && outgoing.IsVisible)
        {
            // 漂出的旧页不再响应点击：新页半透明且带位移，边缘露出的旧页按钮不该被误触。
            outgoing.IsHitTestVisible = false;
            Out(outgoing, direction, () =>
            {
                outgoing.IsVisible = false;
                outgoing.IsHitTestVisible = true;
                outgoingHidden?.Invoke();
            });
        }
        else
        {
            outgoing.IsVisible = false;
        }

        In(incoming, direction, milliseconds);
    }

    /// <summary>取消进行中的漂移并立即恢复原位。漂出的收尾回调不再触发。</summary>
    public static void Reset(Control? target)
    {
        if (target is null) return;
        if (States.TryGetValue(target, out State? state))
        {
            state.Run?.Cancel();
            state.Run = null;
            state.Pose = null;
        }

        target.Opacity = 1;
        target.RenderTransform = TransformNone;
    }

    /// <summary>一轮漂移动画。挂一个 TransformGroup（竖向位移 + 缩放），每帧按真实时间改两个子变换。</summary>
    private sealed class DriftRun
    {
        private readonly Control _target;
        private readonly State _state;
        private readonly Pose _from;
        private readonly Pose _to;
        private readonly int _milliseconds;
        private readonly Easing _easing;
        private readonly Func<double, double> _fadeAt;
        private readonly bool _restoreIdentity;
        private readonly Action? _finished;
        private readonly TranslateTransform _translate = new();
        private readonly ScaleTransform _scale = new();
        private readonly TransformGroup _transform;
        private FrameLoop? _loop;
        private long _started;

        public DriftRun(Control target, State state, Pose from, Pose to, int milliseconds, Easing easing,
            Func<double, double> fadeAt, bool restoreIdentity, Action? finished)
        {
            _target = target;
            _state = state;
            _from = from;
            _to = to;
            _milliseconds = milliseconds;
            _easing = easing;
            _fadeAt = fadeAt;
            _restoreIdentity = restoreIdentity;
            _finished = finished;
            _transform = new TransformGroup
            {
                Children = { _translate, _scale }
            };
        }

        public void Start()
        {
            // 同一控件上起新动画：先取消旧的（不收尾、不回调），避免两轮动画抢写属性。
            _state.Run?.Cancel();
            _state.Run = this;

            _target.Transitions = null;
            _target.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
            // 整轮动画复用同一个变换组；逐帧只改子变换，避免每帧分配并替换 RenderTransform。
            _target.RenderTransform = _transform;
            Apply(_from);

            if (!Enabled || TopLevel.GetTopLevel(_target) is null)
            {
                Finish();
                return;
            }

            // 动画中途控件被摘下树（切到别的页面 / 模板重建）时帧循环会停摆，
            // 必须立刻收尾，否则它会永远停在半透明、收尾回调也永远不触发。
            _target.DetachedFromVisualTree += OnDetached;
            _started = Stopwatch.GetTimestamp();
            _loop = new FrameLoop(_target, Tick, Finish);
            _loop.Request();
        }

        /// <summary>被打断：停帧循环、退订事件，不收尾也不回调。</summary>
        public void Cancel()
        {
            _loop?.Dispose();
            _loop = null;
            _target.DetachedFromVisualTree -= OnDetached;
        }

        private bool IsCurrent => ReferenceEquals(_state.Run, this);

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Finish();

        private void Tick()
        {
            if (!IsCurrent) return;

            double t = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
            if (t >= _milliseconds)
            {
                Finish();
                return;
            }

            double p = _easing.Ease(t / _milliseconds);
            double f = _fadeAt(p);
            Apply(new Pose(
                _from.OffsetY + (_to.OffsetY - _from.OffsetY) * p,
                _from.Scale + (_to.Scale - _from.Scale) * p,
                _from.Opacity + (_to.Opacity - _from.Opacity) * f));
        }

        private void Apply(Pose pose)
        {
            _translate.Y = pose.OffsetY;
            _scale.ScaleX = pose.Scale;
            _scale.ScaleY = pose.Scale;
            _target.Opacity = pose.Opacity;
            _state.Pose = pose;
        }

        private void Finish()
        {
            if (!IsCurrent) return;

            Cancel();
            _state.Run = null;

            if (_restoreIdentity)
            {
                // 动画期间用漂移姿态；结束后一定还原成普通变换。
                _target.Opacity = 1;
                _target.RenderTransform = TransformNone;
                _state.Pose = null;
            }
            else
            {
                Apply(_to);
            }

            _finished?.Invoke();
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
