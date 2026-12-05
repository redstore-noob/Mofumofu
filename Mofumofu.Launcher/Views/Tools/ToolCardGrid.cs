using System;
using Avalonia;
using Avalonia.Controls;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 工具页的卡片网格：宽屏下两列并排，窄屏自动回落单列；
/// 标了 <see cref="ToolUi.SpanProperty"/> = 2 的卡片独占整行（代码块、预览这类宽内容）。
/// 卡片按添加顺序从上到下、从左到右排，同一行里两块卡片顶部对齐、各自保持自己的高度。
/// </summary>
internal sealed class ToolCardGrid : Panel
{
    /// <summary>两列布局需要的最小宽度；低于这个值就回落单列，避免卡片被挤扁。</summary>
    private const double TwoColumnMinWidth = 900;

    private const double ColumnGap = 14;
    private const double RowGap = 12;

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width)
            ? TwoColumnMinWidth
            : availableSize.Width;
        bool twoColumns = width >= TwoColumnMinWidth;
        double columnWidth = twoColumns ? (width - ColumnGap) / 2 : width;

        double totalHeight = 0;
        double rowHeight = 0;
        int column = 0;

        foreach (Control child in Children)
        {
            if (!child.IsVisible) continue;

            int span = ToolUi.GetSpan(child);
            if (twoColumns && span >= 2)
            {
                // 整行卡片：先把当前行收尾，再独占一行
                totalHeight += rowHeight > 0 ? rowHeight + RowGap : 0;
                rowHeight = 0;
                column = 0;

                child.Measure(new Size(width, double.PositiveInfinity));
                totalHeight += child.DesiredSize.Height + RowGap;
                continue;
            }

            child.Measure(new Size(columnWidth, double.PositiveInfinity));
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            column++;

            if (!twoColumns || column == 2)
            {
                totalHeight += rowHeight + RowGap;
                rowHeight = 0;
                column = 0;
            }
        }

        if (rowHeight > 0) totalHeight += rowHeight;
        if (totalHeight > 0) totalHeight -= RowGap;

        return new Size(width, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        bool twoColumns = finalSize.Width >= TwoColumnMinWidth;
        double columnWidth = twoColumns ? (finalSize.Width - ColumnGap) / 2 : finalSize.Width;

        double y = 0;
        double rowHeight = 0;
        int column = 0;
        double rowStartY = 0;

        foreach (Control child in Children)
        {
            if (!child.IsVisible) continue;

            int span = ToolUi.GetSpan(child);
            if (twoColumns && span >= 2)
            {
                FlushRow();
                child.Arrange(new Rect(0, y, finalSize.Width, child.DesiredSize.Height));
                y += child.DesiredSize.Height + RowGap;
                continue;
            }

            if (column == 0) rowStartY = y;
            double x = column == 0 ? 0 : columnWidth + ColumnGap;
            child.Arrange(new Rect(x, y, columnWidth, child.DesiredSize.Height));
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            column++;

            if (!twoColumns || column == 2)
            {
                y += rowHeight + RowGap;
                rowHeight = 0;
                column = 0;
            }
        }

        FlushRow();
        return finalSize;

        void FlushRow()
        {
            if (column == 0) return;

            y += rowHeight + RowGap;
            rowHeight = 0;
            column = 0;
        }
    }
}
