using NekoUI.Controls;
using Mofumofu.Launcher.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Log;
using MofuCore.Download.Modrinth;
using MofuCore.Tools;
using L = Mofumofu.Launcher.Localization.Localization;

using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Web;

namespace Mofumofu.Launcher.Views;

internal static partial class ToolPages
{
    public const string PageIdPrefix = "tool:";

    private const int MaxErrorMessages = 3;

    public static string PageId(string toolId) => PageIdPrefix + toolId;

    public static string? ToolIdOf(string pageId) =>
        pageId.StartsWith(PageIdPrefix, StringComparison.Ordinal) ? pageId[PageIdPrefix.Length..] : null;

    /// <summary>按工具 id 建独立工具页；未注册的工具返回 null。</summary>
    public static Control? Create(string toolId)
    {
        if (CreatorToolCatalog.Find(toolId) is null) return null;
        if (CreatorToolCatalog.FindFactory(toolId) is { } factory) return ToolUi.FrameWithBack(factory());

        switch (toolId)
        {
            case "command":
                return new CommandGeneratorPage();
            case "modpack":
                return new ModpackStudioPage();
            case "seedmap":
                return new SeedMapPage();
        }

        var content = new ToolCardGrid
        {
            Margin = new Thickness(2, 0, 10, 24),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        switch (toolId)
        {
            case "resourcepack":
                BuildResourcePackPage(content);
                break;
            case "gradient":
                BuildGradientPage(content);
                break;
            case "modversion":
                BuildModVersionPage(content);
                break;
            case "solo":
                return BuildModpackPage(solo: true);
            case "plugin":
                BuildPluginPage(content);
                break;
            default:
                return null;
        }

        return ToolUi.FrameWithBack(new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
    }

    private static string CreatorDataRoot => Path.Combine(
        MofuCore.Config.YamlRead.DataRoot,
        MofuCore.Config.YamlRead.DataDirectoryName,
        "creator");

    private static string PluginRoot => Path.Combine(CreatorDataRoot, "plugins");
    private static string ModpackOutputRoot => Path.Combine(CreatorDataRoot, "modpacks");
    private static string SoloOutputRoot => Path.Combine(CreatorDataRoot, "solo");

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            Shell.Toast(L.T("Creator.Common.FolderOpened", "已打开目录：{0}", path));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Creator.Common.FolderFailed", "打开目录失败：{0}", ex.Message));
        }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes / 1024.0 / 1024.0:0.0} MB",
    };
    private static string SanitizeFileName(string name)
    {
        char[] invalidFileNameChars = Path.GetInvalidFileNameChars();
        StringBuilder stringBuilder = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            stringBuilder.Append(invalidFileNameChars.Contains(c) ? '_' : c);
        }
        return stringBuilder.ToString().Trim();
    }

    private static void AppLog(string type, string message)
    {
        try
        {
            LogWrite.AddLogAsync(type, message);
        }
        catch
        {
        }
    }

    private static string Value(Control control) => control switch
    {
        TextBox box => (box.Text ?? string.Empty).Trim(),
        _ => string.Empty,
    };

    private static string Quote(string value) => $"\"{value.Replace("\"", "\\\"")}\"";

    private static IBrush TryColorBrush(string? text)
    {
        var normalized = NormalizeHex(text ?? string.Empty);
        return normalized.Length > 0
            ? new SolidColorBrush(Color.Parse(normalized))
            : ThemeTokens.Brush("NekoFieldBrush");
    }

    private static async Task CopyToClipboardAsync(Control anchor, string text)
    {
        var clipboard = TopLevel.GetTopLevel(anchor)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(text);
    }
}
