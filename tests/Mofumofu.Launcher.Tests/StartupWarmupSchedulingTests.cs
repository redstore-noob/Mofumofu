using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Xunit;
using Xunit.Abstractions;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 启动预热时序：预模糊快照（真机 60–100 ms 同步渲染 + 模糊）与页面预热必须排在开场动画之后，
/// 且首帧渲染时按需登记的构建和延时预热只能真正构建一次。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class StartupWarmupSchedulingTests
{
    private readonly ITestOutputHelper _output;

    public StartupWarmupSchedulingTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Preblur_snapshot_is_built_after_first_frame_gate_and_only_once()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            string originalRoot = YamlRead.DataRoot;
            string originalLogRoot = MofuCore.Log.LogWrite.DataRoot;
            var previousProfile = PerformancePolicy.Profile;
            bool originalPersistence = LocalSettings.SuppressPersistence;
            bool originalGlass = GlassEffects.Enabled;
            bool originalSuspended = UiAnimations.Suspended;
            bool originalWindowActive = UiAnimations.WindowActive;
            bool originalAnimations = UiAnimations.Enabled;
            DirectoryInfo? root = null;
            MainWindow? window = null;
            try
            {
                root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-data", "r12warmup-" + Guid.NewGuid().ToString("N")));
                YamlRead.DataRoot = root.FullName;
                YamlRead.SetPrimaryGameDirectory(root.CreateSubdirectory("game").FullName);
                MofuCore.Log.LogWrite.DataRoot = root.FullName;
                LocalSettings.SuppressPersistence = true;
                UiAnimations.Suspended = false;
                UiAnimations.WindowActive = true;
                UiAnimations.Enabled = true;
                PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
                settings.UiStyle = "neko";
                settings.Theme = "dark";
                ThemeManager.Apply("dark", "klein");
                GlassEffects.SetEnabled(true);

                // PerfTrace 的启动标记是进程级一次性的：只清空记录表，让本次启动重新记。
                var marksField = typeof(PerfTrace).GetField("Marks", BindingFlags.NonPublic | BindingFlags.Static)!;
                var gateField = typeof(PerfTrace).GetField("Gate", BindingFlags.NonPublic | BindingFlags.Static)!;
                lock (gateField.GetValue(null)!)
                    ((IList)marksField.GetValue(null)!).Clear();

                window = new MainWindow();
                window.Show();
                // 首帧渲染会执行 Opened 的 Background 任务（记 first-frame 并挂起延时候选）。
                Dispatcher.UIThread.RunJobs();
                // 走真实调度器时钟，让 320 ms 的预热计时器到点。
                using (var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(1800)))
                    Dispatcher.UIThread.MainLoop(wait.Token);
                Dispatcher.UIThread.RunJobs();

                Dictionary<string, double> marks = PerfTrace.Snapshot().ToDictionary(m => m.Name, m => m.Milliseconds);
                Assert.True(marks.ContainsKey("main-window-first-frame"), "启动首帧标记缺失");
                Assert.True(marks.ContainsKey("preblur-snapshot"), "预模糊快照没有在延时后自动补建");
                double gap = marks["preblur-snapshot"] - marks["main-window-first-frame"];
                _output.WriteLine($"first-frame→preblur-snapshot={gap:F1}ms");
                // NekoWindow 开场动画 210 ms；基准实现快照在首帧后 122–192 ms 就被同步构建（动画中途卡 60–100 ms）。
                Assert.True(gap >= 300, $"预模糊快照在首帧后 {gap:F1} ms 就完成了，仍与 210 ms 开场动画重叠");

                string logDirectory = MofuCore.Log.LogWrite.LogDirectory;
                int builds = Directory.GetFiles(logDirectory, "*.txt")
                    .SelectMany(File.ReadAllLines)
                    .Count(line => line.Contains("预模糊底图"));
                Assert.Equal(1, builds);

                // 快照已就绪，毛玻璃路径保持启用（期间卡片一直有原生毛玻璃兜底，不降级）。
                Assert.True(GlassEffects.BlurActive);

                window.Close();
                window = null;
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                window?.Close();
                YamlRead.DataRoot = originalRoot;
                MofuCore.Log.LogWrite.DataRoot = originalLogRoot;
                LocalSettings.SuppressPersistence = originalPersistence;
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                UiAnimations.WindowActive = originalWindowActive;
                UiAnimations.Suspended = originalSuspended;
                UiAnimations.Enabled = originalAnimations;
                PerformancePolicy.SetProfile(previousProfile, persist: false);
                if (GlassEffects.Enabled != originalGlass) GlassEffects.SetEnabled(originalGlass);
                ThemeManager.Apply(originalTheme, settings.AccentColor);
                try { root?.Delete(recursive: true); } catch { }
            }
        });
    }
}
