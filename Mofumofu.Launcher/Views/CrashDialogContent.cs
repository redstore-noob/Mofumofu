using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using MofuCore.Log;
using MofuCore.Tools;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.LogShare;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

public sealed record CrashRescueInfo(string TargetDirectory, RewindSnapshot Snapshot);

public static class CrashDialogContent
{
    private const double DialogWidth = 760;
    private const double DialogMaxHeight = 560;

    private static IBrush TextBrush => ThemeTokens.Brush("NekoTextBrush");
    private static IBrush MutedBrush => ThemeTokens.Brush("NekoMutedBrush");
    private static IBrush DimBrush => ThemeTokens.Brush("NekoDimBrush");
    private static IBrush BorderBrush => ThemeTokens.Brush("NekoBorderBrush");
    private static IBrush AccentBrush => ThemeTokens.Brush("NekoAccentBrush");
    private static IBrush AccentSoftBrush => ThemeTokens.Brush("NekoAccentSoftBrush");
    private static IBrush FieldSoftBrush => ThemeTokens.Brush("NekoFieldSoftBrush");
    private static IBrush DangerBrush => ThemeTokens.Brush("NekoDangerBrush");
    private static IBrush WarningBrush => ThemeTokens.Brush("NekoWarningBrush");
    private static IBrush WarningSoftBrush => ThemeTokens.Brush("NekoWarningSoftBrush");
    private static IBrush SuccessBrush => ThemeTokens.Brush("NekoSuccessBrush");
    private static IBrush InfoBrush => ThemeTokens.Brush("NekoInfoBrush");

    private static readonly FontFamily MonoFont = ThemeTokens.MonoFont;

    public static Control Build(LogAnalysisResult result, string instanceName, CrashRescueInfo? rescue = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        StackPanel panel = new() { Width = DialogWidth, Spacing = 12 };

        panel.Children.Add(BuildMetaLine(result, instanceName));
        panel.Children.Add(BuildSummaryCard(result));
        if (rescue is not null)
        {
            panel.Children.Add(BuildRescueCard(rescue, instanceName));
        }
        if (result.Findings.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = L.T("Crash.Section.Findings", "分析结论（{0} 条）", result.Findings.Count),
                FontSize = 14,
                FontWeight = FontWeight.Bold,
                Foreground = TextBrush,
            });
            foreach (LogAnalysisFinding finding in result.Findings)
            {
                panel.Children.Add(BuildFindingCard(finding));
            }
        }

        if (result.ModIssues.Count > 0)
        {
            panel.Children.Add(BuildModIssuesCard(result));
        }

        panel.Children.Add(BuildButtonsRow(result));

        UiAnimations.Stagger(panel.Children, step: 32, milliseconds: 200, offsetY: 10);

        return new ScrollViewer
        {
            Content = panel,
            MaxHeight = DialogMaxHeight,
        };
    }

    private static Control BuildMetaLine(LogAnalysisResult result, string instanceName)
    {
        System.Collections.Generic.List<string> parts =
        [
            L.T("Crash.Meta.Instance", "实例") + " " + (string.IsNullOrWhiteSpace(instanceName) ? "—" : instanceName),
        ];
        if (result.MinecraftVersion.Length > 0)
        {
            parts.Add(L.T("Crash.Meta.Version", "版本") + " " + result.MinecraftVersion);
        }

        parts.Add(L.T("Crash.Meta.Loader", "加载器") + " " + result.ModLoader);
        if (result.JavaVersion.Length > 0)
        {
            parts.Add("Java " + result.JavaVersion);
        }

        if (result.MemoryMb > 0)
        {
            parts.Add(L.T("Crash.Meta.Memory", "内存") + " " + result.MemoryMb + " MiB");
        }

        if (result.ExitCode is int exitCode)
        {
            parts.Add(L.T("Crash.Meta.ExitCode", "退出码") + " " + exitCode);
        }

        return new TextBlock
        {
            Text = string.Join(" · ", parts),
            FontSize = 11.5,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };
    }

    private static Control BuildSummaryCard(LogAnalysisResult result)
    {
        StackPanel card = new() { Spacing = 6 };
        card.Children.Add(new TextBlock
        {
            Text = result.Summary,
            FontSize = 14.5,
            FontWeight = FontWeight.Bold,
            Foreground = TextBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        if (result.CrashDescription.Length > 0)
        {
            card.Children.Add(DimLine(L.T("Crash.Description", "崩溃场景") + "：" + result.CrashDescription));
        }

        if (result.CrashException.Length > 0)
        {
            card.Children.Add(DimLine(L.T("Crash.Exception", "首个异常") + "：" + Truncate(result.CrashException, 200)));
        }

        if (result.CrashReportPath.Length > 0)
        {
            card.Children.Add(DimLine(L.T("Crash.Report.Path", "崩溃报告") + "：" + result.CrashReportPath));
        }

        if (result.HsErrPath.Length > 0)
        {
            card.Children.Add(DimLine("hs_err：" + result.HsErrPath));
        }

        return new Border
        {
            Child = card,
            Background = AccentSoftBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(14),
        };
    }

    private static Control BuildRescueCard(CrashRescueInfo rescue, string instanceName)
    {
        StackPanel card = new() { Spacing = 8 };

        card.Children.Add(new TextBlock
        {
            Text = L.T("Crash.Rescue.Question", "救砖：游戏崩了，要回档到启动前的状态吗？"),
            FontSize = 14.5,
            FontWeight = FontWeight.Bold,
            Foreground = TextBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        card.Children.Add(DimLine(L.T("Crash.Rescue.Snapshot", "启动前快照：{0} · {1}",
            rescue.Snapshot.CreatedAt.LocalDateTime.ToString("MM-dd HH:mm:ss"),
            rescue.Snapshot.TotalSizeDisplay)));
        card.Children.Add(DimLine(L.T("Crash.Rescue.Safety",
            "回档会丢失本次启动后的进度；回档前会自动创建安全快照，随时可以反悔。")));

        Button rollback = new()
        {
            Content = L.T("Crash.Rescue.Action.Rollback", "一键救砖（回档到启动前）"),
            Classes = { "primary", "dialog-action" },
        };
        Button pick = new()
        {
            Content = L.T("Crash.Rescue.Action.Pick", "选择其他快照"),
            Classes = { "dialog-secondary", "dialog-action" },
        };
        rollback.WithIcon(DialogIcon.Refresh);
        pick.WithIcon(DialogIcon.ArrowRight);

        rollback.Click += async (_, _) =>
        {
            rollback.IsEnabled = false;
            pick.IsEnabled = false;
            object originalContent = rollback.Content!;
            MofuDialog.SetText(rollback, L.T("Crash.Rescue.Action.Busy", "正在救砖…"));
            try
            {
                RewindRollbackResult result = await RewindSystem.RollbackAsync(
                    rescue.TargetDirectory, rescue.Snapshot.Id, RewindKind.Instance);
                Shell.Toast(L.T("Crash.Rescue.Done", "救砖成功：已回档到启动前状态（安全快照 {0}）",
                    result.SafetySnapshot.Id));

                card.Children.Clear();
                card.Children.Add(new TextBlock
                {
                    Text = L.T("Crash.Rescue.DoneTitle", "救砖成功，已回档到启动前状态"),
                    FontSize = 14.5,
                    FontWeight = FontWeight.Bold,
                    Foreground = SuccessBrush,
                    TextWrapping = TextWrapping.Wrap,
                });
                card.Children.Add(DimLine(L.T("Crash.Rescue.DoneHint",
                    "回档前的状态已存为安全快照，随时可以反悔。现在可以重新启动游戏了。")));

                Button relaunch = new()
                {
                    Content = L.T("Crash.Rescue.Action.Relaunch", "重新启动游戏"),
                    Classes = { "primary", "dialog-action" },
                };
                relaunch.WithIcon(DialogIcon.Play);
                relaunch.Click += (_, _) =>
                {
                    MofuDialog.Close(relaunch);
                    LaunchController.Shared.StartInteractive();
                };
                card.Children.Add(relaunch);
            }
            catch (Exception e)
            {
                Shell.Toast(L.T("Crash.Rescue.Failed", "救砖失败：{0}", e.Message));
                rollback.Content = originalContent;
                rollback.IsEnabled = true;
                pick.IsEnabled = true;
            }
        };

        pick.Click += (_, _) =>
        {
            Shell.Dialog(
                RewindDialogContent.Build(instanceName, null, rescue.TargetDirectory, RewindKind.Instance),
                "Rewind");
        };

        card.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { rollback, pick },
        });

        return new Border
        {
            Child = card,
            Background = WarningSoftBrush,
            BorderBrush = WarningBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(14),
        };
    }

    private static Control BuildFindingCard(LogAnalysisFinding finding)
    {
        StackPanel card = new() { Spacing = 7 };

        StackPanel header = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
        header.Children.Add(BuildSeverityBadge(finding.Severity));
        header.Children.Add(new TextBlock
        {
            Text = finding.Title,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = TextBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        card.Children.Add(header);

        if (finding.Evidence.Count > 0)
        {
            card.Children.Add(new TextBlock
            {
                Text = string.Join("\n", finding.Evidence),
                FontFamily = MonoFont,
                FontSize = 11,
                Foreground = DimBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        for (int index = 0; index < finding.Decisions.Count; index++)
        {
            TextBlock step = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
            step.Inlines ??= new InlineCollection();
            step.Inlines.Add(new Run { Text = (index + 1) + ".  ", Foreground = AccentBrush, FontWeight = FontWeight.Bold });
            step.Inlines.Add(new Run { Text = finding.Decisions[index] });
            card.Children.Add(step);
        }

        return new Border
        {
            Child = card,
            Background = FieldSoftBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(12),
        };
    }

    private static Control BuildSeverityBadge(LogAnalysisSeverity severity)
    {
        (IBrush brush, string text) = severity switch
        {
            LogAnalysisSeverity.Critical => (DangerBrush, L.T("Crash.Severity.Critical", "严重")),
            LogAnalysisSeverity.Warning => (WarningBrush, L.T("Crash.Severity.Warning", "可疑")),
            _ => (InfoBrush, L.T("Crash.Severity.Info", "信息")),
        };
        return new Border
        {
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Foreground = OnColor(brush),
            },
            Background = brush,
            CornerRadius = UiShapes.Button,
            Padding = new Thickness(8, 2, 8, 3),
            VerticalAlignment = VerticalAlignment.Top,
        };
    }

    /// <summary>
    /// 语义色徽标上的字色：按底色亮度选深/白。深色主题下 NekoWarningBrush / NekoInfoBrush 本身很亮，
    /// 再压白字会看不清；判定规则与 ThemeManager 的 onAccent 一致。
    /// </summary>
    private static IBrush OnColor(IBrush background)
    {
        if (background is not ISolidColorBrush { Color: var c }) return Brushes.White;
        return new SolidColorBrush(c.R * 0.299 + c.G * 0.587 + c.B * 0.114 > 140
            ? Color.Parse("#06121A")
            : Colors.White);
    }

    private static Control BuildModIssuesCard(LogAnalysisResult result)
    {
        StackPanel card = new() { Spacing = 5 };
        card.Children.Add(new TextBlock
        {
            Text = L.T("Crash.Section.ModIssues", "模组依赖 / 冲突明细"),
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = TextBrush,
        });
        foreach (ModDependencyIssue issue in result.ModIssues)
        {
            card.Children.Add(new TextBlock
            {
                Text = "• " + issue,
                FontSize = 12.5,
                Foreground = TextBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        return new Border
        {
            Child = card,
            Background = FieldSoftBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(12),
        };
    }

    private static Control BuildButtonsRow(LogAnalysisResult result)
    {
        var row = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };

        string reportPath = result.CrashReportPath;
        string hsErrPath = result.HsErrPath;

        Button copyButton = new()
        {
            Content = L.T("Crash.Action.Copy", "复制诊断"),
            Classes = { "primary", "dialog-action" },
        };
        copyButton.WithIcon(DialogIcon.Copy);
        copyButton.Click += async (_, _) =>
        {
            try
            {
                if (TopLevel.GetTopLevel(copyButton)?.Clipboard is { } clipboard)
                {
                    await clipboard.SetTextAsync(result.BuildPlainText());
                    MofuDialog.SetText(copyButton, L.T("Crash.Action.Copied", "已复制 ✓"));
                }
            }
            catch
            {
            }
        };
        row.Children.Add(copyButton);
        Button agentButton = new()
        {
            Content = L.T("Agent.Task.Crash.Action", "用 MofuAgent 排查"),
            Classes = { "dialog-secondary", "dialog-action" },
        };
        agentButton.WithIcon(DialogIcon.ArrowRight);
        agentButton.Click += (_, _) =>
        {
            if (Shell.OpenAgentTask(LauncherAgentTasks.DiagnoseCrash(result)))
                MofuDialog.Close(agentButton);
        };
        row.Children.Add(agentButton);

        row.Children.Add(BuildShareButton(result));

        if (File.Exists(reportPath))
        {
            row.Children.Add(BuildOpenButton(L.T("Crash.Action.OpenReport", "打开崩溃报告"), reportPath));
        }
        else if (File.Exists(hsErrPath))
        {
            row.Children.Add(BuildOpenButton(L.T("Crash.Action.OpenHsErr", "打开 JVM 错误日志"), hsErrPath));
        }

        return row;
    }

    /// <summary>崩溃日志分享：LogShare 分析 + 生成分享链接（原「LogShare 崩溃分析」插件的功能，已整合进本体）。</summary>
    private static Button BuildShareButton(LogAnalysisResult result)
    {
        Button button = new()
        {
            Content = L.T("Crash.Action.Share", "上传崩溃日志获取分享链接"),
            Classes = { "dialog-secondary", "dialog-action" },
        };
        button.WithIcon(DialogIcon.Upload);
        button.Click += async (_, _) => await ShareCrashLogAsync(button, result);
        return button;
    }

    private static async Task ShareCrashLogAsync(Button button, LogAnalysisResult result)
    {
        // 外发前先让玩家确认：日志内容会公开。
        var confirm = MofuDialog.Stack(520, 12);
        confirm.Children.Add(MofuDialog.Message(
            L.T("Crash.Share.ConfirmText", "崩溃日志会上传到 LogShare 并生成公开的分享链接，便于他人协助排查。")));
        confirm.Children.Add(DimLine(L.T("Crash.Share.Eula", LogShareClient.EulaNotice)));

        Button cancel = MofuDialog.Secondary(L.T("Common.Cancel", "取消"), () => { });
        Button agree = MofuDialog.Primary(L.T("Crash.Share.Agree", "同意并上传"), () => { }, DialogIcon.Upload);
        cancel.Click += (_, _) => MofuDialog.Close(cancel);
        agree.Click += async (_, _) =>
        {
            MofuDialog.Close(agree);
            await RunShareAsync(result);
        };

        confirm.Children.Add(MofuDialog.Footer(cancel, agree));
        Shell.Dialog(confirm, L.T("Crash.Share.Title", "分享崩溃日志"));
    }

    private static async Task RunShareAsync(LogAnalysisResult result)
    {
        Control progress = BuildShareProgress();
        Shell.Dialog(progress, L.T("Crash.Share.Title", "分享崩溃日志"));

        LogShareShareOutcome outcome;
        try
        {
            outcome = await LogShareService.ShareCrashAsync(result);
        }
        catch (Exception error)
        {
            outcome = new LogShareShareOutcome { Success = false, Error = error.Message };
        }

        MofuDialog.Close(progress);
        Shell.Dialog(BuildShareResult(outcome), L.T("Crash.Share.Title", "分享崩溃日志"));
    }

    private static Control BuildShareProgress()
    {
        var panel = MofuDialog.Stack(420, 10);
        panel.Children.Add(MofuDialog.Message(
            L.T("Crash.Share.Uploading", "正在上传并分析崩溃日志…")));
        panel.Children.Add(DimLine(L.T("Crash.Share.Eula", LogShareClient.EulaNotice)));
        return panel;
    }

    private static Control BuildShareResult(LogShareShareOutcome outcome)
    {
        var panel = MofuDialog.Stack(560, 12);

        if (!outcome.Success)
        {
            panel.Children.Add(MofuDialog.Message(
                L.T("Crash.Share.Failed", "上传失败：{0}", outcome.Error)));
            Button close = MofuDialog.Secondary(L.T("Common.Close", "关闭"), () => { });
            close.Click += (_, _) => MofuDialog.Close(close);
            panel.Children.Add(MofuDialog.Footer(close));
            return panel;
        }

        panel.Children.Add(MofuDialog.Message(
            L.T("Crash.Share.Done", "崩溃日志已上传，分享链接：")));
        panel.Children.Add(BuildLinkBox(outcome.Url));

        Button copy = MofuDialog.Primary(L.T("Crash.Share.Copy", "复制链接"), () => { }, DialogIcon.Copy);
        copy.Click += async (_, _) =>
        {
            try
            {
                if (TopLevel.GetTopLevel(copy)?.Clipboard is { } clipboard)
                {
                    await clipboard.SetTextAsync(outcome.Url);
                    MofuDialog.SetText(copy, L.T("Crash.Share.Copied", "已复制 ✓"));
                }
            }
            catch
            {
            }
        };
        panel.Children.Add(MofuDialog.Footer(copy));

        panel.Children.Add(DimLine(L.T("Crash.Share.Retention", "分享链接保留 7 天后自动失效。")));

        LogShareInsights? insights = outcome.Insights;
        if (insights is null || insights.IsEmpty)
        {
            panel.Children.Add(DimLine(L.T("Crash.Share.NoInsight", "未能识别出已知问题。")));
        }
        else
        {
            AppendInsightMessages(panel, L.T("Crash.Share.Problems", "检测到的问题"), insights.Problems);
            AppendInsightMessages(panel, L.T("Crash.Share.Information", "附加信息"), insights.Information);
        }

        return panel;
    }

    private static Control BuildLinkBox(string url)
    {
        var box = new TextBox
        {
            Text = url,
            IsReadOnly = true,
            FontFamily = MonoFont,
            FontSize = 12,
            CornerRadius = UiShapes.TextField,
        };
        box.Classes.Add("field");
        return box;
    }

    private static void AppendInsightMessages(StackPanel panel, string title, IReadOnlyList<LogShareMessage> messages)
    {
        if (messages.Count == 0) return;

        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = TextBrush,
        });

        foreach (LogShareMessage message in messages.Take(5))
        {
            string text = message.Counter > 1
                ? "• " + message.Message + "（出现 " + message.Counter + " 次）"
                : "• " + message.Message;
            panel.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = TextBrush,
            });

            foreach (string solution in message.Solutions.Take(3))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "  ↳ " + solution,
                    FontSize = 12,
                    Foreground = MutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
        }
    }

    private static Button BuildOpenButton(string text, string path)
    {
        Button button = new() { Content = text, Classes = { "dialog-secondary", "dialog-action" } };
        button.WithIcon(DialogIcon.Folder);
        button.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true,
                });
            }
            catch
            {
            }
        };
        return button;
    }

    private static TextBlock DimLine(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        Foreground = MutedBrush,
        TextWrapping = TextWrapping.Wrap,
    };

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + "…";
}
