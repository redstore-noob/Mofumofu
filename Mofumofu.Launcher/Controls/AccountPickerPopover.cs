using NekoUI.Controls;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 底栏账号芯片展开后的选择小卡片：账号列表 + 前往账号页。
/// 外观与 <see cref="InstancePickerPopover"/> 同一套（外层只负责投影，内层是半透明面板）。
/// 头像是异步到达的（<see cref="AccountChoice.Head"/> 变更通知），行内图标会跟着刷新；
/// 关闭面板时在脱离可视树处退订，避免把行控件挂在账号对象上。
/// </summary>
public sealed class AccountPickerPopover : Border
{
    private const double RowIconSize = 28;

    private readonly List<(AccountChoice Choice, PropertyChangedEventHandler Handler)> _headHandlers = [];

    public AccountPickerPopover(
        IReadOnlyList<AccountChoice> accounts,
        AccountChoice? selected,
        Action<AccountChoice> onPick,
        Action onManage,
        Action onAdd)
    {
        bool ore = ThemeManager.IsOreUI;
        Width = 320;
        MaxHeight = 420;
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

        var surface = new Border
        {
            Background = ThemeTokens.Brush(ore ? "OrePanelDeepBrush" : "NekoCardBrush"),
            BorderBrush = ThemeTokens.Brush(ore ? "OreButtonBorderBrush" : "NekoBorderBrush"),
            BorderThickness = new Thickness(ore ? 2 : 1),
            ClipToBounds = true,
            Padding = new Thickness(10),
            Child = accounts.Count == 0
                ? BuildEmpty(onManage, onAdd)
                : BuildBody(accounts, selected, onPick, onManage, onAdd),
        };
        UiShapes.BindCorner(surface, Border.CornerRadiusProperty, "ShapeMenu");
        Child = surface;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        foreach (var (choice, handler) in _headHandlers)
        {
            choice.PropertyChanged -= handler;
        }
        _headHandlers.Clear();
    }

    private Control BuildBody(
        IReadOnlyList<AccountChoice> accounts,
        AccountChoice? selected,
        Action<AccountChoice> onPick,
        Action onManage,
        Action onAdd)
    {
        var list = new StackPanel { Spacing = 2 };
        list.Children.Add(BuildGroupHeader(L.T("Shell.AccountPicker.Title", "账号"), accounts.Count));
        foreach (var account in accounts)
        {
            var isSelected = string.Equals(account.Name, selected?.Name, StringComparison.OrdinalIgnoreCase);
            list.Children.Add(BuildRow(account, isSelected, onPick));
        }

        var scroll = new ScrollViewer
        {
            Content = list,
            MaxHeight = 300,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        var footer = new Border
        {
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(0, 8, 0, 0),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new StackPanel
            {
                Spacing = 6,
                Children = { BuildAddButton(onAdd), BuildManageButton(onManage) },
            },
        };

        var body = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        body.Children.Add(scroll);
        Grid.SetRow(footer, 1);
        body.Children.Add(footer);
        return body;
    }

    private static Control BuildGroupHeader(string title, int count)
    {
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(8, 2, 8, 4),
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

    private Button BuildRow(AccountChoice item, bool selected, Action<AccountChoice> onPick)
    {
        // 头像块：没有头像时是强调色软底 + 人形图标；头像到达后换成圆角裁切的皮肤头
        var iconHost = new Border
        {
            Width = RowIconSize,
            Height = RowIconSize,
            CornerRadius = UiShapes.IconContainer,
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
        };
        var fallback = new IconParkIcon
        {
            Kind = "IconAccount",
            Width = 15,
            Height = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var image = new Image
        {
            Width = RowIconSize,
            Height = RowIconSize,
            Stretch = Stretch.UniformToFill,
            IsVisible = false,
        };
        iconHost.Child = new Panel { Children = { fallback, image } };

        void RefreshHead()
        {
            var has = item.Head is not null;
            image.Source = item.Head;
            image.IsVisible = has;
            fallback.IsVisible = !has;
            iconHost.BorderThickness = has ? new Thickness(1) : default;
        }

        RefreshHead();
        PropertyChangedEventHandler handler = (_, e) =>
        {
            if (e.PropertyName is nameof(AccountChoice.Head) or nameof(AccountChoice.HasHead))
            {
                RefreshHead();
            }
        };
        item.PropertyChanged += handler;
        _headHandlers.Add((item, handler));

        var name = new TextBlock
        {
            Text = item.DisplayName,
            FontSize = 13,
            FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(iconHost);

        var textHost = new Border { Padding = new Thickness(10, 0, 8, 0), Child = name };
        Grid.SetColumn(textHost, 1);
        grid.Children.Add(textHost);

        if (selected)
        {
            var badge = BuildCheckBadge();
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }

        var layer = new Panel();
        layer.Children.Add(grid);
        if (selected)
        {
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
            onPick(item);
        };
        return button;
    }

    /// <summary>选中标记：强调色圆底 + 对勾（与实例选择面板一致）。</summary>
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

    /// <summary>「添加账号」：关掉浮层后由宿主弹出三标签添加面板。</summary>
    private Button BuildAddButton(Action onAdd)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(new IconParkIcon
        {
            Kind = "IconPlus",
            Width = 13,
            Height = 13,
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(new TextBlock
        {
            Text = L.T("Account.Add.Title", "添加账号"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var button = new Button
        {
            Classes = { "primary", "dialog-action" },
            Height = 34,
            MinWidth = 0,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = content,
        };
        button.Click += (_, _) =>
        {
            MofuPopover.Close(button);
            onAdd();
        };
        return button;
    }

    private static Button BuildManageButton(Action onManage)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(new IconParkIcon
        {
            Kind = "IconAccount",
            Width = 13,
            Height = 13,
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(new TextBlock
        {
            Text = L.T("Shell.AccountPicker.Manage", "管理账号"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var button = new Button
        {
            Classes = { "dialog-action", "dialog-secondary" },
            Height = 34,
            MinWidth = 0,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = content,
        };
        button.Click += (_, _) =>
        {
            MofuPopover.Close(button);
            onManage();
        };
        return button;
    }

    private Control BuildEmpty(Action onManage, Action onAdd)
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
                Kind = "IconAccount",
                Width = 22,
                Height = 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Shell.AccountPicker.Empty", "还没有登录任何账号"),
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Shell.AccountPicker.EmptyHint", "去账号页登录正版或添加离线账号"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });

        var add = BuildAddButton(onAdd);
        add.HorizontalAlignment = HorizontalAlignment.Center;
        add.Padding = new Thickness(16, 0);
        add.Margin = new Thickness(0, 10, 0, 0);
        panel.Children.Add(add);

        var go = new Button
        {
            Content = L.T("Shell.AccountPicker.GoManage", "前往账号页"),
            Classes = { "dialog-action", "dialog-secondary" },
            Height = 34,
            MinWidth = 0,
            Padding = new Thickness(16, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        go.Click += (_, _) =>
        {
            MofuPopover.Close(this);
            onManage();
        };
        panel.Children.Add(go);

        return panel;
    }
}
