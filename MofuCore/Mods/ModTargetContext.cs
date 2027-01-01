using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using MofuCore.Download.Minecraft;

namespace MofuCore.Mods;

/// <summary>
/// 目标实例上下文：待安装模组需要匹配的游戏版本、加载器以及要扫描的 mods 目录。
/// 可由 <see cref="ModTargetContextResolver"/> 从实例目录解析，也可以直接构造（例如调用方已经知道这些值）。
/// </summary>
public sealed record ModTargetContext
{
    public string MinecraftDirectory { get; init; } = "";
    public string InstanceId { get; init; } = "";
    public string InstanceName { get; init; } = "";
    /// <summary>实际要扫描的 mods 目录（隔离实例通常是 versions/&lt;id&gt;/mods，共享模式是 &lt;mc&gt;/mods）。</summary>
    public string ModsDirectory { get; init; } = "";
    /// <summary>目标 Minecraft 版本，例如 1.21.4。空串表示未知，检测时跳过游戏版本比较。</summary>
    public string GameVersion { get; init; } = "";
    /// <summary>目标加载器。Vanilla 表示原版（没有加载器）。</summary>
    public ModLoaderKind Loader { get; init; } = ModLoaderKind.Vanilla;
    public string LoaderDisplayName => ModLoaderNames.DisplayName(Loader);
}

/// <summary>加载器名称与兼容规则的统一入口（与启动器里的 ModLoaderKind 一致）。</summary>
public static class ModLoaderNames
{
    /// <summary>加载器的展示名：Fabric / Quilt / Forge / NeoForge / Vanilla / OptiFine …</summary>
    public static string DisplayName(ModLoaderKind loader) => loader switch
    {
        ModLoaderKind.Vanilla => "Vanilla",
        ModLoaderKind.Fabric => "Fabric",
        ModLoaderKind.Quilt => "Quilt",
        ModLoaderKind.Forge => "Forge",
        ModLoaderKind.NeoForge => "NeoForge",
        ModLoaderKind.OptiFine => "OptiFine",
        ModLoaderKind.LiteLoader => "LiteLoader",
        ModLoaderKind.Cleanroom => "Cleanroom",
        ModLoaderKind.LegacyFabric => "Legacy Fabric",
        ModLoaderKind.FabricApi => "Fabric API",
        ModLoaderKind.QuiltApi => "Quilt API",
        ModLoaderKind.LegacyFabricApi => "Legacy Fabric API",
        _ => loader.ToString(),
    };

    /// <summary>把加载器枚举转成规范化的键（fabric / quilt / forge / neoforge / vanilla …）。</summary>
    public static string Key(ModLoaderKind loader) => loader switch
    {
        ModLoaderKind.Vanilla => "vanilla",
        ModLoaderKind.Fabric => "fabric",
        ModLoaderKind.Quilt => "quilt",
        ModLoaderKind.Forge => "forge",
        ModLoaderKind.NeoForge => "neoforge",
        ModLoaderKind.OptiFine => "optifine",
        ModLoaderKind.LiteLoader => "liteloader",
        ModLoaderKind.Cleanroom => "cleanroom",
        ModLoaderKind.LegacyFabric => "legacyfabric",
        ModLoaderKind.FabricApi => "fabricapi",
        ModLoaderKind.QuiltApi => "quiltapi",
        ModLoaderKind.LegacyFabricApi => "legacyfabricapi",
        _ => loader.ToString().ToLowerInvariant(),
    };

    /// <summary>
    /// 目标加载器能接受的模组加载器键。Quilt 兼容 Fabric 模组；Fabric / Forge / NeoForge 只接受各自生态的模组；
    /// Vanilla 不接受任何模组。
    /// </summary>
    public static IReadOnlyList<string> CompatibleModLoaderKeys(ModLoaderKind target) => target switch
    {
        ModLoaderKind.Fabric => ["fabric"],
        ModLoaderKind.Quilt => ["quilt", "fabric"],
        ModLoaderKind.Forge => ["forge"],
        ModLoaderKind.NeoForge => ["neoforge"],
        ModLoaderKind.OptiFine => ["optifine"],
        ModLoaderKind.LiteLoader => ["liteloader"],
        ModLoaderKind.Cleanroom => ["cleanroom"],
        ModLoaderKind.LegacyFabric => ["legacyfabric"],
        _ => [],
    };

    /// <summary>把候选的原始加载器字符串（如 Fabric、fabric-loader、neo-forge、Quilt）规范化为键。</summary>
    public static string NormalizeKey(string? loader)
    {
        string raw = (loader ?? "").Trim().ToLowerInvariant();
        if (raw.Length == 0) return "";
        return raw switch
        {
            "fabric" or "fabric-loader" or "fabricloader" or "fabric_loader" or "fabricmc" => "fabric",
            "quilt" or "quilt-loader" or "quiltloader" or "quilt_loader" or "quiltmc" => "quilt",
            "forge" or "minecraftforge" or "minecraft-forge" or "minecraft_forge" => "forge",
            "neoforge" or "neo-forge" or "neo_forge" or "neoforged" or "neoforge-loader" => "neoforge",
            "optifine" => "optifine",
            "liteloader" or "lite-loader" or "lite_loader" => "liteloader",
            "cleanroom" => "cleanroom",
            "legacyfabric" or "legacy-fabric" or "legacy_fabric" => "legacyfabric",
            _ => new string(raw.Where(char.IsLetterOrDigit).ToArray()),
        };
    }

    /// <summary>把规范化键还原为展示名（fabric → Fabric，neoforge → NeoForge…）。未知键原样返回。</summary>
    public static string DisplayKey(string? key)
    {
        string normalized = NormalizeKey(key);
        return normalized switch
        {
            "fabric" => "Fabric",
            "quilt" => "Quilt",
            "forge" => "Forge",
            "neoforge" => "NeoForge",
            "vanilla" => "Vanilla",
            "optifine" => "OptiFine",
            "liteloader" => "LiteLoader",
            "cleanroom" => "Cleanroom",
            "legacyfabric" => "Legacy Fabric",
            _ => string.IsNullOrWhiteSpace(key) ? "" : key.Trim(),
        };
    }

    /// <summary>候选声明的加载器键是否至少有一个被目标加载器支持。</summary>
    public static bool IsLoaderCompatible(ModLoaderKind target, string? candidateLoaderKey)
    {
        string key = NormalizeKey(candidateLoaderKey);
        if (key.Length == 0) return false;
        foreach (string compatible in CompatibleModLoaderKeys(target))
        {
            if (string.Equals(compatible, key, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}

/// <summary>
/// 从游戏目录 / 实例目录解析目标上下文。纯本地只读：读取 &lt;mc&gt;/versions/&lt;id&gt;/&lt;id&gt;.json 并沿 inheritsFrom 链向上，
/// 推断游戏版本与加载器；版本 JSON 无法给出结论时回退到实例 ID / 名称里的提示（如 1.21.4-fabric、1.20.1-forge）。
/// </summary>
public static class ModTargetContextResolver
{
    private static readonly Regex MinecraftVersionPattern = new(
        @"(?<![\d.])((?:1|[2-9]\d+)\.\d{1,2}(?:\.\d{1,2})?)(?![\d.])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const int MaxInheritanceDepth = 16;

    /// <summary>
    /// 根据游戏根目录（.minecraft）与版本 / 实例 ID 解析目标上下文。
    /// </summary>
    /// <param name="minecraftDirectory">游戏根目录，版本 JSON 位于 &lt;minecraftDirectory&gt;/versions/&lt;instanceId&gt;/&lt;instanceId&gt;.json。</param>
    /// <param name="instanceId">版本 / 实例 ID。</param>
    /// <param name="instanceName">实例显示名，仅用于版本 / 加载器提示回退，可空。</param>
    /// <param name="modsDirectory">调用方已知的实际 mods 目录（推荐传入）；为空时自动推断：隔离目录 versions/&lt;id&gt;/mods 存在则用它，否则共享 &lt;mc&gt;/mods 存在则用它，再否则按版本目录推断。</param>
    /// <param name="gameVersion">显式覆盖游戏版本；为空时自动解析。</param>
    /// <param name="loader">显式覆盖加载器；为空时自动解析。</param>
    public static ModTargetContext Resolve(
        string minecraftDirectory,
        string instanceId,
        string? instanceName = null,
        string? modsDirectory = null,
        string? gameVersion = null,
        ModLoaderKind? loader = null)
    {
        string mcDir = (minecraftDirectory ?? "").Trim();
        string id = (instanceId ?? "").Trim();
        string name = (instanceName ?? "").Trim();

        List<VersionJsonInfo> chain = ReadVersionChain(mcDir, id);
        string detectedVersion = DetectGameVersion(chain, id, name);
        ModLoaderKind detectedLoader = DetectLoader(chain, id, name);
        ModLoaderKind resolvedLoader = detectedLoader;
        if (loader is { } explicitLoader)
        {
            if (explicitLoader != ModLoaderKind.Vanilla)
            {
                resolvedLoader = explicitLoader;
            }
            else
            {
                // 调用方常用 Vanilla 表示「按实例 ID / 名称没识别出加载器」（例如现有启动器适配层）。
                // 此时版本 JSON 里明确的加载器线索优先于这个 Vanilla 覆盖，避免自命名实例被误判为原版；
                // 版本 JSON 也没有加载器线索时才尊重显式 Vanilla（且不再用 ID / 名称提示去猜）。
                ModLoaderKind jsonLoader = DetectLoaderFromVersionJson(chain);
                resolvedLoader = jsonLoader != ModLoaderKind.Vanilla ? jsonLoader : ModLoaderKind.Vanilla;
            }
        }
        string resolvedModsDirectory = !string.IsNullOrWhiteSpace(modsDirectory)
            ? modsDirectory.Trim()
            : ResolveDefaultModsDirectory(mcDir, id);

        return new ModTargetContext
        {
            MinecraftDirectory = mcDir,
            InstanceId = id,
            InstanceName = name,
            ModsDirectory = resolvedModsDirectory,
            GameVersion = !string.IsNullOrWhiteSpace(gameVersion) ? gameVersion.Trim() : detectedVersion,
            Loader = resolvedLoader,
        };
    }

    /// <summary>
    /// 直接从实例目录解析。实例目录通常是 &lt;mc&gt;/versions/&lt;id&gt;（此时自动推出游戏根目录与实例 ID）；
    /// 也可以是自带 mods 的独立目录。其余参数含义同 <see cref="Resolve"/>。
    /// </summary>
    public static ModTargetContext ResolveFromInstanceDirectory(
        string instanceDirectory,
        string? minecraftDirectory = null,
        string? instanceName = null,
        string? modsDirectory = null,
        string? gameVersion = null,
        ModLoaderKind? loader = null)
    {
        string instanceDir = (instanceDirectory ?? "").Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string id = "";
        try
        {
            id = Path.GetFileName(instanceDir);
        }
        catch (Exception)
        {
            // 路径非法时保持空 ID，后续按提示回退。
        }

        string mcDir = (minecraftDirectory ?? "").Trim();
        if (mcDir.Length == 0)
        {
            try
            {
                string? parent = instanceDir.Length == 0 ? null : Path.GetDirectoryName(instanceDir);
                string parentName = parent is null ? "" : Path.GetFileName(parent);
                mcDir = parent is not null && string.Equals(parentName, "versions", StringComparison.OrdinalIgnoreCase)
                    ? (Path.GetDirectoryName(parent) ?? instanceDir)
                    : instanceDir;
            }
            catch (Exception)
            {
                mcDir = instanceDir;
            }
        }

        ModTargetContext resolved = Resolve(mcDir, id, instanceName, modsDirectory: null, gameVersion, loader);
        if (!string.IsNullOrWhiteSpace(modsDirectory)) return resolved with { ModsDirectory = modsDirectory.Trim() };
        if (instanceDir.Length > 0)
        {
            try
            {
                string candidate = Path.Combine(instanceDir, "mods");
                if (Directory.Exists(candidate)) return resolved with { ModsDirectory = candidate };
            }
            catch (Exception)
            {
                // 目录不可访问时沿用 Resolve 的推断结果。
            }
        }
        return resolved;
    }

    private sealed record VersionJsonInfo(string Id, string ClientVersion, string InheritsFrom, string Raw);

    private static List<VersionJsonInfo> ReadVersionChain(string minecraftDirectory, string instanceId)
    {
        var chain = new List<VersionJsonInfo>();
        if (minecraftDirectory.Length == 0 || instanceId.Length == 0) return chain;

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string current = instanceId;
        for (int depth = 0; depth < MaxInheritanceDepth && current.Length > 0 && visited.Add(current); depth++)
        {
            // 实例 ID 与 inheritsFrom 只能是一个版本目录名；含分隔符 / .. 的值不能拼进 versions/<id>/<id>.json。
            if (!IsSafeVersionSegment(current)) break;
            string jsonPath;
            string raw;
            try
            {
                jsonPath = Path.Combine(minecraftDirectory, "versions", current, current + ".json");
                if (!File.Exists(jsonPath)) break;
                raw = File.ReadAllText(jsonPath);
            }
            catch (Exception)
            {
                break;
            }

            string effectiveId = current;
            string clientVersion = "";
            string inheritsFrom = "";
            try
            {
                using JsonDocument document = JsonDocument.Parse(raw);
                JsonElement root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    string declaredId = ReadString(root, "id");
                    if (declaredId.Length > 0) effectiveId = declaredId;
                    clientVersion = ReadString(root, "clientVersion");
                    inheritsFrom = ReadString(root, "inheritsFrom");
                }
            }
            catch (Exception)
            {
                // 版本 JSON 损坏：仍保留原始文本用于加载器线索，但无法继续沿继承链查找。
                chain.Add(new VersionJsonInfo(effectiveId, "", "", raw));
                break;
            }

            chain.Add(new VersionJsonInfo(effectiveId, clientVersion, inheritsFrom, raw));
            if (inheritsFrom.Length == 0) break;
            current = inheritsFrom;
        }
        return chain;
    }

    private static string ReadString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return "";
        if (element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            return (value.GetString() ?? "").Trim();
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String)
            {
                return (property.Value.GetString() ?? "").Trim();
            }
        }
        return "";
    }

    private static string DetectGameVersion(List<VersionJsonInfo> chain, string instanceId, string instanceName)
    {
        foreach (VersionJsonInfo info in chain)
        {
            if (info.ClientVersion.Length == 0) continue;
            string extracted = ExtractMinecraftVersion(info.ClientVersion);
            if (extracted.Length > 0) return extracted;
        }

        if (chain.Count > 0)
        {
            // 父版本 JSON 可能尚未下载，但 inheritsFrom 仍是权威的版本元数据。
            string inherited = ExtractMinecraftVersion(chain[^1].InheritsFrom);
            if (inherited.Length > 0) return inherited;
            // 根版本（没有 inheritsFrom 的那一层）的 id 通常就是原版版本号；也可能是 1.20.1-forge-47.2.0 这类带后缀的 ID。
            string rootId = chain[^1].Id;
            string extracted = ExtractMinecraftVersion(rootId);
            if (extracted.Length > 0) return extracted;
        }

        string fromId = ExtractMinecraftVersion(instanceId);
        if (fromId.Length > 0) return fromId;
        return ExtractMinecraftVersion(instanceName);
    }

    private static string ExtractMinecraftVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        // Fabric / Quilt 的 ID 先写加载器版本，最后才是游戏版本。
        if (text.StartsWith("fabric-loader-", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("quilt-loader-", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = text.Split('-');
            return parts.Length >= 4 ? ExtractMinecraftVersion(parts[^1]) : "";
        }
        // 只有加载器版本的 ID 不能作为游戏版本。
        if (text.StartsWith("forge-", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("neoforge-", StringComparison.OrdinalIgnoreCase)) return "";
        Match match = MinecraftVersionPattern.Match(text);
        return match.Success ? match.Groups[1].Value : "";
    }

    private static ModLoaderKind DetectLoader(List<VersionJsonInfo> chain, string instanceId, string instanceName)
    {
        ModLoaderKind fromJson = DetectLoaderFromVersionJson(chain);
        if (fromJson != ModLoaderKind.Vanilla) return fromJson;

        ModLoaderKind? fromId = DetectLoaderFromHint(instanceId);
        if (fromId is not null) return fromId.Value;
        ModLoaderKind? fromName = DetectLoaderFromHint(instanceName);
        if (fromName is not null) return fromName.Value;
        return ModLoaderKind.Vanilla;
    }

    /// <summary>只根据版本 JSON 链（含 inheritsFrom 父版本）的原始文本判断加载器；没有任何线索时返回 Vanilla。</summary>
    private static ModLoaderKind DetectLoaderFromVersionJson(List<VersionJsonInfo> chain)
    {
        if (chain.Count == 0) return ModLoaderKind.Vanilla;
        string raw = string.Join("\n", chain.ConvertAll(info => info.Raw)).ToLowerInvariant();
        if (raw.Contains("legacyfabric", StringComparison.Ordinal) || raw.Contains("legacy-fabric", StringComparison.Ordinal) || raw.Contains("legacy_fabric", StringComparison.Ordinal))
            return ModLoaderKind.LegacyFabric;
        if (raw.Contains("cleanroom", StringComparison.Ordinal)) return ModLoaderKind.Cleanroom;
        if (raw.Contains("liteloader", StringComparison.Ordinal)) return ModLoaderKind.LiteLoader;
        if (raw.Contains("org.quiltmc", StringComparison.Ordinal) || raw.Contains("quilt-loader", StringComparison.Ordinal) ||
            raw.Contains("quilt_loader", StringComparison.Ordinal) || raw.Contains("quiltmc", StringComparison.Ordinal))
            return ModLoaderKind.Quilt;
        if (raw.Contains("net.fabricmc", StringComparison.Ordinal) || raw.Contains("fabric-loader", StringComparison.Ordinal) ||
            raw.Contains("fabric_loader", StringComparison.Ordinal) || raw.Contains("fabricmc", StringComparison.Ordinal))
            return ModLoaderKind.Fabric;
        if (raw.Contains("net.neoforged", StringComparison.Ordinal) || raw.Contains("neoforge", StringComparison.Ordinal))
            return ModLoaderKind.NeoForge;
        if (raw.Contains("net.minecraftforge", StringComparison.Ordinal) || raw.Contains("minecraftforge", StringComparison.Ordinal))
            return ModLoaderKind.Forge;
        if (raw.Contains("optifine", StringComparison.Ordinal)) return ModLoaderKind.OptiFine;
        return ModLoaderKind.Vanilla;
    }

    private static ModLoaderKind? DetectLoaderFromHint(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string value = text.ToLowerInvariant();
        if (value.Contains("legacyfabric", StringComparison.Ordinal) || value.Contains("legacy-fabric", StringComparison.Ordinal) || value.Contains("legacy_fabric", StringComparison.Ordinal))
            return ModLoaderKind.LegacyFabric;
        if (value.Contains("liteloader", StringComparison.Ordinal)) return ModLoaderKind.LiteLoader;
        if (value.Contains("cleanroom", StringComparison.Ordinal)) return ModLoaderKind.Cleanroom;
        if (value.Contains("quilt", StringComparison.Ordinal)) return ModLoaderKind.Quilt;
        if (value.Contains("fabric", StringComparison.Ordinal)) return ModLoaderKind.Fabric;
        if (value.Contains("neoforge", StringComparison.Ordinal) || value.Contains("neo-forge", StringComparison.Ordinal) || value.Contains("neo_forge", StringComparison.Ordinal))
            return ModLoaderKind.NeoForge;
        if (value.Contains("forge", StringComparison.Ordinal)) return ModLoaderKind.Forge;
        if (value.Contains("optifine", StringComparison.Ordinal)) return ModLoaderKind.OptiFine;
        return null;
    }

    private static string ResolveDefaultModsDirectory(string minecraftDirectory, string instanceId)
    {
        if (minecraftDirectory.Length == 0) return "";
        string shared = "";
        try
        {
            shared = Path.Combine(minecraftDirectory, "mods");
            if (IsSafeVersionSegment(instanceId))
            {
                string versionDir = Path.Combine(minecraftDirectory, "versions", instanceId);
                string isolated = Path.Combine(versionDir, "mods");
                if (Directory.Exists(isolated)) return isolated;
                if (Directory.Exists(shared)) return shared;
                if (Directory.Exists(versionDir)) return isolated;
            }
        }
        catch (Exception)
        {
            // 路径非法或目录不可访问：退回共享 mods 路径。
        }
        return shared;
    }

    private static bool IsSafeVersionSegment(string? value)
    {
        if (string.IsNullOrEmpty(value) || value == "." || value == "..") return false;
        if (value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        return value.IndexOf(Path.DirectorySeparatorChar) < 0 && value.IndexOf(Path.AltDirectorySeparatorChar) < 0;
    }
}
