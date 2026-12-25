using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace MofuCore.Launch;

/// <summary>
/// 内嵌的 log4j2 配置：对齐 HMCL <c>DefaultLauncher.extractLog4jConfigurationFile</c>。
/// 原版 1.7–1.11 使用 <c>log4j2-1.7.xml</c>（带 RegexFilter 拒绝含 ${...} 的消息），
/// 1.12+ 使用 <c>log4j2-1.12.xml</c>（PatternLayout 使用 %msg{nolookups}）。
/// 启动时写到实例目录 <c>log4j2.xml</c> 并传 <c>-Dlog4j.configurationFile=</c>，
/// 不再信任版本 JSON 里 <c>logging.client.argument</c> 指向的原版 log_configs 文件
/// （那需要额外下载，且旧版启动器/整合包经常缺失它）。
/// </summary>
public static class LaunchLog4jConfig
{
    public const string ConfigurationFileName = "log4j2.xml";

    public const string OldConfigurationResource = "MofuCore.Resources.Launch.log4j2-1.7.xml";

    public const string ModernConfigurationResource = "MofuCore.Resources.Launch.log4j2-1.12.xml";

    private static readonly Regex ReleasePattern = new(@"^(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.Compiled);

    private static readonly Regex SnapshotPattern = new(@"^(\d{2})w(\d{2})([a-z])?$", RegexOptions.Compiled);

    // 早期 alpha/beta/classic 版本名（a1.2.6 / b1.7.3 / c0.30 / inf-20100618 / rd-132211）：
    // 没有 log4j2，也不需要写 log4j2.xml；自定义实例名（如 custom-instance）不匹配。
    private static readonly Regex LegacyNamePattern = new(
        @"^(?:[abc]\d|inf-|rd-|pre-|classic)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>HMCL 用 <c>GameVersionNumber.compare(gameVersion.orElse("1.7"), "1.7") &gt;= 0</c> 判断是否使用 log4j2 配置。</summary>
    public static bool IsUsingLog4j(string? gameVersion)
    {
        if (!TryParse(gameVersion, out int major, out int minor, out bool snapshot, out int year, out int week))
        {
            return !IsLegacyName(gameVersion);
        }

        if (snapshot)
        {
            // 1.7 的快照从 13w37a 开始；更早的快照（如 13w16a）还没有 log4j2。
            return year > 13 || (year == 13 && week >= 37);
        }

        return major > 1 || (major == 1 && minor >= 7);
    }

    /// <summary>1.12+（含 1.12 快照 17w06a 起）使用 <c>%msg{nolookups}</c> 版本的配置。</summary>
    public static bool UsesModernConfiguration(string? gameVersion)
    {
        if (!TryParse(gameVersion, out int major, out int minor, out bool snapshot, out int year, out int week))
        {
            return !IsLegacyName(gameVersion);
        }

        if (snapshot)
        {
            return year > 17 || (year == 17 && week >= 6);
        }

        return major > 1 || (major == 1 && minor >= 12);
    }

    private static bool IsLegacyName(string? gameVersion)
        => !string.IsNullOrWhiteSpace(gameVersion) && LegacyNamePattern.IsMatch(gameVersion.Trim());

    public static string GetResourceName(string? gameVersion)
        => UsesModernConfiguration(gameVersion) ? ModernConfigurationResource : OldConfigurationResource;

    /// <summary>实例目录下的 log4j2.xml 绝对路径。</summary>
    public static string GetConfigurationPath(string gameDirectory)
        => Path.Combine(Path.GetFullPath(gameDirectory), ConfigurationFileName);

    /// <summary>读取内嵌配置文本；资源缺失时返回 null（不抛异常，调用方回退到不传 -Dlog4j.configurationFile）。</summary>
    public static string? ReadEmbeddedConfiguration(string? gameVersion)
    {
        string resourceName = GetResourceName(gameVersion);
        Assembly assembly = typeof(LaunchLog4jConfig).Assembly;
        using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return null;
        }

        using StreamReader reader = new(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// 把内嵌 log4j2 配置写到实例目录（每次覆盖，等价 HMCL <c>Files.copy(REPLACE_EXISTING)</c>），
    /// 返回写入后的绝对路径；不需要使用 log4j 配置或写入失败时返回 null。
    /// </summary>
    public static string? EnsureConfigurationFile(LaunchProfile profile, string gameDirectory, Action<string>? log = null)
    {
        string gameVersion = MinecraftVersionRules.ResolveGameVersion(profile) ?? profile.Id;
        return EnsureConfigurationFileForVersion(gameVersion, gameDirectory, log);
    }

    /// <summary>按游戏版本写入内嵌 log4j2 配置；1.7 之前返回 null。</summary>
    public static string? EnsureConfigurationFileForVersion(string? gameVersion, string gameDirectory, Action<string>? log = null)
    {
        if (!IsUsingLog4j(gameVersion))
        {
            return null;
        }

        string? content = ReadEmbeddedConfiguration(gameVersion);
        if (content is null)
        {
            log?.Invoke("未能读取内嵌 log4j2 配置，跳过 log4j 配置写入。");
            return null;
        }

        try
        {
            string path = GetConfigurationPath(gameDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // 保留 HMCL 资源的换行风格，统一 CRLF 不是必须的；文件是给 JVM 读的 XML。
            File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log?.Invoke("写入 log4j2 配置失败：" + e.Message);
            return null;
        }
    }

    /// <summary>
    /// 解析游戏版本号；支持 1.x / 26.x 正式版与 yYwWWx 快照。
    /// 无法识别（如整合包自定义版本名）返回 false，调用方按"现代版本"处理（HMCL 默认 1.7）。
    /// </summary>
    internal static bool TryParse(string? gameVersion, out int major, out int minor, out bool snapshot,
        out int year, out int week)
    {
        major = minor = year = week = 0;
        snapshot = false;
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            return false;
        }

        string text = gameVersion.Trim();
        Match release = ReleasePattern.Match(text);
        if (release.Success)
        {
            return int.TryParse(release.Groups[1].Value, out major) &&
                   int.TryParse(release.Groups[2].Value, out minor);
        }

        Match snap = SnapshotPattern.Match(text);
        if (snap.Success)
        {
            snapshot = true;
            return int.TryParse(snap.Groups[1].Value, out year) &&
                   int.TryParse(snap.Groups[2].Value, out week);
        }

        return false;
    }
}
