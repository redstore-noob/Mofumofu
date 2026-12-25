using System.Text.Json;

namespace MofuCore.Launch;

/// <summary>
/// 旧版资源重建（对齐 HMCL DefaultGameInstance.reconstructAssets）。
///
/// 1.10 及更早的资源索引带 <c>virtual</c> / <c>map_to_resources</c> 标记：游戏不再直接读
/// <c>assets/objects</c>，而是按资源名去 <c>assets/virtual/{id}/</c> 或
/// <c>{gameDirectory}/resources/</c> 找文件。这里把已下载的对象按索引复制过去，
/// 并在对象齐全（存在数 × 10 ≥ 总数）时返回虚拟目录，否则回退到 assets 根目录。
/// </summary>
public static class LegacyAssets
{
    /// <summary>
    /// 计算实际应传给 <c>${game_assets}</c> / <c>${assets_root}</c> 的目录。
    /// 不会抛出异常：索引缺失、非普通文件、损坏或复制失败时记录日志并回退到 assets 根目录。
    /// </summary>
    public static string Resolve(
        string assetsDirectory,
        string assetsId,
        string gameDirectory,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(assetsDirectory))
        {
            return assetsDirectory;
        }

        string assetsRoot;
        try
        {
            assetsRoot = Path.GetFullPath(assetsDirectory);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            log?.Invoke("旧版资源目录无效，按原目录启动：" + e.Message);
            return assetsDirectory;
        }

        if (!IsSafeSegment(assetsId))
        {
            log?.Invoke($"旧版资源索引 id 非法，已跳过旧版资源重建：{assetsId}");
            return assetsRoot;
        }

        string virtualRoot = Path.Combine(assetsRoot, "virtual", assetsId);
        string indexFile = Path.Combine(assetsRoot, "indexes", assetsId + ".json");
        if (!File.Exists(indexFile))
        {
            return assetsRoot;
        }

        bool isVirtual;
        bool mapToResources;
        List<(string Name, string Hash)> entries = [];
        try
        {
            using FileStream stream = File.OpenRead(indexFile);
            using JsonDocument document = JsonDocument.Parse(stream);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                log?.Invoke($"旧版资源索引 {assetsId} 格式无效，已回退到 assets 根目录。");
                return assetsRoot;
            }

            isVirtual = root.TryGetProperty("virtual", out JsonElement virtualElement) &&
                        virtualElement.ValueKind == JsonValueKind.True;
            mapToResources = root.TryGetProperty("map_to_resources", out JsonElement mapElement) &&
                             mapElement.ValueKind == JsonValueKind.True;
            // HMCL AssetIndex.isVirtual() = virtual || map_to_resources；两者都没有就无需重建。
            if (!isVirtual && !mapToResources)
            {
                return assetsRoot;
            }

            if (!root.TryGetProperty("objects", out JsonElement objects) ||
                objects.ValueKind != JsonValueKind.Object)
            {
                log?.Invoke($"旧版资源索引 {assetsId} 缺少 objects 表，已回退到 assets 根目录。");
                return assetsRoot;
            }

            foreach (JsonProperty property in objects.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Object ||
                    !property.Value.TryGetProperty("hash", out JsonElement hashElement) ||
                    hashElement.ValueKind != JsonValueKind.String ||
                    !IsValidHash(hashElement.GetString()))
                {
                    log?.Invoke($"旧版资源索引 {assetsId} 含损坏的对象条目，已回退到 assets 根目录。");
                    return assetsRoot;
                }

                entries.Add((property.Name, hashElement.GetString()!));
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException
                                      or NotSupportedException or ArgumentException)
        {
            log?.Invoke($"旧版资源索引 {assetsId} 无法读取或解析，已回退到 assets 根目录：{e.Message}");
            return assetsRoot;
        }

        string resourcesRoot = Path.Combine(ResolveResourceBase(assetsRoot, gameDirectory), "resources");
        int totalObjects = entries.Count;
        int existingObjects = 0;
        int skippedUnsafeNames = 0;
        int copyFailures = 0;
        foreach ((string name, string hash) in entries)
        {
            if (!IsSafeAssetName(name))
            {
                // 资源名来自外部索引文件：拒绝绝对路径、..、驱动器/ADS 冒号等穿越写法。
                skippedUnsafeNames++;
                continue;
            }

            string original = Path.Combine(assetsRoot, "objects", hash[..2], hash);
            if (!File.Exists(original))
            {
                continue;
            }

            existingObjects++;
            TryCopyIfMissing(original, virtualRoot, name, "assets/virtual/" + assetsId, assetsId, log,
                ref copyFailures);
            if (mapToResources)
            {
                TryCopyIfMissing(original, resourcesRoot, name, "resources", assetsId, log, ref copyFailures);
            }
        }

        if (skippedUnsafeNames > 0)
        {
            log?.Invoke($"旧版资源索引 {assetsId} 中有 {skippedUnsafeNames} 个资源名包含非法路径，已跳过。");
        }

        if (copyFailures > 0)
        {
            log?.Invoke($"旧版资源重建有 {copyFailures} 个文件复制失败，已回退到 assets 根目录。");
            return assetsRoot;
        }

        // 与 HMCL 一致：存在数不足 10% 时认为资源尚未补齐，交回 assets 根目录（避免游戏找不到资源）。
        if (existingObjects * 10 < totalObjects)
        {
            log?.Invoke($"旧版资源索引 {assetsId} 仅 {existingObjects}/{totalObjects} 个对象存在，已回退到 assets 根目录。");
            return assetsRoot;
        }

        return virtualRoot;
    }

    private static string ResolveResourceBase(string assetsRoot, string gameDirectory)
    {
        if (!string.IsNullOrWhiteSpace(gameDirectory))
        {
            try
            {
                return Path.GetFullPath(gameDirectory);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return Path.GetDirectoryName(assetsRoot) ?? assetsRoot;
    }

    private static void TryCopyIfMissing(
        string original,
        string root,
        string name,
        string rootLabel,
        string assetsId,
        Action<string>? log,
        ref int copyFailures)
    {
        string? target;
        try
        {
            target = ResolveUnder(root, name);
            if (target is null)
            {
                // 名称已通过 IsSafeAssetName；走到这里说明完整路径仍逃出了目标根（如符号链接/重解析点），按失败处理。
                copyFailures++;
                log?.Invoke($"旧版资源 {name} 解析后的路径越出 {rootLabel}，已跳过。");
                return;
            }

            if (File.Exists(target))
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(original, target, overwrite: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException or PathTooLongException)
        {
            copyFailures++;
            log?.Invoke($"旧版资源 {name} 复制到 {rootLabel} 失败：{e.Message}");
        }
    }

    private static string? ResolveUnder(string root, string name)
    {
        string fullRoot = Path.GetFullPath(root);
        string relative = name.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar);
        string candidate = Path.GetFullPath(Path.Combine(fullRoot, relative));
        string prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.Ordinal) ? candidate : null;
    }

    private static bool IsValidHash(string? hash)
    {
        if (string.IsNullOrEmpty(hash) || hash.Length < 2 || hash.Length > 64)
        {
            return false;
        }

        foreach (char c in hash)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or "..")
        {
            return false;
        }

        if (value.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            return false;
        }

        if (value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        return string.Equals(Path.GetFileName(value), value, StringComparison.Ordinal);
    }

    private static bool IsSafeAssetName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string normalized = name.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
        {
            return false;
        }

        foreach (string segment in normalized.Split('/'))
        {
            if (!IsSafeSegment(segment))
            {
                return false;
            }
        }

        return true;
    }
}
