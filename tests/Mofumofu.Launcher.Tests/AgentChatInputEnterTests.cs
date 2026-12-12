using System;
using System.IO;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 聊天输入框的回车行为守门。
///
/// Avalonia 里 TextBox 对回车的处理是**类处理**：事件一到控件，基类先动手。
/// <c>AcceptsReturn = true</c> 时基类会插入换行并把事件标记成 Handled，
/// 控件上用 <c>KeyDown += ...</c> 挂的实例处理器就再也收不到回车——
/// 表现为「按了 Enter 没反应」，而且不会有任何报错。
///
/// 所以聊天输入框必须保持 <c>AcceptsReturn = false</c>（Enter 发送），
/// Shift+Enter 的换行由代码自己插入。
/// </summary>
public sealed class AgentChatInputEnterTests
{
    private static KeyEventArgs MakeKey(Key key, KeyModifiers modifiers = KeyModifiers.None) =>
        new()
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers,
        };

    private static void Host(TextBox box, out Window window)
    {
        window = new Window { Width = 320, Height = 200, Content = box };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(320, 200));
        window.Arrange(new Rect(0, 0, 320, 200));
        Dispatcher.UIThread.RunJobs();
        box.Focus();
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void PlainTextBox_delivers_enter_to_the_instance_handler()
    {
        HeadlessUi.Run(() =>
        {
            var box = new TextBox { AcceptsReturn = false };
            int enters = 0;
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) enters++;
            };

            Host(box, out Window window);
            box.RaiseEvent(MakeKey(Key.Enter));
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, enters);
            // AcceptsReturn=false 时基类不会插换行，文本仍是原样。
            Assert.True(string.IsNullOrEmpty(box.Text));

            window.Close();
        });
    }

    [Fact]
    public void AcceptsReturn_true_swallows_enter_before_the_instance_handler()
    {
        // 这条是「为什么输入框不能开 AcceptsReturn」的证据：
        // 开了之后实例处理器收不到回车，Enter 发送会静默失效。
        HeadlessUi.Run(() =>
        {
            var box = new TextBox { AcceptsReturn = true };
            int enters = 0;
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) enters++;
            };

            Host(box, out Window window);
            box.RaiseEvent(MakeKey(Key.Enter));
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, enters);
            Assert.Contains("\n", box.Text ?? string.Empty, StringComparison.Ordinal);

            window.Close();
        });
    }

    [Fact]
    public void Composer_placeholder_shows_the_expected_hint()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && File.Exists(Path.Combine(root.FullName, "Mofumofu.slnx")) == false)
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        string path = Path.Combine(root!.FullName, "Mofumofu.Launcher", "Localization", "zh-CN", "Agent.json");
        Assert.True(File.Exists(path), "找不到 zh-CN/Agent.json");

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.True(
            document.RootElement.TryGetProperty("Agent.Chat.Placeholder", out JsonElement placeholder),
            "Agent.json 缺少 Agent.Chat.Placeholder");
        Assert.Equal("说点什么...", placeholder.GetString());
    }
}
