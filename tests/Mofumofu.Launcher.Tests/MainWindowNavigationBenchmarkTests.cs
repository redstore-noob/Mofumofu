using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 真实主窗口的切页开销回归：在无头平台上构造 <see cref="MainWindow"/>，
/// 逐页导航并记录同步耗时。对应「已缓存页面切换响应低于 50ms」这个参考目标的测量入口。
/// </summary>
[Collection("AgentSettings")]
public sealed class MainWindowNavigationBenchmarkTests
{
    private const int Pages = 6;

    [Fact]
    public void Cold_and_warm_page_switches_stay_within_budget()
    {
        HeadlessUi.Run(() =>
        {
            string root = Path.Combine(AppContext.BaseDirectory, "test-data", "nav-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string previousRoot = YamlRead.DataRoot;
            string closeAction = LocalSettings.Current.CloseAction;
            bool suppressPersistence = LocalSettings.SuppressPersistence;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            UiAnimations.Suspended = false;
            bool animations = UiAnimations.Enabled;
            MainWindow? window = null;
            try
            {
                YamlRead.DataRoot = root;
                LocalSettings.SuppressPersistence = true;
                LocalSettings.Current.CloseAction = "exit";
                string gameDirectory = Path.Combine(root, ".minecraft");
                Directory.CreateDirectory(Path.Combine(gameDirectory, "versions", "1.20.1"));
                File.WriteAllText(
                    Path.Combine(gameDirectory, "versions", "1.20.1", "1.20.1.json"),
                    "{\"id\":\"1.20.1\",\"type\":\"release\",\"mainClass\":\"net.minecraft.client.main.Main\",\"libraries\":[]}");
                YamlRead.SetPrimaryGameDirectory(gameDirectory);

                string[] pages = ["download", "instances", "music", "settings", ToolPages.PageId("command"), "home"];

                long startedAt = Stopwatch.GetTimestamp();
                window = new MainWindow();
                double ctorMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.Measure(new Avalonia.Size(1400, 900));
                window.Arrange(new Avalonia.Rect(0, 0, 1400, 900));
                Dispatcher.UIThread.RunJobs();

                double coldMax = 0;
                var cold = new System.Collections.Generic.List<string>();
                foreach (string page in pages)
                {
                    // 只测 Navigate 本身的同步阻塞（页面构造 + 宿主切换 + 毛玻璃申请），
                    // 不把后续动画帧的排空算进来——那是渲染时钟的职责，不该算成「切页卡顿」。
                    startedAt = Stopwatch.GetTimestamp();
                    window.Navigate(page);
                    double elapsed = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                    coldMax = Math.Max(coldMax, elapsed);
                    cold.Add($"{page}:{elapsed:F1}");

                    Dispatcher.UIThread.RunJobs();
                    window.Measure(new Avalonia.Size(1400, 900));
                    window.Arrange(new Avalonia.Rect(0, 0, 1400, 900));
                    Dispatcher.UIThread.RunJobs();
                }

                double warmMax = 0;
                var warm = new System.Collections.Generic.List<string>();
                for (int round = 0; round < 2; round++)
                {
                    foreach (string page in pages)
                    {
                        startedAt = Stopwatch.GetTimestamp();
                        window.Navigate(page);
                        double elapsed = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                        warmMax = Math.Max(warmMax, elapsed);
                        if (round == 1) warm.Add($"{page}:{elapsed:F1}");

                        Dispatcher.UIThread.RunJobs();
                        window.Measure(new Avalonia.Size(1400, 900));
                        window.Arrange(new Avalonia.Rect(0, 0, 1400, 900));
                        Dispatcher.UIThread.RunJobs();
                    }
                }

                System.Console.WriteLine(
                    $"[perf] mainWindowCtor={ctorMs:F1}ms coldMax={coldMax:F1}ms warmMax={warmMax:F1}ms pages={Pages}");
                System.Console.WriteLine("[perf] cold " + string.Join(' ', cold));
                System.Console.WriteLine("[perf] warm " + string.Join(' ', warm));

                // 这是「数量级回归」的门槛，不是体验指标：无头平台走 Skia 软件渲染，
                // 同一份代码在本机上单页冷切换 40~280ms、热切换 10~160ms 波动很大，
                // 真实 GPU 渲染下的绝对值要小得多。这里只挡住「某个页面退化成秒级」这类问题。
                Assert.True(warmMax < 600, $"已缓存页面切换应在 600ms 内：{warmMax:F1}ms");
                Assert.True(coldMax < 1500, $"首次打开页面应在 1500ms 内：{coldMax:F1}ms");
            }
            finally
            {
                window?.Close();
                LocalSettings.Current.CloseAction = closeAction;
                LocalSettings.SuppressPersistence = suppressPersistence;
                UiAnimations.WindowActive = windowActive;
                UiAnimations.Enabled = animations;
                UiAnimations.Suspended = suspended;
                YamlRead.DataRoot = previousRoot;
                try
                {
                    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        });
    }
}
