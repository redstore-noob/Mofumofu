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

/// <summary>把扫描出来的节点拼成 Avalonia 控件；样式全部走 md-* 类。</summary>
internal static class MarkdownComposer
{
    public static Control Compose(IReadOnlyList<MdBlock> blocks, Action<string>? onCopy)
    {
        var host = new StackPanel { Spacing = 8 };

        foreach (MdBlock block in blocks)
        {
            host.Children.Add(block switch
            {
                MdTitle title => Title(title),
                MdProse prose => Prose(prose),
                MdBullets bullets => Items(bullets.Items, numbered: false),
                MdNumbers numbers => Items(numbers.Items, numbered: true),
                MdCallout callout => Callout(callout),
                MdFence fence => Fence(fence, onCopy),
                MdSheet sheet => Sheet(sheet),
                MdBreak => new Border { Classes = { "md-rule" } },
                _ => new Panel(),
            });
        }

        return host;
    }

    private static Control Title(MdTitle title)
    {
        var text = new TextBlock
        {
            Classes = { title.Level <= 2 ? "md-h1" : "md-h2" },
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, title.Level <= 2 ? 5 : 2, 0, 0),
        };
        Write(text, title.Body);
        return text;
    }

    private static Control Prose(MdProse prose)
    {
        var text = new TextBlock { Classes = { "md-body" }, TextWrapping = TextWrapping.Wrap };
        Write(text, prose.Body);
        return text;
    }

    private static Control Callout(MdCallout callout)
    {
        var text = new TextBlock { Classes = { "md-quote" }, TextWrapping = TextWrapping.Wrap };
        Write(text, callout.Body);
        return new Border { Classes = { "md-quote-card" }, Child = text };
    }

    private static Control Items(IReadOnlyList<IReadOnlyList<MdInline>> items, bool numbered)
    {
        var host = new StackPanel { Spacing = 4 };

        for (int index = 0; index < items.Count; index++)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("20,*") };
            row.Children.Add(new TextBlock
            {
                Classes = { "md-body", "md-marker" },
                Text = numbered ? (index + 1) + "." : "•",
                VerticalAlignment = VerticalAlignment.Top,
            });

            var text = new TextBlock { Classes = { "md-body" }, TextWrapping = TextWrapping.Wrap };
            Write(text, items[index]);
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            host.Children.Add(row);
        }

        return host;
    }

    private static Control Fence(MdFence fence, Action<string>? onCopy)
    {
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(new TextBlock
        {
            Classes = { "md-code-lang" },
            Text = string.IsNullOrWhiteSpace(fence.Language) ? "code" : fence.Language,
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (onCopy is not null)
        {
            var copy = new Button { Classes = { "md-mini" }, Content = "复制" };
            copy.Click += (_, _) => onCopy(fence.Code);
            Grid.SetColumn(copy, 1);
            head.Children.Add(copy);
        }

        var body = new StackPanel { Spacing = 7 };
        body.Children.Add(head);
        body.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new TextBlock
            {
                Classes = { "md-code" },
                Text = fence.Code,
                TextWrapping = TextWrapping.NoWrap,
            },
        });

        return new Border { Classes = { "md-code-card" }, Child = body };
    }

    private static Control Sheet(MdSheet sheet)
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
                if (rowIndex == 0) cell.Classes.Add("md-table-head");
                Grid.SetRow(cell, rowIndex);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }

        return new Border { Classes = { "md-table-card" }, Child = grid };
    }

    private static IEnumerable<string> Stars(int count)
    {
        for (int index = 0; index < count; index++) yield return "*";
    }

    private static void Write(TextBlock target, IReadOnlyList<MdInline> nodes)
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
                        FontFamily = new FontFamily("Cascadia Mono,Consolas,Menlo,monospace"),
                        Foreground = ThemeTokens.Brush("NekoAccentBrush"),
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
                        Foreground = ThemeTokens.Brush("NekoAccentBrush"),
                        TextDecorations = TextDecorations.Underline,
                    });
                    if (!string.Equals(anchor.Label, anchor.Target, StringComparison.Ordinal))
                    {
                        inlines.Add(new Run(" (" + anchor.Target + ")"));
                    }

                    break;
            }
        }
    }
}
