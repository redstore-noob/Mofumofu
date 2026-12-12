using System;
using System.IO;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>
/// 文件工具与 Shell 的工作目录：默认启动器所在目录，可在设置里改成别的。
/// 所有路径先规范化再判断是否落在根目录内，目录外的请求一律抛错拒绝。
/// </summary>
public static class AgentWorkspace
{
    public static string DefaultRoot
    {
        get
        {
            try
            {
                return Path.GetFullPath(AppContext.BaseDirectory);
            }
            catch
            {
                return Directory.GetCurrentDirectory();
            }
        }
    }

    public static string ResolveRoot(AgentToolSettings? settings)
    {
        string configured = settings?.WorkspaceRoot ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try
            {
                return Normalize(configured.Trim());
            }
            catch
            {
                // 配置了非法目录时退回默认根，而不是让整组工具失效。
            }
        }

        return DefaultRoot;
    }

    /// <summary>解析一个文件路径（相对工作区，或工作区内的绝对路径）。</summary>
    public static string ResolveFile(string root, string? requested)
    {
        string full = Resolve(root, requested);
        if (string.Equals(full, Normalize(root), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("路径不能是工作目录本身。");
        return full;
    }

    /// <summary>解析一个目录路径；留空表示工作区根目录。</summary>
    public static string ResolveDirectory(string root, string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return Normalize(root);
        return Resolve(root, requested);
    }

    public static string Relative(string root, string full) => Path.GetRelativePath(root, full);

    public static bool IsInside(string root, string full)
    {
        string normalized = Normalize(root);
        if (string.Equals(full, normalized, StringComparison.OrdinalIgnoreCase)) return true;
        return full.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string Resolve(string root, string? requested)
    {
        string value = (requested ?? string.Empty).Trim();
        if (value.Length == 0) throw new ArgumentException("路径不能为空。");
        if (value.Contains('\0')) throw new ArgumentException("路径包含非法字符。");

        string normalizedRoot = Normalize(root);
        string full = Path.IsPathRooted(value)
            ? Path.GetFullPath(value)
            : Path.GetFullPath(Path.Combine(normalizedRoot, value));

        if (!IsInside(normalizedRoot, full))
            throw new ArgumentException($"路径「{value}」超出了工作目录 {normalizedRoot}，已拒绝。");

        return full;
    }

    private static string Normalize(string path)
    {
        string full = Path.GetFullPath(path);
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
