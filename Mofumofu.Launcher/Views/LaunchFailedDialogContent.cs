using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>启动失败弹窗：失败阶段 + 失败原因 + 下一步建议 + 重试 / 查看日志 / 去实例页 / 关闭。</summary>
public static class LaunchFailedDialogContent
{
    private const double DialogWidth = 460;

    public static Control Build(string reason, string instanceName, string? failedStageId = null)
    {
        StackPanel panel = new() { Width = DialogWidth, Spacing = 12 };

        panel.Children.Add(BuildMetaLine(instanceName));
        if (!string.IsNullOrWhiteSpace(failedStageId)) panel.Children.Add(BuildStageLine(failedStageId));
        panel.Children.Add(BuildReasonCard(reason));
        panel.Children.Add(BuildSuggestionCard(failedStageId));
        panel.Children.Add(BuildButtonsRow());

        UiAnimations.Stagger(panel.Children, step: 32, milliseconds: 200, offsetY: 10);

        return panel;
    }

    private static Control BuildMetaLine(string instanceName)
    {
        var badge = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = UiShapes.IconContainer,
            Background = ThemeTokens.Brush("NekoWarningSoftBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "!",
                FontSize = 14,
                FontWeight = FontWeight.Bold,
                Foreground = ThemeTokens.Brush("NekoWarningBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var name = new TextBlock
        {
            Text = instanceName,
            FontSize = 12.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        row.Children.Add(badge);
        Grid.SetColumn(name, 1);
        row.Children.Add(name);
        return row;
    }

    private static Control BuildReasonCard(string reason)
    {
        return new Border
        {
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(12, 10),
            Child = new TextBlock
            {
                Text = reason,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                LineHeight = 21,
                Foreground = ThemeTokens.Brush("NekoTextBrush"),
            },
        };
    }

    private static Control BuildStageLine(string failedStageId)
    {
        return new TextBlock
        {
            Text = L.T("Launch.Flow.FailedStage", "失败阶段：{0}", LaunchFailureGuidance.StageTitle(failedStageId)),
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoDangerBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
    }

    private static Control BuildSuggestionCard(string? failedStageId)
    {
        return new Border
        {
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoAccentLineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(12, 9),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = L.T("Launch.Flow.SuggestionLabel", "下一步建议"),
                        FontSize = 11,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                    },
                    new TextBlock
                    {
                        Text = LaunchFailureGuidance.SuggestionFor(failedStageId),
                        FontSize = 12.5,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 20,
                        Foreground = ThemeTokens.Brush("NekoTextBrush"),
                    },
                },
            },
        };
    }

    private static Control BuildButtonsRow()
    {
        var row = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 10,
            LineSpacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0),
        };

        Button retry = new()
        {
            Content = L.T("Launch.Failed.Retry", "重试"),
            Classes = { "primary", "dialog-action" },
        };
        retry.WithIcon(DialogIcon.Refresh);
        retry.Click += (_, _) =>
        {
            MofuDialog.Close(retry);
            LaunchController.Shared.StartInteractive();
        };
        row.Children.Add(retry);

        Button logs = new()
        {
            Content = L.T("Launch.Flow.ViewLogs", "查看日志"),
            Classes = { "dialog-secondary", "dialog-action" },
        };
        logs.WithIcon(DialogIcon.ArrowRight);
        logs.Click += (_, _) =>
        {
            MofuDialog.Close(logs);
            Shell.Dialog(LaunchLogDialogContent.Build(), L.T("Launch.Flow.LogTitle", "启动日志"));
        };
        row.Children.Add(logs);

        Button instances = new()
        {
            Content = L.T("Launch.Failed.OpenInstances", "去实例页"),
            Classes = { "dialog-secondary", "dialog-action" },
        };
        instances.WithIcon(DialogIcon.ArrowRight);
        instances.Click += (_, _) =>
        {
            MofuDialog.Close(instances);
            Shell.Go("instances");
        };
        row.Children.Add(instances);

        var close = MofuDialog.Cancel(L.T("Launch.Failed.Close", "关闭"), () => MofuDialog.Close(row));
        row.Children.Add(close);

        return row;
    }
}
