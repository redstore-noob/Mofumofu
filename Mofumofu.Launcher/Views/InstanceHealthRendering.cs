using System;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MofuCore.Tools;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 实例体检结果的共享渲染：工具页（<see cref="InstanceHealthPage"/>）与实例页的体检结果弹窗
/// （<see cref="InstanceHealthDialogContent"/>）共用同一套计数徽标、结论徽标、占位卡片与问题卡片，
/// 文案全部走 Creator.InstanceHealth.* 本地化键。这里只负责把报告变成控件，不持有状态、不读磁盘；
/// 测试依赖的控件名由调用方传入，工具页原有的锚点（InstanceHealthVerdict / InstanceHealthErrorCount …）保持不变。
/// </summary>
internal static class InstanceHealthRendering
{
    /// <summary>计数徽标：大号数字 + 语义色小标签，放在对应语义的柔和底色胶囊里。</summary>
    public static Control CounterBadge(string label, int count, string accentKey, string softKey, string countName)
    {
        var countBlock = new TextBlock
        {
            Name = countName,
            Text = count.ToString(CultureInfo.InvariantCulture),
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush(accentKey),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var labelBlock = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = ThemeTokens.Brush(accentKey),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 2),
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        row.Children.Add(countBlock);
        row.Children.Add(labelBlock);
        return new Border
        {
            Background = ThemeTokens.Brush(softKey),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 5),
            Child = row,
        };
    }

    /// <summary>结论配色：有错误用危险色，只有警告用警告色，其余（通过）用成功色。</summary>
    public static (string AccentKey, string SoftKey) VerdictColors(InstanceHealthReport report)
    {
        if (report.ErrorCount > 0) return ("NekoDangerBrush", "NekoDangerSoftBrush");
        if (report.WarningCount > 0) return ("NekoWarningBrush", "NekoWarningSoftBrush");
        return ("NekoSuccessBrush", "NekoSuccessSoftBrush");
    }

    /// <summary>语义色胶囊：结论文字用半透明底 + 语义色；<paramref name="textName"/> 是测试 / 自动化锚点。</summary>
    public static Control Pill(string text, string accentKey, string softKey, string? textName, double fontSize = 12.5)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush(accentKey),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!string.IsNullOrEmpty(textName)) label.Name = textName;
        return new Border
        {
            Background = ThemeTokens.Brush(softKey),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 5),
            Child = label,
        };
    }

    /// <summary>工具页沿用的结论徽标（通过 / 需要处理），文字控件名默认 InstanceHealthVerdict。</summary>
    public static Control VerdictBadge(InstanceHealthReport report, string verdictName = "InstanceHealthVerdict")
    {
        bool needsAttention = report.ErrorCount > 0 || report.WarningCount > 0;
        string text = needsAttention
            ? L.T("Creator.InstanceHealth.Summary.NeedsAttention", "需要处理")
            : L.T("Creator.InstanceHealth.Summary.Passed", "通过");
        (string accentKey, string softKey) = VerdictColors(report);
        return Pill(text, accentKey, softKey, verdictName);
    }

    public static Control PlaceholderCard(string text, string glyphKey = "IconFluentList", string brushKey = "NekoMutedBrush")
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new IconParkIcon
        {
            Kind = glyphKey,
            Width = 15,
            Height = 15,
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Foreground = ThemeTokens.Brush(brushKey),
            VerticalAlignment = VerticalAlignment.Center,
        });

        return new Border
        {
            Background = ThemeTokens.Brush("NekoCardSoftBrush"),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10),
            Child = row,
        };
    }

    public static Control BuildFindingCard(InstanceHealthFinding finding)
    {
        (string accentKey, string softKey, string severityKey) = SeverityStyle(finding.Severity);
        (string title, string detail, string suggestion) = LocalizeFinding(finding);

        var body = new StackPanel { Spacing = 6 };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock
        {
            Text = L.T(severityKey, finding.Severity.ToString()),
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush(accentKey),
            VerticalAlignment = VerticalAlignment.Center,
        });
        head.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });
        body.Children.Add(head);

        body.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 12.5,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        body.Children.Add(new TextBlock
        {
            Text = L.T("Creator.InstanceHealth.Suggestion.Prefix", "建议：") + suggestion,
            FontSize = 12,
            Foreground = ThemeTokens.Brush(accentKey),
            TextWrapping = TextWrapping.Wrap,
        });

        if (finding.Files.Count > 0)
        {
            const int maxFiles = 8;
            string files = string.Join(", ", finding.Files.Take(maxFiles));
            if (finding.Files.Count > maxFiles)
                files += " … (+" + (finding.Files.Count - maxFiles).ToString(CultureInfo.InvariantCulture) + ")";
            body.Children.Add(new TextBlock
            {
                Text = L.T("Creator.InstanceHealth.Files.Prefix", "相关文件：{0}", files),
                FontSize = 11.5,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        return new Border
        {
            Background = ThemeTokens.Brush(softKey),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10),
            Child = body,
        };
    }

    public static (string AccentKey, string SoftKey, string SeverityKey) SeverityStyle(InstanceHealthSeverity severity) => severity switch
    {
        InstanceHealthSeverity.Error => ("NekoDangerBrush", "NekoDangerSoftBrush", "Creator.InstanceHealth.Severity.Error"),
        InstanceHealthSeverity.Warning => ("NekoWarningBrush", "NekoWarningSoftBrush", "Creator.InstanceHealth.Severity.Warning"),
        _ => ("NekoInfoBrush", "NekoInfoSoftBrush", "Creator.InstanceHealth.Severity.Info"),
    };

    public static (string Title, string Detail, string Suggestion) LocalizeFinding(InstanceHealthFinding finding)
    {
        object?[] args = finding.Args.Select(arg => (object?)arg).ToArray();
        string prefix = "Creator.InstanceHealth.Finding." + finding.Code;
        return (
            L.T(prefix + ".Title", finding.Title, args),
            L.T(prefix + ".Detail", finding.Detail, args),
            L.T(prefix + ".Suggestion", finding.Suggestion, args));
    }
}
