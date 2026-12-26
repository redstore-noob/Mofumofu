using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace MofuCore.Mods;

internal sealed record JarWarning(string Reason, string EntryName, string Message);

internal sealed class JarReadResult
{
    public List<InstalledMod> Mods { get; } = [];
    public List<InstalledMod> EmbeddedMods { get; } = [];
    public List<JarWarning> Warnings { get; } = [];
}

/// <summary>
/// 只读的 jar 静态元数据读取器：fabric.mod.json / quilt.mod.json / mods.toml / neoforge.mods.toml / mcmod.info，
/// 以及 META-INF/MANIFEST.MF 和 META-INF/jars、META-INF/jarjar 内嵌 jar。
/// 全程只使用 ZipArchive + System.Text.Json，不加载任何类、不执行模组代码、不联网；所有读取都有字节与条目数上限。
/// </summary>
internal static class ModJarReader
{
    private const string JarVersionPlaceholder = "${file.jarVersion}";

    private static readonly Regex FileNameVersionPattern = new(
        @"^(?<id>.+?)[-_ ]v?(?<ver>\d+(?:\.\d+)+(?:[-+._][0-9A-Za-z.+_-]+)?)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static JarReadResult ReadFile(
        string path,
        string fileName,
        ModScannerLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        limits ??= ModScannerLimits.Default;
        var result = new JarReadResult();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            ReadArchive(archive, fileName, path, nestingPrefix: null, depth: 0, limits, result, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Warnings.Add(new JarWarning("unreadable-jar", "", $"模组文件「{fileName}」不是有效的 jar 文件，或无法读取：{ShortMessage(ex)}。"));
        }
        return result;
    }

    private static void ReadArchive(
        ZipArchive archive,
        string fileName,
        string filePath,
        string? nestingPrefix,
        int depth,
        ModScannerLimits limits,
        JarReadResult result,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool isTop = depth == 0;

        IReadOnlyList<ZipArchiveEntry> entries;
        try
        {
            entries = archive.Entries;
        }
        catch (Exception ex)
        {
            result.Warnings.Add(new JarWarning("unreadable-jar", nestingPrefix ?? "", $"模组文件「{fileName}」的压缩目录无法读取：{ShortMessage(ex)}。"));
            return;
        }

        if (entries.Count > limits.MaxEntriesPerJar)
        {
            result.Warnings.Add(new JarWarning(
                "too-many-entries",
                nestingPrefix ?? "",
                $"模组文件「{fileName}」包含 {entries.Count} 个条目，超过安全上限 {limits.MaxEntriesPerJar}，已忽略整个文件。"));
            return;
        }

        ZipArchiveEntry? fabricEntry = null;
        ZipArchiveEntry? quiltEntry = null;
        ZipArchiveEntry? forgeEntry = null;
        ZipArchiveEntry? neoForgeEntry = null;
        ZipArchiveEntry? mcmodEntry = null;
        ZipArchiveEntry? manifestEntry = null;
        var nestedEntries = new List<ZipArchiveEntry>();

        foreach (ZipArchiveEntry entry in entries)
        {
            string name = NormalizeEntryName(entry.FullName);
            if (name.Length == 0 || name.EndsWith("/", StringComparison.Ordinal)) continue;

            if (name.Equals("fabric.mod.json", StringComparison.OrdinalIgnoreCase)) fabricEntry ??= entry;
            else if (name.Equals("quilt.mod.json", StringComparison.OrdinalIgnoreCase)) quiltEntry ??= entry;
            else if (name.Equals("META-INF/mods.toml", StringComparison.OrdinalIgnoreCase)) forgeEntry ??= entry;
            else if (name.Equals("META-INF/neoforge.mods.toml", StringComparison.OrdinalIgnoreCase)) neoForgeEntry ??= entry;
            else if (name.Equals("mcmod.info", StringComparison.OrdinalIgnoreCase)) mcmodEntry ??= entry;
            else if (name.Equals("META-INF/MANIFEST.MF", StringComparison.OrdinalIgnoreCase)) manifestEntry ??= entry;

            if (name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) &&
                (name.StartsWith("META-INF/jars/", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("META-INF/jarjar/", StringComparison.OrdinalIgnoreCase)))
            {
                nestedEntries.Add(entry);
            }
        }

        string entryPrefix = nestingPrefix is null ? "" : nestingPrefix + "!/";
        long metadataBudget = limits.MaxMetadataBytesPerJar;

        string? ReadEntryText(ZipArchiveEntry? entry, string label, long maxBytes, string reasonPrefix)
        {
            if (entry is null) return null;
            string entryPath = entryPrefix + label;
            try
            {
                if (entry.Length > maxBytes)
                {
                    result.Warnings.Add(new JarWarning(
                        reasonPrefix + "-too-large",
                        entryPath,
                        $"模组文件「{fileName}」的「{entryPath}」解压后大小 {entry.Length} 字节，超过安全上限 {maxBytes} 字节，已忽略。"));
                    return null;
                }
                if (entry.Length > metadataBudget)
                {
                    result.Warnings.Add(new JarWarning(
                        "metadata-budget-exceeded",
                        entryPath,
                        $"模组文件「{fileName}」的元数据合计大小超过安全上限 {limits.MaxMetadataBytesPerJar} 字节，已忽略「{entryPath}」。"));
                    return null;
                }

                using Stream stream = entry.Open();
                string text = ReadBoundedText(stream, maxBytes, out bool exceeded, out long consumed);
                if (exceeded)
                {
                    result.Warnings.Add(new JarWarning(
                        reasonPrefix + "-too-large",
                        entryPath,
                        $"模组文件「{fileName}」的「{entryPath}」解压后超过安全上限 {maxBytes} 字节，已忽略。"));
                    return null;
                }
                metadataBudget -= consumed;
                return text;
            }
            catch (Exception ex)
            {
                result.Warnings.Add(new JarWarning(
                    "metadata-read-failed",
                    entryPath,
                    $"模组文件「{fileName}」的「{entryPath}」读取失败：{ShortMessage(ex)}。"));
                return null;
            }
        }

        string manifestText = ReadEntryText(manifestEntry, "META-INF/MANIFEST.MF", limits.MaxManifestBytes, "manifest") ?? "";
        (string manifestTitle, string manifestVersion) = ParseManifest(manifestText);
        (string fileId, string fileVersion) = ParseFileNameHints(fileName);

        string? localJarVersion = manifestVersion.Length > 0 ? manifestVersion : fileVersion;
        int before = isTop ? result.Mods.Count : result.EmbeddedMods.Count;

        void ParseEntry(ZipArchiveEntry? entry, string label, Func<string, List<ParsedMod>> parser)
        {
            if (entry is null) return;
            string entryPath = entryPrefix + label;
            string? text = ReadEntryText(entry, label, limits.MaxMetadataEntryBytes, "metadata");
            if (text is null) return;
            try
            {
                List<ParsedMod> parsed = parser(text);
                if (parsed.Count == 0)
                {
                    result.Warnings.Add(new JarWarning("invalid-metadata", entryPath, $"模组文件「{fileName}」的元数据「{entryPath}」没有找到可识别的模组声明。"));
                    return;
                }
                foreach (ParsedMod parsedMod in parsed)
                {
                    InstalledMod mod = ToInstalled(parsedMod, fileName, filePath, nestingPrefix, localJarVersion);
                    if (isTop) result.Mods.Add(mod);
                    else result.EmbeddedMods.Add(mod);
                }
            }
            catch (Exception ex)
            {
                result.Warnings.Add(new JarWarning("invalid-metadata", entryPath, $"模组文件「{fileName}」的元数据「{entryPath}」解析失败：{ShortMessage(ex)}。"));
            }
        }

        ParseEntry(fabricEntry, "fabric.mod.json", ParseFabric);
        ParseEntry(quiltEntry, "quilt.mod.json", ParseQuilt);
        ParseEntry(neoForgeEntry, "META-INF/neoforge.mods.toml", text => ParseToml(text, loader: "neoforge", source: "neoforge.mods.toml"));
        ParseEntry(forgeEntry, "META-INF/mods.toml", text => ParseToml(text, loader: "forge", source: "mods.toml"));
        ParseEntry(mcmodEntry, "mcmod.info", ParseMcmodInfo);

        int added = (isTop ? result.Mods.Count : result.EmbeddedMods.Count) - before;
        if (isTop && added == 0)
        {
            // 没有任何可识别元数据（或元数据全部损坏）：按文件名 / MANIFEST.MF 生成安全的占位条目，保证不崩溃。
            string name = manifestTitle.Length > 0 ? manifestTitle : fileId;
            string version = manifestVersion.Length > 0 ? manifestVersion : fileVersion;
            result.Mods.Add(new InstalledMod
            {
                FileName = fileName,
                FilePath = filePath,
                ModId = fileId,
                Name = name,
                Version = version,
                Loader = "",
                MetadataSource = "fallback",
                IsFallback = true,
            });
        }

        // 内嵌 jar：Fabric 的 META-INF/jars 与 Forge/NeoForge 的 META-INF/jarjar。只读元数据，不执行代码。
        if (depth < limits.MaxNestingDepth && nestedEntries.Count > 0)
        {
            nestedEntries.Sort((left, right) => string.CompareOrdinal(NormalizeEntryName(left.FullName), NormalizeEntryName(right.FullName)));
            int nestedTaken = 0;
            long nestedBudget = limits.MaxTotalNestedBytesPerJar;

            foreach (ZipArchiveEntry nestedEntry in nestedEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string nestedName = NormalizeEntryName(nestedEntry.FullName);
                string nestedPath = entryPrefix + nestedName;

                if (nestedTaken >= limits.MaxNestedJarsPerJar)
                {
                    result.Warnings.Add(new JarWarning(
                        "nested-limit",
                        nestedPath,
                        $"模组文件「{fileName}」内嵌的 jar 数量超过安全上限 {limits.MaxNestedJarsPerJar}，其余内嵌 jar 已忽略。"));
                    break;
                }

                if (nestedEntry.Length > limits.MaxNestedJarBytes)
                {
                    result.Warnings.Add(new JarWarning(
                        "nested-too-large",
                        nestedPath,
                        $"模组文件「{fileName}」的内嵌 jar「{nestedPath}」大小 {nestedEntry.Length} 字节，超过安全上限 {limits.MaxNestedJarBytes} 字节，已忽略。"));
                    continue;
                }
                if (nestedEntry.Length > nestedBudget)
                {
                    result.Warnings.Add(new JarWarning(
                        "nested-budget-exceeded",
                        nestedPath,
                        $"模组文件「{fileName}」的内嵌 jar 合计大小超过安全上限 {limits.MaxTotalNestedBytesPerJar} 字节，其余内嵌 jar 已忽略。"));
                    break;
                }

                try
                {
                    using Stream nestedStream = nestedEntry.Open();
                    byte[] bytes = ReadBoundedBytes(nestedStream, limits.MaxNestedJarBytes, out bool exceeded);
                    if (exceeded)
                    {
                        result.Warnings.Add(new JarWarning(
                            "nested-too-large",
                            nestedPath,
                            $"模组文件「{fileName}」的内嵌 jar「{nestedPath}」解压后超过安全上限 {limits.MaxNestedJarBytes} 字节，已忽略。"));
                        continue;
                    }
                    nestedBudget -= bytes.Length;
                    nestedTaken++;

                    using var memory = new MemoryStream(bytes, writable: false);
                    using var nestedArchive = new ZipArchive(memory, ZipArchiveMode.Read);
                    ReadArchive(nestedArchive, fileName, filePath, nestedPath, depth + 1, limits, result, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    result.Warnings.Add(new JarWarning("nested-unreadable", nestedPath, $"模组文件「{fileName}」的内嵌 jar「{nestedPath}」无法读取，已忽略：{ShortMessage(ex)}。"));
                }
            }
        }
    }

    private static string NormalizeEntryName(string? name)
    {
        string normalized = (name ?? "").Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        return normalized.TrimStart('/');
    }

    private static string ReadBoundedText(Stream stream, long maxBytes, out bool exceeded, out long bytesRead)
    {
        byte[] bytes = ReadBoundedBytes(stream, maxBytes, out exceeded, out bytesRead);
        if (exceeded) return "";
        string text = Encoding.UTF8.GetString(bytes);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        return text;
    }

    private static byte[] ReadBoundedBytes(Stream stream, long maxBytes, out bool exceeded) =>
        ReadBoundedBytes(stream, maxBytes, out exceeded, out _);

    private static byte[] ReadBoundedBytes(Stream stream, long maxBytes, out bool exceeded, out long bytesRead)
    {
        using var memory = new MemoryStream();
        byte[] buffer = new byte[8192];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                exceeded = true;
                bytesRead = total;
                return [];
            }
            memory.Write(buffer, 0, read);
        }
        exceeded = false;
        bytesRead = total;
        return memory.ToArray();
    }

    private static string ShortMessage(Exception ex)
    {
        string message = (ex.Message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return message.Length > 200 ? message[..200] : message;
    }

    private static InstalledMod ToInstalled(ParsedMod parsed, string fileName, string filePath, string? nestingPrefix, string jarVersion)
    {
        string version = ResolvePlaceholder(parsed.Version, jarVersion);
        if (version.Length == 0) version = jarVersion;
        return new InstalledMod
        {
            FileName = fileName,
            FilePath = filePath,
            ModId = parsed.Id,
            Name = parsed.Name,
            Version = version,
            Loader = parsed.Loader,
            MetadataSource = parsed.Source,
            IsFallback = false,
            IsEmbedded = nestingPrefix is not null,
            EntryPath = nestingPrefix ?? "",
            Provides = parsed.Provides.ToArray(),
            Depends = ResolveRanges(parsed.Depends, jarVersion),
            Recommends = ResolveRanges(parsed.Recommends, jarVersion),
            Breaks = ResolveRanges(parsed.Breaks, jarVersion),
        };
    }

    private static string ResolvePlaceholder(string? value, string jarVersion)
    {
        string text = (value ?? "").Trim();
        if (text.Length == 0) return "";
        if (text.Equals(JarVersionPlaceholder, StringComparison.OrdinalIgnoreCase))
            return jarVersion.Length > 0 ? jarVersion : text;
        if (jarVersion.Length > 0 && text.Contains(JarVersionPlaceholder, StringComparison.OrdinalIgnoreCase))
            text = text.Replace(JarVersionPlaceholder, jarVersion, StringComparison.OrdinalIgnoreCase);
        return text;
    }

    private static IReadOnlyList<ModDependency> ResolveRanges(List<ModDependency> source, string jarVersion)
    {
        if (source.Count == 0) return [];
        var result = new List<ModDependency>(source.Count);
        foreach (ModDependency dependency in source)
        {
            string range = ResolvePlaceholder(dependency.VersionRange, jarVersion);
            if (range.Length == 0) range = "*";
            result.Add(new ModDependency(dependency.ModId, range));
        }
        return result;
    }

    private static (string Id, string Version) ParseFileNameHints(string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        if (stem.Length == 0) stem = fileName;
        Match match = FileNameVersionPattern.Match(stem);
        if (!match.Success) return (stem, "");
        string id = match.Groups["id"].Value.Trim(' ', '-', '_', '.');
        if (id.Length == 0) id = stem;
        return (id, match.Groups["ver"].Value.Trim());
    }

    private static (string Title, string Version) ParseManifest(string text)
    {
        if (string.IsNullOrEmpty(text)) return ("", "");
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? currentKey = null;
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                currentKey = null;
                continue;
            }
            if (line[0] == ' ' && currentKey is not null)
            {
                values[currentKey] += line[1..];
                continue;
            }
            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                currentKey = null;
                continue;
            }
            currentKey = line[..colon].Trim();
            values[currentKey] = line[(colon + 1)..].Trim();
        }

        string title = values.TryGetValue("Implementation-Title", out string? implementationTitle) ? implementationTitle.Trim()
            : values.TryGetValue("Specification-Title", out string? specificationTitle) ? specificationTitle.Trim()
            : "";
        string version = values.TryGetValue("Implementation-Version", out string? implementationVersion) ? implementationVersion.Trim()
            : values.TryGetValue("Specification-Version", out string? specificationVersion) ? specificationVersion.Trim()
            : "";
        if (title.Length > 200) title = title[..200];
        if (version.Length > 200) version = version[..200];
        return (title, version);
    }

    // ---------------- 解析结果模型 ----------------

    private sealed class ParsedMod
    {
        public string Loader { get; init; } = "";
        public string Source { get; init; } = "";
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string Version { get; init; } = "";
        public List<string> Provides { get; } = [];
        public List<ModDependency> Depends { get; } = [];
        public List<ModDependency> Recommends { get; } = [];
        public List<ModDependency> Breaks { get; } = [];
    }

    // ---------------- fabric.mod.json ----------------

    private static List<ParsedMod> ParseFabric(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("fabric.mod.json 不是 JSON 对象");

        string id = JsonString(root, "id");
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("fabric.mod.json 缺少 id");

        var mod = new ParsedMod
        {
            Loader = "fabric",
            Source = "fabric.mod.json",
            Id = id.Trim(),
            Name = JsonString(root, "name"),
            Version = JsonString(root, "version"),
        };

        foreach (string provided in JsonStringList(root, "provides"))
        {
            if (provided.Trim().Length > 0) mod.Provides.Add(provided.Trim());
        }

        ReadFabricMap(root, "depends", mod.Depends);
        ReadFabricMap(root, "recommends", mod.Recommends);
        ReadFabricMap(root, "suggests", mod.Recommends);
        ReadFabricMap(root, "breaks", mod.Breaks);
        ReadFabricMap(root, "conflicts", mod.Breaks);
        return [mod];
    }

    private static void ReadFabricMap(JsonElement root, string property, List<ModDependency> target)
    {
        if (!TryGetProperty(root, property, out JsonElement map) || map.ValueKind != JsonValueKind.Object) return;
        foreach (JsonProperty item in map.EnumerateObject())
        {
            string id = item.Name.Trim();
            if (id.Length == 0) continue;
            target.Add(new ModDependency(id, ReadRangeValue(item.Value)));
        }
    }

    // ---------------- quilt.mod.json ----------------

    private static List<ParsedMod> ParseQuilt(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetProperty(root, "quilt_loader", out JsonElement loader) ||
            loader.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("quilt.mod.json 缺少 quilt_loader");
        }

        string id = JsonString(loader, "id");
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("quilt.mod.json 缺少 quilt_loader.id");

        string name = JsonString(loader, "name");
        if (name.Length == 0 && TryGetProperty(loader, "metadata", out JsonElement metadata) && metadata.ValueKind == JsonValueKind.Object)
            name = JsonString(metadata, "name");

        var mod = new ParsedMod
        {
            Loader = "quilt",
            Source = "quilt.mod.json",
            Id = id.Trim(),
            Name = name,
            Version = JsonString(loader, "version"),
        };

        if (TryGetProperty(loader, "provides", out JsonElement provides) && provides.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in provides.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string? provided = item.GetString();
                    if (!string.IsNullOrWhiteSpace(provided)) mod.Provides.Add(provided.Trim());
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    string provided = JsonString(item, "id");
                    if (provided.Length > 0) mod.Provides.Add(provided);
                }
            }
        }

        ReadQuiltList(loader, "depends", optionalTarget: mod.Recommends, requiredTarget: mod.Depends);
        ReadQuiltList(loader, "breaks", optionalTarget: mod.Breaks, requiredTarget: mod.Breaks);
        ReadQuiltList(loader, "conflicts", optionalTarget: mod.Breaks, requiredTarget: mod.Breaks);
        ReadQuiltList(loader, "recommends", optionalTarget: mod.Recommends, requiredTarget: mod.Recommends);
        return [mod];
    }

    private static void ReadQuiltList(JsonElement loader, string property, List<ModDependency> optionalTarget, List<ModDependency> requiredTarget)
    {
        if (!TryGetProperty(loader, property, out JsonElement list)) return;

        if (list.ValueKind == JsonValueKind.Object)
        {
            // 少数 Quilt 模组沿用 Fabric 的 map 写法，宽容处理。
            foreach (JsonProperty item in list.EnumerateObject())
            {
                string id = item.Name.Trim();
                if (id.Length == 0) continue;
                requiredTarget.Add(new ModDependency(id, ReadRangeValue(item.Value)));
            }
            return;
        }

        if (list.ValueKind != JsonValueKind.Array) return;

        foreach (JsonElement item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? id = item.GetString();
                if (string.IsNullOrWhiteSpace(id)) continue;
                requiredTarget.Add(new ModDependency(id.Trim(), "*"));
                continue;
            }
            if (item.ValueKind != JsonValueKind.Object) continue;

            string depId = JsonString(item, "id");
            if (depId.Length == 0) continue;

            string range = "*";
            if (TryGetProperty(item, "versions", out JsonElement versions)) range = ReadRangeValue(versions);
            else if (TryGetProperty(item, "version", out JsonElement singleVersion)) range = ReadRangeValue(singleVersion);

            bool optional = TryGetProperty(item, "optional", out JsonElement optionalElement) && optionalElement.ValueKind == JsonValueKind.True;
            (optional ? optionalTarget : requiredTarget).Add(new ModDependency(depId, range));
        }
    }

    // ---------------- JSON 小工具 ----------------

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        if (element.TryGetProperty(name, out value)) return true;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        return false;
    }

    private static string JsonString(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value)) return "";
        return value.ValueKind == JsonValueKind.String ? (value.GetString() ?? "").Trim() : "";
    }

    private static List<string> JsonStringList(JsonElement element, string name)
    {
        var result = new List<string>();
        if (!TryGetProperty(element, name, out JsonElement value)) return result;
        if (value.ValueKind == JsonValueKind.String)
        {
            result.Add(value.GetString() ?? "");
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String) result.Add(item.GetString() ?? "");
            }
        }
        return result;
    }

    private static string ReadRangeValue(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                string text = (value.GetString() ?? "").Trim();
                return text.Length == 0 ? "*" : text;
            case JsonValueKind.Array:
                var parts = new List<string>();
                foreach (JsonElement item in value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    string part = (item.GetString() ?? "").Trim();
                    if (part.Length > 0) parts.Add(part);
                }
                return parts.Count == 0 ? "*" : string.Join(" || ", parts);
            case JsonValueKind.Number:
                return value.GetRawText();
            default:
                return "*";
        }
    }

    // ---------------- mods.toml / neoforge.mods.toml ----------------

    private sealed record TomlBlock(string Name, Dictionary<string, string> Values);

    private static List<ParsedMod> ParseToml(string text, string loader, string source)
    {
        List<TomlBlock> blocks = ParseTomlBlocks(text);
        var mods = new List<ParsedMod>();

        foreach (TomlBlock block in blocks)
        {
            if (!block.Name.Equals("mods", StringComparison.OrdinalIgnoreCase)) continue;
            string id = TomlValue(block, "modId");
            if (string.IsNullOrWhiteSpace(id)) continue;
            mods.Add(new ParsedMod
            {
                Loader = loader,
                Source = source,
                Id = id.Trim(),
                Name = TomlValue(block, "displayName"),
                Version = TomlValue(block, "version"),
            });
        }

        if (mods.Count == 0) throw new InvalidDataException($"{source} 缺少 [[mods]] 的 modId");

        foreach (TomlBlock block in blocks)
        {
            if (!block.Name.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase)) continue;
            string ownerId = block.Name["dependencies.".Length..].Trim().Trim('"', '\'');
            ParsedMod? owner = mods.FirstOrDefault(mod => string.Equals(mod.Id, ownerId, StringComparison.OrdinalIgnoreCase));
            if (owner is null) continue;

            string depId = TomlValue(block, "modId").Trim();
            if (depId.Length == 0) continue;

            string side = TomlValue(block, "side").Trim();
            if (string.Equals(side, "SERVER", StringComparison.OrdinalIgnoreCase)) continue;

            string range = TomlValue(block, "versionRange").Trim();
            if (range.Length == 0) range = "*";

            string type = TomlValue(block, "type").Trim().ToLowerInvariant();
            bool breaks = type is "incompatible" or "discouraged";
            bool optional = type == "optional" ||
                            string.Equals(TomlValue(block, "mandatory").Trim(), "false", StringComparison.OrdinalIgnoreCase);

            if (breaks) owner.Breaks.Add(new ModDependency(depId, range));
            else if (optional) owner.Recommends.Add(new ModDependency(depId, range));
            else owner.Depends.Add(new ModDependency(depId, range));
        }

        return mods;
    }

    private static List<TomlBlock> ParseTomlBlocks(string text)
    {
        var blocks = new List<TomlBlock>();
        string? table = null;
        Dictionary<string, string>? values = null;
        string? multilineDelimiter = null;
        string? multilineKey = null;
        var multilineBuffer = new StringBuilder();

        void Flush()
        {
            if (table is not null && values is not null) blocks.Add(new TomlBlock(table, values));
            table = null;
            values = null;
        }

        foreach (string rawLine in text.Split('\n'))
        {
            if (multilineDelimiter is not null)
            {
                string contentLine = rawLine.TrimEnd('\r');
                int close = contentLine.IndexOf(multilineDelimiter, StringComparison.Ordinal);
                if (close < 0)
                {
                    if (multilineBuffer.Length > 0) multilineBuffer.Append('\n');
                    multilineBuffer.Append(contentLine);
                    continue;
                }

                string piece = contentLine[..close];
                if (piece.Length > 0)
                {
                    if (multilineBuffer.Length > 0) multilineBuffer.Append('\n');
                    multilineBuffer.Append(piece);
                }

                if (multilineKey is not null) values![multilineKey] = multilineBuffer.ToString();
                multilineDelimiter = null;
                multilineKey = null;
                multilineBuffer.Clear();
                continue;
            }

            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            string header = StripTomlHeaderComment(line).Trim();
            if (header.Length >= 4 && header.StartsWith("[[", StringComparison.Ordinal) && header.EndsWith("]]", StringComparison.Ordinal))
            {
                Flush();
                table = header[2..^2].Trim();
                values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                continue;
            }

            if (header.Length >= 3 && header.StartsWith('[') && header.EndsWith(']'))
            {
                string inner = header[1..^1].Trim();
                if (inner.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase))
                {
                    // 等价于 [[dependencies.xxx]] 的单表写法，同样作为依赖段解析。
                    Flush();
                    table = inner;
                    values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    continue;
                }

                Flush();
                continue;
            }

            if (values is null) continue;
            int equals = line.IndexOf('=');
            if (equals <= 0) continue;

            string key = line[..equals].Trim();
            string raw = line[(equals + 1)..].Trim();
            if (raw.StartsWith("\"\"\"", StringComparison.Ordinal) || raw.StartsWith("'''", StringComparison.Ordinal))
            {
                string delimiter = raw[..3];
                string rest = raw[3..];
                int close = rest.IndexOf(delimiter, StringComparison.Ordinal);
                if (close >= 0)
                {
                    values[key] = rest[..close];
                }
                else
                {
                    multilineDelimiter = delimiter;
                    multilineKey = key;
                    multilineBuffer.Clear();
                    multilineBuffer.Append(rest);
                }
                continue;
            }

            values[key] = ReadTomlValue(raw);
        }

        Flush();
        return blocks;
    }

    /// <summary>去掉行尾注释（引号内的 # 保留），用于识别表头行。</summary>
    private static string StripTomlHeaderComment(string line)
    {
        bool inBasic = false;
        bool inLiteral = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inBasic)
            {
                if (c == '\\') i++;
                else if (c == '"') inBasic = false;
            }
            else if (inLiteral)
            {
                if (c == '\'') inLiteral = false;
            }
            else if (c == '#')
            {
                return line[..i];
            }
            else if (c == '"')
            {
                inBasic = true;
            }
            else if (c == '\'')
            {
                inLiteral = true;
            }
        }

        return line;
    }

    private static string TomlValue(TomlBlock block, string key) =>
        block.Values.TryGetValue(key, out string? value) ? value : "";

    private static string ReadTomlValue(string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 0) return "";

        if (raw[0] == '"')
        {
            var builder = new StringBuilder();
            for (int i = 1; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '\\' && i + 1 < raw.Length)
                {
                    i++;
                    builder.Append(raw[i] switch
                    {
                        'n' => '\n',
                        't' => '\t',
                        'r' => '\r',
                        _ => raw[i],
                    });
                    continue;
                }
                if (c == '"') break;
                builder.Append(c);
            }
            return builder.ToString();
        }

        if (raw[0] == '\'')
        {
            int end = raw.IndexOf('\'', 1);
            return end < 0 ? raw[1..] : raw[1..end];
        }

        int hash = raw.IndexOf('#');
        if (hash >= 0) raw = raw[..hash];
        return raw.Trim();
    }

    // ---------------- legacy mcmod.info ----------------

    private static List<ParsedMod> ParseMcmodInfo(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        JsonElement root = document.RootElement;
        IEnumerable<JsonElement> items;
        if (root.ValueKind == JsonValueKind.Array)
        {
            items = root.EnumerateArray();
        }
        else if (root.ValueKind == JsonValueKind.Object && TryGetProperty(root, "modList", out JsonElement modList) && modList.ValueKind == JsonValueKind.Array)
        {
            items = modList.EnumerateArray();
        }
        else
        {
            throw new InvalidDataException("mcmod.info 不是数组，也没有 modList");
        }

        var mods = new List<ParsedMod>();
        foreach (JsonElement item in items)
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string id = JsonString(item, "modid");
            if (id.Length == 0) id = JsonString(item, "modId");
            if (id.Length == 0) continue;

            var mod = new ParsedMod
            {
                Loader = "forge",
                Source = "mcmod.info",
                Id = id.Trim(),
                Name = JsonString(item, "name"),
                Version = JsonString(item, "version"),
            };

            foreach (string property in new[] { "dependencies", "requiredMods" })
            {
                foreach (string raw in JsonStringList(item, property))
                {
                    string entry = raw.Trim();
                    if (entry.Length == 0) continue;
                    int at = entry.IndexOf('@');
                    string depId = at > 0 ? entry[..at].Trim() : entry;
                    string range = at > 0 && at + 1 < entry.Length ? entry[(at + 1)..].Trim() : "*";
                    if (depId.Length == 0) continue;
                    if (range.Length == 0) range = "*";
                    mod.Depends.Add(new ModDependency(depId, range));
                }
            }
            mods.Add(mod);
        }

        if (mods.Count == 0) throw new InvalidDataException("mcmod.info 缺少可识别的 modid");
        return mods;
    }
}
