using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.ExtensionAPI;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

[Collection("AgentSettings")]
[Trait("Category", "UI")]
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
            int? pageBudget = PerformancePolicy.PageCacheBudgetOverride;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            var closeAction = LocalSettings.Current.CloseAction;
            var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-data", "retained-cache-" + Guid.NewGuid().ToString("N")));
            MainWindow? window = null;
            UiAnimations.Suspended = false;
            // 在「精美」下 Enabled 才是用户原始开关；先记录它，结束时连同策略一起恢复。
            PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
            bool animations = UiAnimations.Enabled;
            try
            {
                YamlRead.DataRoot = root.FullName;
                YamlRead.SetPrimaryGameDirectory(root.CreateSubdirectory("game").FullName);
                PerformancePolicy.MemoryPressureOverride = false;
                PerformancePolicy.PageCacheBudgetOverride = 2;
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

                DrainPendingTransitions();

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
                PerformancePolicy.PageCacheBudgetOverride = pageBudget;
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
    /// 连续快速切页会让上一轮转场的收尾被作废；
    /// 位图缓存必须随之还原，否则页面会永远停在缓存里不再刷新。
    /// </summary>
    [Fact]
    public void Rapid_navigation_releases_the_transition_bitmap_cache()
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            var previousProfile = PerformancePolicy.Profile;
            bool? pressure = PerformancePolicy.MemoryPressureOverride;
            int? pageBudget = PerformancePolicy.PageCacheBudgetOverride;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            var closeAction = LocalSettings.Current.CloseAction;
            var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-data", "retained-rapid-" + Guid.NewGuid().ToString("N")));
            MainWindow? window = null;
            UiAnimations.Suspended = false;
            // 在「精美」下 Enabled 才是用户原始开关；先记录它，结束时连同策略一起恢复。
            PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
            bool animations = UiAnimations.Enabled;
            try
            {
                YamlRead.DataRoot = root.FullName;
                YamlRead.SetPrimaryGameDirectory(root.CreateSubdirectory("game").FullName);
                PerformancePolicy.MemoryPressureOverride = false;
                PerformancePolicy.PageCacheBudgetOverride = 2;
                LocalSettings.Current.CloseAction = "exit";
                window = new MainWindow();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = true;

                var pages = (Dictionary<string, Control>)typeof(MainWindow)
                    .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
                var hosts = (Dictionary<string, Control>)typeof(MainWindow)
                    .GetField("_hostCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;

                pages.Add("a", new Probe());
                pages.Add("b", new Probe());
                window.Navigate("a");
                window.Navigate("b");
                window.Navigate("a");

                using var wait = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
                var completion = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                completion.Tick += (_, _) =>
                {
                    if (hosts["a"].CacheMode is null && hosts["b"].CacheMode is null)
                        wait.Cancel();
                };
                completion.Start();
                try { Dispatcher.UIThread.MainLoop(wait.Token); }
                finally { completion.Stop(); }

                Assert.Null(hosts["a"].CacheMode);
                Assert.Null(hosts["b"].CacheMode);

                DrainPendingTransitions();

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
                PerformancePolicy.PageCacheBudgetOverride = pageBudget;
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
    /// 转场的收尾由 DispatcherTimer 驱动；测试结束前把残留的计时器跑完，
    /// 否则它们会在下一个用例里触发，影响页面缓存的淘汰时机。
    /// </summary>
    private static void DrainPendingTransitions()
    {
        using var drain = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        try { Dispatcher.UIThread.MainLoop(drain.Token); }
        catch (OperationCanceledException) { }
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
            int? pageBudget = PerformancePolicy.PageCacheBudgetOverride;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            var closeAction = LocalSettings.Current.CloseAction;
            var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-data", "retained-focus-" + Guid.NewGuid().ToString("N")));
            MainWindow? window = null;
            UiAnimations.Suspended = false;
            // 在「精美」下 Enabled 才是用户原始开关；先记录它，结束时连同策略一起恢复。
            PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
            bool animations = UiAnimations.Enabled;
            try
            {
                YamlRead.DataRoot = root.FullName;
                YamlRead.SetPrimaryGameDirectory(root.CreateSubdirectory("game").FullName);
                PerformancePolicy.MemoryPressureOverride = false;
                PerformancePolicy.PageCacheBudgetOverride = 2;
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
                PerformancePolicy.PageCacheBudgetOverride = pageBudget;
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
            int? pageBudget = PerformancePolicy.PageCacheBudgetOverride;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            var closeAction = LocalSettings.Current.CloseAction;
            var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-data", "retained-" + Guid.NewGuid().ToString("N")));
            MainWindow? window = null;
            // Enabled 是用户开关、!Suspended 与策略的组合值；先解除挂起并临时切到精美才读得到原开关。
            UiAnimations.Suspended = false;
            PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
            bool animations = UiAnimations.Enabled;
            try
            {
                YamlRead.DataRoot = root.FullName;
                YamlRead.SetPrimaryGameDirectory(root.CreateSubdirectory("game").FullName);
                PerformancePolicy.MemoryPressureOverride = false;
                PerformancePolicy.PageCacheBudgetOverride = 2;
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
                // 主页也是保留页了：切走只是停用（still on tree、不可见），不物理摘挂。
                Assert.Equal(0, homeDetached);
                Assert.True(home.IsEffectivelyVisible);
                var b = new Probe();
                pages.Add("b", b);
                window.Navigate("b");
                // 这时候缓存预算（测试覆盖为 2 页）已经超了，停用中的主页会被淘汰，才真正摘挂。
                Assert.Equal(1, homeDetached);
                Assert.False(pages.ContainsKey("home"));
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

                // 转场收尾由 330 ms 的定时器驱动，测试跑到这一步时收尾是否已经发生取决于墙钟，
                // 「页面是否还在转场中」因此是竞态：转场中的页面受保护不会被淘汰，
                // 已经收尾的停用页可以被淘汰。为了让断言确定，先把缓存预算放宽，
                // 让这几个页面都能活到各自的转场收尾，最后再切回紧预算验证淘汰。
                PerformancePolicy.PageCacheBudgetOverride = null;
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
                // 切回紧预算：超出预算的页面按 LRU 物理淘汰。
                PerformancePolicy.PageCacheBudgetOverride = 2;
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
                PerformancePolicy.PageCacheBudgetOverride = pageBudget;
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
