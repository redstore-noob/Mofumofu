using System.IO.Compression;

namespace MofuCore.Download.ModpackFormats;

/// <summary>
/// 整合包归档与清单里的相对路径安全校验：拒绝绝对路径、盘符、<c>..</c>、Windows 保留设备名等，
/// 把外部 zip / 清单内容限制在实例目录内，防止 Zip Slip 与清单注入式路径穿越。
/// </summary>
public static class ArchivePathSafety
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>把外部提供的相对路径归一化为 <c>a/b/c</c>（正斜杠）；不安全时返回 false。</summary>
    public static bool TryNormalizeRelativePath(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string value = raw.Replace('\\', '/').Trim();
        if (value.Length == 0 || value[0] == '/') return false;
        if (value.Contains(':') || value.Contains('\0')) return false;
        if (value.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;

        string[] segments = value.Split('/');
        string[] clean = new string[segments.Length];
        for (int index = 0; index < segments.Length; index++)
        {
            string segment = segments[index];
            if (segment.Length == 0 || segment == "." || segment == "..") return false;
            if (segment.EndsWith(' ') || segment.EndsWith('.')) return false;
            foreach (char character in segment)
            {
                if (char.IsControl(character) || character == '\\' || character == '/') return false;
            }

            string stem = segment.Split('.')[0];
            if (ReservedDeviceNames.Contains(stem)) return false;
            clean[index] = segment;
        }

        normalized = string.Join('/', clean);
        return true;
    }

    /// <summary>校验归档条目名（目录条目允许以 <c>/</c> 结尾）；返回归一化后的相对路径。</summary>
    public static bool TryNormalizeZipEntryName(string? entryFullName, out string normalized, out bool isDirectory)
    {
        normalized = string.Empty;
        isDirectory = false;
        if (string.IsNullOrWhiteSpace(entryFullName)) return false;

        string value = entryFullName.Replace('\\', '/');
        if (value.EndsWith('/'))
        {
            isDirectory = true;
            value = value.TrimEnd('/');
            if (value.Length == 0) return false;
        }

        if (!TryNormalizeRelativePath(value, out normalized)) return false;
        // 目录条目再校验一次末尾段（上面 Trim 过，避免 "dir./" 这类写法漏网）。
        foreach (string segment in normalized.Split('/'))
        {
            if (segment.EndsWith(' ') || segment.EndsWith('.')) return false;
        }
        return true;
    }

    /// <summary>把已经归一化的相对路径拼到根目录下，并断言结果仍位于根目录内。</summary>
    public static string ResolveUnder(string rootDirectory, string normalizedRelativePath)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new InvalidOperationException("目标目录不能为空。");
        }
        if (!TryNormalizeRelativePath(normalizedRelativePath, out string relative))
        {
            throw new InvalidDataException($"不安全的归档路径：{normalizedRelativePath}");
        }

        string root = Path.GetFullPath(rootDirectory);
        string full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"归档路径越界：{normalizedRelativePath}");
        }
        return full;
    }

    /// <summary>把整合包名称转成可用作 <c>versions/&lt;id&gt;</c> 的目录名。</summary>
    public static string SanitizeInstanceName(string? raw, string? fallback = null)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string value = (raw ?? string.Empty).Trim();
        Span<char> buffer = value.Length <= 96 ? stackalloc char[value.Length] : new char[value.Length];
        int length = 0;
        foreach (char character in value)
        {
            char mapped = char.IsControl(character) || Array.IndexOf(invalid, character) >= 0 ? '_' : character;
            buffer[length++] = mapped;
        }
        string sanitized = new string(buffer[..length]).Trim().TrimEnd('.', ' ');
        if (sanitized.Length > 80) sanitized = sanitized[..80].Trim().TrimEnd('.', ' ');
        if (sanitized.Length == 0 || sanitized is "." or "..") sanitized = string.Empty;
        if (sanitized.Length == 0)
        {
            string fallbackName = SanitizeInstanceNameCore(fallback);
            sanitized = fallbackName.Length > 0 ? fallbackName : "imported-modpack";
        }
        return AvoidReservedDeviceName(sanitized);
    }

    /// <summary>在 <c>versions/</c> 下挑一个尚未被占用的实例名（"name"、"name (2)"…）。</summary>
    public static string EnsureUniqueInstanceName(string gameRoot, string desiredName, string? reservedVersionId = null)
    {
        string root = Path.GetFullPath(gameRoot);
        string versionsRoot = Path.Combine(root, "versions");
        string baseName = SanitizeInstanceName(desiredName);
        if (reservedVersionId is not null && string.Equals(baseName, reservedVersionId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            baseName += " 实例";
        }

        for (int attempt = 1; attempt < 1000; attempt++)
        {
            string candidate = attempt == 1 ? baseName : $"{baseName} ({attempt})";
            string directory = Path.Combine(versionsRoot, candidate);
            bool conflictsWithReserved = reservedVersionId is not null &&
                string.Equals(candidate, reservedVersionId.Trim(), StringComparison.OrdinalIgnoreCase);
            if (!conflictsWithReserved && !Directory.Exists(directory) && !File.Exists(directory))
            {
                return candidate;
            }
        }
        return $"{baseName} ({Guid.NewGuid():N})";
    }

    /// <summary>把 zip 条目解压到 <paramref name="destinationRoot"/>，校验每个条目的路径且防止覆盖符号链接目标。</summary>
    public static async Task ExtractZipSafelyAsync(
        ZipArchive archive,
        string destinationRoot,
        Func<string, bool>? include,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationRoot);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryNormalizeZipEntryName(entry.FullName, out string normalized, out bool isDirectory))
            {
                throw new InvalidDataException($"压缩包包含不安全的路径：{entry.FullName}");
            }
            if (include is not null && !include(normalized)) continue;

            string target = ResolveUnder(destinationRoot, normalized);
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            string? parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            await using (Stream source = entry.Open())
            await using (FileStream destination = new(target, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            }

            RestoreZipUnixPermissions(target, entry.ExternalAttributes);
        }
    }

    /// <summary>
    /// 整合包 overrides 中可能自带 Linux 启动脚本或内置 JRE 二进制（0755）。
    /// ZipArchive 手写流不会恢复 Unix 权限位；条目带 Unix 权限模式时恢复到 0777 权限掩码，防止解压后脚本不可执行。
    /// </summary>
    internal static void RestoreZipUnixPermissions(string target, int externalAttributes)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(target) || !File.Exists(target)) return;

        int mode = unchecked((int)((uint)externalAttributes >> 16)) & 0x1FF; // 0777
        if (mode == 0) return;

        try
        {
            File.SetUnixFileMode(target, (UnixFileMode)mode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 不支持 Unix 权限位的文件系统跳过
        }
    }

    private static string SanitizeInstanceNameCore(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder();
        foreach (char character in raw.Trim())
        {
            if (char.IsControl(character) || Array.IndexOf(invalid, character) >= 0) continue;
            builder.Append(character);
            if (builder.Length >= 80) break;
        }
        string value = builder.ToString().Trim().TrimEnd('.', ' ');
        return value is "." or ".." ? string.Empty : AvoidReservedDeviceName(value);
    }

    /// <summary>
    /// Windows 把 CON / NUL / COM1 等保留设备名（即使带扩展名，如 CON.txt）解析为设备而不是普通文件，
    /// 作为 versions/ 下的实例目录名会创建失败或指向设备。对首个点号前的基名追加下划线规避。
    /// </summary>
    private static string AvoidReservedDeviceName(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        int dot = name.IndexOf('.');
        string head = dot >= 0 ? name[..dot] : name;
        string stem = head.TrimEnd(' ');
        if (!ReservedDeviceNames.Contains(stem)) return name;
        return head + "_" + (dot >= 0 ? name[dot..] : string.Empty);
    }
}
