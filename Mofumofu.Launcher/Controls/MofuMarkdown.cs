using System;
using Avalonia.Controls;
using Mofumofu.Launcher.Controls.Markdown;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// Markdown 渲染入口：先扫描成块 / 行内节点，再交给渲染器拼成控件。
/// 任何输入都不会抛异常，坏语法降级成纯文本；样式走 Styles/AgentChatStyles.axaml 的 md-* / md-doc-* 类。
/// document=true 用于资源详情的介绍正文与更新日志：更明显的标题层级、段距、列表缩进与链接色，并预处理正文里常见的简单 HTML；
/// 聊天消息保持 document=false 的紧凑排版。
/// </summary>
public static class MofuMarkdown
{
    public static Control Render(string? markdown, Action<string>? onCopy = null, bool document = false)
    {
        string? source = document ? MarkdownHtml.Normalize(markdown) : markdown;
        return MarkdownComposer.Compose(MarkdownScanner.Scan(source), onCopy, document);
    }
}
