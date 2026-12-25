using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using MofuCore.Download.ModpackFormats;

namespace MofuCore.Download.Mcbbs;

public enum McbbsFileKind
{
    Addon,
    Curse,
    Unknown,
}

/// <summary>MCBBS 整合包清单里的一个文件条目（<c>type=addon</c> 或 <c>type=curse</c>）。</summary>
public sealed class McbbsFileEntry
{
    public McbbsFileKind Kind { get; set; }

    /// <summary>清单里原始的 <c>type</c> 值；未知类型会保留下来并记警告。</summary>
    public string RawType { get; set; } = string.Empty;

    public bool Force { get; set; }

    /// <summary>addon：相对实例根目录的路径（已归一化为 <c>/</c> 分隔）。</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>addon：SHA-1（大写十六进制，可空）。</summary>
    public string? Hash { get; set; }

    public long ProjectId { get; set; }

    public long FileId { get; set; }

    /// <summary>curse：写入 <c>mods/</c> 的文件名（可空；为空时下载后按响应头/URL 推断）。</summary>
    public string? FileName { get; set; }

    public string? Url { get; set; }

    /// <summary>CurseForge 下载地址：优先清单里的 <c>url</c>，否则按 HMCL 规则拼默认地址。</summary>
    public string ResolveDownloadUrl()
    {
        if (!string.IsNullOrWhiteSpace(Url)) return Url.Trim();
        return $"https://www.curseforge.com/minecraft/mc-mods/{ProjectId}/download/{FileId}/file";
    }
}

public sealed class McbbsAddon
{
    public string Id { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
}

public sealed class McbbsOrigin
{
    public string Type { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
}

public sealed class McbbsLaunchInfo
{
    public int MinMemory { get; set; }
    public List<int> SupportJava { get; set; } = [];
    public List<string> LaunchArguments { get; set; } = [];
    public List<string> JavaArguments { get; set; } = [];
}

/// <summary>
/// MCBBS 整合包清单（<c>mcbbs.packmeta</c>，或兼容读取 <c>manifest.json</c>）。
/// 字段与 HMCL <c>McbbsModpackManifest</c> 对齐：addons 里的 <c>game</c> 给出 MC 版本，其余给出加载器版本。
/// </summary>
public sealed class McbbsManifest
{
    public const string ExpectedManifestType = "minecraftModpack";
    public const string PackMetaEntryName = "mcbbs.packmeta";
    public const string CurseManifestEntryName = "manifest.json";

    public string ManifestType { get; set; } = ExpectedManifestType;
    public int ManifestVersion { get; set; } = 2;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? FileApi { get; set; }
    public string Url { get; set; } = string.Empty;
    public bool ForceUpdate { get; set; }
    public List<McbbsOrigin> Origins { get; set; } = [];
    public List<McbbsAddon> Addons { get; set; } = [];
    public List<string> Libraries { get; set; } = [];
    public List<McbbsFileEntry> Files { get; set; } = [];
    public McbbsLaunchInfo LaunchInfo { get; set; } = new();

    /// <summary>从 <c>addons</c> 的 <c>game</c> 组件读出的 Minecraft 版本；缺失时返回空串。</summary>
    public string GameVersion =>
        Addons.FirstOrDefault(addon => string.Equals(addon.Id, "game", StringComparison.OrdinalIgnoreCase))?.Version?.Trim()
        ?? string.Empty;

    /// <summary>除 <c>game</c> 外的加载器组件（fabric / quilt / forge / neoforge / optifine…）。</summary>
    public IReadOnlyList<McbbsAddon> LoaderAddons =>
        Addons.Where(addon => !string.Equals(addon.Id, "game", StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>解析清单 JSON；格式不符合 MCBBS 约定或包含不安全路径时抛 <see cref="InvalidDataException"/>。</summary>
    public static McbbsManifest Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("MCBBS 整合包清单为空。");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"MCBBS 整合包清单不是有效的 JSON：{exception.Message}", exception);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("MCBBS 整合包清单必须是 JSON 对象。");
            }

            var manifest = new McbbsManifest
            {
                ManifestType = ReadString(root, "manifestType") ?? string.Empty,
                ManifestVersion = ReadInt(root, "manifestVersion") ?? 0,
                Name = ReadString(root, "name") ?? string.Empty,
                Version = ReadString(root, "version") ?? string.Empty,
                Author = ReadString(root, "author") ?? string.Empty,
                Description = ReadString(root, "description") ?? string.Empty,
                FileApi = ReadString(root, "fileApi"),
                Url = ReadString(root, "url") ?? string.Empty,
                ForceUpdate = ReadBool(root, "forceUpdate") ?? false,
            };

            if (!string.Equals(manifest.ManifestType, ExpectedManifestType, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"不支持的 manifestType：{manifest.ManifestType}（需要 {ExpectedManifestType}）。");
            }
            if (manifest.ManifestVersion <= 0)
            {
                throw new InvalidDataException("MCBBS 整合包清单缺少有效的 manifestVersion。");
            }

            if (!TryGetProperty(root, "origin", out JsonElement origins) && !TryGetProperty(root, "origins", out origins))
            {
                origins = default;
            }
            if (origins.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in origins.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    manifest.Origins.Add(new McbbsOrigin
                    {
                        Type = ReadString(item, "type") ?? string.Empty,
                        Id = ReadString(item, "id") ?? string.Empty,
                    });
                }
            }

            if (!TryGetProperty(root, "addons", out JsonElement addons) || addons.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("MCBBS 整合包清单缺少 addons 列表。");
            }
            foreach (JsonElement item in addons.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string id = (ReadString(item, "id") ?? string.Empty).Trim();
                string version = (ReadString(item, "version") ?? string.Empty).Trim();
                if (id.Length == 0) continue;
                manifest.Addons.Add(new McbbsAddon { Id = id, Version = version });
            }
            if (manifest.GameVersion.Length == 0)
            {
                throw new InvalidDataException("MCBBS 整合包清单的 addons 里找不到 game 版本（Minecraft 版本）。");
            }

            if (TryGetProperty(root, "libraries", out JsonElement libraries) && libraries.ValueKind == JsonValueKind.Array)
            {
                // 仅保留原始字符串库声明；Mofu 不自动安装自定义库，导入时记为警告。
                foreach (JsonElement item in libraries.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String) manifest.Libraries.Add(item.GetString() ?? string.Empty);
                }
            }

            if (!TryGetProperty(root, "files", out JsonElement files) || files.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("MCBBS 整合包清单缺少 files 列表。");
            }
            int index = 0;
            foreach (JsonElement item in files.EnumerateArray())
            {
                manifest.Files.Add(ParseFile(item, index));
                index++;
            }

            if (TryGetProperty(root, "launchInfo", out JsonElement launchInfo) && launchInfo.ValueKind == JsonValueKind.Object)
            {
                manifest.LaunchInfo.MinMemory = ReadInt(launchInfo, "minMemory") ?? 0;
                manifest.LaunchInfo.SupportJava = ReadIntArray(launchInfo, "supportJava");
                manifest.LaunchInfo.LaunchArguments = ReadStringArray(launchInfo, "launchArgument");
                manifest.LaunchInfo.JavaArguments = ReadStringArray(launchInfo, "javaArgument");
            }

            return manifest;
        }
    }

    private static McbbsFileEntry ParseFile(JsonElement item, int index)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"MCBBS 整合包清单 files[{index}] 不是对象。");
        }

        string type = (ReadString(item, "type") ?? string.Empty).Trim();
        bool force = ReadBool(item, "force") ?? false;
        if (string.Equals(type, "addon", StringComparison.OrdinalIgnoreCase))
        {
            string path = ReadString(item, "path") ?? string.Empty;
            if (!ArchivePathSafety.TryNormalizeRelativePath(path, out string normalized))
            {
                throw new InvalidDataException($"MCBBS 整合包清单 files[{index}].path 不安全：{path}");
            }
            return new McbbsFileEntry
            {
                Kind = McbbsFileKind.Addon,
                RawType = type,
                Force = force,
                Path = normalized,
                Hash = NormalizeHash(ReadString(item, "hash")),
            };
        }
        if (string.Equals(type, "curse", StringComparison.OrdinalIgnoreCase))
        {
            long projectId = ReadLong(item, "projectID") ?? 0;
            long fileId = ReadLong(item, "fileID") ?? 0;
            if (projectId <= 0 || fileId <= 0)
            {
                throw new InvalidDataException($"MCBBS 整合包清单 files[{index}] 是 curse 条目但缺少有效的 projectID / fileID。");
            }
            string? fileName = ReadString(item, "fileName");
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                if (!ArchivePathSafety.TryNormalizeRelativePath(fileName.Trim(), out string normalizedName) || normalizedName.Contains('/'))
                {
                    throw new InvalidDataException($"MCBBS 整合包清单 files[{index}].fileName 不安全：{fileName}");
                }
                fileName = normalizedName;
            }
            else
            {
                fileName = null;
            }
            string? url = ReadString(item, "url");
            if (!string.IsNullOrWhiteSpace(url) &&
                (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)))
            {
                throw new InvalidDataException($"MCBBS 整合包清单 files[{index}].url 只支持 http/https：{url}");
            }
            return new McbbsFileEntry
            {
                Kind = McbbsFileKind.Curse,
                RawType = type,
                Force = force,
                ProjectId = projectId,
                FileId = fileId,
                FileName = fileName,
                Url = string.IsNullOrWhiteSpace(url) ? null : url.Trim(),
            };
        }

        return new McbbsFileEntry
        {
            Kind = McbbsFileKind.Unknown,
            RawType = type,
            Force = force,
        };
    }

    /// <summary>序列化为 HMCL 可读的 <c>mcbbs.packmeta</c> JSON（字段顺序与 HMCL Gson 输出一致）。</summary>
    public string ToJson(bool indented = true)
    {
        var root = new JsonObject
        {
            ["manifestType"] = ManifestType,
            ["manifestVersion"] = ManifestVersion,
            ["name"] = Name,
            ["version"] = Version,
            ["author"] = Author,
            ["description"] = Description,
        };
        if (FileApi is not null) root["fileApi"] = FileApi;
        root["url"] = Url ?? string.Empty;
        root["forceUpdate"] = ForceUpdate;

        var origins = new JsonArray();
        foreach (McbbsOrigin origin in Origins)
        {
            origins.Add(new JsonObject { ["type"] = origin.Type, ["id"] = origin.Id });
        }
        root["origin"] = origins;

        var addons = new JsonArray();
        foreach (McbbsAddon addon in Addons)
        {
            addons.Add(new JsonObject { ["id"] = addon.Id, ["version"] = addon.Version });
        }
        root["addons"] = addons;

        var libraries = new JsonArray();
        foreach (string library in Libraries) libraries.Add(library);
        root["libraries"] = libraries;

        var files = new JsonArray();
        foreach (McbbsFileEntry entry in Files)
        {
            var file = new JsonObject();
            if (entry.Kind == McbbsFileKind.Addon)
            {
                file["type"] = "addon";
                file["force"] = entry.Force;
                file["path"] = entry.Path;
                if (entry.Hash is not null) file["hash"] = entry.Hash;
            }
            else if (entry.Kind == McbbsFileKind.Curse)
            {
                file["type"] = "curse";
                file["force"] = entry.Force;
                file["projectID"] = entry.ProjectId;
                file["fileID"] = entry.FileId;
                if (entry.FileName is not null) file["fileName"] = entry.FileName;
                if (entry.Url is not null) file["url"] = entry.Url;
            }
            else
            {
                continue;
            }
            files.Add(file);
        }
        root["files"] = files;

        root["settings"] = new JsonObject
        {
            ["install_mods"] = true,
            ["install_resourcepack"] = true,
        };
        root["launchInfo"] = new JsonObject
        {
            ["minMemory"] = LaunchInfo.MinMemory,
            ["supportJava"] = new JsonArray(LaunchInfo.SupportJava.Select(value => (JsonNode)JsonValue.Create(value)!).ToArray()),
            ["launchArgument"] = new JsonArray(LaunchInfo.LaunchArguments.Select(value => (JsonNode)JsonValue.Create(value)!).ToArray()),
            ["javaArgument"] = new JsonArray(LaunchInfo.JavaArguments.Select(value => (JsonNode)JsonValue.Create(value)!).ToArray()),
        };

        return root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    public override string ToString() => ToJson(false);

    internal static string? NormalizeHash(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash)) return null;
        string value = hash.Trim();
        if (value.Length != 40) return value.ToUpperInvariant();
        return value.ToUpperInvariant();
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => null,
        };
    }

    private static bool? ReadBool(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out bool parsed) => parsed,
            _ => null,
        };
    }

    private static int? ReadInt(JsonElement element, string name)
    {
        long? value = ReadLong(element, name);
        return value is null ? null : (int)Math.Clamp(value.Value, int.MinValue, int.MaxValue);
    }

    private static long? ReadLong(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number)) return number;
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out long parsed)) return parsed;
        return null;
    }

    private static List<int> ReadIntArray(JsonElement element, string name)
    {
        List<int> result = [];
        if (!TryGetProperty(element, name, out JsonElement value) || value.ValueKind != JsonValueKind.Array) return result;
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int number)) result.Add(number);
            else if (item.ValueKind == JsonValueKind.String && int.TryParse(item.GetString(), out int parsed)) result.Add(parsed);
        }
        return result;
    }

    private static List<string> ReadStringArray(JsonElement element, string name)
    {
        List<string> result = [];
        if (!TryGetProperty(element, name, out JsonElement value) || value.ValueKind != JsonValueKind.Array) return result;
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String) result.Add(item.GetString() ?? string.Empty);
            else if (item.ValueKind == JsonValueKind.Number) result.Add(item.GetRawText());
        }
        return result;
    }
}
