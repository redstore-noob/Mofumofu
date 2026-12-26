using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using MofuCore.Tools;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 实例页「实例体检」的结果弹窗内容：顶部是实例名与版本 / 加载器，中部是结论、错误 / 警告 / 提示计数
/// 与可滚动的发现卡片（复用 <see cref="InstanceHealthRendering"/>，与完整工具页同一套文案、配色和问题卡片），
/// 底部提供「打开完整体检工具」与「关闭」。只呈现传入的报告，不会再次触发扫描。
/// </summary>
public sealed class InstanceHealthDialogContent : StackPanel
{
    /// <summary>弹窗内容宽度：540 在 1100 宽窗口下仍留有足够边距。</summary>
    public const double ContentWidth = 540;

    /// <summary>发现问题列表的最大高度；超出后列表内部滚动，保证弹窗整体不越过 720 高的窗口。</summary>
    public const double FindingsMaxHeight = 348;

    public InstanceHealthDialogContent(InstanceInfo instance, InstanceHealthReport report)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(report);

        InstanceId = instance.Id;
        Report = report;
        Name = "InstanceHealthDialogContent";
        Width = ContentWidth;
        Spacing = 12;

        string unknown = L.T("Creator.InstanceHealth.Info.Unknown", "未知");
        string loader = FirstNonEmpty(report.Request.Loader, instance.Loader, unknown);
        string minecraft = FirstNonEmpty(report.Request.MinecraftVersion, instance.Version, unknown);

        InstanceNameText = new TextBlock
        {
            Name = "InstanceHealthDialogInstanceName",
            Text = instance.Name,
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        InstanceMetaText = new TextBlock
        {
            Name = "InstanceHealthDialogInstanceMeta",
            Text = L.T("Creator.InstanceHealth.Info.Loader", "加载器：{0}", loader) + "  ·  " +
                   L.T("Creator.InstanceHealth.Info.McVersion", "Minecraft：{0}", minecraft),
            FontSize = 12,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        };

        Children.Add(BuildHeader());
        Children.Add(BuildSummary(report));
        Children.Add(BuildFindings(report));
        Children.Add(BuildFooter());
    }

    /// <summary>本次弹窗对应的实例 id。</summary>
    public string InstanceId { get; }

    /// <summary>本次弹窗展示的体检报告。</summary>
    public InstanceHealthReport Report { get; }

    public TextBlock InstanceNameText { get; }

    public TextBlock InstanceMetaText { get; }

    /// <summary>问题卡片列表（健康时只有一张通过占位卡）。</summary>
    public StackPanel FindingsHost { get; private set; } = null!;

    /// <summary>发现列表的滚动容器：问题很多时只滚动这一块，头部与操作按钮始终可见。</summary>
    public ScrollViewer FindingsScroll { get; private set; } = null!;

    public Button CloseButton { get; private set; } = null!;

    public Button OpenToolButton { get; private set; } = null!;

    private static string FirstNonEmpty(string? preferred, string? fallback, string placeholder)
    {
        if (!string.IsNullOrWhiteSpace(preferred)) return preferred.Trim();
        if (!string.IsNullOrWhiteSpace(fallback)) return fallback.Trim();
        return placeholder;
    }

    private Control BuildHeader()
    {
        var iconBadge = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(12),
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new IconParkIcon
            {
                Kind = "IconFluentHeart",
                Width = 20,
                Height = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var titles = new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        titles.Children.Add(InstanceNameText);
        titles.Children.Add(InstanceMetaText);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        header.Children.Add(iconBadge);
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);
        return header;
    }

    private static Control BuildSummary(InstanceHealthReport report)
    {
        // 「问题」只数需要处理的错误与警告；提示不影响健康结论，单独用提示徽标呈现。
        int problemCount = report.ErrorCount + report.WarningCount;
        bool healthy = problemCount == 0;
        string verdictText = healthy
            ? L.T("Instances.Health.Verdict.Healthy", "健康")
            : L.T("Instances.Health.Verdict.Problems", "发现 {0} 项问题", problemCount);
        (string accentKey, string softKey) = InstanceHealthRendering.VerdictColors(report);

        var badges = new WrapPanel
        {
            Name = "InstanceHealthDialogBadges",
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 8,
        };
        badges.Children.Add(InstanceHealthRendering.Pill(verdictText, accentKey, softKey, "InstanceHealthDialogVerdict", 13.5));
        badges.Children.Add(InstanceHealthRendering.CounterBadge(
            L.T("Creator.InstanceHealth.Summary.Errors", "错误"),
            report.ErrorCount,
            "NekoDangerBrush",
            "NekoDangerSoftBrush",
            "InstanceHealthDialogErrorCount"));
        badges.Children.Add(InstanceHealthRendering.CounterBadge(
            L.T("Creator.InstanceHealth.Summary.Warnings", "警告"),
            report.WarningCount,
            "NekoWarningBrush",
            "NekoWarningSoftBrush",
            "InstanceHealthDialogWarningCount"));
        badges.Children.Add(InstanceHealthRendering.CounterBadge(
            L.T("Creator.InstanceHealth.Summary.Infos", "提示"),
            report.InfoCount,
            "NekoInfoBrush",
            "NekoInfoSoftBrush",
            "InstanceHealthDialogInfoCount"));

        var summary = new StackPanel { Spacing = 8 };
        summary.Children.Add(badges);
        summary.Children.Add(new TextBlock
        {
            Name = "InstanceHealthDialogScope",
            Text = L.T("Creator.InstanceHealth.Summary.Scope", "共扫描 {0} 个 jar，识别出 {1} 个模组。",
                report.ModFileCount, report.RecognizedModCount),
            FontSize = 12,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        if (report.Request.SharedModsDirectory)
        {
            summary.Children.Add(new TextBlock
            {
                Name = "InstanceHealthDialogSharedMods",
                Text = L.T("Creator.InstanceHealth.Info.SharedMods",
                    "未开启版本隔离：该实例与其他实例共用 mods 目录，体检结果可能包含别的实例的模组。"),
                FontSize = 11.5,
                Foreground = ThemeTokens.Brush("NekoWarningBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        return summary;
    }

    private Control BuildFindings(InstanceHealthReport report)
    {
        var host = new StackPanel { Name = "InstanceHealthDialogFindingsHost", Spacing = 8 };
        if (report.Findings.Count == 0)
        {
            host.Children.Add(InstanceHealthRendering.PlaceholderCard(
                L.T("Creator.InstanceHealth.Empty.None", "没有发现依赖或加载器问题。"),
                "IconFluentCheck",
                "NekoSuccessBrush"));
        }
        else
        {
            foreach (InstanceHealthFinding finding in report.Findings)
                host.Children.Add(InstanceHealthRendering.BuildFindingCard(finding));
        }

        FindingsHost = host;
        FindingsScroll = new ScrollViewer
        {
            Name = "InstanceHealthDialogFindingsScroll",
            MaxHeight = FindingsMaxHeight,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = host,
        };
        return FindingsScroll;
    }

    private Control BuildFooter()
    {
        CloseButton = MofuDialog.Secondary(L.T("Common.Close", "关闭"), () => MofuDialog.Close(this));
        CloseButton.Name = "InstanceHealthDialogCloseButton";
        OpenToolButton = MofuDialog.Primary(
            L.T("Instances.Health.OpenTool", "打开完整体检工具"),
            OpenFullTool,
            DialogIcon.ArrowRight);
        OpenToolButton.Name = "InstanceHealthDialogOpenToolButton";
        ToolTip.SetTip(OpenToolButton, L.T("Instances.Health.OpenToolTip",
            "打开「实例体检」工具页：可切换实例、复制报告并查看检查范围与局限。"));
        return MofuDialog.Footer(CloseButton, OpenToolButton);
    }

    private void OpenFullTool()
    {
        // 先关掉结果弹窗再切页：弹窗宿主挂在主窗口上，不关的话会盖到工具页上。
        // 完整工具页自带实例下拉框，可在那里切换实例、复制报告与查看检查范围。
        MofuDialog.Close(this);
        Shell.GoTool("instancehealth");
    }
}
