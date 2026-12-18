using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 创作中心工具列表的自适应卡片网格：按可用宽度自动决定列数（1~4 列），
/// 卡片等宽、同一行等高，按添加顺序从左到右、从上到下排列。
/// </summary>
public sealed class ToolCatalogGrid : Panel
{
    /// <summary>单张卡片的最小宽度；再窄就回退一列，避免卡片被挤扁。</summary>
    private const double MinCardWidth = 240;

    private const int MaxColumns = 4;
    private const double ColumnGap = 12;
    private const double RowGap = 12;

    private static double FallbackWidth => MinCardWidth * MaxColumns + ColumnGap * (MaxColumns - 1);

    private static int ColumnsFor(double width)
    {
        if (double.IsInfinity(width) || double.IsNaN(width)) return MaxColumns;

        double effective = Math.Max(0, width);
        int fit = (int)Math.Floor((effective + ColumnGap) / (MinCardWidth + ColumnGap));
        return Math.Clamp(fit, 1, MaxColumns);
    }

    private static double CardWidthFor(double width, int columns)
    {
        double usable = Math.Max(0, width - ColumnGap * (columns - 1));
        return usable / columns;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? FallbackWidth : availableSize.Width;
        int columns = ColumnsFor(width);
        double cardWidth = CardWidthFor(width, columns);

        double totalHeight = 0;
        double rowHeight = 0;
        int column = 0;
        bool any = false;

        foreach (Control child in Children)
        {
            if (!child.IsVisible) continue;

            any = true;
            child.Measure(new Size(cardWidth, double.PositiveInfinity));
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            column++;

            if (column == columns)
            {
                totalHeight += rowHeight + RowGap;
                rowHeight = 0;
                column = 0;
            }
        }

        if (column > 0) totalHeight += rowHeight + RowGap;
        if (any) totalHeight -= RowGap;

        return new Size(width, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int columns = ColumnsFor(finalSize.Width);
        double cardWidth = CardWidthFor(finalSize.Width, columns);

        int index = 0;
        double y = 0;
        IReadOnlyList<Control> children = Children;

        while (index < children.Count)
        {
            // 收集当前行的可见子项：与测量一致，隐藏项不占列位。
            var row = new List<Control>(columns);
            while (index < children.Count && row.Count < columns)
            {
                Control child = children[index++];
                if (child.IsVisible) row.Add(child);
            }

            if (row.Count == 0) continue;

            double rowHeight = 0;
            foreach (Control child in row)
            {
                rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            }

            for (int column = 0; column < row.Count; column++)
            {
                double x = column * (cardWidth + ColumnGap);
                row[column].Arrange(new Rect(x, y, cardWidth, rowHeight));
            }

            y += rowHeight + RowGap;
        }

        return finalSize;
    }
}
