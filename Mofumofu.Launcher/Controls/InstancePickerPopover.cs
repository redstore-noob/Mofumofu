using NekoUI.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 底栏实例芯片展开后的选择面板：搜索、最近使用、全部实例。
/// 外层 Border 只负责投影（ClipToBounds 会把 BoxShadow 裁掉），内层才是实际的半透明面板，
/// 配色与首页卡片同一套令牌（NekoCardBrush / NekoBorderBrush），行与搜索框的样式在 AppStyles.axaml。
/// </summary>
public sealed class InstancePickerPopover : Border
{
    private const double RowIconSize = 28;

    private readonly List<(Control Container, List<(Button Row, string Haystack)> Rows)> _groups = [];
    private readonly Panel _noMatch;

    public InstancePickerPopover(
        IReadOnlyList<InstanceSnapshot> items,
        string? selectedId,
        string? runningId,
        Action<string> onPick,
        Action onManage,
        Action onDownload)
    {
        bool ore = ThemeManager.IsOreUI;
        Width = 392;
        MaxHeight = 480;
        Background = Brushes.Transparent;
        if (!ore)
        {
            BoxShadow = new BoxShadows(
                new BoxShadow
                {
                    OffsetY = 12,
                    Blur = 24,
                    Color = Color.FromArgb(0x44, 0, 0, 0),
                },
                new BoxShadow[]
                {
                    new()
                    {
                        OffsetY = 1,
                        Blur = 4,
                        Color = Color.FromArgb(0x1A, 0, 0, 0),
                    },
                });
        }

        _noMatch = BuildNoMatch();

        var surface = new Border
        {
            Background = ThemeTokens.Brush(ore ? "OrePanelDeepBrush" : "NekoCardBrush"),
            BorderBrush = ThemeTokens.Brush(ore ? "OreButtonBorderBrush" : "NekoBorderBrush"),
            BorderThickness = new Thickness(ore ? 2 : 1),
            ClipToBounds = true,
            Padding = new Thickness(10),
            Child = items.Count == 0
                ? BuildEmpty(onDownload)
                : BuildBody(items, selectedId, runningId, onPick, onManage),
        };
        UiShapes.BindCorner(surface, Border.CornerRadiusProperty, "ShapeMenu");
        Child = surface;
    }

    private Control BuildBody(
        IReadOnlyList<InstanceSnapshot> items,
        string? selectedId,
        string? runningId,
        Action<string> onPick,
        Action onManage)
    {
        var searchHost = BuildSearchHost(out var search);
        search.TextChanged += (_, _) => ApplyFilter(search.Text);
        search.KeyDown += (_, e) =>
        {
            // 有内容时 Esc 先清空搜索，再按一次才关面板（关面板由 MofuDialogHost 处理）
            if (e.Key == Key.Escape && !string.IsNullOrEmpty(search.Text))
            {
                search.Clear();
                e.Handled = true;
            }
        };

        var list = new StackPanel { Spacing = 2 };
        var sorted = items.ToList();

        if (items.Count > 3)
        {
            AddGroup(list, L.T("Shell.Picker.Recent", "最近使用"), sorted.Take(3),
                selectedId, runningId, onPick);
        }

        AddGroup(list, L.T("Shell.Picker.All", "全部实例"), sorted,
            selectedId, runningId, onPick);
        list.Children.Add(_noMatch);

        var scroll = new ScrollViewer
        {
            Content = list,
            MaxHeight = 296,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        var manage = new Button
        {
            Classes = { "dialog-action", "dialog-secondary" },
            Height = 34,
            MinWidth = 0,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = BuildManageContent(),
        };
        manage.Click += (_, _) =>
        {
            MofuPopover.Close(this);
            onManage();
        };

        var footer = new Border
        {
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(0, 8, 0, 0),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = manage,
        };

        var body = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
        };
        body.Children.Add(searchHost);
        Grid.SetRow(scroll, 1);
        body.Children.Add(scroll);
        Grid.SetRow(footer, 2);
        body.Children.Add(footer);

        Dispatcher.UIThread.Post(() => search.Focus(), DispatcherPriority.Background);
        return body;
    }

    /// <summary>胶囊搜索框：外面一层 Border 承担底色与聚焦描边，里面是去掉主题外观的 TextBox。</summary>
    private static Border BuildSearchHost(out TextBox search)
    {
        search = new TextBox
        {
            Classes = { "picker-search" },
            PlaceholderText = L.T("Shell.Picker.SearchPlaceholder", "搜索实例名称 / 版本 / 加载器"),
            FontSize = 12.5,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = UiShapes.None,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            CaretBrush = ThemeTokens.Brush("NekoAccentBrush"),
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        grid.Children.Add(new IconParkIcon
        {
            Kind = "IconSearch",
            Width = 14,
            Height = 14,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(search, 1);
        grid.Children.Add(search);

        return new Border
        {
            Classes = { "picker-search-host" },
            Height = 36,
            CornerRadius = UiShapes.TextField,
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 0, 10, 0),
            Child = grid,
        };
    }

    private static Control BuildGroupHeader(string title, int count)
    {
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(8, 10, 8, 4),
        };
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });

        var counter = new TextBlock
        {
            Text = L.T("Shell.Picker.Count", "{0} 个", count),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
        };
        Grid.SetColumn(counter, 1);
        header.Children.Add(counter);
        return header;
    }

    private static Control BuildManageContent()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(new IconParkIcon
        {
            Kind = "IconFolder",
            Width = 13,
            Height = 13,
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Shell.Picker.Manage", "管理实例"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return panel;
    }

    private void AddGroup(
        StackPanel host,
        string title,
        IEnumerable<InstanceSnapshot> items,
        string? selectedId,
        string? runningId,
        Action<string> onPick)
    {
        var container = new StackPanel { Spacing = 2 };
        var rows = new List<(Button Row, string Haystack)>();

        foreach (var item in items)
        {
            var selected = string.Equals(item.Id, selectedId, StringComparison.OrdinalIgnoreCase);
            var running = string.Equals(item.Id, runningId, StringComparison.OrdinalIgnoreCase);
            var row = BuildRow(item, selected, running, onPick);
            container.Children.Add(row);
            rows.Add((row, BuildHaystack(item)));
        }

        container.Children.Insert(0, BuildGroupHeader(title, rows.Count));
        host.Children.Add(container);
        _groups.Add((container, rows));
    }

    private Button BuildRow(
        InstanceSnapshot item,
        bool selected,
        bool running,
        Action<string> onPick)
    {
        var iconHost = new Border
        {
            Width = RowIconSize,
            Height = RowIconSize,
            CornerRadius = UiShapes.IconContainer,
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (item.Icon is not null)
        {
            iconHost.ClipToBounds = true;
            iconHost.BorderBrush = ThemeTokens.Brush("NekoBorderBrush");
            iconHost.BorderThickness = new Thickness(1);
            iconHost.Child = new Image
            {
                Source = item.Icon,
                Width = RowIconSize,
                Height = RowIconSize,
                Stretch = Stretch.UniformToFill,
            };
        }
        else
        {
            iconHost.Child = new IconParkIcon
            {
                Kind = "IconCube",
                Width = 15,
                Height = 15,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        var text = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.Children.Add(new TextBlock
        {
            Text = item.Name,
            FontSize = 13,
            FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        text.Children.Add(new TextBlock
        {
            Text = BuildMeta(item),
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });

        var trailing = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (running)
        {
            trailing.Children.Add(new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = UiShapes.Full,
                Background = ThemeTokens.Brush("NekoSuccessBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            trailing.Children.Add(new TextBlock
            {
                Text = L.T("Launch.Status.Running", "运行中"),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            });
        }

        if (selected)
        {
            trailing.Children.Add(BuildCheckBadge());
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(iconHost);

        var textHost = new Border { Padding = new Thickness(10, 0, 8, 0), Child = text };
        Grid.SetColumn(textHost, 1);
        grid.Children.Add(textHost);

        Grid.SetColumn(trailing, 2);
        grid.Children.Add(trailing);

        var layer = new Panel();
        layer.Children.Add(grid);
        if (selected)
        {
            // 当前实例的左侧指示条：从内容区向左探出，贴着行内边距的边缘
            layer.Children.Add(new Border
            {
                Width = 3,
                Height = 18,
                CornerRadius = UiShapes.Indicator,
                Background = ThemeTokens.Brush("NekoAccentBrush"),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(-5, 0, 0, 0),
                IsHitTestVisible = false,
            });
        }

        var button = new Button
        {
            Classes = { "instance-row" },
            Content = layer,
        };
        if (selected)
        {
            button.Classes.Add("selected");
        }

        button.Click += (_, _) =>
        {
            MofuPopover.Close(this);
            onPick(item.Id);
        };
        return button;
    }

    /// <summary>选中标记：强调色圆底 + 对勾，颜色不走 IconPark 的随机调色板。</summary>
    private static Control BuildCheckBadge()
    {
        return new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = UiShapes.Full,
            Background = ThemeTokens.Brush("NekoAccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Avalonia.Controls.Shapes.Path
            {
                Data = StreamGeometry.Parse("M5,9.5 L8,12.5 L13,6.5"),
                Stroke = ThemeTokens.Brush("NekoAccentOnBrush"),
                StrokeThickness = 2,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                Width = 18,
                Height = 18,
            },
        };
    }

    private static string BuildMeta(InstanceSnapshot item)
    {
        var loader = item.Loader == "Vanilla"
            ? L.T("Download.Minecraft.Vanilla", "原版")
            : item.Loader;
        var mods = L.T("Shell.Picker.Mods", "{0} 个模组", item.ModCount);
        return $"{item.Version} · {loader} · {mods}";
    }

    private static string BuildHaystack(InstanceSnapshot item)
    {
        var loader = item.Loader == "Vanilla"
            ? L.T("Download.Minecraft.Vanilla", "原版")
            : item.Loader;
        return $"{item.Name} {item.Id} {item.Version} {item.Loader} {loader} {item.ModCount}";
    }

    private static Panel BuildNoMatch()
    {
        var panel = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 18, 0, 20),
            HorizontalAlignment = HorizontalAlignment.Center,
            IsVisible = false,
        };
        panel.Children.Add(new IconParkIcon
        {
            Kind = "IconSearch",
            Width = 18,
            Height = 18,
            Opacity = 0.6,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Shell.Picker.NoMatch", "没有匹配的实例"),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });
        return panel;
    }

    private Control BuildEmpty(Action onDownload)
    {
        var panel = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(18, 22, 18, 18),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        panel.Children.Add(new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = UiShapes.Full,
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new IconParkIcon
            {
                Kind = "IconCube",
                Width = 22,
                Height = 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Shell.Picker.Empty", "还没有任何实例"),
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Shell.Picker.EmptyHint", "先去下载页安装一个游戏版本"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });

        var go = new Button
        {
            Content = L.T("Shell.Picker.GoDownload", "前往下载"),
            Classes = { "primary", "dialog-action" },
            Height = 34,
            MinWidth = 0,
            Padding = new Thickness(16, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0),
        };
        go.Click += (_, _) =>
        {
            MofuPopover.Close(this);
            onDownload();
        };
        panel.Children.Add(go);

        return panel;
    }

    private void ApplyFilter(string? query)
    {
        var keyword = (query ?? string.Empty).Trim();
        var visibleGroups = 0;

        foreach (var (container, rows) in _groups)
        {
            var any = false;
            foreach (var (row, haystack) in rows)
            {
                var hit = keyword.Length == 0
                          || haystack.Contains(keyword, StringComparison.OrdinalIgnoreCase);
                row.IsVisible = hit;
                if (hit) any = true;
            }

            container.IsVisible = any;
            if (any) visibleGroups++;
        }

        _noMatch.IsVisible = visibleGroups == 0;
    }
}
