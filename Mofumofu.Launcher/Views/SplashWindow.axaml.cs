using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using MofuCore.Log;
using System;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 启动页：把 appicon.png 拆出的六个部件按时间线拼回去，播完停在终态、不循环。
/// 播完才回调给 <see cref="App"/> 去建主窗口——主窗口的构造会同步解析 XAML，
/// 放在动画期间会把启动页卡住。
/// </summary>
public partial class SplashWindow : Window
{
    /// <summary>时间线总长：版本号 1320ms 起播、400ms 落定。</summary>
    private const int TimelineMs = 1720;

    /// <summary>落定后留给最后一帧的余量。</summary>
    private const int TailMs = 60;

    /// <summary>动效关掉时启动页至少停留这么久，避免主窗口建得很快时闪一下。</summary>
    private const int MinimumHoldMs = 260;

    private static readonly Easing EaseOut = new CubicBezier(0.22d, 1d, 0.36d, 1d);
    private static readonly Easing EaseOutBack = new CubicBezier(0.34d, 1.56d, 0.64d, 1d);

    private Action? _onFinished;

    public SplashWindow()
    {
        InitializeComponent();

        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];

        string? version = typeof(SplashWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        VersionText.Text = version ?? string.Empty;
        VersionText.IsVisible = !string.IsNullOrWhiteSpace(version);

        // 猫耳的缩放 / 旋转轴心取在整只 logo 框的 24% / 76%（y 41%）处，
        // 换算成各自图片框内的绝对坐标。
        EarL.RenderTransformOrigin = new RelativePoint(17.45d, 49.98d, RelativeUnit.Absolute);
        EarR.RenderTransformOrigin = new RelativePoint(22.73d, 49.98d, RelativeUnit.Absolute);

        ApplyStartState();
    }

    /// <summary>播放时间线；<paramref name="animate"/> 为 false 时直接摆终态。播完回调 <paramref name="onFinished"/>。</summary>
    public void Play(bool animate, Action onFinished)
    {
        _onFinished = onFinished;

        if (!animate)
        {
            ApplyRestState();
            DispatcherTimer.RunOnce(Finish, TimeSpan.FromMilliseconds(MinimumHoldMs));
            return;
        }

        ApplyStartState();
        StartTimeline();
    }

    /// <summary>起播姿态：所有部件回到时间线起点，过渡全部摘掉。</summary>
    private void ApplyStartState()
    {
        Pose(SplashRoot, 0d, "scale(0.97)");
        Pose(Tile, 0d, null);
        Pose(Cloud, 0d, "translate(0px, 26px) scale(0.94)");
        Pose(Cube, 0d, "translate(0px, 34px) scale(0.72)");
        Pose(EarL, 0d, "rotate(-14deg) scale(0)");
        Pose(EarR, 0d, "rotate(-14deg) scale(0)");
        Pose(TitleText, 0d, "translate(0px, 10px)");
        Pose(VersionText, 0d, null);
        // 整体呼吸要从 scale(1) 起跳，起点和终点结构必须一致才能逐项插值。
        Pose(Logo, 1d, "scale(1)");

        TopGlow.Transitions = null;
        TopGlow.Opacity = 0.36d;
    }

    /// <summary>终态：动效关掉时直接摆好。</summary>
    private void ApplyRestState()
    {
        foreach (Control target in new Control[]
                 {
                     SplashRoot, Tile, Cloud, Cube, EarL, EarR, Logo, TitleText, VersionText,
                 })
        {
            target.Transitions = null;
            target.Opacity = 1d;
            target.RenderTransform = TransformOperations.Parse("none");
        }

        TopGlow.Transitions = null;
        TopGlow.Opacity = 0d;
    }

    private static void Pose(Control target, double opacity, string? transform)
    {
        target.Transitions = null;
        target.Opacity = opacity;
        if (transform is not null) target.RenderTransform = TransformOperations.Parse(transform);
    }

    private void StartTimeline()
    {
        // 窗口整体淡入
        Run(0, () => Reveal(SplashRoot, 160, EaseOut, "scale(1)", 160, EaseOut));
        // 白色圆角底板淡入
        Run(0, () => Reveal(Tile, 260, EaseOut, null, 260, EaseOut));
        // 云朵自下浮起
        Run(100, () => Reveal(Cloud, 420, EaseOut, "translate(0px, 0px) scale(1)", 420, EaseOut));
        // 立方体三面从云里升起，带回弹；淡入只跑前 60%
        Run(280, () => Reveal(Cube, 500, EaseOutBack, "translate(0px, 0px) scale(1)", 300, EaseOut));
        // 猫耳从立方体后面弹出，左右错开 80ms；淡入只跑前 55%
        Run(600, () => Reveal(EarL, 320, EaseOutBack, "rotate(0deg) scale(1)", 176, EaseOut));
        Run(680, () => Reveal(EarR, 320, EaseOutBack, "rotate(0deg) scale(1)", 176, EaseOut));
        // 顶面点亮：白色蒙版从 36% 褪到 0
        Run(900, () => Fade(TopGlow, 0d, 340, EaseOut));
        // 整体落定时呼吸一次：先冲到 1.035 再落回 1
        Run(1000, () => Scale(Logo, 1.035d, 189, EaseOut));
        Run(1189, () => Scale(Logo, 1d, 231, EaseOut));
        // 文字依次上移淡入
        Run(1000, () => Reveal(TitleText, 340, EaseOut, "translate(0px, 0px)", 340, EaseOut));
        Run(1320, () => Fade(VersionText, 1d, 400, EaseOut));

        DispatcherTimer.RunOnce(Finish, TimeSpan.FromMilliseconds(TimelineMs + TailMs));
    }

    private void Finish()
    {
        Action? callback = _onFinished;
        _onFinished = null;
        callback?.Invoke();
    }

    private static void Run(int delayMilliseconds, Action action) =>
        DispatcherTimer.RunOnce(action, TimeSpan.FromMilliseconds(Math.Max(1, delayMilliseconds)));

    /// <summary>
    /// 装上过渡，再在下一帧把属性推到终点——起点值必须在装过渡之前就摆好，
    /// 否则 Avalonia 会把"当前值"当成过渡的起点。<paramref name="transform"/> 为 null 表示只淡入。
    /// </summary>
    private static void Reveal(Control target, int transformMilliseconds, Easing transformEasing,
        string? transform, int opacityMilliseconds, Easing opacityEasing)
    {
        var transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(opacityMilliseconds),
                Easing = opacityEasing,
            },
        };

        if (transform is not null)
        {
            transitions.Add(new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(transformMilliseconds),
                Easing = transformEasing,
            });
        }

        target.Transitions = transitions;
        Dispatcher.UIThread.Post(() =>
        {
            target.Opacity = 1d;
            if (transform is not null) target.RenderTransform = TransformOperations.Parse(transform);
        }, DispatcherPriority.Render);
    }

    private static void Fade(Control target, double toOpacity, int milliseconds, Easing easing)
    {
        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(milliseconds),
                Easing = easing,
            },
        };

        Dispatcher.UIThread.Post(() => target.Opacity = toOpacity, DispatcherPriority.Render);
    }

    private static void Scale(Control target, double toScale, int milliseconds, Easing easing)
    {
        target.Transitions = new Transitions
        {
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(milliseconds),
                Easing = easing,
            },
        };

        string value = toScale.ToString(CultureInfo.InvariantCulture);
        Dispatcher.UIThread.Post(
            () => target.RenderTransform = TransformOperations.Parse($"scale({value})"),
            DispatcherPriority.Render);
    }

    /// <summary>
    /// 调试截图（<c>--screenshot</c> / <c>--shot-exit</c>）走的是固定延时的自动流程，
    /// 启动页会打乱它的时序，所以这类启动直接跳过。
    /// </summary>
    internal static bool ShouldShow()
    {
        if (LocalSettings.Current.SkipSplash) return false;

        foreach (string arg in Program.LaunchArguments)
        {
            if (string.Equals(arg, "--screenshot", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.Equals(arg, "--shot-exit", StringComparison.OrdinalIgnoreCase)) return false;
        }

        return true;
    }

    /// <summary>
    /// 调试：<c>--splash-shot &lt;file&gt;</c> 把启动页渲染成 PNG 后退出，
    /// 配合 <c>--splash-delay &lt;ms&gt;</c> 能取到动画中途的任意一帧。
    /// </summary>
    internal static bool TryHandleDebugArguments(IClassicDesktopStyleApplicationLifetime desktop)
    {
        string[] args = Program.LaunchArguments;
        string? file = null;
        int delay = 2000;

        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--splash-shot", StringComparison.OrdinalIgnoreCase))
                file = args[i + 1];
            else if (string.Equals(args[i], "--splash-delay", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(args[i + 1], out int parsed))
                delay = Math.Clamp(parsed, 0, 20000);
        }

        if (string.IsNullOrWhiteSpace(file)) return false;

        var splash = new SplashWindow();
        desktop.MainWindow = splash;
        splash.Show();
        splash.Play(true, static () => { });

        DispatcherTimer.RunOnce(() =>
        {
            try
            {
                int width = Math.Max(1, (int)Math.Ceiling(splash.SplashRoot.Bounds.Width));
                int height = Math.Max(1, (int)Math.Ceiling(splash.SplashRoot.Bounds.Height));
                using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
                bitmap.Render(splash.SplashRoot);

                string fullPath = Path.GetFullPath(file);
                string? directory = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
                bitmap.Save(fullPath, PngBitmapEncoderOptions.Default);
            }
            catch (Exception error)
            {
                LogWrite.Write("ERROR", "启动页调试截图失败：" + error);
            }
            finally
            {
                Environment.Exit(0);
            }
        }, TimeSpan.FromMilliseconds(delay));

        return true;
    }

    /// <summary>
    /// cubic-bezier(x1, y1, x2, y2)。控制点的 y 可以超出 [0,1]，所以 easeOutBack 的过冲能如实还原；
    /// 自己解一遍 x(t) 再取 y(t)，不依赖别的缓动实现对越界控制点的处理。
    /// </summary>
    private sealed class CubicBezier(double x1, double y1, double x2, double y2) : Easing
    {
        public override double Ease(double progress)
        {
            if (progress <= 0d) return 0d;
            if (progress >= 1d) return 1d;

            // x(t) 在 [0,1] 上单调，二分求解参数 t 即可。
            double low = 0d, high = 1d, t = progress;
            for (int i = 0; i < 28; i++)
            {
                double x = Sample(t, x1, x2);
                if (Math.Abs(x - progress) < 1e-7d) break;
                if (x < progress) low = t;
                else high = t;
                t = (low + high) / 2d;
            }

            return Sample(t, y1, y2);
        }

        private static double Sample(double t, double a, double b)
        {
            double u = 1d - t;
            return 3d * u * u * t * a + 3d * u * t * t * b + t * t * t;
        }
    }
}
