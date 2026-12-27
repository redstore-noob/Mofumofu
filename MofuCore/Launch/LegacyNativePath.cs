using System.Globalization;
using System.Text.RegularExpressions;

namespace MofuCore.Launch;

/// <summary>
/// 旧版原生库路径兼容（对齐 HMCL DefaultLauncher）：
/// 1. 1.19 之前 Linux/macOS 上的 LWJGL 不能可靠加载非 ASCII 的 java.library.path，临时在 /tmp 建 ASCII 符号链接作为别名；
/// 2. 清单把 java.library.path 指向 natives_directory 的子目录时，原生库必须解压到那个子目录。
/// 仅调整启动器生成的临时别名和提取布局，不修改用户原生日录或显式 JVM 参数。
/// </summary>
internal static class LegacyNativePath
{
    internal const string NativeLibraryPathPrefix = "-Djava.library.path=${natives_directory}/";
    private const string AliasDirectoryPrefix = "/tmp/mofumofu-natives-";
    private static readonly Regex SnapshotPattern = new(@"^(\d{2})w(\d{2})([a-z])$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ReleasePattern = new(@"^(\d+)(?:\.(\d+))?(?:\.(\d+))?", RegexOptions.Compiled);
    private static readonly Regex LegacyPreReleasePattern = new(@"^[ab]\d", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static bool IsAscii(string value) => value.All(character => character <= 0x7F);

    /// <summary>1.19 之前（含 1.18.x 与 22w11a 前的快照）的 LWJGL 才需要 ASCII 路径别名。</summary>
    internal static bool IsLegacyLwjglVersion(string? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(gameVersion)) return false;
        string value = gameVersion.Trim();
        if (LegacyPreReleasePattern.IsMatch(value)) return true;
        Match snapshot = SnapshotPattern.Match(value);
        if (snapshot.Success)
        {
            int year = int.Parse(snapshot.Groups[1].Value, CultureInfo.InvariantCulture);
            int week = int.Parse(snapshot.Groups[2].Value, CultureInfo.InvariantCulture);
            return year < 22 || (year == 22 && week < 11);
        }

        Match release = ReleasePattern.Match(value);
        if (!release.Success) return false;
        int major = int.Parse(release.Groups[1].Value, CultureInfo.InvariantCulture);
        if (major != 1) return major < 1;
        int minor = release.Groups[2].Success ? int.Parse(release.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        return minor < 19;
    }

    internal static bool NeedsAsciiAlias(string? gameVersion, string nativeDirectory) =>
        (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) &&
        !IsAscii(nativeDirectory) &&
        IsLegacyLwjglVersion(gameVersion);

    /// <summary>为本次启动规划独特的 ASCII 别名路径；只有 Build 成功后才会真正创建符号链接。</summary>
    internal static string CreateAliasPath() => AliasDirectoryPrefix + Guid.NewGuid().ToString("N");

    /// <summary>${natives_directory} 在清单里展开为“ASCII 别名:真实目录”（与 HMCL 一致，Unix 用冒号分隔）。</summary>
    internal static string BuildPlaceholderValue(string nativeDirectory, string? aliasPath) =>
        string.IsNullOrEmpty(aliasPath) ? nativeDirectory : aliasPath + Path.PathSeparator + nativeDirectory;

    internal static string CreateAlias(string aliasPath, string nativeDirectory)
    {
        if (!aliasPath.StartsWith(AliasDirectoryPrefix, StringComparison.Ordinal) || aliasPath.Length == AliasDirectoryPrefix.Length)
            throw new ArgumentException("临时原生库别名路径无效。", nameof(aliasPath));
        if (!Directory.Exists(nativeDirectory))
            throw new MinecraftLaunchException("无法为旧版游戏创建原生库路径别名：原生库目录不存在。");

        try
        {
            Directory.CreateSymbolicLink(aliasPath, Path.GetFullPath(nativeDirectory));
            return aliasPath;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            throw new MinecraftLaunchException($"无法为旧版原生库创建 ASCII 临时路径（{aliasPath}）：{error.Message}", error);
        }
    }

    /// <summary>只删除自己创建的目录符号链接本身，绝不递归进入真实原生库目录。</summary>
    internal static void TryDeleteAlias(string? aliasPath)
    {
        if (string.IsNullOrEmpty(aliasPath) ||
            !aliasPath.StartsWith(AliasDirectoryPrefix, StringComparison.Ordinal) ||
            aliasPath.Length == AliasDirectoryPrefix.Length)
            return;

        try
        {
            DirectoryInfo info = new(aliasPath);
            if (info.LinkTarget is null) return;
            Directory.Delete(aliasPath, recursive: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }

    /// <summary>
    /// 查找清单中第一条 java.library.path 字符串参数。若它是 -Djava.library.path=${natives_directory}/相对子目录，
    /// 返回规范化后的相对路径；其他形式或试图越界的值返回 null（按根目录解压）。
    /// </summary>
    internal static string? GetNativeExtractionSubdirectory(LaunchProfile profile)
    {
        foreach (System.Text.Json.JsonElement element in profile.JvmArguments)
        {
            if (element.ValueKind != System.Text.Json.JsonValueKind.String) continue;
            string argument = element.GetString() ?? string.Empty;
            if (!argument.StartsWith("-Djava.library.path=", StringComparison.Ordinal)) continue;
            if (!argument.StartsWith(NativeLibraryPathPrefix, StringComparison.Ordinal)) return null;
            string suffix = argument[NativeLibraryPathPrefix.Length..];
            if (suffix.Length == 0) return null;
            // 清单常见尾斜杠、重复斜杠或 "."；与 Path.resolve 一样规范化掉这些空段。
            // 开头的斜杠表示绝对路径，含 ".." 的路径一律拒绝（保守回退，绝不越出缓存根）。
            if (suffix[0] == '/') return null;
            if (OperatingSystem.IsWindows()) suffix = suffix.Replace('\\', '/');
            List<string> segments = [];
            foreach (string segment in suffix.Split('/'))
            {
                if (segment.Length == 0 || segment == ".") continue;
                if (segment == ".." || !segment.All(IsSafeSegmentCharacter)) return null;
                if (OperatingSystem.IsWindows() && segment.Contains(':')) return null;
                segments.Add(segment);
            }

            return segments.Count == 0 ? null : string.Join(Path.DirectorySeparatorChar, segments);
        }

        return null;
    }

    private static bool IsSafeSegmentCharacter(char character) =>
        character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-';
}
