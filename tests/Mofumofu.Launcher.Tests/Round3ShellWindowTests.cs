using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Mofumofu.Launcher.Web;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第三轮 shell 审计：主窗口事件退订、插件页缓存释放、语言重载资源释放、
/// 弹窗挂起 WebView2 的配对与关闭收尾。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class Round3ShellWindowTests
{
    private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const BindingFlags AllStatic = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    private sealed class DisposableProbe : Border, IDisposable
    {
        public int Disposed;
        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    private static T GetField<T>(object target, string name) =>
        (T)target.GetType().GetField(name, AllInstance)!.GetValue(target)!;

    private static void SetField(object target, string name, object? value) =>
        target.GetType().GetField(name, AllInstance)!.SetValue(target, value);

    private sealed record SavedState(
        string CloseAction,
        bool SuppressPersistence,
        bool Animations,
        bool Suspended,
        bool WindowActive);

    private static SavedState SaveState()
    {
        return new SavedState(
            LocalSettings.Current.CloseAction,
            LocalSettings.SuppressPersistence,
            UiAnimations.Enabled,
            UiAnimations.Suspended,
            UiAnimations.WindowActive);
    }

    private static void RestoreState(SavedState state)
    {
        LocalSettings.Current.CloseAction = state.CloseAction;
        LocalSettings.SuppressPersistence = state.SuppressPersistence;
        UiAnimations.Enabled = state.Animations;
        UiAnimations.Suspended = state.Suspended;
        UiAnimations.WindowActive = state.WindowActive;
    }

    private static MainWindow ShowMainWindow()
    {
        LocalSettings.SuppressPersistence = true;
        LocalSettings.Current.CloseAction = "exit";
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static bool IsWebHostSuspended(WebRegionHost host) =>
        (bool)typeof(WebRegionHost).GetField("_suspended", AllInstance)!.GetValue(host)!;

    private static int WebSuspendDepth() =>
        (int)typeof(WebRegionHost).GetField("_suspendDepth", AllStatic)!.GetValue(null)!;

    private static void DrainWebSuspension()
    {
        for (int i = 0; i < 16 && WebSuspendDepth() > 0; i++) WebRegionHost.ResumeAll();
    }

    /// <summary>
    /// NekoWindow 默认开启退出动画：Close() 会被推迟约 180ms 才真正关闭。
    /// 断言关闭收尾（OnClosed）的用例必须泵 Dispatcher 等到窗口真正消失。
    /// </summary>
    private static void CloseAndWait(MainWindow window)
    {
        window.Close();
        var watch = Stopwatch.StartNew();
        while (window.IsVisible && watch.ElapsedMilliseconds < 5000)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void New_settings_ask_on_first_close()
    {
        Assert.Equal("first", new LocalSettings().CloseAction);
    }

    [Fact]
    public void Activating_visible_maximized_window_preserves_its_state()
    {
        HeadlessUi.Run(() =>
        {
            SavedState state = SaveState();
            MainWindow? window = null;
            try
            {
                window = ShowMainWindow();
                window.WindowState = WindowState.Maximized;
                window.RestoreFromTray();
                Assert.Equal(WindowState.Maximized, window.WindowState);
                window.WindowState = WindowState.Minimized;
                window.RestoreFromTray();
                Assert.Equal(WindowState.Maximized, window.WindowState);
            }
            finally
            {
                if (window is not null) CloseAndWait(window);
                RestoreState(state);
            }
        });
    }

    [Fact]
    public void Closing_window_unsubscribes_static_download_task_events()
    {
        HeadlessUi.Run(() =>
        {
            SavedState state = SaveState();
            MainWindow? window = null;
            try
            {
                window = ShowMainWindow();
                CloseAndWait(window);
                MainWindow closed = window;
                window = null;

                foreach (string name in new[] { "Added", "Changed", "Removed", "FinishedCleared" })
                {
                    FieldInfo field = typeof(DownloadTaskService).GetField(name, BindingFlags.Public | BindingFlags.Static)!;
                    var handler = (Delegate?)field.GetValue(null);
                    bool retained = handler is not null &&
                                    handler.GetInvocationList().Any(d => ReferenceEquals(d.Target, closed));
                    Assert.False(retained, $"已关闭的 MainWindow 仍订阅着 DownloadTaskService.{name}");
                }
            }
            finally
            {
                if (window is not null) CloseAndWait(window);
                RestoreState(state);
            }
        });
    }

    [Fact]
    public void Disposing_plugin_page_token_releases_page_host_and_leaves_current_page()
    {
        HeadlessUi.Run(() =>
        {
            SavedState state = SaveState();
            MainWindow? window = null;
            IDisposable? token = null;
            try
            {
                window = ShowMainWindow();
                string pageId = "ext:r3shell:" + Guid.NewGuid().ToString("N");
                var probe = new DisposableProbe();
                token = MainWindow.RegisterPluginPage(pageId, "R3Plugin", new Border(), () => probe);
                window.Navigate(pageId);
                Dispatcher.UIThread.RunJobs();

                var pageCache = GetField<Dictionary<string, Control>>(window, "_pageCache");
                var hostCache = GetField<Dictionary<string, Control>>(window, "_hostCache");
                Assert.True(pageCache.ContainsKey(pageId));
                Assert.True(hostCache.TryGetValue(pageId, out Control? pluginHost));
                var pageHost = window.FindControl<Panel>("PageHost")!;
                Assert.Contains(pluginHost!, pageHost.Children);

                token.Dispose();
                Dispatcher.UIThread.RunJobs();

                Assert.NotEqual(pageId, GetField<string>(window, "_currentPage"));
                Assert.False(pageCache.ContainsKey(pageId), "插件页已注销，页面缓存里不应残留它");
                Assert.False(hostCache.ContainsKey(pageId), "插件页已注销，宿主缓存里不应残留它");
                Assert.DoesNotContain(pluginHost!, pageHost.Children);
                Assert.Equal(1, probe.Disposed);
            }
            finally
            {
                try { token?.Dispose(); } catch { }
                if (window is not null) CloseAndWait(window);
                RestoreState(state);
            }
        });
    }

    [Fact]
    public void Language_reload_releases_cached_page_resources()
    {
        HeadlessUi.Run(() =>
        {
            SavedState state = SaveState();
            MainWindow? window = null;
            WebRegionHost? injected = null;
            try
            {
                window = ShowMainWindow();
                var account = new AccountView();
                injected = new WebRegionHost(account, "skin/index.html", "r3-language-reload");
                SetField(account, "_skinEditorHost", injected);

                var pageCache = GetField<Dictionary<string, Control>>(window, "_pageCache");
                var hostCache = GetField<Dictionary<string, Control>>(window, "_hostCache");
                pageCache["account"] = account;
                hostCache["account"] = account;

                MethodInfo reload = typeof(MainWindow).GetMethod("ReloadForLanguageAsync", AllInstance)!;
                var task = (Task)reload.Invoke(window, null)!;
                var sw = Stopwatch.StartNew();
                while (!task.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(15))
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(5);
                }

                Assert.True(task.IsCompleted, "语言重载没有在预期时间内完成");
                if (task.IsFaulted) throw task.Exception!;

                var liveHosts = (System.Collections.IList)typeof(WebRegionHost)
                    .GetField("LiveHosts", AllStatic)!.GetValue(null)!;
                Assert.DoesNotContain(injected, liveHosts.Cast<object>());
                Assert.Null(GetField<object?>(account, "_skinEditorHost"));
                Assert.False(pageCache.ContainsKey("account"));
            }
            finally
            {
                injected?.Dispose();
                if (window is not null) CloseAndWait(window);
                RestoreState(state);
            }
        });
    }

    [Fact]
    public void Replacing_an_open_dialog_keeps_web_suspension_balanced()
    {
        HeadlessUi.Run(() =>
        {
            SavedState state = SaveState();
            MainWindow? window = null;
            WebRegionHost? host = null;
            try
            {
                window = ShowMainWindow();
                UiAnimations.Enabled = false;
                host = new WebRegionHost(window, "skin/index.html", "r3-dialog-replace");
                Assert.False(IsWebHostSuspended(host));
                var dialogHost = window.FindControl<MofuDialogHost>("DialogHost")!;

                dialogHost.Manager.CreateDialog().WithTitle("one").WithContent(new Border()).Dismiss().TryShow();
                Dispatcher.UIThread.RunJobs();
                Assert.True(IsWebHostSuspended(host));

                // 弹窗还开着时又来了一个弹窗：旧弹窗被直接替换，不会触发 OnDialogDismissed。
                dialogHost.Manager.CreateDialog().WithTitle("two").WithContent(new Border()).Dismiss().TryShow();
                Dispatcher.UIThread.RunJobs();
                Assert.True(IsWebHostSuspended(host));

                dialogHost.Manager.DismissDialog();
                Dispatcher.UIThread.RunJobs();

                Assert.False(IsWebHostSuspended(host), "弹窗全部关闭后 WebView2 宿主必须恢复显示");
                Assert.Equal(0, WebSuspendDepth());
            }
            finally
            {
                DrainWebSuspension();
                host?.Dispose();
                if (window is not null) CloseAndWait(window);
                RestoreState(state);
            }
        });
    }

    [Fact]
    public void Closing_window_with_open_dialog_releases_web_suspension()
    {
        HeadlessUi.Run(() =>
        {
            SavedState state = SaveState();
            MainWindow? window = null;
            WebRegionHost? host = null;
            try
            {
                window = ShowMainWindow();
                UiAnimations.Enabled = false;
                host = new WebRegionHost(window, "skin/index.html", "r3-dialog-close");
                var dialogHost = window.FindControl<MofuDialogHost>("DialogHost")!;
                dialogHost.Manager.CreateDialog().WithTitle("open").WithContent(new Border()).Dismiss().TryShow();
                Dispatcher.UIThread.RunJobs();
                Assert.True(IsWebHostSuspended(host));

                CloseAndWait(window);
                window = null;

                Assert.Equal(0, WebSuspendDepth());
                Assert.False(IsWebHostSuspended(host), "窗口关闭后 WebView2 的全局挂起计数必须归零");
            }
            finally
            {
                DrainWebSuspension();
                host?.Dispose();
                if (window is not null) CloseAndWait(window);
                RestoreState(state);
            }
        });
    }

    [Fact]
    public void Malformed_verify_install_loader_argument_does_not_crash_main_window()
    {
#if MOFU_CI
        return;
#else
        HeadlessUi.Run(() =>
        {
            SavedState state = SaveState();
            string[] previousArgs = Program.LaunchArguments;
            MainWindow? window = null;
            try
            {
                typeof(Program).GetProperty("LaunchArguments", BindingFlags.Public | BindingFlags.Static)!
                    .SetValue(null, new[] { "--verify-install-loader", "not-a-number" });
                Assert.Equal(new[] { "--verify-install-loader", "not-a-number" }, Program.LaunchArguments);

                window = ShowMainWindow();
                // --verify-install-loader 在 1.5s 后由 DispatcherTimer 打开安装面板，非法数字不能把 UI 线程掀翻。
                var sw = Stopwatch.StartNew();
                Exception? timerError = null;
                try
                {
                    while (sw.Elapsed < TimeSpan.FromMilliseconds(2300))
                    {
                        Dispatcher.UIThread.RunJobs();
                        Thread.Sleep(20);
                    }
                }
                catch (Exception error)
                {
                    timerError = error;
                }

                Assert.Null(timerError);
            }
            finally
            {
                if (window is not null) CloseAndWait(window);
                typeof(Program).GetProperty("LaunchArguments", BindingFlags.Public | BindingFlags.Static)!
                    .SetValue(null, previousArgs);
                RestoreState(state);
            }
        });
#endif
    }
}
