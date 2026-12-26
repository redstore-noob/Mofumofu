using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Download.Minecraft;
using MofuCore.Log;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.ViewModels;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 页面功能实测 QA（工具与辅助页面）：渐变文字工作室的色标/格式/导入/字素计数交互，
/// 新建服务器对话框的校验与版本筛选，首次启动向导的全流程与错误提示，关于页的版本信息与开发者模式彩蛋。
/// 用 HeadlessUi 构建真实页面并直接驱动控件的点击、输入与选择事件，不走只读代码路径。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class PageFeatureAuditToolsTests
{
    private sealed class Env : IDisposable
    {
        public readonly string Root = Path.Combine(AppContext.BaseDirectory, "test-data", "tools-audit-" + Guid.NewGuid().ToString("N"));

        private readonly string _oldDataRoot = YamlRead.DataRoot;
        private readonly bool _oldSuppress = LocalSettings.SuppressPersistence;
        private readonly bool _oldAnimations = UiAnimations.Enabled;
        private readonly string _oldTheme = LocalSettings.Current.Theme;
        private readonly string _oldUiStyle = LocalSettings.Current.UiStyle;
        private readonly string _oldLanguage = LocalSettings.Current.Language;
        private readonly string _oldAccent = LocalSettings.Current.AccentColor;
        private readonly bool _oldAccentFollow = LocalSettings.Current.AccentFollowBackground;
        private readonly bool _oldPanelBlur = LocalSettings.Current.PanelBlur;
        private readonly int _oldParallel = LocalSettings.Current.ParallelDownloads;
        private readonly bool _oldAutoDeps = LocalSettings.Current.AutoInstallDependencies;
        private readonly string _oldCloseAction = LocalSettings.Current.CloseAction;
        private readonly bool _oldOobeCompleted = LocalSettings.Current.OobeCompleted;
        private readonly string _oldSelectedAccount = LocalSettings.Current.SelectedAccountName;
        private readonly bool _oldDebug = LocalSettings.Current.DebugModeEnabled;
        private readonly bool _oldHardwarePreset = LocalSettings.Current.HardwarePresetApplied;
        private readonly string _oldDownloadSource = LocalSettings.Current.DownloadSource;
        private readonly string _oldFallback = LocalSettings.Current.DownloadFallbackSource;
        private readonly string _oldCustomName = LocalSettings.Current.CustomDownloadSourceName;
        private readonly string _oldCustomUrl = LocalSettings.Current.CustomDownloadSourceUrl;
        private readonly List<string> _oldRecentAccents = new(LocalSettings.Current.RecentAccentColors);
        private readonly int _oldCoreParallel = DownloadSettings.ParallelDownloads;
        private readonly int _oldSettingsTab = LocalSettings.Current.SettingsActiveTab;
        private readonly bool _oldSkipSplash = LocalSettings.Current.SkipSplash;
        private readonly bool _oldPerfDiagnostics = LocalSettings.Current.PerfDiagnostics;
        private readonly string _oldLogRoot = LogWrite.DataRoot;

        public Env()
        {
            Directory.CreateDirectory(Root);
            YamlRead.DataRoot = Root;
            LogWrite.DataRoot = Root;
            LocalSettings.SuppressPersistence = true;
            UiAnimations.Enabled = false;

            LocalSettings.Current.Theme = "dark";
            LocalSettings.Current.UiStyle = "neko";
            LocalSettings.Current.AccentColor = "klein";
            LocalSettings.Current.AccentFollowBackground = false;
            LocalSettings.Current.PanelBlur = true;
            LocalSettings.Current.ParallelDownloads = 32;
            LocalSettings.Current.AutoInstallDependencies = true;
            LocalSettings.Current.CloseAction = "exit";
            LocalSettings.Current.OobeCompleted = false;
            LocalSettings.Current.SelectedAccountName = string.Empty;
            LocalSettings.Current.DebugModeEnabled = false;
            LocalSettings.Current.HardwarePresetApplied = true;
            LocalSettings.Current.DownloadSource = DownloadSourceSettings.Official;
            LocalSettings.Current.DownloadFallbackSource = DownloadSourceSettings.Official;
            LocalSettings.Current.CustomDownloadSourceName = "自定义源";
            LocalSettings.Current.CustomDownloadSourceUrl = "";
            LocalSettings.Current.RecentAccentColors = new List<string>();
            LocalSettings.Current.SettingsActiveTab = 1;
            LocalSettings.Current.SkipSplash = false;
            LocalSettings.Current.PerfDiagnostics = false;
            DownloadSettings.ParallelDownloads = 32;

            ThemeManager.Apply("dark", "klein");
            L.Initialize();
            L.SetLanguage("zh-CN");
            DownloadSourceSettings.Apply(LocalSettings.Current);
        }

        public void Dispose()
        {
            LocalSettings.Current.Theme = _oldTheme;
            LocalSettings.Current.UiStyle = _oldUiStyle;
            LocalSettings.Current.AccentColor = _oldAccent;
            LocalSettings.Current.AccentFollowBackground = _oldAccentFollow;
            LocalSettings.Current.PanelBlur = _oldPanelBlur;
            LocalSettings.Current.ParallelDownloads = _oldParallel;
            LocalSettings.Current.AutoInstallDependencies = _oldAutoDeps;
            LocalSettings.Current.CloseAction = _oldCloseAction;
            LocalSettings.Current.OobeCompleted = _oldOobeCompleted;
            LocalSettings.Current.SelectedAccountName = _oldSelectedAccount;
            LocalSettings.Current.DebugModeEnabled = _oldDebug;
            LocalSettings.Current.HardwarePresetApplied = _oldHardwarePreset;
            LocalSettings.Current.DownloadSource = _oldDownloadSource;
            LocalSettings.Current.DownloadFallbackSource = _oldFallback;
            LocalSettings.Current.CustomDownloadSourceName = _oldCustomName;
            LocalSettings.Current.CustomDownloadSourceUrl = _oldCustomUrl;
            LocalSettings.Current.RecentAccentColors = _oldRecentAccents;
            LocalSettings.Current.SettingsActiveTab = _oldSettingsTab;
            LocalSettings.Current.SkipSplash = _oldSkipSplash;
            LocalSettings.Current.PerfDiagnostics = _oldPerfDiagnostics;
            LogWrite.DataRoot = _oldLogRoot;
            DownloadSettings.ParallelDownloads = _oldCoreParallel;

            L.Initialize();
            L.SetLanguage(_oldLanguage);
            ThemeManager.Apply(_oldTheme, _oldAccent);
            DownloadSourceSettings.Apply(LocalSettings.Current);
            UiAnimations.Enabled = _oldAnimations;
            YamlRead.DataRoot = _oldDataRoot;
            LocalSettings.SuppressPersistence = _oldSuppress;
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void Relayout(Window window, double width, double height)
    {
        window.Width = width;
        window.Height = height;
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        Dispatcher.UIThread.RunJobs();
    }

    private static Window Host(Control page, double width = 1400, double height = 900)
    {
        var window = new Window { Width = width, Height = height, Content = page };
        window.Show();
        Relayout(window, width, height);
        return window;
    }

    private static T Named<T>(Visual root, string name) where T : Control
    {
        T? control = root.GetVisualDescendants().OfType<T>().FirstOrDefault(item => item.Name == name);
        if (control is null && root is Control owner) control = owner.FindControl<T>(name);
        Assert.NotNull(control);
        return control!;
    }

    private static T Field<T>(object target, string name)
    {
        FieldInfo? field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return (T)field!.GetValue(target)!;
    }

    private static void Click(Control control)
    {
        // 绑定 Command 的按钮由命令执行（RaiseEvent 只触发 Click 事件，不会走 Button.OnClick 的命令分发）。
        if (control is Button { Command: { } command } button)
        {
            if (command.CanExecute(button.CommandParameter))
            {
                command.Execute(button.CommandParameter);
            }
        }
        else
        {
            control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static Button ButtonWithText(Visual root, string text)
    {
        Button? button = root.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => ((b.Content as string) ?? UiText.Of(b)).Contains(text, StringComparison.Ordinal));
        Assert.NotNull(button);
        return button!;
    }

    private static List<Button> ButtonsWithTip(Visual root, string tip) =>
        root.GetVisualDescendants().OfType<Button>()
            .Where(b => ToolTip.GetTip(b) as string == tip)
            .ToList();

    private static CheckBox CheckBoxWithContent(Visual root, string text)
    {
        CheckBox? box = root.GetVisualDescendants().OfType<CheckBox>()
            .FirstOrDefault(c => ((c.Content as string) ?? UiText.Of(c)).Contains(text, StringComparison.Ordinal));
        Assert.NotNull(box);
        return box!;
    }

    // ---------- 渐变文字工作室 ----------

    [Fact]
    public void GradientTextPage_FormatsStylesAndSpread_RegenerateLiveOutput()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var page = new GradientTextPage();
            Window window = Host(page);
            try
            {
                var input = Named<TextBox>(page, "GradientInputBox");
                var output = Named<TextBlock>(page, "GradientOutputText");
                var format = Named<ComboBox>(page, "GradientFormatCombo");
                var spread = Named<ComboBox>(page, "GradientSpreadCombo");
                var native = CheckBoxWithContent(page, "gradient");
                var appendReset = CheckBoxWithContent(page, "重置");
                var ignoreWhitespace = CheckBoxWithContent(page, "空格不占色");

                input.Text = "Hi";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("<gradient:#38BDF8:#A855F7:#F472B6>Hi</gradient>", output.Text);
                Assert.True(native.IsChecked == true);
                Assert.True(native.IsEnabled);
                Assert.False(appendReset.IsEnabled);
                Assert.False(ignoreWhitespace.IsEnabled);

                format.SelectedIndex = 1; // §x hex
                Dispatcher.UIThread.RunJobs();
                Assert.StartsWith("§x§3§8§B§D§F§8", output.Text);
                Assert.EndsWith("§r", output.Text);
                Assert.True(appendReset.IsEnabled);
                Assert.False(native.IsEnabled);
                Assert.True(ignoreWhitespace.IsEnabled); // 非原生标签时空白着色开关可用

                format.SelectedIndex = 2; // &x hex
                Dispatcher.UIThread.RunJobs();
                Assert.StartsWith("&x&3&8&B&D&F&8", output.Text);
                Assert.EndsWith("&r", output.Text);

                format.SelectedIndex = 3; // &#RRGGBB
                Dispatcher.UIThread.RunJobs();
                Assert.StartsWith("&#38BDF8", output.Text);

                format.SelectedIndex = 4; // JSON 文本组件
                Dispatcher.UIThread.RunJobs();
                using (JsonDocument json = JsonDocument.Parse(output.Text))
                {
                    Assert.Equal(JsonValueKind.Array, json.RootElement.ValueKind);
                    string[] colors = json.RootElement.EnumerateArray()
                        .Select(c => c.GetProperty("color").GetString() ?? string.Empty).ToArray();
                    // 两个字符只采到首尾两个色标（中段色标未命中），相邻同色会合并。
                    Assert.Equal(new[] { "#38bdf8", "#f472b6" }, colors);
                }

                var bold = Field<ToggleSwitch>(page, "_boldSwitch");
                bold.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                using (JsonDocument json = JsonDocument.Parse(output.Text))
                {
                    Assert.All(json.RootElement.EnumerateArray(),
                        component => Assert.True(component.GetProperty("bold").GetBoolean()));
                }

                // 回到原生 MiniMessage：粗体样式应包在 <gradient> 内层。
                format.SelectedIndex = 0;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("<gradient:#38BDF8:#A855F7:#F472B6><bold>Hi</bold></gradient>", output.Text);

                // 关闭原生态标签 → 逐字 <#hex> 输出。
                native.IsChecked = false;
                Dispatcher.UIThread.RunJobs();
                Assert.DoesNotContain("<gradient", output.Text);
                Assert.StartsWith("<bold><#38BDF8>H", output.Text);

                // 每行独立渐变 + 多行输入：每行都包自己的 gradient 标签。
                native.IsChecked = true;
                input.Text = "AB\nCD";
                spread.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                string[] lines = output.Text.Split('\n');
                Assert.Equal(2, lines.Length);
                Assert.All(lines, line => Assert.StartsWith("<gradient:#38BDF8:#A855F7:#F472B6>", line));
                Assert.All(lines, line => Assert.EndsWith("</gradient>", line));

                // 选择 RGB 插值不应抛异常，仍生成有效输出。
                var colorSpace = Named<ComboBox>(page, "GradientColorSpaceCombo");
                colorSpace.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("<gradient:", output.Text);

                // 复制按钮：无剪贴板时走 Toast 提示而不是崩溃。
                var toasts = new List<string>();
                Action<string> capture = s => toasts.Add(s);
                Shell.ToastRequested += capture;
                try
                {
                    Click(Named<Button>(page, "GradientToolbarCopy"));
                    if (toasts.Count == 0)
                    {
                        // 某些 headless 环境提供剪贴板：确认不会抛出即可。
                        Assert.NotNull(output.Text);
                    }
                }
                finally
                {
                    Shell.ToastRequested -= capture;
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void GradientTextPage_StopEditorSwatchMoveAddRemove_StaysInSyncWithPicker()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var page = new GradientTextPage();
            Window window = Host(page);
            try
            {
                Named<TextBox>(page, "GradientInputBox").Text = "AB";
                Dispatcher.UIThread.RunJobs();

                var swatches = Field<List<Button>>(page, "_stopSwatches");
                var boxes = Field<List<TextBox>>(page, "_stopHexBoxes");
                var card = Field<Border>(page, "_pickerCard");
                var title = Field<TextBlock>(page, "_pickerTitle");
                Assert.Equal(3, boxes.Count);
                Assert.False(card.IsVisible);

                Click(swatches[0]);
                Assert.True(card.IsVisible);
                Assert.Equal(0, Field<int>(page, "_selectedStop"));
                Assert.Contains("色标 1", title.Text);
                Assert.Contains("#38BDF8", title.Text);

                // 下移第一行：色标顺序交换，选中的仍是 #38BDF8，色板标题必须跟着走。
                Click(ButtonsWithTip(page, "下移色标")[0]);
                boxes = Field<List<TextBox>>(page, "_stopHexBoxes");
                swatches = Field<List<Button>>(page, "_stopSwatches");
                Assert.Equal("#A855F7", boxes[0].Text);
                Assert.Equal("#38BDF8", boxes[1].Text);
                Assert.Equal(1, Field<int>(page, "_selectedStop"));
                Assert.True(card.IsVisible);
                Assert.Contains("色标 2", title.Text);
                Assert.Contains("#38BDF8", title.Text);

                // 增 / 删色标：选中新色标，移除后回退到合法索引。
                Click(Named<Button>(page, "GradientAddStopButton"));
                boxes = Field<List<TextBox>>(page, "_stopHexBoxes");
                Assert.Equal(4, boxes.Count);
                Assert.True(card.IsVisible);
                Assert.Contains("色标 4", title.Text);
                Click(ButtonsWithTip(page, "移除")[^1]);
                boxes = Field<List<TextBox>>(page, "_stopHexBoxes");
                Assert.Equal(3, boxes.Count);
                Assert.InRange(Field<int>(page, "_selectedStop"), 0, 2);

                // 编辑十六进制输入：合法值写回输出；非法值不改色标，输入框标红。
                string before = Named<TextBlock>(page, "GradientOutputText").Text!;
                boxes[0].Text = "zzz";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(before, Named<TextBlock>(page, "GradientOutputText").Text);
                boxes[0].Text = "ff0000";
                Dispatcher.UIThread.RunJobs();
                Assert.StartsWith("<gradient:#FF0000:", Named<TextBlock>(page, "GradientOutputText").Text);

                // 随机配色：重掷 3–5 个色标，且应关闭已经失效的色板选中态。
                Click(ButtonWithText(page, "随机配色"));
                boxes = Field<List<TextBox>>(page, "_stopHexBoxes");
                Assert.InRange(boxes.Count, 3, 5);
                Assert.False(card.IsVisible);
                Assert.Equal(-1, Field<int>(page, "_selectedStop"));

                // 反转色标：色标列表首尾对调。
                string first = boxes[0].Text!;
                string last = boxes[^1].Text!;
                Click(ButtonWithText(page, "反转色标"));
                boxes = Field<List<TextBox>>(page, "_stopHexBoxes");
                Assert.Equal(last, boxes[0].Text);
                Assert.Equal(first, boxes[^1].Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void GradientTextPage_ImportPanel_AppliesValidCodeAndKeepsStateOnInvalid()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var page = new GradientTextPage();
            Window window = Host(page);
            var toasts = new List<string>();
            Action<string> capture = s => toasts.Add(s);
            Shell.ToastRequested += capture;
            try
            {
                if (Named<TextBox>(page, "GradientInputBox").Text is not null) { }
                Assert.False(Named<Border>(page, "GradientImportPanel").IsVisible);
                Click(ButtonWithText(page, "解析颜色码"));
                Assert.True(Named<Border>(page, "GradientImportPanel").IsVisible);

                var importBox = Field<TextBox>(page, "_importBox");
                importBox.Text = "&#FF0000A&#00FF00B";
                Click(ButtonWithText(page, "应用解析结果"));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("AB", Named<TextBox>(page, "GradientInputBox").Text);
                Assert.Equal(new[] { "#FF0000", "#00FF00" }, Field<List<string>>(page, "_stops"));
                Assert.Equal(3, Named<ComboBox>(page, "GradientFormatCombo").SelectedIndex);
                Assert.Equal(2, Field<List<TextBox>>(page, "_stopHexBoxes").Count);
                Assert.StartsWith("&#FF0000A&#00FF00B", Named<TextBlock>(page, "GradientOutputText").Text);

                // 无效输入：不改动既有文字与色标，并给出失败提示。
                int before = toasts.Count;
                importBox.Text = "这不是颜色码";
                Click(ButtonWithText(page, "应用解析结果"));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("AB", Named<TextBox>(page, "GradientInputBox").Text);
                Assert.Equal(2, Field<List<string>>(page, "_stops").Count);
                Assert.True(toasts.Count > before);

                // 收起按钮隐藏导入面板。
                Click(ButtonWithText(page, "收起"));
                Assert.False(Named<Border>(page, "GradientImportPanel").IsVisible);
            }
            finally
            {
                Shell.ToastRequested -= capture;
                window.Close();
            }
        });
    }

    [Fact]
    public void GradientTextPage_CharCount_UsesGraphemeClustersLikeTheEngine()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var page = new GradientTextPage();
            Window window = Host(page);
            try
            {
                var input = Named<TextBox>(page, "GradientInputBox");
                input.Text = "😀😀";
                Dispatcher.UIThread.RunJobs();
                string all = UiText.Of(page);
                Assert.Contains("2 字素", all);
                Assert.Contains("可见 2 字", all);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ---------- 新建服务器对话框 ----------

    private static ServerCreateDialog CreateSeededDialog(params string[] versions)
    {
        var viewModel = new ServerCreateViewModel(new FakeServerCreationService(versions));
        viewModel.InitializeAsync().GetAwaiter().GetResult();
        return new ServerCreateDialog(viewModel);
    }

    [Fact]
    public void ServerCreateDialog_ValidatesEulaVersionAndPort_WithoutLeavingTheDialog()
    {
        HeadlessUi.Run(() =>
        {
            var dialog = CreateSeededDialog("1.21.4", "1.21.1", "1.20.4");

            var eula = dialog.FindControl<CheckBox>("EulaCheck")!;
            var list = dialog.FindControl<ListBox>("VersionList")!;
            var port = dialog.FindControl<TextBox>("PortBox")!;
            var status = dialog.FindControl<TextBlock>("StatusText")!;
            var create = dialog.FindControl<Button>("CreateButton")!;
            var count = dialog.FindControl<TextBlock>("VersionCountText")!;

            Assert.Equal("3 个可用版本", count.Text);
            Assert.Equal(3, list.ItemCount);
            Assert.Equal(0, list.SelectedIndex);

            // 未勾选 EULA → 第一条错误。
            Click(create);
            Assert.Contains("EULA", status.Text);

            eula.IsChecked = true;
            list.SelectedIndex = -1;
            Click(create);
            Assert.Contains("请选择", status.Text);

            list.SelectedIndex = 0;
            port.Text = "70000";
            Click(create);
            Assert.Contains("端口", status.Text);

            port.Text = "abc";
            Click(create);
            Assert.Contains("端口", status.Text);

            port.Text = "0";
            Click(create);
            Assert.Contains("端口", status.Text);

            // 填写非法端口期间对话框仍在、未进入创建态。
            Assert.True(create.IsEnabled);
            Assert.False(dialog.FindControl<ProgressBar>("CreateProgress")!.IsVisible);
        });
    }

    [Fact]
    public void ServerCreateDialog_SearchFiltersVersions_KeepsSelectionAndEmptyState()
    {
        HeadlessUi.Run(() =>
        {
            var dialog = CreateSeededDialog("1.21.4", "1.21.1", "1.20.4");
            var search = dialog.FindControl<TextBox>("VersionSearch")!;
            var list = dialog.FindControl<ListBox>("VersionList")!;
            var count = dialog.FindControl<TextBlock>("VersionCountText")!;
            var empty = dialog.FindControl<TextBlock>("VersionEmptyText")!;
            var create = dialog.FindControl<Button>("CreateButton")!;

            list.SelectedIndex = 1; // 1.21.1
            search.Text = "1.21";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, list.ItemCount);
            Assert.Equal("2 个可用版本", count.Text);
            Assert.Equal(1, list.SelectedIndex);
            Assert.False(empty.IsVisible);

            search.Text = "1.21.4";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, list.ItemCount);
            Assert.Equal(0, list.SelectedIndex);

            search.Text = "zzz";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, list.ItemCount);
            Assert.Equal(-1, list.SelectedIndex);
            Assert.True(empty.IsVisible);
            // 无匹配版本时创建按钮仍可点，由点击后的校验依次给出 EULA / 版本提示。
            Assert.True(create.IsEnabled);
            dialog.FindControl<CheckBox>("EulaCheck")!.IsChecked = true;
            Click(create);
            Assert.Contains("请选择", dialog.FindControl<TextBlock>("StatusText")!.Text);

            search.Text = string.Empty;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, list.ItemCount);
            Assert.Equal("3 个可用版本", count.Text);
            Assert.Equal(0, list.SelectedIndex);
            Assert.True(create.IsEnabled);
            Assert.False(empty.IsVisible);

            // 已是当前核心时点同核心卡片不应触发重载（保持版本列表）。
            var coreVanilla = dialog.FindControl<Button>("CoreVanillaButton")!;
            Assert.True(coreVanilla.Classes.Contains("active"));
            Assert.False(dialog.FindControl<Button>("CorePaperButton")!.Classes.Contains("active"));
            Click(coreVanilla);
            Assert.Equal(3, list.ItemCount);
            Assert.True(coreVanilla.Classes.Contains("active"));
        });
    }

    // ---------- 首次启动向导 ----------

    private static readonly string[] OobePanels =
    {
        "WelcomePanel", "AppearancePanel", "PreferencesPanel", "DirectoryPanel",
        "JavaPanel", "AccountPanel", "FinishPanel",
    };

    [Fact]
    public void OobeWizard_DropsTutorialBodiesAndDuplicateHints_KeepsDirectoryGuidance()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var wizard = new OobeWindow { Width = 1100, Height = 760, AnimationsEnabled = false };
            wizard.Show();
            Relayout(wizard, 1100, 760);
            try
            {
                var next = wizard.FindControl<Button>("NextButton")!;
                var body = wizard.FindControl<TextBlock>("StepBody")!;
                var title = wizard.FindControl<TextBlock>("StepTitle")!;

                // 欢迎页：标题与语言选择保留，教程式正文与「之后都能在设置里改」不再出现。
                Assert.False(body.IsVisible);
                Assert.Contains("欢迎使用 Mofumofu Launcher", title.Text);
                string welcomeText = UiText.Of(wizard);
                Assert.Contains("界面语言", welcomeText);
                Assert.DoesNotContain("剩下的几步很快就能走完", welcomeText);
                Assert.DoesNotContain("之后都能", welcomeText);

                // 外观页：控件自解释，不再有「边调边看效果」的旁白。
                Click(next);
                Assert.False(body.IsVisible);
                Assert.Equal("个性化外观", title.Text);
                Assert.DoesNotContain("边调边看效果", UiText.Of(wizard));
                Assert.NotNull(wizard.FindControl<Button>("UiStyleNekoButton"));
                Assert.NotNull(wizard.FindControl<Button>("ThemeDarkButton"));

                // 偏好页：不再重复「这些选项之后都能在设置里修改」。
                Click(next);
                Assert.False(body.IsVisible);
                Assert.Equal("启动与下载偏好", title.Text);
                Assert.DoesNotContain("之后都能在「设置」里修改", UiText.Of(wizard));
                Assert.NotNull(wizard.FindControl<ComboBox>("DownloadSourceCombo"));

                // 游戏目录页：保留唯一一句「留空 = 默认目录」的说明。
                Click(next);
                Assert.True(body.IsVisible);
                Assert.Equal("游戏目录", title.Text);
                Assert.Equal("留空则使用启动器目录下的默认目录，不存在会自动创建。", body.Text);
                Assert.NotNull(wizard.FindControl<TextBox>("GameDirectoryBox"));

                // Java 页：状态行会说明缺 Java 时去哪里装，不再重复一段 Zulu / Temurin / Oracle 广告。
                Click(next);
                Assert.False(body.IsVisible);
                Assert.Equal("Java 运行时", title.Text);
                string javaText = UiText.Of(wizard);
                Assert.DoesNotContain("Zulu / Temurin / Oracle", javaText);
                Assert.NotNull(wizard.FindControl<ComboBox>("JavaCombo"));

                // 账号页：标题与三标签添加面板保留，不再放教程正文与底部重复提示。
                Click(next);
                Assert.False(body.IsVisible);
                Assert.Equal("账号", title.Text);
                string accountText = UiText.Of(wizard);
                Assert.DoesNotContain("现在不登录也没关系", accountText);
                Assert.DoesNotContain("正版账号之后可在", accountText);
                Assert.Contains("账号类型", accountText);
            }
            finally
            {
                if (wizard.IsVisible) wizard.Close();
            }
        });
    }

    [Fact]
    public void OobeWizard_WalksAllSevenSteps_AndFinishesWithChosenDirectory()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var wizard = new OobeWindow { Width = 1100, Height = 760, AnimationsEnabled = false }; // Headless 下跳过退出动画，让 Close() 立即生效
            int completed = 0;
            int closed = 0;
            wizard.Completed += () => completed++;
            wizard.Closed += (_, _) => closed++;
            wizard.Show();
            Relayout(wizard, 1100, 760);
            try
            {
                var next = wizard.FindControl<Button>("NextButton")!;
                var back = wizard.FindControl<Button>("BackButton")!;
                var stepText = wizard.FindControl<TextBlock>("StepText")!;

                Assert.Contains("1 / 7", stepText.Text);
                Assert.False(back.IsVisible);
                Assert.True(wizard.FindControl<StackPanel>(OobePanels[0])!.IsVisible);
                Assert.False(wizard.FindControl<StackPanel>(OobePanels[6])!.IsVisible);

                for (int i = 1; i < OobePanels.Length; i++)
                {
                    Click(next);
                    Assert.Contains($"{i + 1} / 7", stepText.Text);
                    Assert.True(wizard.FindControl<StackPanel>(OobePanels[i])!.IsVisible);
                    Assert.False(wizard.FindControl<StackPanel>(OobePanels[i - 1])!.IsVisible);
                    Assert.True(back.IsVisible);
                }

                Assert.Equal("完成", (next.Content as string)?.Trim());

                // 返回上一页再前进：回到完成页时摘要仍是最新状态。
                Click(back);
                Assert.True(wizard.FindControl<StackPanel>(OobePanels[5])!.IsVisible);
                Click(next);
                Assert.True(wizard.FindControl<StackPanel>(OobePanels[6])!.IsVisible);

                var directory = Path.Combine(env.Root, "game-" + Guid.NewGuid().ToString("N"));
                wizard.FindControl<TextBox>("GameDirectoryBox")!.Text = directory;
                Click(next);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(1, completed);
                Assert.True(LocalSettings.Current.OobeCompleted);
                Assert.Equal(directory, YamlRead.GameDirectory);
                Assert.True(Directory.Exists(directory));
                string finishError = wizard.FindControl<TextBlock>("FinishErrorText")!.Text ?? string.Empty;
                Assert.True(closed == 1, $"closed={closed}; visible={wizard.IsVisible}; finishError={finishError}");
            }
            finally
            {
                if (wizard.IsVisible) wizard.Close();
            }
        });
    }

    [Fact]
    public void OobeWizard_PreferenceControls_UpdateSettingsAndFinishSummary()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var wizard = new OobeWindow { Width = 1100, Height = 760, AnimationsEnabled = false }; // Headless 下跳过退出动画，让 Close() 立即生效
            wizard.Show();
            Relayout(wizard, 1100, 760);
            try
            {
                var next = wizard.FindControl<Button>("NextButton")!;
                Click(next); // 外观
                Click(next); // 偏好
                Assert.True(wizard.FindControl<StackPanel>("PreferencesPanel")!.IsVisible);

                var source = wizard.FindControl<ComboBox>("DownloadSourceCombo")!;
                Assert.Equal(2, source.SelectedIndex); // official
                source.SelectedIndex = 1;
                Assert.Equal(DownloadSourceSettings.Bmcl, LocalSettings.Current.DownloadSource);
                source.SelectedIndex = 2;
                Assert.Equal(DownloadSourceSettings.Official, LocalSettings.Current.DownloadSource);

                var slider = wizard.FindControl<Slider>("ParallelSlider")!;
                slider.Value = 64;
                Assert.Equal(64, LocalSettings.Current.ParallelDownloads);
                Assert.Equal(64, DownloadSettings.ParallelDownloads);
                Assert.Contains("64", wizard.FindControl<TextBlock>("ParallelValue")!.Text);

                var autoDeps = wizard.FindControl<ToggleSwitch>("AutoDependenciesToggle")!;
                autoDeps.IsChecked = false;
                Assert.False(LocalSettings.Current.AutoInstallDependencies);

                var closeAction = wizard.FindControl<ComboBox>("CloseActionCombo")!;
                Assert.Equal(1, closeAction.SelectedIndex); // 当前是 exit
                closeAction.SelectedIndex = 0;
                Assert.Equal("tray", LocalSettings.Current.CloseAction);
                closeAction.SelectedIndex = 1;
                Assert.Equal("exit", LocalSettings.Current.CloseAction);
                closeAction.SelectedIndex = 2;
                Assert.Equal("ask", LocalSettings.Current.CloseAction);

                // 前往完成页，摘要应反映刚才的选择。
                for (int i = 0; i < 4; i++) Click(next);
                Assert.True(wizard.FindControl<StackPanel>("FinishPanel")!.IsVisible);
                Assert.Contains("官方", wizard.FindControl<TextBlock>("SummarySource")!.Text);
                Assert.Equal("ask", LocalSettings.Current.CloseAction);
                Assert.NotNull(wizard.FindControl<TextBlock>("SummaryJava")!.Text);
            }
            finally
            {
                wizard.Close();
            }
        });
    }

    [Fact]
    public void OobeWizard_ThemeUiStyleAndLanguage_ApplyImmediately()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var wizard = new OobeWindow { Width = 1100, Height = 760, AnimationsEnabled = false }; // Headless 下跳过退出动画，让 Close() 立即生效
            wizard.Show();
            Relayout(wizard, 1100, 760);
            try
            {
                var next = wizard.FindControl<Button>("NextButton")!;
                Click(next);
                Assert.True(wizard.FindControl<StackPanel>("AppearancePanel")!.IsVisible);

                Click(wizard.FindControl<Button>("ThemeLightButton")!);
                Assert.Equal("light", LocalSettings.Current.Theme);
                Click(wizard.FindControl<Button>("ThemeDarkButton")!);
                Assert.Equal("dark", LocalSettings.Current.Theme);
                Click(wizard.FindControl<Button>("ThemeSystemButton")!);
                Assert.Equal("system", LocalSettings.Current.Theme);

                var accentSection = wizard.FindControl<StackPanel>("AccentSection")!;
                Assert.True(accentSection.IsVisible);
                Click(wizard.FindControl<Button>("UiStyleOreUIButton")!);
                Assert.Equal("oreui", LocalSettings.Current.UiStyle);
                Assert.False(accentSection.IsVisible);
                Click(wizard.FindControl<Button>("UiStyleNekoButton")!);
                Assert.Equal("neko", LocalSettings.Current.UiStyle);
                Assert.True(accentSection.IsVisible);

                var blur = wizard.FindControl<ToggleSwitch>("PanelBlurToggle")!;
                blur.IsChecked = false;
                Assert.False(LocalSettings.Current.PanelBlur);
                blur.IsChecked = true;
                Assert.True(LocalSettings.Current.PanelBlur);

                var globe = wizard.GetVisualDescendants().FirstOrDefault(c => c.GetType().Name == "LanguageGlobe");
                Assert.NotNull(globe);
                var handlerField = globe!.GetType().GetField("LanguageSelected", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(handlerField);
                var handler = (Action<string>?)handlerField!.GetValue(globe);
                Assert.NotNull(handler);
                handler!("en-US");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("en-US", LocalSettings.Current.Language);
                Assert.Contains("Personalize the look", wizard.FindControl<TextBlock>("StepTitle")!.Text);
            }
            finally
            {
                wizard.Close();
            }
        });
    }

    [Fact]
    public void OobeWizard_InvalidDirectory_ShowsVisibleFinishErrorAndStaysOpen()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var wizard = new OobeWindow { Width = 1100, Height = 760, AnimationsEnabled = false }; // Headless 下跳过退出动画，让 Close() 立即生效
            int completed = 0;
            wizard.Completed += () => completed++;
            wizard.Show();
            Relayout(wizard, 1100, 760);
            try
            {
                var next = wizard.FindControl<Button>("NextButton")!;
                for (int i = 0; i < 6; i++) Click(next);
                Assert.True(wizard.FindControl<StackPanel>("FinishPanel")!.IsVisible);

                string blocker = Path.Combine(env.Root, "blocking-file.txt");
                File.WriteAllText(blocker, "not a directory");
                wizard.FindControl<TextBox>("GameDirectoryBox")!.Text = blocker;
                Click(next);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(0, completed);
                Assert.False(LocalSettings.Current.OobeCompleted);
                Assert.True(wizard.IsVisible);

                var error = wizard.FindControl<TextBlock>("FinishErrorText");
                Assert.NotNull(error);
                Assert.True(error!.IsVisible);
                Assert.False(string.IsNullOrWhiteSpace(error.Text));

                // 修正为合法路径后，同一次向导流程可以完成。
                string directory = Path.Combine(env.Root, "valid-game-" + Guid.NewGuid().ToString("N"));
                wizard.FindControl<TextBox>("GameDirectoryBox")!.Text = directory;
                Click(next);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, completed);
                Assert.True(LocalSettings.Current.OobeCompleted);
                Assert.True(Directory.Exists(directory));
                Assert.False(error.IsVisible);
            }
            finally
            {
                if (wizard.IsVisible) wizard.Close();
            }
        });
    }

    // ---------- 关于页 ----------

    [Fact]
    public void AboutTab_ShowsRuntimeInfo_AndFiveVersionTapsUnlockDebugMode()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var toasts = new List<string>();
            Action<string> capture = s => toasts.Add(s);
            Shell.ToastRequested += capture;
            var window = new Window { Width = 1200, Height = 800 };
            try
            {
                var view = new SettingsView();
                window.Content = view;
                window.Show();
                Relayout(window, 1200, 800);
                view.ShowAboutTab();
                Dispatcher.UIThread.RunJobs();

                // AboutPanel 及其子控件属于 ControlTemplate 的独立命名域，需从视觉树取得面板再 FindControl。
                var panel = view.GetVisualDescendants().OfType<StackPanel>().First(p => p.Name == "AboutPanel");
                Assert.True(panel.IsVisible);
                Assert.Contains("版本", panel.FindControl<TextBlock>("AboutVersionText")!.Text);
                Assert.StartsWith("Avalonia", panel.FindControl<TextBlock>("AboutFrameworkValue")!.Text);
                Assert.False(string.IsNullOrWhiteSpace(panel.FindControl<TextBlock>("AboutRuntimeValue")!.Text));
                Assert.False(string.IsNullOrWhiteSpace(panel.FindControl<TextBlock>("AboutFileVersionValue")!.Text));
                Assert.False(string.IsNullOrWhiteSpace(panel.FindControl<TextBlock>("AboutOsValue")!.Text));
                Assert.False(string.IsNullOrWhiteSpace(panel.FindControl<TextBlock>("AboutUpdateHint")!.Text));
                Assert.False(string.IsNullOrWhiteSpace(panel.FindControl<TextBlock>("AboutUpdateButtonLabel")!.Text));

                Assert.False(LocalSettings.Current.DebugModeEnabled);
                for (int i = 0; i < 4; i++) view.SimulateAboutVersionTapForDebug();
                Assert.False(LocalSettings.Current.DebugModeEnabled);
                Assert.Contains(toasts, t => t.Contains("1"));

                view.SimulateAboutVersionTapForDebug();
                Assert.True(LocalSettings.Current.DebugModeEnabled);
                Assert.Contains(toasts, t => t.Contains("开发者模式"));
            }
            finally
            {
                Shell.ToastRequested -= capture;
                window.Close();
            }
        });
    }

    // ---------- 调试页（DebugView）：日志筛选 / 文件切换 / 开关 ----------

    [Fact]
    public void DebugView_LogTab_FiltersByTimeLevelAndText_AndSwitchesLogFile()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            Directory.CreateDirectory(LogWrite.LogDirectory);
            string older = Path.Combine(LogWrite.LogDirectory, "older.txt");
            string newest = Path.Combine(LogWrite.LogDirectory, "newest.txt");
            File.WriteAllText(older, "[09:00:00][INFO]旧日志 old-only\n");
            File.WriteAllText(newest,
                "[10:00:01][INFO]启动完成 startup-marker\n" +
                "[10:00:02][WARN]网络较慢\n" +
                "[10:00:03][ERROR]下载失败 timeout\n" +
                "没有时间戳的裸日志行\n");
            File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddHours(-1));
            File.SetLastWriteTimeUtc(newest, DateTime.UtcNow);

            var view = new DebugView();
            view.ShowLogsTab();
            var window = Host(view);
            try
            {
                Dispatcher.UIThread.RunJobs();
                var combo = Named<ComboBox>(view, "LogFileCombo");
                var count = Named<TextBlock>(view, "LogLineCountText");
                var status = Named<TextBlock>(view, "LogStatusText");
                var filter = Named<TextBox>(view, "LogFilterBox");
                var list = Named<ListBox>(view, "LogLineList");
                var all = Field<List<DebugLogLine>>(view, "_allLogLines");

                // 默认选中最新的日志文件；4 行里有 1 行没有时间戳，应回退为 LOG 级别。
                Assert.Equal(2, combo.ItemCount);
                Assert.Equal(0, combo.SelectedIndex);
                Assert.Equal("newest.txt", (combo.SelectedItem as ComboBoxItem)?.Content);
                Assert.Equal("4 行", count.Text);
                Assert.Equal(4, all.Count);
                Assert.Contains(all, line => line.Level == "LOG" && line.Text.Contains("裸日志行"));

                filter.Text = "error"; // 按级别筛选（大小写不敏感）
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("1 / 4 行", count.Text);
                Assert.Equal(1, list.ItemsSource!.Cast<DebugLogLine>().Count());
                Assert.Contains("筛选", status.Text);
                Assert.Contains("error", status.Text);

                filter.Text = "startup-MARKER"; // 按正文筛选
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("1 / 4 行", count.Text);

                filter.Text = "10:00:02"; // 按时间筛选 → 命中 WARN 那一行
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("1 / 4 行", count.Text);

                filter.Text = "根本不存在的关键字";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("0 / 4 行", count.Text);
                Assert.Empty(list.ItemsSource!.Cast<DebugLogLine>());

                filter.Text = string.Empty;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("4 行", count.Text);

                // 切到较旧的日志文件 → 同步重读并替换列表。
                combo.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                Assert.EndsWith("older.txt", Named<TextBlock>(view, "LogPathText").Text);
                Assert.Equal("1 行", count.Text);
                Assert.Single(Field<List<DebugLogLine>>(view, "_allLogLines"));

                combo.SelectedIndex = 0;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("4 行", count.Text);

                // 追加一行后点页头“刷新”，应重新读文件、更新行数并提示。
                var toasts = new List<string>();
                Action<string> capture = s => toasts.Add(s);
                Shell.ToastRequested += capture;
                try
                {
                    File.AppendAllText(newest, "[10:00:04][INFO]新追加的一行\n");
                    Click(ButtonWithText(view, "刷新"));
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal("5 行", count.Text);
                    Assert.Contains(toasts, t => t.Contains("调试页已刷新"));
                }
                finally
                {
                    Shell.ToastRequested -= capture;
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void DebugView_Toggles_UpdateSettingsAndRuntimeState()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            bool oldGlass = GlassEffects.Enabled;
            GlassEffects.SetEnabled(true);
            var view = new DebugView();
            var window = Host(view);
            try
            {
                var blur = Named<ToggleSwitch>(view, "DebugBlurToggle");
                var skipSplash = Named<ToggleSwitch>(view, "SkipSplashToggle");
                var perf = Named<ToggleSwitch>(view, "PerfDiagnosticsToggle");
                var fps = Named<ToggleSwitch>(view, "FpsOverlayToggle");

                // 毛玻璃开关：同时改 LocalSettings.PanelBlur、GlassEffects.Enabled 与状态文案。
                Assert.True(blur.IsChecked == true);
                blur.IsChecked = false;
                Dispatcher.UIThread.RunJobs();
                Assert.False(LocalSettings.Current.PanelBlur);
                Assert.False(GlassEffects.Enabled);
                Assert.Equal("BLUR off", Named<TextBlock>(view, "BlurChipText").Text);

                blur.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.True(LocalSettings.Current.PanelBlur);
                Assert.True(GlassEffects.Enabled);
                Assert.Equal(GlassEffects.BlurActive ? "BLUR on" : "BLUR off",
                    Named<TextBlock>(view, "BlurChipText").Text);

                // 跳过启动动画开关 → 写入 LocalSettings.Current.SkipSplash。
                Assert.True(skipSplash.IsChecked == false);
                skipSplash.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.True(LocalSettings.Current.SkipSplash);
                skipSplash.IsChecked = false;
                Dispatcher.UIThread.RunJobs();
                Assert.False(LocalSettings.Current.SkipSplash);

                // 性能诊断：打开后立即采样出一段诊断文本，关闭后复位。
                Assert.True(perf.IsChecked == false);
                perf.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.True(LocalSettings.Current.PerfDiagnostics);
                string perfText = Named<TextBlock>(view, "PerfDiagnosticsText").Text ?? string.Empty;
                Assert.NotEqual("诊断已关闭", perfText);
                Assert.Contains("性能档位", perfText);
                perf.IsChecked = false;
                Dispatcher.UIThread.RunJobs();
                Assert.False(LocalSettings.Current.PerfDiagnostics);
                Assert.Equal("诊断已关闭", Named<TextBlock>(view, "PerfDiagnosticsText").Text);

                // FPS 叠层：打开后开始采样并设置 RendererDiagnostics 叠层，关闭后复位。
                Assert.True(fps.IsChecked == false);
                fps.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.True(Field<bool>(view, "_fpsSampling"));
                Assert.NotEqual("已关闭", Named<TextBlock>(view, "FpsStatsText").Text);
                var top = TopLevel.GetTopLevel(view);
                Assert.NotNull(top);
                Assert.True((top!.RendererDiagnostics.DebugOverlays & Avalonia.Rendering.RendererDebugOverlays.Fps) != 0);
                fps.IsChecked = false;
                Dispatcher.UIThread.RunJobs();
                Assert.False(Field<bool>(view, "_fpsSampling"));
                Assert.Equal("已关闭", Named<TextBlock>(view, "FpsStatsText").Text);
            }
            finally
            {
                window.Close();
                GlassEffects.SetEnabled(oldGlass);
            }
        });
    }
}
