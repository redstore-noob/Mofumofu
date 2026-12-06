using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.VisualTree;
using Avalonia;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 收集界面上的可见文本。TextBlock 的内容既可能走 Text 属性，也可能走 Inlines（Run / Span），
/// 只读 Text 会漏掉 MofuMarkdown 这类按行内元素拼出来的块。
/// </summary>
internal static class UiText
{
    public static string Of(Visual root) =>
        string.Join("\n", root.GetVisualDescendants().OfType<TextBlock>().Select(Of));

    public static string Of(TextBlock block)
    {
        var parts = new List<string>();

        if (!string.IsNullOrEmpty(block.Text))
        {
            parts.Add(block.Text);
        }

        if (block.Inlines is { } inlines)
        {
            Collect(inlines, parts);
        }

        return string.Join(string.Empty, parts);
    }

    private static void Collect(IEnumerable<Inline> inlines, List<string> parts)
    {
        foreach (Inline inline in inlines)
        {
            switch (inline)
            {
                case Run run:
                    parts.Add(run.Text ?? string.Empty);
                    break;
                case Span span:
                    Collect(span.Inlines, parts);
                    break;
            }
        }
    }
}
