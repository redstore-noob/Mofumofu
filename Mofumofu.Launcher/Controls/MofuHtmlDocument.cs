using System;
using Avalonia.Controls;
using Mofumofu.Launcher.Controls.Html;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 资源简介 / 更新日志的原生 HTML 文档入口。
/// 仅渲染白名单排版标签，脚本、样式表、事件属性与内嵌框架不会进入界面；
/// 链接点击通过 <paramref name="openLink"/>（默认交给受控的 http/https 外部浏览器服务）。
/// </summary>
public static class MofuHtmlDocument
{
    public static Control Render(string? html, Action<string>? onCopy = null, Action<string>? openLink = null)
        => HtmlDocumentRenderer.Render(html, onCopy, openLink);

    /// <summary>解析后是否还有可见文字或合法网络图片；仅有脚本/样式等被忽略内容的文档视为空。</summary>
    public static bool HasVisibleContent(string? html) => HtmlDocumentRenderer.HasVisibleContent(HtmlParser.Parse(html));
}
