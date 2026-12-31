using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Tools;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using static Mofumofu.Launcher.Tests.InstancesPageFixture;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 实例页头部「实例体检」入口的无头 UI 回归：按钮在实例操作栏里的位置、本地化名称与提示、
/// 点击后在后台执行真实体检并弹出结果弹窗（健康 / 发现问题 / 异常 / 忙碌与过期结果 / 页面停用），
/// 宽窄窗口下按钮与弹窗都不横向溢出，原有 8 个标签页与维护 / 迁移操作格保持不变。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class InstanceHealthMenuTests
{
    private static readonly (double Width, double Height)[] ViewportSizes = [(1400, 900), (1100, 720)];

    [Fact]
    public void HeaderHealthActionIsNamedLocalizedEnabledAndInsideActionBar()
    {
        RunIsolated(page =>
        {
            InstancesView view = page.View;
            Button health = page.HealthButton;
            TextBlock label = page.HealthLabel;
            WrapPanel actionBar = view.FindControl<WrapPanel>("DetailActionBar")!;

            Assert.True(actionBar.IsEffectivelyVisible, "实例头部操作栏应可见");
            Assert.Contains(health, actionBar.GetVisualDescendants().OfType<Button>());
            Assert.True(health.IsEffectivelyVisible, "选中实例后实例体检按钮应可见");
            Assert.True(health.IsEnabled, "选中实例后实例体检按钮应可用");
            Assert.Contains("ghost", health.Classes);
            Assert.Equal("实例体检", label.Text);
            Assert.Equal("实例体检", UiText.Of(health).Trim());
            Assert.Equal("实例体检", AutomationProperties.GetName(health));
            Assert.Equal(
                "离线检查当前实例的模组依赖、版本与加载器匹配；只读，不启动游戏、不改文件。",
                ToolTip.GetTip(health) as string);

            // 仍在原来的次要操作栏里，和「启动检查」「打开文件夹」并排；不是新增标签页。
            string actionText = string.Join("\n", actionBar.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text));
            Assert.Contains("启动检查", actionText);
            Assert.Contains("实例体检", actionText);
            Assert.Contains("打开文件夹", actionText);
            Assert.Equal(8, view.FindControl<TabControl>("DetailTabs")!.Items.Count);

            // 按钮完整落在详情面板内，标签不被裁切。
            Rect healthRect = BoundsIn(health, page.Window);
            Rect detailRect = BoundsIn(view.FindControl<Border>("DetailPanel")!, page.Window);
            Assert.True(healthRect.Width > 40 && healthRect.Height > 20, $"实例体检按钮应正常排版，实际 {healthRect}");
            Assert.True(healthRect.Left >= detailRect.Left - 0.75 && healthRect.Right <= detailRect.Right + 0.75,
                $"实例体检按钮应落在详情面板内：按钮 {healthRect} / 面板 {detailRect}");
            double fullLabelWidth = MeasureTextWidth(label);
            Assert.True(label.Bounds.Width + 1.5 >= fullLabelWidth,
                $"实例体检标签被裁切：需要 {fullLabelWidth:F1}，实际 {label.Bounds.Width:F1}");
        });
    }

    [Fact]
    public void HealthActionStaysDisabledWhenThereIsNoInstance()
    {
        RunIsolated(page =>
        {
            Button health = page.HealthButton;
            Assert.True(health.IsEffectivelyVisible, "没有实例时按钮仍应可见（便于发现功能）");
            Assert.False(health.IsEnabled, "没有实例时实例体检按钮应禁用");
            Assert.Equal("实例体检", page.HealthLabel.Text);
            Assert.False(page.DialogHost.IsOpen);
        }, withInstances: false);
    }

    [Fact]
    public void RescanAfterAllInstancesAreRemovedDisablesHealthAction()
    {
        RunIsolated(page =>
        {
            string versions = Path.Combine(page.GameRoot, "versions");
            Directory.Delete(versions, true);
            Directory.CreateDirectory(versions);

            WrapPanel headerActions = page.View.FindControl<WrapPanel>("HeaderActionsPanel")!;
            Button rescan = headerActions.GetVisualDescendants().OfType<Button>()
                .First(button => UiText.Of(button).Contains("重新扫描", StringComparison.Ordinal));
            ClickButton(rescan);
            PumpUntil(() => page.InstanceList.Items.Count == 0 && page.View.CurrentInstanceId is null, "重新扫描后不应再有实例");

            Assert.False(page.HealthButton.IsEnabled, "最后一个实例移除后实例体检按钮应禁用");
            Assert.Equal("实例体检", page.HealthLabel.Text);
            Assert.False(page.DialogHost.IsOpen);
        });
    }

    [Fact]
    public void ClickingHealthActionInspectsSelectedInstanceAndShowsResultDialog()
    {
        RunIsolated(page =>
        {
            InstancesView view = page.View;
            InstanceHealthRequest? captured = null;
            view.HealthInspector = request =>
            {
                captured = request;
                return InstanceHealthInspector.Inspect(request);
            };

            ClickButton(page.HealthButton);
            PumpUntil(() => page.Shell.Dialogs.Count == 1 && page.DialogHost.IsOpen, "点击实例体检后应弹出结果弹窗");
            page.Arrange();

            InstanceHealthRequest request = Assert.IsType<InstanceHealthRequest>(captured);
            Assert.Equal("alpha", request.InstanceId);
            Assert.Equal("Fabric", request.Loader);
            Assert.Equal("1.20.1", request.MinecraftVersion);
            Assert.True(SamePath(Path.Combine(page.GameRoot, "versions", "alpha"), request.InstanceDirectory),
                $"实例目录应为 versions/alpha，实际 {request.InstanceDirectory}");
            Assert.True(SamePath(Path.Combine(page.GameRoot, "versions", "alpha", "mods"), request.ModsDirectory),
                $"mods 目录应为实例隔离目录，实际 {request.ModsDirectory}");
            Assert.False(request.SharedModsDirectory, "默认版本隔离开启时不应标记为共用 mods 目录");

            (string title, object content, Control? anchor) = page.Shell.Dialogs[0];
            Assert.Equal("实例体检", title);
            Assert.Same(page.HealthButton, anchor);
            var dialog = Assert.IsType<InstanceHealthDialogContent>(content);
            Assert.Equal("alpha", dialog.InstanceId);
            Assert.Equal("alpha", dialog.InstanceNameText.Text);
            Assert.False(dialog.Report.Passed);
            Assert.Equal(1, dialog.Report.ErrorCount);

            Assert.Equal("alpha", page.Named<TextBlock>("InstanceHealthDialogInstanceName").Text);
            Assert.Equal("加载器：Fabric  ·  Minecraft：1.20.1", page.Named<TextBlock>("InstanceHealthDialogInstanceMeta").Text);
            Assert.Equal("发现 1 项问题", page.Named<TextBlock>("InstanceHealthDialogVerdict").Text);
            Assert.Equal("1", page.Named<TextBlock>("InstanceHealthDialogErrorCount").Text);
            Assert.Equal("0", page.Named<TextBlock>("InstanceHealthDialogWarningCount").Text);
            Assert.Equal("0", page.Named<TextBlock>("InstanceHealthDialogInfoCount").Text);

            string dialogText = UiText.Of(page.DialogHost);
            Assert.Contains("实例体检", dialogText);
            Assert.Contains("共扫描 1 个 jar，识别出 1 个模组。", dialogText);
            Assert.Contains("缺少前置模组", dialogText);
            Assert.Contains("fabric-api", dialogText);
            Assert.Contains("建议：", dialogText);
            Assert.Contains("相关文件：", dialogText);
            Assert.Contains("sodium.jar", dialogText);

            // 体检完成后按钮恢复可点击、文案回到「实例体检」。
            Assert.True(page.HealthButton.IsEnabled, "体检完成后按钮应重新可用");
            Assert.Equal("实例体检", page.HealthLabel.Text);

            // 弹窗底部有「关闭」与「打开完整体检工具」两个动作；后者关闭弹窗并切到工具页。
            Button close = page.Named<Button>("InstanceHealthDialogCloseButton");
            Button openTool = page.Named<Button>("InstanceHealthDialogOpenToolButton");
            Assert.Same(dialog.CloseButton, close);
            Assert.Same(dialog.OpenToolButton, openTool);
            Assert.Equal("关闭", MofuDialog.GetText(close));
            Assert.Equal("打开完整体检工具", MofuDialog.GetText(openTool));
            Assert.True(MofuDialog.HasIcon(openTool), "打开完整工具按钮应带图标");
            Assert.Empty(page.Shell.Tools);
            ClickButton(openTool);
            PumpUntil(() => !page.DialogHost.IsOpen, "点击打开完整工具后结果弹窗应关闭");
            Assert.Equal(["instancehealth"], page.Shell.Tools);
        });
    }

    [Fact]
    public void HealthyInstanceShowsHealthyVerdictAndEmptyState()
    {
        RunIsolated(page =>
        {
            ClickButton(page.HealthButton);
            PumpUntil(() => page.Shell.Dialogs.Count == 1 && page.DialogHost.IsOpen, "健康实例点击体检后也应弹出结果弹窗");
            page.Arrange();

            var dialog = Assert.IsType<InstanceHealthDialogContent>(page.Shell.Dialogs[0].Content);
            Assert.Equal("alpha", dialog.InstanceId);
            Assert.True(dialog.Report.Passed);
            Assert.Empty(dialog.Report.Findings);
            Assert.Equal("健康", page.Named<TextBlock>("InstanceHealthDialogVerdict").Text);
            Assert.Equal("0", page.Named<TextBlock>("InstanceHealthDialogErrorCount").Text);
            Assert.Equal("0", page.Named<TextBlock>("InstanceHealthDialogWarningCount").Text);
            Assert.Equal("0", page.Named<TextBlock>("InstanceHealthDialogInfoCount").Text);

            string dialogText = UiText.Of(page.DialogHost);
            Assert.Contains("没有发现依赖或加载器问题。", dialogText);
            Assert.Contains("共扫描 0 个 jar，识别出 0 个模组。", dialogText);
            Assert.DoesNotContain("缺少前置模组", dialogText);
            Assert.Contains("关闭", dialogText);
            Assert.True(page.HealthButton.IsEnabled);
            Assert.Equal("实例体检", page.HealthLabel.Text);
        }, seedProblem: false);
    }

    [Fact]
    public void InfoFindingsKeepHealthyVerdictWhileWarningsCountAsProblems()
    {
        RunIsolated(page =>
        {
            InstancesView view = page.View;
            int calls = 0;
            view.HealthInspector = request =>
            {
                calls++;
                IReadOnlyList<InstanceHealthFinding> findings = calls == 1
                    ? [Finding(InstanceHealthSeverity.Info, "unknown-mod", "info-mod.jar")]
                    : [Finding(InstanceHealthSeverity.Warning, "unknown-mod", "warn-mod.jar"),
                       Finding(InstanceHealthSeverity.Info, "unknown-mod", "info-mod.jar")];
                return new InstanceHealthReport
                {
                    Request = request,
                    ModFileCount = 2,
                    RecognizedModCount = 1,
                    Findings = findings,
                };
            };

            ClickButton(page.HealthButton);
            PumpUntil(() => page.Shell.Dialogs.Count == 1 && page.DialogHost.IsOpen, "只有提示的结果也应弹出弹窗");
            page.Arrange();
            Assert.Equal("健康", page.Named<TextBlock>("InstanceHealthDialogVerdict").Text);
            Assert.Equal("0", page.Named<TextBlock>("InstanceHealthDialogErrorCount").Text);
            Assert.Equal("0", page.Named<TextBlock>("InstanceHealthDialogWarningCount").Text);
            Assert.Equal("1", page.Named<TextBlock>("InstanceHealthDialogInfoCount").Text);
            string infoText = UiText.Of(page.Named<StackPanel>("InstanceHealthDialogFindingsHost"));
            Assert.Contains("无法识别的模组文件", infoText);
            Assert.Contains("info-mod.jar", infoText);

            var first = Assert.IsType<InstanceHealthDialogContent>(page.Shell.Dialogs[0].Content);
            ClickButton(first.CloseButton);
            PumpUntil(() => !page.DialogHost.IsOpen, "关闭按钮应关掉结果弹窗");

            ClickButton(page.HealthButton);
            PumpUntil(() => page.Shell.Dialogs.Count == 2 && page.DialogHost.IsOpen, "第二次体检结果应弹出弹窗");
            page.Arrange();
            Assert.Equal("发现 1 项问题", page.Named<TextBlock>("InstanceHealthDialogVerdict").Text);
            Assert.Equal("0", page.Named<TextBlock>("InstanceHealthDialogErrorCount").Text);
            Assert.Equal("1", page.Named<TextBlock>("InstanceHealthDialogWarningCount").Text);
            Assert.Equal("1", page.Named<TextBlock>("InstanceHealthDialogInfoCount").Text);
            string warningText = UiText.Of(page.Named<StackPanel>("InstanceHealthDialogFindingsHost"));
            Assert.Contains("warn-mod.jar", warningText);
            Assert.Contains("info-mod.jar", warningText);
        });
    }

    [Fact]
    public void BusyStateDisablesActionAndStaleResultIsDiscardedAfterSelectionChanges()
    {
        RunIsolated(page =>
        {
            InstancesView view = page.View;
            Button health = page.HealthButton;
            TextBlock label = page.HealthLabel;
            InstanceInfo beta = page.InstanceList.Items.Cast<InstanceInfo>().Single(instance => instance.Id == "beta");

            using var entered = new ManualResetEventSlim(false);
            using var gate = new ManualResetEventSlim(false);
            using var finished = new ManualResetEventSlim(false);
            var requests = new List<string>();
            view.HealthInspector = request =>
            {
                lock (requests) requests.Add(request.InstanceId);
                if (request.InstanceId == "alpha")
                {
                    entered.Set();
                    gate.Wait(TimeSpan.FromSeconds(30));
                    finished.Set();
                }
                return new InstanceHealthReport { Request = request };
            };

            Assert.True(view.CurrentInstanceId == "alpha",
                $"实例页应选中 alpha，实际 {view.CurrentInstanceId}；设置为 {LocalSettings.Current.SelectedInstanceId}；" +
                $"列表={string.Join(",", page.InstanceList.Items.Cast<InstanceInfo>().Select(instance => instance.Id))}");

            ClickButton(health);
            PumpUntil(() => entered.IsSet,
                $"体检任务没有开始 current={view.CurrentInstanceId} enabled={health.IsEnabled} " +
                $"requests={string.Join(",", requests)} threads={ThreadPool.ThreadCount} " +
                $"pending={ThreadPool.PendingWorkItemCount} toasts={string.Join("|", page.Shell.Toasts)}");
            PumpUntil(() => !health.IsEnabled, "体检进行中按钮应禁用");
            Assert.Equal("正在体检…", label.Text);
            Assert.Equal("实例体检", AutomationProperties.GetName(health));
            Assert.False(page.DialogHost.IsOpen);
            Assert.Empty(page.Shell.Dialogs);

            // 体检途中切换实例：旧任务的结果必须作废，按钮为新实例恢复可点击。
            page.InstanceList.SelectedItem = beta;
            PumpUntil(() => ReferenceEquals(page.InstanceList.SelectedItem, beta) && view.FindControl<TextBlock>("DetailName")!.Text == "beta",
                "切换实例没有完成");
            Assert.True(health.IsEnabled, "切换实例后实例体检按钮应恢复可用");
            Assert.Equal("实例体检", label.Text);
            Assert.True(view.CurrentInstanceId == "beta");

            // 放行旧任务并等它彻底结束：alpha 的过期报告不应弹出。
            gate.Set();
            PumpUntil(() => finished.IsSet, "旧的体检任务没有结束");
            for (int round = 0; round < 12; round++)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }
            Assert.Empty(page.Shell.Dialogs);
            Assert.False(page.DialogHost.IsOpen);
            Assert.True(health.IsEnabled);
            Assert.Equal("实例体检", label.Text);

            // 新实例的体检照常执行并展示 beta 的结果。
            ClickButton(health);
            PumpUntil(() => page.Shell.Dialogs.Count == 1 && page.DialogHost.IsOpen, "beta 的体检结果没有弹出");
            page.Arrange();
            var dialog = Assert.IsType<InstanceHealthDialogContent>(page.Shell.Dialogs[0].Content);
            Assert.Equal("beta", dialog.InstanceId);
            Assert.Equal("beta", page.Named<TextBlock>("InstanceHealthDialogInstanceName").Text);
            Assert.Equal("健康", page.Named<TextBlock>("InstanceHealthDialogVerdict").Text);
            lock (requests)
            {
                Assert.Equal(["alpha", "beta"], requests);
            }
        });
    }

    [Fact]
    public void DetachingPageWhileInspectingDiscardsResultWithoutThrowing()
    {
        RunIsolated(page =>
        {
            InstancesView view = page.View;
            Button health = page.HealthButton;
            using var entered = new ManualResetEventSlim(false);
            using var gate = new ManualResetEventSlim(false);
            using var finished = new ManualResetEventSlim(false);
            view.HealthInspector = request =>
            {
                entered.Set();
                gate.Wait(TimeSpan.FromSeconds(30));
                finished.Set();
                return new InstanceHealthReport { Request = request };
            };

            ClickButton(health);
            PumpUntil(() => entered.IsSet, "体检任务没有开始");
            Assert.Equal("正在体检…", page.HealthLabel.Text);

            // 导航离开 / 关闭页面时宿主会摘下实例页并调用 DeactivatePage：进行中的体检结果应作废。
            page.Window.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.True(health.IsEnabled, "页面停用后按钮状态应复位");
            Assert.Equal("实例体检", page.HealthLabel.Text);

            gate.Set();
            PumpUntil(() => finished.IsSet, "旧的体检任务没有结束");
            for (int round = 0; round < 12; round++)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }
            Assert.Empty(page.Shell.Dialogs);
            Assert.Empty(page.Shell.Toasts);
            Assert.False(page.DialogHost.IsOpen);
        });
    }

    [Fact]
    public void InspectionFailureShowsToastAndReenablesActionWithoutDialog()
    {
        RunIsolated(page =>
        {
            InstancesView view = page.View;
            Button health = page.HealthButton;
            view.HealthInspector = _ => throw new InvalidOperationException("boom");

            ClickButton(health);
            PumpUntil(() => page.Shell.Toasts.Count == 1, "体检失败后应弹出 Toast");
            Assert.Equal("体检失败：boom", page.Shell.Toasts[0]);
            Assert.Empty(page.Shell.Dialogs);
            Assert.False(page.DialogHost.IsOpen);
            PumpUntil(() => health.IsEnabled, "体检失败后按钮应重新可用");
            Assert.Equal("实例体检", page.HealthLabel.Text);

            // 失败之后再次点击应能正常完成并弹出结果。
            view.HealthInspector = request => new InstanceHealthReport { Request = request };
            ClickButton(health);
            PumpUntil(() => page.Shell.Dialogs.Count == 1 && page.DialogHost.IsOpen, "失败后重试应能弹出结果弹窗");
            page.Arrange();
            Assert.Equal("健康", page.Named<TextBlock>("InstanceHealthDialogVerdict").Text);
            Assert.Single(page.Shell.Toasts);
            Assert.True(health.IsEnabled);
        });
    }

    [Fact]
    public void HealthActionAndDialogFitWithoutHorizontalOverflowAtWideAndNarrowViewports()
    {
        foreach ((double width, double height) in ViewportSizes)
        {
            RunIsolated(page =>
            {
                InstancesView view = page.View;
                Button health = page.HealthButton;
                string context = $"{width}x{height}";
                Assert.True(health.IsEffectivelyVisible && health.IsEnabled, $"{context}：实例体检按钮应可见且可用");

                Rect windowRect = new(0, 0, width, height);
                Rect healthRect = BoundsIn(health, page.Window);
                Rect detailRect = BoundsIn(view.FindControl<Border>("DetailPanel")!, page.Window);
                Assert.True(healthRect.Left >= detailRect.Left - 0.75 && healthRect.Right <= detailRect.Right + 0.75,
                    $"{context}：实例体检按钮越出详情面板：按钮 {healthRect} / 面板 {detailRect}");
                Assert.True(healthRect.Left >= windowRect.Left && healthRect.Right <= windowRect.Right,
                    $"{context}：实例体检按钮越出窗口：{healthRect}");
                TextBlock label = page.HealthLabel;
                Assert.True(label.Bounds.Width + 1.5 >= MeasureTextWidth(label), $"{context}：实例体检标签被裁切");

                // 原有标签页与管理格数量不变：8 个标签、维护 3 格 + 迁移 3 格。
                TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
                Assert.Equal(8, tabs.Items.Count);
                Assert.Equal(0, tabs.SelectedIndex);
                Border maintainCard = view.FindControl<Border>("ManageMaintainCard")!;
                Border migrationCard = view.FindControl<Border>("ManageMigrationCard")!;
                Assert.Equal(3, maintainCard.GetVisualDescendants().OfType<Button>().Count(button => button.Classes.Contains("manage-tile")));
                Assert.Equal(3, migrationCard.GetVisualDescendants().OfType<Button>().Count(button => button.Classes.Contains("manage-tile")));

                // 用 12 条发现撑满问题列表：列表在弹窗内部滚动，弹窗整体不越出 720 高的窗口。
                view.HealthInspector = request => new InstanceHealthReport
                {
                    Request = request,
                    ModFileCount = 14,
                    RecognizedModCount = 12,
                    Findings = Enumerable.Range(1, 12)
                        .Select(index => Finding(InstanceHealthSeverity.Warning, "unknown-mod", $"legacy-mod-{index}.jar"))
                        .ToArray(),
                };

                ClickButton(health);
                PumpUntil(() => page.Shell.Dialogs.Count == 1 && page.DialogHost.IsOpen, $"{context}：体检结果弹窗没有出现");
                page.Arrange();

                var dialog = Assert.IsType<InstanceHealthDialogContent>(page.Shell.Dialogs[0].Content);
                Assert.True(dialog.IsEffectivelyVisible, $"{context}：弹窗内容应可见");
                Assert.Equal(12, dialog.FindingsHost.Children.Count);
                Assert.True(dialog.FindingsScroll.Bounds.Height <= InstanceHealthDialogContent.FindingsMaxHeight + 0.5,
                    $"{context}：问题列表应限制在最大高度内，实际 {dialog.FindingsScroll.Bounds.Height:F1}");

                Rect dialogRect = BoundsIn(dialog, page.Window);
                Assert.True(dialogRect.Left >= -0.75 && dialogRect.Right <= width + 0.75,
                    $"{context}：弹窗内容横向越出窗口：{dialogRect} / 窗口宽 {width}");
                Assert.True(dialogRect.Top >= -0.75 && dialogRect.Bottom <= height + 0.75,
                    $"{context}：弹窗内容纵向越出窗口：{dialogRect} / 窗口高 {height}");
                Assert.Equal("发现 12 项问题", page.Named<TextBlock>("InstanceHealthDialogVerdict").Text);

                Rect openRect = BoundsIn(dialog.OpenToolButton, page.Window);
                Rect closeRect = BoundsIn(dialog.CloseButton, page.Window);
                Assert.True(openRect.Width > 40 && openRect.Right <= windowRect.Right && openRect.Right <= dialogRect.Right + 0.75,
                    $"{context}：打开完整工具按钮越界：{openRect} / 内容 {dialogRect}");
                Assert.True(closeRect.Width > 20 && closeRect.Left >= dialogRect.Left - 0.75, $"{context}：关闭按钮越界：{closeRect}");
                Assert.True(openRect.Top >= dialogRect.Top && openRect.Bottom <= height + 0.75, $"{context}：底部操作按钮应完整落在窗口内");
                Assert.True(dialog.FindingsScroll.Bounds.Bottom <= dialogRect.Bottom + 0.75, $"{context}：问题列表不应压到弹窗底部之外");

                // 弹窗里的正文不应横向溢出滚动区（滚动区已禁用横向滚动）。
                Rect scrollRect = BoundsIn(dialog.FindingsScroll, page.Window);
                Assert.True(scrollRect.Left >= dialogRect.Left - 0.75 && scrollRect.Right <= dialogRect.Right + 0.75,
                    $"{context}：问题列表横向越出弹窗：{scrollRect} / 内容 {dialogRect}");
            }, width, height);
        }
    }

    [Fact]
    public void HealthActionStringsExistInAllLocales()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            string previousLanguage = Localization.Localization.CurrentLanguage;
            bool previousSuppress = LocalSettings.SuppressPersistence;
            LocalSettings.SuppressPersistence = true;
            string[] keys =
            [
                "Instances.Health.Action",
                "Instances.Health.ActionTip",
                "Instances.Health.ActionBusy",
                "Instances.Health.Verdict.Healthy",
                "Instances.Health.Verdict.Problems",
                "Instances.Health.OpenTool",
                "Instances.Health.OpenToolTip",
            ];
            try
            {
                foreach (string language in new[] { "zh-CN", "zh-TW", "en-US", "ja-JP", "de-DE", "ru-RU", "eo" })
                {
                    Localization.Localization.SetLanguage(language);
                    foreach (string key in keys)
                    {
                        string value = Localization.Localization.T(key);
                        Assert.False(string.IsNullOrWhiteSpace(value), $"{language} 缺少实例体检词条 {key}");
                        Assert.NotEqual(key, value);
                    }
                    string problems = Localization.Localization.T("Instances.Health.Verdict.Problems");
                    Assert.Contains("{0}", problems);
                }
            }
            finally
            {
                Localization.Localization.SetLanguage(previousLanguage);
                LocalSettings.SuppressPersistence = previousSuppress;
            }
        });
    }

    [Fact]
    public void CaptureInstanceHealthScreenshotsWhenRequested()
    {
        string? directory = Environment.GetEnvironmentVariable("MOFU_HEALTH_SHOTS");
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);

        foreach ((double width, double height) in ViewportSizes)
        {
            RunIsolated(page =>
            {
                string tag = $"{width:0}x{height:0}";
                page.Arrange();
                Shot(page.Window, directory, $"instances-health-action-{tag}.png");

                ClickButton(page.HealthButton);
                PumpUntil(() => page.Shell.Dialogs.Count == 1 && page.DialogHost.IsOpen, "截图：体检结果弹窗没有出现");
                page.Arrange();
                Shot(page.Window, directory, $"instances-health-dialog-error-{tag}.png");

                // 健康实例的结果弹窗：关闭当前弹窗后切到 beta 再体检。
                var first = Assert.IsType<InstanceHealthDialogContent>(page.Shell.Dialogs[0].Content);
                ClickButton(first.CloseButton);
                PumpUntil(() => !page.DialogHost.IsOpen, "截图：关闭结果弹窗失败");
                InstanceInfo beta = page.InstanceList.Items.Cast<InstanceInfo>().Single(instance => instance.Id == "beta");
                page.InstanceList.SelectedItem = beta;
                PumpUntil(() => page.View.FindControl<TextBlock>("DetailName")!.Text == "beta", "截图：切到健康实例失败");
                page.Arrange();
                ClickButton(page.HealthButton);
                PumpUntil(() => page.Shell.Dialogs.Count == 2 && page.DialogHost.IsOpen, "截图：健康实例结果弹窗没有出现");
                page.Arrange();
                Shot(page.Window, directory, $"instances-health-dialog-healthy-{tag}.png");
            }, width, height);
        }
    }

    private static void RunIsolated(
        Action<TestPage> body,
        double width = 1400,
        double height = 900,
        bool seedProblem = true,
        bool withInstances = true)
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            string gameRoot = folders.Primary;
            if (withInstances)
            {
                SeedFabricInstance(gameRoot, "alpha");
                if (seedProblem)
                {
                    AddFabricMod(Path.Combine(gameRoot, "versions", "alpha", "mods"),
                        "sodium.jar", "sodium", "Sodium", "0.5.8",
                        "{\"fabric-api\":\">=0.90.0\",\"minecraft\":\"1.20.1\"}");
                }
                MakeInstance(gameRoot, "beta");
            }
            else
            {
                // 清空主目录里的示例实例，验证「没有实例」时按钮禁用。
                string versions = Path.Combine(gameRoot, "versions");
                if (Directory.Exists(versions)) Directory.Delete(versions, true);
                Directory.CreateDirectory(versions);
            }
            InstanceCatalog.ClearCaches();

            bool oldAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            LocalSettings.Current.InstancesActiveTab = 0;
            LocalSettings.Current.SelectedInstanceId = withInstances ? "alpha" : string.Empty;

            var view = new InstancesView();
            var dialogHost = new MofuDialogHost();
            var shell = new ShellRecorder();
            Action<string, object, Control?> onDialog = (title, content, anchor) =>
            {
                shell.Dialogs.Add((title, content, anchor));
                dialogHost.Manager.CreateDialog()
                    .WithTitle(title)
                    .WithContent(content)
                    .From(anchor)
                    .Dismiss()
                    .ByClickingBackground()
                    .TryShow();
            };
            Action<string> onTool = toolId => shell.Tools.Add(toolId);
            Action<string> onToast = message => shell.Toasts.Add(message);
            Shell.DialogRequested += onDialog;
            Shell.ToolRequested += onTool;
            Shell.ToastRequested += onToast;

            var window = new Window { Width = width, Height = height, Content = new Panel { Children = { view, dialogHost } } };
            try
            {
                Show(window);
                PumpUntilReady(view);
                var page = new TestPage(view, window, dialogHost, shell, width, height, gameRoot);
                page.Arrange();
                body(page);
            }
            finally
            {
                Shell.DialogRequested -= onDialog;
                Shell.ToolRequested -= onTool;
                Shell.ToastRequested -= onToast;
                try { dialogHost.Manager.DismissDialog(); } catch { }
                try { window.Close(); } catch { }
                try { Dispatcher.UIThread.RunJobs(); } catch { }
                UiAnimations.Enabled = oldAnimations;
                LocalSettings.Current.InstancesActiveTab = oldTab;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
            }
        });
    }

    private sealed class ShellRecorder
    {
        public List<(string Title, object Content, Control? Anchor)> Dialogs { get; } = [];
        public List<string> Tools { get; } = [];
        public List<string> Toasts { get; } = [];
    }

    private sealed class TestPage
    {
        public TestPage(InstancesView view, Window window, MofuDialogHost dialogHost, ShellRecorder shell,
            double width, double height, string gameRoot)
        {
            View = view;
            Window = window;
            DialogHost = dialogHost;
            Shell = shell;
            Width = width;
            Height = height;
            GameRoot = gameRoot;
        }

        public InstancesView View { get; }
        public Window Window { get; }
        public MofuDialogHost DialogHost { get; }
        public ShellRecorder Shell { get; }
        public double Width { get; }
        public double Height { get; }
        public string GameRoot { get; }
        public Button HealthButton => View.FindControl<Button>("InstanceHealthButton")!;
        public TextBlock HealthLabel => View.FindControl<TextBlock>("InstanceHealthActionText")!;
        public ListBox InstanceList => View.FindControl<ListBox>("InstanceList")!;

        public void Arrange()
        {
            Dispatcher.UIThread.RunJobs();
            Window.Measure(new Size(Width, Height));
            Window.Arrange(new Rect(0, 0, Width, Height));
            Dispatcher.UIThread.RunJobs();
        }

        public T Named<T>(string name) where T : Control
        {
            T? match = DialogHost.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);
            Assert.NotNull(match);
            return match;
        }
    }

    private static InstanceHealthFinding Finding(InstanceHealthSeverity severity, string code, string file) => new()
    {
        Code = code,
        Severity = severity,
        Title = "fallback",
        Detail = "fallback",
        Suggestion = "fallback",
        Files = [file],
        Args = [file],
    };

    private static void ClickButton(Button button)
    {
        Assert.True(button.IsEffectivelyVisible, "要点击的按钮应当可见");
        Assert.True(button.IsEnabled, "要点击的按钮应当可用");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Shot(Window window, string directory, string fileName)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame!.Save(Path.Combine(directory, fileName), PngBitmapEncoderOptions.Default);
    }

    private static double MeasureTextWidth(TextBlock block)
    {
        var typeface = new Typeface(block.FontFamily, block.FontStyle, block.FontWeight);
        var formatted = new FormattedText(block.Text ?? string.Empty, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, block.FontSize, Brushes.White);
        return formatted.Width;
    }

    private static void SeedFabricInstance(string root, string id, string minecraftVersion = "1.20.1")
    {
        string instanceDirectory = Path.Combine(root, "versions", id);
        Directory.CreateDirectory(instanceDirectory);
        string json = "{\"id\":\"" + id + "\",\"type\":\"release\"," +
            "\"mainClass\":\"net.fabricmc.loader.impl.launch.knot.KnotClient\"," +
            "\"clientVersion\":\"" + minecraftVersion + "\",\"libraries\":[]}";
        File.WriteAllText(Path.Combine(instanceDirectory, id + ".json"), json);
    }

    private static void AddFabricMod(
        string modsDirectory,
        string fileName,
        string id,
        string displayName,
        string version,
        string dependsJson)
    {
        Directory.CreateDirectory(modsDirectory);
        string metadata = "{\"schemaVersion\":1,\"id\":\"" + id +
            "\",\"name\":\"" + displayName +
            "\",\"version\":\"" + version +
            "\",\"depends\":" + dependsJson + "}";

        string path = Path.Combine(modsDirectory, fileName);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry("fabric.mod.json");
        using Stream entryStream = entry.Open();
        byte[] bytes = Encoding.UTF8.GetBytes(metadata);
        entryStream.Write(bytes, 0, bytes.Length);
    }
}
