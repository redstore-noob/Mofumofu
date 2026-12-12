using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using MofuCore.Tools;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

public partial class CreatorView
{
    /// <summary>Replay 管理工具页：列出各实例与共享游戏目录下的录像，可筛选、复制与删除。</summary>
    private Control BuildReplayPage()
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
}
