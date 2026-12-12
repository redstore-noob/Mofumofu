using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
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

public partial class CreatorView
{
    /// <summary>一个可扫描的内容根：实例目录或共享游戏目录，外加界面上显示的名字。</summary>
    private sealed record ContentRootOption(GameContentRoot Root, string Label);

    /// <summary>
    /// 收集本机所有可扫描的内容根：每个已登记的游戏目录算一个共享根，
    /// 该目录下的每个实例再算一个实例根。实例目录与共享根指向同一个文件夹时只保留共享根，
    /// 免得同一份文件在列表里出现两遍。
    /// </summary>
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

    /// <summary>下拉框里显示的名字列表；带「全部」选项时第一项是全部。</summary>
    private static string[] BuildRootLabels(List<ContentRootOption> roots, bool includeAll)
    {
        var labels = new List<string>();
        if (includeAll) labels.Add(L.T("Creator.Content.Filter.All", "全部"));
        labels.AddRange(roots.Select(root => root.Label));
        if (labels.Count == 0) labels.Add(L.T("Creator.Content.Filter.None", "没有可用实例"));
        return labels.ToArray();
    }

    /// <summary>列表里的一行：文件名 + 相对路径，右侧是类型 / 实例 / 大小 / 修改时间与操作按钮。</summary>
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

    /// <summary>删除前的二次确认。</summary>
    private void ConfirmDeleteContent(string fileName, Action onConfirmed, Control? anchor)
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

    /// <summary>打开文件所在目录。</summary>
    private void OpenContentFolder(string fullPath)
    {
        try
        {
            string? directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(directory)) return;
            OpenFolder(directory);
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Creator.Content.Folder.Failed", "打开目录失败：{0}", ex.Message));
        }
    }
}
