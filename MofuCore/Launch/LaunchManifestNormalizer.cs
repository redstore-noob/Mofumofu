using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MofuCore.Launch;

/// <summary>
/// 启动前的版本清单规范化（对齐 HMCL <c>LaunchManifestNormalizer.repairForLaunch</c>）：
/// <list type="bullet">
/// <item>同一 group:artifact:classifier:extension:是否 native 的库按最高版本去重（同版本保留元数据更完整的），
/// 并在新坐标已激活时淘汰旧坐标：LWJGL 2 → LWJGL 3、icu4j-core-mojang → icu4j、
/// jna platform → jna-platform、oshi-project:oshi-core → com.github.oshi:*；</item>
/// <item>Repair LaunchWrapper tweakClass：Forge 覆盖参数列表后补回 FMLTweaker / LiteLoaderTweaker /
/// OptiFineTweaker ↔ OptiFineForgeTweaker；OptiFine + ModLauncher 升主类并追加 transformer candidates；</item>
/// <item>BootstrapLauncher 0.1.17+ 的 ignoreList 追加 <c>${primary_jar_name}</c>；</item>
/// <item>LegacyFabric 与 asm-all 冲突时移除 asm-all；</item>
/// <item>移除早期 log4j-patch 库条目（现在由内嵌 log4j2 配置接管）。</item>
/// </list>
/// 输入 profile 不被修改；返回新的 profile（未发生变化时原样返回）。
/// </summary>
public static class LaunchManifestNormalizer
{
    public const string LaunchWrapperMain = "net.minecraft.launchwrapper.Launch";

    public const string ModLauncherMain = "cpw.mods.modlauncher.Launcher";

    public const string BootstrapLauncherMain = "cpw.mods.bootstraplauncher.BootstrapLauncher";

    public const string ForgeBootstrapMain = "net.minecraftforge.bootstrap.ForgeBootstrap";

    public const string NeoForgeBootstrapMain = "net.neoforged.fml.startup.Client";

    private static readonly string[] ForgeTweakers =
    [
        "net.minecraftforge.legacy._1_5_2.LibraryFixerTweaker",
        "cpw.mods.fml.common.launcher.FMLTweaker",
        "net.minecraftforge.fml.common.launcher.FMLTweaker",
    ];

    private static readonly string[] OptiFineTweakers =
    [
        "optifine.OptiFineTweaker",
        "optifine.OptiFineForgeTweaker",
    ];

    private const string LiteLoaderTweaker = "com.mumfrey.liteloader.launch.LiteLoaderTweaker";

    private const string TransformerDiscoveryGroup = "org.jackhuang.hmcl";

    private const string TransformerDiscoveryArtifact = "transformer-discovery-service";

    private const string TransformerDiscoveryVersion = "1.0";

    private const string OshiSplitVersion = "6.12.0";

    /// <summary>
    /// 对合并后的启动档案做库去重、旧坐标淘汰与 tweaker 修复。
    /// 对无法识别主类/已部分解析的档案只做库去重与 log4j-patch 清理，避免误伤。
    /// </summary>
    public static LaunchProfile RepairForLaunch(
        LaunchProfile profile,
        IReadOnlyDictionary<string, bool>? features = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // HMCL 在去重前先分析组件（库里的加载器标记不会被去重删除，提前分析更贴近原实现）。
        ComponentAnalysis analyzer = Analyze(profile.Libraries);
        LaunchProfile repaired = NormalizeLibraries(profile, features);

        string mainClass = profile.MainClass;
        if (string.Equals(mainClass, LaunchWrapperMain, StringComparison.Ordinal))
        {
            repaired = RepairLaunchWrapper(repaired, analyzer, out bool promotedToModLauncher);
            if (promotedToModLauncher)
            {
                repaired = RepairModLauncher(repaired, analyzer);
            }
        }
        else if (string.Equals(mainClass, ModLauncherMain, StringComparison.Ordinal))
        {
            repaired = RepairModLauncher(repaired, analyzer);
        }
        else if (string.Equals(mainClass, BootstrapLauncherMain, StringComparison.Ordinal))
        {
            repaired = RepairBootstrapLauncher(repaired, analyzer);
        }

        if (analyzer.HasLegacyFabric)
        {
            repaired = RemoveDuplicateAsm(repaired);
        }

        return RemoveLegacyLog4jPatch(repaired);
    }

    /// <summary>
    /// 库去重与旧坐标淘汰（HMCL <c>uniqueLibraries</c>）。
    /// 不适用于当前环境的库原样保留；同 key 的库保留最高版本（同版本取元数据更完整的），
    /// 位置固定在首次出现处；最后淘汰已被激活新坐标取代的旧坐标。
    /// </summary>
    public static LaunchProfile NormalizeLibraries(
        LaunchProfile profile,
        IReadOnlyDictionary<string, bool>? features = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        IReadOnlyList<JsonElement> original = profile.Libraries;
        if (original.Count <= 1)
        {
            return profile;
        }

        features ??= MinecraftRuleEvaluator.CreateDefaultFeatures(false);
        string osName = MinecraftRuleEvaluator.OperatingSystemName;
        string arch = Environment.Is64BitProcess ? "64" : "32";

        List<JsonElement> libraries = new(original.Count);
        Dictionary<LibraryKey, ActiveLibrary> activeByKey = new();
        bool modified = false;

        foreach (JsonElement library in original)
        {
            if (!MinecraftRuleEvaluator.IsAllowed(library, features) ||
                !LibraryRef.TryParse(library, osName, arch, out LibraryRef reference))
            {
                // 规则不匹配当前环境的库保持原位（它们本来就不会进入 classpath）。
                libraries.Add(library);
                continue;
            }

            LibraryKey key = reference.Key;
            // 必须保留完整版本串：VersionTokens.Compare(string, string) 会按 Maven 语义比较限定符，
            // 只取数字段会让 2.0-alpha 与 2.0 比较相等，导致正式版被预发布版顶掉。
            string version = reference.Version ?? string.Empty;
            if (!activeByKey.TryGetValue(key, out ActiveLibrary? existing))
            {
                activeByKey[key] = new ActiveLibrary(libraries.Count, version);
                libraries.Add(library);
                continue;
            }

            modified = true;
            int comparison = VersionTokens.Compare(version, existing.Version);
            if (comparison > 0 ||
                (comparison == 0 && MetadataScore(library) > MetadataScore(libraries[existing.Index])))
            {
                libraries[existing.Index] = library;
                activeByKey[key] = new ActiveLibrary(existing.Index, version);
            }
        }

        HashSet<int>? removed = null;
        foreach ((LibraryKey key, ActiveLibrary active) in activeByKey)
        {
            if (IsSuperseded(key, active.Version, activeByKey))
            {
                removed ??= [];
                removed.Add(active.Index);
                modified = true;
            }
        }

        if (!modified)
        {
            return profile;
        }

        List<JsonElement> result = removed is null
            ? libraries
            : libraries.Where((_, index) => !removed.Contains(index)).ToList();
        return With(profile, libraries: result);
    }

    // ------------------------------------------------------------ 组件分析

    private sealed class ComponentAnalysis
    {
        public bool Forge { get; init; }

        public bool NeoForge { get; init; }

        public bool LiteLoader { get; init; }

        public bool OptiFine { get; init; }

        public bool LegacyFabric { get; init; }

        public bool HasLegacyFabric => LegacyFabric;

        public string? BootstrapVersion { get; init; }
    }

    private static ComponentAnalysis Analyze(IReadOnlyList<JsonElement> libraries)
    {
        bool hasNeoForge = libraries.Any(library => ReferenceIs(library, "net.neoforged.fancymodloader", "core", "loader"));
        bool hasLegacyFabricMarker = libraries.Any(library =>
            ReferenceIsLibrary(library) && string.Equals(ReferenceOf(library).GroupId, "net.legacyfabric", StringComparison.Ordinal));
        bool forge = !hasNeoForge && libraries.Any(library =>
            ReferenceIsLibrary(library) &&
            string.Equals(ReferenceOf(library).GroupId, "net.minecraftforge", StringComparison.Ordinal) &&
            ReferenceOf(library).ArtifactId is "forge" or "fmlloader" or "minecraftforge");
        bool neoForge = libraries.Any(library =>
            ReferenceIs(library, "net.neoforged.fancymodloader", "core", "loader"));
        bool liteLoader = libraries.Any(library => ReferenceIs(library, "com.mumfrey", "liteloader"));
        bool optiFine = libraries.Any(library =>
            ReferenceIsLibrary(library) &&
            ReferenceOf(library).GroupId is "net.optifine" or "optifine" &&
            !ReferenceOf(library).ArtifactId.Contains("launchwrapper", StringComparison.Ordinal));
        bool legacyFabric = libraries.Any(library => ReferenceIs(library, "net.fabricmc", "fabric-loader")) &&
                            hasLegacyFabricMarker;
        string? bootstrapVersion = null;
        foreach (JsonElement library in libraries)
        {
            if (ReferenceIsLibrary(library) &&
                string.Equals(ReferenceOf(library).GroupId, "cpw.mods", StringComparison.Ordinal) &&
                string.Equals(ReferenceOf(library).ArtifactId, "bootstraplauncher", StringComparison.Ordinal))
            {
                bootstrapVersion = ReferenceOf(library).Version;
                break;
            }
        }

        return new ComponentAnalysis
        {
            Forge = forge,
            NeoForge = neoForge,
            LiteLoader = liteLoader,
            OptiFine = optiFine,
            LegacyFabric = legacyFabric,
            BootstrapVersion = bootstrapVersion,
        };
    }

    private static bool ReferenceIs(JsonElement library, string groupId, params string[] artifactIds)
    {
        if (!ReferenceIsLibrary(library))
        {
            return false;
        }

        LibraryRef reference = ReferenceOf(library);
        return string.Equals(reference.GroupId, groupId, StringComparison.Ordinal) &&
               artifactIds.Contains(reference.ArtifactId, StringComparer.Ordinal);
    }

    private static string? ReferenceName(JsonElement library)
        => VersionLoader.TryGetString(library, "name");

    private static bool ReferenceIsLibrary(JsonElement library)
    {
        string? name = ReferenceName(library);
        return !string.IsNullOrWhiteSpace(name) && name.Split(':').Length >= 3;
    }

    private static LibraryRef ReferenceOf(JsonElement library)
        => LibraryRef.TryParse(library, MinecraftRuleEvaluator.OperatingSystemName,
            Environment.Is64BitProcess ? "64" : "32", out LibraryRef reference)
            ? reference
            : new LibraryRef(string.Empty, string.Empty, string.Empty, null, "jar", false);

    // ------------------------------------------------------------ 旧坐标淘汰

    private static bool IsSuperseded(
        LibraryKey key,
        string version,
        Dictionary<LibraryKey, ActiveLibrary> activeByKey)
    {
        // LWJGL 3 取代整个 LWJGL 2 组（包括 platform natives）。
        if (string.Equals(key.GroupId, "org.lwjgl.lwjgl", StringComparison.Ordinal))
        {
            return HasActiveSuccessor(activeByKey, "org.lwjgl", "lwjgl", version, null);
        }

        if (!key.IsPlainJar)
        {
            return false;
        }

        switch (key.GroupId)
        {
            case "com.ibm.icu":
                return string.Equals(key.ArtifactId, "icu4j-core-mojang", StringComparison.Ordinal) &&
                       HasActiveSuccessor(activeByKey, "com.ibm.icu", "icu4j", version, null);
            case "net.java.dev.jna":
                return string.Equals(key.ArtifactId, "platform", StringComparison.Ordinal) &&
                       HasActiveSuccessor(activeByKey, "net.java.dev.jna", "jna-platform", version, null);
            case "oshi-project":
                return string.Equals(key.ArtifactId, "oshi-core", StringComparison.Ordinal) &&
                       (HasActiveSuccessor(activeByKey, "com.github.oshi", "oshi-common", version, null) ||
                        HasActiveSuccessor(activeByKey, "com.github.oshi", "oshi-core", version, OshiSplitVersion) ||
                        HasActiveSuccessor(activeByKey, "com.github.oshi", "oshi-core-java11", version, OshiSplitVersion) ||
                        HasActiveSuccessor(activeByKey, "com.github.oshi", "oshi-core-java25", version, OshiSplitVersion));
            default:
                return false;
        }
    }

    private static bool HasActiveSuccessor(
        Dictionary<LibraryKey, ActiveLibrary> activeByKey,
        string groupId,
        string artifactId,
        string minVersion,
        string? maxExclusiveVersion)
    {
        if (!activeByKey.TryGetValue(LibraryKey.PlainJar(groupId, artifactId), out ActiveLibrary? successor))
        {
            return false;
        }

        return VersionTokens.Compare(successor.Version, minVersion) >= 0 &&
               (maxExclusiveVersion is null || VersionTokens.Compare(successor.Version, maxExclusiveVersion) < 0);
    }

    // ------------------------------------------------------------ 元数据丰富度

    private static int MetadataScore(JsonElement library)
    {
        int score = 0;
        if (library.TryGetProperty("downloads", out JsonElement downloads) &&
            downloads.ValueKind == JsonValueKind.Object &&
            downloads.TryGetProperty("artifact", out JsonElement artifact) &&
            artifact.ValueKind == JsonValueKind.Object)
        {
            score += 1;
            if (!string.IsNullOrWhiteSpace(VersionLoader.TryGetString(artifact, "sha1")))
            {
                score += 8;
            }

            if (!string.IsNullOrWhiteSpace(VersionLoader.TryGetString(artifact, "url")))
            {
                score += 4;
            }

            if (artifact.TryGetProperty("size", out JsonElement size) &&
                size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out long bytes) && bytes > 0)
            {
                score += 2;
            }

            if (!string.IsNullOrWhiteSpace(VersionLoader.TryGetString(artifact, "path")))
            {
                score += 1;
            }
        }

        if (!string.IsNullOrWhiteSpace(VersionLoader.TryGetString(library, "url")))
        {
            score += 2;
        }

        if (library.TryGetProperty("checksums", out JsonElement checksums) &&
            checksums.ValueKind == JsonValueKind.Object && checksums.EnumerateObject().Any())
        {
            score += 2;
        }

        if (library.TryGetProperty("extract", out JsonElement extract) && extract.ValueKind == JsonValueKind.Object)
        {
            score += 1;
        }

        if (!string.IsNullOrWhiteSpace(VersionLoader.TryGetString(library, "filename")))
        {
            score += 1;
        }

        if (!string.IsNullOrWhiteSpace(VersionLoader.TryGetString(library, "hint")))
        {
            score += 1;
        }

        return score;
    }

    // ------------------------------------------------------------ LaunchWrapper tweaker 修复

    private static LaunchProfile RepairLaunchWrapper(
        LaunchProfile profile,
        ComponentAnalysis analyzer,
        out bool promotedToModLauncher)
    {
        bool reorderTweakClass = true;
        bool hasForgeModLauncher = string.Equals(profile.MainClass, ModLauncherMain, StringComparison.Ordinal);
        MutableLaunchArguments builder = new(profile);
        bool promote = false;

        // Forge 覆盖参数列表后补回 LiteLoader tweaker（除非使用 ModLauncher）。
        if (analyzer.LiteLoader && !hasForgeModLauncher)
        {
            builder.ReplaceTweakClass(LiteLoaderTweaker, LiteLoaderTweaker, !reorderTweakClass, reorderTweakClass);
        }
        else
        {
            builder.RemoveTweakClass(LiteLoaderTweaker);
        }

        if (analyzer.OptiFine)
        {
            if (!analyzer.LiteLoader && !analyzer.Forge)
            {
                // 独立 OptiFine 使用普通 OptiFineTweaker。
                if (builder.HasTweakClass(OptiFineTweakers[1]))
                {
                    builder.ReplaceTweakClass(OptiFineTweakers[1], OptiFineTweakers[0], !reorderTweakClass, reorderTweakClass);
                }
            }
            else if (hasForgeModLauncher)
            {
                // ModLauncher 优先于 LaunchWrapper：切主类并移除所有 LaunchWrapper tweaker。
                promote = true;
                foreach (string optiFineTweaker in OptiFineTweakers)
                {
                    builder.RemoveTweakClass(optiFineTweaker);
                }
            }
            else if (builder.HasTweakClass(OptiFineTweakers[0]))
            {
                // 与 Forge 或 LiteLoader 同用时必须换成 OptiFineForgeTweaker。
                builder.ReplaceTweakClass(OptiFineTweakers[0], OptiFineTweakers[1], !reorderTweakClass, reorderTweakClass);
            }
        }
        else
        {
            foreach (string optiFineTweaker in OptiFineTweakers)
            {
                builder.RemoveTweakClass(optiFineTweaker);
            }
        }

        bool hasForge = analyzer.Forge;
        foreach (string forgeTweaker in ForgeTweakers)
        {
            if (!hasForge)
            {
                builder.RemoveTweakClass(forgeTweaker);
            }
            else if (!hasForgeModLauncher && builder.HasTweakClass(forgeTweaker))
            {
                builder.ReplaceTweakClass(forgeTweaker, forgeTweaker, !reorderTweakClass, reorderTweakClass);
            }
        }

        promotedToModLauncher = promote;
        LaunchProfile repaired = builder.Build();
        return promote ? With(repaired, mainClass: ModLauncherMain) : repaired;
    }

    /// <summary>
    /// Forge + OptiFine 运行在 ModLauncher 上：追加 transformer candidate 与 discovery service。
    /// 与 HMCL 一致，无论 libraries 中是否已有 jar，都加入 discovery service 库坐标；
    /// 启动前由 <see cref="LaunchTransformerDiscoveryService"/> 从内嵌资源写出，供 LibraryResolver 加入 classpath。
    /// <c>-Dhmcl.transformer.candidates</c> 始终追加。
    /// </summary>
    private static LaunchProfile RepairModLauncher(LaunchProfile profile, ComponentAnalysis analyzer)
    {
        if (!analyzer.Forge || !analyzer.OptiFine)
        {
            return profile;
        }

        string? optiFineName = null;
        string? optiFinePath = null;
        foreach (JsonElement library in profile.Libraries)
        {
            if (ReferenceIsLibrary(library) && string.Equals(ReferenceOf(library).GroupId, "optifine", StringComparison.Ordinal) &&
                string.Equals(ReferenceOf(library).ArtifactId, "OptiFine", StringComparison.Ordinal))
            {
                optiFineName = ReferenceName(library);
                optiFinePath = ResolveLibraryPath(library, ReferenceOf(library));
                break;
            }
        }

        if (optiFineName is null || optiFinePath is null)
        {
            return profile;
        }

        string candidateArgument = "-Dhmcl.transformer.candidates=${library_directory}/" + optiFinePath;
        bool serviceExists = profile.Libraries.Any(library =>
            ReferenceIs(library, TransformerDiscoveryGroup, TransformerDiscoveryArtifact));
        List<JsonElement> jvm = profile.JvmArguments.ToList();
        bool hasArgument = jvm.Any(element =>
            element.ValueKind == JsonValueKind.String &&
            string.Equals(element.GetString(), candidateArgument, StringComparison.Ordinal));
        bool changed = false;
        if (!hasArgument)
        {
            jvm.Add(JsonSerializer.SerializeToElement(candidateArgument));
            changed = true;
        }

        List<JsonElement> libraries = profile.Libraries.ToList();
        if (!serviceExists)
        {
            libraries.Add(JsonSerializer.SerializeToElement(new Dictionary<string, object>
            {
                ["name"] = $"{TransformerDiscoveryGroup}:{TransformerDiscoveryArtifact}:{TransformerDiscoveryVersion}",
            }));
            changed = true;
        }

        if (!changed)
        {
            return profile;
        }

        return With(profile, jvmArguments: jvm, libraries: libraries);
    }

    // ------------------------------------------------------------ BootstrapLauncher ignoreList

    /// <summary>
    /// 旧版 BootstrapLauncher（&lt; 0.1.17）把 ignoreList 当子串匹配类路径。Forge/NeoForge 清单仍保留原始短词，
    /// 启动参数装配完成后必须用实际类路径文件改写，避免游戏目录名碰巧含 asm 等字样时误忽略库。
    /// </summary>
    internal static string? GetLegacyBootstrapVersion(string? mainClass, IReadOnlyList<JsonElement> libraries)
    {
        if (!string.Equals(mainClass?.Trim(), BootstrapLauncherMain, StringComparison.Ordinal))
        {
            return null;
        }

        ComponentAnalysis analysis = Analyze(libraries);
        return (analysis.Forge || analysis.NeoForge) && analysis.BootstrapVersion is { } version &&
               VersionTokens.Compare(version, "0.1.17") < 0
            ? version
            : null;
    }

    private static LaunchProfile RepairBootstrapLauncher(LaunchProfile profile, ComponentAnalysis analyzer)
    {
        if (!analyzer.Forge && !analyzer.NeoForge)
        {
            return profile;
        }

        if (analyzer.BootstrapVersion is null ||
            VersionTokens.Compare(analyzer.BootstrapVersion, "0.1.17") < 0)
        {
            return profile;
        }

        List<JsonElement> jvm = profile.JvmArguments.ToList();
        bool changed = false;
        for (int index = 0; index < jvm.Count; index++)
        {
            if (jvm[index].ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string value = jvm[index].GetString() ?? string.Empty;
            if (!value.StartsWith("-DignoreList=", StringComparison.Ordinal))
            {
                continue;
            }

            string existing = value["-DignoreList=".Length..];
            bool contains = existing.Split(',').Any(part => string.Equals(part, "${primary_jar_name}", StringComparison.Ordinal));
            if (!contains)
            {
                jvm[index] = JsonSerializer.SerializeToElement(value + ",${primary_jar_name}");
                changed = true;
            }
        }

        return changed ? With(profile, jvmArguments: jvm) : profile;
    }

    // ------------------------------------------------------------ LegacyFabric asm 冲突

    private static LaunchProfile RemoveDuplicateAsm(LaunchProfile profile)
    {
        bool hasAsm = profile.Libraries.Any(library => ReferenceIs(library, "org.ow2.asm", "asm"));
        if (!hasAsm)
        {
            return profile;
        }

        List<JsonElement> filtered = profile.Libraries
            .Where(library => !ReferenceIs(library, "org.ow2.asm", "asm-all"))
            .ToList();
        return filtered.Count == profile.Libraries.Count ? profile : With(profile, libraries: filtered);
    }

    // ------------------------------------------------------------ 旧 log4j-patch 条目

    /// <summary>
    /// 清理早期 HMCL 注入的 <c>org.glavo:log4j-patch*</c> 库条目。HMCL 只检查首个库且限 1.0 版本；
    /// 这里按任务要求过滤任意位置的 log4j-patch*，避免遗留 patch 代理与内嵌配置叠加。
    /// </summary>
    private static LaunchProfile RemoveLegacyLog4jPatch(LaunchProfile profile)
    {
        if (profile.Libraries.Count == 0)
        {
            return profile;
        }

        List<JsonElement> filtered = profile.Libraries
            .Where(library => !(ReferenceIsLibrary(library) &&
                                string.Equals(ReferenceOf(library).GroupId, "org.glavo", StringComparison.Ordinal) &&
                                ReferenceOf(library).ArtifactId.StartsWith("log4j-patch", StringComparison.Ordinal)))
            .ToList();
        return filtered.Count == profile.Libraries.Count ? profile : With(profile, libraries: filtered);
    }

    // ------------------------------------------------------------ 路径与复制

    private static string? ResolveLibraryPath(JsonElement library, LibraryRef reference)
    {
        if (library.TryGetProperty("downloads", out JsonElement downloads) &&
            downloads.ValueKind == JsonValueKind.Object &&
            downloads.TryGetProperty("artifact", out JsonElement artifact) &&
            artifact.ValueKind == JsonValueKind.Object &&
            VersionLoader.TryGetString(artifact, "path") is { Length: > 0 } path)
        {
            return path.Replace('\\', '/');
        }

        string classifier = reference.Classifier is { Length: > 0 } c ? "-" + c : string.Empty;
        return $"{reference.GroupId.Replace('.', '/')}/{reference.ArtifactId}/{reference.Version}/{reference.ArtifactId}-{reference.Version}{classifier}.{reference.Extension}";
    }

    /// <summary>浅复制 profile 并替换指定字段（输入对象保持不变）。</summary>
    private static LaunchProfile With(
        LaunchProfile source,
        string? mainClass = null,
        IReadOnlyList<JsonElement>? libraries = null,
        IReadOnlyList<JsonElement>? jvmArguments = null,
        IReadOnlyList<JsonElement>? gameArguments = null,
        string? legacyGameArguments = null)
    {
        return new LaunchProfile
        {
            Id = source.Id,
            SourceId = source.SourceId,
            InheritsFrom = source.InheritsFrom,
            ClientVersion = source.ClientVersion,
            MainClass = mainClass ?? source.MainClass,
            ClientJarVersionId = source.ClientJarVersionId,
            AssetsId = source.AssetsId,
            LoggingArgument = source.LoggingArgument,
            LoggingFileId = source.LoggingFileId,
            VersionType = source.VersionType,
            RequiredJavaMajorVersion = source.RequiredJavaMajorVersion,
            LegacyGameArguments = legacyGameArguments ?? source.LegacyGameArguments,
            JvmArguments = jvmArguments ?? source.JvmArguments,
            GameArguments = gameArguments ?? source.GameArguments,
            Libraries = libraries ?? source.Libraries,
            MinecraftDirectory = source.MinecraftDirectory,
            IsPartial = source.IsPartial,
        };
    }

    // ------------------------------------------------------------ 坐标解析

    internal readonly record struct LibraryKey(string GroupId, string ArtifactId, string Classifier, string Extension, bool IsNative)
    {
        public bool IsPlainJar => Classifier.Length == 0 &&
                                  string.Equals(Extension, "jar", StringComparison.Ordinal) &&
                                  !IsNative;

        public static LibraryKey PlainJar(string groupId, string artifactId)
            => new(groupId, artifactId, string.Empty, "jar", false);
    }

    internal readonly record struct LibraryRef(
        string GroupId,
        string ArtifactId,
        string Version,
        string? Classifier,
        string Extension,
        bool IsNative)
    {
        public LibraryKey Key => new(GroupId, ArtifactId, Classifier ?? string.Empty, Extension, IsNative);

        /// <summary>
        /// 解析 <c>group:artifact:version[:classifier][@extension]</c>，classifier 缺省时取当前系统
        /// <c>natives</c> 映射展开 ${arch} 后的值（LWJGL2 等旧库的 native 键）。
        /// </summary>
        public static bool TryParse(JsonElement library, string osName, string arch, out LibraryRef reference)
        {
            reference = default;
            string? name = VersionLoader.TryGetString(library, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            string coordinate = name.Trim();
            string? explicitExtension = null;
            int at = coordinate.LastIndexOf('@');
            if (at > 0 && at < coordinate.Length - 1)
            {
                explicitExtension = coordinate[(at + 1)..];
                coordinate = coordinate[..at];
            }

            string[] parts = coordinate.Split(':');
            if (parts.Length < 3 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            {
                return false;
            }

            string groupId = parts[0];
            string artifactId = parts[1];
            string version = parts[2];
            string? classifier = parts.Length > 3 && parts[3].Length > 0 ? parts[3] : null;

            string? nativeClassifier = null;
            if (library.TryGetProperty("natives", out JsonElement natives) && natives.ValueKind == JsonValueKind.Object)
            {
                if (natives.TryGetProperty(osName, out JsonElement nativeEntry) && nativeEntry.ValueKind == JsonValueKind.String)
                {
                    nativeClassifier = (nativeEntry.GetString() ?? string.Empty)
                        .Replace("${arch}", arch, StringComparison.Ordinal);
                }
                else if (natives.TryGetProperty("windows", out _) || natives.TryGetProperty("linux", out _) ||
                         natives.TryGetProperty("osx", out _))
                {
                    // 有 natives 映射但当前系统没有条目：库仍算 native（不会作为普通 jar 参与 classpath），
                    // classifier 用 "native" 占位，至少能按版本去重。
                    nativeClassifier = "native";
                }
            }

            bool isNative = nativeClassifier is not null;
            classifier ??= nativeClassifier;

            string extension = explicitExtension ?? InferExtension(library, classifier, isNative) ?? "jar";
            reference = new LibraryRef(groupId, artifactId, version, classifier, extension, isNative);
            return true;
        }

        private static string? InferExtension(JsonElement library, string? classifier, bool isNative)
        {
            if (!library.TryGetProperty("downloads", out JsonElement downloads) || downloads.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? path = null;
            if (!isNative && downloads.TryGetProperty("artifact", out JsonElement artifact) &&
                artifact.ValueKind == JsonValueKind.Object)
            {
                path = VersionLoader.TryGetString(artifact, "path");
            }
            else if (downloads.TryGetProperty("classifiers", out JsonElement classifiers) &&
                     classifiers.ValueKind == JsonValueKind.Object)
            {
                string? wanted = classifier;
                foreach (JsonProperty property in classifiers.EnumerateObject())
                {
                    if (wanted is null || string.Equals(property.Name, wanted, StringComparison.Ordinal) ||
                        property.Name.EndsWith("-" + wanted, StringComparison.Ordinal))
                    {
                        if (property.Value.ValueKind == JsonValueKind.Object)
                        {
                            path = VersionLoader.TryGetString(property.Value, "path");
                            if (!string.IsNullOrWhiteSpace(path))
                            {
                                break;
                            }
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            string extension = Path.GetExtension(path);
            return extension.Length > 1 ? extension[1..] : null;
        }
    }

    private sealed record ActiveLibrary(int Index, string Version);

    // ------------------------------------------------------------ 版本比较（Maven 风格）

    /// <summary>
    /// 简化版 Maven ComparableVersion（对齐 HMCL VersionNumber 的排序语义）：
    /// 数字段按数值比较；限定符 alpha &lt; beta &lt; milestone &lt; rc &lt; snapshot &lt; 未知 &lt; 正式 &lt; sp；
    /// 数字段优先于限定符（1.0.1 &gt; 1.0-alpha），缺失段按正式版处理。
    /// </summary>
    internal static class VersionTokens
    {
        private static readonly Dictionary<string, int> QualifierRanks = new(StringComparer.OrdinalIgnoreCase)
        {
            ["alpha"] = 0,
            ["a"] = 0,
            ["beta"] = 2,
            ["b"] = 2,
            ["milestone"] = 4,
            ["m"] = 4,
            ["rc"] = 6,
            ["cr"] = 6,
            ["snapshot"] = 8,
            ["ga"] = 10,
            ["final"] = 10,
            ["release"] = 10,
            ["sp"] = 12,
        };

        public static List<int> Parse(string? version)
        {
            // VersionTokens 只承载纯数字段的解析结果；非数字限定符在 Compare 时按字符串补充。
            List<int> tokens = new();
            if (string.IsNullOrWhiteSpace(version))
            {
                return tokens;
            }

            foreach (string token in Tokenize(version))
            {
                if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
                {
                    tokens.Add(number);
                }
            }

            return tokens;
        }

        public static int Compare(IReadOnlyList<int> left, IReadOnlyList<int> right)
        {
            int count = Math.Max(left.Count, right.Count);
            for (int index = 0; index < count; index++)
            {
                int a = index < left.Count ? left[index] : 0;
                int b = index < right.Count ? right[index] : 0;
                if (a != b)
                {
                    return a < b ? -1 : 1;
                }
            }

            return 0;
        }

        public static int Compare(string? left, string? right)
        {
            List<string> a = Tokenize(left);
            List<string> b = Tokenize(right);
            int count = Math.Max(a.Count, b.Count);
            for (int index = 0; index < count; index++)
            {
                string? x = index < a.Count ? a[index] : null;
                string? y = index < b.Count ? b[index] : null;
                int comparison = CompareToken(x, y);
                if (comparison != 0)
                {
                    return comparison;
                }
            }

            return 0;
        }

        private static int CompareToken(string? left, string? right)
        {
            if (left is null && right is null)
            {
                return 0;
            }

            // 缺失段按 0 处理：1.0 == 1.0.0（Maven ComparableVersion 语义，HMCL 同款）。
            string? normalizedLeft = left ?? (right is not null && IsNumeric(right) ? "0" : null);
            string? normalizedRight = right ?? (left is not null && IsNumeric(left) ? "0" : null);
            bool leftNumeric = normalizedLeft is not null && IsNumeric(normalizedLeft);
            bool rightNumeric = normalizedRight is not null && IsNumeric(normalizedRight);
            if (leftNumeric && rightNumeric)
            {
                string a = normalizedLeft!.TrimStart('0');
                string b = normalizedRight!.TrimStart('0');
                if (a.Length != b.Length)
                {
                    return a.Length < b.Length ? -1 : 1;
                }

                return string.CompareOrdinal(a, b) switch
                {
                    < 0 => -1,
                    > 0 => 1,
                    _ => 0,
                };
            }

            // 数字段 > 限定符段（1.0-1 > 1.0-rc）。
            if (leftNumeric != rightNumeric)
            {
                return leftNumeric ? 1 : -1;
            }

            int leftRank = Rank(normalizedLeft);
            int rightRank = Rank(normalizedRight);
            if (leftRank != rightRank)
            {
                return leftRank < rightRank ? -1 : 1;
            }

            return string.Compare(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase) switch
            {
                < 0 => -1,
                > 0 => 1,
                _ => 0,
            };
        }

        private static int Rank(string? token)
        {
            if (token is null || token.Length == 0)
            {
                return 10;
            }

            return QualifierRanks.TryGetValue(token, out int rank) ? rank : 9;
        }

        private static bool IsNumeric(string token)
        {
            foreach (char character in token)
            {
                if (!char.IsDigit(character))
                {
                    return false;
                }
            }

            return token.Length > 0;
        }

        private static List<string> Tokenize(string? version)
        {
            List<string> tokens = new();
            if (string.IsNullOrWhiteSpace(version))
            {
                return tokens;
            }

            StringBuilder current = new();
            foreach (char character in version.Trim())
            {
                if (char.IsLetterOrDigit(character))
                {
                    current.Append(char.ToLowerInvariant(character));
                }
                else if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }

            if (current.Length > 0)
            {
                tokens.Add(current.ToString());
            }

            return tokens;
        }
    }

    // ------------------------------------------------------------ 可变参数文档（tweakClass 操作）

    /// <summary>
    /// 一次启动内对 game/jvm 参数的可变视图（HMCL <c>GameInstanceLibraryBuilder</c> 的精简实现）：
    /// 旧版档案操作 minecraftArguments 分词后的 token 列表（同时也会处理现代 arguments.game 中的纯字符串），
    /// 现代档案只操作 arguments.game 列表。带 rules 的对象参数视为条件参数，不参与 tweaker 移动。
    /// </summary>
    private sealed class MutableLaunchArguments
    {
        private readonly LaunchProfile _profile;
        private readonly List<string>? _legacyTokens;
        private readonly List<JsonElement> _game;
        private readonly bool _hasLegacy;
        private bool _legacyChanged;
        private bool _gameChanged;

        public MutableLaunchArguments(LaunchProfile profile)
        {
            _profile = profile;
            bool hasLegacy = !string.IsNullOrWhiteSpace(profile.LegacyGameArguments);
            _hasLegacy = hasLegacy;
            if (hasLegacy)
            {
                try
                {
                    _legacyTokens = CommandLineTokenizer.Split(profile.LegacyGameArguments);
                }
                catch (FormatException)
                {
                    _legacyTokens = null;
                }
            }

            _game = profile.GameArguments.ToList();
        }

        public bool HasTweakClass(string tweak)
        {
            if (_legacyTokens is not null)
            {
                for (int index = 0; index + 1 < _legacyTokens.Count; index++)
                {
                    if (_legacyTokens[index] == "--tweakClass" && _legacyTokens[index + 1] == tweak)
                    {
                        return true;
                    }
                }
            }

            for (int index = 0; index + 1 < _game.Count; index++)
            {
                if (IsString(_game[index], "--tweakClass") && IsString(_game[index + 1], tweak))
                {
                    return true;
                }
            }

            return false;
        }

        public void RemoveTweakClass(string tweak) => ReplaceTweakClass(tweak, null, inPlace: true, reserve: false);

        public void ReplaceTweakClass(string target, string? replacement, bool inPlace, bool reserve)
        {
            bool replaced = false;

            if (_legacyTokens is not null)
            {
                for (int index = 0; index + 1 < _legacyTokens.Count; index++)
                {
                    if (_legacyTokens[index] != "--tweakClass" || _legacyTokens[index + 1] != target)
                    {
                        continue;
                    }

                    if (!replaced && inPlace && replacement is not null)
                    {
                        _legacyTokens[index + 1] = replacement;
                        replaced = true;
                        _legacyChanged = true;
                    }
                    else
                    {
                        _legacyTokens.RemoveRange(index, 2);
                        _legacyChanged = true;
                        index--;
                    }
                }
            }

            for (int index = 0; index + 1 < _game.Count; index++)
            {
                if (!IsString(_game[index], "--tweakClass") || !IsString(_game[index + 1], target))
                {
                    continue;
                }

                if (!replaced && inPlace && replacement is not null)
                {
                    _game[index + 1] = JsonSerializer.SerializeToElement(replacement);
                    replaced = true;
                    _gameChanged = true;
                }
                else
                {
                    _game.RemoveRange(index, 2);
                    _gameChanged = true;
                    index--;
                }
            }

            if (replaced || replacement is null)
            {
                return;
            }

            if (reserve)
            {
                if (_legacyTokens is not null)
                {
                    _legacyTokens.Insert(0, replacement);
                    _legacyTokens.Insert(0, "--tweakClass");
                    _legacyChanged = true;
                }
                else
                {
                    _game.Insert(0, JsonSerializer.SerializeToElement(replacement));
                    _game.Insert(0, JsonSerializer.SerializeToElement("--tweakClass"));
                    _gameChanged = true;
                }
            }
            else
            {
                _game.Add(JsonSerializer.SerializeToElement("--tweakClass"));
                _game.Add(JsonSerializer.SerializeToElement(replacement));
                _gameChanged = true;
            }
        }

        public LaunchProfile Build()
        {
            if (!_legacyChanged && !_gameChanged)
            {
                return _profile;
            }

            return With(
                _profile,
                legacyGameArguments: _legacyChanged && _legacyTokens is not null
                    ? CommandLineTokenizer.Join(_legacyTokens)
                    : null,
                gameArguments: _gameChanged ? _game : null);
        }

        private static bool IsString(JsonElement element, string expected)
            => element.ValueKind == JsonValueKind.String &&
               string.Equals(element.GetString(), expected, StringComparison.Ordinal);
    }
}
