using System;
using Avalonia.Controls;
using Mofumofu.Launcher.Controls.Markdown;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// MofuAgent 的 Markdown 入口：先扫描成块 / 行内节点，再交给渲染器拼成控件。
/// 任何输入都不会抛异常，坏语法降级成纯文本；样式走 Styles/AgentChatStyles.axaml 的 md-* 类。
/// </summary>
public static class MofuMarkdown
{
    public static Control Render(string? markdown, Action<string>? onCopy = null) =>
        MarkdownComposer.Compose(MarkdownScanner.Scan(markdown), onCopy);
}
