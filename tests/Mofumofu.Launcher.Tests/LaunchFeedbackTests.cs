using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 启动体验：点击后立即出现的全局浮层、7 阶段进度、失败提示与重试。
/// 所有用例只使用 LaunchProgress 的内存模拟接缝，不会调用 GameLaunch，也不会启动真实 Minecraft。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
[Trait("Gate", "Smoke")]
public sealed class LaunchFeedbackTests
{
    private static readonly string[] StageIds =
    {
        "verify", "download", "natives", "java", "arguments", "process", "window",
    };

    private static readonly string[] OtherLanguages =
    {
        "zh-TW", "en-US", "ja-JP", "de-DE", "ru-RU", "eo",
    };

    // ── 1. 点击后 1 秒内就有反应，并且取消后不会留下假 Running ─────────────────────

    [Fact]
    public void Click_shows_feedback_within_one_second_and_cancel_restores_idle()
    {
        HeadlessUi.Run(() =>
        {
            using var scope = new LaunchFeedbackScope();
            SettleLaunchState();
            MainWindow? window = null;
            try
            {
                window = ShowWindow(out LaunchFlowOverlay overlay);
                Assert.False(overlay.IsVisible);
                Assert.Equal(LaunchFlowPhase.Hidden, overlay.Phase);

                var clock = Stopwatch.StartNew();
                bool started = LaunchController.Shared.StartInteractive();
                clock.Stop();

                Assert.True(started);
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1),
                    $"从点击到出现反馈耗时 {clock.Elapsed.TotalMilliseconds:0}ms，应小于 1000ms");
                Assert.Equal(LaunchUiState.Launching, LaunchController.Shared.State);
                Assert.True(overlay.IsVisible);
                Assert.Equal(LaunchFlowPhase.Launching, overlay.Phase);
                Assert.Contains("正在启动游戏", overlay.TitleText);
                Assert.Contains("当前阶段：正在解析实例与 Java 运行时", overlay.ActivityText);
                Assert.Equal(7, overlay.Rows.Count);
                Assert.All(overlay.Rows, row => Assert.Equal("待开始", row.State.Text));
                Assert.Equal("0%", overlay.PercentText);
                Assert.Equal(0d, overlay.OverallValue);
                Assert.True(window.FindControl<Grid>("LaunchStatus")!.IsVisible);
                Assert.Equal("0%", window.FindControl<TextBlock>("LaunchPercent")!.Text);
                Assert.Contains("取消启动", overlay.ActionTexts);
                Assert.Contains("目标实例：", overlay.TargetText);

                LaunchController.Shared.Cancel();
                Assert.False(window.FindControl<Grid>("LaunchStatus")!.IsVisible);
                Assert.True(window.FindControl<StackPanel>("LaunchAction")!.IsVisible);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(LaunchUiState.Idle, LaunchController.Shared.State);
                Assert.False(LaunchProgress.Shared.IsRunning);
                Assert.False(GameState.IsRunning);
                Assert.False(overlay.IsVisible);
                Assert.Equal(LaunchFlowPhase.Hidden, overlay.Phase);

                // 后台解析若恰好通知回来，必须被 epoch 丢弃，不能把状态重新拉回 Launching。
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(LaunchUiState.Idle, LaunchController.Shared.State);
                Assert.False(overlay.IsVisible);
            }
            finally
            {
                window?.Close();
                SettleLaunchState();
            }
        });
    }

    // ── 2. 7 阶段状态 / 耗时 / 进度 / 最近日志 / 窗口就绪 → 游戏运行中 ──────────────

    [Fact]
    public void Simulated_run_shows_all_seven_stages_states_durations_progress_and_logs()
    {
        HeadlessUi.Run(() =>
        {
            using var scope = new LaunchFeedbackScope();
            SettleLaunchState();
            string directory = Path.GetTempPath();
            MainWindow? window = null;
            try
            {
                window = ShowWindow(out LaunchFlowOverlay overlay);
                Assert.True(LaunchProgress.Shared.BeginSimulatedRun("测试实例 Alpha", "1.20.4", directory));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(LaunchFlowPhase.Launching, overlay.Phase);
                Assert.True(overlay.IsVisible);
                Assert.Equal(7, overlay.Rows.Count);
                Assert.Equal(StageIds, overlay.Rows.Select(row => row.Stage.Id).ToArray());
                Assert.Equal("启动步骤 · 0/7", overlay.StepsHeaderText);
                Assert.Contains("目标实例：测试实例 Alpha", overlay.TargetText);
                Assert.Contains("初始化启动流程", overlay.LogText);

                var first = overlay.Rows[0];
                Assert.Equal("进行中", first.State.Text);
                Assert.Equal("●", first.Glyph.Text);
                Assert.True(first.Detail.IsVisible);
                Assert.False(string.IsNullOrWhiteSpace(first.Detail.Text));
                Assert.Matches(@"^\d+\.\ds$", first.Duration.Text);
                for (int i = 1; i < overlay.Rows.Count; i++)
                {
                    var pending = overlay.Rows[i];
                    Assert.Equal("待开始", pending.State.Text);
                    Assert.Equal("○", pending.Glyph.Text);
                    Assert.False(pending.Detail.IsVisible);
                    Assert.True(string.IsNullOrEmpty(pending.Duration.Text));
                }

                LaunchProgress.Shared.MarkStage("verify");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("已完成", overlay.Rows[0].State.Text);
                Assert.Equal("✓", overlay.Rows[0].Glyph.Text);
                Assert.False(overlay.Rows[0].Detail.IsVisible);
                Assert.Matches(@"^\d+\.\ds$", overlay.Rows[0].Duration.Text);
                Assert.Equal("启动步骤 · 1/7", overlay.StepsHeaderText);

                LaunchProgress.Shared.SkipStage("download");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("已跳过", overlay.Rows[1].State.Text);
                Assert.Equal("–", overlay.Rows[1].Glyph.Text);
                Assert.Equal("启动步骤 · 2/7", overlay.StepsHeaderText);

                const string nativesDetail = "正在解压 natives 到版本目录";
                LaunchProgress.Shared.ReportStage("natives", 0.5, nativesDetail);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("进行中", overlay.Rows[2].State.Text);
                Assert.Equal("●", overlay.Rows[2].Glyph.Text);
                Assert.True(overlay.Rows[2].Detail.IsVisible);
                Assert.Equal(nativesDetail, overlay.Rows[2].Detail.Text);
                Assert.InRange(overlay.OverallValue, 21.42, 21.44);
                Assert.Equal("21%", overlay.PercentText);
                Assert.Equal("21%", window.FindControl<TextBlock>("LaunchPercent")!.Text);
                Assert.InRange(window.FindControl<ProgressBar>("LaunchProgressBar")!.Value, 21.42, 21.44);

                LaunchProgress.Shared.MarkStage("natives");
                LaunchProgress.Shared.MarkStage("java");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("已完成", overlay.Rows[2].State.Text);
                Assert.Equal("已完成", overlay.Rows[3].State.Text);
                Assert.Equal("启动步骤 · 4/7", overlay.StepsHeaderText);
                Assert.Equal("43%", overlay.PercentText);

                LaunchProgress.Shared.ReportStage("arguments", 0.75, "正在拼接启动参数");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("进行中", overlay.Rows[4].State.Text);
                Assert.Equal("54%", overlay.PercentText);

                LaunchProgress.Shared.AppendSimulatedLog(LaunchLogLevel.Info, "[launch] 启动命令：java -version");
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("启动命令", overlay.LogText);
                Assert.Equal("进行中", overlay.Rows[4].State.Text);
                Assert.Equal("54%", overlay.PercentText);
                Assert.Equal("启动步骤 · 4/7", overlay.StepsHeaderText);

                LaunchProgress.Shared.MarkStage("arguments");
                LaunchProgress.Shared.ReportStage("process", 0.5, "Java 进程已启动");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("已完成", overlay.Rows[4].State.Text);
                Assert.Equal("进行中", overlay.Rows[5].State.Text);
                Assert.Equal("Java 进程已启动", overlay.Rows[5].Detail.Text);
                Assert.Equal("启动步骤 · 5/7", overlay.StepsHeaderText);
                Assert.Equal("64%", overlay.PercentText);

                LaunchProgress.Shared.AppendSimulatedLog(LaunchLogLevel.Warning, "[launch] 测试告警条目");
                LaunchProgress.Shared.AppendSimulatedLog(LaunchLogLevel.Info, "[launch] 测试信息条目");
                LaunchProgress.Shared.AppendSimulatedLog(LaunchLogLevel.Success, "[launch] 测试成功条目");
                Dispatcher.UIThread.RunJobs();
                string[] logLines = overlay.LogText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(4, logLines.Length);
                Assert.Contains("! [", overlay.LogText);
                Assert.Contains("✓ [", overlay.LogText);
                Assert.Contains("· [", overlay.LogText);
                Assert.Contains("启动命令", overlay.LogText);
                Assert.DoesNotContain("初始化启动流程", overlay.LogText);

                LaunchProgress.Shared.SimulateWindowReady();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(LaunchFlowPhase.Running, overlay.Phase);
                Assert.Equal("游戏运行中", overlay.TitleText);
                Assert.False(overlay.IsExpanded);
                Assert.False(overlay.StagesVisible);
                Assert.Equal("100%", overlay.PercentText);
                Assert.InRange(overlay.OverallValue, 99.9, 100.1);
                Assert.Contains("游戏窗口已就绪", overlay.ActivityText);
                Assert.Equal(4, overlay.ActionTexts.Count);
                Assert.Contains("查看步骤", overlay.ActionTexts);
                Assert.Contains("查看日志", overlay.ActionTexts);
                Assert.Contains("打开游戏目录", overlay.ActionTexts);
                Assert.Contains("停止游戏", overlay.ActionTexts);
                Assert.True(overlay.FolderButton.IsEnabled);
                Assert.True(overlay.IsVisible);

                Click(overlay.StepsToggleButton);
                Dispatcher.UIThread.RunJobs();
                Assert.True(overlay.IsExpanded);
                Assert.True(overlay.StagesVisible);
                Assert.Contains("收起步骤", overlay.ActionTexts);
                Assert.Equal("启动步骤 · 7/7", overlay.StepsHeaderText);
                Assert.All(overlay.Rows, row => Assert.True(
                    row.State.Text is "已完成" or "已跳过",
                    $"阶段 {row.Stage.Id} 状态异常：{row.State.Text}"));

                Click(overlay.StopButton);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(LaunchUiState.Idle, LaunchController.Shared.State);
                Assert.False(LaunchProgress.Shared.IsRunning);
                Assert.False(GameState.IsRunning);
                Assert.False(overlay.IsVisible);
                Assert.Equal(LaunchFlowPhase.Hidden, overlay.Phase);
            }
            finally
            {
                window?.Close();
                SettleLaunchState();
            }
        });
    }

    // ── 3. 失败时定位失败阶段 + 原因 + 下一步建议 + 重试 ─────────────────────────

    [Fact]
    public void Failure_pins_the_failed_stage_reason_suggestion_and_retry()
    {
        HeadlessUi.Run(() =>
        {
            using var scope = new LaunchFeedbackScope();
            SettleLaunchState();
            string directory = Path.GetTempPath();
            MainWindow? window = null;
            try
            {
                window = ShowWindow(out LaunchFlowOverlay overlay);
                Assert.True(LaunchProgress.Shared.BeginSimulatedRun("失败实例", "1.20.4", directory));
                LaunchProgress.Shared.MarkStage("verify");
                LaunchProgress.Shared.ReportStage("download", 0.4, "正在下载 assets…");
                Dispatcher.UIThread.RunJobs();

                const string reason = "网络连接超时：无法下载 assets";
                LaunchProgress.Shared.FailStage("download", reason);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(LaunchUiState.Idle, LaunchController.Shared.State);
                Assert.False(LaunchProgress.Shared.IsRunning);
                Assert.False(GameState.IsRunning);
                Assert.Equal(LaunchFlowPhase.Failed, overlay.Phase);
                Assert.True(overlay.IsVisible);
                Assert.True(overlay.FailureVisible);
                Assert.Equal("失败阶段：补全缺失资源", overlay.FailureStageText);
                Assert.Equal(reason, overlay.FailureReasonText);
                Assert.Contains("下一步建议", overlay.SuggestionText);
                Assert.Contains("检查网络连接", overlay.SuggestionText);
                Assert.Contains("断点续传", overlay.SuggestionText);

                Assert.Equal("已完成", overlay.Rows[0].State.Text);
                Assert.Equal("失败", overlay.Rows[1].State.Text);
                Assert.Equal("✕", overlay.Rows[1].Glyph.Text);
                Assert.True(overlay.Rows[1].Detail.IsVisible);
                Assert.Equal(reason, overlay.Rows[1].Detail.Text);
                for (int i = 2; i < overlay.Rows.Count; i++)
                {
                    Assert.Equal("已跳过", overlay.Rows[i].State.Text);
                    Assert.Equal("–", overlay.Rows[i].Glyph.Text);
                }

                Assert.Contains("启动失败", overlay.LogText);
                Assert.Contains(reason, overlay.LogText);
                Assert.Equal(3, overlay.ActionTexts.Count);
                Assert.Contains("重试", overlay.ActionTexts);
                Assert.Contains("查看日志", overlay.ActionTexts);
                Assert.Contains("关闭", overlay.ActionTexts);
                Assert.DoesNotContain("取消启动", overlay.ActionTexts);

                Click(overlay.RetryButton);
                Assert.Equal(LaunchUiState.Launching, LaunchController.Shared.State);
                Assert.Equal(LaunchFlowPhase.Launching, overlay.Phase);

                LaunchController.Shared.Cancel();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(LaunchUiState.Idle, LaunchController.Shared.State);
            }
            finally
            {
                window?.Close();
                SettleLaunchState();
            }
        });
    }

    // ── 4. 失败弹窗保留原行为并补上失败阶段 / 建议 / 查看日志 ────────────────────

    [Fact]
    public void Failed_dialog_shows_stage_reason_suggestion_and_keeps_retry_and_instances()
    {
        HeadlessUi.Run(() =>
        {
            using var scope = new LaunchFeedbackScope();
            SettleLaunchState();
            try
            {
                const string reason = "网络连接超时：无法下载 assets";
                Control content = LaunchFailedDialogContent.Build(reason, "测试实例 Alpha", "download");
                var texts = content.GetLogicalDescendants().OfType<TextBlock>()
                    .Select(block => block.Text ?? string.Empty).ToList();
                string joined = string.Join("\n", texts);
                Assert.Contains("失败阶段：补全缺失资源", joined);
                Assert.Contains(reason, joined);
                Assert.Contains("下一步建议", joined);
                Assert.Contains("检查网络连接", joined);
                Assert.Contains("测试实例 Alpha", joined);

                var buttons = content.GetLogicalDescendants().OfType<Button>().ToList();
                var labels = buttons.Select(button => MofuDialog.GetText(button) ?? string.Empty).ToList();
                Assert.Contains("重试", labels);
                Assert.Contains("查看日志", labels);
                Assert.Contains("去实例页", labels);
                Assert.Contains("关闭", labels);
                Assert.All(buttons, button => Assert.True(MofuDialog.HasIcon(button), "失败弹窗的操作按钮都应带图标"));

                Button retry = buttons.Single(button => MofuDialog.GetText(button) == "重试");
                Click(retry);
                Assert.Equal(LaunchUiState.Launching, LaunchController.Shared.State);

                LaunchController.Shared.Cancel();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(LaunchUiState.Idle, LaunchController.Shared.State);
            }
            finally
            {
                SettleLaunchState();
            }
        });
    }

    // ── 5. 每个阶段都有非空且互不相同的下一步建议 ───────────────────────────────

    [Fact]
    public void Failure_guidance_covers_every_stage_and_default()
    {
        HeadlessUi.Run(() =>
        {
            using var scope = new LaunchFeedbackScope();
            var suggestions = new List<string>();
            foreach (string id in StageIds)
            {
                Assert.True(L.Has("Launch.Flow.Suggestion." + id), "缺少建议词条 " + id);
                string suggestion = LaunchFailureGuidance.SuggestionFor(id);
                Assert.False(string.IsNullOrWhiteSpace(suggestion));
                Assert.False(string.IsNullOrWhiteSpace(LaunchFailureGuidance.StageTitle(id)));
                suggestions.Add(suggestion);
            }

            Assert.Equal(StageIds.Length, suggestions.Distinct().Count());
            Assert.True(L.Has("Launch.Flow.Suggestion.default"));
            string fallback = LaunchFailureGuidance.SuggestionFor(null);
            Assert.False(string.IsNullOrWhiteSpace(fallback));
            Assert.DoesNotContain(fallback, suggestions);
        });
    }

    // ── 6. 7 种语言的 Launch.json 键集一致且非空 ────────────────────────────────

    [Fact]
    public void All_seven_locales_define_every_launch_feedback_string()
    {
        HeadlessUi.Run(() =>
        {
            Dictionary<string, string> zh = LoadLaunchTable("zh-CN");
            Assert.NotEmpty(zh);
            string[] required =
            {
                "Launch.Flow.Title.Launching", "Launch.Flow.Title.Running", "Launch.Flow.Target",
                "Launch.Flow.Elapsed", "Launch.Flow.Preparing", "Launch.Flow.CurrentStage",
                "Launch.Flow.WindowReady", "Launch.Flow.FailedHint", "Launch.Flow.FailedStage",
                "Launch.Flow.Suggestion", "Launch.Flow.SuggestionLabel", "Launch.Flow.Steps",
                "Launch.Flow.RecentLogs", "Launch.Flow.WaitingLogs", "Launch.Flow.NoLogs",
                "Launch.Flow.Cancel", "Launch.Flow.ViewSteps", "Launch.Flow.HideSteps",
                "Launch.Flow.ViewLogs", "Launch.Flow.OpenFolder", "Launch.Flow.StopGame",
                "Launch.Flow.LogTitle", "Launch.Flow.CopyLogs", "Launch.Flow.OpenLogFolder",
                "Launch.State.Pending", "Launch.State.Running", "Launch.State.Succeeded",
                "Launch.State.Failed", "Launch.State.Skipped",
            };
            foreach (string key in required)
            {
                Assert.True(zh.ContainsKey(key) && !string.IsNullOrWhiteSpace(zh[key]), "zh-CN 缺少 " + key);
            }

            foreach (string lang in OtherLanguages)
            {
                Dictionary<string, string> table = LoadLaunchTable(lang);
                foreach (string key in zh.Keys)
                {
                    Assert.True(table.ContainsKey(key), $"{lang}/Launch.json 缺少键 {key}");
                    Assert.True(!string.IsNullOrWhiteSpace(table[key]), $"{lang}/Launch.json 键 {key} 为空");
                }
            }
        });
    }

    // ── 7. 启动中切页不会中断浮层 ───────────────────────────────────────────────

    [Fact]
    public void Launch_feedback_survives_page_switching()
    {
        HeadlessUi.Run(() =>
        {
            using var scope = new LaunchFeedbackScope();
            SettleLaunchState();
            MainWindow? window = null;
            try
            {
                window = ShowWindow(out LaunchFlowOverlay overlay);
                Assert.True(LaunchProgress.Shared.BeginSimulatedRun("切页实例", "1.20.4"));
                Assert.Equal(LaunchFlowPhase.Launching, overlay.Phase);

                window.Navigate("instances");
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(LaunchFlowPhase.Launching, overlay.Phase);
                Assert.True(overlay.IsVisible);
                Assert.Equal(7, overlay.Rows.Count);
                Assert.Contains("目标实例：切页实例", overlay.TargetText);
                Assert.True(LaunchProgress.Shared.IsRunning);

                LaunchController.Shared.Cancel();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(LaunchUiState.Idle, LaunchController.Shared.State);
                Assert.False(overlay.IsVisible);
            }
            finally
            {
                window?.Close();
                SettleLaunchState();
            }
        });
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────────────

    private static MainWindow ShowWindow(out LaunchFlowOverlay overlay)
    {
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        overlay = window.GetVisualDescendants().OfType<LaunchFlowOverlay>().Single();
        return window;
    }

    private static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    /// <summary>把共享的 LaunchController / LaunchProgress 恢复为干净的 Idle，避免用例间串状态。</summary>
    private static void SettleLaunchState()
    {
        if (LaunchController.Shared.State != LaunchUiState.Idle) LaunchController.Shared.Cancel();
        if (LaunchProgress.Shared.IsRunning) LaunchProgress.Shared.Cancel();
        Dispatcher.UIThread.RunJobs();

        LaunchCompletedEventArgs? last = LaunchProgress.Shared.LastCompleted;
        if (last is not null && !last.Cancelled)
        {
            // 上一次失败会让 overlay 停在 Failed；用一次模拟运行 + 取消把 LastCompleted 置为 Cancelled。
            if (LaunchProgress.Shared.BeginSimulatedRun("__cleanup__")) LaunchProgress.Shared.Cancel();
            Dispatcher.UIThread.RunJobs();
        }

        if (LaunchController.Shared.State != LaunchUiState.Idle) LaunchController.Shared.Cancel();
        Dispatcher.UIThread.RunJobs();
    }

    private static Dictionary<string, string> LoadLaunchTable(string lang)
    {
        var uri = new Uri($"avares://Mofumofu.Launcher/Localization/{lang}/Launch.json");
        using var stream = AssetLoader.Open(uri);
        using var reader = new StreamReader(stream);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(reader.ReadToEnd())
               ?? new Dictionary<string, string>();
    }

    /// <summary>保存并恢复全局 UI 设置（动画开关、关闭动作、语言、是否落盘）。</summary>
    private sealed class LaunchFeedbackScope : IDisposable
    {
        private readonly bool _suspended;
        private readonly bool _windowActive;
        private readonly bool _animations;
        private readonly string _closeAction;
        private readonly string _language;
        private readonly bool _suppressPersistence;

        public LaunchFeedbackScope()
        {
            _suspended = UiAnimations.Suspended;
            _windowActive = UiAnimations.WindowActive;
            UiAnimations.Suspended = false;
            _animations = UiAnimations.Enabled;
            _closeAction = LocalSettings.Current.CloseAction;
            _language = L.CurrentLanguage;
            _suppressPersistence = LocalSettings.SuppressPersistence;

            LocalSettings.SuppressPersistence = true;
            LocalSettings.Current.CloseAction = "exit";
            L.SetLanguage("zh-CN");
        }

        public void Dispose()
        {
            L.SetLanguage(_language);
            LocalSettings.Current.CloseAction = _closeAction;
            LocalSettings.SuppressPersistence = _suppressPersistence;
            UiAnimations.Enabled = _animations;
            UiAnimations.WindowActive = _windowActive;
            UiAnimations.Suspended = _suspended;
        }
    }
}
