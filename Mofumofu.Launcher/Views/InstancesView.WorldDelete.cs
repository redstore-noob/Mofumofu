using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Worlds;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 实例页「世界」分段的删除入口（partial 扩展，避免改动庞大的 InstancesView 主文件）：
/// 行上的删除按钮只打开 <see cref="WorldDeleteDialog"/> 二次确认，自身不删除任何文件；
/// 只有用户在弹窗里明确点下「删除存档」后，才调用 <see cref="WorldDeletion"/> 做路径校验与占用检查并删除。
/// </summary>
public partial class InstancesView
{
    private void OnDeleteWorldClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ResolveWorldRow(button.DataContext) is not { } world) return;

        // 删除委托在用户点下确认按钮后才会执行；savesRoot 取存档目录的父目录，
        // WorldDeletion 会再校验 folderName 是单个安全路径段且解析结果正好是该父目录的直接子级。
        WorldDeleteDialog dialog = WorldDeleteDialog.Create(world, () =>
        {
            string savesRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(world.FilePath)) ?? string.Empty;
            WorldDeleteResult result = WorldDeletion.Delete(savesRoot, world.FolderName, confirmed: true);
            if (result.Success)
            {
                if (_current is not null) LoadContentLists(_current);
                Shell.Toast(L.T("World.Delete.Done", "已删除存档：{0}", world.Name));
            }

            return result;
        });

        Shell.Dialog(dialog.Panel, L.T("World.Delete.Title", "删除存档"), sender as Control);
    }
}
