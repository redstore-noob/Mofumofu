using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Controls.Markdown;

/// <summary>
/// 把扫描出来的节点拼成 Avalonia 控件；样式全部走 md-* 类。
/// document=true 时额外加 md-doc / md-doc-* 类并改用文档排版（资源详情介绍页与更新日志），
/// 聊天消息保持原有紧凑排版不受影响。
/// </summary>
internal static class MarkdownComposer
{
    public static Control Compose(IReadOnlyList<MdBlock> blocks, Action<string>? onCopy, bool document = false)
    {
        var host = new StackPanel { Spacing = document ? 11 : 8 };
        if (document) host.Classes.Add("md-doc");

        foreach (MdBlock block in blocks)
        {
            Control? child = block switch
            {
                MdTitle title => Title(title, document),
                MdProse prose => Prose(prose, document),
                MdBullets bullets => Items(bullets.Items, document),
                MdNumbers numbers => Items(numbers.Items, document),
                MdCallout callout => Callout(callout, document),
                MdFence fence => Fence(fence, onCopy, document),
                MdSheet sheet => Sheet(sheet, document),
                MdBreak => Rule(document),
                _ => null,
            };
            if (child is not null) host.Children.Add(child);
        }

        return host;
    }

    private static Control Rule(bool document)
    {
        var rule = new Border { Classes = { "md-rule" } };
        if (document) rule.Classes.Add("md-doc-rule");
        return rule;
    }

    private static Control Title(MdTitle title, bool document)
    {
        string sizeClass = title.Level <= 1 ? "md-h1" : title.Level == 2 ? "md-h2" : "md-h3";
        var text = new TextBlock
        {
            Classes = { sizeClass },
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, document
                ? title.Level <= 1 ? 10 : title.Level == 2 ? 8 : 4
                : title.Level <= 2 ? 5 : 2, 0, 0),
        };
        if (document)
        {
            text.Classes.Add("md-doc-title");
            text.Classes.Add(sizeClass == "md-h1" ? "md-doc-h1" : sizeClass == "md-h2" ? "md-doc-h2" : "md-doc-h3");
        }
        Write(text, title.Body, document);
        // 二级标题带一条细分隔线，让长介绍里的章节边界一眼可见。
        if (document && title.Level == 2)
        {
            return new Border { Classes = { "md-doc-h2-wrap" }, Child = text };
        }
        return text;
    }

    private static Control Prose(MdProse prose, bool document)
    {
        var text = new TextBlock { Classes = { "md-body" }, TextWrapping = TextWrapping.Wrap };
        if (document) text.Classes.Add("md-doc-body");
        Write(text, prose.Body, document);
        return text;
    }

    private static Control Callout(MdCallout callout, bool document)
    {
        var text = new TextBlock { Classes = { "md-quote" }, TextWrapping = TextWrapping.Wrap };
        if (document) text.Classes.Add("md-doc-quote");
        Write(text, callout.Body, document);
        var card = new Border { Classes = { "md-quote-card" }, Child = text };
        if (document) card.Classes.Add("md-doc-quote-card");
        return card;
    }

    private static Control Items(IReadOnlyList<MdListItem> items, bool document)
    {
        var host = new StackPanel { Spacing = document ? 5 : 4 };

        foreach (MdListItem item in items)
        {
            int level = Math.Clamp(item.Level, 0, 4);
            int markerWidth = item.Ordered && item.Number >= 10 ? 28 : 20;
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions(markerWidth + ",*"),
                Margin = new Thickness(level * 18, 0, 0, 0),
            };

            var marker = new TextBlock
            {
                Classes = { "md-body", "md-marker" },
                VerticalAlignment = VerticalAlignment.Top,
                TextAlignment = TextAlignment.Right,
                Margin = new Thickness(0, 0, 6, 0),
            };
            if (document) marker.Classes.Add("md-doc-marker");
            if (item.Checked.HasValue)
            {
                marker.Text = item.Checked.Value ? "☑" : "☐";
                marker.Classes.Add("md-check");
                if (item.Checked.Value) marker.Classes.Add("md-check-done");
            }
            else if (item.Ordered)
            {
                marker.Text = item.Number + ".";
            }
            else
            {
                marker.Text = level == 0 ? "•" : level == 1 ? "◦" : "▪";
            }
            row.Children.Add(marker);

            var text = new TextBlock { Classes = { "md-body" }, TextWrapping = TextWrapping.Wrap };
            if (document) text.Classes.Add("md-doc-body");
            Write(text, item.Body, document);
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            host.Children.Add(row);
        }

        return host;
    }

    private static Control Fence(MdFence fence, Action<string>? onCopy, bool document)
    {
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var language = new TextBlock
        {
            Classes = { "md-code-lang" },
            Text = string.IsNullOrWhiteSpace(fence.Language) ? "code" : fence.Language,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (document) language.Classes.Add("md-doc-code-lang");
        head.Children.Add(language);

        if (onCopy is not null)
        {
            var copy = new Button { Classes = { "md-mini" }, Content = "复制" };
            copy.Click += (_, _) => onCopy(fence.Code);
            Grid.SetColumn(copy, 1);
            head.Children.Add(copy);
        }

        var code = new TextBlock
        {
            Classes = { "md-code" },
            Text = fence.Code,
            TextWrapping = TextWrapping.NoWrap,
        };
        if (document) code.Classes.Add("md-doc-code");
        var body = new StackPanel { Spacing = 7 };
        body.Children.Add(head);
        body.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = code,
        });

        var card = new Border { Classes = { "md-code-card" }, Child = body };
        if (document) card.Classes.Add("md-doc-code-card");
        return card;
    }

    private static Control Sheet(MdSheet sheet, bool document)
    {
        if (sheet.Cells.Count == 0) return new Panel();

        int columns = 1;
        foreach (IReadOnlyList<string> row in sheet.Cells) columns = Math.Max(columns, row.Count);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(',', Stars(columns))) };
        for (int rowIndex = 0; rowIndex < sheet.Cells.Count; rowIndex++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (int column = 0; column < columns; column++)
            {
                var cell = new TextBlock
                {
                    Classes = { "md-table-cell" },
                    Text = column < sheet.Cells[rowIndex].Count ? sheet.Cells[rowIndex][column] : string.Empty,
                    TextWrapping = TextWrapping.Wrap,
                };
                if (document) cell.Classes.Add("md-doc-table-cell");
                if (rowIndex == 0)
                {
                    cell.Classes.Add("md-table-head");
                    if (document) cell.Classes.Add("md-doc-table-head");
                }
                Grid.SetRow(cell, rowIndex);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }

        var card = new Border { Classes = { "md-table-card" }, Child = grid };
        if (document) card.Classes.Add("md-doc-table-card");
        return card;
    }

    private static IEnumerable<string> Stars(int count)
    {
        for (int index = 0; index < count; index++) yield return "*";
    }

    private static void Write(TextBlock target, IReadOnlyList<MdInline> nodes, bool document)
    {
        if (nodes.Count == 0) return;

        InlineCollection inlines = target.Inlines ??= new InlineCollection();
        foreach (MdInline node in nodes)
        {
            switch (node)
            {
                case MdPlain plain:
                    inlines.Add(new Run(plain.Text));
                    break;
                case MdMono mono:
                    inlines.Add(new Run(mono.Text)
                    {
                        FontFamily = ThemeTokens.MonoFont,
                        Foreground = ThemeTokens.Brush("NekoAccentTextBrush"),
                    });
                    break;
                case MdBold bold:
                    inlines.Add(new Run(bold.Text) { FontWeight = FontWeight.SemiBold });
                    break;
                case MdSlant slant:
                    inlines.Add(new Run(slant.Text) { FontStyle = FontStyle.Italic });
                    break;
                case MdCrossed crossed:
                    inlines.Add(new Run(crossed.Text) { TextDecorations = TextDecorations.Strikethrough });
                    break;
                case MdAnchor anchor:
                    inlines.Add(new Run(anchor.Label)
                    {
                        Foreground = ThemeTokens.Brush("NekoAccentTextBrush"),
                        TextDecorations = TextDecorations.Underline,
                        FontWeight = document ? FontWeight.SemiBold : FontWeight.Normal,
                    });
                    // 文档里链接直接以标签文字着色显示；聊天里保留原始地址便于核对。
                    if (!document && !string.Equals(anchor.Label, anchor.Target, StringComparison.Ordinal))
                    {
                        inlines.Add(new Run(" (" + anchor.Target + ")"));
                    }

                    break;
            }
        }
    }
}
