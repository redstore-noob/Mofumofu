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
/// 带透视的荡入 / 荡出（swing）动画引擎：内容像一扇带透视的门，从侧面荡进来转向正面。
/// 走 Rotate3DTransform 的近大远小，而不是绕屏幕法线的平面旋转——后者看起来像一张歪卡片。
/// TransformOperations 没有 3D 旋转，所以不能走 Transitions，改为跟着渲染时钟逐帧驱动
/// （TopLevel.RequestAnimationFrame + Stopwatch）。
/// 启动器的 <c>UiAnimations.SwingIn / SwingOut</c> 与 <see cref="Controls.NekoTabControl"/> 的内容切换都走这里。
/// </summary>
public static class NekoSwing
{
    /// <summary>总开关。关掉时所有入口立即摆到终态（荡出的收尾回调同步触发）。</summary>
    public static bool Enabled { get; set; } = true;

    public const int DefaultInMilliseconds = 320;
    public const int DefaultOutMilliseconds = 180;

    private const double Travel = 64;
    private const double Angle = 20;
    private const double InScale = 0.965;

    // 用 easeOutCubic 而不是 MD3 emphasized decelerate：后者前 12% 就走完八成，
    // 整个"荡"只剩几十毫秒，透视根本看不清。荡出也用同一条：ease-in 前半段几乎不动，
    // 旧页会在原地淡掉、来不及"荡"就没了，顺序切页还会露一帧空白。
    private static readonly Easing Ease = new SplineEasing(new KeySpline(0.215, 0.61, 0.355, 1));

    /// <summary>荡入 / 荡出的姿态：横向位移、绕纵轴的 3D 角度、缩放、透明度。</summary>
    private readonly record struct Pose(double OffsetX, double AngleY, double Scale, double Opacity);

    private static readonly Pose IdentityPose = new(0, 0, 1, 1);
    private static readonly TransformOperations TransformNone = TransformOperations.Parse("none");

    /// <summary>
    /// 每个控件的动画状态。用弱引用表，页面被回收后不会把整棵可视树留在静态字典里。
    /// </summary>
    private sealed class State
    {
        /// <summary>进行中的这一轮动画；同一控件上起新动画时旧的会被取消。</summary>
        public SwingRun? Run;

        /// <summary>最近一帧写下去的姿态。动画被打断时下一轮从这里接力，不会从终点闪回去。</summary>
        public Pose? Pose;
    }

    private static readonly ConditionalWeakTable<Control, State> States = new();

    /// <summary>
    /// 荡入：内容带透视地从切页方向荡进来转向正面，前 45% 完成淡入，所以能看清"荡"的过程。320ms。
    /// 如果这个控件正在荡出（荡出到一半被切回来），从当前姿态接力折返，不会先闪回正面再荡入。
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

        // 角度取负：方向 +1（从右侧荡入）时前缘（左边）更近，像一扇门朝你打开而不是背向你合上
        Pose from = MidPose(state) ?? new Pose(sign * Travel, -sign * Angle, InScale, 0);
        new SwingRun(target, state, from, IdentityPose, Math.Max(60, milliseconds), Ease,
            p => Math.Min(1d, p / 0.45d), restoreIdentity: true, null).Start();
    }

    /// <summary>
    /// 荡出：内容顺着切页方向带透视地荡出去并淡出，180ms，位移和透明度同步走完。
    /// 正在荡入时被切走则从当前姿态接力。结束后保持隐藏姿态，
    /// <paramref name="finished"/> 用来把控件真正藏起来（IsVisible=false）。
    /// </summary>
    public static void Out(Control? target, int direction = 1, Action? finished = null, int milliseconds = DefaultOutMilliseconds)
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
        Pose from = MidPose(state) ?? IdentityPose;
        new SwingRun(target, state, from,
            new Pose(-sign * Travel * 0.75, sign * Angle * 0.7, 0.98, 0),
            Math.Max(60, milliseconds), Ease, p => p, restoreIdentity: false, finished).Start();
    }

    /// <summary>
    /// 两个叠放在同一格的面板交叉切换（要求两个控件占同一个位置，比如同一个 Grid 格子）：
    /// 旧页垫在下面顺着方向荡出淡出，新页从上面荡入淡入，两页叠在一起形成交叉过渡。
    /// 其它面板的隐藏与 ZIndex 由调用方负责。
    /// <paramref name="outgoingHidden"/> 在旧页荡完、被藏起来之后触发；被打断时不触发。
    /// </summary>
    public static void Swap(Control? outgoing, Control? incoming, int direction, int milliseconds = DefaultInMilliseconds,
        Action? outgoingHidden = null)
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
            // 荡出的旧页不再响应点击：新页是半透明且带位移的，边缘露出的旧页按钮不该被误触。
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

    /// <summary>取消进行中的荡入 / 荡出并立即恢复正面姿态。荡出的收尾回调不再触发。</summary>
    public static void Reset(Control? target)
    {
        if (target is null) return;
        if (States.TryGetValue(target, out State? state))
        {
            state.Run?.Cancel();
            state.Pose = null;
        }

        target.Opacity = 1;
        target.RenderTransform = TransformNone;
    }

    private static Pose? MidPose(State state) =>
        state.Run is not null && state.Pose is { } current ? current : null;

    /// <summary>一轮荡入 / 荡出动画。挂一个 TransformGroup（位移 + Rotate3D + 缩放），每帧按真实时间改三个子变换。</summary>
    private sealed class SwingRun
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
        private readonly Rotate3DTransform _rotate = new();
        private readonly ScaleTransform _scale = new();
        private readonly TransformGroup _transform;
        private FrameLoop? _loop;
        private long _started;

        public SwingRun(Control target, State state, Pose from, Pose to, int milliseconds, Easing easing,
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
                Children = { _translate, _rotate, _scale }
            };

            // 透视深度按宽度取：太浅会变成鱼眼，太深就没有近大远小
            _rotate.Depth = Math.Max(400, target.Bounds.Width) * 1.6;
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
            // 必须立刻收尾，否则它会永远停在半透明、荡出的回调也永远不触发。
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
                _from.OffsetX + (_to.OffsetX - _from.OffsetX) * p,
                _from.AngleY + (_to.AngleY - _from.AngleY) * p,
                _from.Scale + (_to.Scale - _from.Scale) * p,
                _from.Opacity + (_to.Opacity - _from.Opacity) * f));
        }

        private void Apply(Pose pose)
        {
            _translate.X = pose.OffsetX;
            _rotate.AngleY = pose.AngleY;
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
                // 动画期间用"荡"姿态；结束后一定把 RenderTransform 还原成普通变换，
                // 非仿射变换会让整块内容走纹理路径，文字会糊。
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
