using System;
using System.Collections.Concurrent;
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

    /// <summary>在 UI 线程上执行测试体；抛出的异常会带原堆栈重新抛到调用线程。</summary>
    public static void Run(Action action)
    {
        EnsureStarted();

        Exception? error = null;
        using var done = new ManualResetEventSlim(false);

        Queue.Add(() =>
        {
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
                done.Set();
            }
        });

        if (!done.Wait(TimeSpan.FromSeconds(120)))
        {
            throw new TimeoutException("无头 UI 线程在 120 秒内没有执行完测试体。");
        }

        if (error is not null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    private static void EnsureStarted()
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
        Ready.Set();

        foreach (Action work in Queue.GetConsumingEnumerable())
        {
            work();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
