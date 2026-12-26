using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MofuCore.Tools;

/// <summary>模组声明里的一条依赖或冲突声明。VersionRange 为原始版本区间文本。</summary>
internal sealed record ModDependency(string ModId, string VersionRange, bool Optional);

/// <summary>从某个 jar 的元数据里解析出的一份模组声明；一个 jar 可能声明多个模组。</summary>
internal sealed class ModMetadata
{
    public string FileName { get; set; } = "";
    public string Kind { get; init; } = "";
    public string ModId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; set; } = "";
    public List<string> Provides { get; } = [];
    public List<ModDependency> Depends { get; } = [];
    public List<ModDependency> Breaks { get; } = [];
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? ModId : Name;
}

internal sealed record ModMetadataError(string Entry, string Message);

internal sealed class ModJarContent
{
    public bool HasMetadataFile { get; set; }
    public List<ModMetadata> Mods { get; } = [];
    public List<ModMetadata> NestedMods { get; } = [];
    public List<ModMetadataError> Invalid { get; } = [];
}

/// <summary>
/// 读取 jar 内的 fabric.mod.json / quilt.mod.json / mods.toml / neoforge.mods.toml，
/// 以及 META-INF/jars、META-INF/jarjar 下的内嵌模组（仅用于满足依赖，不参与重复与加载器检查）。
/// 只依赖 BCL 的 ZipArchive 与 System.Text.Json，不联网、不执行模组代码。
/// </summary>
internal static class ModMetadataReader
{
    private const int MaxNesting = 2;

    public static ModJarContent Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        return ReadArchive(archive, depth: 0);
    }

    private static ModJarContent ReadArchive(ZipArchive archive, int depth)
    {
        var content = new ModJarContent();

        ReadKind(archive, "fabric.mod.json", ParseFabric, content);
        ReadKind(archive, "quilt.mod.json", ParseQuilt, content);
        ReadKind(archive, "META-INF/neoforge.mods.toml", text => ParseToml(text, "neoforge"), content);
        ReadKind(archive, "META-INF/mods.toml", text => ParseToml(text, "forge"), content);

        string manifestVersion = ReadManifestVersion(archive);
        if (manifestVersion.Length > 0)
        {
            foreach (ModMetadata mod in content.Mods) ResolveFileJarVersion(mod, manifestVersion);
        }

        if (depth < MaxNesting)
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string name = entry.FullName.Replace('\\', '/');
                if (!name.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)) continue;
                if (!name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
                if (!name.StartsWith("META-INF/jars/", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith("META-INF/jarjar/", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using Stream nestedStream = entry.Open();
                    using var nestedArchive = new ZipArchive(nestedStream, ZipArchiveMode.Read);
                    ModJarContent nested = ReadArchive(nestedArchive, depth + 1);
                    content.NestedMods.AddRange(nested.Mods);
                    content.NestedMods.AddRange(nested.NestedMods);
                }
                catch (Exception)
                {
                    // 内嵌 jar 只用于满足依赖；损坏时静默跳过，不影响外层模组。
                }
            }
        }

        return content;
    }

    private static void ReadKind(
        ZipArchive archive,
        string entryName,
        Func<string, List<ModMetadata>> parser,
        ModJarContent content)
    {
        ZipArchiveEntry? entry = FindEntry(archive, entryName);
        if (entry is null) return;
        content.HasMetadataFile = true;

        string text;
        try
        {
            using Stream stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            content.Invalid.Add(new ModMetadataError(entryName, ShortMessage(ex)));
            return;
        }

        try
        {
            List<ModMetadata> mods = parser(text);
            if (mods.Count == 0)
            {
                content.Invalid.Add(new ModMetadataError(entryName, "没有找到模组声明"));
                return;
            }
            content.Mods.AddRange(mods);
        }
        catch (Exception ex)
        {
            content.Invalid.Add(new ModMetadataError(entryName, ShortMessage(ex)));
        }
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string name)
    {
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.Equals(entry.FullName.Replace('\\', '/'), name, StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return null;
    }

    private const string JarVersionPlaceholder = "${file.jarVersion}";

    /// <summary>
    /// 读取 META-INF/MANIFEST.MF 的 Implementation-Version（Forge/NeoForge 的 ${file.jarVersion} 占位符来源）。
    /// 清单缺失或损坏时返回空串，占位符保留原样并交给版本判断当作「无法判断」，不产生误报。
    /// </summary>
    private static string ReadManifestVersion(ZipArchive archive)
    {
        ZipArchiveEntry? entry = FindEntry(archive, "META-INF/MANIFEST.MF");
        if (entry is null) return "";
        try
        {
            using Stream stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string text = reader.ReadToEnd();

            var logical = new List<string>();
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0) continue;
                if (line[0] == ' ' && logical.Count > 0)
                {
                    logical[^1] += line[1..];
                    continue;
                }
                logical.Add(line);
            }

            foreach (string line in logical)
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                if (!line[..colon].Trim().Equals("Implementation-Version", StringComparison.OrdinalIgnoreCase)) continue;
                string version = line[(colon + 1)..].Trim();
                return version.Length > 200 ? version[..200] : version;
            }
        }
        catch (Exception)
        {
            // 清单损坏或缺失时保留占位符，版本比较会按「无法判断」处理。
        }
        return "";
    }

    private static void ResolveFileJarVersion(ModMetadata mod, string jarVersion)
    {
        if (mod.Version.Contains(JarVersionPlaceholder, StringComparison.OrdinalIgnoreCase))
            mod.Version = mod.Version.Replace(JarVersionPlaceholder, jarVersion, StringComparison.OrdinalIgnoreCase);
        Resolve(mod.Depends);
        Resolve(mod.Breaks);

        void Resolve(List<ModDependency> dependencies)
        {
            for (int i = 0; i < dependencies.Count; i++)
            {
                ModDependency dependency = dependencies[i];
                if (!dependency.VersionRange.Contains(JarVersionPlaceholder, StringComparison.OrdinalIgnoreCase)) continue;
                dependencies[i] = dependency with
                {
                    VersionRange = dependency.VersionRange.Replace(JarVersionPlaceholder, jarVersion, StringComparison.OrdinalIgnoreCase),
                };
            }
        }
    }

    private static string ShortMessage(Exception ex)
    {
        string message = (ex.Message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return message.Length > 200 ? message[..200] : message;
    }

    // ---------------- fabric.mod.json / quilt.mod.json ----------------

    private static List<ModMetadata> ParseFabric(string text)
    {
        using JsonDocument doc = JsonDocument.Parse(text);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("fabric.mod.json 不是 JSON 对象");

        string id = JsonString(root, "id");
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("fabric.mod.json 缺少 id");

        var mod = new ModMetadata
        {
            Kind = "fabric",
            ModId = id.Trim(),
            Name = JsonString(root, "name"),
            Version = JsonString(root, "version"),
        };

        foreach (string provided in JsonStringList(root, "provides"))
        {
            if (!string.IsNullOrWhiteSpace(provided)) mod.Provides.Add(provided.Trim());
        }

        ReadFabricDependencyMap(root, "depends", required: true, breaks: false, mod);
        ReadFabricDependencyMap(root, "recommends", required: false, breaks: false, mod);
        ReadFabricDependencyMap(root, "suggests", required: false, breaks: false, mod);
        ReadFabricDependencyMap(root, "breaks", required: false, breaks: true, mod);
        return [mod];
    }

    private static void ReadFabricDependencyMap(
        JsonElement root,
        string property,
        bool required,
        bool breaks,
        ModMetadata mod)
    {
        if (!TryGetProperty(root, property, out JsonElement map)) return;
        if (map.ValueKind != JsonValueKind.Object) return;

        foreach (JsonProperty prop in map.EnumerateObject())
        {
            string id = prop.Name.Trim();
            if (id.Length == 0) continue;
            string range = ReadRangeValue(prop.Value);
            if (breaks) mod.Breaks.Add(new ModDependency(id, range, false));
            else mod.Depends.Add(new ModDependency(id, range, !required));
        }
    }

    private static List<ModMetadata> ParseQuilt(string text)
    {
        using JsonDocument doc = JsonDocument.Parse(text);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetProperty(root, "quilt_loader", out JsonElement loader) ||
            loader.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("quilt.mod.json 缺少 quilt_loader");
        }

        string id = JsonString(loader, "id");
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("quilt.mod.json 缺少 id");

        var mod = new ModMetadata
        {
            Kind = "quilt",
            ModId = id.Trim(),
            Name = JsonString(loader, "name"),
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
                    if (!string.IsNullOrWhiteSpace(provided)) mod.Provides.Add(provided.Trim());
                }
            }
        }

        ReadQuiltDependencyList(loader, "depends", breaks: false, mod);
        ReadQuiltDependencyList(loader, "breaks", breaks: true, mod);
        return [mod];
    }

    private static void ReadQuiltDependencyList(JsonElement loader, string property, bool breaks, ModMetadata mod)
    {
        if (!TryGetProperty(loader, property, out JsonElement list)) return;

        if (list.ValueKind == JsonValueKind.Object)
        {
            // 少数 Quilt 模组沿用 fabric 的 map 写法，宽容处理。
            foreach (JsonProperty prop in list.EnumerateObject())
            {
                string id = prop.Name.Trim();
                if (id.Length == 0) continue;
                string range = ReadRangeValue(prop.Value);
                if (breaks) mod.Breaks.Add(new ModDependency(id, range, false));
                else mod.Depends.Add(new ModDependency(id, range, false));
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
                if (breaks) mod.Breaks.Add(new ModDependency(id.Trim(), "*", false));
                else mod.Depends.Add(new ModDependency(id.Trim(), "*", false));
                continue;
            }

            if (item.ValueKind != JsonValueKind.Object) continue;

            string depId = JsonString(item, "id");
            if (string.IsNullOrWhiteSpace(depId)) continue;

            string range = "*";
            if (TryGetProperty(item, "versions", out JsonElement versions))
                range = ReadRangeValue(versions);
            else if (TryGetProperty(item, "version", out JsonElement singleVersion))
                range = ReadRangeValue(singleVersion);

            bool optional = false;
            if (TryGetProperty(item, "optional", out JsonElement optionalElement) &&
                optionalElement.ValueKind == JsonValueKind.True)
            {
                optional = true;
            }

            if (breaks) mod.Breaks.Add(new ModDependency(depId.Trim(), range, false));
            else mod.Depends.Add(new ModDependency(depId.Trim(), range, optional));
        }
    }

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
                return (value.GetString() ?? "").Trim();
            case JsonValueKind.Array:
                var parts = new List<string>();
                foreach (JsonElement item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string part = (item.GetString() ?? "").Trim();
                        if (part.Length > 0) parts.Add(part);
                    }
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

    private static List<ModMetadata> ParseToml(string text, string kind)
    {
        List<TomlBlock> blocks = ParseTomlBlocks(text);
        var mods = new List<ModMetadata>();

        foreach (TomlBlock block in blocks)
        {
            if (!block.Name.Equals("mods", StringComparison.OrdinalIgnoreCase)) continue;
            string id = TomlValue(block, "modId");
            if (string.IsNullOrWhiteSpace(id)) continue;

            mods.Add(new ModMetadata
            {
                Kind = kind,
                ModId = id.Trim(),
                Name = TomlValue(block, "displayName"),
                Version = TomlValue(block, "version"),
            });
        }

        if (mods.Count == 0) throw new InvalidDataException("mods.toml 缺少 [[mods]] 的 modId");

        foreach (TomlBlock block in blocks)
        {
            if (!block.Name.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase)) continue;
            string ownerId = block.Name["dependencies.".Length..].Trim().Trim('"', '\'');
            ModMetadata? owner = mods.FirstOrDefault(m =>
                string.Equals(m.ModId, ownerId, StringComparison.OrdinalIgnoreCase));
            if (owner is null) continue;

            string depId = TomlValue(block, "modId");
            if (string.IsNullOrWhiteSpace(depId)) continue;

            string side = TomlValue(block, "side");
            if (string.Equals(side, "SERVER", StringComparison.OrdinalIgnoreCase)) continue;

            string range = TomlValue(block, "versionRange");
            if (string.IsNullOrWhiteSpace(range)) range = "*";

            string type = TomlValue(block, "type").ToLowerInvariant();
            bool breaks = type is "incompatible" or "discouraged";
            bool optional = type == "optional";
            if (string.Equals(TomlValue(block, "mandatory"), "false", StringComparison.OrdinalIgnoreCase))
                optional = true;

            if (breaks) owner.Breaks.Add(new ModDependency(depId.Trim(), range, false));
            else owner.Depends.Add(new ModDependency(depId.Trim(), range, optional));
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
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;

            string key = line[..eq].Trim();
            string raw = line[(eq + 1)..].Trim();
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
}

/// <summary>
/// 轻量版本比较：数字段逐位比较（缺失补 0），无后缀的正式版高于带后缀的预发布版。
/// 只用于本地静态体检的提示，不参与启动决策。
/// </summary>
internal static class ModVersion
{
    public static int Compare(string left, string right)
    {
        Parse(left, out int[] a, out string apre);
        Parse(right, out int[] b, out string bpre);

        int max = Math.Max(a.Length, b.Length);
        for (int i = 0; i < max; i++)
        {
            int x = i < a.Length ? a[i] : 0;
            int y = i < b.Length ? b[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }

        return ComparePre(apre, bpre);
    }

    private static void Parse(string text, out int[] nums, out string pre)
    {
        if (TryParse(text, out nums, out pre)) return;

        // 宽松回退解析：Compare 的调用方已先通过 TryParse 校验，这里只防御性保留旧行为。
        string v = (text ?? "").Trim();
        if (v.Length > 1 && (v[0] == 'v' || v[0] == 'V') && char.IsDigit(v[1])) v = v[1..];

        int plus = v.IndexOf('+');
        if (plus >= 0) v = v[..plus];

        int dash = v.IndexOf('-');
        string main = dash >= 0 ? v[..dash] : v;
        pre = dash >= 0 ? v[(dash + 1)..].Trim() : "";

        string[] parts = main.Split('.', StringSplitOptions.RemoveEmptyEntries);
        nums = new int[Math.Max(1, parts.Length)];
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i].Trim();
            int digits = 0;
            while (digits < p.Length && char.IsDigit(p[digits])) digits++;
            if (digits > 0 &&
                int.TryParse(p[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out int number))
            {
                nums[i] = number;
            }
        }
    }

    /// <summary>
    /// 把字符串解析成可比较的数字版本。接受 v1.2.3、1.2、1.2.3-beta.1、1.2.3+build；
    /// 拒绝 ${file.jarVersion}、mc1.20.1-1.0.0、1.20.1-1.20.4 等无法确定顺序的写法，
    /// 调用方据此返回「无法判断」，避免把未知版本当 0.0 参与比较而误报。
    /// </summary>
    public static bool TryParse(string? text, out int[] nums, out string pre)
    {
        nums = [];
        pre = "";
        string v = (text ?? "").Trim();
        if (v.Length == 0) return false;
        if (v.Length > 1 && (v[0] == 'v' || v[0] == 'V') && char.IsDigit(v[1])) v = v[1..];

        int plus = v.IndexOf('+');
        if (plus >= 0) v = v[..plus];
        if (v.Length == 0) return false;

        int dash = v.IndexOf('-');
        string main = dash >= 0 ? v[..dash] : v;
        string suffix = dash >= 0 ? v[(dash + 1)..].Trim() : "";

        string[] parts = main.Split('.');
        if (parts.Length == 0) return false;
        var values = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0) return false;
            for (int c = 0; c < part.Length; c++)
            {
                if (part[c] < '0' || part[c] > '9') return false;
            }
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int number)) return false;
            values[i] = number;
        }

        // 1.20.1-1.20.4 这类把适用 MC 范围写进 version 的写法不是预发布标签，不能当 SemVer 比较。
        if (suffix.Contains('.') && suffix.Split('.').All(part => part.Length > 0 && part.All(char.IsDigit)))
            return false;

        nums = values;
        pre = suffix;
        return true;
    }

    private static int ComparePre(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0)
        {
            if (a.Length == 0 && b.Length == 0) return 0;
            return a.Length == 0 ? 1 : -1;
        }

        string[] pa = a.Split(['.', '-'], StringSplitOptions.RemoveEmptyEntries);
        string[] pb = b.Split(['.', '-'], StringSplitOptions.RemoveEmptyEntries);
        int max = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < max; i++)
        {
            if (i >= pa.Length) return -1;
            if (i >= pb.Length) return 1;

            bool aNum = int.TryParse(pa[i], NumberStyles.None, CultureInfo.InvariantCulture, out int x);
            bool bNum = int.TryParse(pb[i], NumberStyles.None, CultureInfo.InvariantCulture, out int y);
            if (aNum && bNum)
            {
                if (x != y) return x < y ? -1 : 1;
                continue;
            }
            if (aNum != bNum) return aNum ? -1 : 1;

            int c = string.Compare(pa[i], pb[i], StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c < 0 ? -1 : 1;
        }
        return 0;
    }
}

/// <summary>
/// 版本区间匹配：同时支持 Fabric / Quilt 的谓词语法（>=、~、^、x/*、空格 AND、|| OR）
/// 与 Forge / NeoForge 的 Maven 区间语法（[1.20,1.21)、[1.0]、并集）。
/// 无法理解时返回 false（调用方视为「无法判断」，不产生误报）。
/// </summary>
internal static class ModVersionRange
{
    private static readonly Regex MavenPart = new(@"[\[\(][^\]\)]*[\])]", RegexOptions.Compiled);

    public static bool TryMatch(string? range, string? version, out bool matched)
    {
        matched = false;
        string r = (range ?? "").Trim();
        string v = (version ?? "").Trim();

        if (r.Length == 0 || r == "*") { matched = true; return true; }
        if (v.Length == 0) return false;
        // 无法解析的已安装版本（占位符、mc1.20.1-1.0.0、1.20.1-1.20.4 等）无法判断，不参与匹配。
        if (!ModVersion.TryParse(v, out _, out _)) return false;

        if (r[0] == '[' || r[0] == '(') return TryMatchMaven(r, v, out matched);
        return TryMatchExpression(r, v, out matched);
    }

    private static bool TryMatchExpression(string range, string version, out bool matched)
    {
        matched = false;
        bool anyValidAlternative = false;

        foreach (string alt in range.Split("||", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] terms = alt.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (terms.Length == 0) continue;

            bool alternativeMatches = true;
            bool alternativeValid = true;
            foreach (string term in terms)
            {
                if (!TryMatchTerm(term, version, out bool termMatches))
                {
                    alternativeValid = false;
                    break;
                }
                if (!termMatches) alternativeMatches = false;
            }

            if (!alternativeValid) continue;
            anyValidAlternative = true;
            if (alternativeMatches) { matched = true; return true; }
        }

        return anyValidAlternative;
    }

    private static bool TryMatchTerm(string term, string version, out bool matched)
    {
        matched = false;
        string t = term.Trim();
        if (t.Length == 0) return false;
        if (t == "*") { matched = true; return true; }

        int i = 0;
        while (i < t.Length && (t[i] is '>' or '<' or '=' or '^' or '~')) i++;
        string op = t[..i];
        string rest = t[i..].Trim();
        if (rest.Length == 0) return false;

        if (op.Length > 1 && op is not (">=" or "<=")) return false;

        if (IsWildcard(rest))
        {
            if (op.Length != 0 && op != "=") return false;
            matched = MatchesWildcard(rest, version);
            return true;
        }

        // 区间端点同样必须能解析，否则（如 >=${file.jarVersion}）按「无法判断」跳过。
        if (!ModVersion.TryParse(rest, out _, out _)) return false;

        int comparison = ModVersion.Compare(version, rest);
        switch (op)
        {
            case "":
            case "=":
                matched = comparison == 0;
                return true;
            case ">":
                matched = comparison > 0;
                return true;
            case ">=":
                matched = comparison >= 0;
                return true;
            case "<":
                matched = comparison < 0;
                return true;
            case "<=":
                matched = comparison <= 0;
                return true;
            case "~":
                matched = comparison >= 0 && ModVersion.Compare(version, TildeUpper(rest)) < 0;
                return true;
            case "^":
                matched = comparison >= 0 && ModVersion.Compare(version, CaretUpper(rest)) < 0;
                return true;
            default:
                return false;
        }
    }

    private static bool IsWildcard(string text) =>
        text.Contains('*') ||
        text.Split('.').Any(part => part.Equals("x", StringComparison.OrdinalIgnoreCase));

    private static bool MatchesWildcard(string pattern, string version)
    {
        string[] segments = pattern.Split('.');
        int fixedCount = 0;
        while (fixedCount < segments.Length &&
               !segments[fixedCount].Equals("x", StringComparison.OrdinalIgnoreCase) &&
               segments[fixedCount] != "*")
        {
            fixedCount++;
        }
        if (fixedCount == 0) return true;

        string[] actual = version.Split('.');
        if (actual.Length < fixedCount) return false;

        for (int i = 0; i < fixedCount; i++)
        {
            if (!TryLeadingNumber(segments[i], out int expected) || !TryLeadingNumber(actual[i], out int got))
                return false;
            if (expected != got) return false;
        }
        return true;
    }

    private static bool TryLeadingNumber(string text, out int number)
    {
        number = 0;
        int digits = 0;
        while (digits < text.Length && char.IsDigit(text[digits])) digits++;
        if (digits == 0) return false;
        return int.TryParse(text[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static string TildeUpper(string version)
    {
        if (!ModVersion.TryParse(version, out int[] parts, out _)) return "0.0.0";
        if (parts.Length >= 2) return $"{parts[0]}.{parts[1] + 1}.0";
        return $"{parts[0] + 1}.0.0";
    }

    private static string CaretUpper(string version)
    {
        if (!ModVersion.TryParse(version, out int[] parts, out _)) return "0.0.0";
        if (parts[0] > 0 || parts.Length == 1) return $"{parts[0] + 1}.0.0";
        if (parts.Length >= 2 && parts[1] > 0) return $"0.{parts[1] + 1}.0";
        if (parts.Length >= 3) return $"0.0.{parts[2] + 1}";
        return "0.1.0";
    }

    private static bool TryMatchMaven(string range, string version, out bool matched)
    {
        matched = false;
        MatchCollection matches = MavenPart.Matches(range);
        if (matches.Count == 0) return false;

        bool anyValid = false;
        foreach (Match match in matches)
        {
            if (!TryMatchMavenPart(match.Value, version, out bool partMatches)) continue;
            anyValid = true;
            if (partMatches) { matched = true; return true; }
        }
        return anyValid;
    }

    private static bool TryMatchMavenPart(string bound, string version, out bool matched)
    {
        matched = false;
        if (bound.Length < 2) return false;

        char open = bound[0];
        char close = bound[^1];
        string body = bound[1..^1];

        if (!body.Contains(','))
        {
            string exact = body.Trim();
            if (exact.Length == 0 || exact.Contains('-') && exact.StartsWith("soft", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!ModVersion.TryParse(exact, out _, out _)) return false;
            matched = ModVersion.Compare(version, exact) == 0;
            return true;
        }

        string[] pieces = body.Split(',', 2);
        string low = pieces[0].Trim();
        string high = pieces[1].Trim();
        if (pieces.Length < 2) return false;
        if (low.Length == 0 && high.Length == 0) return false;

        if (low.Length > 0 && !ModVersion.TryParse(low, out _, out _)) return false;
        if (high.Length > 0 && !ModVersion.TryParse(high, out _, out _)) return false;

        bool ok = true;
        if (low.Length > 0)
        {
            int c = ModVersion.Compare(version, low);
            ok &= open == '[' ? c >= 0 : c > 0;
        }
        if (high.Length > 0)
        {
            int c = ModVersion.Compare(version, high);
            ok &= close == ']' ? c <= 0 : c < 0;
        }

        matched = ok;
        return true;
    }
}
