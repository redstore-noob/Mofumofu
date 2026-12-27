using System;
using System.Collections.Generic;
using System.Net;

namespace Mofumofu.Launcher.Controls.Html;

/// <summary>HTML 语法树节点。解析器只负责建树，标签白名单与属性净化由渲染器决定。</summary>
internal abstract class HtmlNode { }

internal sealed class HtmlText : HtmlNode
{
    public HtmlText(string text) => Text = text;
    public string Text { get; set; }
}

internal sealed class HtmlElement : HtmlNode
{
    public HtmlElement(string tag, Dictionary<string, string> attributes)
    {
        Tag = tag;
        Attributes = attributes;
    }

    public string Tag { get; }
    public Dictionary<string, string> Attributes { get; }
    public List<HtmlNode> Children { get; } = [];
    public string? Attribute(string name) => Attributes.TryGetValue(name, out string? value) ? value : null;
}

/// <summary>
/// 宽容的 HTML 片段解析器：支持省略结束标签、自闭合、注释/声明、实体与原始文本元素。
/// 不执行脚本、不加载外部资源；输入、深度和节点总数有上限，畸形或恶意标记只会被截断/忽略。
/// </summary>
internal static class HtmlParser
{
    internal const int MaxInputLength = 1_000_000;
    internal const int MaxDepth = 48;
    internal const int MaxNodes = 30_000;

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    /// <summary>内容永远不进入文档树的标签：脚本/样式/可执行或嵌入内容/表单控件。</summary>
    internal static readonly HashSet<string> OpaqueSkipTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "template", "iframe", "frame", "frameset", "object", "embed", "applet",
        "svg", "math", "canvas", "audio", "video", "source", "track", "head", "title", "meta", "link", "base",
        "form", "input", "button", "select", "option", "optgroup", "textarea", "datalist", "output", "progress", "meter",
    };

    private static readonly HashSet<string> ParagraphClosers = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "details", "dialog", "div", "dl", "dt", "dd", "fieldset", "figcaption", "figure",
        "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr", "li", "main", "nav", "ol", "p",
        "pre", "section", "summary", "table", "ul", "center",
    };

    private static readonly HashSet<string> HeadingTags = new(StringComparer.OrdinalIgnoreCase) { "h1", "h2", "h3", "h4", "h5", "h6" };

    public static HtmlElement Parse(string? html)
    {
        var root = new HtmlElement("#root", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(html)) return root;
        string source = html.Length > MaxInputLength ? html[..MaxInputLength] : html;
        var stack = new List<HtmlElement> { root };
        int nodes = 0;
        int i = 0;

        void AddText(string raw)
        {
            if (raw.Length == 0 || stack.Count == 0) return;
            string decoded = WebUtility.HtmlDecode(raw).Replace('\0', ' ');
            if (decoded.Length == 0) return;
            HtmlElement parent = stack[^1];
            if (parent.Children.Count > 0 && parent.Children[^1] is HtmlText tail)
            {
                tail.Text += decoded;
                return;
            }
            if (nodes >= MaxNodes) return;
            nodes++;
            parent.Children.Add(new HtmlText(decoded));
        }

        while (i < source.Length && nodes < MaxNodes)
        {
            if (source[i] != '<')
            {
                int next = source.IndexOf('<', i);
                if (next < 0) next = source.Length;
                AddText(source[i..next]);
                i = next;
                continue;
            }

            if (StartsWith(source, i, "<!--"))
            {
                int end = source.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? source.Length : end + 3;
                continue;
            }
            if (i + 1 < source.Length && (source[i + 1] == '!' || source[i + 1] == '?'))
            {
                int end = source.IndexOf('>', i + 2);
                i = end < 0 ? source.Length : end + 1;
                continue;
            }
            if (i + 1 < source.Length && source[i + 1] == '/')
            {
                int p = i + 2;
                int nameStart = p;
                while (p < source.Length && IsNameChar(source[p])) p++;
                string name = source[nameStart..p].ToLowerInvariant();
                int gt = source.IndexOf('>', p);
                i = gt < 0 ? source.Length : gt + 1;
                if (name.Length == 0) continue;
                for (int j = stack.Count - 1; j >= 1; j--)
                {
                    if (string.Equals(stack[j].Tag, name, StringComparison.Ordinal))
                    {
                        stack.RemoveRange(j, stack.Count - j);
                        break;
                    }
                }
                continue;
            }
            if (i + 1 >= source.Length || !char.IsLetter(source[i + 1]))
            {
                AddText("&lt;");
                i++;
                continue;
            }

            int cursor = i + 1;
            int tagStart = cursor;
            while (cursor < source.Length && IsNameChar(source[cursor])) cursor++;
            string tag = source[tagStart..cursor].ToLowerInvariant();
            var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool selfClosing = false;
            while (cursor < source.Length)
            {
                while (cursor < source.Length && char.IsWhiteSpace(source[cursor])) cursor++;
                if (cursor >= source.Length) break;
                char c = source[cursor];
                if (c == '>') { cursor++; break; }
                if (c == '/')
                {
                    if (cursor + 1 < source.Length && source[cursor + 1] == '>') { selfClosing = true; cursor += 2; break; }
                    cursor++;
                    continue;
                }
                int attrStart = cursor;
                while (cursor < source.Length && !char.IsWhiteSpace(source[cursor]) && source[cursor] != '=' && source[cursor] != '>' && source[cursor] != '/') cursor++;
                if (cursor == attrStart) { cursor++; continue; }
                string attrName = source[attrStart..cursor];
                while (cursor < source.Length && char.IsWhiteSpace(source[cursor])) cursor++;
                string value = string.Empty;
                if (cursor < source.Length && source[cursor] == '=')
                {
                    cursor++;
                    while (cursor < source.Length && char.IsWhiteSpace(source[cursor])) cursor++;
                    if (cursor < source.Length && (source[cursor] == '"' || source[cursor] == '\''))
                    {
                        char quote = source[cursor++];
                        int end = source.IndexOf(quote, cursor);
                        if (end < 0) end = source.Length;
                        value = WebUtility.HtmlDecode(source[cursor..end]).Replace('\0', ' ');
                        cursor = end < source.Length ? end + 1 : source.Length;
                    }
                    else
                    {
                        int valueStart = cursor;
                        while (cursor < source.Length && !char.IsWhiteSpace(source[cursor]) && source[cursor] != '>') cursor++;
                        value = WebUtility.HtmlDecode(source[valueStart..cursor]).Replace('\0', ' ');
                    }
                }
                if (!attributes.ContainsKey(attrName)) attributes[attrName] = value;
            }
            i = cursor;

            if (OpaqueSkipTags.Contains(tag))
            {
                if (VoidTags.Contains(tag) || selfClosing) continue;
                string close = "</" + tag;
                int end = IndexOfIgnoreCase(source, close, i);
                if (end < 0) { i = source.Length; continue; }
                int gt = source.IndexOf('>', end + close.Length);
                i = gt < 0 ? source.Length : gt + 1;
                continue;
            }

            AutoClose(stack, tag);
            if (stack.Count - 1 >= MaxDepth || nodes >= MaxNodes) continue;
            var element = new HtmlElement(tag, attributes);
            stack[^1].Children.Add(element);
            nodes++;
            if (!VoidTags.Contains(tag) && !selfClosing) stack.Add(element);
        }
        return root;
    }

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == ':' || c == '.';

    private static bool StartsWith(string source, int index, string value) =>
        index + value.Length <= source.Length && string.CompareOrdinal(source, index, value, 0, value.Length) == 0;

    private static int IndexOfIgnoreCase(string source, string value, int start)
    {
        for (int i = start; i + value.Length <= source.Length; i++)
        {
            if (string.Compare(source, i, value, 0, value.Length, StringComparison.OrdinalIgnoreCase) == 0) return i;
        }
        return -1;
    }

    private static void AutoClose(List<HtmlElement> stack, string tag)
    {
        if (tag == "li") CloseNearest(stack, ["li"], ["ul", "ol", "menu", "dir"]);
        else if (tag is "dt" or "dd") CloseNearest(stack, ["dt", "dd"], ["dl"]);
        else if (tag is "td" or "th") CloseNearest(stack, ["td", "th"], ["tr", "table"]);
        else if (tag == "tr") CloseNearest(stack, ["tr"], ["table", "thead", "tbody", "tfoot"]);
        else if (tag is "thead" or "tbody" or "tfoot") CloseNearest(stack, ["thead", "tbody", "tfoot"], ["table"]);
        else if (tag == "option") CloseNearest(stack, ["option"], ["select", "optgroup", "datalist"]);

        if (ParagraphClosers.Contains(tag))
        {
            for (int j = stack.Count - 1; j >= 1; j--)
            {
                if (stack[j].Tag == "p") { stack.RemoveRange(j, stack.Count - j); break; }
                if (stack[j].Tag is "table" or "ul" or "ol" or "blockquote" or "li" or "td" or "th" or "div" or "section" or "article") break;
            }
        }
        if (HeadingTags.Contains(tag) && stack[^1].Tag is "h1" or "h2" or "h3" or "h4" or "h5" or "h6") stack.RemoveAt(stack.Count - 1);
    }

    private static void CloseNearest(List<HtmlElement> stack, string[] targets, string[] boundaries)
    {
        for (int j = stack.Count - 1; j >= 1; j--)
        {
            string open = stack[j].Tag;
            if (targets.Contains(open))
            {
                stack.RemoveRange(j, stack.Count - j);
                return;
            }
            if (boundaries.Contains(open)) return;
        }
    }
}
