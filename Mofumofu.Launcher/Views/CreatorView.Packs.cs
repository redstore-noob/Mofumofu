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
    /// <summary>投影文件管理工具页：列出本机已有的资源包与光影，可筛选、复制与删除。</summary>
    private Control BuildPacksPage()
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
