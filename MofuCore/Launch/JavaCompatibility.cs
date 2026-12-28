using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MofuCore.Launch;

/// <summary>
/// 游戏版本与 Java 运行时的兼容规则。
/// 规则对照 HMCL：<c>GameJavaVersion.getMinimumJavaVersion</c>（1.13→8、1.17→16、1.18→17、
/// 1.20.5→21、26.1→25）以及 <c>JavaVersionConstraint.LAUNCH_WRAPPER</c>（LaunchWrapper 仅支持 Java 8）。
/// 旧版清单通常没有 <c>javaVersion</c>，因此必须从游戏版本推导最低 Java，避免用 Java 21/25 直接启动 1.12.2 Forge。
/// </summary>
public static class JavaCompatibility
{
    /// <summary>LaunchWrapper 的主类；≤1.12.2 的 Forge/LiteLoader 等仍在使用。</summary>
    public const string LaunchWrapperMainClass = "net.minecraft.launchwrapper.Launch";

    // 旧式版本号：1.13、1.20.5、1.12.2-forge-...。负向后顾避免把 "21.1.72" 里的 "1.72" 当游戏版本。
    private static readonly Regex LegacyGameVersionPattern = new(
        @"(?<![\d._])1[._](\d{1,2})(?:\.(\d{1,2}))?",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // 2026 起的新式版本号：26.1、26.2-snapshot-1。只接受 26–29 的年份段，避免把 Forge 36.x/47.x 误判为游戏版本。
    private static readonly Regex ModernGameVersionPattern = new(
        @"(?:^|[-_/ ])(2[6-9])\.(\d{1,2})(?:\.(\d{1,2}))?",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 按 HMCL 的最低版本表推导游戏所需的最低 Java 主版本。
    /// 1.17→16、1.18→17、1.20.5→21、26.1→25；1.16.5 及更早统一按 Java 8 处理
    /// （HMCL 对 1.13+ 给 8，更早的版本返回 null，但 MofuCore 只提供 Java 8+ 运行时，旧版用 Java 8 最稳妥）。
    /// 无法识别的周快照/自定义版本返回 null，由调用方回退到清单声明或现有探测逻辑。
    /// </summary>
    public static int? GetMinimumJavaMajor(string? gameVersion)
    {
        if (!TryParseGameVersion(gameVersion, out GameVersion version))
        {
            return null;
        }

        if (version >= new GameVersion(26, 1, 0)) return 25;
        if (version >= new GameVersion(1, 20, 5)) return 21;
        if (version >= new GameVersion(1, 18, 0)) return 17;
        if (version >= new GameVersion(1, 17, 0)) return 16;
        return 8;
    }

    /// <summary>
    /// 解析一个实例所需的最低 Java 主版本：清单的 <c>javaVersion.majorVersion</c> 优先；
    /// 缺失时依次从 clientVersion、inheritsFrom、原始 id、实例 id 推导。
    /// </summary>
    public static int? GetMinimumJavaMajor(LaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        int? bundled = profile.RequiredJavaMajorVersion is int declared and > 0 ? declared : null;
        int? cleanroomMinimum = GetCleanroomMinimumJavaMajor(profile);
        if (cleanroomMinimum is int cleanroom)
        {
            // Cleanroom 使用 LaunchWrapper 主类，但旧版 0.4 起就要求 Java 21，不能按原版 LaunchWrapper 选 Java 8。
            // 清单若声明了更高 Java 也以更高者为准。
            return Math.Max(bundled ?? GetMinimumJavaMajor(ExtractGameVersion(profile)) ?? 8, cleanroom);
        }

        return bundled ?? GetMinimumJavaMajor(ExtractGameVersion(profile));
    }

    /// <summary>Cleanroom 的 Java 门槛对照 HMCL GameJavaVersion.getCleanroomJavaVersion：0.5.0+ 用 25，更早用 21。</summary>
    internal static int? GetCleanroomJavaMajor(string? cleanroomVersion)
    {
        if (string.IsNullOrWhiteSpace(cleanroomVersion)) return null;
        Match match = Regex.Match(cleanroomVersion.Trim(), @"^(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.CultureInvariant);
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, out int major) ||
            !int.TryParse(match.Groups[2].Value, out int minor))
        {
            return null;
        }

        int patch = match.Groups[3].Success && int.TryParse(match.Groups[3].Value, out int parsed) ? parsed : 0;
        return new GameVersion(major, minor, patch) >= new GameVersion(0, 5, 0) ? 25 : 21;
    }

    /// <summary>从合并后的版本库识别 Cleanroom 版本；库坐标优先，其次才是带严格版本号的实例 id。</summary>
    internal static string? FindCleanroomVersion(LaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        foreach (JsonElement library in profile.Libraries)
        {
            if (library.ValueKind != JsonValueKind.Object ||
                !library.TryGetProperty("name", out JsonElement nameElement) ||
                nameElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string[] parts = (nameElement.GetString() ?? string.Empty).Split(':');
            if (parts.Length >= 3 &&
                parts[0].Equals("com.cleanroommc", StringComparison.OrdinalIgnoreCase) &&
                parts[1].Equals("cleanroom", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(parts[2]))
            {
                return parts[2].Trim();
            }
        }

        foreach (string? id in new[] { profile.SourceId, profile.InheritsFrom, profile.Id })
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            Match match = Regex.Match(id, @"(?:^|[-_/ ])cleanroom[-_](\d+\.\d+(?:\.\d+){0,2}(?:-[0-9A-Za-z]+)*)(?=$|[-_/ ])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success) return match.Groups[1].Value;
        }

        return null;
    }

    private static int? GetCleanroomMinimumJavaMajor(LaunchProfile profile)
    {
        if (!TryParseGameVersion(ExtractGameVersion(profile), out GameVersion game) ||
            game < new GameVersion(1, 12, 2) || game > new GameVersion(1, 12, 999))
        {
            return null;
        }

        return GetCleanroomJavaMajor(FindCleanroomVersion(profile));
    }

    /// <summary>
    /// 解析实例的最高 Java 主版本限制。LaunchWrapper（≤1.12.2 的 Forge/LiteLoader 等）只能运行在 Java 8，
    /// 即使自动下载失败、本机只装了 Java 21/25，也不能回退到它们。
    /// </summary>
    public static int? GetMaximumJavaMajor(LaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return GetMaximumJavaMajor(profile, OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.X64);
    }

    /// <summary>
    /// <paramref name="linuxX64"/> 时对齐 HMCL VANILLA_LINUX_JAVA_8：旧版原版的原生库会被新 JDK 拒绝，
    /// 因此 ≤1.12.999 默认封顶 Java 8；清单显式声明更高 Java 或 Cleanroom 实例不受此限制。
    /// </summary>
    internal static int? GetMaximumJavaMajor(LaunchProfile profile, bool linuxX64)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (GetCleanroomMinimumJavaMajor(profile) is not null)
        {
            // Cleanroom 的 LaunchWrapper 分支运行在 Java 21/25；绝不能套用原版 LaunchWrapper 的 Java 8 上限。
            return null;
        }

        if (string.Equals(profile.MainClass?.Trim(), LaunchWrapperMainClass, StringComparison.Ordinal) &&
            (!TryParseGameVersion(ExtractGameVersion(profile), out GameVersion launchWrapperGame) || launchWrapperGame <= new GameVersion(1, 12, 999)))
        {
            return 8;
        }

        if (linuxX64 &&
            (profile.RequiredJavaMajorVersion is not int declared || declared <= 8) &&
            TryParseGameVersion(ExtractGameVersion(profile), out GameVersion game) &&
            game <= new GameVersion(1, 12, 999))
        {
            return 8;
        }

        return null;
    }

    /// <summary>实例中可用于判断游戏版本的最可信来源：clientVersion → inheritsFrom → 原始 id → 实例 id。</summary>
    public static string? ExtractGameVersion(LaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        foreach (string? candidate in new[]
                 {
                     profile.ClientVersion,
                     profile.InheritsFrom,
                     profile.SourceId,
                     profile.Id,
                 })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && TryParseGameVersion(candidate, out _))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    /// <summary>判断 Java 主版本是否同时满足最低要求与最高限制（null 表示该方向不限制）。</summary>
    public static bool IsCompatible(int javaMajor, int? minimum, int? maximum)
    {
        if (minimum is int min && javaMajor < min)
        {
            return false;
        }

        if (maximum is int max && javaMajor > max)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 从已探测的候选里挑选 Java：先找主版本等于最低要求的（优先用户显式配置的），
    /// 再优先用户配置且满足上下界的，最后取自动探测中满足上下界的最低版本。
    /// 上界与下界同时生效，因此 LaunchWrapper 版本不会回退到 Java 17/21/25。
    /// </summary>
    internal static string? SelectExecutable(
        IReadOnlyList<JavaSelectionCandidate> candidates,
        int? minimumMajor,
        int? maximumMajor)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        if (minimumMajor is int exact)
        {
            foreach (JavaSelectionCandidate candidate in candidates
                         .OrderBy(candidate => candidate.MajorVersion)
                         .ThenByDescending(candidate => candidate.Preferred)
                         .ThenBy(candidate => candidate.Index))
            {
                if (candidate.MajorVersion == exact &&
                    IsCompatible(candidate.MajorVersion, minimumMajor, maximumMajor))
                {
                    return candidate.Path;
                }
            }
        }

        foreach (JavaSelectionCandidate candidate in candidates
                     .Where(candidate => candidate.Preferred &&
                                         IsCompatible(candidate.MajorVersion, minimumMajor, maximumMajor))
                     .OrderBy(candidate => candidate.Index))
        {
            return candidate.Path;
        }

        foreach (JavaSelectionCandidate candidate in candidates
                     .Where(candidate => IsCompatible(candidate.MajorVersion, minimumMajor, maximumMajor))
                     .OrderBy(candidate => candidate.MajorVersion)
                     .ThenBy(candidate => candidate.Index))
        {
            return candidate.Path;
        }

        return null;
    }

    /// <summary>从版本字符串中提取数字版本号并比较；支持 "1.20.1"、"1.12.2-forge-…"、"26.1-snapshot-1"。</summary>
    internal static bool TryParseGameVersion(string? text, out GameVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        Match legacy = LegacyGameVersionPattern.Match(text);
        if (legacy.Success)
        {
            // 旧式版本号固定以 1 开头：1.<minor>[.<patch>]。
            if (!int.TryParse(legacy.Groups[1].Value, out int legacyMinor))
            {
                return false;
            }

            int legacyPatch = 0;
            if (legacy.Groups[2].Success)
            {
                _ = int.TryParse(legacy.Groups[2].Value, out legacyPatch);
            }

            version = new GameVersion(1, legacyMinor, legacyPatch);
            return true;
        }

        Match modern = ModernGameVersionPattern.Match(text);
        if (!modern.Success ||
            !int.TryParse(modern.Groups[1].Value, out int major) ||
            !int.TryParse(modern.Groups[2].Value, out int minor))
        {
            return false;
        }

        int patch = 0;
        if (modern.Groups[3].Success)
        {
            _ = int.TryParse(modern.Groups[3].Value, out patch);
        }

        version = new GameVersion(major, minor, patch);
        return true;
    }
}

/// <summary>用于兼容性比较的游戏数字版本（major.minor.patch）。</summary>
internal readonly record struct GameVersion(int Major, int Minor, int Patch) : IComparable<GameVersion>
{
    public int CompareTo(GameVersion other)
    {
        int result = Major.CompareTo(other.Major);
        if (result != 0) return result;
        result = Minor.CompareTo(other.Minor);
        return result != 0 ? result : Patch.CompareTo(other.Patch);
    }

    public static bool operator >=(GameVersion left, GameVersion right) => left.CompareTo(right) >= 0;
    public static bool operator <=(GameVersion left, GameVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >(GameVersion left, GameVersion right) => left.CompareTo(right) > 0;
    public static bool operator <(GameVersion left, GameVersion right) => left.CompareTo(right) < 0;
}

/// <summary>已探测的 Java 候选；<see cref="Preferred"/> 表示用户显式配置的路径。</summary>
internal readonly record struct JavaSelectionCandidate(string Path, int MajorVersion, bool Preferred, int Index);
