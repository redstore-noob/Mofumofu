using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Controls.Html;

/// <summary>只放行绝对 http(s) 地址；拒绝 javascript/data/file 等协议以及控制字符。</summary>
internal static class HtmlUrlPolicy
{
    private const int MaxUrlLength = 8192;

    public static bool TryResolveHttpUrl(string? raw, out string url)
    {
        url = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string candidate = raw.Trim();
        if (candidate.Length > MaxUrlLength) return false;
        foreach (char c in candidate)
        {
            if (char.IsControl(c)) return false;
        }
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        url = uri.AbsoluteUri;
        return true;
    }
}

/// <summary>
/// 将已解析的 HTML 文档渲染为原生 Avalonia 控件。只识别白名单标签与安全属性，
/// 不解释脚本、事件处理器、表单或外部样式；链接与图片仅接受 http(s)。
/// 视觉沿用 MofuMarkdown 文档的 md-doc-* 样式，额外使用 md-html-* 标记原生 HTML 节点。
/// </summary>
internal sealed class HtmlDocumentRenderer
{
    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "center", "details", "dialog", "div", "dl", "dt", "dd", "fieldset", "figcaption", "figure",
        "footer", "header", "hgroup", "html", "body", "li", "main", "nav", "ol", "p", "pre", "section", "summary", "table", "ul", "hr",
        "h1", "h2", "h3", "h4", "h5", "h6",
    };

    private readonly Action<string>? _onCopy;
    private readonly Action<string> _openLink;

    private HtmlDocumentRenderer(Action<string>? onCopy, Action<string> openLink)
    {
        _onCopy = onCopy;
        _openLink = openLink;
    }

    public static Control Render(string? html, Action<string>? onCopy, Action<string>? openLink)
    {
        HtmlElement root = HtmlParser.Parse(html);
        var renderer = new HtmlDocumentRenderer(onCopy, openLink ?? DefaultOpenLink);
        return renderer.RenderRoot(root);
    }

    private static void DefaultOpenLink(string url) => OpenLinkBrowser.TryOpen(url, out _);

    internal static bool HasVisibleContent(HtmlElement root)
    {
        foreach (HtmlNode node in root.Children)
        {
            if (node is HtmlText text)
            {
                if (!string.IsNullOrWhiteSpace(text.Text)) return true;
                continue;
            }
            if (node is not HtmlElement element || HtmlParser.OpaqueSkipTags.Contains(element.Tag)) continue;
            if (element.Tag == "img" && HtmlUrlPolicy.TryResolveHttpUrl(element.Attribute("src"), out _)) return true;
            if (element.Tag == "hr" || HasVisibleContent(element)) return true;
        }
        return false;
    }

    private Control RenderRoot(HtmlElement root)
    {
        var host = new StackPanel { Spacing = 11, Classes = { "md-doc", "md-html" } };
        RenderBlocks(root.Children, host, new HtmlTextStyle(), new RenderContext());
        return host;
    }

    private readonly record struct HtmlTextStyle(bool Bold = false, bool Italic = false, bool Mono = false, bool Underline = false, bool Strike = false, bool Muted = false);
    private readonly record struct RenderContext(bool Quote = false, int ListDepth = 0, TextAlignment Alignment = TextAlignment.Left);

    private sealed record HtmlInlineRun(string Text, HtmlTextStyle Style);
    private sealed record HtmlInlineBreak;
    private sealed record HtmlInlineAnchor(string Label, string Url, HtmlTextStyle Style);
    private sealed record HtmlInlineImage(string Url, string Alt);

    /// <summary>收集一段流式内容里的行内节点，并统一折叠 HTML 空白。</summary>
    private sealed class InlineBuffer
    {
        public List<object> Items { get; } = [];
        public bool IsEmpty => Items.Count == 0;
        private bool _pendingSpace;

        private bool AtLineStart => Items.Count == 0 || Items[^1] is HtmlInlineBreak;

        public void Clear()
        {
            Items.Clear();
            _pendingSpace = false;
        }

        public void AddText(string? raw, HtmlTextStyle style)
        {
            if (string.IsNullOrEmpty(raw)) return;
            var text = new StringBuilder();
            foreach (char c in raw)
            {
                if (char.IsWhiteSpace(c))
                {
                    if (text.Length > 0) { AddRun(text.ToString(), style); text.Clear(); }
                    if (!AtLineStart) _pendingSpace = true;
                }
                else
                {
                    if (_pendingSpace)
                    {
                        if (!AtLineStart) AddRun(" ", style);
                        _pendingSpace = false;
                    }
                    text.Append(c);
                }
            }
            if (text.Length > 0) AddRun(text.ToString(), style);
        }

        private void AddRun(string text, HtmlTextStyle style)
        {
            if (text.Length == 0) return;
            if (Items.Count > 0 && Items[^1] is HtmlInlineRun tail && tail.Style == style)
            {
                Items[^1] = new HtmlInlineRun(tail.Text + text, style);
                return;
            }
            Items.Add(new HtmlInlineRun(text, style));
        }

        private void FlushSpace(HtmlTextStyle style)
        {
            if (_pendingSpace)
            {
                if (!AtLineStart) AddRun(" ", style);
                _pendingSpace = false;
            }
        }

        public void AddAnchor(string label, string url, HtmlTextStyle style)
        {
            if (string.IsNullOrEmpty(label)) return;
            FlushSpace(style);
            Items.Add(new HtmlInlineAnchor(label, url, style));
        }

        public void AddImage(string url, string alt)
        {
            FlushSpace(new HtmlTextStyle());
            Items.Add(new HtmlInlineImage(url, alt));
        }

        public void AddBreak()
        {
            _pendingSpace = false;
            Items.Add(new HtmlInlineBreak());
        }

        public void TrimTrailingBreaks()
        {
            while (Items.Count > 0 && Items[^1] is HtmlInlineBreak) Items.RemoveAt(Items.Count - 1);
            _pendingSpace = false;
        }
    }

    private void RenderBlocks(IReadOnlyList<HtmlNode> nodes, StackPanel target, HtmlTextStyle style, RenderContext context)
    {
        var buffer = new InlineBuffer();
        foreach (HtmlNode node in nodes)
        {
            if (node is HtmlText text)
            {
                buffer.AddText(text.Text, style);
                continue;
            }
            if (node is not HtmlElement element) continue;
            if (HtmlParser.OpaqueSkipTags.Contains(element.Tag)) continue;
            if (element.Tag == "br")
            {
                buffer.AddBreak();
                continue;
            }
            if (BlockTags.Contains(element.Tag))
            {
                Flush(buffer, target, context);
                RenderBlock(element, target, style, context);
                continue;
            }
            AppendInlineElement(element, buffer, style, context);
        }
        Flush(buffer, target, context);
    }

    private void RenderBlock(HtmlElement element, StackPanel target, HtmlTextStyle style, RenderContext context)
    {
        string tag = element.Tag;
        switch (tag)
        {
            case "p":
            case "address":
            case "legend":
            case "figcaption":
            case "dt":
            case "summary":
                RenderParagraph(element, target, style, context);
                break;
            case "h1":
            case "h2":
            case "h3":
            case "h4":
            case "h5":
            case "h6":
                RenderHeading(element, target, style, context);
                break;
            case "ul":
            case "ol":
                RenderList(element, target, style, context with { Alignment = ResolveAlignment(element, context.Alignment) }, context.ListDepth);
                break;
            case "blockquote":
                RenderQuote(element, target, style, context);
                break;
            case "pre":
                RenderPreformatted(element, target);
                break;
            case "table":
                RenderTable(element, target, style, context);
                break;
            case "hr":
                target.Children.Add(new Border { Classes = { "md-rule", "md-doc-rule", "md-html-rule" } });
                break;
            case "li":
                RenderBlocks(element.Children, target, style, context);
                break;
            default:
                RenderBlocks(element.Children, target, style, context with { Alignment = ResolveAlignment(element, context.Alignment) });
                break;
        }
    }

    private void RenderParagraph(HtmlElement element, StackPanel target, HtmlTextStyle style, RenderContext context)
    {
        string tag = element.Tag;
        HtmlTextStyle childStyle = style;
        if (tag == "dt") childStyle = childStyle with { Bold = true };
        if (tag == "summary") childStyle = childStyle with { Bold = true };
        if (tag == "address") childStyle = childStyle with { Italic = true };
        var buffer = new InlineBuffer();
        AppendInlineNodes(element.Children, buffer, childStyle, context);
        bool caption = tag == "figcaption";
        RenderContext local = context with { Alignment = ResolveAlignment(element, context.Alignment) };
        if (!Flush(buffer, target, local, caption ? "md-doc-caption" : null)) return;
        if (caption) target.Children[^1].Classes.Add("md-html-caption");
    }

    private void RenderHeading(HtmlElement element, StackPanel target, HtmlTextStyle style, RenderContext context)
    {
        int level = element.Tag.Length == 2 && char.IsDigit(element.Tag[1]) ? element.Tag[1] - '0' : 3;
        var buffer = new InlineBuffer();
        AppendInlineNodes(element.Children, buffer, style with { Bold = true }, context);
        buffer.TrimTrailingBreaks();
        if (buffer.IsEmpty) return;
        string sizeClass = level <= 1 ? "md-h1" : level == 2 ? "md-h2" : "md-h3";
        var text = new TextBlock
        {
            Classes = { sizeClass, "md-doc-title", level <= 1 ? "md-doc-h1" : level == 2 ? "md-doc-h2" : "md-doc-h3" },
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, level <= 1 ? 10 : level == 2 ? 8 : 4, 0, 0),
            TextAlignment = ResolveAlignment(element, context.Alignment),
        };
        FillTextBlock(text, buffer);
        if (level == 2) target.Children.Add(new Border { Classes = { "md-doc-h2-wrap", "md-html-h2-wrap" }, Child = text });
        else target.Children.Add(text);
    }

    private void RenderQuote(HtmlElement element, StackPanel target, HtmlTextStyle style, RenderContext context)
    {
        var content = new StackPanel { Spacing = 8 };
        RenderBlocks(element.Children, content, style, context with { Quote = true });
        if (content.Children.Count == 0) return;
        target.Children.Add(new Border { Classes = { "md-quote-card", "md-doc-quote-card", "md-html-quote" }, Child = content });
    }

    private bool Flush(InlineBuffer buffer, StackPanel target, RenderContext context, string? extraClass = null)
    {
        buffer.TrimTrailingBreaks();
        if (buffer.IsEmpty) return false;
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, TextAlignment = context.Alignment };
        if (context.Quote)
        {
            text.Classes.Add("md-quote");
            text.Classes.Add("md-doc-quote");
        }
        else
        {
            text.Classes.Add("md-body");
            text.Classes.Add("md-doc-body");
        }
        if (!string.IsNullOrEmpty(extraClass)) text.Classes.Add(extraClass!);
        FillTextBlock(text, buffer);
        if (text.Inlines is null || text.Inlines.Count == 0) return false;
        target.Children.Add(text);
        return true;
    }

    private void FillTextBlock(TextBlock block, InlineBuffer buffer)
    {
        if (buffer.IsEmpty) return;
        InlineCollection inlines = block.Inlines ??= new InlineCollection();
        foreach (object item in buffer.Items)
        {
            switch (item)
            {
                case HtmlInlineRun run: inlines.Add(CreateRun(run)); break;
                case HtmlInlineBreak: inlines.Add(new LineBreak()); break;
                case HtmlInlineAnchor anchor: inlines.Add(new InlineUIContainer(CreateLinkButton(anchor))); break;
                case HtmlInlineImage image: inlines.Add(new InlineUIContainer(new HtmlRemoteImage(image.Url, image.Alt)) { Classes = { "md-html-image-host" } }); break;
            }
        }
    }

    private static Run CreateRun(HtmlInlineRun item)
    {
        var run = new Run(item.Text);
        HtmlTextStyle style = item.Style;
        if (style.Bold) run.FontWeight = FontWeight.SemiBold;
        if (style.Italic) run.FontStyle = FontStyle.Italic;
        if (style.Strike) run.TextDecorations = TextDecorations.Strikethrough;
        else if (style.Underline) run.TextDecorations = TextDecorations.Underline;
        if (style.Mono)
        {
            run.FontFamily = ThemeTokens.MonoFont;
            run.Foreground = ThemeTokens.Brush("NekoAccentTextBrush");
        }
        else if (style.Muted)
        {
            run.Foreground = ThemeTokens.Brush("NekoMutedBrush");
        }
        return run;
    }

    private Button CreateLinkButton(HtmlInlineAnchor anchor)
    {
        var label = new TextBlock
        {
            Text = anchor.Label,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoAccentTextBrush"),
            TextDecorations = TextDecorations.Underline,
            FontWeight = FontWeight.SemiBold,
        };
        if (anchor.Style.Mono) label.FontFamily = ThemeTokens.MonoFont;
        var button = new Button
        {
            Content = label,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            MinHeight = 0,
            MinWidth = 0,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Classes = { "md-html-link" },
        };
        ToolTip.SetTip(button, anchor.Url);
        string target = anchor.Url;
        button.Click += (_, _) => _openLink(target);
        return button;
    }

    private void AppendInlineNodes(IReadOnlyList<HtmlNode> nodes, InlineBuffer buffer, HtmlTextStyle style, RenderContext context)
    {
        foreach (HtmlNode node in nodes)
        {
            if (node is HtmlText text)
            {
                buffer.AddText(text.Text, style);
                continue;
            }
            if (node is HtmlElement element) AppendInlineElement(element, buffer, style, context);
        }
    }

    private void AppendInlineElement(HtmlElement element, InlineBuffer buffer, HtmlTextStyle style, RenderContext context)
    {
        string tag = element.Tag;
        if (HtmlParser.OpaqueSkipTags.Contains(tag)) return;
        switch (tag)
        {
            case "br": buffer.AddBreak(); return;
            case "img": AppendImage(element, buffer, style); return;
            case "a":
                AppendAnchor(element, buffer, style, context);
                return;
            case "b":
            case "strong":
                AppendInlineNodes(element.Children, buffer, style with { Bold = true }, context);
                return;
            case "i":
            case "em":
            case "cite":
            case "var":
            case "dfn":
                AppendInlineNodes(element.Children, buffer, style with { Italic = true }, context);
                return;
            case "u":
            case "ins":
                AppendInlineNodes(element.Children, buffer, style with { Underline = true }, context);
                return;
            case "s":
            case "strike":
            case "del":
                AppendInlineNodes(element.Children, buffer, style with { Strike = true }, context);
                return;
            case "code":
            case "kbd":
            case "samp":
            case "tt":
                AppendInlineNodes(element.Children, buffer, style with { Mono = true }, context);
                return;
            default:
                // 未知标签按透明行内容器递归处理；块标签若出现在行内上下文，前后留一个折叠空格。
                if (BlockTags.Contains(tag)) buffer.AddText(" ", style);
                AppendInlineNodes(element.Children, buffer, style, context);
                if (BlockTags.Contains(tag)) buffer.AddText(" ", style);
                return;
        }
    }

    private static void AppendImage(HtmlElement element, InlineBuffer buffer, HtmlTextStyle style)
    {
        string alt = NormalizeWhitespace(element.Attribute("alt") ?? string.Empty);
        if (HtmlUrlPolicy.TryResolveHttpUrl(element.Attribute("src"), out string url))
        {
            buffer.AddImage(url, alt);
            return;
        }
        string label = alt.Length == 0 ? "[图片]" : "[图片：" + alt + "]";
        buffer.AddText(label, style with { Muted = true });
    }

    private void AppendAnchor(HtmlElement element, InlineBuffer buffer, HtmlTextStyle style, RenderContext context)
    {
        if (HtmlUrlPolicy.TryResolveHttpUrl(element.Attribute("href"), out string url))
        {
            string label = CollectPlainText(element);
            if (label.Length == 0) label = url;
            buffer.AddAnchor(label, url, style);
            return;
        }
        AppendInlineNodes(element.Children, buffer, style, context);
    }

    private static string CollectPlainText(HtmlElement element)
    {
        var text = new StringBuilder();
        void Walk(HtmlNode node)
        {
            if (node is HtmlText raw) { text.Append(raw.Text); return; }
            if (node is not HtmlElement child) return;
            if (HtmlParser.OpaqueSkipTags.Contains(child.Tag)) return;
            if (child.Tag == "br") { text.Append(' '); return; }
            if (child.Tag == "img") { text.Append(' ').Append(child.Attribute("alt") ?? string.Empty).Append(' '); return; }
            foreach (HtmlNode grandchild in child.Children) Walk(grandchild);
        }
        foreach (HtmlNode child in element.Children) Walk(child);
        return NormalizeWhitespace(text.ToString());
    }

    private static string NormalizeWhitespace(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var result = new StringBuilder(value.Length);
        bool space = false;
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                if (result.Length > 0) space = true;
            }
            else
            {
                if (space) { result.Append(' '); space = false; }
                result.Append(c);
            }
        }
        return result.ToString();
    }

    private static TextAlignment ResolveAlignment(HtmlElement element, TextAlignment inherited)
    {
        string? value = element.Attribute("align");
        string? inline = element.Attribute("style");
        if (!string.IsNullOrEmpty(inline))
        {
            foreach (string declaration in inline.Split(';'))
            {
                int colon = declaration.IndexOf(':');
                if (colon <= 0) continue;
                if (!declaration[..colon].Trim().Equals("text-align", StringComparison.OrdinalIgnoreCase)) continue;
                value = declaration[(colon + 1)..];
            }
        }
        return (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "center" or "middle" => TextAlignment.Center,
            "right" or "end" => TextAlignment.Right,
            "left" or "start" => TextAlignment.Left,
            _ => inherited,
        };
    }

    private void RenderList(HtmlElement list, StackPanel target, HtmlTextStyle style, RenderContext context, int depth)
    {
        bool ordered = list.Tag == "ol";
        int number = 1;
        if (ordered && int.TryParse(list.Attribute("start")?.Trim(), out int start)) number = start;
        foreach (HtmlNode node in list.Children)
        {
            if (node is not HtmlElement child) continue;
            if (child.Tag == "li")
            {
                string marker = ordered ? number++.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." : depth % 3 == 0 ? "•" : depth % 3 == 1 ? "◦" : "▪";
                RenderListItem(child, marker, target, style, context, depth);
            }
            else if (child.Tag is "ul" or "ol")
            {
                RenderList(child, target, style, context, depth + 1);
            }
        }
    }

    private void RenderListItem(HtmlElement item, string marker, StackPanel target, HtmlTextStyle style, RenderContext context, int depth)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("24,*"),
            Margin = new Thickness(Math.Min(depth, 8) * 16, 0, 0, 0),
        };
        var markerText = new TextBlock
        {
            Text = marker,
            Classes = { "md-body", "md-marker", "md-doc-marker" },
            VerticalAlignment = VerticalAlignment.Top,
        };
        row.Children.Add(markerText);
        var content = new StackPanel { Spacing = 4 };
        RenderBlocks(item.Children, content, style, context with { ListDepth = depth + 1, Quote = context.Quote });
        Grid.SetColumn(content, 1);
        row.Children.Add(content);
        target.Children.Add(row);
    }

    private void RenderPreformatted(HtmlElement element, StackPanel target)
    {
        string raw = CollectRawText(element.Children).Replace("\r\n", "\n").Replace('\r', '\n');
        if (raw.StartsWith('\n')) raw = raw[1..];
        raw = raw.TrimEnd('\n');
        if (raw.Trim().Length == 0) return;
        string language = "code";
        foreach (HtmlElement code in element.Children.OfType<HtmlElement>().Where(e => e.Tag == "code"))
        {
            string? cls = code.Attribute("class");
            if (!string.IsNullOrWhiteSpace(cls))
            {
                foreach (string token in cls.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token.StartsWith("language-", StringComparison.OrdinalIgnoreCase) && token.Length > 9) { language = token[9..]; break; }
                }
            }
        }
        var codeBlock = new TextBlock { Classes = { "md-code", "md-doc-code", "md-html-code" }, Text = raw, TextWrapping = TextWrapping.NoWrap };
        Control scrolling = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = codeBlock,
        };
        Control body = scrolling;
        if (_onCopy is not null)
        {
            var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            head.Children.Add(new TextBlock { Classes = { "md-code-lang", "md-doc-code-lang", "md-html-code-lang" }, Text = language, VerticalAlignment = VerticalAlignment.Center });
            var copy = new Button { Classes = { "md-mini" }, Content = "复制" };
            string codeText = raw;
            copy.Click += (_, _) => _onCopy(codeText);
            Grid.SetColumn(copy, 1);
            head.Children.Add(copy);
            var stack = new StackPanel { Spacing = 7 };
            stack.Children.Add(head);
            stack.Children.Add(scrolling);
            body = stack;
        }
        target.Children.Add(new Border { Classes = { "md-code-card", "md-doc-code-card", "md-html-code-card" }, Child = body });
    }

    private static string CollectRawText(IReadOnlyList<HtmlNode> nodes)
    {
        var text = new StringBuilder();
        void Walk(HtmlNode node)
        {
            if (node is HtmlText raw) { text.Append(raw.Text); return; }
            if (node is not HtmlElement element) return;
            if (element.Tag == "br") { text.Append('\n'); return; }
            foreach (HtmlNode child in element.Children) Walk(child);
        }
        foreach (HtmlNode node in nodes) Walk(node);
        return text.ToString();
    }

    private void RenderTable(HtmlElement table, StackPanel target, HtmlTextStyle style, RenderContext context)
    {
        foreach (HtmlNode child in table.Children)
        {
            if (child is not HtmlElement { Tag: "caption" } caption) continue;
            var buffer = new InlineBuffer();
            AppendInlineNodes(caption.Children, buffer, style, context);
            buffer.TrimTrailingBreaks();
            if (buffer.IsEmpty) continue;
            var text = new TextBlock { Classes = { "md-doc-caption", "md-html-caption" }, TextWrapping = TextWrapping.Wrap, TextAlignment = ResolveAlignment(caption, context.Alignment) };
            FillTextBlock(text, buffer);
            target.Children.Add(text);
        }

        var rows = new List<(HtmlElement Row, bool Header)>();
        CollectRows(table, rows, false);
        if (rows.Count == 0) return;
        int columns = 0;
        foreach ((HtmlElement row, _) in rows)
        {
            int count = 0;
            foreach (HtmlElement cell in row.Children.OfType<HtmlElement>().Where(e => e.Tag is "td" or "th")) count += Math.Min(32, ParseSpan(cell.Attribute("colspan")));
            columns = Math.Max(columns, count);
        }
        columns = Math.Clamp(columns, 1, 32);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(',', Stars(columns))) };
        int rowIndex = 0;
        foreach ((HtmlElement row, bool inHead) in rows)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            int column = 0;
            foreach (HtmlElement cell in row.Children.OfType<HtmlElement>().Where(e => e.Tag is "td" or "th"))
            {
                if (column >= columns) break;
                int span = Math.Min(ParseSpan(cell.Attribute("colspan")), columns - column);
                var buffer = new InlineBuffer();
                AppendInlineNodes(cell.Children, buffer, style, context);
                buffer.TrimTrailingBreaks();
                if (!buffer.IsEmpty)
                {
                    var text = new TextBlock
                    {
                        Classes = { "md-table-cell", "md-doc-table-cell", "md-html-table-cell" },
                        TextWrapping = TextWrapping.Wrap,
                        TextAlignment = ResolveAlignment(cell, context.Alignment),
                    };
                    if (inHead || cell.Tag == "th")
                    {
                        text.Classes.Add("md-table-head");
                        text.Classes.Add("md-doc-table-head");
                    }
                    FillTextBlock(text, buffer);
                    Grid.SetRow(text, rowIndex);
                    Grid.SetColumn(text, column);
                    if (span > 1) Grid.SetColumnSpan(text, span);
                    grid.Children.Add(text);
                }
                column += span;
            }
            rowIndex++;
        }
        if (grid.Children.Count == 0) return;
        target.Children.Add(new Border { Classes = { "md-table-card", "md-doc-table-card", "md-html-table-card" }, Child = grid });
    }

    private static void CollectRows(HtmlElement parent, List<(HtmlElement Row, bool Header)> rows, bool inHead)
    {
        foreach (HtmlNode node in parent.Children)
        {
            if (node is not HtmlElement child) continue;
            if (child.Tag == "tr") rows.Add((child, inHead));
            else if (child.Tag is "thead" or "tbody" or "tfoot") CollectRows(child, rows, child.Tag == "thead");
        }
    }

    private static int ParseSpan(string? raw) => int.TryParse(raw?.Trim(), out int value) ? Math.Clamp(value, 1, 32) : 1;

    private static IEnumerable<string> Stars(int count)
    {
        for (int i = 0; i < count; i++) yield return "*";
    }
}
