using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MofuCore.Launch;

public class VersionLoader
{
    /// <summary>防环。</summary>
    public const int MaximumInheritanceDepth = 16;

    public async Task<LaunchProfile> LoadAsync(
        string minecraftDirectory,
        string versionId,
        CancellationToken cancellationToken = default)
    {
        string checkedVersionId = ValidateVersionId(versionId);
        List<VersionChainEntry> chain = [];
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        string currentId = checkedVersionId;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(currentId))
            {
                throw new MinecraftLaunchException("版本继承出现循环：" + currentId);
            }

            if (chain.Count >= MaximumInheritanceDepth)
            {
                throw new MinecraftLaunchException("版本继承层级过深，已停止解析。");
            }

            string jsonPath = VersionJsonPath(minecraftDirectory, currentId);
            if (!File.Exists(jsonPath))
            {
                throw new MinecraftLaunchException("找不到版本配置：" + jsonPath);
            }

            using JsonDocument document = await ParseFileAsync(jsonPath, cancellationToken).ConfigureAwait(false);
            JsonElement root = document.RootElement.Clone();
            chain.Add(new VersionChainEntry(currentId, root));

            string? parentId = TryGetString(root, "inheritsFrom");
            if (string.IsNullOrWhiteSpace(parentId))
            {
                break;
            }

            currentId = ValidateVersionId(parentId);
        }

        // 自最顶层依赖（原版）向实例方向合并
        chain.Reverse();
        LaunchProfile profile = MergeProfiles(checkedVersionId, chain);
        profile.MinecraftDirectory = Path.GetFullPath(minecraftDirectory);
        return profile;
    }

    /// <summary>完整链解析失败时降级为只含 id / inheritsFrom / type 的部分档案；仅当实例自身 JSON 不可读时返回 null。</summary>
    public LaunchProfile? TryLoad(string minecraftDirectory, string versionId)
    {
        try
        {
            return Load(minecraftDirectory, versionId);
        }
        catch (MinecraftLaunchException)
        {
        }
        catch (JsonException)
        {
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        string checkedVersionId;
        try
        {
            checkedVersionId = ValidateVersionId(versionId);
        }
        catch (MinecraftLaunchException)
        {
            return null;
        }

        string jsonPath = VersionJsonPath(minecraftDirectory, checkedVersionId);
        if (!File.Exists(jsonPath))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(jsonPath));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? declaredId = TryGetString(root, "id");
            return new LaunchProfile
            {
                Id = checkedVersionId,
                SourceId = string.IsNullOrWhiteSpace(declaredId) ? checkedVersionId : declaredId.Trim(),
                InheritsFrom = (TryGetString(root, "inheritsFrom") ?? string.Empty).Trim(),
                ClientVersion = (TryGetString(root, "clientVersion") ?? string.Empty).Trim(),
                VersionType = TryGetString(root, "type") ?? "release",
                MinecraftDirectory = Path.GetFullPath(minecraftDirectory),
                IsPartial = true,
            };
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public LaunchProfile Load(string minecraftDirectory, string versionId)
    {
        string checkedVersionId = ValidateVersionId(versionId);
        List<VersionChainEntry> chain = [];
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        string currentId = checkedVersionId;

        while (true)
        {
            if (!visited.Add(currentId))
            {
                throw new MinecraftLaunchException("版本继承出现循环：" + currentId);
            }

            if (chain.Count >= MaximumInheritanceDepth)
            {
                throw new MinecraftLaunchException("版本继承层级过深，已停止解析。");
            }

            string jsonPath = VersionJsonPath(minecraftDirectory, currentId);
            if (!File.Exists(jsonPath))
            {
                throw new MinecraftLaunchException("找不到版本配置：" + jsonPath);
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(jsonPath));
            JsonElement root = document.RootElement.Clone();
            chain.Add(new VersionChainEntry(currentId, root));

            string? parentId = TryGetString(root, "inheritsFrom");
            if (string.IsNullOrWhiteSpace(parentId))
            {
                break;
            }

            currentId = ValidateVersionId(parentId);
        }

        chain.Reverse();
        LaunchProfile profile = MergeProfiles(checkedVersionId, chain);
        profile.MinecraftDirectory = Path.GetFullPath(minecraftDirectory);
        return profile;
    }

    internal static LaunchProfile MergeProfiles(string requestedVersionId, List<VersionChainEntry> chain)
    {
        string mainClass = string.Empty;
        string clientJarVersionId = string.Empty;
        string clientVersion = string.Empty;
        string assetsId = string.Empty;
        string versionType = string.Empty;
        string legacyArguments = string.Empty;
        string sourceId = string.Empty;
        string loggingArgument = string.Empty;
        string loggingFileId = string.Empty;
        string inheritsFrom = string.Empty;
        int? javaMajorVersion = null;
        List<JsonElement> jvmArguments = [];
        List<JsonElement> gameArguments = [];
        List<JsonElement> libraries = [];
        Dictionary<string, int> libraryIndexes = new(StringComparer.Ordinal);

        foreach (VersionChainEntry entry in chain)
        {
            JsonElement root = entry.Root;
            mainClass = TryGetString(root, "mainClass") ?? mainClass;
            assetsId = TryGetString(root, "assets") ?? assetsId;
            versionType = TryGetString(root, "type") ?? versionType;
            legacyArguments = TryGetString(root, "minecraftArguments") ?? legacyArguments;

            string? declaredId = TryGetString(root, "id");
            if (!string.IsNullOrWhiteSpace(declaredId))
            {
                sourceId = declaredId;
            }

            string? declaredParent = TryGetString(root, "inheritsFrom");
            if (!string.IsNullOrWhiteSpace(declaredParent))
            {
                inheritsFrom = declaredParent.Trim();
            }

            string? declaredClientVersion = TryGetString(root, "clientVersion");
            if (!string.IsNullOrWhiteSpace(declaredClientVersion))
            {
                clientVersion = declaredClientVersion.Trim();
            }

            if (root.TryGetProperty("assetIndex", out JsonElement assetIndex) &&
                TryGetString(assetIndex, "id") is { Length: > 0 } assetIndexId)
            {
                assetsId = assetIndexId;
            }

            if (root.TryGetProperty("javaVersion", out JsonElement javaVersion) &&
                javaVersion.ValueKind == JsonValueKind.Object &&
                javaVersion.TryGetProperty("majorVersion", out JsonElement majorVersion) &&
                majorVersion.TryGetInt32(out int parsedMajorVersion))
            {
                javaMajorVersion = parsedMajorVersion;
            }

            if (root.TryGetProperty("logging", out JsonElement logging) &&
                logging.ValueKind == JsonValueKind.Object &&
                logging.TryGetProperty("client", out JsonElement loggingClient) &&
                loggingClient.ValueKind == JsonValueKind.Object)
            {
                string? argument = TryGetString(loggingClient, "argument");
                if (!string.IsNullOrWhiteSpace(argument))
                {
                    loggingArgument = argument;
                }

                if (loggingClient.TryGetProperty("file", out JsonElement file) &&
                    TryGetString(file, "id") is { Length: > 0 } fileId)
                {
                    // 日志配置 id 会拼进 assets/log_configs 路径，先过版本 id 白名单杜绝 .. / 分隔符穿越
                    loggingFileId = ValidateVersionId(fileId);
                }
            }

            if (root.TryGetProperty("downloads", out JsonElement downloads) &&
                downloads.ValueKind == JsonValueKind.Object &&
                downloads.TryGetProperty("client", out _))
            {
                clientJarVersionId = entry.Id;
            }

            string? explicitJarVersion = TryGetString(root, "jar");
            if (!string.IsNullOrWhiteSpace(explicitJarVersion))
            {
                clientJarVersionId = ValidateVersionId(explicitJarVersion);
            }

            if (root.TryGetProperty("arguments", out JsonElement arguments) &&
                arguments.ValueKind == JsonValueKind.Object)
            {
                jvmArguments.AddRange(EnumerateArray(arguments, "jvm"));
                gameArguments.AddRange(EnumerateArray(arguments, "game"));
            }

            foreach (JsonElement library in EnumerateArray(root, "libraries"))
            {
                string key = LibraryCoordinateKey(library);
                if (libraryIndexes.TryGetValue(key, out int existingIndex))
                {
                    libraries[existingIndex] = library;
                }
                else
                {
                    libraryIndexes[key] = libraries.Count;
                    libraries.Add(library);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(mainClass))
        {
            throw new MinecraftLaunchException("版本配置缺少 mainClass。");
        }

        if (string.IsNullOrWhiteSpace(clientJarVersionId))
        {
            throw new MinecraftLaunchException("版本配置未指定可用的客户端 JAR。");
        }

        return new LaunchProfile
        {
            Id = requestedVersionId,
            SourceId = string.IsNullOrWhiteSpace(sourceId) ? requestedVersionId : sourceId,
            InheritsFrom = inheritsFrom,
            ClientVersion = clientVersion,
            MainClass = mainClass,
            ClientJarVersionId = clientJarVersionId,
            AssetsId = string.IsNullOrWhiteSpace(assetsId) ? "legacy" : assetsId,
            VersionType = string.IsNullOrWhiteSpace(versionType) ? "release" : versionType,
            RequiredJavaMajorVersion = javaMajorVersion,
            LegacyGameArguments = legacyArguments,
            JvmArguments = jvmArguments,
            GameArguments = gameArguments,
            Libraries = libraries,
            LoggingArgument = loggingArgument,
            LoggingFileId = loggingFileId,
        };
    }

    internal static string VersionJsonPath(string minecraftDirectory, string versionId)
    {
        return Path.Combine(minecraftDirectory, "versions", versionId, versionId + ".json");
    }

    /// <summary>版本 ID 不能为空、不能包含路径分隔符或非法文件名字符，也不能是 Windows 保留设备名。</summary>
    internal static string ValidateVersionId(string versionId)
    {
        string trimmed = (versionId ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.IndexOfAny(['/', '\\']) >= 0 ||
            trimmed is "." or ".." || trimmed.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0 ||
            trimmed.EndsWith('.') || IsWindowsReservedDeviceName(trimmed))
        {
            throw new MinecraftLaunchException("无效的版本 ID：" + versionId);
        }

        return trimmed;
    }

    /// <summary>CON/PRN/AUX/NUL/COM1-9/LPT1-9 在 Windows 上任意扩展名都指向设备（如 CON.txt），不能当目录名。</summary>
    private static bool IsWindowsReservedDeviceName(string name)
    {
        int dot = name.IndexOf('.');
        string stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        if (stem.Length == 0)
        {
            return false;
        }

        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return stem.Length == 4 &&
               (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
               stem[3] is >= '1' and <= '9';
    }

    private static async Task<JsonDocument> ParseFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using FileStream stream = File.OpenRead(path);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException e)
        {
            throw new MinecraftLaunchException("版本配置不是有效 JSON：" + path, e);
        }
        catch (IOException e)
        {
            throw new MinecraftLaunchException("读取版本配置失败：" + path, e);
        }
    }

    internal static IEnumerable<JsonElement> EnumerateArray(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (JsonElement element in array.EnumerateArray())
        {
            yield return element.Clone();
        }
    }

    internal static string? TryGetString(JsonElement parent, string name)
    {
        return parent.ValueKind == JsonValueKind.Object &&
               parent.TryGetProperty(name, out JsonElement value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string LibraryCoordinateKey(JsonElement library)
    {
        string? name = TryGetString(library, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return Guid.NewGuid().ToString("N");
        }

        string extension = string.Empty;
        string coordinate = name;
        int atIndex = name.IndexOf('@');
        if (atIndex >= 0)
        {
            extension = name[atIndex..];
            coordinate = name[..atIndex];
        }

        string[] parts = coordinate.Split(':');
        if (parts.Length < 3)
        {
            return name;
        }

        string classifier = parts.Length >= 4 ? parts[3] : string.Empty;
        string rules = library.TryGetProperty("rules", out JsonElement rulesElement) && rulesElement.ValueKind == JsonValueKind.Array
            ? rulesElement.GetRawText()
            : string.Empty;
        return parts[0] + ":" + parts[1] + ":" + classifier + extension + "|" + rules;
    }

    internal sealed record VersionChainEntry(string Id, JsonElement Root);
}

public static class MinecraftRuleEvaluator
{
    /// <summary>Mojang 约定的系统名：windows / osx / linux。</summary>
    public static string OperatingSystemName =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";

    public static Dictionary<string, bool> CreateDefaultFeatures(bool hasCustomResolution)
    {
        return new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["has_custom_resolution"] = hasCustomResolution,
            ["is_demo_user"] = false,
            ["has_quick_plays_support"] = false,
            ["is_quick_play_singleplayer"] = false,
            ["is_quick_play_multiplayer"] = false,
            ["is_quick_play_realms"] = false,
        };
    }

    public static bool IsAllowed(JsonElement item, IReadOnlyDictionary<string, bool> features)
        => IsAllowed(item, features, Environment.OSVersion.Version.ToString());

    /// <summary>
    /// 强类型库规则的统一入口：下载计划、安装自检与启动 classpath 必须走同一套规则语义，
    /// 避免架构别名（amd64/x86_64）、os.version 正则与 features 缺键行为分裂。
    /// </summary>
    public static bool IsAllowed(
        IReadOnlyList<MofuCore.Download.Minecraft.MinecraftRule>? rules,
        IReadOnlyDictionary<string, bool> features)
    {
        if (rules is null || rules.Count == 0) return true;

        JsonElement element = System.Text.Json.JsonSerializer.SerializeToElement(
            new { rules = rules }, TypedRuleSerializerOptions);
        return IsAllowed(element, features, Environment.OSVersion.Version.ToString());
    }

    private static readonly System.Text.Json.JsonSerializerOptions TypedRuleSerializerOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// 测试接缝：允许传入自定义的系统版本号（默认是 <see cref="Environment.OSVersion"/> 的数字版本）。
    /// </summary>
    internal static bool IsAllowed(JsonElement item, IReadOnlyDictionary<string, bool> features, string? osVersion)
    {
        if (!item.TryGetProperty("rules", out JsonElement rules) ||
            rules.ValueKind != JsonValueKind.Array ||
            rules.GetArrayLength() == 0)
        {
            return true;
        }

        bool allowed = false;
        foreach (JsonElement rule in rules.EnumerateArray())
        {
            if (!RuleMatches(rule, features, osVersion))
            {
                continue;
            }

            allowed = string.Equals(VersionLoader.TryGetString(rule, "action"), "allow",
                StringComparison.Ordinal);
        }

        return allowed;
    }

    private static bool RuleMatches(JsonElement rule, IReadOnlyDictionary<string, bool> features,
        string? currentOsVersion)
    {
        if (rule.TryGetProperty("os", out JsonElement os) && os.ValueKind == JsonValueKind.Object)
        {
            string? osName = VersionLoader.TryGetString(os, "name");
            if (!string.IsNullOrEmpty(osName))
            {
                if (TryParseCombinedOsName(osName, out string combinedOs, out string combinedArch))
                {
                    // 部分整合包直接写 { "name": "win-x86" }（HMCL OSRestriction 同款兼容）：
                    // 拆成 OS + 架构两个条件同时判断。
                    if (!OsNameMatches(combinedOs) || !MatchesArchitectureName(combinedArch))
                    {
                        return false;
                    }
                }
                else if (!OsNameMatches(osName))
                {
                    return false;
                }
            }

            string? osArch = VersionLoader.TryGetString(os, "arch");
            if (!string.IsNullOrEmpty(osArch) && !MatchesArchitecture(osArch))
            {
                return false;
            }

            string? osVersion = VersionLoader.TryGetString(os, "version");
            if (!string.IsNullOrEmpty(osVersion) && !MatchesOsVersion(osVersion, currentOsVersion))
            {
                return false;
            }
        }

        if (!rule.TryGetProperty("features", out JsonElement required) ||
            required.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        foreach (JsonProperty feature in required.EnumerateObject())
        {
            bool expected = feature.Value.ValueKind == JsonValueKind.True;
            bool actual = features.TryGetValue(feature.Name, out bool value) && value;
            if (actual != expected)
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesOsVersion(string pattern, string? currentVersion)
    {
        try
        {
            // os.version 来自外部 version JSON，是任意正则：必须带超时防病态回溯卡死规则评估。
            // 与官方启动器一致，用纯数字版本号（如 10.0.19045.0）并按正则「查找」语义匹配。
            // 真实 Mojang 清单（1.13–1.19.4，以及 HMCL Arguments.DEFAULT_JVM_ARGUMENTS）用
            // "^10\\." 表示 Windows 10+；而真实版本号是 "10.0.19045.0"（Windows 11 也是 10.0.x），
            // 整串匹配永远不命中，会让 -Dos.name=Windows 10 / -Dos.version=10.0 在 1.13–1.19.4 上丢失。
            // 前置 ^ 仍然锚定开头，所以只匹配前缀（10.0.x）；不带锚点的模式按正则常规做子串查找。
            return Regex.IsMatch(currentVersion ?? string.Empty, pattern,
                RegexOptions.None, TimeSpan.FromMilliseconds(200));
        }
        catch (Exception e) when (e is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool MatchesArchitecture(string expected)
        => MatchesArchitectureName(expected, CurrentArchitectureNames());

    internal static bool MatchesArchitecture(string expected, string currentArch)
        => MatchesArchitectureName(expected, [currentArch]);

    /// <summary>
    /// os.arch 在 HMCL 里是整串正则（对当前架构的 checkedName 做 Matcher.matches()）；
    /// 这里对当前架构的常见别名逐个整串匹配，既支持 "x86|x86_64" 这类写法，也保留 x64/amd64、arm64/aarch64 别名。
    /// </summary>
    private static bool MatchesArchitectureName(string expected, IReadOnlyList<string>? candidates = null)
    {
        candidates ??= CurrentArchitectureNames();
        if (candidates.Count == 0)
        {
            return false;
        }

        string fullPattern;
        try
        {
            fullPattern = FullMatchPattern(expected);
        }
        catch (ArgumentException)
        {
            return false;
        }

        foreach (string candidate in candidates)
        {
            try
            {
                if (Regex.IsMatch(candidate, fullPattern, RegexOptions.None, TimeSpan.FromMilliseconds(200)))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        return false;
    }

    private static string[] CurrentArchitectureNames() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X86 => ["x86", "i386", "i686", "x86_32"],
        Architecture.X64 => ["x86_64", "x64", "amd64", "x86-64"],
        Architecture.Arm => ["arm", "arm32"],
        Architecture.Arm64 => ["arm64", "aarch64"],
        var other => [other.ToString().ToLowerInvariant()],
    };

    private static string FullMatchPattern(string pattern) => @"\A(?:" + pattern + @")\z";

    /// <summary>与 HMCL OperatingSystem.parseOSName 对齐的别名归一化（mac/darwin/osx、win、linux/unix/sunos）。</summary>
    private static bool TryNormalizeOsName(string name, out string normalized)
    {
        string value = name.Trim().ToLowerInvariant();
        if (value.Length == 0)
        {
            normalized = string.Empty;
            return false;
        }

        if (value.Contains("mac", StringComparison.Ordinal) || value.Contains("darwin", StringComparison.Ordinal) ||
            value.Contains("osx", StringComparison.Ordinal))
        {
            normalized = "osx";
            return true;
        }

        if (value.Contains("win", StringComparison.Ordinal))
        {
            normalized = "windows";
            return true;
        }

        if (value.Contains("solaris", StringComparison.Ordinal) || value.Contains("linux", StringComparison.Ordinal) ||
            value.Contains("unix", StringComparison.Ordinal) || value.Contains("sunos", StringComparison.Ordinal))
        {
            normalized = "linux";
            return true;
        }

        if (value == "freebsd")
        {
            normalized = "freebsd";
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    private static bool OsNameMatches(string expected)
    {
        if (TryNormalizeOsName(expected, out string normalized))
        {
            return string.Equals(normalized, OperatingSystemName, StringComparison.Ordinal);
        }

        // 未知名字沿用精确比较：不把无法识别的系统名当成“无限制”。
        return string.Equals(expected, OperatingSystemName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseCombinedOsName(string name, out string os, out string arch)
    {
        os = string.Empty;
        arch = string.Empty;
        // 只按第一个 '-' 切分：架构名本身可能带连字符（x86-64 / x86-32 / risc-v），
        // 用 Split('-', 3) 会把它们误判成不认识的 OS 名，退化成只校验 OS、静默放行错误架构。
        string trimmed = name.Trim();
        int dash = trimmed.IndexOf('-');
        if (dash <= 0 || dash >= trimmed.Length - 1)
        {
            return false;
        }

        if (!TryNormalizeOsName(trimmed[..dash], out os))
        {
            os = string.Empty;
            return false;
        }

        arch = trimmed[(dash + 1)..].Trim();
        if (arch.Length == 0 || !IsKnownArchName(arch))
        {
            os = string.Empty;
            arch = string.Empty;
            return false;
        }

        return true;
    }

    private static bool IsKnownArchName(string arch)
    {
        string value = arch.Trim().ToLowerInvariant();
        return value is "x8664" or "x86-64" or "x86_64" or "amd64" or "ia32e" or "em64t" or "x64" or "intel64"
            or "x8632" or "x86-32" or "x86_32" or "x86" or "i86pc" or "i386" or "i486" or "i586" or "i686"
            or "ia32" or "x32" or "arm64" or "aarch64" or "arm" or "arm32"
            or "mips64" or "mips64el" or "mips" or "mips32" or "mipsel" or "mips32el"
            or "riscv" or "risc-v" or "riscv64" or "ia64" or "ia64w" or "itanium64" or "ia64n"
            or "sparcv9" or "sparc64" or "sparc" or "sparc32" or "ppc64" or "powerpc64"
            or "ppc64le" or "powerpc64le" or "ppc" or "ppc32" or "powerpc" or "powerpc32"
            or "ppcle" or "ppc32le" or "powerpcle" or "powerpc32le" or "s390" or "s390x"
            or "loongarch32" or "loongarch64" or "loongarch64_ow";
    }
}
