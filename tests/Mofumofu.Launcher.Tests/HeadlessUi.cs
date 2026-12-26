using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;

namespace Mofumofu.Launcher.Tests;

/// <summary>无头测试用的最小 Avalonia 应用：只挂启动器真正用到的样式，不创建主窗口。</summary>
public sealed class HeadlessTestApp : Application
{
    public override void Initialize()
    {
        Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Mofumofu.Launcher/"))
        {
            Source = new Uri("avares://Mofumofu.Launcher/Styles/FluentIcons.axaml"),
        });

        Styles.Add(new StyleInclude(new Uri("avares://NekoUI/")) { Source = new Uri("avares://NekoUI/Themes/NekoTheme.axaml") });
        Styles.Add(new StyleInclude(new Uri("avares://AvaloniaEdit/")) { Source = new Uri("avares://AvaloniaEdit/Themes/Simple/AvaloniaEdit.xaml") });
        Styles.Add(new StyleInclude(new Uri("avares://Mofumofu.Launcher/")) { Source = new Uri("avares://Mofumofu.Launcher/Styles/AppStyles.axaml") });
        Styles.Add(new StyleInclude(new Uri("avares://Mofumofu.Launcher/")) { Source = new Uri("avares://Mofumofu.Launcher/Styles/AgentChatStyles.axaml") });
    }
}

/// <summary>
/// 无头 UI 线程宿主：把 Avalonia 应用启动在一条专用 STA 线程上，测试体也在该线程上执行，
/// 异常原样抛回测试线程。
///
/// 刻意不用 <c>HeadlessUnitTestSession.Dispatch</c>：本项目没有引入 Avalonia.Headless.XUnit 集成包，
/// 实测该 API 既不执行传入的委托、也不传播异常，测试会在什么都没跑的情况下"通过"。
/// </summary>
public static class HeadlessUi
{
    private static readonly object Gate = new();
    private static readonly BlockingCollection<Action> Queue = new();
    private static readonly ManualResetEventSlim Ready = new(false);
    private static bool _started;

    // 诊断用：设置 MOFU_HEADLESS_TRACE=1 会把每次排队 / 开始 / 结束写进日志，
    // 测试卡死时能直接看出是哪个测试体没有返回。
    private static readonly bool Tracing = Environment.GetEnvironmentVariable("MOFU_HEADLESS_TRACE") == "1";
    private static readonly string TracePath = Path.Combine(AppContext.BaseDirectory, "headless-trace.log");

    /// <summary>
    /// 单个测试体的等待上限。界面快照用例会走 Skia 软件渲染，机器内存紧张时单个用例可能从 2s 涨到一两分钟，
    /// 因此这里只用来兜住真正的死锁，不承担「测太快」的职责。
    /// </summary>
    private const int TestTimeoutSeconds = 240;

    private static string Describe(Action work) =>
        (work.Method.DeclaringType?.Name ?? "?") + "." + work.Method.Name;

    private static void TraceLine(string message)
    {
        if (!Tracing) return;
        try
        {
            File.AppendAllText(TracePath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    /// <summary>在 UI 线程上执行测试体；抛出的异常会带原堆栈重新抛到调用线程。</summary>
    public static void Run(Action action, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        EnsureStarted();

        Exception? error = null;
        using var done = new ManualResetEventSlim(false);

        Queue.Add(() =>
        {
            TraceLine("begin " + caller);
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                try
                {
                    TraceLine("run jobs " + caller);
                    Dispatcher.UIThread.RunJobs();
                }
                catch (Exception ex)
                {
                    error ??= ex;
                }
                finally
                {
                    done.Set();
                }
            }
        });

        if (!done.Wait(TimeSpan.FromSeconds(TestTimeoutSeconds)))
        {
            TraceLine("timeout " + caller);
            throw new TimeoutException($"无头 UI 线程在 {TestTimeoutSeconds} 秒内没有执行完测试体。");
        }

        if (error is not null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    internal static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_started) return;
            _started = true;

            var thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "headless-ui",
            };

            if (OperatingSystem.IsWindows())
            {
                thread.SetApartmentState(ApartmentState.STA);
            }

            thread.Start();

            if (!Ready.Wait(TimeSpan.FromSeconds(120)))
            {
                throw new TimeoutException("无头 Avalonia 应用启动超时。");
            }
        }
    }

    private static void Loop()
    {
        AppBuilder.Configure<HeadlessTestApp>()
            // UseHeadlessDrawing = false：走 Skia 真实渲染，
            // 这样测试里可以用 CaptureRenderedFrame() 截图检查界面排版。
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .UseSkia()
            .SetupWithoutStarting();

        Dispatcher.UIThread.RunJobs();

        // 关键顺序：先把所有「静态字段缓存 AvaloniaObject」的类型在本 UI 线程上初始化完，再放行测试。
        // 否则后台线程（插件宿主请求等）可能抢先触发静态构造，把 Geometry/Brush 的归属线程钉在别的线程上，
        // 之后本线程渲染时就会抛 The calling thread cannot access this object because a different thread owns it.
        ThreadAffineStatics.WarmUp();
        Ready.Set();

        // 空闲时也要持续泵 UI Dispatcher：HeadlessUi 启动后 Avalonia.Application.Current 一直存在，
        // 后续（非 UI）测试里的插件宿主仍会经 Dispatcher.UIThread.InvokeAsync 调度界面注册，不能把线程堵在阻塞队列上。
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (Queue.TryTake(out Action? work, 10) == false) continue;

            TraceLine("begin " + Describe(work));
            try
            {
                work();
            }
            catch (Exception ex)
            {
                TraceLine("action failed " + Describe(work) + " :: " + ex);
            }

            TraceLine("done " + Describe(work));
        }
    }
}
