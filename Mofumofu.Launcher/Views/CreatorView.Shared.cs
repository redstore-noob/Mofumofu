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

public partial class CreatorView
{
    private static string CreatorDataRoot => Path.Combine(
        MofuCore.Config.YamlRead.DataRoot,
        MofuCore.Config.YamlRead.DataDirectoryName,
        "creator");

    private static string PluginRoot => Path.Combine(CreatorDataRoot, "plugins");
    private static string ModpackOutputRoot => Path.Combine(CreatorDataRoot, "modpacks");
    private static string SoloOutputRoot => Path.Combine(CreatorDataRoot, "solo");

    private void OpenFolder(string path)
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

    private async void OnExportLogClick(object? sender, RoutedEventArgs e)
    {
        IStorageProvider storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage == null)
        {
            Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
            return;
        }
        try
        {
            IStorageFile file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L.T("Creator.Log.Export", "导出启动器日志"),
                SuggestedFileName = $"Mofumofu-{DateTime.Now:yyyyMMdd-HHmmss}.log",
                DefaultExtension = "log",
                FileTypeChoices = new FilePickerFileType[1]
                {
                    new FilePickerFileType(L.T("Creator.Log.FileType", "日志文件"))
                    {
                        Patterns = new string[2] { "*.log", "*.txt" }
                    }
                }
            });
            if (file != null)
            {
                string path = file.Path.LocalPath;
                Shell.Toast((await LogWrite.ExportCurrentAsync(path)) ? L.T("Creator.Log.Status.Exported", "日志已导出：{0}", path) : L.T("Creator.Log.Status.NoLog", "当前还没有日志文件"));
            }
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Creator.Log.Toast.ExportFailed", "导出日志失败：{0}", ex.Message));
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

    private async Task CopyToClipboardAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(text);
    }
}
