using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Account;
using MofuCore.Server;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Music;
using Mofumofu.Launcher.Services.Plugins;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 核心页面功能实测 QA 回归：在无头平台上真正建立页面、点按钮、改输入，沿正常使用路径验证行为，
/// 不只断言控件存在。发现的问题与复现步骤记录在 artifacts/perf/qa-core-report.md。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class PageFeatureAuditCoreTests
{
    // ── 测试环境：隔离配置目录 + 恢复被改过的 LocalSettings ─────────────────────────
    private sealed class Env : IDisposable
    {
        public readonly string Root = Path.Combine(AppContext.BaseDirectory, "test-data", "qa-core-" + Guid.NewGuid().ToString("N"));
        public readonly MofuDialogHost DialogHost = new();
        public readonly List<(string Title, object Content)> Dialogs = new();
        private readonly string _oldRoot = YamlRead.DataRoot;
        private readonly string _snapshot = LocalSettings.SerializeToYaml(LocalSettings.Current);
        private readonly bool _oldSuppress = LocalSettings.SuppressPersistence;
        private readonly bool _oldAnimations = UiAnimations.Enabled;
        private readonly bool _oldAccountExplicit = (bool)typeof(GameState)
            .GetField("_accountExplicitlySet", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        private readonly string _oldSelectedAccount = (string)typeof(GameState)
            .GetField("_selectedAccount", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        private readonly List<string> _toasts = new();
        public readonly Window Window = new() { Width = 1400, Height = 900 };

        public Env()
        {
            Directory.CreateDirectory(Root);
            YamlRead.DataRoot = Root;
            LocalSettings.SuppressPersistence = true;
            UiAnimations.Enabled = false;
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            ThemeManager.Apply(LocalSettings.Current.Theme, LocalSettings.Current.AccentColor);
            Shell.ToastRequested += RecordToast;
            Shell.DialogRequested += OnDialogRequested;
        }

        public IReadOnlyList<string> Toasts => _toasts;

        private void RecordToast(string message) => _toasts.Add(message);

        public void ClearToasts() => _toasts.Clear();

        private void OnDialogRequested(string title, object content, Control? anchor)
        {
            Dialogs.Add((title, content));
            if (content is not Control card) return;
            DialogHost.Manager.CreateDialog()
                .WithTitle(title).WithContent(card).From(anchor)
                .Dismiss().ByClickingBackground().TryShow();
            Relayout(Window);
        }

        public void Show(Control view)
        {
            // 同一个 Env 可以先后展示多个页面（例如重开页验证落盘回填）；先把对话框宿主从旧 Panel 摘下。
            if (DialogHost.Parent is Panel previousPanel) previousPanel.Children.Remove(DialogHost);
            Window.Content = new Panel { Children = { view, DialogHost } };
            Window.Show();
            Relayout(Window);
        }

        public void Dispose()
        {
            Shell.ToastRequested -= RecordToast;
            Shell.DialogRequested -= OnDialogRequested;
            Window.Close();
            Dispatcher.UIThread.RunJobs();
            LocalSettings restored = LocalSettings.DeserializeFromYaml(_snapshot);
            foreach (PropertyInfo property in typeof(LocalSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanRead || !property.CanWrite) continue;
                if (property.Name == nameof(LocalSettings.Current)) continue;
                property.SetValue(LocalSettings.Current, property.GetValue(restored));
            }
            LocalSettings.SuppressPersistence = _oldSuppress;
            UiAnimations.Enabled = _oldAnimations;
            ThemeManager.Apply(LocalSettings.Current.Theme, LocalSettings.Current.AccentColor);
            YamlRead.DataRoot = _oldRoot;
            typeof(GameState).GetField("_accountExplicitlySet", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, _oldAccountExplicit);
            typeof(GameState).GetField("_selectedAccount", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, _oldSelectedAccount);
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>把账号凭据库（accounts.token 与主密钥缓存）切到临时目录，绝不碰真实 %APPDATA% 里的账号。</summary>
    private sealed class AccountVaultScope : IDisposable
    {
        private static readonly Type Crypto = typeof(MinecraftTokenCrypto);
        private static readonly FieldInfo DirField = Crypto.GetField("_resolvedDefaultDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly FieldInfo RootField = Crypto.GetField("_resolvedDefaultDataRoot", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly FieldInfo KeyField = Crypto.GetField("_masterKey", BindingFlags.NonPublic | BindingFlags.Static)!;

        private readonly object? _oldDirectory = DirField.GetValue(null);
        private readonly object? _oldDataRoot = RootField.GetValue(null);
        private readonly object? _oldKey = KeyField.GetValue(null);

        public AccountVaultScope(string directory)
        {
            Directory.CreateDirectory(directory);
            DirField.SetValue(null, directory);
            RootField.SetValue(null, YamlRead.DataRoot);
            KeyField.SetValue(null, null);
        }

        public void Dispose()
        {
            DirField.SetValue(null, _oldDirectory);
            RootField.SetValue(null, _oldDataRoot);
            KeyField.SetValue(null, _oldKey);
        }
    }

    private static readonly Size ViewportSize = new(1400, 900);

    private static void Relayout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(ViewportSize);
        window.Arrange(new Rect(0, 0, 1400, 900));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Button button, Window window)
    {
        // 绑定 Command 的按钮由命令执行（RaiseEvent 只触发 Click 事件，不会走 Button.OnClick 的命令分发）。
        if (button.Command is { } command)
        {
            if (command.CanExecute(button.CommandParameter))
            {
                command.Execute(button.CommandParameter);
            }
        }
        else
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        Relayout(window);
    }

    /// <summary>等一个异步事件处理（async void）跑完：轮询 UI 队列直到条件成立或超时。</summary>
    private static void WaitFor(Func<bool> condition, Window window, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                Assert.Fail("等待异步 UI 动作超时（" + timeoutMs + "ms）");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(15);
        }

        Relayout(window);
    }

    private static IEnumerable<Button> Buttons(Control root) =>
        root.GetLogicalDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible);

    /// <summary>DispatcherTimer 驱动的动作（如页面删除确认的 220ms 延迟）只有进入 Dispatcher 主循环才会到期。</summary>
    private static void PumpUntil(Func<bool> condition, Window window, int timeoutMs = 5000)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        poll.Tick += (_, _) =>
        {
            if (condition()) timeout.Cancel();
        };
        poll.Start();
        try { Dispatcher.UIThread.MainLoop(timeout.Token); }
        catch (OperationCanceledException) { }
        finally { poll.Stop(); }
        Assert.True(condition(), "等待 DispatcherTimer 驱动的 UI 状态超时（" + timeoutMs + "ms）");
        Relayout(window);
    }

    // ── Online ────────────────────────────────────────────────────────────────

    private static Button ButtonByText(Control root, string text) =>
        Buttons(root).First(b => (UiText.Of(b) ?? string.Empty).Contains(text, StringComparison.Ordinal));

    [Fact]
    public void Online_without_binary_save_then_host_does_not_store_the_hint_text_as_binary_path()
    {
        HeadlessUi.Run(() =>
        {
            string? oldPath = Environment.GetEnvironmentVariable("PATH");
            Environment.SetEnvironmentVariable("PATH", string.Empty);
            try
            {
                using var env = new Env();
                Assert.True(string.IsNullOrEmpty(new MofuCore.OnlineGame.Terracotta().GetRuntime().Binary),
                    "本用例要求干净的「没有陶瓦联机二进制」环境");

                var view = new OnlineView();
                env.Show(view);

                Assert.Equal(string.Empty, view.FindControl<TextBlock>("ServicePathText")!.Text);
                Assert.True(view.FindControl<TextBlock>("ServicePathHint")!.IsVisible);
                Assert.True(view.FindControl<Button>("AutoInstallButton")!.IsVisible);
                Assert.Equal("未就绪", view.FindControl<TextBlock>("TerracottaReadyBadgeText")!.Text);
                Assert.Equal("后台服务：未运行", view.FindControl<TextBlock>("ServiceStatusText")!.Text);

                // 点设置卡上的「保存联机设置」✓ 按钮。
                Button save = Buttons(view).First(b =>
                    (ToolTip.GetTip(b) as string)?.Contains("保存联机设置", StringComparison.Ordinal) == true);
                Click(save, env.Window);
                Assert.Contains("联机设置已保存", env.Toasts);

                // 没有二进制时应给出「没有找到陶瓦联机…」的真实原因，而不是把界面提示文案
                //（「未检测到，可点「自动下载并安装」」）当成用户指定的二进制路径。
                env.ClearToasts();
                Click(view.FindControl<Button>("HostCreateRoomButton")!, env.Window);
                WaitFor(() => env.Toasts.Any(t => t.Contains("创建房间失败", StringComparison.Ordinal)), env.Window);
                string hostToast = env.Toasts.Last(t => t.Contains("创建房间失败", StringComparison.Ordinal));
                Assert.DoesNotContain("设置里指定的陶瓦联机文件不存在", hostToast);
                Assert.Contains("没有找到陶瓦联机", hostToast);

                // 同一个坑也会让「加入房间」失败提示变成「设置里指定的…文件不存在：未检测到…」。
                env.ClearToasts();
                view.FindControl<NekoTabControl>("ModeTabs")!.SelectedIndex = 1;
                Relayout(env.Window);
                view.FindControl<TextBox>("JoinCodeBox")!.Text = "U/7F2A-9C31-D40E";
                Button join = Buttons(view).First(b => string.Equals(b.Content as string, "加入", StringComparison.Ordinal));
                Click(join, env.Window);
                WaitFor(() => env.Toasts.Any(t => t.Contains("加入房间失败", StringComparison.Ordinal)), env.Window);
                string joinToast = env.Toasts.Last(t => t.Contains("加入房间失败", StringComparison.Ordinal));
                Assert.DoesNotContain("设置里指定的陶瓦联机文件不存在", joinToast);
                Assert.Contains("没有找到陶瓦联机", joinToast);
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", oldPath);
            }
        });
    }

    [Fact]
    public void Online_settings_panel_toggles_and_join_code_is_validated_before_launching()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var view = new OnlineView();
            env.Show(view);

            Grid body = view.FindControl<Grid>("SettingsBody")!;
            Border divider = view.FindControl<Border>("SettingsDivider")!;
            var chevron = view.FindControl<NekoUI.Controls.IconParkIcon>("SettingsChevron")!;
            // 默认展开：内容可见时折叠箭头应朝下（此前默认是 IconChevronRight，第一次点击折叠时箭头不变）。
            Assert.True(body.IsVisible);
            Assert.True(divider.IsVisible);
            Assert.Equal("IconChevronDown", chevron.Kind);

            // 折叠按钮的 ToolTip 恰好是「联机设置」；「保存联机设置」按钮也含这四个字，必须精确匹配。
            Button collapse = Buttons(view).First(b =>
                b.Classes.Contains("icon") &&
                string.Equals(ToolTip.GetTip(b) as string, "联机设置", StringComparison.Ordinal));
            Click(collapse, env.Window);
            Assert.False(body.IsVisible);
            Assert.False(divider.IsVisible);
            Assert.Equal("IconChevronRight", chevron.Kind);
            // 展开/收起只改变面板可见性，不再用 Toast 重复播报状态。
            Assert.DoesNotContain(env.Toasts, t => t.Contains("已收起联机设置"));

            Click(ButtonByText(view, "联机设置"), env.Window);
            Assert.True(body.IsVisible);
            Assert.Equal("IconChevronDown", chevron.Kind);
            Assert.DoesNotContain(env.Toasts, t => t.Contains("已展开联机设置"));

            // 进房页：空房间码、格式错误的房间码都在启动进程前被拦下。
            view.FindControl<NekoTabControl>("ModeTabs")!.SelectedIndex = 1;
            Relayout(env.Window);
            TextBox code = view.FindControl<TextBox>("JoinCodeBox")!;
            Button join = Buttons(view).First(b => string.Equals(b.Content as string, "加入", StringComparison.Ordinal));

            env.ClearToasts();
            code.Text = string.Empty;
            Click(join, env.Window);
            Assert.Equal("请输入房间码", Assert.Single(env.Toasts));

            env.ClearToasts();
            code.Text = "abc-123";
            Click(join, env.Window);
            Assert.Contains(env.Toasts, t => t.Contains("房间码格式不正确", StringComparison.Ordinal));
            Assert.DoesNotContain(env.Toasts, t => t.Contains("加入房间失败", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Online_refresh_picks_up_a_newly_available_terracotta_binary_and_updates_service_card()
    {
        HeadlessUi.Run(() =>
        {
            string? oldPath = Environment.GetEnvironmentVariable("PATH");
            string fakeDir = Path.Combine(AppContext.BaseDirectory, "test-data", "qa-core-terracotta-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("PATH", string.Empty);
            try
            {
                using var env = new Env();
                var view = new OnlineView();
                env.Show(view);
                Assert.True(view.FindControl<TextBlock>("ServicePathHint")!.IsVisible);

                // 模拟用户把 terracotta 加入 PATH 之后点页面右上角的「刷新」。
                Directory.CreateDirectory(fakeDir);
                string fakeBinary = Path.Combine(fakeDir, OperatingSystem.IsWindows() ? "terracotta.exe" : "terracotta");
                File.WriteAllText(fakeBinary, "not a real binary");
                Environment.SetEnvironmentVariable("PATH", fakeDir);

                env.ClearToasts();
                Click(ButtonByText(view, "刷新"), env.Window);
                Assert.Contains("联机状态已刷新", env.Toasts);

                Assert.Equal("可用", view.FindControl<TextBlock>("TerracottaReadyBadgeText")!.Text);
                Assert.Equal(fakeBinary, view.FindControl<TextBlock>("ServicePathText")!.Text);
                Assert.False(view.FindControl<TextBlock>("ServicePathHint")!.IsVisible);
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", oldPath);
                try { Directory.Delete(fakeDir, recursive: true); }
                catch (IOException) { }
            }
        });
    }

    // ── Account ───────────────────────────────────────────────────────────────

    private static AddAccountPanel OpenOfflineAccountDialog(Env env, Button addButton)
    {
        env.Dialogs.Clear();
        Click(addButton, env.Window);
        Assert.Single(env.Dialogs);
        Assert.Equal("添加账号", env.Dialogs[^1].Title);
        var panel = Assert.IsType<AddAccountPanel>(env.Dialogs[^1].Content);
        Assert.True(env.DialogHost.IsOpen);

        NekoTabControl tabs = panel.GetVisualDescendants().OfType<NekoTabControl>().Single();
        tabs.SelectedIndex = 2;
        Relayout(env.Window);
        WaitFor(() => panel.GetVisualDescendants().OfType<TextBox>().Any(t => t.IsEffectivelyVisible), env.Window);
        return panel;
    }

    private static void SubmitOfflineName(Env env, AddAccountPanel panel, string name)
    {
        TextBox box = panel.GetVisualDescendants().OfType<TextBox>().Single(t => t.IsEffectivelyVisible);
        box.Text = name;
        Relayout(env.Window);
        Click(ButtonByText(panel, "添加离线账号"), env.Window);
    }

    private static AccountListPopover OpenAccountPopover(Env env, AccountView view)
    {
        Click(view.FindControl<Button>("AccountChip")!, env.Window);
        AccountListPopover popover = env.DialogHost.GetVisualDescendants().OfType<AccountListPopover>().Single();
        Assert.True(MofuPopover.IsOpen(popover));
        return popover;
    }

    private static List<Button> AccountRowButtons(AccountListPopover popover) =>
        popover.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("account-row")).ToList();

    private static Button AccountRow(AccountListPopover popover, string name) =>
        AccountRowButtons(popover).Single(b => (UiText.Of(b) ?? string.Empty).Contains(name, StringComparison.Ordinal));

    private static Button RowActionButton(Button row, bool danger) =>
        row.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Classes.Contains("row-action") && b.Classes.Contains("danger") == danger);

    /// <summary>真实鼠标点击：内层按钮的 Click 会冒泡到外层 account-row，RaiseEvent 会误触发整行选中。</summary>
    private static void ClickAt(Window window, Control control)
    {
        Point center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Relayout(window);
    }

    [Fact]
    public void Account_empty_state_shows_add_prompt_and_offline_add_validates_then_adds()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            using var vault = new AccountVaultScope(Path.Combine(env.Root, "account-vault"));
            LocalSettings.Current.SelectedAccountName = string.Empty;

            var view = new AccountView();
            env.Show(view);

            StackPanel empty = view.FindControl<StackPanel>("EmptyHint")!;
            Assert.True(empty.IsVisible, "账号库为空时应显示空状态引导，而不是残留的名称牌 / 外观卡");
            Assert.False(view.FindControl<Border>("Plate")!.IsVisible);
            Assert.False(view.FindControl<Border>("Dock")!.IsVisible);
            Assert.False(view.FindControl<Border>("AppearanceCard")!.IsVisible);
            Assert.Contains("添加账号", UiText.Of(empty) ?? string.Empty);

            env.ClearToasts();
            Button emptyAdd = Buttons(empty).First(b => (UiText.Of(b) ?? string.Empty).Contains("添加账号", StringComparison.Ordinal));
            AddAccountPanel panel = OpenOfflineAccountDialog(env, emptyAdd);

            // 非法用户名被拦下，弹窗不关闭、不写凭据。
            SubmitOfflineName(env, panel, "bad name!");
            Assert.Contains("只能用 1-16 位字母、数字和下划线。", UiText.Of(panel) ?? string.Empty);
            Assert.Empty(new MinecraftTokenHandle().LoadOfflineAccounts());
            Assert.True(env.DialogHost.IsOpen);
            Assert.DoesNotContain(env.Toasts, t => t.Contains("已添加账号", StringComparison.Ordinal));

            // 合法离线用户名：写入凭据库、关闭弹窗、页面进入有账号状态。
            SubmitOfflineName(env, panel, "qa_alpha");
            WaitFor(() => view.FindControl<TextBlock>("ChipName")!.Text == "qa_alpha", env.Window);

            Assert.False(env.DialogHost.IsOpen);
            Assert.Contains(env.Toasts, t => t.Contains("已添加账号「qa_alpha」", StringComparison.Ordinal));
            Assert.Equal("qa_alpha", view.FindControl<TextBlock>("PlateName")!.Text);
            Assert.True(view.FindControl<Border>("PlateDefault")!.IsVisible);
            Assert.False(empty.IsVisible);
            Assert.True(view.FindControl<Border>("Plate")!.IsVisible);
            Assert.Equal("qa_alpha", LocalSettings.Current.SelectedAccountName);
            Assert.Contains("qa_alpha", new MinecraftTokenHandle().LoadOfflineAccounts());
            Assert.Equal("qa_alpha", GameState.SelectedAccount);
        });
    }

    [Fact]
    public void Account_switch_via_account_chip_marks_chosen_account_default()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            using var vault = new AccountVaultScope(Path.Combine(env.Root, "account-vault"));
            var handle = new MinecraftTokenHandle();
            handle.SaveOfflineAccount("qa_alpha");
            handle.SaveOfflineAccount("qa_beta");
            LocalSettings.Current.SelectedAccountName = "qa_alpha";

            var view = new AccountView();
            env.Show(view);

            Assert.Equal("qa_alpha", view.FindControl<TextBlock>("ChipName")!.Text);
            Assert.True(view.FindControl<Border>("PlateDefault")!.IsVisible);

            AccountListPopover popover = OpenAccountPopover(env, view);
            Click(AccountRow(popover, "qa_beta"), env.Window);

            Assert.False(MofuPopover.IsOpen(popover));
            Assert.Equal("qa_beta", view.FindControl<TextBlock>("ChipName")!.Text);
            Assert.True(view.FindControl<Border>("PlateDefault")!.IsVisible,
                "刚被选为当前账号的账号应带默认标记（SelectedAccountName 是唯一当前 / 默认账号）");
            Assert.Equal("qa_beta", LocalSettings.Current.SelectedAccountName);
            Assert.Equal("qa_beta", GameState.SelectedAccount);

            // 再开浮层核对：星标只出现在非默认账号行上。
            AccountListPopover reopened = OpenAccountPopover(env, view);
            Assert.False(RowActionButton(AccountRow(reopened, "qa_beta"), danger: false).IsEffectivelyVisible);
            Assert.True(RowActionButton(AccountRow(reopened, "qa_alpha"), danger: false).IsEffectivelyVisible);
        });
    }

    [Fact]
    public void Account_set_default_and_delete_account_through_chip_popover()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            using var vault = new AccountVaultScope(Path.Combine(env.Root, "account-vault"));
            var handle = new MinecraftTokenHandle();
            handle.SaveOfflineAccount("qa_alpha");
            handle.SaveOfflineAccount("qa_beta");
            LocalSettings.Current.SelectedAccountName = "qa_alpha";

            var view = new AccountView();
            env.Show(view);
            Assert.Equal("qa_alpha", view.FindControl<TextBlock>("ChipName")!.Text);

            // 点另一账号行内的星标：设为默认（真实鼠标点击，避免 Click 冒泡触发整行选中）。
            AccountListPopover popover = OpenAccountPopover(env, view);
            ClickAt(env.Window, RowActionButton(AccountRow(popover, "qa_beta"), danger: false));

            Assert.Contains(env.Toasts, t => t.Contains("已把「qa_beta」设为默认账号", StringComparison.Ordinal));
            Assert.Equal("qa_beta", view.FindControl<TextBlock>("ChipName")!.Text);
            Assert.True(view.FindControl<Border>("PlateDefault")!.IsVisible);
            Assert.Equal("qa_beta", LocalSettings.Current.SelectedAccountName);

            // 删除非当前账号 qa_alpha：凭据库真的少一个，当前账号不变。
            AccountListPopover afterSet = env.DialogHost.GetVisualDescendants().OfType<AccountListPopover>().Single();
            Assert.True(MofuPopover.IsOpen(afterSet));
            ClickAt(env.Window, RowActionButton(AccountRow(afterSet, "qa_alpha"), danger: true));
            Assert.Contains(env.Toasts, t => t.Contains("已删除账号「qa_alpha」", StringComparison.Ordinal));
            Assert.DoesNotContain("qa_alpha", new MinecraftTokenHandle().LoadOfflineAccounts());
            Assert.Equal("qa_beta", LocalSettings.Current.SelectedAccountName);

            // 删除最后一个账号：回到空状态引导，游戏状态也被清空。
            AccountListPopover? afterDelete = env.DialogHost.GetVisualDescendants().OfType<AccountListPopover>().FirstOrDefault();
            if (afterDelete is null || !MofuPopover.IsOpen(afterDelete)) afterDelete = OpenAccountPopover(env, view);
            ClickAt(env.Window, RowActionButton(AccountRow(afterDelete, "qa_beta"), danger: true));

            Assert.Contains(env.Toasts, t => t.Contains("已删除账号「qa_beta」", StringComparison.Ordinal));
            Assert.Empty(new MinecraftTokenHandle().LoadOfflineAccounts());
            Assert.True(view.FindControl<StackPanel>("EmptyHint")!.IsVisible);
            Assert.False(view.FindControl<Border>("Plate")!.IsVisible);
            Assert.Equal("账号", view.FindControl<TextBlock>("ChipName")!.Text);
            Assert.Equal(string.Empty, LocalSettings.Current.SelectedAccountName);
            Assert.False(GameState.HasSelectedAccount);
        });
    }

    // ── Home ──────────────────────────────────────────────────────────────────

    private static void ResetHomeWidgetLayout()
    {
        LocalSettings.Current.DesktopLayoutVersion = 0;
        LocalSettings.Current.DesktopWidgetPages = new();
        LocalSettings.Current.DesktopWidgets = new();
        LocalSettings.Current.ActiveDesktopWidgetPage = 0;
    }

    private static bool HasTip(Control control, string tip) =>
        string.Equals(ToolTip.GetTip(control) as string, tip, StringComparison.Ordinal);

    private static Button DrawerActionButton(Control drawer, string tip) =>
        Buttons(drawer).First(b => HasTip(b, tip));

    [Fact]
    public void Home_widget_library_search_add_and_remove_roundtrip()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            ResetHomeWidgetLayout();

            var view = new HomeView();
            env.Show(view);

            // 首次打开：没有摆放记录且是旧布局版本 → 落默认 4 个组件并持久化。
            Assert.Equal(4, LocalSettings.Current.DesktopWidgetPages.Single().Widgets.Count);
            Assert.Contains(LocalSettings.Current.DesktopWidgetPages[0].Widgets, p => p.Id == "clock");
            Assert.True(LocalSettings.Current.DesktopLayoutVersion > 0);

            // 组件盒只在编辑模式可打开：普通模式下点 + 不会弹出，进入编辑模式后才打开并显示计数。
            Click(view.FindControl<Button>("WidgetLibraryButton")!, env.Window);
            Border drawer = view.FindControl<Border>("WidgetDrawer")!;
            Assert.False(drawer.IsVisible);

            Click(view.FindControl<Button>("WidgetEditButton")!, env.Window);
            Relayout(env.Window);
            Assert.True(view.IsEditMode);
            Click(view.FindControl<Button>("WidgetLibraryButton")!, env.Window);
            Assert.True(drawer.IsVisible);
            TextBlock count = view.FindControl<TextBlock>("WidgetDrawerCountText")!;
            Assert.StartsWith("4 / ", count.Text);
            string totalPart = count.Text!["4 / ".Length..];

            // 搜索过滤 → 找到「番茄钟」并点 + 添加。
            TextBox search = view.FindControl<TextBox>("WidgetSearchBox")!;
            search.Text = "番茄钟";
            Relayout(env.Window);
            StackPanel list = view.FindControl<StackPanel>("WidgetDrawerList")!;
            Assert.Contains("番茄钟", UiText.Of(list));
            Click(DrawerActionButton(drawer, "添加到桌面"), env.Window);

            Assert.Contains(env.Toasts, t => t.Contains("已添加「番茄钟」", StringComparison.Ordinal));
            Assert.Equal(5, LocalSettings.Current.DesktopWidgetPages[0].Widgets.Count);
            Assert.Contains(LocalSettings.Current.DesktopWidgetPages[0].Widgets, p => p.Id == "pomodoro");
            Assert.Equal("5 / " + totalPart, count.Text);

            // 列表重建后同一行的按钮变成「从桌面移除」；点它移除。
            Click(DrawerActionButton(drawer, "从桌面移除"), env.Window);
            Assert.Contains(env.Toasts, t => t.Contains("已移除「番茄钟」", StringComparison.Ordinal));
            Assert.Equal(4, LocalSettings.Current.DesktopWidgetPages[0].Widgets.Count);
            Assert.DoesNotContain(LocalSettings.Current.DesktopWidgetPages[0].Widgets, p => p.Id == "pomodoro");
            Assert.Equal("4 / " + totalPart, count.Text);

            // 搜索无结果 → 空状态文案。
            search.Text = "qa-no-such-widget";
            Relayout(env.Window);
            Assert.Contains("没有匹配的组件", UiText.Of(list));

            // 关闭组件盒（关闭动画有 240ms 延迟）。
            Button close = drawer.GetLogicalDescendants().OfType<Button>()
                .First(b => b.Content is IconParkIcon { Kind: "IconClose" });
            Click(close, env.Window);
            WaitFor(() => !drawer.IsVisible, env.Window, 3000);
            Assert.False(drawer.IsVisible);
        });
    }

    [Fact]
    public void Home_page_manager_switches_adds_and_deletes_widget_pages()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            ResetHomeWidgetLayout();

            var view = new HomeView();
            env.Show(view);

            StackPanel tabs = view.FindControl<StackPanel>("WidgetPageTabs")!;
            Assert.Single(tabs.Children);
            Assert.Contains("active", ((Button)tabs.Children[0]).Classes);
            Assert.Equal(4, LocalSettings.Current.DesktopWidgetPages[0].Widgets.Count);

            Button manage = view.FindControl<Button>("WidgetPageManageButton")!;
            Click(manage, env.Window);
            PageManagerPopover popover = env.DialogHost.GetVisualDescendants().OfType<PageManagerPopover>().Single();
            Assert.True(MofuPopover.IsOpen(popover));

            // 只剩一页时删除行置灰并给出解释性 tooltip。
            Border disabledDelete = popover.GetLogicalDescendants().OfType<Border>()
                .Single(b => HasTip(b, "至少保留一个组件页面"));
            Assert.Equal(0.45, disabledDelete.Opacity);

            // 点「新建页面」磁贴 → 新页面成为当前页、底部页码条增加并高亮。
            Border addTile = popover.GetLogicalDescendants().OfType<Border>()
                .Single(b => HasTip(b, "新建页面"));
            ClickAt(env.Window, addTile);

            Assert.Contains(env.Toasts, t => t.Contains("已新建组件页面「2」", StringComparison.Ordinal));
            Assert.Equal(2, tabs.Children.Count);
            Assert.Contains("active", ((Button)tabs.Children[1]).Classes);
            Assert.Equal(1, LocalSettings.Current.ActiveDesktopWidgetPage);
            Assert.Empty(LocalSettings.Current.DesktopWidgetPages[1].Widgets);

            // 点底部的「1」页码切回第一页 → 默认组件回来，当前页高亮跟着走。
            Click((Button)tabs.Children[0], env.Window);
            Assert.Equal(0, LocalSettings.Current.ActiveDesktopWidgetPage);
            Assert.Contains("active", ((Button)tabs.Children[0]).Classes);
            Assert.Equal(4, LocalSettings.Current.DesktopWidgetPages[0].Widgets.Count);

            // 用页面管理磁贴切到第 2 页。
            Click(manage, env.Window);
            PageManagerPopover switching = env.DialogHost.GetVisualDescendants().OfType<PageManagerPopover>().Single();
            Border switchTile = switching.GetLogicalDescendants().OfType<Border>()
                .Single(b => HasTip(b, "切换到页面 2"));
            ClickAt(env.Window, switchTile);
            Assert.Equal(1, LocalSettings.Current.ActiveDesktopWidgetPage);
            Assert.Contains("active", ((Button)tabs.Children[1]).Classes);

            // 删除第 2 页 → 延迟 220ms 后弹确认框 → 点确定 → 只剩一页。
            Click(manage, env.Window);
            PageManagerPopover deleting = env.DialogHost.GetVisualDescendants().OfType<PageManagerPopover>().Single();
            TextBlock deleteText = deleting.GetLogicalDescendants().OfType<TextBlock>()
                .Single(t => t.Text == "删除当前页面");
            Border deleteRow = deleteText.FindAncestorOfType<Border>()!;
            ClickAt(env.Window, deleteRow);
            PumpUntil(() => env.Dialogs.Count == 1, env.Window);
            Assert.Equal("删除页面", env.Dialogs[0].Title);
            Assert.Contains("确定删除「2」吗？", UiText.Of(env.DialogHost));

            // MofuDialog.Confirm 现在是「对勾图标 + 文字」按钮：文字直接可读，不再只藏在 ToolTip 里。
            Button confirm = Buttons(env.DialogHost).Single(b => b.Classes.Contains("dialog-confirm"));
            Assert.Equal("确定", MofuDialog.GetText(confirm));
            Assert.True(MofuDialog.HasIcon(confirm), "确认按钮应带图标");
            Assert.DoesNotContain("dialog-round", confirm.Classes);
            Assert.Contains("确定", UiText.Of(confirm));
            Click(confirm, env.Window);
            Assert.Contains(env.Toasts, t => t.Contains("已删除组件页面", StringComparison.Ordinal));
            Assert.Single(tabs.Children);
            Assert.Equal(0, LocalSettings.Current.ActiveDesktopWidgetPage);
            Assert.Contains("active", ((Button)tabs.Children[0]).Classes);
        });
    }

    // ── Settings ─────────────────────────────────────────────────────────────

    private static SettingsView ShowSettings(Env env)
    {
        LocalSettings.Current.UiStyle = "neko";
        LocalSettings.Current.SettingsActiveTab = 0;
        LocalSettings.Current.Theme = "dark";
        ThemeManager.Apply("dark", LocalSettings.Current.AccentColor);
        var view = new SettingsView();
        env.Show(view);
        return view;
    }

    private static StackPanel VisibleSettingsTab(SettingsView view, string name)
    {
        StackPanel host = view.FindControl<StackPanel>("TabsHost")!;
        StackPanel panel = host.Children.Skip(1).OfType<StackPanel>().Single(p => p.IsVisible);
        Assert.Equal(name, panel.Name);
        return panel;
    }

    [Fact]
    public void Settings_download_source_combos_cover_auto_region_and_legacy_keys()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            LocalSettings.Current.DownloadSource = DownloadSourceSettings.RegionCn;
            LocalSettings.Current.DownloadFallbackSource = DownloadSourceSettings.Auto;
            SettingsView view = ShowSettings(env);
            view.ShowNetworkTab();
            Relayout(env.Window);

            var main = view.NetworkSourceCombo;
            var fallback = view.NetworkFallbackCombo;
            Assert.Equal(6, main.ItemCount);
            Assert.Equal(7, fallback.ItemCount);
            Assert.Equal(1, main.SelectedIndex);   // region-cn
            Assert.Equal(1, fallback.SelectedIndex); // auto

            // 先把回退源撤成 none，避免后续切主源时触发 auto 的真实延迟探测。
            fallback.SelectedIndex = 0;
            Relayout(env.Window);
            Assert.Equal(DownloadSourceSettings.None, LocalSettings.Current.DownloadFallbackSource);

            main.SelectedIndex = 2;
            Relayout(env.Window);
            Assert.Equal(DownloadSourceSettings.RegionGlobal, LocalSettings.Current.DownloadSource);
            main.SelectedIndex = 3;
            Relayout(env.Window);
            Assert.Equal(DownloadSourceSettings.Bmcl, LocalSettings.Current.DownloadSource);
            main.SelectedIndex = 4;
            Relayout(env.Window);
            Assert.Equal(DownloadSourceSettings.Official, LocalSettings.Current.DownloadSource);

            fallback.SelectedIndex = 2;
            Relayout(env.Window);
            Assert.Equal(DownloadSourceSettings.RegionCn, LocalSettings.Current.DownloadFallbackSource);
            fallback.SelectedIndex = 4;
            Relayout(env.Window);
            Assert.Equal(DownloadSourceSettings.Bmcl, LocalSettings.Current.DownloadFallbackSource);
            fallback.SelectedIndex = 3;
            Relayout(env.Window);
            Assert.Equal(DownloadSourceSettings.RegionGlobal, LocalSettings.Current.DownloadFallbackSource);
        });
    }

    [Fact]
    public void Settings_memory_save_reopen_roundtrip_and_automatic_toggle()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            SettingsView view = ShowSettings(env);
            StackPanel game = VisibleSettingsTab(view, "GamePanel");
            Slider slider = game.FindControl<Slider>("MaxMemorySlider")!;
            ToggleSwitch auto = game.FindControl<ToggleSwitch>("AutomaticMemoryToggle")!;
            ToggleSwitch trust = game.FindControl<ToggleSwitch>("TrustVersionJvmToggle")!;
            TextBlock value = game.FindControl<TextBlock>("MaxMemoryValue")!;

            Assert.EndsWith(" MiB", value.Text ?? string.Empty, StringComparison.Ordinal);
            if (auto.IsChecked == true)
            {
                Assert.False(slider.IsEnabled);
                auto.IsChecked = false;
                Relayout(env.Window);
            }
            Assert.True(slider.IsEnabled);

            // 手动内存 → 保存按钮 → 写到磁盘（不是只改控件）。
            slider.Value = 1536;
            Relayout(env.Window);
            int picked = (int)Math.Round(slider.Value);
            Assert.Equal($"{picked} MiB", value.Text);
            trust.IsChecked = true;
            Click(ButtonByText(game, "保存内存设置"), env.Window);
            Assert.Contains(env.Toasts, t => t.Contains("已保存内存设置", StringComparison.Ordinal));
            var saved = YamlRead.LoadGlobalLaunchSettings();
            Assert.False(saved.AutomaticMemory);
            Assert.Equal(picked, saved.MaximumMemoryMb);
            Assert.True(saved.AllowUnsafeVersionJvmArguments);

            // 自动内存：滑块置灰；保存后磁盘记为 automatic。
            auto.IsChecked = true;
            Relayout(env.Window);
            Assert.False(slider.IsEnabled);
            Click(ButtonByText(game, "保存内存设置"), env.Window);
            saved = YamlRead.LoadGlobalLaunchSettings();
            Assert.True(saved.AutomaticMemory);

            // 再改回手动并重开页面：从落盘设置回填。
            auto.IsChecked = false;
            Relayout(env.Window);
            Assert.True(slider.IsEnabled);
            slider.Value = 1024;
            Relayout(env.Window);
            Click(ButtonByText(game, "保存内存设置"), env.Window);
            env.Window.Content = null;
            Relayout(env.Window);

            var reopened = new SettingsView();
            env.Show(reopened);
            StackPanel game2 = VisibleSettingsTab(reopened, "GamePanel");
            Assert.Equal(1024d, game2.FindControl<Slider>("MaxMemorySlider")!.Value, 0);
            Assert.NotEqual(true, game2.FindControl<ToggleSwitch>("AutomaticMemoryToggle")!.IsChecked);
            Assert.True(game2.FindControl<ToggleSwitch>("TrustVersionJvmToggle")!.IsChecked == true);
            Assert.Equal("1024 MiB", game2.FindControl<TextBlock>("MaxMemoryValue")!.Text);
        });
    }

    [Fact]
    public void Settings_general_and_appearance_choices_persist_after_leaving_page()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            SettingsView view = ShowSettings(env);
            LocalSettings.SuppressPersistence = false;

            view.ShowGeneralTab();
            Relayout(env.Window);
            StackPanel general = VisibleSettingsTab(view, "GeneralPanel");
            ToggleSwitch single = general.FindControl<ToggleSwitch>("SingleInstanceToggle")!;
            ComboBox close = general.FindControl<ComboBox>("CloseActionCombo")!;
            bool oldSingle = LocalSettings.Current.SingleInstance;
            single.IsChecked = !oldSingle;
            Relayout(env.Window);
            Assert.Equal(!oldSingle, LocalSettings.Current.SingleInstance);
            close.SelectedIndex = 2;
            Relayout(env.Window);
            Assert.Equal("ask", LocalSettings.Current.CloseAction);

            view.ShowAppearanceTab();
            Relayout(env.Window);
            StackPanel appearance = VisibleSettingsTab(view, "AppearancePanel");
            ToggleSwitch glow = appearance.FindControl<ToggleSwitch>("GlowToggle")!;
            ToggleSwitch blur = appearance.FindControl<ToggleSwitch>("PanelBlurToggle")!;
            Slider columns = appearance.FindControl<Slider>("HomeGridColumnsSlider")!;
            TextBlock columnsValue = appearance.FindControl<TextBlock>("HomeGridColumnsValue")!;
            ToggleSwitch merged = appearance.FindControl<ToggleSwitch>("StartBarMergedToggle")!;
            ToggleSwitch autoHide = appearance.FindControl<ToggleSwitch>("StartBarAutoHideToggle")!;
            ComboBox style = appearance.FindControl<ComboBox>("StartBarStyleCombo")!;
            ComboBox placement = appearance.FindControl<ComboBox>("StartBarPlacementCombo")!;
            Border islandFillRow = appearance.FindControl<Border>("StartBarIslandFillRow")!;

            bool oldGlow = LocalSettings.Current.ControlGlow;
            glow.IsChecked = !oldGlow;
            Relayout(env.Window);
            Assert.Equal(!oldGlow, LocalSettings.Current.ControlGlow);
            bool oldBlur = LocalSettings.Current.PanelBlur;
            blur.IsChecked = !oldBlur;
            Relayout(env.Window);
            Assert.Equal(!oldBlur, LocalSettings.Current.PanelBlur);

            columns.Value = 12;
            Relayout(env.Window);
            Assert.Equal(12, LocalSettings.Current.HomeGridColumns);
            Assert.Equal("12", columnsValue.Text);

            // 二合一会关掉位置 / 自动隐藏 / 样式 / 铺满边缘。
            merged.IsChecked = true;
            Relayout(env.Window);
            Assert.True(LocalSettings.Current.StartBarMerged);
            Assert.False(placement.IsEnabled);
            Assert.False(autoHide.IsEnabled);
            Assert.False(style.IsEnabled);
            Assert.False(islandFillRow.IsVisible);
            merged.IsChecked = false;
            Relayout(env.Window);
            Assert.False(LocalSettings.Current.StartBarMerged);

            style.SelectedIndex = 1;
            Relayout(env.Window);
            Assert.Equal("island", LocalSettings.Current.StartBarStyle);
            Assert.True(islandFillRow.IsVisible);
            placement.SelectedIndex = 2;
            Relayout(env.Window);
            Assert.Equal("right", LocalSettings.Current.StartBarPlacement);

            // 离开设置页 → DeactivatePage 落盘 → 重新 Load 读回。
            env.Window.Content = null;
            Relayout(env.Window);
            LocalSettings.Load();
            Assert.Equal(!oldSingle, LocalSettings.Current.SingleInstance);
            Assert.Equal("ask", LocalSettings.Current.CloseAction);
            Assert.Equal(!oldGlow, LocalSettings.Current.ControlGlow);
            Assert.Equal(!oldBlur, LocalSettings.Current.PanelBlur);
            Assert.Equal(12, LocalSettings.Current.HomeGridColumns);
            Assert.Equal("island", LocalSettings.Current.StartBarStyle);
            Assert.Equal("right", LocalSettings.Current.StartBarPlacement);
            Assert.False(LocalSettings.Current.StartBarMerged);
        });
    }

    // ── Download：侧栏 8 个分栏切换、扩展仓库添加/去重/移除 ───────────────────────────
    [Fact]
    public void Download_tabs_switch_persists_choice_and_lazily_builds_resource_tabs()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            DownloadTaskService.ResetForTests();
            LocalSettings.Current.DownloadActiveTab = "minecraft";
            var view = new DownloadView();
            env.Show(view);
            var side = view.FindControl<NekoSideView>("SideTabs")!;
            Assert.Same(view.FindControl<NekoSideViewItem>("TabMinecraft"), side.SelectedItem);
            Assert.True(view.FindControl<Grid>("MinecraftPanel")!.IsVisible);

            side.SelectedItem = view.FindControl<NekoSideViewItem>("TabTasks");
            Relayout(env.Window);
            Assert.Equal("tasks", LocalSettings.Current.DownloadActiveTab);
            Assert.True(view.FindControl<ScrollViewer>("TasksPanel")!.IsVisible);
            env.ClearToasts();
            Click(ButtonByText(view, "清理已完成"), env.Window);
            WaitFor(() => env.Toasts.Count > 0, env.Window, 2000);
            Assert.Contains(env.Toasts, t => t.Contains("已完成的任务") || t.Contains("已清理"));

            side.SelectedItem = view.FindControl<NekoSideViewItem>("TabExtension");
            Relayout(env.Window);
            Assert.Equal("extension", LocalSettings.Current.DownloadActiveTab);
            Assert.True(view.FindControl<ScrollViewer>("ExtensionPanel")!.IsVisible);

            // 资源分栏首次进入才实例化；再离开后仍保留同一棵搜索树。
            Assert.Empty(view.FindControl<Grid>("ModPanel")!.Children);
            side.SelectedItem = view.FindControl<NekoSideViewItem>("TabMod");
            Relayout(env.Window);
            Assert.Equal("mod", LocalSettings.Current.DownloadActiveTab);
            Assert.Single(view.FindControl<Grid>("ModPanel")!.Children);
            side.SelectedItem = view.FindControl<NekoSideViewItem>("TabMinecraft");
            Relayout(env.Window);
            Assert.Equal("minecraft", LocalSettings.Current.DownloadActiveTab);
            Assert.Same(view.FindControl<NekoSideViewItem>("TabMinecraft"), side.SelectedItem);
        });
    }

    [Fact]
    public void Download_extension_repo_add_dedupe_and_remove_roundtrip()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            DownloadTaskService.ResetForTests();
            LocalSettings.Current.PluginRepos.Clear();
            LocalSettings.Current.DownloadActiveTab = "extension";
            var view = new DownloadView();
            env.Show(view);
            TextBox box = view.FindControl<TextBox>("ExtensionRepoBox")!;
            StackPanel repoList = view.FindControl<StackPanel>("ExtensionRepoList")!;
            StackPanel entries = view.FindControl<StackPanel>("ExtensionEntryList")!;
            view.FindControl<NekoTabControl>("ExtensionSubTabs")!.SelectedIndex = 1;
            Relayout(env.Window);
            Assert.True(view.FindControl<Grid>("ExtensionSourcesView")!.IsVisible);
            WaitFor(() => UiText.Of(entries).Contains("暂无插件源"), env.Window);

            box.Text = "not a repo";
            Click(ButtonByText(view, "添加仓库"), env.Window);
            WaitFor(() => env.Toasts.Any(t => t.Contains("无法识别的仓库地址")), env.Window, 2000);
            Assert.Empty(LocalSettings.Current.PluginRepos);

            box.Text = "https://github.com/octocat/Hello-World";
            Click(ButtonByText(view, "添加仓库"), env.Window);
            WaitFor(() => LocalSettings.Current.PluginRepos.Contains("https://github.com/octocat/Hello-World"), env.Window);
            Assert.Equal(string.Empty, box.Text);
            Assert.Single(repoList.Children);
            Assert.Contains("octocat/Hello-World", UiText.Of(repoList));

            env.ClearToasts();
            box.Text = "github.com/octocat/Hello-World";
            Click(ButtonByText(view, "添加仓库"), env.Window);
            WaitFor(() => env.Toasts.Any(t => t.Contains("这个仓库已经添加过了")), env.Window, 2000);
            Assert.Single(LocalSettings.Current.PluginRepos);

            Click(ButtonByText(repoList, "移除"), env.Window);
            WaitFor(() => LocalSettings.Current.PluginRepos.Count == 0, env.Window);
            Assert.Empty(repoList.Children);
            WaitFor(() => UiText.Of(entries).Contains("暂无插件源"), env.Window);
        });
    }

    [Fact]
    public void Download_plugin_store_list_detail_and_source_customization()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            DownloadTaskService.ResetForTests();
            const string repoUrl = "https://github.com/owner/plugin-pack";
            LocalSettings.Current.PluginRepos.Clear();
            LocalSettings.Current.PluginRepos.Add(repoUrl);
            LocalSettings.Current.PluginSourceCustoms.Clear();
            LocalSettings.Current.DownloadActiveTab = "extension";

            PluginSourceResult source = PluginStore.TryBuildIndexResult(
                """
                {
                  "schemaVersion": 1,
                  "name": "我的插件合集",
                  "description": "仓库自带的源简介",
                  "plugins": [
                    {
                      "id": "com.example.clock",
                      "name": "桌面时钟",
                      "version": "1.2.0",
                      "author": "clock-author",
                      "description": "一个漂亮的桌面时钟",
                      "downloadUrl": "https://github.com/owner/plugin-pack/releases/download/plugins-latest/clock.nekoex",
                      "tags": ["widget"]
                    },
                    {
                      "id": "com.example.weather",
                      "name": "天气助手",
                      "version": "2.0.0",
                      "downloadUrl": "https://github.com/owner/plugin-pack/releases/download/plugins-latest/weather.nekoex"
                    }
                  ]
                }
                """,
                repoUrl, new PluginRepoRef(PluginRepoHost.GitHub, "owner", "plugin-pack"), "main", repoUrl)!;

            try
            {
                var view = new DownloadView();
                env.Show(view);
                view.SetExtensionSourcesForTests(new[] { source });
                Relayout(env.Window);

                NekoTabControl subTabs = view.FindControl<NekoTabControl>("ExtensionSubTabs")!;
                StackPanel entries = view.FindControl<StackPanel>("ExtensionEntryList")!;
                StackPanel repoList = view.FindControl<StackPanel>("ExtensionRepoList")!;

                // 默认在「安装」标签页：列表与资源下载一致，每项展示来源。
                Assert.Equal(0, subTabs.SelectedIndex);
                Assert.True(view.FindControl<Grid>("ExtensionInstallView")!.IsVisible);
                Assert.Equal(2, entries.Children.Count);
                Assert.Contains("我的插件合集", UiText.Of(entries));
                Assert.Contains("桌面时钟", UiText.Of(entries));

                // 切到「插件镜像源」设置页：自定义显示名称、图片、简介。
                subTabs.SelectedIndex = 1;
                Relayout(env.Window);
                Assert.True(view.FindControl<Grid>("ExtensionSourcesView")!.IsVisible);
                Assert.False(view.FindControl<Grid>("ExtensionInstallView")!.IsVisible);

                view.ApplySourceCustomization(repoUrl, "精选工具镜像",
                    "https://raw.githubusercontent.com/owner/plugin-pack/main/banner.png", "专门收录实用小组件");
                Assert.Single(LocalSettings.Current.PluginSourceCustoms);
                Assert.Contains("精选工具镜像", UiText.Of(repoList));
                Assert.Contains("专门收录实用小组件", UiText.Of(repoList));

                // 回到安装页：列表项来源标签同步使用自定义名称。
                subTabs.SelectedIndex = 0;
                Relayout(env.Window);
                Assert.Contains("精选工具镜像", UiText.Of(entries));

                // 点击条目的「详情」进入与 Mod 共用的详情页，展示插件信息与来源简介。
                Button detailButton = Buttons(entries).First(b =>
                    (UiText.Of(b) ?? string.Empty).Contains("详情", StringComparison.Ordinal));
                Click(detailButton, env.Window);
                Relayout(env.Window);
                Assert.True(view.FindControl<Grid>("DownloadDetailPage")!.IsVisible);
                Assert.True(view.FindControl<Control>("ExtensionDetailPanel")!.IsVisible);
                Assert.Equal("桌面时钟", view.FindControl<TextBlock>("ExtensionDetailTitleText")!.Text);
                Assert.Equal("com.example.clock", view.FindControl<TextBlock>("ExtensionDetailIdValue")!.Text);
                Assert.Equal("精选工具镜像", view.FindControl<TextBlock>("ExtensionDetailSourceName")!.Text);
                Assert.Equal("专门收录实用小组件", view.FindControl<TextBlock>("ExtensionDetailSourceDesc")!.Text);

                Click(view.FindControl<Button>("DetailPageBackButton")!, env.Window);
                Relayout(env.Window);
                Assert.False(view.FindControl<Grid>("DownloadDetailPage")!.IsVisible);

                // 搜索过滤仍然生效。
                TextBox search = view.FindControl<TextBox>("ExtensionSearchBox")!;
                search.Text = "天气";
                Relayout(env.Window);
                Assert.Single(entries.Children);
                Assert.Contains("天气助手", UiText.Of(entries));
            }
            finally
            {
                LocalSettings.Current.PluginRepos.Clear();
                LocalSettings.Current.PluginSourceCustoms.Clear();
            }
        });
    }

    [Fact]
    public void Instances_search_select_and_launch_settings_save_reset_roundtrip()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            using var folders = new InstancesPageFixture.MinecraftFolders();
            InstanceCatalog.ClearCaches();
            LocalSettings.Current.SelectedInstanceId = "one";
            LocalSettings.Current.InstancesActiveTab = 0;

            var view = new InstancesView();
            env.Show(view);
            InstancesPageFixture.PumpUntilReady(view);
            Relayout(env.Window);

            var list = view.FindControl<ListBox>("InstanceList")!;
            var search = view.FindControl<TextBox>("InstanceSearchBox")!;
            var count = view.FindControl<TextBlock>("InstanceCountText")!;
            var empty = view.FindControl<TextBlock>("InstanceEmptyHint")!;
            // 实例列表只扫描主目录；额外登记目录用于内容页扫描（InstanceCatalog.ResolveGameDirectories）。
            WaitFor(() => count.Text == "1 / 1" && list.ItemCount == 1, env.Window);

            search.Text = "on";
            Relayout(env.Window);
            WaitFor(() => list.ItemCount == 1 && count.Text == "1 / 1" && !empty.IsVisible, env.Window);
            Assert.Equal("one", list.Items.OfType<InstanceInfo>().Single().Id);

            search.Text = "qa-no-such-instance";
            Relayout(env.Window);
            WaitFor(() => list.ItemCount == 0 && count.Text == "0 / 1" && empty.IsVisible, env.Window);
            Assert.Null(list.SelectedItem);

            search.Text = string.Empty;
            Relayout(env.Window);
            WaitFor(() => list.ItemCount == 1 && count.Text == "1 / 1", env.Window);

            InstanceInfo one = list.Items.OfType<InstanceInfo>().Single(i => i.Id == "one");
            list.SelectedItem = one;
            WaitFor(() => view.FindControl<TextBlock>("DetailName")!.Text == one.Name, env.Window);
            Assert.Equal("one", LocalSettings.Current.SelectedInstanceId);

            var tabs = view.FindControl<NekoTabControl>("DetailTabs")!;
            tabs.SelectedIndex = 1;
            var panel = view.FindControl<StackPanel>("LaunchSettingsPanel")!;
            WaitFor(() => panel.IsVisible, env.Window);
            Assert.Equal(1, LocalSettings.Current.InstancesActiveTab);

            var mode = view.FindControl<ComboBox>("InstanceMemoryMode")!;
            var slider = view.FindControl<Slider>("MemorySlider")!;
            mode.SelectedIndex = 2;
            Relayout(env.Window);
            Assert.True(slider.IsEnabled);
            slider.Value = Math.Min(3072, slider.Maximum);
            Relayout(env.Window);
            int expected = (int)Math.Round(slider.Value);

            Click(ButtonByText(panel, "保存设置"), env.Window);
            WaitFor(() => env.Toasts.Any(t => t.Contains("已保存")), env.Window, 2000);
            var saved = YamlRead.LoadInstanceJavaConfig(Path.Combine(folders.Primary, "versions", "one"));
            Assert.Equal(expected, saved.MaxMemoryMB);
            Assert.False(saved.AutomaticMemory);

            env.ClearToasts();
            Click(ButtonByText(panel, "重置"), env.Window);
            WaitFor(() => env.Toasts.Any(t => t.Contains("已恢复默认启动设置")), env.Window, 2000);
            Assert.Equal(0, mode.SelectedIndex);
            Assert.False(slider.IsEnabled);

            env.ClearToasts();
            Click(ButtonByText(panel, "保存设置"), env.Window);
            WaitFor(() => env.Toasts.Any(t => t.Contains("已保存")), env.Window, 2000);
            var reset = YamlRead.LoadInstanceJavaConfig(Path.Combine(folders.Primary, "versions", "one"));
            Assert.Null(reset.AutomaticMemory);
            Assert.Equal(0, reset.MaxMemoryMB);
        });
    }

    [Fact]
    public void Music_search_sort_modes_and_playlist_roundtrip()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var settings = MusicService.Instance.Settings;
            var oldFolders = settings.Folders.ToList();
            var oldPlaylists = settings.Playlists.ToList();
            int oldVolume = settings.Volume;
            bool oldMuted = settings.Muted;
            string oldPlayMode = settings.PlayMode;
            try
            {
                string musicDir = Path.Combine(env.Root, "music-library");
                Directory.CreateDirectory(musicDir);
                File.WriteAllText(Path.Combine(musicDir, "alpha.mp3"), "qa");
                File.WriteAllText(Path.Combine(musicDir, "beta.flac"), "qa");
                File.WriteAllText(Path.Combine(musicDir, "zeta.ogg"), "qa");
                settings.Folders = new List<string> { musicDir };
                settings.Playlists = new List<MusicPlaylist>();
                settings.Volume = 55;
                settings.Muted = false;
                settings.PlayMode = MusicPlayMode.Sequential;
                LocalSettings.Current.MusicSource = "local";
                LocalSettings.Current.MusicActivePlaylistId = string.Empty;
                LocalSettings.Current.MusicSortOrder = "title";

                var view = new MusicView();
                env.Show(view);
                var trackList = view.FindControl<ListBox>("TrackList")!;
                WaitFor(() => trackList.ItemCount == 3, env.Window, 8000);

                var search = view.FindControl<TextBox>("SearchBox")!;
                search.Text = "bet";
                Relayout(env.Window);
                WaitFor(() => trackList.ItemCount == 1, env.Window, 2000);
                Assert.Equal("beta", trackList.Items.OfType<MusicItem>().Single().Title);
                Assert.Equal("1 首歌曲", view.FindControl<TextBlock>("TrackCountText")!.Text);
                search.Text = string.Empty;
                Relayout(env.Window);
                WaitFor(() => trackList.ItemCount == 3, env.Window, 2000);

                var sort = view.FindControl<ComboBox>("SortCombo")!;
                sort.SelectedIndex = 1;
                Relayout(env.Window);
                Assert.Equal("duration", LocalSettings.Current.MusicSortOrder);
                sort.SelectedIndex = 0;
                Relayout(env.Window);
                Assert.Equal("title", LocalSettings.Current.MusicSortOrder);

                settings.PlayMode = MusicPlayMode.Sequential;
                Click(view.FindControl<Button>("ModeButton")!, env.Window);
                Assert.Equal(MusicPlayMode.LoopAll, settings.PlayMode);
                bool wasMuted = settings.Muted;
                Click(view.FindControl<Button>("MuteButton")!, env.Window);
                Assert.Equal(!wasMuted, settings.Muted);

                var nav = view.FindControl<NekoSideView>("MusicNav")!;
                var localRail = view.FindControl<NekoSideViewItem>("RailLocal")!;
                var playlistRail = view.FindControl<NekoSideViewItem>("RailPlaylists")!;
                nav.SelectedItem = playlistRail;
                Relayout(env.Window);
                var playlistBar = view.FindControl<Grid>("PlaylistBar")!;
                var listEmpty = view.FindControl<TextBlock>("ListEmpty")!;
                var nameBox = view.FindControl<TextBox>("PlaylistNameBox")!;
                WaitFor(() => playlistBar.IsVisible && listEmpty.IsVisible, env.Window, 2000);
                Assert.Contains("还没有歌单", listEmpty.Text ?? string.Empty);

                Click(ButtonByText(playlistBar, "新建"), env.Window);
                WaitFor(() => env.Toasts.Any(t => t.Contains("请先输入歌单名称")), env.Window, 2000);
                nameBox.Text = "QA 歌单";
                Click(ButtonByText(playlistBar, "新建"), env.Window);
                WaitFor(() => settings.Playlists.Any(p => p.Name == "QA 歌单"), env.Window, 2000);
                Assert.Contains(env.Toasts, t => t.Contains("已创建歌单「QA 歌单」"));

                nav.SelectedItem = localRail;
                Relayout(env.Window);
                WaitFor(() => trackList.ItemCount == 3 && trackList.IsEffectivelyVisible, env.Window, 2000);
                Click(MusicPlaylistAction(trackList, "alpha"), env.Window);
                WaitFor(() => settings.Playlists.Single(p => p.Name == "QA 歌单").Tracks.Any(t => t.Title == "alpha"), env.Window, 2000);
                Assert.Contains(env.Toasts, t => t.Contains("已加入歌单「alpha」"));

                nav.SelectedItem = playlistRail;
                Relayout(env.Window);
                var listTracks = view.FindControl<ListBox>("ListTracks")!;
                WaitFor(() => listTracks.ItemCount == 1, env.Window, 2000);
                Assert.Contains("alpha", UiText.Of(listTracks));
                Click(MusicPlaylistAction(listTracks, "alpha"), env.Window);
                WaitFor(() => listTracks.ItemCount == 0, env.Window, 2000);
                Assert.Contains(env.Toasts, t => t.Contains("已从歌单移除「alpha」"));

                nameBox.Text = "QA 歌单 2";
                Click(ButtonByText(playlistBar, "重命名"), env.Window);
                WaitFor(() => settings.Playlists.Any(p => p.Name == "QA 歌单 2"), env.Window, 2000);
                Assert.Contains(env.Toasts, t => t.Contains("已重命名为「QA 歌单 2」"));
                Assert.Equal("QA 歌单 2", view.FindControl<TextBlock>("ListTitleText")!.Text);

                Click(ButtonByText(playlistBar, "删除"), env.Window);
                WaitFor(() => settings.Playlists.Count == 0, env.Window, 2000);
                Assert.Contains(env.Toasts, t => t.Contains("已删除歌单「QA 歌单 2」"));
                WaitFor(() => listEmpty.IsVisible, env.Window, 2000);
            }
            finally
            {
                settings.Folders = oldFolders;
                settings.Playlists = oldPlaylists;
                settings.Volume = oldVolume;
                settings.Muted = oldMuted;
                settings.PlayMode = oldPlayMode;
            }
        });
    }

    [Fact]
    public void Servers_empty_state_and_create_dialog_validates_eula_version_then_cancels()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            string oldRoot = ServerManage.ServerRootDirectory;
            string serverRoot = Path.Combine(env.Root, "mc-servers");
            ServerManage.ServerRootDirectory = serverRoot;
            try
            {
                LocalSettings.Current.ServersSourceTab = "local";
                LocalSettings.Current.ServersSelectedId = string.Empty;
                LocalSettings.Current.ServersDetailTab = "overview";
                var view = new ServersView();
                env.Show(view);
                var emptyHint = view.FindControl<StackPanel>("ListEmptyHint")!;
                WaitFor(() => emptyHint.IsVisible, env.Window, 8000);
                Assert.Equal("0 / 0", view.FindControl<TextBlock>("CountText")!.Text);
                Assert.Equal("暂无服务器", view.FindControl<TextBlock>("ListEmptyTitle")!.Text);
                // 空态只留标题与新建入口：不再重复一句「新建一台服务器，和好友一起开玩吧」。
                Assert.Equal(string.Empty, view.FindControl<TextBlock>("ListEmptyText")!.Text);
                Button emptyAction = view.FindControl<Button>("ListEmptyActionButton")!;
                Assert.True(emptyAction.IsVisible);
                Assert.True(emptyAction.IsEnabled);
                Assert.True(view.FindControl<StackPanel>("DetailEmpty")!.IsVisible);
                Assert.False(view.FindControl<Grid>("DetailContent")!.IsVisible);

                Click(view.FindControl<Button>("CreateServerButton")!, env.Window);
                WaitFor(() => env.Dialogs.Count == 1, env.Window, 3000);
                Assert.Equal("新建服务器", env.Dialogs[0].Title);
                ServerCreateDialog? dialog = null;
                WaitFor(() => (dialog = env.DialogHost.GetVisualDescendants().OfType<ServerCreateDialog>().FirstOrDefault()) is not null, env.Window, 3000);
                Assert.NotNull(dialog);
                var status = dialog!.FindControl<TextBlock>("StatusText")!;
                Click(dialog.FindControl<Button>("CreateButton")!, env.Window);
                WaitFor(() => (status.Text ?? string.Empty).Contains("EULA"), env.Window, 2000);

                dialog.FindControl<ListBox>("VersionList")!.SelectedItem = null;
                dialog.FindControl<CheckBox>("EulaCheck")!.IsChecked = true;
                Click(dialog.FindControl<Button>("CreateButton")!, env.Window);
                WaitFor(() => (status.Text ?? string.Empty).Contains("请选择一个 Minecraft 版本"), env.Window, 2000);

                Click(dialog.FindControl<Button>("CancelButton")!, env.Window);
                WaitFor(() => !env.DialogHost.GetVisualDescendants().OfType<ServerCreateDialog>().Any(), env.Window, 2000);
                Assert.True(!Directory.Exists(serverRoot) || !Directory.EnumerateDirectories(serverRoot).Any());
            }
            finally
            {
                ServerManage.ServerRootDirectory = oldRoot;
            }
        });
    }

    [Fact]
    public void Plugins_empty_state_search_reload_and_rollback_feedback()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            PluginManager.Rescan();
            LocalSettings.Current.PluginsSelectedId = string.Empty;
            var view = new PluginsView();
            env.Show(view);
            var count = view.FindControl<TextBlock>("PluginCountText")!;
            var emptyText = view.FindControl<TextBlock>("EmptyText")!;
            WaitFor(() => count.Text == "0 个插件" && emptyText.IsVisible, env.Window, 3000);
            Assert.Equal("暂无插件", emptyText.Text);
            Assert.True(view.FindControl<TextBlock>("InfoEmpty")!.IsVisible);
            Assert.False(view.FindControl<NekoTabControl>("InfoDetail")!.IsVisible);

            view.FindControl<TextBox>("PluginSearch")!.Text = "abc";
            Relayout(env.Window);
            Assert.Equal("0 个插件", count.Text);
            Assert.Equal("暂无插件", emptyText.Text);
            view.FindControl<TextBox>("PluginSearch")!.Text = string.Empty;
            Relayout(env.Window);

            Button reload = Buttons(view).First(b => HasTip(b, "重载插件"));
            Click(reload, env.Window);
            WaitFor(() => env.Toasts.Any(t => t.Contains("插件已重新加载")), env.Window, 2000);

            env.ClearToasts();
            Click(ButtonByText(view, "回滚启动器"), env.Window);
            WaitFor(() => env.Toasts.Any(t => t.Contains("还没有可回滚的快照。")), env.Window, 2000);
        });
    }

    private static Button MusicPlaylistAction(ListBox list, string title) =>
        list.GetVisualDescendants().OfType<Button>().Last(b =>
            b is not ToggleButton && b.DataContext is MusicItem item && item.Title == title);
}
