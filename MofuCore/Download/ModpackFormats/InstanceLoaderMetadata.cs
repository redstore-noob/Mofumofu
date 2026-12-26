using System.Text.Json;

namespace MofuCore.Download.ModpackFormats;

/// <summary>
/// 从实例自己的版本 JSON 解析出的加载器元数据。自包含实例（加载器安装器扁平化产物）的目录名/实例 id
/// 是整合包名，不能靠实例名猜加载器；必须优先读 mainClass 与 libraries 里的加载器坐标。
/// </summary>
public sealed record InstanceLoaderMetadata(
    string InstanceId,
    string MinecraftVersion,
    string LoaderName,
    string LoaderVersion,
    string MainClass,
    string SourceId);

/// <summary>实例加载器/版本探测的唯一核心实现，供实例列表、导出与测试共用。</summary>
public static class InstanceLoaderMetadataReader
{
    /// <summary>读取 <c>&lt;gameDirectory&gt;/versions/&lt;instanceId&gt;/&lt;instanceId&gt;.json</c>；不存在或损坏时返回 null。</summary>
    public static InstanceLoaderMetadata? Read(string gameDirectory, string instanceId)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || string.IsNullOrWhiteSpace(instanceId)) return null;

        string root;
        string id;
        try
        {
            root = Path.GetFullPath(gameDirectory.Trim());
            id = MofuCore.Launch.VersionLoader.ValidateVersionId(instanceId);
        }
        catch (Exception)
        {
            return null;
        }

        string jsonPath = Path.Combine(root, "versions", id, id + ".json");
        if (!File.Exists(jsonPath)) return null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(jsonPath));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            return Parse(id, document.RootElement);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static InstanceLoaderMetadata Parse(string directoryId, JsonElement root)
    {
        string declaredId = (TryString(root, "id") ?? directoryId).Trim();
        if (declaredId.Length == 0) declaredId = directoryId;
        string inheritsFrom = (TryString(root, "inheritsFrom") ?? string.Empty).Trim();
        string clientVersion = (TryString(root, "clientVersion") ?? string.Empty).Trim();
        string jar = (TryString(root, "jar") ?? string.Empty).Trim();
        string mainClass = (TryString(root, "mainClass") ?? string.Empty).Trim();
        List<string> libraries = ReadLibraries(root);

        // 先看 mainClass 与 libraries（真实加载器痕迹），避免被整合包自定义名称里的 forge/fabric 误导；
        // 旧式实例没有在自身 JSON 里保留加载器库时才退回 id/inheritsFrom/jar 文本。
        string loaderName = DetectLoader(mainClass + " " + string.Join(" ", libraries));
        if (loaderName == "Vanilla")
        {
            loaderName = DetectLoader(inheritsFrom + " " + jar + " " + declaredId + " " + directoryId);
        }

        string minecraftVersion = inheritsFrom.Length > 0
            ? inheritsFrom
            : clientVersion.Length > 0 ? clientVersion : declaredId;

        string loaderVersion = ExtractLibraryVersion(libraries, loaderName);
        if (loaderVersion.Length == 0)
        {
            foreach (string candidate in new[] { declaredId, directoryId, inheritsFrom, jar })
            {
                loaderVersion = ExtractVersionFromName(loaderName, candidate, minecraftVersion);
                if (loaderVersion.Length > 0) break;
            }
        }

        return new InstanceLoaderMetadata(directoryId, minecraftVersion, loaderName, loaderVersion, mainClass, declaredId);
    }

    private static List<string> ReadLibraries(JsonElement root)
    {
        var result = new List<string>();
        if (!root.TryGetProperty("libraries", out JsonElement libraries) || libraries.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement library in libraries.EnumerateArray())
        {
            if (library.ValueKind == JsonValueKind.Object && TryString(library, "name") is { Length: > 0 } name)
            {
                result.Add(name.Trim());
            }
        }
        return result;
    }

    private static string DetectLoader(string probe)
    {
        string text = (probe ?? string.Empty).ToLowerInvariant();
        if (text.Length == 0) return "Vanilla";
        if (text.Contains("neoforge", StringComparison.Ordinal) || text.Contains("net.neoforged", StringComparison.Ordinal)) return "NeoForge";
        if (text.Contains("quilt", StringComparison.Ordinal)) return "Quilt";
        if (text.Contains("legacyfabric", StringComparison.Ordinal) || text.Contains("legacy-fabric", StringComparison.Ordinal)) return "LegacyFabric";
        if (text.Contains("cleanroom", StringComparison.Ordinal)) return "Cleanroom";
        if (text.Contains("liteloader", StringComparison.Ordinal)) return "LiteLoader";
        if (text.Contains("fabric", StringComparison.Ordinal)) return "Fabric";
        if (text.Contains("optifine", StringComparison.Ordinal)) return "OptiFine";
        if (text.Contains("forge", StringComparison.Ordinal)) return "Forge";
        return "Vanilla";
    }

    private static string ExtractLibraryVersion(List<string> libraries, string loaderName)
    {
        string[] artifacts = loaderName switch
        {
            "Fabric" => ["net.fabricmc:fabric-loader"],
            "Quilt" => ["org.quiltmc:quilt-loader"],
            "NeoForge" => ["net.neoforged:neoforge", "net.neoforged:fmlloader", "net.neoforged:forge"],
            "Forge" => ["net.minecraftforge:forge", "net.minecraftforge:fmlloader"],
            "OptiFine" => ["optifine:optifine"],
            _ => [],
        };
        foreach (string artifact in artifacts)
        {
            foreach (string library in libraries)
            {
                string[] parts = library.Split(':');
                if (parts.Length >= 3 &&
                    string.Equals(parts[0] + ":" + parts[1], artifact, StringComparison.OrdinalIgnoreCase))
                {
                    string version = parts[2].Trim();
                    if (version.Length == 0) continue;
                    return loaderName is "Forge" or "NeoForge"
                        ? StripMinecraftPrefix(version)
                        : version;
                }
            }
        }
        return string.Empty;
    }

    private static string ExtractVersionFromName(string loaderName, string candidate, string minecraftVersion)
    {
        string id = (candidate ?? string.Empty).Trim().ToLowerInvariant();
        if (id.Length == 0) return string.Empty;
        string mc = (minecraftVersion ?? string.Empty).Trim().ToLowerInvariant();

        switch (loaderName)
        {
            case "Fabric":
                return FromLoaderName(id, "fabric-loader-", mc);
            case "Quilt":
                return FromLoaderName(id, "quilt-loader-", mc);
            case "NeoForge":
                return FromLoaderName(id, "neoforge-", mc);
            case "Forge":
            {
                string raw = id.StartsWith("forge-", StringComparison.Ordinal) ? id["forge-".Length..] : string.Empty;
                if (raw.Length == 0)
                {
                    int marker = id.IndexOf("-forge-", StringComparison.Ordinal);
                    if (marker >= 0) raw = id[(marker + "-forge-".Length)..];
                }
                return raw.Length == 0 ? string.Empty : ResolveMinecraftSegment(raw, mc);
            }
            default:
                return string.Empty;
        }
    }

    private static string FromLoaderName(string id, string prefix, string mc)
    {
        string raw = id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : string.Empty;
        if (raw.Length == 0)
        {
            int marker = id.IndexOf("-" + prefix, StringComparison.Ordinal);
            if (marker >= 0) raw = id[(marker + 1 + prefix.Length)..];
        }
        if (raw.Length == 0) return string.Empty;
        if (mc.Length > 0 && raw.EndsWith("-" + mc, StringComparison.Ordinal))
        {
            raw = raw[..^(mc.Length + 1)];
        }
        else
        {
            // fabric-loader-0.16.10-1.21.4 的兜底：去掉最后一段 Minecraft 版本。
            int separator = raw.LastIndexOf('-');
            if (separator > 0 && prefix != "neoforge-") raw = raw[..separator];
        }
        return raw.Trim();
    }

    /// <summary>去掉 Forge 版本号里附带的 Minecraft 版本段（1.21.4-54.0.0 / 1.7.10-10.13.4.1614-1.7.10）。</summary>
    private static string ResolveMinecraftSegment(string raw, string mc)
    {
        string value = raw.Trim();
        if (mc.Length > 0)
        {
            if (value.StartsWith(mc + "-", StringComparison.Ordinal)) value = value[(mc.Length + 1)..];
            if (value.EndsWith("-" + mc, StringComparison.Ordinal)) value = value[..^(mc.Length + 1)];
        }
        return value.Trim();
    }

    private static string StripMinecraftPrefix(string raw)
    {
        string value = (raw ?? string.Empty).Trim();
        int separator = value.IndexOf('-');
        // 仅当首段像 Minecraft 版本号（含点号或快照/预发布）时才剥离，避免误切正常版本号。
        if (separator > 0 && (value[..separator].Contains('.') || value[..separator].Contains("w")))
        {
            value = value[(separator + 1)..];
        }
        return value.Trim();
    }

    private static string? TryString(JsonElement root, string propertyName)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        return root.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}
