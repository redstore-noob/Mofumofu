using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MofuCore.Tools;

/// <summary>模组元数据里描述「支持哪些 Minecraft 版本」的那份文件属于哪种加载器。</summary>
public enum ModMetadataKind
{
    Unknown,
    Fabric,
    Quilt,
    Forge,
    NeoForge
}

/// <summary>模组当前的 Minecraft 版本依赖信息。</summary>
/// <param name="Kind">元数据种类。</param>
/// <param name="EntryName">jar 内的元数据条目名。</param>
/// <param name="MinecraftVersion">当前写着的版本范围原文（JSON 里的 > 之类转义已还原）；没写就是 null。</param>
/// <param name="OtherDependencies">同一份 depends 里其它依赖项的「键 = 值」列表，仅用于界面展示。</param>
public sealed record ModVersionInfo(
    ModMetadataKind Kind,
    string EntryName,
    string? MinecraftVersion,
    IReadOnlyList<string> OtherDependencies);

/// <summary>一次修改的结果。</summary>
/// <param name="Success">是否成功写出新 jar。</param>
/// <param name="Message">给界面显示的说明。</param>
/// <param name="OldVersion">修改前的版本范围。</param>
/// <param name="NewVersion">修改后的版本范围。</param>
/// <param name="OutputPath">输出 jar 路径。</param>
public sealed record ModVersionPatchResult(
    bool Success,
    string Message,
    string? OldVersion,
    string? NewVersion,
    string? OutputPath);

/// <summary>
/// 把模组 jar 里「支持的 Minecraft 版本」那一串版本范围改掉，其余内容原样保留。
///
/// 做法来自 MC 百科教程《如何正确修改模组支持游戏版本/模组加载器版本/依赖模组版本》
/// （https://www.mcmod.cn/post/5173.html）：用解压软件打开 jar，改 fabric.mod.json 里
/// depends.minecraft 的版本范围，再重新压成 jar。这里只是把这一步自动化。
///
/// 注意：<see cref="Disclaimer"/>——只改字符串，不改代码，不保证模组真的能跑。
/// </summary>
public static class ModVersionPatcher
{
    /// <summary>必须原样展示给用户的免责说明。</summary>
    public const string Disclaimer = "本功能仅对mod对应的Minecraft版本作字符串修改，不保证可用";

    private const string FabricEntry = "fabric.mod.json";
    private const string QuiltEntry = "quilt.mod.json";
    private const string ForgeEntry = "META-INF/mods.toml";
    private const string NeoForgeEntry = "META-INF/neoforge.mods.toml";

    /// <summary>元数据条目名（大小写不敏感）→ 加载器种类。</summary>
    private static readonly (string Entry, ModMetadataKind Kind)[] MetadataEntries =
    {
        (FabricEntry, ModMetadataKind.Fabric),
        (QuiltEntry, ModMetadataKind.Quilt),
        (NeoForgeEntry, ModMetadataKind.NeoForge),
        (ForgeEntry, ModMetadataKind.Forge),
    };

    /// <summary>mods.toml 里的一段依赖声明：Forge / NeoForge 标准的 [[dependencies.xxx]] 以及等价的单表 [dependencies.xxx]。</summary>
    private static readonly Regex TomlDependencyBlock = new(
        @"(?ms)^[ \t]*(?:\[\[dependencies\.[^\]\r\n]+\]\]|\[dependencies\.[^\]\r\n]+\])[ \t]*(?:#[^\r\n]*)?\r?$(?<body>.*?)(?=^[ \t]*\[|\z)");

    private static readonly Regex TomlModId = new(
        @"(?m)^[ \t]*modId[ \t]*=[ \t]*[""']?(?<id>[^""'#\r\n]+?)[""']?[ \t]*(?:#[^\r\n]*)?\r?$");

    private static readonly Regex TomlVersionRange = new(
        @"(?m)^(?<head>[ \t]*versionRange[ \t]*=[ \t]*)(?<quote>[""'])(?<value>[^""'\r\n]*)(?<tail>\k<quote>)(?<trailing>[ \t]*(?:#[^\r\n]*)?)(?<eol>\r?)$");

    /// <summary>读出 jar 里的 Minecraft 版本依赖；没有可识别的元数据时返回 null。</summary>
    public static ModVersionInfo? Inspect(string jarPath)
    {
        if (string.IsNullOrWhiteSpace(jarPath)) throw new ArgumentException("jar 路径不能为空。", nameof(jarPath));
        if (!File.Exists(jarPath)) throw new FileNotFoundException("找不到模组文件。", jarPath);

        using ZipArchive archive = ZipFile.OpenRead(jarPath);
        ZipArchiveEntry? entry = FindMetadataEntry(archive, out ModMetadataKind kind);
        if (entry is null) return null;

        string text = ReadText(entry);
        return kind switch
        {
            ModMetadataKind.Fabric or ModMetadataKind.Quilt => InspectJson(kind, entry.FullName, text),
            _ => InspectToml(kind, entry.FullName, text)
        };
    }

    /// <summary>把 jar 复制一份，只替换元数据里的 Minecraft 版本范围。</summary>
    public static ModVersionPatchResult Patch(string jarPath, string outputPath, string newVersion)
    {
        if (string.IsNullOrWhiteSpace(jarPath)) throw new ArgumentException("jar 路径不能为空。", nameof(jarPath));
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("输出路径不能为空。", nameof(outputPath));
        if (!File.Exists(jarPath)) throw new FileNotFoundException("找不到模组文件。", jarPath);

        string? validation = ValidateVersion(newVersion);
        if (validation is not null) return new ModVersionPatchResult(false, validation, null, null, null);

        if (string.Equals(Path.GetFullPath(jarPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
        {
            return new ModVersionPatchResult(false, "输出路径不能和原文件相同——原文件会被覆盖，请换一个文件名。", null, null, null);
        }

        using ZipArchive source = ZipFile.OpenRead(jarPath);
        ZipArchiveEntry? metadata = FindMetadataEntry(source, out ModMetadataKind kind);
        if (metadata is null)
        {
            return new ModVersionPatchResult(false,
                "这个 jar 里没有 fabric.mod.json / quilt.mod.json / META-INF/mods.toml / META-INF/neoforge.mods.toml，无法判断它的版本依赖。",
                null, null, null);
        }

        byte[] originalBytes = ReadEntryBytes(metadata);
        bool hasBom = HasUtf8Bom(originalBytes);
        string original = DecodeText(originalBytes);
        string patched;
        string? oldVersion;
        try
        {
            patched = kind switch
            {
                ModMetadataKind.Fabric or ModMetadataKind.Quilt => PatchJsonText(original, newVersion, out oldVersion),
                _ => PatchTomlText(original, newVersion, out oldVersion)
            };
        }
        catch (InvalidDataException ex)
        {
            return new ModVersionPatchResult(false, ex.Message, null, null, null);
        }

        if (oldVersion is null)
        {
            return new ModVersionPatchResult(false,
                "元数据里没有写 Minecraft 版本依赖，本工具只修改已有的版本字符串，不会新增依赖项。",
                null, null, null);
        }

        string? directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        byte[] patchedBytes = new UTF8Encoding(hasBom).GetBytes(patched);

        using (FileStream outStream = File.Create(outputPath))
        using (ZipArchive destination = new(outStream, ZipArchiveMode.Create))
        {
            foreach (ZipArchiveEntry entry in source.Entries)
            {
                ZipArchiveEntry copy = destination.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                try
                {
                    copy.LastWriteTime = entry.LastWriteTime;
                }
                catch (ArgumentOutOfRangeException)
                {
                    // 少数 jar 的时间戳落在 DOS 时间范围之外，保持默认即可
                }

                using Stream target = copy.Open();
                if (string.Equals(entry.FullName, metadata.FullName, StringComparison.OrdinalIgnoreCase))
                {
                    target.Write(patchedBytes, 0, patchedBytes.Length);
                }
                else
                {
                    using Stream from = entry.Open();
                    from.CopyTo(target);
                }
            }
        }

        return new ModVersionPatchResult(true,
            $"已生成：{outputPath}（{oldVersion} → {newVersion}）。{Disclaimer}。",
            oldVersion, newVersion, outputPath);
    }

    /// <summary>版本字符串基本校验：不能为空，不能带引号 / 换行（会破坏 JSON / TOML）。</summary>
    public static string? ValidateVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "请填写目标版本范围。";
        if (version.IndexOfAny(new[] { '"', '\'', '\r', '\n' }) >= 0)
        {
            return "版本范围里不能有引号或换行。";
        }

        return null;
    }

    // ---------------- 纯文本处理（不碰磁盘，方便单测） ----------------

    /// <summary>读 JSON 元数据（fabric.mod.json / quilt.mod.json）里的 minecraft 依赖。</summary>
    public static ModVersionInfo InspectJson(ModMetadataKind kind, string entryName, string text)
    {
        JsonObject root = ParseJson(text);
        List<string> others = new();
        string? minecraft = null;

        if (root["depends"] is JsonObject depends)
        {
            foreach (KeyValuePair<string, JsonNode?> pair in depends)
            {
                string value = DescribeValue(pair.Value);
                if (string.Equals(pair.Key, "minecraft", StringComparison.OrdinalIgnoreCase))
                {
                    minecraft = value;
                }
                else
                {
                    others.Add($"{pair.Key} = {value}");
                }
            }
        }
        else if (root["quilt_loader"] is JsonObject quiltLoader &&
                 quiltLoader["depends"] is JsonArray quiltDepends)
        {
            // 真实 quilt.mod.json 的依赖在 quilt_loader.depends 数组里：{ "id": "minecraft", "versions": ">=1.20" }。
            foreach (JsonNode? node in quiltDepends)
            {
                if (node is not JsonObject dependency) continue;
                string id = QuiltDependencyId(dependency);
                if (id.Length == 0) continue;

                string value = DescribeQuiltRange(dependency);
                if (string.Equals(id, "minecraft", StringComparison.OrdinalIgnoreCase))
                {
                    minecraft = value;
                }
                else
                {
                    others.Add($"{id} = {value}");
                }
            }
        }

        return new ModVersionInfo(kind, entryName, minecraft, others);
    }

    /// <summary>
    /// 改 JSON 元数据里 depends.minecraft 的版本范围，返回新的 JSON 文本。
    /// 原本是数组时改成只含新版本的单元素数组（数组里每一项都是「或」关系，保留多项没有意义）。
    /// </summary>
    public static string PatchJsonText(string text, string newVersion, out string? oldVersion)
    {
        string? validation = ValidateVersion(newVersion);
        if (validation is not null) throw new InvalidDataException(validation);

        JsonObject root = ParseJson(text);
        if (root["depends"] is not JsonObject depends)
        {
            if (root["quilt_loader"] is JsonObject quiltLoader && quiltLoader["depends"] is JsonArray quiltDepends)
            {
                JsonObject? minecraft = null;
                foreach (JsonNode? node in quiltDepends)
                {
                    if (node is JsonObject dependency &&
                        string.Equals(QuiltDependencyId(dependency), "minecraft", StringComparison.OrdinalIgnoreCase))
                    {
                        minecraft = dependency;
                        break;
                    }
                }

                if (minecraft is null)
                {
                    oldVersion = null;
                    throw new InvalidDataException("quilt_loader.depends 里没有 minecraft 这一项。");
                }

                oldVersion = DescribeQuiltRange(minecraft);
                // Quilt 依赖项使用 versions（字符串或数组）；数组里每一项都是「或」关系，直接替换为单个新版本。
                minecraft["versions"] = JsonValue.Create(newVersion);
                minecraft.Remove("version");
                return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            }

            oldVersion = null;
            throw new InvalidDataException("元数据里没有 depends 字段，无法定位 Minecraft 版本依赖。");
        }

        string? key = null;
        JsonNode? current = null;
        foreach (KeyValuePair<string, JsonNode?> pair in depends)
        {
            if (!string.Equals(pair.Key, "minecraft", StringComparison.OrdinalIgnoreCase)) continue;
            key = pair.Key;
            current = pair.Value;
            break;
        }

        if (key is null)
        {
            oldVersion = null;
            throw new InvalidDataException("depends 里没有 minecraft 这一项。");
        }

        oldVersion = DescribeValue(current);
        // 用原来的键名写回去，保持大小写；数组改成只含新版本的单元素数组
        depends[key] = current is JsonArray ? new JsonArray(newVersion) : JsonValue.Create(newVersion);

        // 保留原有的键顺序：JsonObject 改值不会挪位置
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>读 TOML 元数据（mods.toml / neoforge.mods.toml）里 modId = "minecraft" 那段的 versionRange。</summary>
    public static ModVersionInfo InspectToml(ModMetadataKind kind, string entryName, string text)
    {
        string? minecraft = null;
        List<string> others = new();

        foreach (Match block in TomlDependencyBlock.Matches(text))
        {
            string body = block.Groups["body"].Value;
            Match id = TomlModId.Match(body);
            if (!id.Success) continue;

            string modId = id.Groups["id"].Value.Trim();
            Match range = TomlVersionRange.Match(body);
            string value = range.Success ? range.Groups["value"].Value : "（未写 versionRange）";

            if (string.Equals(modId, "minecraft", StringComparison.OrdinalIgnoreCase))
            {
                minecraft ??= value;
            }
            else
            {
                others.Add($"{modId} = {value}");
            }
        }

        return new ModVersionInfo(kind, entryName, minecraft, others);
    }

    /// <summary>改 TOML 元数据里 modId = "minecraft" 那段的 versionRange，其余文本逐字保留。</summary>
    public static string PatchTomlText(string text, string newVersion, out string? oldVersion)
    {
        string? validation = ValidateVersion(newVersion);
        if (validation is not null) throw new InvalidDataException(validation);

        // out 参数不能进 lambda，先用局部变量记，循环结束后再回填
        string? found = null;
        bool patched = false;

        string result = TomlDependencyBlock.Replace(text, match =>
        {
            string body = match.Groups["body"].Value;
            Match id = TomlModId.Match(body);
            if (!id.Success || !string.Equals(id.Groups["id"].Value.Trim(), "minecraft", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            Match range = TomlVersionRange.Match(body);
            if (!range.Success) return match.Value;

            found ??= range.Groups["value"].Value;
            patched = true;
            string newBody = TomlVersionRange.Replace(body, foundRange =>
                foundRange.Groups["head"].Value + foundRange.Groups["quote"].Value + newVersion +
                foundRange.Groups["tail"].Value + foundRange.Groups["trailing"].Value + foundRange.Groups["eol"].Value, 1);
            return match.Value.Replace(body, newBody);
        });

        oldVersion = found;
        if (!patched)
        {
            throw new InvalidDataException("没有找到 modId = \"minecraft\" 且写了 versionRange 的依赖段。");
        }

        return result;
    }

    // ---------------- 内部工具 ----------------

    private static JsonObject ParseJson(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject
                   ?? throw new InvalidDataException("元数据不是 JSON 对象。");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"元数据 JSON 解析失败：{ex.Message}", ex);
        }
    }

    private static string DescribeValue(JsonNode? node) => node switch
    {
        null => "null",
        JsonArray array => string.Join(" 或 ", array.Select(item => item?.ToString() ?? "null")),
        _ => node.ToString()
    };

    private static string QuiltDependencyId(JsonObject dependency)
    {
        return dependency["id"] is JsonNode idNode && idNode is JsonValue idValue && idValue.TryGetValue<string>(out string? id)
            ? (id ?? string.Empty).Trim()
            : string.Empty;
    }

    private static string DescribeQuiltRange(JsonObject dependency)
    {
        if (dependency["versions"] is JsonNode versions) return DescribeValue(versions);
        if (dependency["version"] is JsonNode single) return DescribeValue(single);
        return "*";
    }

    private static ZipArchiveEntry? FindMetadataEntry(ZipArchive archive, out ModMetadataKind kind)
    {
        foreach ((string name, ModMetadataKind candidate) in MetadataEntries)
        {
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(item =>
                string.Equals(item.FullName, name, StringComparison.OrdinalIgnoreCase));
            if (entry is null) continue;

            kind = candidate;
            return entry;
        }

        kind = ModMetadataKind.Unknown;
        return null;
    }

    private static string ReadText(ZipArchiveEntry entry) => DecodeText(ReadEntryBytes(entry));

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>原文件有没有 UTF-8 BOM：写回时原样保留，避免个别加载器对编码敏感。</summary>
    private static bool HasUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

    /// <summary>解码成文本；BOM 不进字符串（JSON 解析器不接受前导 BOM）。</summary>
    private static string DecodeText(byte[] bytes) =>
        HasUtf8Bom(bytes)
            ? new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3)
            : new UTF8Encoding(false).GetString(bytes);
}
