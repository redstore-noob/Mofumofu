using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 界面冒烟：重写后的 MofuAgent 聊天页 / 设置页是纯代码搭建，编译通过不代表运行不炸，
/// 这里在无头平台上真正构造、挂到窗口并跑一遍布局与样式解析。
/// </summary>
public class AgentViewSmokeTests
{
    private static void IsolateDataRoot()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        YamlRead.DataRoot = root;
    }

    private static Window Host(Control content)
    {
        var window = new Window { Width = 1400, Height = 900, Content = content };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(1400, 900));
        window.Arrange(new Rect(0, 0, 1400, 900));
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [Trait("Category", "UI")]
    [Trait("Gate", "Smoke")]
    [Fact]
    public void AgentChatViewBuildsAndRoutesEnterToTheComposer()
    {
        HeadlessUi.Run(() =>
        {
            IsolateDataRoot();
            var view = new AgentChatPage();
            Window window = Host(view);
            try
            {
                var input = Assert.Single(view.GetVisualDescendants().OfType<TextBox>(),
                    box => box.Classes.Contains("ag-composer-input"));
                Assert.False(input.AcceptsReturn);
                Assert.False(string.IsNullOrWhiteSpace(input.PlaceholderText));
                Assert.NotEmpty(view.GetVisualDescendants().OfType<Button>());

                // 空消息只验证 Enter 被处理，不能真的向服务商发送请求。
                input.Text = string.Empty;
                var enter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter };
                input.RaiseEvent(enter);
                Assert.True(enter.Handled);
                Assert.True(string.IsNullOrEmpty(input.Text));

                input.Text = "ab";
                input.SelectionStart = input.SelectionEnd = 1;
                input.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.Shift,
                });
                Assert.Equal("a\nb", input.Text);
                Assert.Equal(2, input.SelectionEnd);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void AgentSettingsPanelBuildsAndLaysOut()
    {
        HeadlessUi.Run(() =>
        {
            IsolateDataRoot();

            var view = new AgentSettingsPanel();
            Window window = Host(view);

            Assert.True(view.GetVisualDescendants().OfType<Button>().Any(), "设置面板应包含按钮");
            Assert.True(view.GetVisualDescendants().OfType<ComboBox>().Any(), "设置面板应包含供应商选择");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.Text == "MCP 服务器");

            window.Close();
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void AgentSettingsPanel_DropsAdvancedEnumerationsAndDuplicateMemoryHint()
    {
        HeadlessUi.Run(() =>
        {
            IsolateDataRoot();

            var view = new AgentSettingsPanel();
            Window window = Host(view);
            string text = UiText.Of(view);

            // 「高级选项」行只留开关，不再逐项复述折叠区里的字段名。
            Assert.DoesNotContain("名称、接口类型、额外请求头、上下文窗口覆盖与工具调用开关", text);
            Assert.DoesNotContain("单次最大输出、Top P、流式输出与单轮工具轮次", text);
            Assert.DoesNotContain("全局上下文窗口、触发阈值与保留最近消息数", text);
            Assert.DoesNotContain("允许操作启动器、单工具超时与逐个工具的开关", text);
            Assert.DoesNotContain("是否允许自定义 / 本机端点使用 MCP 工具", text);
            Assert.DoesNotContain("监听端口与外部工具的接入配置", text);

            // 思考强度只留一句权衡说明。
            Assert.DoesNotContain("推理模型想多少", text);
            Assert.Contains("调高更准，但更慢更贵；接口不支持时会自动忽略。", text);

            // 记忆输入框占位符已说明用途，行内 row-hint 不再重复同一句话。
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.Classes.Contains("row-hint") && block.Text == "写一条想让 MofuAgent 长期记住的事");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBox>(),
                box => box.PlaceholderText == "写一条想让 MofuAgent 长期记住的事");

            // 高级选项开关、模型列表与 MCP 分组仍然保留。
            Assert.Contains("高级选项", text);
            Assert.Contains("MCP 服务器", text);
            Assert.True(view.GetVisualDescendants().OfType<ToggleSwitch>().Any());

            window.Close();
        });
    }

    [Fact]
    public void ProviderPresetsCarryCurrentModels()
    {
        // 预设自带的推荐模型要跟各家当前在售型号对得上：官方预设带模型，且不再出现已下线的旧名。
        string[] retired = { "gpt-4o", "deepseek-chat", "deepseek-reasoner", "moonshot-v1", "kimi-k2.5", "claude-3-5-sonnet" };

        foreach (AgentProviderPreset preset in AgentProviderPresets.All)
        foreach (string model in preset.Models)
            Assert.DoesNotContain(retired, old => model.Contains(old, StringComparison.OrdinalIgnoreCase));

        Assert.Contains(AgentProviderPresets.All, preset => preset.Id == "openai" && preset.Models.Contains("gpt-6.2-astra"));
        Assert.Contains(AgentProviderPresets.All, preset => preset.Id == "anthropic" && preset.Models.Contains("claude-opus-5-5"));
        Assert.Empty(AgentProviderPresets.All.Single(preset => preset.Id == "ollama").Models);

        // 中转站必须能被当作可带凭据的端点，否则 API Key 根本发不出去。
        Assert.Contains(AgentProviderPresets.All, preset => preset.Id == "codeflow" && preset.Models.Contains("claude-opus-5-5"));
        Assert.True(AgentProviderPresets.IsOfficialEndpoint("https://codeflow.sh"));
    }

    [Trait("Category", "UI")]
    [Fact]
    public void MarkdownRendererHandlesCommonSyntax()
    {
        HeadlessUi.Run(() =>
        {
            string fence = new string(Convert.ToChar(96), 3);
            string markdown = string.Join("\n", new[]
            {
                "# 标题",
                "",
                "普通段落，带 " + fence + "inline" + fence + " 代码与 **粗体**。",
                "",
                fence + "csharp",
                "var x = 1;",
                fence,
                "",
                "- 列表项一",
                "- 列表项二",
                "",
                "> 引用块",
                "",
                "| 列 A | 列 B |",
                "| --- | --- |",
                "| 1 | 2 |",
            });

            Control rendered = MofuMarkdown.Render(markdown);
            Window window = Host(rendered);

            string text = UiText.Of(rendered);
            Assert.Contains("标题", text);
            Assert.Contains("列表项一", text);
            Assert.Contains("引用块", text);
            Assert.Contains("var x = 1;", text);
            Assert.Contains("列 A", text);

            window.Close();
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void NekoSideViewSwitchesContentWithoutThrowing()
    {
        HeadlessUi.Run(() =>
        {
            var side = new NekoSideView { ShowContent = true };
            side.Items.Add(new NekoSideViewItem { Header = "一", IconKind = "Home", Content = new TextBlock { Text = "第一页" } });
            side.Items.Add(new NekoSideViewItem { Header = "二", IconKind = "Setting", Content = new TextBlock { Text = "第二页" } });

            Window window = Host(side);

            side.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            side.SelectedIndex = 0;
            Dispatcher.UIThread.RunJobs();

            window.Close();
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void MarkdownRendererSurvivesMalformedInputAndCoversInlineSyntax()
    {
        HeadlessUi.Run(() =>
        {
            string fence = new string(Convert.ToChar(96), 3);
            string[] samples =
            {
                "",
                "   ",
                "未闭合的围栏 " + fence + "csharp\nvar x = 1;",
                "**未闭合的粗体 *斜体 " + fence + "未闭合代码",
                "[标签](http://example.com) 与 ~~删除线~~",
                "1. 第一项\n2. 第二项",
                "| 只有表头 |\n| --- |",
                "***",
                "> 引用\n> 续行",
            };

            foreach (string sample in samples)
            {
                Window window = Host(MofuMarkdown.Render(sample));
                window.Close();
            }

            Window nullWindow = Host(MofuMarkdown.Render(null));
            nullWindow.Close();

            Window ordered = Host(MofuMarkdown.Render("1. 第一项\n2. 第二项\n\n~~删除~~ [标签](http://example.com)"));
            string text = UiText.Of(ordered);
            Assert.Contains("第一项", text);
            Assert.Contains("第二项", text);
            Assert.Contains("删除", text);
            Assert.Contains("标签", text);
            ordered.Close();
        });
    }
}
