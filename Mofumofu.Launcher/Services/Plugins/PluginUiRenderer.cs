using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Mofumofu.ExtensionAPI.UI;
using NekoUI.Controls;

namespace Mofumofu.Launcher.Services.Plugins;

/// <summary>
/// 把插件返回的声明式 <see cref="UiNode"/> 节点树渲染成 Avalonia 控件。
/// 只认识白名单里的节点类型；插件接触不到宿主控件对象，也拿不到可视化树，
/// 所有交互（点击 / 输入 / 开关）都通过回调标识转发回插件进程。
/// </summary>
internal sealed class PluginUiRenderer
{
    private const int MaxRenderDepth = 64;
    private const int MaxRenderNodes = 10_000;
    private const int MaxImageBytes = 4 * 1024 * 1024;

    private readonly string _pluginName;
    private readonly Action<string, string?, bool?> _invokeCallback;
    private int _rendered;

    public PluginUiRenderer(string pluginName, Action<string, string?, bool?> invokeCallback)
    {
        _pluginName = pluginName;
        _invokeCallback = invokeCallback;
    }

    public static Control CreatePlaceholder(string text) =>
        new TextBlock
        {
            Text = text,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };

    public Control Render(UiNode? root)
    {
        if (root is null) return new Border();
        _rendered = 0;
        try
        {
            return Build(root, 0);
        }
        catch (Exception error)
        {
            PluginLog.Write(_pluginName, "界面渲染失败：" + error.Message);
            return CreatePlaceholder(Localization.Localization.T(
                "Pages.Plugins.ContentFailed", "插件 {0} 的内容构建失败", _pluginName));
        }
    }

    private Control Build(UiNode node, int depth)
    {
        if (depth > MaxRenderDepth || ++_rendered > MaxRenderNodes)
        {
            return CreatePlaceholder("界面节点超出限制");
        }

        Control control = node.Type switch
        {
            UiNodeTypes.Text => BuildText(node),
            UiNodeTypes.Button => BuildButton(node),
            UiNodeTypes.Stack => BuildStack(node, Orientation.Vertical, depth),
            UiNodeTypes.Row => BuildStack(node, Orientation.Horizontal, depth),
            UiNodeTypes.Card => BuildCard(node, depth),
            UiNodeTypes.Grid => BuildGrid(node, depth),
            UiNodeTypes.Scroll => BuildScroll(node, depth),
            UiNodeTypes.Divider => new Border
            {
                Height = 1,
                Background = ThemeTokens.Brush("NekoBorderBrush"),
                Margin = new Thickness(0, 2),
            },
            UiNodeTypes.Spacer => new Border
            {
                Width = node.Size ?? 8,
                Height = node.Size ?? 8,
            },
            UiNodeTypes.Icon => BuildIcon(node),
            UiNodeTypes.Image => BuildImage(node),
            UiNodeTypes.Progress => BuildProgress(node),
            UiNodeTypes.Input => BuildInput(node),
            UiNodeTypes.Toggle => BuildToggle(node),
            _ => CreatePlaceholder("不支持的界面节点：" + node.Type),
        };

        ApplyCommon(control, node);
        return control;
    }

    private static void ApplyCommon(Control control, UiNode node)
    {
        if (node.Width is > 0 and <= 4000) control.Width = node.Width.Value;
        if (node.Height is > 0 and <= 4000) control.Height = node.Height.Value;
        if (node.Visible == false) control.IsVisible = false;
        if (!string.IsNullOrEmpty(node.Tooltip)) ToolTip.SetTip(control, node.Tooltip);
    }

    private static Control BuildText(UiNode node)
    {
        var text = new TextBlock
        {
            Text = node.Text ?? string.Empty,
            FontSize = node.FontSize is > 0 and <= 96 ? node.FontSize.Value : 12.5,
            FontWeight = node.Bold == true ? FontWeight.SemiBold : FontWeight.Normal,
            TextWrapping = node.Wrap == true ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = node.Wrap == true ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        IBrush? brush = ToneBrush(node.Tone) ?? ThemeTokens.Brush("NekoTextBrush");
        text.Foreground = brush;
        return text;
    }

    private Control BuildButton(UiNode node)
    {
        var button = new Button
        {
            Content = node.Text ?? string.Empty,
            IsEnabled = node.Enabled != false,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        if (string.Equals(node.Tone, UiTones.Accent, StringComparison.OrdinalIgnoreCase) || node.Tone is null)
        {
            button.Classes.Add("primary");
        }
        else if (string.Equals(node.Tone, UiTones.Danger, StringComparison.OrdinalIgnoreCase))
        {
            button.Classes.Add("danger");
        }

        if (node.Callback is { Length: > 0 } callback)
        {
            string id = callback;
            button.Click += (_, _) => _invokeCallback(id, null, null);
        }

        return button;
    }

    private Control BuildStack(UiNode node, Orientation orientation, int depth)
    {
        var panel = new StackPanel
        {
            Orientation = orientation,
            Spacing = node.Spacing is >= 0 and <= 64 ? node.Spacing.Value : 8,
        };
        if (node.Padding is > 0) panel.Margin = new Thickness(node.Padding.Value);
        AddChildren(panel.Children, node.Children, depth);
        return panel;
    }

    private Control BuildCard(UiNode node, int depth)
    {
        var panel = new StackPanel
        {
            Spacing = node.Spacing is >= 0 and <= 64 ? node.Spacing.Value : 6,
        };
        AddChildren(panel.Children, node.Children, depth);
        return new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = ThemeTokens.Brush("NekoCardBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            Padding = node.Padding is >= 0 and <= 64 ? new Thickness(node.Padding.Value) : new Thickness(12),
            Child = panel,
        };
    }

    private Control BuildGrid(UiNode node, int depth)
    {
        int columns = Math.Clamp(node.Columns ?? 1, 1, 16);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(",", Repeat("*", columns))),
            RowDefinitions = new RowDefinitions("Auto"),
        };

        if (node.Children is { } children)
        {
            foreach (UiNode child in children)
            {
                if (child is null) continue;
                Control control = Build(child, depth + 1);
                int column = Math.Clamp(child.Column ?? 0, 0, columns - 1);
                Grid.SetColumn(control, column);
                Grid.SetColumnSpan(control, Math.Clamp(child.ColumnSpan ?? 1, 1, columns - column));
                Grid.SetRow(control, Math.Max(0, child.Row ?? 0));
                grid.Children.Add(control);
            }
        }

        return grid;
    }

    private Control BuildScroll(UiNode node, int depth)
    {
        var panel = new StackPanel { Spacing = node.Spacing is >= 0 and <= 64 ? node.Spacing.Value : 8 };
        AddChildren(panel.Children, node.Children, depth);
        return new ScrollViewer
        {
            Content = panel,
            MaxHeight = node.Height is > 0 and <= 4000 ? node.Height.Value : 360,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
    }

    private void AddChildren(Avalonia.Controls.Controls children, List<UiNode>? nodes, int depth)
    {
        if (nodes is null) return;
        foreach (UiNode child in nodes)
        {
            if (child is null) continue;
            children.Add(Build(child, depth + 1));
        }
    }

    private static Control BuildIcon(UiNode node)
    {
        double size = node.Size is > 0 and <= 128 ? node.Size.Value : 16;
        return new IconParkIcon
        {
            Kind = node.Kind ?? string.Empty,
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private static Control BuildImage(UiNode node)
    {
        var image = new Image { Stretch = Stretch.Uniform };
        string? source = node.Source;

        if (!string.IsNullOrEmpty(source) && source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            int comma = source.IndexOf(',');
            if (comma > 0 && source[..comma].Contains(";base64", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    byte[] bytes = Convert.FromBase64String(source[(comma + 1)..]);
                    if (bytes.Length <= MaxImageBytes)
                    {
                        using var stream = new MemoryStream(bytes);
                        image.Source = new Bitmap(stream);
                    }
                }
                catch
                {
                    // 解码失败：留空图片占位
                }
            }
        }

        return image;
    }

    private static Control BuildProgress(UiNode node)
    {
        double percent = Math.Clamp(node.Percent ?? 0, 0, 100);
        return new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = percent,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = ThemeTokens.Brush("NekoBorderBrush"),
            Foreground = ThemeTokens.Brush("NekoAccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private Control BuildInput(UiNode node)
    {
        var box = new TextBox
        {
            Text = node.Value ?? string.Empty,
            PlaceholderText = node.Placeholder ?? string.Empty,
            AcceptsReturn = node.Wrap == true,
            IsEnabled = node.Enabled != false,
        };

        if (node.Callback is { Length: > 0 } callback)
        {
            string id = callback;
            box.TextChanged += (_, _) => _invokeCallback(id, box.Text ?? string.Empty, null);
        }

        return box;
    }

    private Control BuildToggle(UiNode node)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };

        var toggle = new ToggleSwitch
        {
            IsChecked = node.Checked == true,
            IsEnabled = node.Enabled != false,
            VerticalAlignment = VerticalAlignment.Center,
            OnContent = string.Empty,
            OffContent = string.Empty,
        };

        if (!string.IsNullOrEmpty(node.Text))
        {
            row.Children.Add(new TextBlock
            {
                Text = node.Text,
                FontSize = 12.5,
                Foreground = ToneBrush(node.Tone) ?? ThemeTokens.Brush("NekoTextBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        row.Children.Add(toggle);

        if (node.Callback is { Length: > 0 } callback)
        {
            string id = callback;
            toggle.IsCheckedChanged += (_, _) => _invokeCallback(id, null, toggle.IsChecked == true);
        }

        return row;
    }

    private static IBrush? ToneBrush(string? tone)
    {
        if (string.IsNullOrWhiteSpace(tone)) return null;
        return tone.Trim().ToLowerInvariant() switch
        {
            UiTones.Muted => ThemeTokens.Brush("NekoMutedBrush"),
            UiTones.Accent => ThemeTokens.Brush("NekoAccentBrush"),
            UiTones.Danger => ThemeTokens.Brush("NekoDangerBrush"),
            UiTones.Success => ThemeTokens.Brush("NekoSuccessBrush"),
            UiTones.Warning => ThemeTokens.Brush("NekoWarningBrush"),
            _ => TryHexColor(tone.Trim()),
        };
    }

    private static IBrush? TryHexColor(string value)
    {
        if (!value.StartsWith('#')) return null;
        try
        {
            return new SolidColorBrush(Color.Parse(value));
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> Repeat(string value, int count)
    {
        for (int i = 0; i < count; i++) yield return value;
    }
}
