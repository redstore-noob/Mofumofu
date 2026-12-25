using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MofuCore.Config;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>
/// 把「当前选中的实例」解析成实际落盘的游戏目录。默认版本隔离开启时，日志、崩溃报告与模组位于
/// versions/&lt;id&gt;/ 内，而不是游戏根目录；解析过程只读，不会创建目录。
/// </summary>
internal static class AgentGameDirectory
{
    public static string ResolveActive()
    {
        string root = (YamlRead.GameDirectory ?? string.Empty).Trim();
        return root.Length == 0 ? string.Empty : ResolveActive(root);
    }

    public static string ResolveActive(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory)) return string.Empty;
        string root = Path.GetFullPath(gameDirectory.Trim());
        if (!YamlRead.DefaultVersionIsolation) return root;
        string? id = FindSelectedInstanceId(root);
        return id is null ? root : Path.Combine(root, "versions", id);
    }

    /// <summary>优先取启动器里选中的实例；没有选中、记录失效或是隐藏版本时取最近改动的实例。</summary>
    public static string? FindSelectedInstanceId(string gameDirectory)
    {
        try
        {
            string root = Path.GetFullPath(gameDirectory);
            string versionsRoot = Path.Combine(root, "versions");
            if (!Directory.Exists(versionsRoot)) return null;

            HashSet<string> hidden = InstanceCatalog.GetHiddenBaseVersionIds(root);
            string? selected = (LocalSettings.Current.SelectedInstanceId ?? string.Empty).Trim();
            if (IsUsable(versionsRoot, selected, hidden)) return selected;

            return Directory.GetDirectories(versionsRoot)
                .Select(Path.GetFileName)
                .Where(name => IsUsable(versionsRoot, name, hidden))
                .OrderByDescending(name => File.GetLastWriteTimeUtc(Path.Combine(versionsRoot, name!, name! + ".json")))
                .FirstOrDefault();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsUsable(string versionsRoot, string? id, HashSet<string> hidden)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (id == "." || id == "..") return false;
        if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (id.IndexOfAny(new[] { '/', '\\' }) >= 0) return false;
        if (id.StartsWith(".mofu-update-", StringComparison.OrdinalIgnoreCase)) return false;
        if (hidden.Contains(id)) return false;
        return File.Exists(Path.Combine(versionsRoot, id, id + ".json"));
    }
}
