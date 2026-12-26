using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 资源详情 Markdown 排版回归：文档模式（document: true）的标题层级、段落节奏、列表缩进/任务项、链接/行内代码样式、
/// 代码块/表格/引用/分隔线控件类与真实生效的样式，HTML 降级，以及聊天模式保持紧凑排版且不处理 HTML。
/// </summary>
[Trait("Category", "UI")]
public sealed class DownloadDetailMarkdownTests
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

    private static string InlineText(TextBlock block) =>
        block.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Run>().Select(run => run.Text ?? string.Empty))
            : block.Text ?? string.Empty;

    private static List<TextBlock> Texts(Visual root, string cls) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Classes.Contains(cls)).ToList();

    private static List<Border> Borders(Visual root, string cls) =>
        root.GetVisualDescendants().OfType<Border>().Where(border => border.Classes.Contains(cls)).ToList();

    [Fact]
    public void Document_markdown_renders_clear_heading_hierarchy_lists_links_and_rules()
    {
        HeadlessUi.Run(() =>
        {
            Control rendered = MofuMarkdown.Render("""
                # Fabric API

                Essential hooks for modding with Fabric.

                ## Using Fabric API to play with mods

                The downloaded jar file should be placed in your `mods` folder.

                ### 子标题

                正文 **粗体** 与 *斜体* 与 ~~删除~~ 与 [Fabric Loader](https://github.com/FabricMC/fabric-loader)。

                - 条目一
                - 条目二
                  - 嵌套条目
                    - 更深条目
                  - 第二嵌套
                - 条目三

                3. 第三步
                4. 第四步

                - [ ] 未完成
                - [x] 已完成

                > 提示：这是一段引用
                > 第二行引用

                ---
                """, document: true);
            Window window = Host(rendered);
            try
            {
                StackPanel host = Assert.IsType<StackPanel>(rendered);
                Assert.Contains("md-doc", host.Classes);
                Assert.Equal(11, host.Spacing);

                TextBlock h1 = Assert.Single(Texts(rendered, "md-doc-h1"));
                Assert.Equal("Fabric API", InlineText(h1));
                Assert.Equal(21, h1.FontSize);
                Assert.Equal(29, h1.LineHeight);
                Assert.Equal(FontWeight.SemiBold, h1.FontWeight);
                Assert.NotNull(h1.Foreground);
                Assert.True(h1.Margin.Top >= 10, "一级标题应有明显的顶部留白");

                TextBlock h2 = Assert.Single(Texts(rendered, "md-doc-h2"));
                Assert.Equal("Using Fabric API to play with mods", InlineText(h2));
                Assert.Equal(16, h2.FontSize);
                Assert.Equal(24, h2.LineHeight);
                Assert.Equal(FontWeight.SemiBold, h2.FontWeight);
                Border h2Wrap = Assert.Single(Borders(rendered, "md-doc-h2-wrap"));
                Assert.Equal(1, h2Wrap.BorderThickness.Bottom);
                Assert.Equal(0, h2Wrap.BorderThickness.Top);
                Assert.NotNull(h2Wrap.BorderBrush);
                Assert.Equal(6, h2Wrap.Padding.Bottom);

                TextBlock h3 = Assert.Single(Texts(rendered, "md-doc-h3"));
                Assert.Equal("子标题", InlineText(h3));
                Assert.Equal(14.5, h3.FontSize);
                Assert.Equal(22, h3.LineHeight);
                Assert.Equal(FontWeight.SemiBold, h3.FontWeight);
                Assert.NotNull(h3.Foreground);

                // 正文段落：13.5 / 行高 23，明显大于旧版 13/21，并与标题形成层级差。
                List<TextBlock> bodies = Texts(rendered, "md-doc-body").Where(t => !t.Classes.Contains("md-marker")).ToList();
                Assert.NotEmpty(bodies);
                Assert.All(bodies, text =>
                {
                    Assert.Equal(13.5, text.FontSize);
                    Assert.Equal(23, text.LineHeight);
                });
                Assert.True(h1.FontSize > h2.FontSize && h2.FontSize > h3.FontSize && h3.FontSize > bodies[0].FontSize,
                    "标题字号应形成 21 > 16 > 14.5 > 13.5 的层级");

                TextBlock modsParagraph = Assert.Single(bodies, t => InlineText(t).Contains("downloaded jar", StringComparison.Ordinal));
                Run inlineCode = Assert.Single(modsParagraph.Inlines!.OfType<Run>(), r => (r.Text ?? string.Empty) == "mods");
                Assert.NotNull(inlineCode.Foreground);
                Assert.NotNull(inlineCode.FontFamily);

                TextBlock prose = Assert.Single(bodies, t => InlineText(t).Contains("正文", StringComparison.Ordinal));
                List<Run> runs = prose.Inlines!.OfType<Run>().ToList();
                Run bold = Assert.Single(runs, r => (r.Text ?? string.Empty) == "粗体");
                Assert.Equal(FontWeight.SemiBold, bold.FontWeight);
                Run italic = Assert.Single(runs, r => (r.Text ?? string.Empty) == "斜体");
                Assert.Equal(FontStyle.Italic, italic.FontStyle);
                Run crossed = Assert.Single(runs, r => (r.Text ?? string.Empty) == "删除");
                Assert.NotNull(crossed.TextDecorations);

                Run link = Assert.Single(runs, r => (r.Text ?? string.Empty) == "Fabric Loader");
                Assert.NotNull(link.Foreground);
                Assert.NotNull(link.TextDecorations);
                Assert.Equal(FontWeight.SemiBold, link.FontWeight);
                Assert.DoesNotContain(runs, r => (r.Text ?? string.Empty).Contains("github.com", StringComparison.OrdinalIgnoreCase));
                string proseText = string.Concat(runs.Select(r => r.Text ?? string.Empty));
                Assert.Contains("正文 粗体 与 斜体 与 删除 与 Fabric Loader。", proseText);

                // 无序 + 嵌套列表：• / ◦ / ▪ 按层级缩进 0 / 18 / 36，有序列表保留原编号，任务列表用 ☐ / ☑。
                List<TextBlock> markers = Texts(rendered, "md-doc-marker");
                Assert.Equal(new[] { "•", "•", "◦", "▪", "◦", "•", "3.", "4.", "☐", "☑" }, markers.Select(m => m.Text ?? string.Empty).ToArray());
                Assert.All(markers, marker =>
                {
                    Assert.Equal(13, marker.FontSize);
                    Assert.Equal(23, marker.LineHeight);
                    Assert.NotNull(marker.Foreground);
                });
                int[] expectedLeft = [0, 0, 18, 36, 18, 0, 0, 0, 0, 0];
                for (int i = 0; i < markers.Count; i++)
                {
                    Grid row = Assert.IsType<Grid>(markers[i].GetVisualParent());
                    Assert.Equal(expectedLeft[i], row.Margin.Left);
                }
                Assert.Contains("md-check", markers[8].Classes);
                Assert.Contains("md-check", markers[9].Classes);
                Assert.Contains("md-check-done", markers[9].Classes);
                Assert.DoesNotContain("md-check-done", markers[8].Classes);

                TextBlock ordered = Assert.Single(bodies, t => InlineText(t).StartsWith("第三步", StringComparison.Ordinal));
                Assert.Equal("第三步", InlineText(ordered));
                Assert.Equal("第三步", InlineText(Assert.Single(bodies, t => InlineText(t).StartsWith("第三步", StringComparison.Ordinal))));
                Assert.Equal("第四步", InlineText(Assert.Single(bodies, t => InlineText(t).StartsWith("第四步", StringComparison.Ordinal))));
                Assert.Equal("未完成", InlineText(Assert.Single(bodies, t => InlineText(t).StartsWith("未完成", StringComparison.Ordinal))));
                Assert.Equal("已完成", InlineText(Assert.Single(bodies, t => InlineText(t).StartsWith("已完成", StringComparison.Ordinal))));

                TextBlock quote = Assert.Single(Texts(rendered, "md-doc-quote"));
                Assert.Equal(13, quote.FontSize);
                Assert.Equal(22, quote.LineHeight);
                Assert.NotNull(quote.Foreground);
                Assert.Contains("提示：这是一段引用", InlineText(quote));
                Assert.Contains("第二行引用", InlineText(quote));
                Border quoteCard = Assert.Single(Borders(rendered, "md-doc-quote-card"));
                Assert.Equal(3, quoteCard.BorderThickness.Left);
                Assert.NotNull(quoteCard.Background);

                Border rule = Assert.Single(Borders(rendered, "md-doc-rule"));
                Assert.Equal(1, rule.Height);
                Assert.NotNull(rule.Background);
                Assert.True(rule.Bounds.Height >= 1, "分隔线应有实际高度（旧样式只有 Margin 导致不可见）");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Document_markdown_renders_code_tables_and_degrades_simple_html()
    {
        HeadlessUi.Run(() =>
        {
            Control rendered = MofuMarkdown.Render("""
                ## 代码与表格

                ```csharp
                var tag = "<b>保留</b>";
                ```

                | 列 A | 列 B |
                | --- | --- |
                | 1 | 2 |

                <h2>HTML 标题</h2>
                <details><summary>更多说明</summary>
                <p>支持 <b>粗体</b>、<a href="https://example.com/a?x=1&amp;y=2">链接 &amp; 实体</a> 与 <code>inline</code>。</p>
                <ul><li>HTML 列表一</li><li>HTML 列表二</li></ul>
                <img src="https://example.com/pic.png" alt="示意图">
                </details>
                """, document: true);
            Window window = Host(rendered);
            try
            {
                // 代码块：围栏内的 HTML 原样保留，不参与降级；语言标签、等宽正文与终端卡片样式生效。
                TextBlock code = Assert.Single(Texts(rendered, "md-doc-code"));
                Assert.Equal("var tag = \"<b>保留</b>\";", code.Text);
                Assert.Equal(12.5, code.FontSize);
                Assert.Equal(20, code.LineHeight);
                Assert.NotNull(code.FontFamily);
                Assert.NotNull(code.Foreground);
                TextBlock lang = Assert.Single(Texts(rendered, "md-doc-code-lang"));
                Assert.Equal("csharp", lang.Text);
                Assert.Equal(10.5, lang.FontSize);
                Border codeCard = Assert.Single(Borders(rendered, "md-doc-code-card"));
                Assert.NotNull(codeCard.Background);
                Assert.NotNull(codeCard.BorderBrush);

                // 表格：等宽两列两行，表头加粗弱化，卡片包边。
                List<TextBlock> cells = Texts(rendered, "md-doc-table-cell");
                Assert.Equal(4, cells.Count);
                Assert.All(cells, cell => Assert.Equal(12.5, cell.FontSize));
                List<TextBlock> heads = Texts(rendered, "md-doc-table-head");
                Assert.Equal(2, heads.Count);
                Assert.All(heads, head => Assert.Equal(FontWeight.SemiBold, head.FontWeight));
                Assert.Contains(Texts(rendered, "md-doc-table-cell"), cell => cell.Text == "列 A");
                Assert.Contains(Texts(rendered, "md-doc-table-cell"), cell => cell.Text == "2");
                Assert.Single(Borders(rendered, "md-doc-table-card"));

                // HTML 降级：<h2> → 文档二级标题，<b>/<a>/<code>/<ul><li>/<img> 变成 Markdown 行内/列表/图片链接，实体解码，不残留标签。
                List<TextBlock> h2s = Texts(rendered, "md-doc-h2");
                Assert.Equal(2, h2s.Count);
                Assert.Contains(h2s, h => InlineText(h) == "HTML 标题");
                Assert.Single(Borders(rendered, "md-doc-h2-wrap"), border => InlineText((TextBlock)border.Child!) == "HTML 标题");

                List<TextBlock> docBodies = Texts(rendered, "md-doc-body").Where(t => !t.Classes.Contains("md-marker")).ToList();
                string bodyText = string.Join("\n", docBodies.Select(InlineText));
                Assert.Contains("更多说明", bodyText);
                Assert.Contains("支持 粗体、链接 & 实体 与 inline。", bodyText);
                Assert.Contains("HTML 列表一", bodyText);
                Assert.Contains("HTML 列表二", bodyText);
                Assert.Contains("图片：示意图", bodyText);
                Assert.DoesNotContain("<", bodyText);
                Assert.DoesNotContain("&amp;", bodyText);
                Assert.DoesNotContain("https://example.com/a", bodyText);
                Assert.DoesNotContain("https://example.com/pic.png", bodyText);

                List<Run> runs = docBodies.SelectMany(t => t.Inlines?.OfType<Run>() ?? Enumerable.Empty<Run>()).ToList();
                Run bold = Assert.Single(runs, r => (r.Text ?? string.Empty) == "粗体");
                Assert.Equal(FontWeight.SemiBold, bold.FontWeight);
                Run link = Assert.Single(runs, r => (r.Text ?? string.Empty) == "链接 & 实体");
                Assert.NotNull(link.Foreground);
                Assert.NotNull(link.TextDecorations);
                Run inline = Assert.Single(runs, r => (r.Text ?? string.Empty) == "inline");
                Assert.NotNull(inline.Foreground);
                Assert.NotNull(inline.FontFamily);
                Assert.Contains(docBodies, t => InlineText(t) == "图片：示意图");
                Assert.Contains(runs, r => (r.Text ?? string.Empty) == "图片：示意图");
                List<TextBlock> htmlMarkers = Texts(rendered, "md-doc-marker").Where(m => (m.Text ?? string.Empty) == "•").ToList();
                Assert.True(htmlMarkers.Count >= 2, "HTML <ul><li> 应转成无序列表项");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Chat_markdown_keeps_compact_styles_and_does_not_preprocess_html()
    {
        HeadlessUi.Run(() =>
        {
            Control rendered = MofuMarkdown.Render("""
                ### 小标题

                正文 [标签](https://example.com) 与 **粗体**

                - 项
                """);
            Window window = Host(rendered);
            try
            {
                StackPanel host = Assert.IsType<StackPanel>(rendered);
                Assert.DoesNotContain("md-doc", host.Classes);
                Assert.Equal(8, host.Spacing);

                TextBlock h3 = Assert.Single(Texts(rendered, "md-h3"));
                Assert.Equal(13, h3.FontSize);
                Assert.Equal(FontWeight.SemiBold, h3.FontWeight);
                Assert.Empty(Texts(rendered, "md-doc-h1"));
                Assert.Empty(Texts(rendered, "md-doc-body"));

                TextBlock para = Assert.Single(Texts(rendered, "md-body").Where(t => !t.Classes.Contains("md-marker") && InlineText(t).Contains("正文", StringComparison.Ordinal)));
                Assert.Equal(13, para.FontSize);
                Assert.Equal(21, para.LineHeight);
                List<Run> runs = para.Inlines!.OfType<Run>().ToList();
                Assert.Contains(runs, r => (r.Text ?? string.Empty) == "标签");
                Assert.Contains(runs, r => (r.Text ?? string.Empty).Contains("https://example.com", StringComparison.Ordinal));
                Run bold = Assert.Single(runs, r => (r.Text ?? string.Empty) == "粗体");
                Assert.Equal(FontWeight.SemiBold, bold.FontWeight);
            }
            finally
            {
                window.Close();
            }

            // 聊天消息不做 HTML 预处理：标签按字面文本显示，交给普通行内解析。
            Control raw = MofuMarkdown.Render("<b>字面 HTML</b> 与 <a href=\"https://example.com\">链接</a>");
            Window rawWindow = Host(raw);
            try
            {
                string text = string.Join("\n", Texts(raw, "md-body").Select(InlineText));
                Assert.Contains("<b>字面 HTML</b>", text);
                Assert.Contains("<a href=\"https://example.com\">链接</a>", text);
            }
            finally
            {
                rawWindow.Close();
            }
        });
    }
}
