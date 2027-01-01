using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 游戏窗口就绪后（不是点击启动的瞬间）：临时挂起毛玻璃（不改写用户的 PanelBlur 设置）、
/// 立即把页面缓存压到只留当前展示页（MofuAgent 页仍受保护），退出游戏后按当前设置恢复。
/// 所有性能策略档位都生效；窗口就绪前失败 / 取消不会触发清理。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class GameSessionGlassTests
{
    private sealed class Probe : UserControl
    {
    }

    [Fact]
    public void Game_session_suspends_glass_without_overwriting_panel_blur_setting()
    {
        HeadlessUi.Run(() =>
        {
            LocalSettings settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            string originalAccent = settings.AccentColor;
            bool originalPanelBlur = settings.PanelBlur;
            bool originalGlass = GlassEffects.Enabled;
            WallpaperSettings wallpaper = WallpaperService.Instance.Settings;
            bool originalWallpaperEnabled = wallpaper.Enabled;
            try
            {
                settings.UiStyle = "neko";
                settings.PanelBlur = true;
                wallpaper.Enabled = false;
                ThemeManager.Apply("dark", originalAccent);
                GlassEffects.SetSessionSuspended(false);
                GlassEffects.SetEnabled(true);
                Assert.True(GlassEffects.BlurActive);

                GlassEffects.SetSessionSuspended(true);
                Assert.False(GlassEffects.BlurActive);
                // 挂起只是临时生效状态：用户的开关与持久化设置都不被改写。
                Assert.True(GlassEffects.Enabled);
                Assert.True(settings.PanelBlur);

                // 会话中用户切换面板毛玻璃：仍然保持关闭；恢复后按用户最新选择生效。
                GlassEffects.SetEnabled(false);
                Assert.False(GlassEffects.BlurActive);
                GlassEffects.SetEnabled(true);
                Assert.False(GlassEffects.BlurActive);

                GlassEffects.SetSessionSuspended(false);
                Assert.True(GlassEffects.BlurActive);

                GlassEffects.SetSessionSuspended(true);
                GlassEffects.SetEnabled(false);
                GlassEffects.SetSessionSuspended(false);
                Assert.False(GlassEffects.BlurActive);
                GlassEffects.SetEnabled(true);
                Assert.True(GlassEffects.BlurActive);
            }
            finally
            {
                GlassEffects.SetSessionSuspended(false);
                wallpaper.Enabled = originalWallpaperEnabled;
                settings.UiStyle = originalStyle;
                settings.PanelBlur = originalPanelBlur;
                if (GlassEffects.Enabled != originalGlass) GlassEffects.SetEnabled(originalGlass);
                ThemeManager.Apply(originalTheme, originalAccent);
            }
        });
    }

    [Fact]
    public void Launching_cleans_up_only_after_the_game_window_is_ready_and_restores_on_exit()
    {
        HeadlessUi.Run(() =>
        {
            LocalSettings settings = LocalSettings.Current;
            string oldRoot = YamlRead.DataRoot;
            var previousProfile = PerformancePolicy.Profile;
            bool originalUiAnimations = settings.UiAnimations;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            string originalAccent = settings.AccentColor;
            bool originalPanelBlur = settings.PanelBlur;
            bool originalGlass = GlassEffects.Enabled;
            bool originalAnimationsEnabled = UiAnimations.Enabled;
            bool originalSuspended = UiAnimations.Suspended;
            bool originalWindowActive = UiAnimations.WindowActive;
            var closeAction = settings.CloseAction;
            WallpaperSettings wallpaper = WallpaperService.Instance.Settings;
            bool originalWallpaperEnabled = wallpaper.Enabled;
            DirectoryInfo root = Directory.CreateDirectory(Path.Combine(
                AppContext.BaseDirectory, "test-data", "game-session-" + Guid.NewGuid().ToString("N")));
            MainWindow? window = null;
            try
            {
                YamlRead.DataRoot = root.FullName;
                YamlRead.SetPrimaryGameDirectory(root.CreateSubdirectory("game").FullName);
                settings.CloseAction = "exit";
                settings.UiStyle = "neko";
                settings.PanelBlur = true;
                settings.UiAnimations = false;
                wallpaper.Enabled = false;
                PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
                UiAnimations.Suspended = false;
                UiAnimations.WindowActive = true;
                ThemeManager.Apply("dark", originalAccent);
                GlassEffects.SetSessionSuspended(false);
                GlassEffects.SetEnabled(true);

                window = new MainWindow();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = false;
                Assert.True(GlassEffects.BlurActive);
                _ = LaunchController.Shared;

                var pages = (Dictionary<string, Control>)typeof(MainWindow)
                    .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
                var hosts = (Dictionary<string, Control>)typeof(MainWindow)
                    .GetField("_hostCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;

                pages["cached1"] = new Probe();
                pages["cached2"] = new Probe();
                pages["mofuagent"] = new Probe();
                window.Navigate("cached1");
                window.Navigate("cached2");
                window.Navigate("cached1");
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("cached2", pages.Keys);
                Assert.Contains("mofuagent", pages.Keys);

                // 点击启动（进入「正在启动…」准备阶段）：会话开始，但窗口还没就绪，不清理。
                Assert.True(LaunchProgress.Shared.BeginSimulatedRun("测试实例 Alpha", "1.20.4"));
                Dispatcher.UIThread.RunJobs();
                Assert.True(PerformancePolicy.GameSessionActive);
                Assert.True(GameState.IsRunning);
                Assert.False(GameState.IsGameWindowReady);
                Assert.Contains("cached2", pages.Keys);
                Assert.True(GlassEffects.BlurActive);

                // 游戏窗口就绪：立刻压页面缓存到 1（只留当前页；MofuAgent 页受保护）并挂起毛玻璃。
                LaunchProgress.Shared.SimulateWindowReady();
                Dispatcher.UIThread.RunJobs();
                Assert.True(GameState.IsGameWindowReady);
                Assert.True(PerformancePolicy.GameSessionActive);
                Assert.Equal(new[] { "cached1", "mofuagent" }, pages.Keys.OrderBy(k => k).ToArray());
                Assert.Contains("cached1", hosts.Keys);
                Assert.DoesNotContain("cached2", hosts.Keys);
                Assert.False(GlassEffects.BlurActive);
                Assert.True(GlassEffects.Enabled);
                Assert.True(settings.PanelBlur);

                // 取消 / 退出：恢复毛玻璃与页面缓存预算。
                LaunchProgress.Shared.Cancel();
                Dispatcher.UIThread.RunJobs();
                Assert.False(GameState.IsRunning);
                Assert.False(GameState.IsGameWindowReady);
                Assert.False(PerformancePolicy.GameSessionActive);
                Assert.True(GlassEffects.BlurActive);

                // 窗口就绪前取消：从未清理，页面缓存与毛玻璃都保持原样。
                pages["cached2"] = new Probe();
                Assert.True(LaunchProgress.Shared.BeginSimulatedRun("测试实例 Beta", "1.20.4"));
                Dispatcher.UIThread.RunJobs();
                LaunchProgress.Shared.Cancel();
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("cached2", pages.Keys);
                Assert.True(GlassEffects.BlurActive);

                // 所有性能策略档位都生效：关闭 / 动态下同样在窗口就绪时挂起、结束时恢复。
                foreach (PerformanceProfile profile in new[] { PerformanceProfile.Off, PerformanceProfile.Dynamic })
                {
                    PerformancePolicy.SetProfile(profile, persist: false);
                    Assert.True(LaunchProgress.Shared.BeginSimulatedRun("测试实例 档位", "1.20.4"));
                    Dispatcher.UIThread.RunJobs();
                    LaunchProgress.Shared.SimulateWindowReady();
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(GlassEffects.BlurActive);
                    LaunchProgress.Shared.Cancel();
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(GlassEffects.BlurActive);
                }

                // 游戏窗口已就绪时关闭窗口：挂起标志必须在关闭清理里复位，避免同进程后续窗口一直没毛玻璃。
                Assert.True(LaunchProgress.Shared.BeginSimulatedRun("测试实例 关闭", "1.20.4"));
                Dispatcher.UIThread.RunJobs();
                LaunchProgress.Shared.SimulateWindowReady();
                Dispatcher.UIThread.RunJobs();
                Assert.False(GlassEffects.BlurActive);
                window.Close();
                window = null;
                Dispatcher.UIThread.RunJobs();
                Assert.False(GlassEffects.SessionSuspended);
                Assert.True(GlassEffects.BlurActive);
            }
            finally
            {
                try
                {
                    if (LaunchProgress.Shared.IsRunning) LaunchProgress.Shared.Cancel();
                    if (LaunchController.Shared.State != LaunchUiState.Idle) LaunchController.Shared.Cancel();
                }
                catch
                {
                }

                if (GameState.IsRunning) GameState.Stop();
                GlassEffects.SetSessionSuspended(false);
                Dispatcher.UIThread.RunJobs();
                window?.Close();
                wallpaper.Enabled = originalWallpaperEnabled;
                settings.CloseAction = closeAction;
                settings.UiAnimations = originalUiAnimations;
                settings.UiStyle = originalStyle;
                settings.PanelBlur = originalPanelBlur;
                UiAnimations.Suspended = originalSuspended;
                UiAnimations.WindowActive = originalWindowActive;
                UiAnimations.Enabled = originalAnimationsEnabled;
                PerformancePolicy.SetProfile(previousProfile, persist: false);
                if (GlassEffects.Enabled != originalGlass) GlassEffects.SetEnabled(originalGlass);
                ThemeManager.Apply(originalTheme, originalAccent);
                YamlRead.DataRoot = oldRoot;
                try { root.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }
}
