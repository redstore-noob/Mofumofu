using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Controls.Html;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>原生 HTML 文档渲染器：结构 / 样式映射、危险内容隔离、URL 白名单、解析边界与 CurseForge 原始富文本保留。</summary>
[Trait("Category", "UI")]
public sealed class HtmlDocumentRenderingTests
{
    private static Window Host(Control content, double width = 1400, double height = 900)
    {
        var window = new Window { Width = width, Height = height, Content = content };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static string InlineText(TextBlock block)
    {
        if (block.Inlines is not { Count: > 0 } inlines) return block.Text ?? string.Empty;
        var text = new StringBuilder();
        foreach (Inline inline in inlines) AppendInlineText(inline, text);
        return text.ToString();
    }

    private static void AppendInlineText(Inline inline, StringBuilder text)
    {
        switch (inline)
        {
            case Run run: text.Append(run.Text); break;
            case Span span: foreach (Inline child in span.Inlines) AppendInlineText(child, text); break;
            case InlineUIContainer { Child: TextBlock label }: text.Append(label.Text); break;
            case InlineUIContainer { Child: Button { Content: TextBlock label } }: text.Append(label.Text); break;
            case LineBreak: text.Append('\n'); break;
        }
    }

    private static List<Run> Runs(TextBlock block) => block.Inlines?.OfType<Run>().ToList() ?? [];

    private static List<TextBlock> Texts(Visual root, string cls) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Classes.Contains(cls)).ToList();

    private static List<Border> Borders(Visual root, string cls) =>
        root.GetVisualDescendants().OfType<Border>().Where(border => border.Classes.Contains(cls)).ToList();

    [Fact]
    public void Html_document_renders_native_headings_inline_styles_lists_code_tables_and_quotes()
    {
        HeadlessUi.Run(() =>
        {
            const string html = """
                <!doctype html>
                <html><head><title>不应该显示的网页标题</title><style>p { color: red; }</style></head>
                <body>
                <h1>主标题 &amp; 概览</h1>
                <h2>二级 <em>强调</em></h2>
                <p style="text-align:center">第一行<br>第二行 <strong>粗体</strong> <i>斜体</i> <u>下划线</u> <s>删除</s> <code>inline()</code> <a href="https://example.com/docs?a=1&amp;b=2" onclick="evil()">查看<strong>文档</strong></a></p>
                <blockquote><p>引用 <b>重点</b></p></blockquote>
                <ul><li>一<ul><li>嵌套</li></ul></li></ul>
                <ol start="3"><li>三</li></ol>
                <pre><code class="language-csharp">var html = &quot;&lt;b&gt;&quot;;
                  return html;</code></pre>
                <table><caption>数据表</caption><thead><tr><th>名称</th><th>值</th></tr></thead><tbody><tr><td>Alpha</td><td>1</td></tr><tr><td colspan="1">Beta</td><td>2</td></tr></tbody></table>
                <figure><img src="javascript:alert(1)" alt="坏图"><figcaption>图注说明</figcaption></figure>
                <details><summary>展开更多</summary><p>更多说明段落</p></details>
                <hr>
                </body></html>
                """;
            var opened = new List<string>();
            var copied = new List<string>();
            Control rendered = MofuHtmlDocument.Render(html, text => copied.Add(text), url => opened.Add(url));
            Window window = Host(rendered);
            try
            {
                StackPanel host = Assert.IsType<StackPanel>(rendered);
                Assert.Contains("md-doc", host.Classes);
                Assert.Contains("md-html", host.Classes);
                Assert.Equal(11, host.Spacing);

                TextBlock h1 = Assert.Single(Texts(rendered, "md-doc-h1"));
                Assert.Equal("主标题 & 概览", InlineText(h1));
                Assert.Equal(21, h1.FontSize);
                Assert.Equal(FontWeight.SemiBold, h1.FontWeight);
                TextBlock h2 = Assert.Single(Texts(rendered, "md-doc-h2"));
                Assert.Equal("二级 强调", InlineText(h2));
                Assert.Equal(16, h2.FontSize);
                Assert.Single(Borders(rendered, "md-doc-h2-wrap"));
                Assert.Equal(FontStyle.Italic, Runs(h2).Single(run => run.Text?.Trim() == "强调").FontStyle);
                Assert.DoesNotContain("不应该显示的网页标题", string.Join("\n", Texts(rendered, "md-doc-body").Select(InlineText)));

                TextBlock paragraph = Assert.Single(Texts(rendered, "md-doc-body"), block => InlineText(block).StartsWith("第一行", StringComparison.Ordinal));
                Assert.Equal(TextAlignment.Center, paragraph.TextAlignment);
                Assert.Equal(13.5, paragraph.FontSize);
                Assert.Equal(23, paragraph.LineHeight);
                Assert.Equal("第一行\n第二行 粗体 斜体 下划线 删除 inline() 查看文档", InlineText(paragraph));
                List<Run> runs = Runs(paragraph);
                Assert.Equal(FontWeight.SemiBold, runs.Single(run => run.Text?.Trim() == "粗体").FontWeight);
                Assert.Equal(FontStyle.Italic, runs.Single(run => run.Text?.Trim() == "斜体").FontStyle);
                Assert.NotNull(runs.Single(run => run.Text?.Trim() == "下划线").TextDecorations);
                Assert.NotNull(runs.Single(run => run.Text?.Trim() == "删除").TextDecorations);
                Run mono = runs.Single(run => run.Text?.Trim() == "inline()");
                Assert.NotNull(mono.FontFamily);
                Assert.NotNull(mono.Foreground);

                Button link = Assert.Single(rendered.GetVisualDescendants().OfType<Button>(), button => button.Classes.Contains("md-html-link"));
                TextBlock linkLabel = Assert.IsType<TextBlock>(link.Content);
                Assert.Equal("查看文档", linkLabel.Text);
                Assert.NotNull(linkLabel.TextDecorations);
                Assert.Equal("https://example.com/docs?a=1&b=2", ToolTip.GetTip(link));
                link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["https://example.com/docs?a=1&b=2"], opened);

                Border quoteCard = Assert.Single(Borders(rendered, "md-doc-quote-card"));
                Assert.Equal(3, quoteCard.BorderThickness.Left);
                Assert.NotNull(quoteCard.BorderBrush);
                TextBlock quote = Assert.Single(Texts(rendered, "md-doc-quote"));
                Assert.Equal("引用 重点", InlineText(quote));
                Assert.Equal(FontWeight.SemiBold, Runs(quote).Single(run => run.Text?.Trim() == "重点").FontWeight);
                Assert.Equal(13, quote.FontSize);

                Assert.Equal(["•", "◦", "3."], Texts(rendered, "md-doc-marker").Select(block => block.Text ?? string.Empty).ToArray());
                List<TextBlock> bodyTexts = Texts(rendered, "md-doc-body");
                Assert.Contains(bodyTexts, block => InlineText(block) == "一");
                Assert.Contains(bodyTexts, block => InlineText(block) == "嵌套");
                Assert.Contains(bodyTexts, block => InlineText(block) == "三");

                TextBlock code = Assert.Single(Texts(rendered, "md-html-code"));
                Assert.Equal("var html = \"<b>\";\n  return html;", code.Text);
                Assert.Equal(TextWrapping.NoWrap, code.TextWrapping);
                Assert.Equal("csharp", Assert.Single(Texts(rendered, "md-html-code-lang")).Text);
                Button copy = Assert.Single(rendered.GetVisualDescendants().OfType<Button>(), button => button.Classes.Contains("md-mini"));
                copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["var html = \"<b>\";\n  return html;"], copied);

                Assert.Equal(["数据表", "图注说明"], Texts(rendered, "md-html-caption").Select(InlineText).ToArray());
                List<TextBlock> cells = Texts(rendered, "md-html-table-cell");
                Assert.Equal(["名称", "值", "Alpha", "1", "Beta", "2"], cells.Select(InlineText).ToArray());
                Assert.All(cells.Take(2), cell => Assert.Contains("md-table-head", cell.Classes));
                Assert.All(cells.Skip(2), cell => Assert.DoesNotContain("md-table-head", cell.Classes));
                Border tableCard = Assert.Single(Borders(rendered, "md-html-table-card"));
                Grid grid = Assert.IsType<Grid>(tableCard.Child);
                Assert.Equal(2, grid.ColumnDefinitions.Count);
                Assert.Equal(3, grid.RowDefinitions.Count);
                Assert.Equal(6, grid.Children.Count);

                TextBlock caption = Assert.Single(Texts(rendered, "md-doc-caption"), block => InlineText(block) == "图注说明");
                Assert.Equal("图注说明", InlineText(caption));
                Assert.Equal(12, caption.FontSize);
                Assert.Contains(bodyTexts, block => InlineText(block) == "[图片：坏图]");
                Assert.Empty(rendered.GetVisualDescendants().OfType<Image>());

                Assert.Contains(bodyTexts, block => InlineText(block) == "更多说明段落");
                TextBlock summary = Assert.Single(bodyTexts, block => InlineText(block) == "展开更多");
                Assert.Equal(FontWeight.SemiBold, Runs(summary).Single().FontWeight);
                Border rule = Assert.Single(Borders(rendered, "md-html-rule"));
                Assert.Equal(1, rule.Height);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Html_document_ignores_active_content_event_handlers_and_dangerous_urls()
    {
        HeadlessUi.Run(() =>
        {
            const string html = """
                <style>body { background: url(javascript:alert('CSS')) }</style>
                <script>window.evil = 'SCRIPT_EXECUTED'</script>
                <iframe src="https://evil.example/">FRAME_FALLBACK</iframe>
                <svg><script>SVG_PAYLOAD</script><a href="javascript:alert(1)">SVG_LINK</a></svg>
                <form action="https://evil.example/"><input value="FORM_SECRET"><button>发送</button><textarea>TEXTAREA_SECRET</textarea></form>
                <object data="https://evil.example/x">OBJECT_SECRET</object><embed src="https://evil.example/y"><noscript>NOSCRIPT_SECRET</noscript><template>TEMPLATE_SECRET</template>
                <p class="md-doc-h1" onclick="EVENT_ATTR" onmouseover="EVENT_ATTR" style="background:url(javascript:alert(1));text-align:right">安全 <b>正文</b></p>
                <p><a href="javascript:alert(1)" onclick="EVENT_ATTR">危险链接</a> <a href="data:text/html,&lt;script&gt;alert(1)&lt;/script&gt;">数据链接</a> <a href="file:///C:/Windows/win.ini">本地文件</a> <a href="https://user:pass@example.com/secret">带凭据</a></p>
                <p><a href="https://example.com/ok" onmouseover="EVENT_ATTR" target="_blank">安全链接</a></p>
                <p><img src="file:///C:/secret.png" alt="本地图片"> <img src="data:image/png;base64,AAAA" alt="数据图片"> <img src="https://user:pass@example.com/a.png" alt="凭据图片"></p>
                <p>保留<custom-tag data-x="1">自定义</custom-tag>内容</p>
                """;
            var opened = new List<string>();
            Control rendered = MofuHtmlDocument.Render(html, openLink: url => opened.Add(url));
            Window window = Host(rendered);
            try
            {
                List<TextBlock> allBlocks = rendered.GetVisualDescendants().OfType<TextBlock>().ToList();
                string visible = string.Join("\n", allBlocks.Select(InlineText));
                foreach (string forbidden in new[] { "SCRIPT_EXECUTED", "SVG_PAYLOAD", "SVG_LINK", "FRAME_FALLBACK", "FORM_SECRET", "TEXTAREA_SECRET", "OBJECT_SECRET", "NOSCRIPT_SECRET", "TEMPLATE_SECRET", "EVENT_ATTR", "CSS", "alert(1)" })
                {
                    Assert.DoesNotContain(forbidden, visible);
                }
                Assert.DoesNotContain(allBlocks, block => block.Text is "发送");
                Assert.DoesNotContain(rendered.GetVisualDescendants().OfType<TextBox>(), _ => true);

                TextBlock paragraph = Assert.Single(Texts(rendered, "md-doc-body"), block => InlineText(block).StartsWith("安全 正文", StringComparison.Ordinal));
                Assert.Equal(TextAlignment.Right, paragraph.TextAlignment);
                Assert.DoesNotContain("md-doc-h1", paragraph.Classes);
                Assert.Equal(FontWeight.SemiBold, Runs(paragraph).Single(run => run.Text?.Trim() == "正文").FontWeight);
                Assert.Contains("保留自定义内容", InlineText(Assert.Single(Texts(rendered, "md-doc-body"), block => InlineText(block).StartsWith("保留", StringComparison.Ordinal))));

                foreach (string plainLabel in new[] { "危险链接", "数据链接", "本地文件", "带凭据" })
                {
                    Assert.Contains(allBlocks, block => InlineText(block).Contains(plainLabel, StringComparison.Ordinal));
                }
                Button link = Assert.Single(rendered.GetVisualDescendants().OfType<Button>());
                Assert.Contains("md-html-link", link.Classes);
                Assert.Equal("安全链接", Assert.IsType<TextBlock>(link.Content).Text);
                Assert.Equal("https://example.com/ok", ToolTip.GetTip(link));
                link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["https://example.com/ok"], opened);

                Assert.Empty(rendered.GetVisualDescendants().OfType<HtmlRemoteImage>());
                Assert.Contains("[图片：本地图片]", visible);
                Assert.Contains("[图片：数据图片]", visible);
                Assert.Contains("[图片：凭据图片]", visible);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Html_images_are_created_as_lazy_placeholders_and_never_loaded_before_attach()
    {
        HeadlessUi.Run(() =>
        {
            Control rendered = MofuHtmlDocument.Render("<p>前 <img src=\"https://example.com/example.png\" alt=\"示例图\"> 后</p>");
            StackPanel panel = Assert.IsType<StackPanel>(rendered);
            TextBlock paragraph = Assert.IsType<TextBlock>(Assert.Single(panel.Children));
            InlineUIContainer host = Assert.Single(paragraph.Inlines!.OfType<InlineUIContainer>());
            HtmlRemoteImage image = Assert.IsType<HtmlRemoteImage>(host.Child);
            Assert.Contains("md-html-image", image.Classes);
            Assert.Equal(560, image.MaxWidth);
            // 尚未挂到窗口：不发起下载，占位替代文字与隐藏的位图容器都在。
            StackPanel content = Assert.IsType<StackPanel>(image.Child);
            Assert.Equal(2, content.Children.Count);
            TextBlock placeholder = Assert.IsType<TextBlock>(content.Children[0]);
            Assert.Equal("图片：示例图", placeholder.Text);
            Assert.False(Assert.IsType<Image>(content.Children[1]).IsVisible);
            Assert.Contains(HtmlParser.Parse("<p>前 <img src=\"https://example.com/a.png\"> 后</p>").Children.OfType<HtmlElement>().Single(element => element.Tag == "p").Children.OfType<HtmlElement>(), element => element.Tag == "img");
        });
    }

    [Fact]
    public void Html_url_policy_allows_only_http_and_https_without_embedded_credentials()
    {
        Assert.True(HtmlUrlPolicy.TryResolveHttpUrl(" https://example.com/a?x=1&y=2 ", out string web));
        Assert.Equal("https://example.com/a?x=1&y=2", web);
        Assert.True(HtmlUrlPolicy.TryResolveHttpUrl("HTTP://example.com/image.png", out string plain));
        Assert.Equal("http://example.com/image.png", plain);
        foreach (string? invalid in new[] { null, "", "   ", "javascript:alert(1)", "JaVaScRiPt:alert(1)", "data:image/png;base64,AAAA", "file:///C:/secret.png", "//example.com/a", "/relative/path", "ftp://example.com/a", "mailto:a@example.com", "https://user:pass@example.com/", "https://example.com/a\nnext", "not a url" })
        {
            Assert.False(HtmlUrlPolicy.TryResolveHttpUrl(invalid, out string resolved), "应拒绝不安全的地址：" + (invalid ?? "<null>"));
            Assert.Equal(string.Empty, resolved);
        }
    }

    [Fact]
    public void Html_parser_is_tolerant_bounded_and_curseforge_keeps_rich_markup()
    {
        HtmlElement root = HtmlParser.Parse("<p>第一段<p>第二段<ul><li>A<li>B</ul>");
        List<HtmlElement> top = root.Children.OfType<HtmlElement>().ToList();
        Assert.Equal(["p", "p", "ul"], top.Select(element => element.Tag).ToArray());
        HtmlElement list = top[2];
        Assert.Equal(2, list.Children.OfType<HtmlElement>().Count(element => element.Tag == "li"));

        HtmlElement bounded = HtmlParser.Parse(new string('x', HtmlParser.MaxInputLength + 50));
        Assert.Equal(HtmlParser.MaxInputLength, Assert.IsType<HtmlText>(Assert.Single(bounded.Children)).Text.Length);
        HtmlElement deep = HtmlParser.Parse(string.Concat(Enumerable.Repeat("<div>", 200)) + "深处" + string.Concat(Enumerable.Repeat("</div>", 200)));
        Assert.Equal(HtmlParser.MaxDepth + 1, MeasureDepth(deep));
        HtmlElement many = HtmlParser.Parse(string.Concat(Enumerable.Repeat("<span>x</span>", 20_000)));
        Assert.Equal(HtmlParser.MaxNodes + 1, CountNodes(many));

        const string raw = "<h2>标题</h2><p onclick=\"x()\">正文 &amp; <b>粗体</b></p><ul><li>一</li></ul>";
        Assert.Equal(raw, CurseForgeHtml.ToDocumentHtml(raw));
        Assert.Null(CurseForgeHtml.ToDocumentHtml(null));
        Assert.Null(CurseForgeHtml.ToDocumentHtml("   "));
        Assert.Null(CurseForgeHtml.ToDocumentHtml("<script>alert('x')</script><style>p{color:red}</style>"));
        Assert.Null(CurseForgeHtml.ToDocumentHtml("<p> &nbsp; </p><img src=\"javascript:alert(1)\" alt=\"坏图\">"));
        Assert.NotNull(CurseForgeHtml.ToDocumentHtml("<p><img src=\"https://example.com/a.png\" alt=\"示意图\"></p>"));
        Assert.False(new ResourceInfoSnapshot().BodyIsHtml);
        Assert.False(new ResourceInfoSnapshot().ChangelogIsHtml);
    }

    private static int MeasureDepth(HtmlElement element)
    {
        int max = 0;
        foreach (HtmlElement child in element.Children.OfType<HtmlElement>()) max = Math.Max(max, MeasureDepth(child));
        return max + 1;
    }

    private static int CountNodes(HtmlNode node) => node is HtmlElement element ? 1 + element.Children.Sum(CountNodes) : 1;
}
