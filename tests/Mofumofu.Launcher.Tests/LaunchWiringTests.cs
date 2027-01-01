using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Account;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 启动接线回归：开始栏 / 下载页 / 小组件选中的实例与账号必须真的被启动管线使用；
/// 上一轮启动迟到的收尾不能污染新一轮；过期时间缺失的正版令牌不能把启动卡在「读取凭据失败」。
/// </summary>
[Collection("AgentSettings")]
public sealed class LaunchWiringTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;
    private readonly string _previousSelectedInstance;
    private readonly bool _previousSuppress;

    public LaunchWiringTests()
    {
        // GameState.SetVersion 会派发 Changed；先确保无头 Avalonia UI 线程已建立，
        // 免得 Dispatcher.UIThread 被绑到 xunit 线程上，后续导航/界面测试再初始化时冲突。
        HeadlessUi.Run(() => { });
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "launch-wiring-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _previousDataRoot = YamlRead.DataRoot;
        _previousSelectedInstance = LocalSettings.Current.SelectedInstanceId;
        _previousSuppress = LocalSettings.SuppressPersistence;
        YamlRead.DataRoot = _root;
        LocalSettings.SuppressPersistence = true;
        LocalSettings.Current.SelectedInstanceId = string.Empty;
        GameState.ResetForTests();
        WriteInstance("old-instance");
        WriteInstance("new-instance");
        YamlRead.SaveGameDirectory(Path.Combine(_root, ".minecraft"));
    }

    public void Dispose()
    {
        GameState.ResetForTests();
        LocalSettings.Current.SelectedInstanceId = _previousSelectedInstance;
        LocalSettings.SuppressPersistence = _previousSuppress;
        YamlRead.DataRoot = _previousDataRoot;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void WriteInstance(string id)
    {
        string directory = Path.Combine(_root, ".minecraft", "versions", id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, id + ".json"),
            "{\"id\":\"" + id + "\",\"type\":\"release\",\"mainClass\":\"net.minecraft.client.main.Main\",\"libraries\":[]}");
    }

    [Fact]
    public void Broken_selected_instance_is_not_replaced_by_another_instance()
    {
        File.WriteAllText(Path.Combine(_root, ".minecraft", "versions", "new-instance", "new-instance.json"), "{");
        GameState.SetVersion("new-instance");
        Assert.True(LaunchRequestResolver.TryResolve(out var options, out _, out _, out var reason), reason);
        Assert.Equal("new-instance", options.VersionId);
    }

    [Fact]
    public void Missing_selected_instance_does_not_launch_another_instance()
    {
        GameState.SetVersion("missing-instance");
        Assert.False(LaunchRequestResolver.TryResolve(out _, out _, out _, out _));
    }

    // ── 实例选择：选中的实例必须被启动解析器采用，且同步落盘 ─────────────────────

    [Fact]
    public void Selecting_an_instance_in_game_state_persists_it_for_launch_and_other_consumers()
    {
        LocalSettings.Current.SelectedInstanceId = "old-instance";

        GameState.SetVersion("new-instance");

        // 下载页安装完新版本 / 实例更新 / 桌面小组件都只调用 GameState.SetVersion；
        // 启动管线、Agent 与下次启动都读 LocalSettings.SelectedInstanceId，必须同步。
        Assert.Equal("new-instance", LocalSettings.Current.SelectedInstanceId);
        Assert.Equal("new-instance", GameState.SelectedVersion);
        Assert.True(GameState.HasSelectedVersion);
    }

    [Fact]
    public void TryResolve_launches_the_instance_selected_through_game_state_not_the_stale_persisted_one()
    {
        LocalSettings.Current.SelectedInstanceId = "old-instance";
        GameState.SetVersion("new-instance");

        bool resolved = LaunchRequestResolver.TryResolve(
            out MofuCore.Launch.MinecraftLaunchOptions options, out string displayName, out string versionLabel, out string reason);

        Assert.True(resolved, reason);
        Assert.Equal("new-instance", options.VersionId);
        Assert.Equal("new-instance", versionLabel);
        Assert.Contains("new-instance", displayName);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(_root, ".minecraft", "versions", "new-instance")),
            Path.GetFullPath(options.GameDirectory!));
    }

    [Fact]
    public void TryResolve_falls_back_to_the_persisted_instance_when_no_explicit_selection_exists()
    {
        LocalSettings.Current.SelectedInstanceId = "old-instance";
        GameState.ResetForTests();

        bool resolved = LaunchRequestResolver.TryResolve(
            out MofuCore.Launch.MinecraftLaunchOptions options, out _, out string versionLabel, out string reason);

        Assert.True(resolved, reason);
        Assert.Equal("old-instance", options.VersionId);
        Assert.Equal("old-instance", versionLabel);
    }

    [Fact]
    public void Empty_selection_placeholder_is_not_treated_as_selected_after_language_switch()
    {
        HeadlessUi.Run(() =>
        {
            string previousLang = L.CurrentLanguage;
            string previousSelectedInstance = LocalSettings.Current.SelectedInstanceId;
            string previousSelectedAccount = LocalSettings.Current.SelectedAccountName;
            bool previousSuppress = LocalSettings.SuppressPersistence;
            try
            {
                LocalSettings.SuppressPersistence = true;
                LocalSettings.Current.SelectedInstanceId = string.Empty;
                LocalSettings.Current.SelectedAccountName = string.Empty;

                // 复刻全量混跑污染路径：在英文环境下 Reset（旧实现把 "No version" 存进字段），再切中文。
                L.SetLanguage("en-US");
                GameState.ResetForTests();
                L.SetLanguage("zh-CN");

                Assert.False(GameState.HasSelectedVersion);
                Assert.False(GameState.HasSelectedAccount);
                Assert.Equal(L.T("Shell.StartBar.NoVersion", "未选择版本"), GameState.SelectedVersion);
                Assert.Equal(L.T("Shell.StartBar.NoAccount", "未选择账号"), GameState.SelectedAccount);

                L.SetLanguage("en-US");
                Assert.False(GameState.HasSelectedVersion);
                Assert.False(GameState.HasSelectedAccount);
                Assert.False(string.IsNullOrWhiteSpace(GameState.SelectedVersion));
            }
            finally
            {
                LocalSettings.Current.SelectedInstanceId = previousSelectedInstance;
                LocalSettings.Current.SelectedAccountName = previousSelectedAccount;
                LocalSettings.SuppressPersistence = previousSuppress;
                GameState.ResetForTests();
                L.SetLanguage(previousLang);
            }
        });
    }

    [Fact]
    public void SetVersion_empty_clears_selection_and_persists_without_repeating_notifications()
    {
        HeadlessUi.Run(() =>
        {
            string previousSelectedInstance = LocalSettings.Current.SelectedInstanceId;
            bool previousSuppress = LocalSettings.SuppressPersistence;
            try
            {
                LocalSettings.SuppressPersistence = true;
                LocalSettings.Current.SelectedInstanceId = "old-instance";
                GameState.ResetForTests();
                Assert.True(GameState.HasSelectedVersion);

                int changedCount = 0;
                void Handler() => changedCount++;
                GameState.Changed += Handler;
                try
                {
                    GameState.SetVersion(string.Empty);
                    Assert.Equal(1, changedCount);
                    Assert.False(GameState.HasSelectedVersion);
                    Assert.Equal(string.Empty, LocalSettings.Current.SelectedInstanceId);
                    Assert.Equal(L.T("Shell.StartBar.NoVersion", "未选择版本"), GameState.SelectedVersion);

                    GameState.SetVersion("   ");
                    Assert.Equal(1, changedCount);

                    GameState.SetVersion("new-instance");
                    Assert.Equal(2, changedCount);
                    Assert.True(GameState.HasSelectedVersion);
                    Assert.Equal("new-instance", GameState.SelectedVersion);
                }
                finally
                {
                    GameState.Changed -= Handler;
                }
            }
            finally
            {
                LocalSettings.Current.SelectedInstanceId = previousSelectedInstance;
                LocalSettings.SuppressPersistence = previousSuppress;
                GameState.ResetForTests();
            }
        });
    }

    // ── 正版令牌过期判定 ─────────────────────────────────────────────────────────

    [Fact]
    public void Microsoft_token_without_expiry_timestamp_is_treated_as_expired_instead_of_throwing()
    {
        // MofuCore.MicrosoftAccount.IsExpired 对 default(DateTimeOffset) 会因 MinValue.AddMinutes(-5) 溢出抛异常；
        // 启动前解析必须把它当作已过期走刷新，而不是让整次启动报「读取账号凭据失败」。
        var missingExpiry = new MicrosoftAccount { Username = "LegacyAccount", ExpiresAt = default };
        Assert.True(LaunchAccountResolver.IsMicrosoftTokenExpired(missingExpiry));

        Assert.False(LaunchAccountResolver.IsMicrosoftTokenExpired(
            new MicrosoftAccount { ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) }));
        Assert.True(LaunchAccountResolver.IsMicrosoftTokenExpired(
            new MicrosoftAccount { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }));
    }

    // ── 启动运行代号：上一轮迟到的收尾不能结束 / 污染新一轮 ─────────────────────

    [Fact]
    public void Stale_run_finish_from_a_cancelled_launch_is_ignored_after_a_new_launch_starts()
    {
        var progress = new LaunchProgress();
        var completed = new List<LaunchCompletedEventArgs>();
        try
        {
            Assert.True(progress.BeginSimulatedRun("run-A"));
            long generationA = progress.RunGeneration;
            Assert.True(progress.Cancel());
            Assert.False(progress.IsRunning);

            Assert.True(progress.BeginSimulatedRun("run-B"));
            long generationB = progress.RunGeneration;
            Assert.NotEqual(generationA, generationB);
            Assert.True(progress.IsRunning);
            // 只记录 run-B 开始之后的事件；run-A 自己的取消收尾已在此前发生。
            progress.Completed += (_, args) => completed.Add(args);

            // 模拟 run-A 的进程退出等待 / 异常处理在 run-B 开始之后才回来。
            progress.CompleteForRun(generationA, 0, "stale finish");
            progress.FailStageForRun(generationA, "verify", "stale failure");

            Assert.True(progress.IsRunning);
            Assert.Equal("run-B", progress.InstanceName);
            Assert.Null(progress.LastCompleted);
            Assert.Empty(completed);
            Assert.Equal(LaunchStageState.Running, progress.Stages.Single(stage => stage.Id == "verify").State);
            Assert.DoesNotContain(progress.Stages, stage => stage.State == LaunchStageState.Failed);

            // 属于 run-B 自己的收尾照常生效。
            progress.CompleteForRun(generationB, 0, "ok");
            Assert.False(progress.IsRunning);
            LaunchCompletedEventArgs final = Assert.Single(completed);
            Assert.True(final.Success);
            Assert.False(final.Cancelled);
            Assert.Equal("ok", final.Message);
        }
        finally
        {
            if (progress.IsRunning) progress.Cancel();
        }
    }

    [Fact]
    public void Cancelling_a_simulated_run_reports_cancelled_without_a_fake_exit_code()
    {
        var progress = new LaunchProgress();
        try
        {
            Assert.True(progress.BeginSimulatedRun("run-cancel"));
            Assert.True(progress.Cancel());

            LaunchCompletedEventArgs last = Assert.IsType<LaunchCompletedEventArgs>(progress.LastCompleted);
            Assert.True(last.Cancelled);
            Assert.Null(last.ExitCode);
            Assert.False(progress.IsRunning);
        }
        finally
        {
            if (progress.IsRunning) progress.Cancel();
        }
    }

    [Fact]
    public void Game_output_from_a_cancelled_or_superseded_run_cannot_mark_the_next_run_window_ready()
    {
        var progress = new LaunchProgress();
        int windowReadyEvents = 0;
        progress.WindowReady += () => Interlocked.Increment(ref windowReadyEvents);
        const string renderLine = "[Render thread/INFO]: Backend library: LWJGL version 3.3.3";
        try
        {
            Assert.True(progress.BeginSimulatedRun("run-A"));
            long generationA = progress.RunGeneration;
            Assert.True(progress.Cancel());

            // run-A 取消后，进程已排队的渲染线程输出才到达：不能把已取消的启动重新标成窗口就绪。
            progress.HandleSimulatedGameOutput(generationA, renderLine);
            Assert.False(progress.IsWindowReady);
            Assert.Equal(0, windowReadyEvents);
            Assert.False(progress.IsRunning);
            Assert.NotEqual(LaunchStageState.Succeeded, progress.Stages.Single(stage => stage.Id == "process").State);
            Assert.NotEqual(LaunchStageState.Succeeded, progress.Stages.Single(stage => stage.Id == "window").State);

            // run-B 开始后，run-A 残留的输出同样必须按代号丢弃，不能污染 run-B 的阶段与窗口状态。
            Assert.True(progress.BeginSimulatedRun("run-B"));
            long generationB = progress.RunGeneration;
            progress.HandleSimulatedGameOutput(generationA, renderLine);
            Assert.False(progress.IsWindowReady);
            Assert.Equal(0, windowReadyEvents);
            Assert.Equal(LaunchStageState.Running, progress.Stages.Single(stage => stage.Id == "verify").State);
            Assert.Equal(LaunchStageState.Pending, progress.Stages.Single(stage => stage.Id == "window").State);

            // run-B 自己的输出正常生效。
            progress.HandleSimulatedGameOutput(generationB, renderLine);
            Assert.True(progress.IsWindowReady);
            Assert.Equal(1, windowReadyEvents);
            Assert.Equal(LaunchStageState.Succeeded, progress.Stages.Single(stage => stage.Id == "window").State);
            Assert.True(progress.Cancel());
        }
        finally
        {
            if (progress.IsRunning) progress.Cancel();
        }
    }
}
