using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using MofuCore.Config;
using MofuCore.Tools;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 实例内容管理页（Replay 录像 / 投影文件）：原本挂在创作中心工具列表里，
/// 现在作为实例页的独立子页面展示，返回按钮回到实例页。
/// </summary>
internal static class ContentManagerPages
{
    private sealed record ContentRootOption(GameContentRoot Root, string Label);

    private static List<ContentRootOption> CollectContentRoots()
    {
        var options = new List<ContentRootOption>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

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

            string sharedLabel = L.T("Creator.Content.Filter.Shared", "共享游戏目录");
            string sharedId = "shared:" + full;
            if (seen.Add(sharedId))
            {
                options.Add(new ContentRootOption(
                    new GameContentRoot(sharedId, sharedLabel, full, GameContentRootKind.Shared),
                    $"{sharedLabel} · {Path.GetFileName(full)}"));
            }

            foreach (InstanceSnapshot instance in InstanceCatalog.ScanDirectory(full))
            {
                // 实例隔离开启时实例文件在 versions/<id> 下，关闭时和游戏根目录共用。
                string directory = YamlRead.DefaultVersionIsolation
                    ? Path.Combine(full, "versions", instance.Id)
                    : full;

                string instanceId = "instance:" + instance.Id;
                if (!seen.Add(instanceId)) continue;

                // 目录和共享根相同时（未开启隔离）不再单独登记，文件由共享根统一呈现。
                if (PathsEqual(directory, full)) continue;

                options.Add(new ContentRootOption(
                    new GameContentRoot(instanceId, instance.Name, directory, GameContentRootKind.Instance),
                    instance.Name));
            }
        }

        return options;
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string[] BuildRootLabels(List<ContentRootOption> roots, bool includeAll)
    {
        var labels = new List<string>();
        if (includeAll) labels.Add(L.T("Creator.Content.Filter.All", "全部"));
        labels.AddRange(roots.Select(root => root.Label));
        if (labels.Count == 0) labels.Add(L.T("Creator.Content.Filter.None", "没有可用实例"));
        return labels.ToArray();
    }

    private static Border BuildContentRow(
        string iconKind,
        string fileName,
        string relativePath,
        string kindLabel,
        string instanceLabel,
        long size,
        DateTime modifiedAt,
        Action onCopy,
        Action onOpenFolder,
        Action<Control> onDelete)
    {
        bool withKind = !string.IsNullOrWhiteSpace(kindLabel);
        var grid = new Grid
        {
            ColumnDefinitions = withKind
                ? new ColumnDefinitions("*,80,110,80,130,Auto")
                : new ColumnDefinitions("*,110,80,130,Auto"),
        };

        var nameBlock = new StackPanel { Spacing = 2, MinWidth = 120 };
        nameBlock.Children.Add(new TextBlock
        {
            Text = fileName,
            Classes = { "row-label" },
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });
        nameBlock.Children.Add(new TextBlock
        {
            Text = relativePath,
            Classes = { "caption" },
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });
        grid.Children.Add(nameBlock);

        int index = 1;
        if (withKind)
        {
            var kind = new TextBlock
            {
                Text = kindLabel,
                Classes = { "caption" },
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(kind, index++);
            grid.Children.Add(kind);
        }

        void AddText(string text)
        {
            var block = new TextBlock
            {
                Text = text,
                Classes = { "caption" },
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(block, index++);
            grid.Children.Add(block);
        }

        AddText(instanceLabel);
        AddText(GameContentCommon.FormatSize(size));
        AddText(GameContentCommon.FormatTimestamp(modifiedAt));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(BuildContentActionButton(
            "IconCopy",
            L.T("Creator.Content.Action.Copy", "复制"),
            _ => onCopy()));
        actions.Children.Add(BuildContentActionButton(
            "IconFolder",
            L.T("Creator.Content.Action.OpenFolder", "打开文件夹"),
            _ => onOpenFolder()));
        actions.Children.Add(BuildContentActionButton(
            "IconClose",
            L.T("Creator.Content.Action.Delete", "删除"),
            anchor => onDelete(anchor)));
        Grid.SetColumn(actions, index);
        grid.Children.Add(actions);

        return new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(12, 8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = grid,
        };
    }

    private static Button BuildContentActionButton(string iconKind, string text, Action<Control> action)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(new IconParkIcon
        {
            Kind = iconKind,
            Width = 13,
            Height = 13,
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var button = new Button
        {
            Content = content,
            Classes = { "ghost", "small" },
        };
        button.Click += (_, _) => action(button);
        return button;
    }

    private static void ConfirmDeleteContent(string fileName, Action onConfirmed, Control? anchor)
    {
        var content = MofuDialog.Stack();
        content.Children.Add(MofuDialog.Message(
            L.T("Creator.Content.Delete.Confirm", "确定要删除「{0}」吗？此操作不可撤销。", fileName)));

        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(content));
        var confirm = MofuDialog.Danger(L.T("Common.Ok", "确定"), () =>
        {
            MofuDialog.Close(content);
            onConfirmed();
        });

        content.Children.Add(MofuDialog.Footer(cancel, confirm));
        Shell.Dialog(content, L.T("Creator.Content.Delete.Title", "删除确认"), anchor);
    }

    private static void OpenContentFolder(string fullPath)
    {
        try
        {
            string? directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(directory)) return;
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
            Shell.Toast(L.T("Creator.Common.FolderOpened", "已打开目录：{0}", directory));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Creator.Common.FolderFailed", "打开目录失败：{0}", ex.Message));
        }
    }

    /// <summary>Replay 管理页：列出各实例与共享游戏目录下的录像，可筛选、复制与删除。</summary>
    public static Control BuildReplayPage()
    {
        List<ContentRootOption> roots = CollectContentRoots();

        ComboBox instanceCombo = ToolUi.Choice(BuildRootLabels(roots, includeAll: true));
        instanceCombo.Width = 220;

        TextBox searchBox = ToolUi.Input(string.Empty, L.T("Creator.Content.Filter.Search", "搜索文件名…"));
        searchBox.Width = 220;

        List<ContentRootOption> copyTargets = roots
            .Where(root => root.Root.Kind == GameContentRootKind.Instance)
            .ToList();
        ComboBox targetCombo = ToolUi.Choice(BuildRootLabels(copyTargets, includeAll: false));
        targetCombo.Width = 220;
        targetCombo.IsEnabled = copyTargets.Count > 0;

        Button refreshButton = ToolUi.GhostButton(L.T("Creator.Content.Action.Refresh", "刷新"));

        var listStack = new StackPanel { Spacing = 0 };
        var listScroll = new ScrollViewer
        {
            Content = listStack,
            MaxHeight = 420,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        TextBlock status = ToolUi.Caption(string.Empty);

        void Refresh()
        {
            string? rootId = null;
            if (instanceCombo.SelectedIndex > 0 && instanceCombo.SelectedIndex - 1 < roots.Count)
            {
                rootId = roots[instanceCombo.SelectedIndex - 1].Root.Id;
            }

            string keyword = (searchBox.Text ?? string.Empty).Trim();
            IReadOnlyList<ReplayEntry> entries = ReplayLibrary.Scan(roots.Select(root => root.Root));
            IReadOnlyList<ReplayEntry> filtered = ReplayLibrary.Filter(entries, rootId, keyword);

            listStack.Children.Clear();
            if (filtered.Count == 0)
            {
                listStack.Children.Add(ToolUi.Caption(L.T("Creator.Content.Empty", "没有找到匹配的文件。")));
            }
            else
            {
                foreach (ReplayEntry entry in filtered)
                {
                    listStack.Children.Add(BuildContentRow(
                        "IconFluentPlay",
                        Path.GetFileName(entry.FullPath),
                        entry.RelativePath,
                        string.Empty,
                        entry.IsShared
                            ? L.T("Creator.Content.Filter.Shared", "共享游戏目录")
                            : entry.RootName,
                        entry.Size,
                        entry.ModifiedAt,
                        () => CopyReplay(entry),
                        () => OpenContentFolder(entry.FullPath),
                        anchor => DeleteReplay(entry, anchor)));
                }
            }

            long total = filtered.Sum(entry => entry.Size);
            status.Text = L.T("Creator.Replay.Status", "共 {0} 个录像 · {1}", filtered.Count, GameContentCommon.FormatSize(total));
        }

        void CopyReplay(ReplayEntry entry)
        {
            int index = targetCombo.SelectedIndex;
            if (index < 0 || index >= copyTargets.Count)
            {
                Shell.Toast(L.T("Creator.Content.Copy.NoTarget", "没有可用的目标实例。"));
                return;
            }

            if (!ReplayLibrary.TryCopyTo(entry, copyTargets[index].Root, out string targetPath, out string error))
            {
                Shell.Toast(L.T("Creator.Content.Copy.Failed", "复制失败：{0}", error));
                return;
            }

            Shell.Toast(L.T("Creator.Content.Copy.Done", "已复制到：{0}", targetPath));
            Refresh();
        }

        void DeleteReplay(ReplayEntry entry, Control? anchor)
        {
            ConfirmDeleteContent(
                Path.GetFileName(entry.FullPath),
                () =>
                {
                    if (!ReplayLibrary.TryDelete(entry, out string error))
                    {
                        Shell.Toast(L.T("Creator.Content.Delete.Failed", "删除失败：{0}", error));
                        return;
                    }

                    Shell.Toast(L.T("Creator.Content.Delete.Done", "已删除：{0}", Path.GetFileName(entry.FullPath)));
                    Refresh();
                },
                anchor);
        }

        instanceCombo.SelectionChanged += (_, _) => Refresh();
        searchBox.TextChanged += (_, _) => Refresh();
        refreshButton.Click += (_, _) => Refresh();

        var filterGroup = ToolUi.FullWidth(ToolUi.Group(
            "IconFluentList",
            L.T("Creator.Replay.Card.Title", "Replay 录像"),
            L.T("Creator.Replay.Card.Hint", "扫描各实例与共享游戏目录下的 replays 文件夹"),
            ToolUi.Row(L.T("Creator.Content.Filter.Instance", "实例"), instanceCombo),
            ToolUi.Row(L.T("Creator.Content.Filter.Search", "搜索文件名…"), searchBox),
            ToolUi.Row(L.T("Creator.Content.Filter.CopyTarget", "复制到实例"), targetCombo),
            ToolUi.Row(L.T("Creator.Content.Action.Refresh", "刷新"), refreshButton)));

        var listGroup = ToolUi.FullWidth(ToolUi.Group(
            "IconFluentPlay",
            L.T("Creator.Replay.List.Title", "录像列表"),
            L.T("Creator.Replay.List.Hint", "Minecraft 的 replay 录像，通常在实例的 replays 目录里"),
            ToolUi.SoftBlock(listScroll),
            status));

        Refresh();
        return ToolUi.Page(filterGroup, listGroup);
    }

    /// <summary>投影文件管理页：列出本机已有的资源包与光影，可筛选、复制与删除。</summary>
    public static Control BuildPacksPage()
    {
        List<ContentRootOption> roots = CollectContentRoots();

        ComboBox kindCombo = ToolUi.Choice(
            L.T("Creator.Content.Filter.All", "全部"),
            L.T("Creator.Packs.Kind.Resource", "资源包"),
            L.T("Creator.Packs.Kind.Shader", "光影"));
        kindCombo.Width = 160;

        ComboBox instanceCombo = ToolUi.Choice(BuildRootLabels(roots, includeAll: true));
        instanceCombo.Width = 220;

        TextBox searchBox = ToolUi.Input(string.Empty, L.T("Creator.Content.Filter.Search", "搜索文件名…"));
        searchBox.Width = 220;

        List<ContentRootOption> copyTargets = roots
            .Where(root => root.Root.Kind == GameContentRootKind.Instance)
            .ToList();
        ComboBox targetCombo = ToolUi.Choice(BuildRootLabels(copyTargets, includeAll: false));
        targetCombo.Width = 220;
        targetCombo.IsEnabled = copyTargets.Count > 0;

        Button refreshButton = ToolUi.GhostButton(L.T("Creator.Content.Action.Refresh", "刷新"));

        var listStack = new StackPanel { Spacing = 0 };
        var listScroll = new ScrollViewer
        {
            Content = listStack,
            MaxHeight = 420,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        TextBlock status = ToolUi.Caption(string.Empty);

        void Refresh()
        {
            ContentPackKind? kind = kindCombo.SelectedIndex switch
            {
                1 => ContentPackKind.ResourcePack,
                2 => ContentPackKind.ShaderPack,
                _ => null,
            };

            string? rootId = null;
            if (instanceCombo.SelectedIndex > 0 && instanceCombo.SelectedIndex - 1 < roots.Count)
            {
                rootId = roots[instanceCombo.SelectedIndex - 1].Root.Id;
            }

            string keyword = (searchBox.Text ?? string.Empty).Trim();
            IReadOnlyList<ContentPackEntry> entries = ContentPackLibrary.Scan(roots.Select(root => root.Root));
            IReadOnlyList<ContentPackEntry> filtered = ContentPackLibrary.Filter(entries, rootId, keyword, kind);

            listStack.Children.Clear();
            if (filtered.Count == 0)
            {
                listStack.Children.Add(ToolUi.Caption(L.T("Creator.Content.Empty", "没有找到匹配的文件。")));
            }
            else
            {
                foreach (ContentPackEntry entry in filtered)
                {
                    listStack.Children.Add(BuildContentRow(
                        entry.Kind == ContentPackKind.ShaderPack ? "IconFluentPaint" : "IconFluentImage",
                        Path.GetFileName(entry.FullPath),
                        entry.RelativePath,
                        entry.Kind == ContentPackKind.ShaderPack
                            ? L.T("Creator.Packs.Kind.Shader", "光影")
                            : L.T("Creator.Packs.Kind.Resource", "资源包"),
                        entry.IsShared
                            ? L.T("Creator.Content.Filter.Shared", "共享游戏目录")
                            : entry.RootName,
                        entry.Size,
                        entry.ModifiedAt,
                        () => CopyPack(entry),
                        () => OpenContentFolder(entry.FullPath),
                        anchor => DeletePack(entry, anchor)));
                }
            }

            long total = filtered.Sum(entry => entry.Size);
            status.Text = L.T("Creator.Packs.Status", "共 {0} 个文件 · {1}", filtered.Count, GameContentCommon.FormatSize(total));
        }

        void CopyPack(ContentPackEntry entry)
        {
            int index = targetCombo.SelectedIndex;
            if (index < 0 || index >= copyTargets.Count)
            {
                Shell.Toast(L.T("Creator.Content.Copy.NoTarget", "没有可用的目标实例。"));
                return;
            }

            if (!ContentPackLibrary.TryCopyTo(entry, copyTargets[index].Root, out string targetPath, out string error))
            {
                Shell.Toast(L.T("Creator.Content.Copy.Failed", "复制失败：{0}", error));
                return;
            }

            Shell.Toast(L.T("Creator.Content.Copy.Done", "已复制到：{0}", targetPath));
            Refresh();
        }

        void DeletePack(ContentPackEntry entry, Control? anchor)
        {
            ConfirmDeleteContent(
                Path.GetFileName(entry.FullPath),
                () =>
                {
                    if (!ContentPackLibrary.TryDelete(entry, out string error))
                    {
                        Shell.Toast(L.T("Creator.Content.Delete.Failed", "删除失败：{0}", error));
                        return;
                    }

                    Shell.Toast(L.T("Creator.Content.Delete.Done", "已删除：{0}", Path.GetFileName(entry.FullPath)));
                    Refresh();
                },
                anchor);
        }

        kindCombo.SelectionChanged += (_, _) => Refresh();
        instanceCombo.SelectionChanged += (_, _) => Refresh();
        searchBox.TextChanged += (_, _) => Refresh();
        refreshButton.Click += (_, _) => Refresh();

        var filterGroup = ToolUi.FullWidth(ToolUi.Group(
            "IconFluentList",
            L.T("Creator.Packs.Card.Title", "投影文件"),
            L.T("Creator.Packs.Card.Hint", "扫描各实例与共享游戏目录下的 resourcepacks 与 shaderpacks"),
            ToolUi.Row(L.T("Creator.Content.Filter.Kind", "类型"), kindCombo),
            ToolUi.Row(L.T("Creator.Content.Filter.Instance", "实例"), instanceCombo),
            ToolUi.Row(L.T("Creator.Content.Filter.Search", "搜索文件名…"), searchBox),
            ToolUi.Row(L.T("Creator.Content.Filter.CopyTarget", "复制到实例"), targetCombo),
            ToolUi.Row(L.T("Creator.Content.Action.Refresh", "刷新"), refreshButton)));

        var listGroup = ToolUi.FullWidth(ToolUi.Group(
            "IconFluentImage",
            L.T("Creator.Packs.List.Title", "文件列表"),
            L.T("Creator.Packs.List.Hint", "玩家本机已有的资源包与光影文件"),
            ToolUi.SoftBlock(listScroll),
            status));

        Refresh();
        return ToolUi.Page(filterGroup, listGroup);
    }
}
