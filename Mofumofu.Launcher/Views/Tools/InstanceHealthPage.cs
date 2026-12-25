using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using MofuCore.Config;
using MofuCore.Launch;
using MofuCore.Tools;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 实例体检工具页：离线静态扫描实例 mods 目录里的模组元数据，检查前置缺失、依赖版本区间、
/// Minecraft 版本、加载器匹配、重复模组 ID 与显式不兼容声明。只在内存里读取 jar，不修改文件。
/// </summary>
public sealed class InstanceHealthPage : UserControl
{
    private sealed record InstanceOption(
        string Id,
        string Name,
        string Root,
        string Loader,
        string MinecraftVersion,
        string InstanceDirectory,
        string ModsDirectory,
        string Display);

    private readonly ComboBox _instanceChoice = ToolUi.Choice();
    private readonly Button _refreshButton = ToolUi.GhostButton(L.T("Creator.InstanceHealth.Action.Refresh", "刷新实例"));
    private readonly Button _inspectButton = ToolUi.PrimaryButton(L.T("Creator.InstanceHealth.Action.Inspect", "开始体检"));
    private readonly Button _copyButton = ToolUi.GhostButton(L.T("Creator.InstanceHealth.Action.CopyReport", "复制报告"));
    private readonly Button _openInstanceButton = ToolUi.GhostButton(L.T("Creator.InstanceHealth.Action.OpenInstance", "打开实例目录"));
    private readonly Button _openModsButton = ToolUi.GhostButton(L.T("Creator.InstanceHealth.Action.OpenMods", "打开 mods 目录"));

    private readonly TextBlock _instanceInfo = ToolUi.Caption("");
    private readonly TextBlock _statusText = ToolUi.Status("");
    private readonly StackPanel _summaryHost = new() { Spacing = 8 };
    private readonly StackPanel _findingsHost = new() { Spacing = 8 };

    private readonly List<InstanceOption> _options = [];
    private InstanceHealthReport? _report;
    private InstanceOption? _selected;
    private bool _initializing;
    private bool _inspecting;
    private int _inspectionGeneration;

    public InstanceHealthPage()
    {
        _instanceChoice.Name = "InstanceHealthInstanceChoice";
        _instanceChoice.Width = 360;
        _instanceChoice.SelectionChanged += (_, _) => OnInstanceSelectionChanged();

        _refreshButton.Name = "InstanceHealthRefreshButton";
        _refreshButton.Click += (_, _) => RefreshInstances();
        _inspectButton.Name = "InstanceHealthInspectButton";
        _inspectButton.Click += async (_, _) => await InspectSelected();
        _copyButton.Name = "InstanceHealthCopyButton";
        _copyButton.Click += async (_, _) => await CopyReportAsync();
        _openInstanceButton.Name = "InstanceHealthOpenInstanceButton";
        _openInstanceButton.Click += (_, _) => OpenSelectedFolder(false);
        _openModsButton.Name = "InstanceHealthOpenModsButton";
        _openModsButton.Click += (_, _) => OpenSelectedFolder(true);

        _instanceInfo.Name = "InstanceHealthInstanceInfo";
        _statusText.Name = "InstanceHealthStatusText";
        _summaryHost.Name = "InstanceHealthSummaryHost";
        _findingsHost.Name = "InstanceHealthFindingsHost";

        Content = ToolUi.FrameWithBack(BuildPage());
        RefreshInstances();
    }

    /// <summary>最近一次体检结果；还没有体检时为 null。</summary>
    internal InstanceHealthReport? Report => _report;

    /// <summary>体检执行器；默认调用真实扫描，测试可替换以验证异常路径。</summary>
    internal Func<InstanceHealthRequest, InstanceHealthReport> Inspector { get; set; } = InstanceHealthInspector.Inspect;

    /// <summary>当前可选实例数量。</summary>
    internal int InstanceCount => _options.Count;

    internal IReadOnlyList<string> InstanceDisplays => _options.Select(option => option.Display).ToArray();

    private Control BuildPage()
    {
        var instanceRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };
        instanceRow.Children.Add(_instanceChoice);
        instanceRow.Children.Add(_refreshButton);
        instanceRow.Children.Add(_inspectButton);

        var resultBody = new StackPanel { Spacing = 8 };
        resultBody.Children.Add(_summaryHost);
        resultBody.Children.Add(_findingsHost);

        var scopeBody = new StackPanel { Spacing = 6 };
        scopeBody.Children.Add(ToolUi.Caption("• " + L.T("Creator.InstanceHealth.Scope.Deps", "前置依赖：缺失的必需前置，以及已安装前置是否落在要求的版本区间内。")));
        scopeBody.Children.Add(ToolUi.Caption("• " + L.T("Creator.InstanceHealth.Scope.Loader", "加载器匹配：模组元数据与实例加载器是否一致，以及重复占用的模组 ID。")));
        scopeBody.Children.Add(ToolUi.Caption("• " + L.T("Creator.InstanceHealth.Scope.Version", "Minecraft 版本：比对模组声明的 MC 版本范围。")));
        scopeBody.Children.Add(ToolUi.Caption("• " + L.T("Creator.InstanceHealth.Scope.Conflicts", "显式不兼容：模组元数据里声明互不兼容的组合。")));
        scopeBody.Children.Add(ToolUi.Caption("• " + L.T("Creator.InstanceHealth.Scope.Limit", "局限：不执行模组代码，看不到运行期冲突；无法识别元数据的旧格式 jar 只会提示，不会误报。")));

        return ToolUi.Page(
            ToolUi.FullWidth(ToolUi.Group(
                "IconFluentHeart",
                L.T("Creator.InstanceHealth.Page.Title", "实例体检"),
                L.T("Creator.InstanceHealth.Page.Hint", "离线只读扫描 mods 目录：前置缺失、版本不符、加载器不匹配、重复 ID 与显式不兼容。"),
                ToolUi.Caption(L.T("Creator.InstanceHealth.Page.Intro", "不用启动游戏，也不用联网。体检只读取 jar 里的元数据，不修改任何文件。")))),
            ToolUi.FullWidth(ToolUi.Group(
                "IconFluentBox",
                L.T("Creator.InstanceHealth.Group.Instance", "选择实例"),
                L.T("Creator.InstanceHealth.Group.InstanceHint", "体检针对当前实例的 mods 目录；关闭版本隔离时多个实例共用同一个目录。"),
                ToolUi.Row(
                    L.T("Creator.InstanceHealth.Field.Instance", "实例"),
                    L.T("Creator.InstanceHealth.Field.InstanceHint", "来自已登记的游戏目录"),
                    instanceRow),
                _instanceInfo,
                _statusText)),
            ToolUi.FullWidth(ToolUi.Group(
                "IconFluentList",
                L.T("Creator.InstanceHealth.Group.Result", "体检结果"),
                L.T("Creator.InstanceHealth.Group.ResultHint", "错误需要处理，警告建议核对，提示不影响通过。"),
                resultBody,
                ToolUi.Actions(_copyButton, _openInstanceButton, _openModsButton))),
            ToolUi.FullWidth(ToolUi.Group(
                "IconFluentCheck",
                L.T("Creator.InstanceHealth.Group.Scope", "检查范围与局限"),
                L.T("Creator.InstanceHealth.Group.ScopeHint", "完全离线；只读 jar 元数据，不启动游戏、不改文件。"),
                scopeBody)));
    }

    /// <summary>重新读取已登记的游戏目录与实例列表，尽量保留原来的选择。</summary>
    internal void RefreshInstances()
    {
        InstanceOption? previous = _selected;
        var options = new List<InstanceOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string gameDirectory in InstanceCatalog.ResolveGameDirectories())
        {
            if (string.IsNullOrWhiteSpace(gameDirectory)) continue;

            string full;
            try
            {
                full = Path.GetFullPath(gameDirectory);
            }
            catch (Exception)
            {
                continue;
            }

            IReadOnlyList<InstanceSnapshot> snapshots;
            try
            {
                snapshots = InstanceCatalog.ScanDirectory(full);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (InstanceSnapshot snapshot in snapshots)
            {
                if (string.IsNullOrWhiteSpace(snapshot.Id)) continue;
                if (!seen.Add(full + "|" + snapshot.Id)) continue;

                bool isolated = YamlRead.DefaultVersionIsolation;
                string instanceDirectory = isolated ? Path.Combine(full, "versions", snapshot.Id) : full;
                string modsDirectory;
                try
                {
                    modsDirectory = VersionIsolation.ResolveContentDirectory(full, snapshot.Id, "mods", isolated);
                }
                catch (Exception)
                {
                    modsDirectory = Path.Combine(instanceDirectory, "mods");
                }

                string minecraftVersion = InstanceHealthInspector.ResolveMinecraftVersion(full, snapshot.Id);
                if (string.IsNullOrWhiteSpace(minecraftVersion)) minecraftVersion = snapshot.Version ?? "";
                string name = string.IsNullOrWhiteSpace(snapshot.Name) ? snapshot.Id : snapshot.Name.Trim();
                string loader = snapshot.Loader ?? "";
                string display = loader.Length == 0 ? name : name + " · " + loader;
                options.Add(new InstanceOption(
                    snapshot.Id,
                    name,
                    full,
                    loader,
                    minecraftVersion,
                    instanceDirectory,
                    modsDirectory,
                    display));
            }
        }

        _options.Clear();
        _options.AddRange(options);

        _initializing = true;
        try
        {
            _instanceChoice.ItemsSource = _options.Select(option => option.Display).ToList();
            int index = previous is null
                ? -1
                : _options.FindIndex(option =>
                    option.Id.Equals(previous.Id, StringComparison.OrdinalIgnoreCase) &&
                    option.Root.Equals(previous.Root, StringComparison.OrdinalIgnoreCase));
            if (index < 0 && _options.Count > 0) index = 0;
            _instanceChoice.SelectedIndex = index;
        }
        finally
        {
            _initializing = false;
        }

        _selected = SelectedOption();
        InvalidateInspection();
        ClearReportView();
        UpdateInstanceInfo();
        UpdateActionState();
    }

    /// <summary>选中指定 ID 的实例（同 ID 时取第一个）；找不到返回 false。</summary>
    internal bool SelectInstance(string instanceId)
    {
        int index = _options.FindIndex(option => option.Id.Equals(instanceId, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return false;
        _instanceChoice.SelectedIndex = index;
        return true;
    }

    /// <summary>对当前选中的实例做一次异步体检并渲染结果；选择变化或刷新会丢弃过期的结果。</summary>
    internal async Task InspectSelected()
    {
        InstanceOption? option = _selected ?? SelectedOption();
        if (option is null)
        {
            _report = null;
            _statusText.Text = L.T("Creator.InstanceHealth.Status.NoInstances", "没有找到实例。先在「实例」页创建或导入一个实例，再回来体检。");
            UpdateActionState();
            return;
        }

        if (_inspecting) return;

        _selected = option;
        int generation = ++_inspectionGeneration;
        _inspecting = true;
        _report = null;
        _summaryHost.Children.Clear();
        _findingsHost.Children.Clear();
        _summaryHost.Children.Add(PlaceholderCard(L.T("Creator.InstanceHealth.Status.Inspecting", "正在体检…")));
        _statusText.Text = L.T("Creator.InstanceHealth.Status.Inspecting", "正在体检…");
        UpdateActionState();

        InstanceHealthRequest request = new()
        {
            InstanceId = option.Id,
            InstanceDirectory = option.InstanceDirectory,
            ModsDirectory = option.ModsDirectory,
            Loader = option.Loader,
            MinecraftVersion = option.MinecraftVersion,
            SharedModsDirectory = !YamlRead.DefaultVersionIsolation,
        };

        InstanceHealthReport report;
        try
        {
            report = await Task.Run(() => Inspector(request));
        }
        catch (Exception ex)
        {
            if (generation != _inspectionGeneration) return;
            _inspecting = false;
            ClearReportView();
            _statusText.Text = L.T("Creator.InstanceHealth.Status.Failed", "体检失败：{0}", ex.Message);
            UpdateActionState();
            return;
        }

        if (generation != _inspectionGeneration) return;

        _inspecting = false;
        _report = report;
        RenderReport(report);
        UpdateActionState();
    }

    private InstanceOption? SelectedOption()
    {
        int index = _instanceChoice.SelectedIndex;
        return index >= 0 && index < _options.Count ? _options[index] : null;
    }

    private void OnInstanceSelectionChanged()
    {
        if (_initializing) return;
        InvalidateInspection();
        _selected = SelectedOption();
        ClearReportView();
        UpdateInstanceInfo();
        UpdateActionState();
    }

    private void InvalidateInspection()
    {
        _inspectionGeneration++;
        _inspecting = false;
    }

    private void ClearReportView()
    {
        _report = null;
        _summaryHost.Children.Clear();
        _findingsHost.Children.Clear();
        _summaryHost.Children.Add(PlaceholderCard(L.T("Creator.InstanceHealth.Empty.NotRun", "还没有开始体检。")));
        _statusText.Text = _options.Count == 0
            ? L.T("Creator.InstanceHealth.Status.NoInstances", "没有找到实例。先在「实例」页创建或导入一个实例，再回来体检。")
            : L.T("Creator.InstanceHealth.Status.NotRun", "选好实例后点击「开始体检」。");
    }

    private void UpdateInstanceInfo()
    {
        if (_selected is null)
        {
            _instanceInfo.Text = "";
            return;
        }

        string unknown = L.T("Creator.InstanceHealth.Info.Unknown", "未知");
        string loader = string.IsNullOrWhiteSpace(_selected.Loader) ? unknown : _selected.Loader;
        string mc = string.IsNullOrWhiteSpace(_selected.MinecraftVersion) ? unknown : _selected.MinecraftVersion;

        var lines = new List<string>
        {
            L.T("Creator.InstanceHealth.Info.Loader", "加载器：{0}", loader) + "  ·  " +
            L.T("Creator.InstanceHealth.Info.McVersion", "Minecraft：{0}", mc),
            L.T("Creator.InstanceHealth.Info.Mods", "mods 目录：{0}", _selected.ModsDirectory),
        };
        if (!YamlRead.DefaultVersionIsolation)
            lines.Add(L.T("Creator.InstanceHealth.Info.SharedMods", "未开启版本隔离：该实例与其他实例共用 mods 目录，体检结果可能包含别的实例的模组。"));
        if (!SafeDirectoryExists(_selected.ModsDirectory))
            lines.Add(L.T("Creator.InstanceHealth.Info.MissingModsDir", "这个实例还没有 mods 目录。"));

        _instanceInfo.Text = string.Join("\n", lines);
    }

    private void UpdateActionState()
    {
        bool hasInstance = _selected is not null;
        _inspectButton.IsEnabled = hasInstance && !_inspecting;
        _copyButton.IsEnabled = _report is not null;
        _openInstanceButton.IsEnabled = hasInstance;
        _openModsButton.IsEnabled = hasInstance;
    }

    private void RenderReport(InstanceHealthReport report)
    {
        _summaryHost.Children.Clear();
        _findingsHost.Children.Clear();

        var summary = new StackPanel { Spacing = 8 };
        var badges = new WrapPanel { Orientation = Orientation.Horizontal };
        badges.Children.Add(CounterBadge(
            L.T("Creator.InstanceHealth.Summary.Errors", "错误"),
            report.ErrorCount,
            "NekoDangerBrush",
            "NekoDangerSoftBrush",
            "InstanceHealthErrorCount"));
        badges.Children.Add(CounterBadge(
            L.T("Creator.InstanceHealth.Summary.Warnings", "警告"),
            report.WarningCount,
            "NekoWarningBrush",
            "NekoWarningSoftBrush",
            "InstanceHealthWarningCount"));
        badges.Children.Add(CounterBadge(
            L.T("Creator.InstanceHealth.Summary.Infos", "提示"),
            report.InfoCount,
            "NekoInfoBrush",
            "NekoInfoSoftBrush",
            "InstanceHealthInfoCount"));
        badges.Children.Add(VerdictBadge(report));
        summary.Children.Add(badges);
        summary.Children.Add(ToolUi.Caption(L.T(
            "Creator.InstanceHealth.Summary.Scope",
            "共扫描 {0} 个 jar，识别出 {1} 个模组。",
            report.ModFileCount,
            report.RecognizedModCount)));
        _summaryHost.Children.Add(summary);

        if (report.Findings.Count == 0)
        {
            _findingsHost.Children.Add(PlaceholderCard(
                L.T("Creator.InstanceHealth.Empty.None", "没有发现依赖或加载器问题。"),
                "IconFluentCheck",
                "NekoSuccessBrush"));
        }
        else
        {
            foreach (InstanceHealthFinding finding in report.Findings)
                _findingsHost.Children.Add(BuildFindingCard(finding));
        }

        _statusText.Text = report.ErrorCount == 0 && report.WarningCount == 0
            ? L.T("Creator.InstanceHealth.Status.Clean", "体检完成：没有发现错误或警告。")
            : L.T("Creator.InstanceHealth.Status.Done", "体检完成：{0} 个错误，{1} 个警告，{2} 条提示。", report.ErrorCount, report.WarningCount, report.InfoCount);
    }

    private static Control CounterBadge(string label, int count, string accentKey, string softKey, string countName)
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

    private static Control VerdictBadge(InstanceHealthReport report)
    {
        bool errors = report.ErrorCount > 0;
        bool warnings = report.WarningCount > 0;
        string accentKey = errors ? "NekoDangerBrush" : warnings ? "NekoWarningBrush" : "NekoSuccessBrush";
        string softKey = errors ? "NekoDangerSoftBrush" : warnings ? "NekoWarningSoftBrush" : "NekoSuccessSoftBrush";
        string text = errors || warnings
            ? L.T("Creator.InstanceHealth.Summary.NeedsAttention", "需要处理")
            : L.T("Creator.InstanceHealth.Summary.Passed", "通过");

        return new Border
        {
            Background = ThemeTokens.Brush(softKey),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 5),
            Child = new TextBlock
            {
                Name = "InstanceHealthVerdict",
                Text = text,
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeTokens.Brush(accentKey),
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    private static Control PlaceholderCard(string text, string glyphKey = "IconFluentList", string brushKey = "NekoMutedBrush")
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

    private static Control BuildFindingCard(InstanceHealthFinding finding)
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

    private static (string AccentKey, string SoftKey, string SeverityKey) SeverityStyle(InstanceHealthSeverity severity) => severity switch
    {
        InstanceHealthSeverity.Error => ("NekoDangerBrush", "NekoDangerSoftBrush", "Creator.InstanceHealth.Severity.Error"),
        InstanceHealthSeverity.Warning => ("NekoWarningBrush", "NekoWarningSoftBrush", "Creator.InstanceHealth.Severity.Warning"),
        _ => ("NekoInfoBrush", "NekoInfoSoftBrush", "Creator.InstanceHealth.Severity.Info"),
    };

    private static (string Title, string Detail, string Suggestion) LocalizeFinding(InstanceHealthFinding finding)
    {
        object?[] args = finding.Args.Select(arg => (object?)arg).ToArray();
        string prefix = "Creator.InstanceHealth.Finding." + finding.Code;
        return (
            L.T(prefix + ".Title", finding.Title, args),
            L.T(prefix + ".Detail", finding.Detail, args),
            L.T(prefix + ".Suggestion", finding.Suggestion, args));
    }

    private async Task CopyReportAsync()
    {
        if (_report is null || _selected is null)
        {
            Shell.Toast(L.T("Creator.InstanceHealth.Toast.NoReport", "请先完成一次体检。"));
            return;
        }

        string text = BuildReportText(_report, _selected);
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            Shell.Toast(L.T("Creator.InstanceHealth.Toast.NoClipboard", "剪贴板不可用。"));
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            Shell.Toast(L.T("Creator.InstanceHealth.Toast.Copied", "已复制体检报告。"));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Creator.InstanceHealth.Toast.CopyFailed", "复制失败：{0}", ex.Message));
        }
    }

    private static string BuildReportText(InstanceHealthReport report, InstanceOption option)
    {
        string unknown = L.T("Creator.InstanceHealth.Info.Unknown", "未知");
        var builder = new StringBuilder();
        builder.AppendLine(L.T("Creator.InstanceHealth.Report.Title", "Mofumofu 实例体检报告"));
        builder.AppendLine(L.T("Creator.InstanceHealth.Report.Instance", "实例：{0}", option.Name));
        builder.AppendLine(L.T("Creator.InstanceHealth.Report.Loader", "加载器：{0}", string.IsNullOrWhiteSpace(option.Loader) ? unknown : option.Loader));
        builder.AppendLine(L.T("Creator.InstanceHealth.Report.Minecraft", "Minecraft 版本：{0}", string.IsNullOrWhiteSpace(option.MinecraftVersion) ? unknown : option.MinecraftVersion));
        builder.AppendLine(L.T("Creator.InstanceHealth.Report.ModsDirectory", "mods 目录：{0}", option.ModsDirectory));
        builder.AppendLine(L.T("Creator.InstanceHealth.Report.Total", "共扫描 {0} 个 jar，识别出 {1} 个模组。", report.ModFileCount, report.RecognizedModCount));
        builder.AppendLine(L.T("Creator.InstanceHealth.Report.Result", "结果：错误 {0} · 警告 {1} · 提示 {2}", report.ErrorCount, report.WarningCount, report.InfoCount));
        builder.AppendLine();

        if (report.Findings.Count == 0)
        {
            builder.AppendLine(L.T("Creator.InstanceHealth.Report.NoFindings", "没有发现依赖或加载器问题。"));
            return builder.ToString();
        }

        foreach (InstanceHealthFinding finding in report.Findings)
        {
            var (_, _, severityKey) = SeverityStyle(finding.Severity);
            (string title, string detail, string suggestion) = LocalizeFinding(finding);
            builder.Append('[').Append(L.T(severityKey, finding.Severity.ToString())).Append("] ").AppendLine(title);
            builder.AppendLine(detail);
            builder.AppendLine(L.T("Creator.InstanceHealth.Report.Suggestion", "建议：{0}", suggestion));
            if (finding.Files.Count > 0)
                builder.AppendLine(L.T("Creator.InstanceHealth.Report.Files", "相关文件：{0}", string.Join(", ", finding.Files)));
            builder.AppendLine();
        }

        return builder.ToString();
    }

    private void OpenSelectedFolder(bool mods)
    {
        if (_selected is null) return;

        string path = mods ? _selected.ModsDirectory : _selected.InstanceDirectory;
        if (string.IsNullOrWhiteSpace(path) || !SafeDirectoryExists(path))
        {
            Shell.Toast(mods
                ? L.T("Creator.InstanceHealth.Toast.ModsMissing", "还没有 mods 目录：{0}", path)
                : L.T("Creator.InstanceHealth.Toast.OpenFailed", "打开目录失败：{0}", path));
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Creator.InstanceHealth.Toast.OpenFailed", "打开目录失败：{0}", ex.Message));
        }
    }

    private static bool SafeDirectoryExists(string path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
