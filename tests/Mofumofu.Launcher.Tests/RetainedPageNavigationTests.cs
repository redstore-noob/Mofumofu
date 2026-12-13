using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.ExtensionAPI.Data;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

[Collection("AgentSettings")]
public sealed class RetainedPageNavigationTests
{
    private sealed class Probe : UserControl, IRetainedPage
    {
        public int Attached, Detached, Activated, Paused;

        public Probe()
        {
            AttachedToVisualTree += (_, _) => Attached++;
            DetachedFromVisualTree += (_, _) => Detached++;
        }

        public void ActivatePage() => Activated++;
        public void DeactivatePage() => Paused++;
    }

    /// <summary>
    /// 转场期间新页会进位图缓存（缩放变成位图变换），转场结束后必须撤掉：
    /// 缓存不撤的话页面会被冻在缓存里，之后不再刷新。
    /// </summary>
    [Fact]
    public void Transition_uses_bitmap_cache_and_releases_it_afterwards()
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            var previousProfile = PerformancePolicy.Profile;
            bool? pressure = PerformancePolicy.MemoryPressureOverride;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            var closeAction = LocalSettings.Current.CloseAction;
            var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-data", "retained-cache-" + Guid.NewGuid().ToString("N")));
            MainWindow? window = null;
            UiAnimations.Suspended = false;
            bool animations = UiAnimations.Enabled;
            try
            {
                YamlRead.DataRoot = root.FullName;
                YamlRead.SetPrimaryGameDirectory(root.CreateSubdirectory("game").FullName);
                PerformancePolicy.MemoryPressureOverride = false;
                PerformancePolicy.SetProfile(PerformanceProfile.Game, persist: false);
                LocalSettings.Current.CloseAction = "exit";
                window = new MainWindow();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = true;

                var pages = (Dictionary<string, Control>)typeof(MainWindow)
                    .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
                var hosts = (Dictionary<string, Control>)typeof(MainWindow)
                    .GetField("_hostCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;

                var probe = new Probe();
                pages.Add("cached", probe);
                window.Navigate("cached");

                // 转场进行中：新页宿主应处于位图缓存模式。
                Assert.NotNull(hosts["cached"].CacheMode);

                // 等转场跑完（淡出 90ms + 淡入 210ms + 收尾余量）。
                using var wait = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
                var completion = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                completion.Tick += (_, _) =>
                {
                    if (hosts["cached"].CacheMode is null)
                        wait.Cancel();
                };
                completion.Start();
                try { Dispatcher.UIThread.MainLoop(wait.Token); }
                finally { completion.Stop(); }

                // 转场结束后必须撤掉缓存，否则页面会冻在缓存里。
                Assert.Null(hosts["cached"].CacheMode);
                Assert.True(probe.IsEffectivelyVisible);

                window.Close();
                window = null;
            }
            finally
            {
                window?.Close();
                LocalSettings.Current.CloseAction = closeAction;
                UiAnimations.WindowActive = windowActive;
                UiAnimations.Enabled = animations;
                UiAnimations.Suspended = suspended;
                PerformancePolicy.MemoryPressureOverride = pressure;
                PerformancePolicy.SetProfile(previousProfile, persist: false);
                YamlRead.DataRoot = oldRoot;
                try { root.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }

    /// <summary>
    /// 停用的页面只是「留在树上 + 透明」，不会真的从视觉树摘掉。
    /// 如果焦点还留在页面里的输入框上，键盘就会打到看不见的控件上，
    /// 因此停用时必须把焦点交还窗口。
    /// </summary>
    [Fact]
    public void Parking_moves_keyboard_focus_out_of_the_hidden_page()
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            var previousProfile = PerformancePolicy.Profile;
            bool? pressure = PerformancePolicy.MemoryPressureOverride;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            var closeAction = LocalSettings.Current.CloseAction;
            var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-data", "retained-focus-" + Guid.NewGuid().ToString("N")));
            MainWindow? window = null;
            UiAnimations.Suspended = false;
            bool animations = UiAnimations.Enabled;
            try
            {
                YamlRead.DataRoot = root.FullName;
                YamlRead.SetPrimaryGameDirectory(root.CreateSubdirectory("game").FullName);
                PerformancePolicy.MemoryPressureOverride = false;
                PerformancePolicy.SetProfile(PerformanceProfile.Game, persist: false);
                LocalSettings.Current.CloseAction = "exit";
                window = new MainWindow { AnimationsEnabled = false };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = false;
                var pages = (Dictionary<string, Control>)typeof(MainWindow)
                    .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;

                var probe = new Probe();
                var button = new Button { Content = "focus me" };
                probe.Content = button;
                pages.Add("focus", probe);
                window.Navigate("focus");
                Dispatcher.UIThread.RunJobs();

                button.Focus();
                Assert.Same(button, window.FocusManager?.GetFocusedElement());

                window.Navigate("home");
                Dispatcher.UIThread.RunJobs();

                var focused = window.FocusManager?.GetFocusedElement();
                Assert.NotSame(button, focused);
                Assert.Equal(0, probe.Opacity);

                window.Close();
                window = null;
            }
            finally
            {
                window?.Close();
                LocalSettings.Current.CloseAction = closeAction;
                UiAnimations.WindowActive = windowActive;
                UiAnimations.Enabled = animations;
                UiAnimations.Suspended = suspended;
                PerformancePolicy.MemoryPressureOverride = pressure;
                PerformancePolicy.SetProfile(previousProfile, persist: false);
                YamlRead.DataRoot = oldRoot;
                try { root.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }

    [Fact]
    public void Retention_is_opt_in_resumes_once_and_still_allows_physical_eviction()
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            var previousProfile = PerformancePolicy.Profile;
            bool? pressure = PerformancePolicy.MemoryPressureOverride;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            var closeAction = LocalSettings.Current.CloseAction;
            var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-data", "retained-" + Guid.NewGuid().ToString("N")));
            MainWindow? window = null;
            // Enabled 是用户开关与 !Suspended 的组合值，先解除挂起才读得到原开关。
            UiAnimations.Suspended = false;
            bool animations = UiAnimations.Enabled;
            try
            {
                YamlRead.DataRoot = root.FullName;
                YamlRead.SetPrimaryGameDirectory(root.CreateSubdirectory("game").FullName);
                PerformancePolicy.MemoryPressureOverride = false;
                PerformancePolicy.SetProfile(PerformanceProfile.Game, persist: false);
                using var plugin = PageComposer.Current.Add("wrapped", PageSlot.Footer, () => new Border());
                LocalSettings.Current.CloseAction = "exit";
                window = new MainWindow { AnimationsEnabled = false };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = false;
                // 只注入测试页，沿用真实 Wrap、转场收尾和 LRU；不替换产品中的页面工厂。
                var pages = (Dictionary<string, Control>)typeof(MainWindow)
                    .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
                var home = pages["home"];
                int homeDetached = 0;
                home.DetachedFromVisualTree += (_, _) => homeDetached++;
                var a = new Probe();
                pages.Add("a", a);
                window.Navigate("a");
                Assert.Equal(1, homeDetached);
                var b = new Probe();
                pages.Add("b", b);
                window.Navigate("b");
                Assert.Equal(1, a.Paused);
                Assert.Equal(0, a.Detached);
                // 停用的页面留在树上保持布局，但整体透明、不再接收输入，
                // 这样切回来时不必把整棵子树重新测量一遍。
                Assert.Equal(0, a.Opacity);
                Assert.True(a.IsEffectivelyVisible);
                Assert.Equal(2, pages.Count);
                window.Navigate("a");
                window.Navigate("a");
                Assert.Equal(1, a.Attached);
                Assert.Equal(1, a.Activated);
                Assert.True(a.IsEffectivelyVisible);
                Assert.Equal(1, a.Opacity);
                var wrapped = new Probe();
                pages.Add("wrapped", wrapped);
                window.Navigate("wrapped");
                Assert.Equal(1, b.Detached);
                Assert.False(pages.ContainsKey("b"));
                window.Navigate("a");
                Assert.Equal(1, wrapped.Detached);
                Assert.Equal(0, wrapped.Paused);
                Assert.Equal(2, pages.Count);

                UiAnimations.Enabled = true;
                var c = new Probe();
                var d = new Probe();
                pages.Add("c", c);
                window.Navigate("c");
                window.Navigate("a");
                pages.Add("d", d);
                window.Navigate("d");
                window.Navigate("a");
                Assert.True(pages.Count > 2);
                // 转场收尾由 DispatcherTimer 驱动；RunJobs 只排空现有作业，
                // 无头宿主没有常驻消息循环，必须在这里让 Dispatcher 处理定时器。
                using var wait = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
                var completion = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                completion.Tick += (_, _) =>
                {
                    if (pages.Count == 2 && c.Paused == 1 && d.Paused == 1)
                        wait.Cancel();
                };
                completion.Start();
                try { Dispatcher.UIThread.MainLoop(wait.Token); }
                finally { completion.Stop(); }
                Assert.Equal(2, pages.Count);
                Assert.True(a.IsEffectivelyVisible);
                Assert.Equal(1, a.Attached);
                Assert.Equal(1, c.Paused);
                Assert.Equal(1, d.Paused);
                window.Close();
                window.Navigate("home");
                Assert.Empty(pages);
                Assert.Equal(1, a.Detached);
                window = null;
            }
            finally
            {
                window?.Close();
                LocalSettings.Current.CloseAction = closeAction;
                UiAnimations.WindowActive = windowActive;
                UiAnimations.Enabled = animations;
                UiAnimations.Suspended = suspended;
                PerformancePolicy.MemoryPressureOverride = pressure;
                PerformancePolicy.SetProfile(previousProfile, persist: false);
                YamlRead.DataRoot = oldRoot;
                try { root.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }
}
