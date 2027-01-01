using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views.Widgets;
using Mofumofu.Skin3D;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 主页 3D 皮肤小组件的换号 / 模型覆盖 / 空状态行为。
/// 查看器是否真正画进帧缓冲由原生 OpenGL，这里验证实际进入查看器的贴图、模型与界面状态。
/// </summary>
[Trait("Category", "UI")]
public sealed class HomeSkinPreviewCardTests
{

    private static string[] Texts(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? string.Empty).ToArray();

    private static bool WaitUntil(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 120; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    private static string AssetPath(string fileName)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "Mofumofu.slnx"))) continue;
            return Path.Combine(dir.FullName, "Mofumofu.Launcher", "Assets", "Skins", fileName);
        }
        throw new FileNotFoundException("找不到仓库根目录或内置皮肤：" + fileName);
    }
}
