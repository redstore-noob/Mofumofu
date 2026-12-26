using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.LogShare;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 启动日志弹窗的 mclo.gs 分享交互回归（无头 Avalonia，不访问真实网络）：
/// 上传前必须先展示“公开上传”说明并二次确认；确认后上传脱敏日志并显示进度、禁用操作；
/// 成功展示可复制/可打开的分享链接；失败展示可读原因并可直接重试；无日志时分享按钮禁用。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class LaunchLogDialogShareTests
{
    private const string Token = "tok-ui-SuperSecret-77";
    private const string UserDir = "C:\\Users\\Alice\\AppData\\Roaming\\.minecraft";

    private static List<LaunchLogEntry> SampleEntries() =>
    [
        new() { Elapsed = TimeSpan.FromSeconds(0.1), Level = LaunchLogLevel.Info, Text = "[launcher] 初始化启动流程" },
        new() { Elapsed = TimeSpan.FromSeconds(1.2), Level = LaunchLogLevel.Info, Text = "[launcher] 启动参数 --accessToken " + Token + " --username Alice" },
        new() { Elapsed = TimeSpan.FromSeconds(2.0), Level = LaunchLogLevel.Info, Text = "[launcher] 游戏目录 " + UserDir },
    ];

    // ── 1. 确认 → 上传 → 成功链接 ────────────────────────────────────────────────

    [Fact]
    public void Share_requires_public_confirmation_then_uploads_redacted_log_and_shows_link()
    {
        HeadlessUi.Run(() =>
        {
            WithDialogEnvironment(() =>
            {
                List<LaunchLogEntry> entries = SampleEntries();
                var handler = new BlockingHandler();
                using var client = new McloGsClient(handler);
                Window window = Show(LaunchLogDialogContent.Build(new McloGsService(client), entries, 2.4));
                try
                {
                    Button share = Find<Button>(window, "LaunchLogShareButton");
                    Button copy = Find<Button>(window, "LaunchLogCopyButton");
                    Button folder = Find<Button>(window, "LaunchLogFolderButton");
                    Button close = Find<Button>(window, "LaunchLogCloseButton");
                    Button confirm = Find<Button>(window, "LaunchLogConfirmShareButton");
                    Button cancel = Find<Button>(window, "LaunchLogCancelShareButton");
                    Button retry = Find<Button>(window, "LaunchLogRetryShareButton");
                    Button copyLink = Find<Button>(window, "LaunchLogCopyLinkButton");
                    Button openLink = Find<Button>(window, "LaunchLogOpenLinkButton");
                    TextBlock notice = Find<TextBlock>(window, "LaunchLogShareNotice");
                    ProgressBar progress = Find<ProgressBar>(window, "LaunchLogShareProgress");
                    TextBlock uploadingText = Find<TextBlock>(window, "LaunchLogShareUploadingText");
                    SelectableTextBlock link = Find<SelectableTextBlock>(window, "LaunchLogShareLink");

                    // 初始：四个底部按钮都是“图标 + 文字”；确认前绝不发请求。
                    Assert.True(share.IsEffectivelyVisible);
                    Assert.True(share.IsEnabled);
                    Assert.Equal("分享到 mclo.gs", MofuDialog.GetText(share));
                    Assert.True(MofuDialog.HasIcon(share));
                    Assert.Equal("复制日志", MofuDialog.GetText(copy));
                    Assert.True(MofuDialog.HasIcon(copy));
                    Assert.Equal("打开日志文件夹", MofuDialog.GetText(folder));
                    Assert.True(MofuDialog.HasIcon(folder));
                    Assert.Equal("关闭", MofuDialog.GetText(close));
                    Assert.True(MofuDialog.HasIcon(close));
                    Assert.False(confirm.IsEffectivelyVisible);
                    Assert.False(progress.IsEffectivelyVisible);
                    Assert.Equal(0, handler.Calls);
                    AssertButtonsFitDialog(window, share, copy, folder, close);

                    // 第一次点击只展开“公开上传”说明与确认按钮，不上传任何内容。
                    Click(share);
                    Assert.Equal(0, handler.Calls);
                    Assert.True(notice.IsEffectivelyVisible);
                    Assert.Contains("公开", notice.Text!);
                    Assert.Contains("mclo.gs", notice.Text!);
                    Assert.Contains("脱敏", notice.Text!);
                    Assert.True(confirm.IsEffectivelyVisible);
                    Assert.True(confirm.IsEnabled);
                    Assert.Equal("确认公开上传", MofuDialog.GetText(confirm));
                    Assert.True(MofuDialog.HasIcon(confirm));
                    Assert.True(cancel.IsEffectivelyVisible);
                    Assert.True(cancel.IsEnabled);
                    Assert.False(share.IsEnabled);
                    Assert.False(retry.IsEffectivelyVisible);
                    Assert.False(link.IsEffectivelyVisible);
                    AssertButtonsFitDialog(window, share, copy, folder, close, confirm, cancel);

                    // 取消确认：回到初始状态，仍然没有上传。
                    Click(cancel);
                    Assert.Equal(0, handler.Calls);
                    Assert.False(confirm.IsEffectivelyVisible);
                    Assert.True(share.IsEnabled);

                    // 再次点分享并确认：发出上传请求，显示进度并禁用操作按钮。
                    Click(share);
                    Click(confirm);
                    PumpUntil(() => handler.Calls == 1, "确认后应发出上传请求");
                    Assert.True(progress.IsEffectivelyVisible, "上传中应显示进度条");
                    Assert.True(uploadingText.IsEffectivelyVisible);
                    Assert.Contains("正在上传", uploadingText.Text!);
                    Assert.False(share.IsEnabled, "上传中分享按钮应禁用");
                    Assert.False(confirm.IsEnabled, "上传中确认按钮应禁用");
                    Assert.False(cancel.IsEnabled, "上传中取消按钮应禁用");
                    Assert.False(copy.IsEnabled, "上传中其余操作按钮应禁用");
                    Assert.False(folder.IsEnabled);
                    Assert.False(link.IsEffectivelyVisible);
                    AssertButtonsFitDialog(window, share, copy, folder, close, confirm, cancel);

                    // 上传内容 = BuildLogText(entries) 脱敏后的文本；不含令牌、用户名与用户目录。
                    string expected = LogShareService.Redact(LaunchLogDialogContent.BuildLogText(entries));
                    using (JsonDocument body = JsonDocument.Parse(handler.Body))
                    {
                        string uploaded = body.RootElement.GetProperty("content").GetString() ?? string.Empty;
                        Assert.Equal(expected, uploaded);
                        Assert.Equal("Mofumofu", body.RootElement.GetProperty("source").GetString());
                        Assert.DoesNotContain(Token, uploaded, StringComparison.Ordinal);
                        Assert.DoesNotContain("Alice", uploaded, StringComparison.Ordinal);
                        Assert.DoesNotContain("SuperSecret", uploaded, StringComparison.Ordinal);
                        Assert.Contains("[已脱敏]", uploaded);
                        Assert.Contains("C:\\Users\\[已脱敏]", uploaded);
                        Assert.Contains("初始化启动流程", uploaded);
                    }

                    // 上传成功：展示可选中复制的链接 + 复制/打开按钮；分享按钮保持禁用避免重复上传。
                    handler.Response.SetResult(SuccessResponse("UiLink1"));
                    PumpUntil(() => link.IsEffectivelyVisible, "上传成功后应展示分享链接");
                    Assert.Equal("https://mclo.gs/UiLink1", link.Text);
                    Assert.True(link.IsEnabled, "链接文本应可选中复制");
                    Assert.True(copyLink.IsEffectivelyVisible);
                    Assert.True(copyLink.IsEnabled);
                    Assert.Equal("复制链接", MofuDialog.GetText(copyLink));
                    Assert.True(MofuDialog.HasIcon(copyLink));
                    Assert.True(openLink.IsEffectivelyVisible);
                    Assert.True(openLink.IsEnabled);
                    Assert.Equal("打开链接", MofuDialog.GetText(openLink));
                    Assert.True(MofuDialog.HasIcon(openLink));
                    Assert.Contains("已公开上传", notice.Text!);
                    Assert.Contains("mclo.gs", notice.Text!);
                    Assert.False(progress.IsEffectivelyVisible);
                    Assert.False(confirm.IsEffectivelyVisible);
                    Assert.False(cancel.IsEffectivelyVisible);
                    Assert.False(retry.IsEffectivelyVisible);
                    Assert.False(share.IsEnabled);
                    Assert.True(copy.IsEnabled);
                    Assert.True(folder.IsEnabled);
                    Assert.Equal(1, handler.Calls);
                    AssertButtonsFitDialog(window, share, copy, folder, close, copyLink, openLink);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });
        });
    }

    // ── 2. 网络失败 → 可读错误 → 重试成功 ────────────────────────────────────────

    [Fact]
    public void Network_failure_shows_readable_error_and_retry_succeeds_without_reconfirming()
    {
        HeadlessUi.Run(() =>
        {
            WithDialogEnvironment(() =>
            {
                var handler = new SequenceHandler(
                    () => Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused")),
                    () => Task.FromResult(SuccessResponse("RetryOk")));
                using var client = new McloGsClient(handler);
                Window window = Show(LaunchLogDialogContent.Build(new McloGsService(client), SampleEntries(), 2.4));
                try
                {
                    Button share = Find<Button>(window, "LaunchLogShareButton");
                    Button confirm = Find<Button>(window, "LaunchLogConfirmShareButton");
                    Button cancel = Find<Button>(window, "LaunchLogCancelShareButton");
                    Button retry = Find<Button>(window, "LaunchLogRetryShareButton");
                    Button copy = Find<Button>(window, "LaunchLogCopyButton");
                    Button folder = Find<Button>(window, "LaunchLogFolderButton");
                    Button copyLink = Find<Button>(window, "LaunchLogCopyLinkButton");
                    Button openLink = Find<Button>(window, "LaunchLogOpenLinkButton");
                    TextBlock notice = Find<TextBlock>(window, "LaunchLogShareNotice");
                    ProgressBar progress = Find<ProgressBar>(window, "LaunchLogShareProgress");
                    SelectableTextBlock link = Find<SelectableTextBlock>(window, "LaunchLogShareLink");

                    Click(share);
                    Click(confirm);
                    PumpUntil(() => retry.IsEffectivelyVisible, "网络失败后应展示重试按钮");

                    Assert.Equal(1, handler.Calls);
                    Assert.Contains("分享失败", notice.Text!);
                    Assert.Contains("无法连接到 mclo.gs", notice.Text!);
                    Assert.Contains("检查网络", notice.Text!);
                    Assert.True(retry.IsEffectivelyVisible);
                    Assert.True(retry.IsEnabled);
                    Assert.Equal("重试", MofuDialog.GetText(retry));
                    Assert.True(MofuDialog.HasIcon(retry));
                    Assert.True(cancel.IsEffectivelyVisible);
                    Assert.False(confirm.IsEffectivelyVisible);
                    Assert.False(progress.IsEffectivelyVisible);
                    Assert.False(link.IsEffectivelyVisible);
                    Assert.False(copyLink.IsEffectivelyVisible);
                    Assert.False(openLink.IsEffectivelyVisible);
                    Assert.True(share.IsEnabled, "失败后应允许重新发起分享");
                    Assert.True(copy.IsEnabled);
                    Assert.True(folder.IsEnabled);
                    AssertButtonsFitDialog(window, share, copy, folder, retry, cancel);

                    // 重试直接再次上传（无需重新确认），成功后就地变为链接视图。
                    Click(retry);
                    PumpUntil(() => link.IsEffectivelyVisible, "重试成功后应展示分享链接");
                    Assert.Equal(2, handler.Calls);
                    Assert.Equal("https://mclo.gs/RetryOk", link.Text);
                    Assert.Contains("已公开上传", notice.Text!);
                    Assert.False(retry.IsEffectivelyVisible);
                    Assert.False(cancel.IsEffectivelyVisible);
                    Assert.True(copyLink.IsEffectivelyVisible);
                    Assert.True(openLink.IsEffectivelyVisible);
                    Assert.False(share.IsEnabled);
                    AssertButtonsFitDialog(window, share, copy, folder, copyLink, openLink);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });
        });
    }

    // ── 3. 服务端拒绝 → 展示服务端原因，也能重试 ─────────────────────────────────

    [Fact]
    public void Server_rejection_shows_server_reason_and_allows_retry()
    {
        HeadlessUi.Run(() =>
        {
            WithDialogEnvironment(() =>
            {
                const string serverError = "Required field 'content' is empty.";
                var handler = new SequenceHandler(
                    () => Task.FromResult(JsonResponse(HttpStatusCode.BadRequest,
                        "{\"success\":false,\"error\":\"" + serverError + "\"}")),
                    () => Task.FromResult(SuccessResponse("SecondTry")));
                using var client = new McloGsClient(handler);
                Window window = Show(LaunchLogDialogContent.Build(new McloGsService(client), SampleEntries(), 2.4));
                try
                {
                    Button share = Find<Button>(window, "LaunchLogShareButton");
                    Button confirm = Find<Button>(window, "LaunchLogConfirmShareButton");
                    Button retry = Find<Button>(window, "LaunchLogRetryShareButton");
                    TextBlock notice = Find<TextBlock>(window, "LaunchLogShareNotice");
                    SelectableTextBlock link = Find<SelectableTextBlock>(window, "LaunchLogShareLink");

                    Click(share);
                    Click(confirm);
                    PumpUntil(() => retry.IsEffectivelyVisible, "服务端拒绝后应展示重试按钮");

                    Assert.Equal(1, handler.Calls);
                    Assert.Contains("mclo.gs 拒绝了本次上传", notice.Text!);
                    Assert.Contains(serverError, notice.Text!);
                    Assert.False(link.IsEffectivelyVisible);
                    Assert.True(retry.IsEnabled);

                    Click(retry);
                    PumpUntil(() => link.IsEffectivelyVisible, "重试成功后应展示分享链接");
                    Assert.Equal(2, handler.Calls);
                    Assert.Equal("https://mclo.gs/SecondTry", link.Text);
                    Assert.Contains("已公开上传", notice.Text!);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });
        });
    }

    // ── 4. 没有日志：分享按钮禁用并提示，不弹确认、不发请求 ───────────────────────

    [Fact]
    public void Share_button_is_disabled_when_there_is_no_log_to_share()
    {
        HeadlessUi.Run(() =>
        {
            WithDialogEnvironment(() =>
            {
                var handler = new BlockingHandler();
                using var client = new McloGsClient(handler);
                Window window = Show(LaunchLogDialogContent.Build(new McloGsService(client), Array.Empty<LaunchLogEntry>(), 0));
                try
                {
                    Button share = Find<Button>(window, "LaunchLogShareButton");
                    Button confirm = Find<Button>(window, "LaunchLogConfirmShareButton");
                    string[] texts = window.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text ?? string.Empty).ToArray();

                    Assert.True(share.IsEffectivelyVisible);
                    Assert.False(share.IsEnabled, "没有日志时分享按钮应禁用");
                    Assert.True(MofuDialog.HasIcon(share));
                    Assert.Contains("暂无日志", texts);
                    string? tip = ToolTip.GetTip(share) as string;
                    Assert.NotNull(tip);
                    Assert.Contains("暂无日志可分享", tip!);
                    Assert.False(confirm.IsEffectivelyVisible);

                    // 即使强行触发 Click，处理函数也会因没有日志直接忽略：不弹确认、不发请求。
                    share.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(0, handler.Calls);
                    Assert.False(confirm.IsEffectivelyVisible);
                    Assert.True(share.IsEnabled == false);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });
        });
    }

    // ── 5. 真实弹窗宿主里的紧凑窗口布局：长日志 + 分享面板不能把操作按钮顶出卡片底部 ──

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1000, 660)]
    public void Share_panels_fit_inside_real_dialog_host_at_tight_window_heights(double width, double height)
    {
        HeadlessUi.Run(() =>
        {
            WithDialogEnvironment(() =>
            {
                // 200 条日志会把日志滚动区撑到上限，这是弹窗最高、最容易溢出按钮的场景。
                var entries = Enumerable.Range(0, 200)
                    .Select(i => new LaunchLogEntry
                    {
                        Elapsed = TimeSpan.FromSeconds(i * 0.05),
                        Level = i % 9 == 0 ? LaunchLogLevel.Warning : LaunchLogLevel.Info,
                        Text = "[launcher] 第 " + i + " 条日志：正在检查依赖与资源文件 " + new string('x', 48),
                    })
                    .ToList();
                var handler = new BlockingHandler();
                using var client = new McloGsClient(handler);
                Control content = LaunchLogDialogContent.Build(new McloGsService(client), entries, 12.3);

                bool previousSuspended = UiAnimations.Suspended;
                bool previousAnimations = UiAnimations.Enabled;
                bool previousWindowActive = UiAnimations.WindowActive;
                var host = new MofuDialogHost();
                var window = new Window { Width = width, Height = height, Content = host };
                try
                {
                    UiAnimations.Suspended = true;
                    UiAnimations.Enabled = false;
                    UiAnimations.WindowActive = true;
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    host.Manager.CreateDialog()
                        .WithTitle("启动日志")
                        .WithContent(content)
                        .Dismiss()
                        .ByClickingBackground()
                        .TryShow();
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(host.IsOpen);
                    Assert.True(host.IsVisible);

                    T FindInHost<T>(string name) where T : Control =>
                        host.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

                    Button share = FindInHost<Button>("LaunchLogShareButton");
                    Button copy = FindInHost<Button>("LaunchLogCopyButton");
                    Button folder = FindInHost<Button>("LaunchLogFolderButton");
                    Button close = FindInHost<Button>("LaunchLogCloseButton");
                    Button confirm = FindInHost<Button>("LaunchLogConfirmShareButton");
                    Button cancel = FindInHost<Button>("LaunchLogCancelShareButton");
                    Button retry = FindInHost<Button>("LaunchLogRetryShareButton");
                    Button copyLink = FindInHost<Button>("LaunchLogCopyLinkButton");
                    Button openLink = FindInHost<Button>("LaunchLogOpenLinkButton");
                    SelectableTextBlock link = FindInHost<SelectableTextBlock>("LaunchLogShareLink");

                    RelayoutWindow(window);
                    AssertButtonsFitCard(host, window, share, copy, folder, close);

                    // 公开上传确认面板：说明文字较长，是高度最大的状态之一。
                    Click(share);
                    RelayoutWindow(window);
                    Assert.True(confirm.IsEffectivelyVisible);
                    AssertButtonsFitCard(host, window, share, copy, folder, close, confirm, cancel);

                    // 上传中：进度条 + 禁用的按钮。
                    Click(confirm);
                    PumpUntil(() => handler.Calls == 1, "确认后应发出上传请求");
                    RelayoutWindow(window);
                    AssertButtonsFitCard(host, window, share, copy, folder, close, confirm, cancel);

                    // 成功：链接卡片 + 复制/打开按钮。
                    handler.Response.SetResult(SuccessResponse("HostLink1"));
                    PumpUntil(() => link.IsEffectivelyVisible, "上传成功后应展示分享链接");
                    RelayoutWindow(window);
                    Assert.Equal("https://mclo.gs/HostLink1", link.Text);
                    AssertButtonsFitCard(host, window, share, copy, folder, close, copyLink, openLink);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                    UiAnimations.Suspended = previousSuspended;
                    UiAnimations.Enabled = previousAnimations;
                    UiAnimations.WindowActive = previousWindowActive;
                }
            });
        });
    }
    // ── 辅助 ─────────────────────────────────────────────────────────────────────

    /// <summary>固定中文 + 深色主题，结束后恢复语言，避免影响其他无头用例。</summary>
    private static void WithDialogEnvironment(Action body)
    {
        string language = L.CurrentLanguage;
        try
        {
            ViewSmokeTests.Prepare();
            ThemeManager.Apply("dark", "klein");
            body();
        }
        finally
        {
            L.SetLanguage(language);
        }
    }

    private static Window Show(Control content)
    {
        var window = new Window { Width = 700, Height = 900, Content = content };
        window.Show();
        Relayout(window);
        return window;
    }

    private static void Relayout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(700, 900));
        window.Arrange(new Rect(0, 0, 700, 900));
        Dispatcher.UIThread.RunJobs();
    }

    private static T Find<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static void Click(Button button)
    {
        Assert.True(button.IsEffectivelyVisible, "不能点击当前不可见的按钮：" + (MofuDialog.GetText(button) ?? button.Name));
        Assert.True(button.IsEnabled, "不能点击已禁用的按钮：" + (MofuDialog.GetText(button) ?? button.Name));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>不假设具体异步调度方式：反复泵 UI 队列直到条件成立。</summary>
    private static void PumpUntil(Func<bool> condition, string because, int timeoutMs = 8000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                Dispatcher.UIThread.RunJobs();
                Assert.Fail("等待超时：" + because);
            }
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>按钮必须完整落在 620 宽的弹窗内容区与窗口内（按钮多时换行，不溢出、不被裁切）。</summary>
    private static void AssertButtonsFitDialog(Window window, params Button[] buttons)
    {
        Relayout(window);
        StackPanel root = window.GetVisualDescendants().OfType<StackPanel>().First(panel => Math.Abs(panel.Width - 620) < 0.01);
        Assert.True(root.Bounds.Width > 0 && root.Bounds.Height > 0, "弹窗根面板尚未完成布局");
        foreach (Button button in buttons)
        {
            string label = MofuDialog.GetText(button) ?? button.Name ?? "?";
            Assert.True(button.IsEffectivelyVisible, "按钮应可见：" + label);
            Assert.True(button.Bounds.Width > 0 && button.Bounds.Height > 0, "按钮没有有效尺寸：" + label);
            Point topLeft = button.TranslatePoint(new Point(0, 0), root) ?? throw new Xunit.Sdk.XunitException("按钮不在弹窗内：" + label);
            double right = topLeft.X + button.Bounds.Width;
            double bottom = topLeft.Y + button.Bounds.Height;
            Assert.True(topLeft.X >= -0.5, $"按钮「{label}」左侧溢出弹窗：x={topLeft.X:0.##}");
            Assert.True(topLeft.Y >= -0.5, $"按钮「{label}」顶部溢出弹窗：y={topLeft.Y:0.##}");
            Assert.True(right <= root.Bounds.Width + 0.5, $"按钮「{label}」右侧溢出 620 宽的弹窗：right={right:0.##}，可用 {root.Bounds.Width:0.##}");
            Assert.True(bottom <= root.Bounds.Height + 0.5, $"按钮「{label}」底部被弹窗裁切：bottom={bottom:0.##}，弹窗高 {root.Bounds.Height:0.##}");
            Point windowPoint = button.TranslatePoint(new Point(button.Bounds.Width - 1, button.Bounds.Height - 1), window) ?? throw new Xunit.Sdk.XunitException("按钮不在窗口内：" + label);
            Assert.True(windowPoint.X <= window.ClientSize.Width + 0.5 && windowPoint.Y <= window.ClientSize.Height + 0.5,
                $"按钮「{label}」超出窗口可视区：({windowPoint.X:0.##},{windowPoint.Y:0.##})，窗口 {window.ClientSize.Width:0.##}x{window.ClientSize.Height:0.##}");
        }
    }

    private static void RelayoutWindow(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(window.Width, window.Height));
        window.Arrange(new Rect(0, 0, window.Width, window.Height));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>真实 MofuDialogHost 里：按钮必须完整落在卡片（圆角底板）与窗口可视区内，不被宿主裁切。</summary>
    private static void AssertButtonsFitCard(MofuDialogHost host, Window window, params Button[] buttons)
    {
        Border card = host.GetVisualDescendants().OfType<Border>().First(border => Math.Abs(border.MaxWidth - 880) < 0.01);
        Assert.True(card.Bounds.Width > 0 && card.Bounds.Height > 0, "弹窗卡片没有完成布局");
        Point cardOrigin = card.TranslatePoint(new Point(0, 0), window) ?? throw new Xunit.Sdk.XunitException("弹窗卡片不在窗口内");
        Assert.True(cardOrigin.X >= -0.5 && cardOrigin.Y >= -0.5, $"弹窗卡片超出窗口左上角：({cardOrigin.X:0.##},{cardOrigin.Y:0.##})");
        Assert.True(cardOrigin.X + card.Bounds.Width <= window.ClientSize.Width + 0.5, "弹窗卡片右侧超出窗口");
        Assert.True(cardOrigin.Y + card.Bounds.Height <= window.ClientSize.Height + 0.5,
            $"弹窗卡片底部超出窗口：{cardOrigin.Y + card.Bounds.Height:0.##} > {window.ClientSize.Height:0.##}");
        Assert.True(card.Bounds.Width >= 620, $"弹窗卡片宽度不足以容纳 620 宽内容：{card.Bounds.Width:0.##}");

        foreach (Button button in buttons)
        {
            string label = MofuDialog.GetText(button) ?? button.Name ?? "?";
            Assert.True(button.IsEffectivelyVisible, "按钮应可见：" + label);
            Assert.True(button.Bounds.Width > 0 && button.Bounds.Height > 0, "按钮没有有效尺寸：" + label);
            Point topLeft = button.TranslatePoint(new Point(0, 0), card) ?? throw new Xunit.Sdk.XunitException("按钮不在弹窗卡片内：" + label);
            double right = topLeft.X + button.Bounds.Width;
            double bottom = topLeft.Y + button.Bounds.Height;
            Assert.True(topLeft.X >= -0.5, $"按钮「{label}」左侧溢出卡片：x={topLeft.X:0.##}");
            Assert.True(topLeft.Y >= -0.5, $"按钮「{label}」顶部溢出卡片：y={topLeft.Y:0.##}");
            Assert.True(right <= card.Bounds.Width + 0.5,
                $"按钮「{label}」右侧溢出卡片：right={right:0.##}，卡片宽 {card.Bounds.Width:0.##}（窗口 {window.ClientSize.Width:0.##}）");
            ScrollViewer? scroll = host.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            StackPanel? contentRoot = host.GetVisualDescendants().OfType<StackPanel>().FirstOrDefault(panel => Math.Abs(panel.Width - 620) < 0.01);
            string childInfo = contentRoot is null ? string.Empty : string.Join(" | ", contentRoot.Children.Select(child => $"{child.GetType().Name}:{child.IsVisible}:{child.Bounds.Height:0.#}/{child.DesiredSize.Height:0.#}"));
            string buttonInfo = contentRoot is null ? string.Empty : string.Join(" | ", contentRoot.Children.OfType<Panel>().SelectMany(panel => panel.Children).OfType<Button>().Select(b => $"{MofuDialog.GetText(b)}:{b.Bounds.Width:0.#}x{b.Bounds.Height:0.#}"));
            string diag = $"scroll={scroll?.Bounds.Height:0.##} root={contentRoot?.Bounds.Height:0.##} cardTop={cardOrigin.Y:0.##} cardH={card.Bounds.Height:0.##} winH={window.ClientSize.Height:0.##} children=[{childInfo}] buttons=[{buttonInfo}]";
            Assert.True(bottom <= card.Bounds.Height + 0.5,
                $"按钮「{label}」底部被卡片裁切：bottom={bottom:0.##}，{diag}");
        }
    }
    private static HttpResponseMessage SuccessResponse(string id) => JsonResponse(HttpStatusCode.OK,
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["success"] = true,
            ["id"] = id,
            ["url"] = "https://mclo.gs/" + id,
            ["raw"] = "https://api.mclo.gs/1/raw/" + id,
        }));

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    /// <summary>请求挂起直到测试显式放行，用来稳定观察“上传中”状态。</summary>
    private sealed class BlockingHandler : HttpMessageHandler
    {
        private int _calls;
        public TaskCompletionSource<HttpResponseMessage> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => Volatile.Read(ref _calls);
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return await Response.Task.ConfigureAwait(false);
        }
    }

    /// <summary>按序返回预设响应的假 mclo.gs；超出后重复最后一个。</summary>
    private sealed class SequenceHandler(params Func<Task<HttpResponseMessage>>[] responses) : HttpMessageHandler
    {
        private int _next;
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            int index = Interlocked.Increment(ref _next) - 1;
            return responses[Math.Min(index, responses.Length - 1)]();
        }
    }
}
