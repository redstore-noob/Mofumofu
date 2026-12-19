using NekoUI.Controls;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 创作中心各工具页共用的 UI 骨架：分组卡片、表单行、按钮与代码块。
/// 表单行统一「固定标签列 + 控件列」：标签从同一列开始、控件紧跟其后左对齐，
/// 不再随窗口宽度把控件甩到最右边留下一大片空白。
/// </summary>
internal static class ToolUi
{
    /// <summary>标签列固定宽度：所有工具页的控件都从这一列之后开始，视觉上对齐成一条线。</summary>
    public const double LabelColumnWidth = 200;

    /// <summary>卡片在工具页网格里占的列数：1 = 半宽，2 = 独占整行（代码块 / 预览这类宽内容）。</summary>
    public static readonly AttachedProperty<int> SpanProperty =
        AvaloniaProperty.RegisterAttached<Control, int>("Span", typeof(ToolUi));

    public static int GetSpan(Control control) => control.GetValue(SpanProperty);

    public static void SetSpan(Control control, int value) => control.SetValue(SpanProperty, value);

    /// <summary>把卡片标成独占整行。</summary>
    public static T FullWidth<T>(T control) where T : Control
    {
        SetSpan(control, 2);
        return control;
    }

    /// <summary>没有显式宽度的输入控件默认宽度。</summary>
    public const double DefaultInputWidth = 260;

    public static Border Group(string iconKey, string title, string? hint, params Control[] children)
    {
        var panel = new StackPanel();
        panel.Children.Add(Header(iconKey, title, hint));
        foreach (var child in children)
        {
            DetachFromParent(child);
            panel.Children.Add(child);
        }

        return new Border
        {
            Classes = { "setting-group" },
            Child = panel,
        };
    }

    public static Grid Header(string iconKey, string title, string? hint)
    {
        var headerText = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        headerText.Children.Add(new TextBlock { Text = title, Classes = { "group-title" } });
        if (!string.IsNullOrWhiteSpace(hint))
        {
            headerText.Children.Add(new TextBlock { Text = hint, Classes = { "row-hint" } });
        }
        Grid.SetColumn(headerText, 1);

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(0, 0, 0, 8),
        };
        header.Children.Add(new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = UiShapes.IconContainer,
            Background = Services.ThemeTokens.Brush("NekoAccentSoftBrush"),
            Child = new IconParkIcon
            {
                Kind = iconKey,
                Width = 15,
                Height = 15,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });
        header.Children.Add(headerText);
        return header;
    }

    public static Border Row(string label, string? hint, Control control)
    {
        var left = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 16, 0) };
        left.Children.Add(new TextBlock { Text = label, Classes = { "row-label" } });
        if (!string.IsNullOrWhiteSpace(hint))
        {
            left.Children.Add(new TextBlock { Text = hint, Classes = { "row-hint" } });
        }

        return RowCore(left, control);
    }

    public static Border Row(string label, Control control) => Row(label, null, control);

    public static Border RowWithHintControl(string label, TextBlock hint, Control control)
    {
        hint.Classes.Add("row-hint");
        var left = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 16, 0) };
        left.Children.Add(new TextBlock { Text = label, Classes = { "row-label" } });
        left.Children.Add(hint);
        return RowCore(left, control);
    }

    private static Border RowCore(StackPanel left, Control control)
    {
        DetachFromParent(control);
        control.VerticalAlignment = VerticalAlignment.Center;
        // 控件列是星号列：默认拉伸的控件改成贴左，宽度由控件自己（或显式 Width）决定
        if (control.HorizontalAlignment == HorizontalAlignment.Stretch)
        {
            control.HorizontalAlignment = HorizontalAlignment.Left;
        }

        Grid.SetColumn(control, 1);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions($"{LabelColumnWidth},*") };
        grid.Children.Add(left);
        grid.Children.Add(control);

        return new Border
        {
            Classes = { "setting-row" },
            Child = grid,
        };
    }

    public static Border SoftBlock(Control content)
    {
        DetachFromParent(content);
        return new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(12, 10),
            Child = content,
        };
    }

    public static StackPanel Actions(params Control[] buttons)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
        };
        foreach (var button in buttons)
        {
            DetachFromParent(button);
            row.Children.Add(button);
        }

        return row;
    }

    public static TextBlock Status(string text) => new()
    {
        Text = text,
        Classes = { "caption" },
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 8, 0, 2),
    };

    public static ToggleSwitch Switch(bool isChecked = false) => new()
    {
        IsChecked = isChecked,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // ---------------- 基础控件 ----------------

    public static TextBlock Caption(string text) =>
        new() { Text = text, Classes = { "caption" }, TextWrapping = TextWrapping.Wrap };

    public static TextBox Input(string text, string? placeholder = null) => new()
    {
        Text = text,
        PlaceholderText = placeholder,
        FontSize = 12.5,
        Height = 32,
        Width = DefaultInputWidth,
        HorizontalAlignment = HorizontalAlignment.Left,
    };

    public static ComboBox Choice(params string[] items) => new()
    {
        ItemsSource = items,
        SelectedIndex = 0,
        FontSize = 12.5,
        Height = 32,
        Width = 220,
        HorizontalAlignment = HorizontalAlignment.Left,
    };

    public static Button GhostButton(string text) => new()
    {
        Content = text,
        Classes = { "ghost" },
        Height = 32,
        Padding = new Thickness(14, 0),
    };

    public static Button PrimaryButton(string text) => new()
    {
        Content = text,
        Classes = { "primary" },
        Height = 32,
        Padding = new Thickness(16, 0),
    };

    public static SelectableTextBlock Code(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontFamily = ThemeTokens.MonoFont,
        FontSize = 11.5,
        Foreground = Services.ThemeTokens.Brush("NekoTextBrush"),
    };

    /// <summary>目录结构 / 文件清单里的一行：图标 + 路径 + 右侧说明。</summary>
    public static Control FileRow(string glyphKey, string name, string info)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

        row.Children.Add(new IconParkIcon
        {
            Kind = glyphKey,
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var label = new TextBlock
        {
            Text = name,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Foreground = Services.ThemeTokens.Brush("NekoTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(label, 1);
        row.Children.Add(label);

        var hint = new TextBlock
        {
            Text = info,
            Classes = { "caption" },
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(hint, 2);
        row.Children.Add(hint);

        return row;
    }

    /// <summary>工具页自己的左上角返回按钮：点击回到桌面，由各工具页放进自己的页面布局。</summary>
    public static Button BackButton()
    {
        var button = new Button
        {
            Name = "ToolPageBackButton",
            Width = 34,
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "round", "page-back" },
            Content = new IconParkIcon { Kind = "IconArrowLeft", Width = 15, Height = 15 },
        };
        ToolTip.SetTip(button, L.T("Common.Back", "返回"));
        button.Click += (_, _) => Shell.BackToDesktop();
        return button;
    }

    /// <summary>给工具页套上它自己的返回按钮行：返回按钮随页面内容一起布局，由各工具页自己提供。</summary>
    public static Control FrameWithBack(Control body)
    {
        var back = BackButton();
        back.Margin = new Thickness(2, 0, 0, 8);
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        root.Children.Add(back);
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        return root;
    }

    /// <summary>工具页骨架：卡片按两列网格排布（窄屏自动单列），整页可纵向滚动。</summary>
    public static ScrollViewer Page(params Control[] groups)
    {
        var grid = new ToolCardGrid
        {
            Margin = new Thickness(2, 13, 10, 24),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        foreach (var group in groups)
        {
            DetachFromParent(group);
            grid.Children.Add(group);
        }

        return new ScrollViewer
        {
            Content = grid,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
    }

    /// <summary>控件换父级前先摘下来，避免 Avalonia「already has a visual parent」崩溃。</summary>
    public static void DetachFromParent(Control control)
    {
        switch (control.Parent)
        {
            case Panel panel:
                panel.Children.Remove(control);
                break;
            case Decorator decorator:
                decorator.Child = null;
                break;
            case ContentControl contentControl:
                contentControl.Content = null;
                break;
        }
    }
}
