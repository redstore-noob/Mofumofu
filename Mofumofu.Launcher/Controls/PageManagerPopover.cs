using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using NekoUI.Controls;
using Mofumofu.Launcher.Services;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>面板里的一页：序号（从 0 起）与该页上摆放的组件数。</summary>
public readonly record struct PageManagerEntry(int Index, int WidgetCount);

/// <summary>
/// 首页「管理页面」面板：原来的原生菜单（✓ 1 / 新建页面 / 删除页面）换成和实例选择器同一套卡片弹层。
/// 上半是页面磁贴（当前页走强调色，右下角带组件数），最后一块是「新建」磁贴；
/// 下半是危险色的删除行，只剩一页时置灰并给出提示。
/// 点击任意动作都会先收起面板；删除要等面板收起动画放完再弹确认框，
/// 否则两个弹层会抢同一个 <see cref="MofuDialogHost"/>。
/// </summary>
public sealed class PageManagerPopover : Border
{
    private const int Columns = 4;
    private const double TileHeight = 46;
    private const double TileGap = 8;
    private const double VisibleRows = 3;

    /// <summary>面板收起动画 160ms，删除确认框晚一点再弹，避免宿主还在清理上一张卡片。</summary>
    private const int DeleteDialogDelayMs = 220;

    public PageManagerPopover(
        IReadOnlyList<PageManagerEntry> pages,
        int activeIndex,
        Action<int> onSwitch,
        Action onAdd,
        Action onDelete)
    {
        Width = 268;
        Background = Brushes.Transparent;
        Child = MofuCard.Popover(BuildBody(pages, activeIndex, onSwitch, onAdd, onDelete), new Thickness(12));
    }

    private Control BuildBody(
        IReadOnlyList<PageManagerEntry> pages,
        int activeIndex,
        Action<int> onSwitch,
        Action onAdd,
        Action onDelete)
    {
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(BuildHeader(pages.Count));
        body.Children.Add(BuildTiles(pages, activeIndex, onSwitch, onAdd));
        body.Children.Add(new Border
        {
            Height = 1,
            Background = ThemeTokens.Brush("NekoBorderBrush"),
        });
        body.Children.Add(BuildDeleteRow(pages.Count > 1, activeIndex, onDelete));
        return body;
    }

    private static Control BuildHeader(int pageCount)
    {
        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.Children.Add(new IconParkIcon
        {
            Kind = "IconFluentGrid",
            Width = 13,
            Height = 13,
            VerticalAlignment = VerticalAlignment.Center,
        });
        title.Children.Add(new TextBlock
        {
            Text = L.T("Home.Page.ManageTitle", "页面"),
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });

        var count = new Border
        {
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            CornerRadius = NekoShape.Chip,
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = L.T("Home.Page.Count", "{0} 个页面", pageCount),
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            },
        };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(title);
        Grid.SetColumn(count, 1);
        header.Children.Add(count);
        return header;
    }

    private Control BuildTiles(
        IReadOnlyList<PageManagerEntry> pages,
        int activeIndex,
        Action<int> onSwitch,
        Action onAdd)
    {
        int total = pages.Count + 1;
        int rows = (total + Columns - 1) / Columns;

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*"),
        };
        for (var row = 0; row < rows; row++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        }

        for (var slot = 0; slot < rows * Columns; slot++)
        {
            int row = slot / Columns;
            int column = slot % Columns;

            Control? tile = slot < pages.Count
                ? BuildPageTile(pages[slot], pages[slot].Index == activeIndex, onSwitch)
                : slot == pages.Count
                    ? BuildAddTile(onAdd)
                    : null;
            if (tile is null) continue;

            Grid.SetRow(tile, row);
            Grid.SetColumn(tile, column);
            grid.Children.Add(tile);
        }

        double rowHeight = TileHeight + TileGap;
        if (rows <= VisibleRows) return grid;

        return new ScrollViewer
        {
            Content = grid,
            MaxHeight = VisibleRows * rowHeight - TileGap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private Control BuildPageTile(PageManagerEntry entry, bool active, Action<int> onSwitch)
    {
        var number = new TextBlock
        {
            Text = (entry.Index + 1).ToString(),
            FontSize = 15,
            FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = ThemeTokens.Brush(active ? "NekoAccentOnBrush" : "NekoTextBrush"),
        };

        var meta = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 3,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        meta.Children.Add(new IconParkIcon
        {
            Kind = "IconGrid",
            Width = 8,
            Height = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = active ? 0.85 : 0.7,
        });
        meta.Children.Add(new TextBlock
        {
            Text = entry.WidgetCount.ToString(),
            FontSize = 9.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = active
                ? ThemeTokens.WithAlpha("NekoAccentOnBrush", 0.85)
                : ThemeTokens.Brush("NekoDimBrush"),
        });

        var stack = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        stack.Children.Add(number);
        stack.Children.Add(meta);

        var tile = new Border
        {
            Height = TileHeight,
            Margin = new Thickness(3, 0, 3, TileGap),
            CornerRadius = NekoShape.Card,
            Background = ThemeTokens.Brush(active ? "NekoAccentBrush" : "NekoFieldSoftBrush"),
            BorderBrush = ThemeTokens.Brush(active ? "NekoAccentBrush" : "NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = stack,
        };

        // 悬停只换底色并上浮 1px：和首页组件盒的行一个手感，不挂本地 Transitions，
        // 免得和面板自己的入场动画抢同一个属性。
        tile.PointerEntered += (_, _) =>
        {
            tile.Background = ThemeTokens.Brush(active ? "NekoAccentHoverBrush" : "NekoCardHoverBrush");
            tile.RenderTransform = TransformOperations.Parse("translateY(-1px)");
        };
        tile.PointerExited += (_, _) =>
        {
            tile.Background = ThemeTokens.Brush(active ? "NekoAccentBrush" : "NekoFieldSoftBrush");
            tile.RenderTransform = TransformOperations.Parse("none");
        };
        tile.PointerPressed += (_, _) =>
        {
            MofuPopover.Close(this);
            onSwitch(entry.Index);
        };

        ToolTip.SetTip(tile, L.T("Home.Page.SwitchTip", "切换到页面 {0}", entry.Index + 1));
        return tile;
    }

    private Control BuildAddTile(Action onAdd)
    {
        var tile = new Border
        {
            Height = TileHeight,
            Margin = new Thickness(3, 0, 3, TileGap),
            CornerRadius = NekoShape.Card,
            Background = Brushes.Transparent,
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new IconParkIcon
            {
                Kind = "IconPlus",
                Width = 14,
                Height = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        tile.PointerEntered += (_, _) =>
        {
            tile.Background = ThemeTokens.Brush("NekoAccentSoftBrush");
            tile.BorderBrush = ThemeTokens.Brush("NekoAccentBrush");
            tile.RenderTransform = TransformOperations.Parse("translateY(-1px)");
        };
        tile.PointerExited += (_, _) =>
        {
            tile.Background = Brushes.Transparent;
            tile.BorderBrush = ThemeTokens.Brush("NekoBorderBrush");
            tile.RenderTransform = TransformOperations.Parse("none");
        };
        tile.PointerPressed += (_, _) =>
        {
            MofuPopover.Close(this);
            onAdd();
        };

        ToolTip.SetTip(tile, L.T("Home.Page.Add", "新建页面"));
        return tile;
    }

    private Control BuildDeleteRow(bool canDelete, int activeIndex, Action onDelete)
    {
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        content.Children.Add(Glyph(TrashGlyph, 13, ThemeTokens.Brush("NekoDangerBrush")));

        var text = new TextBlock
        {
            Text = L.T("Home.Page.DeleteCurrent", "删除当前页面"),
            FontSize = 12.5,
            Margin = new Thickness(9, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoDangerBrush"),
        };
        Grid.SetColumn(text, 1);
        content.Children.Add(text);

        var target = new TextBlock
        {
            Text = L.T("Home.Page.DeleteTarget", "页面 {0}", activeIndex + 1),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
        };
        Grid.SetColumn(target, 2);
        content.Children.Add(target);

        var row = new Border
        {
            CornerRadius = NekoShape.ListItem,
            Padding = new Thickness(9, 7, 9, 7),
            Background = Brushes.Transparent,
            Child = content,
        };

        if (!canDelete)
        {
            row.Opacity = 0.45;
            ToolTip.SetTip(row, L.T("Home.Page.LastOne", "至少保留一个组件页面"));
            return row;
        }

        row.Cursor = new Cursor(StandardCursorType.Hand);
        row.PointerEntered += (_, _) => row.Background = ThemeTokens.Brush("NekoDangerSoftBrush");
        row.PointerExited += (_, _) => row.Background = Brushes.Transparent;
        row.PointerPressed += (_, _) =>
        {
            MofuPopover.Close(this);
            DispatcherTimer.RunOnce(onDelete, TimeSpan.FromMilliseconds(DeleteDialogDelayMs));
        };

        return row;
    }

    /// <summary>24 网格里的垃圾桶描边（图标库里没有删除图标，这里用路径自己画）。</summary>
    private const string TrashGlyph =
        "M4,7 H20 M9.5,7 V4.6 H14.5 V7 M6.4,7 L7.3,19.4 H16.7 L17.6,7 M10,10.6 V16.4 M14,10.6 V16.4";

    private static Path Glyph(string data, double size, IBrush brush)
    {
        var path = new Path
        {
            Data = StreamGeometry.Parse(data),
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Stroke = brush,
            // 路径按 24 单位画，再被拉伸到 size：线宽要按同一比例放大，视觉上才是 1.6px。
            StrokeThickness = 1.6 * 24 / size,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return path;
    }
}
