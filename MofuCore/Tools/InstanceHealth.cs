using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MofuCore.Tools;

/// <summary>体检结果的严重级别：Error 会让游戏加载失败，Warning 是潜在问题，Info 仅提供提示。</summary>
public enum InstanceHealthSeverity
{
    Error = 0,
    Warning = 1,
    Info = 2,
}

/// <summary>
/// 一条实例体检结论。Title / Detail / Suggestion 是默认中文文案；Args 对应 {0}… 占位，
/// 界面按 Code 查本地化词条并以 Args 填充；Files 是相关的 mods 目录内文件名。
/// </summary>
public sealed record InstanceHealthFinding
{
    public string Code { get; init; } = "";
    public InstanceHealthSeverity Severity { get; init; }
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Suggestion { get; init; } = "";
    public IReadOnlyList<string> Files { get; init; } = [];
    public IReadOnlyList<string> Args { get; init; } = [];
}

/// <summary>一次实例体检的输入快照。所有路径都由调用方解析好后传入，体检本身不读启动器配置。</summary>
public sealed record InstanceHealthRequest
{
    public string InstanceId { get; init; } = "";
    public string InstanceDirectory { get; init; } = "";
    public string ModsDirectory { get; init; } = "";
    public string Loader { get; init; } = "";
    public string MinecraftVersion { get; init; } = "";
    public bool SharedModsDirectory { get; init; }
}

/// <summary>实例体检报告。Passed 表示没有 Error 也没有 Warning（Info 不影响通过）。</summary>
public sealed record InstanceHealthReport
{
    public InstanceHealthRequest Request { get; init; } = new();
    public int ModFileCount { get; init; }
    public int RecognizedModCount { get; init; }
    public IReadOnlyList<InstanceHealthFinding> Findings { get; init; } = [];

    public int ErrorCount => Findings.Count(f => f.Severity == InstanceHealthSeverity.Error);
    public int WarningCount => Findings.Count(f => f.Severity == InstanceHealthSeverity.Warning);
    public int InfoCount => Findings.Count(f => f.Severity == InstanceHealthSeverity.Info);
    public bool Passed => ErrorCount == 0 && WarningCount == 0;
}

/// <summary>
/// 实例静态体检：只读扫描 mods 目录里的 jar 元数据，检查重复模组 ID、缺失前置、
/// 依赖版本区间、Minecraft 版本、加载器匹配与显式不兼容声明。
/// 完全离线、不加载模组代码、不修改任何文件；解析不了的元数据只提示，不产生误报。
/// </summary>
public static class InstanceHealthInspector
{
    private static readonly HashSet<string> LoaderProvidedIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "java", "fabricloader", "fabric-loader", "fabric_loader",
        "quilt_loader", "quilt-loader", "quiltloader",
        "forge", "neoforge", "neoforge-loader", "neoforgeloader",
    };

    public static InstanceHealthReport Inspect(InstanceHealthRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        string modsDirectory = request.ModsDirectory ?? "";
        string[] jarPaths = EnumerateJars(modsDirectory);
        string loader = (request.Loader ?? "").Trim();
        string normalizedLoader = NormalizeLoader(loader);

        if (normalizedLoader == "vanilla")
        {
            var vanillaFindings = new List<InstanceHealthFinding>();
            if (jarPaths.Length > 0)
            {
                vanillaFindings.Add(new InstanceHealthFinding
                {
                    Code = "mods-without-loader",
                    Severity = InstanceHealthSeverity.Warning,
                    Title = "实例没有模组加载器",
                    Detail = $"当前实例是 Vanilla，但 mods 目录里有 {jarPaths.Length} 个 jar，它们不会被加载。",
                    Suggestion = "先安装 Fabric / Forge / NeoForge / Quilt，或清空这个实例的 mods 目录。",
                    Args = [jarPaths.Length.ToString(CultureInfo.InvariantCulture)],
                    Files = jarPaths.Select(FileNameOnly).ToArray(),
                });
            }

            return new InstanceHealthReport
            {
                Request = request,
                ModFileCount = jarPaths.Length,
                RecognizedModCount = 0,
                Findings = vanillaFindings,
            };
        }

        var findings = new List<InstanceHealthFinding>();
        var active = new List<ModMetadata>();
        var nested = new List<ModMetadata>();
        var mismatched = new List<(string FileName, string Kinds)>();
        var unknown = new List<string>();
        int recognized = 0;

        foreach (string path in jarPaths)
        {
            string fileName = FileNameOnly(path);
            ModJarContent content;
            try
            {
                content = ModMetadataReader.Read(path);
            }
            catch (Exception ex)
            {
                findings.Add(new InstanceHealthFinding
                {
                    Code = "unreadable-jar",
                    Severity = InstanceHealthSeverity.Warning,
                    Title = "无法读取 jar",
                    Detail = $"「{fileName}」不是有效的 jar 文件，或正被其他程序占用：{ShortMessage(ex)}",
                    Suggestion = "确认文件完整且未被占用，必要时重新下载。",
                    Args = [fileName, ShortMessage(ex)],
                    Files = [fileName],
                });
                continue;
            }

            List<string> kinds = content.Mods
                .Select(mod => mod.Kind)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (kinds.Count == 0)
            {
                if (content.Invalid.Count > 0)
                {
                    foreach (ModMetadataError error in content.Invalid)
                        findings.Add(MetadataInvalid(fileName, error));
                }
                else if (!content.HasMetadataFile)
                {
                    unknown.Add(fileName);
                }
                continue;
            }

            string? chosenKind = PreferredKinds(normalizedLoader)
                .FirstOrDefault(candidate => kinds.Contains(candidate, StringComparer.OrdinalIgnoreCase));

            if (chosenKind is null)
            {
                recognized++;
                mismatched.Add((fileName, string.Join(" / ", kinds.Select(DisplayKind))));
                continue;
            }

            recognized++;
            foreach (ModMetadata mod in content.Mods)
            {
                if (!string.Equals(mod.Kind, chosenKind, StringComparison.OrdinalIgnoreCase)) continue;
                mod.FileName = fileName;
                active.Add(mod);
            }
            nested.AddRange(content.NestedMods);
            foreach (ModMetadataError error in content.Invalid) findings.Add(MetadataInvalid(fileName, error));
        }

        string loaderDisplay = DisplayLoader(normalizedLoader, loader);

        foreach ((string fileName, string kinds) in mismatched)
        {
            findings.Add(new InstanceHealthFinding
            {
                Code = "loader-mismatch",
                Severity = InstanceHealthSeverity.Error,
                Title = "模组加载器不匹配",
                Detail = $"「{fileName}」只提供了 {kinds} 元数据，当前实例使用 {loaderDisplay} 加载器，游戏不会加载它。",
                Suggestion = $"下载适用于 {loaderDisplay} 的模组版本，或改用对应的加载器实例。",
                Args = [fileName, kinds, loaderDisplay],
                Files = [fileName],
            });
        }

        foreach (IGrouping<string, ModMetadata> group in active
                     .GroupBy(mod => mod.ModId, StringComparer.OrdinalIgnoreCase)
                     .Where(group => group.Count() > 1)
                     .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            string[] files = group
                .Select(mod => mod.FileName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            string joined = string.Join(", ", files);
            findings.Add(new InstanceHealthFinding
            {
                Code = "duplicate-mod-id",
                Severity = InstanceHealthSeverity.Error,
                Title = "重复的模组 ID",
                Detail = $"模组 ID「{group.Key}」被 {group.Count()} 个声明重复占用：{joined}。游戏只会加载其中一个。",
                Suggestion = "删除旧版本或重复的 jar，只保留一份后重新体检。",
                Args = [group.Key, group.Count().ToString(CultureInfo.InvariantCulture), joined],
                Files = files,
            });
        }

        var available = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var filesById = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        void Register(string? id, string? version, string? fileName)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            string key = id.Trim();
            if (!available.TryGetValue(key, out List<string>? versions))
            {
                versions = [];
                available[key] = versions;
            }
            if (!string.IsNullOrWhiteSpace(version) &&
                !versions.Contains(version.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                versions.Add(version.Trim());
            }
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                if (!filesById.TryGetValue(key, out List<string>? files)) { files = []; filesById[key] = files; }
                if (!files.Contains(fileName, StringComparer.OrdinalIgnoreCase)) files.Add(fileName);
            }
        }

        foreach (ModMetadata mod in active)
        {
            Register(mod.ModId, mod.Version, mod.FileName);
            foreach (string provided in mod.Provides) Register(provided, mod.Version, mod.FileName);
        }
        foreach (ModMetadata mod in nested)
        {
            Register(mod.ModId, mod.Version, null);
            foreach (string provided in mod.Provides) Register(provided, mod.Version, null);
        }

        var missing = new Dictionary<string, MissingDependency>(StringComparer.OrdinalIgnoreCase);
        string mcVersion = (request.MinecraftVersion ?? "").Trim();

        foreach (ModMetadata owner in active)
        {
            string ownerName = owner.DisplayName;

            foreach (ModDependency dependency in owner.Depends)
            {
                if (dependency.Optional) continue;
                string depId = dependency.ModId.Trim();
                if (depId.Length == 0) continue;

                if (depId.Equals("minecraft", StringComparison.OrdinalIgnoreCase))
                {
                    if (mcVersion.Length == 0) continue;
                    if (!ModVersionRange.TryMatch(dependency.VersionRange, mcVersion, out bool mcMatches)) continue;
                    if (!mcMatches)
                    {
                        findings.Add(new InstanceHealthFinding
                        {
                            Code = "minecraft-version",
                            Severity = InstanceHealthSeverity.Error,
                            Title = "Minecraft 版本不匹配",
                            Detail = $"「{ownerName}」声明的 Minecraft 版本范围是 {DisplayRange(dependency.VersionRange)}，当前实例是 {mcVersion}。",
                            Suggestion = "换用适配当前 Minecraft 版本的模组，或用「模组版本修改」调整声明的版本范围（只改元数据，不保证兼容）。",
                            Args = [ownerName, dependency.VersionRange, mcVersion],
                            Files = [owner.FileName],
                        });
                    }
                    continue;
                }

                if (LoaderProvidedIds.Contains(depId)) continue;

                if (!available.TryGetValue(depId, out List<string>? installed))
                {
                    if (!missing.TryGetValue(depId, out MissingDependency? info))
                    {
                        info = new MissingDependency();
                        missing[depId] = info;
                    }
                    info.Owners.Add(ownerName);
                    if (!string.IsNullOrWhiteSpace(dependency.VersionRange)) info.Ranges.Add(dependency.VersionRange.Trim());
                    if (!string.IsNullOrWhiteSpace(owner.FileName)) info.Files.Add(owner.FileName);
                    continue;
                }

                List<string> candidates = installed
                    .Where(version => !string.IsNullOrWhiteSpace(version))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (candidates.Count == 0) continue;

                bool anyParsed = false;
                bool anyMatched = false;
                foreach (string candidate in candidates)
                {
                    if (!ModVersionRange.TryMatch(dependency.VersionRange, candidate, out bool matches)) continue;
                    anyParsed = true;
                    if (matches) { anyMatched = true; break; }
                }
                if (!anyParsed || anyMatched) continue;

                string installedText = string.Join(" / ", candidates);
                findings.Add(new InstanceHealthFinding
                {
                    Code = "dependency-version",
                    Severity = InstanceHealthSeverity.Error,
                    Title = "前置版本不匹配",
                    Detail = $"「{ownerName}」要求「{depId}」{DisplayRange(dependency.VersionRange)}，但已安装的是 {installedText}，不满足这个范围。",
                    Suggestion = "升级或降级这个前置到要求范围内，或换用与当前前置匹配的模组版本。",
                    Args = [ownerName, depId, dependency.VersionRange, installedText],
                    Files = DistinctFiles(owner.FileName, filesById, depId),
                });
            }
        }

        foreach ((string depId, MissingDependency info) in missing.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            List<string> ranges = info.Ranges
                .Where(range => range != "*" && !string.IsNullOrWhiteSpace(range))
                .OrderBy(range => range, StringComparer.Ordinal)
                .ToList();
            string rangeText = ranges.Count == 0 ? "任意" : string.Join("；", ranges);
            string owners = string.Join("、", info.Owners.OrderBy(name => name, StringComparer.OrdinalIgnoreCase));

            findings.Add(new InstanceHealthFinding
            {
                Code = "missing-dependency",
                Severity = InstanceHealthSeverity.Error,
                Title = "缺少前置模组",
                Detail = $"「{depId}」被 {info.Owners.Count} 个模组依赖（{owners}），但 mods 目录里没有找到它。要求版本：{rangeText}。",
                Suggestion = "从 Modrinth / CurseForge 等渠道安装这个前置；确认整合包是否漏装，或换用不依赖它的模组版本。",
                Args = [depId, info.Owners.Count.ToString(CultureInfo.InvariantCulture), owners, rangeText],
                Files = info.Files.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray(),
            });
        }

        var seenPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ModMetadata owner in active)
        {
            foreach (ModDependency incompatible in owner.Breaks)
            {
                string targetId = incompatible.ModId.Trim();
                if (targetId.Length == 0) continue;
                if (targetId.Equals(owner.ModId, StringComparison.OrdinalIgnoreCase)) continue;

                string targetDisplay;
                List<string> targetVersions;

                if (targetId.Equals("minecraft", StringComparison.OrdinalIgnoreCase))
                {
                    if (mcVersion.Length == 0) continue;
                    targetDisplay = "Minecraft";
                    targetVersions = [mcVersion];
                }
                else
                {
                    if (LoaderProvidedIds.Contains(targetId)) continue;
                    if (!available.TryGetValue(targetId, out List<string>? installed)) continue;
                    targetDisplay = active
                        .FirstOrDefault(mod => mod.ModId.Equals(targetId, StringComparison.OrdinalIgnoreCase))?.DisplayName
                        ?? targetId;
                    targetVersions = installed.Where(version => !string.IsNullOrWhiteSpace(version)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                }

                bool conflicting;
                if (targetVersions.Count == 0)
                {
                    conflicting = true;
                }
                else
                {
                    bool anyParsed = false;
                    conflicting = false;
                    foreach (string targetVersion in targetVersions)
                    {
                        if (!ModVersionRange.TryMatch(incompatible.VersionRange, targetVersion, out bool matches)) continue;
                        anyParsed = true;
                        if (matches) { conflicting = true; break; }
                    }
                    if (!anyParsed) continue;
                }

                if (!conflicting) continue;

                string pairKey = string.Compare(owner.ModId, targetId, StringComparison.OrdinalIgnoreCase) <= 0
                    ? owner.ModId + "\u0001" + targetId
                    : targetId + "\u0001" + owner.ModId;
                if (!seenPairs.Add(pairKey)) continue;

                findings.Add(new InstanceHealthFinding
                {
                    Code = "incompatible",
                    Severity = InstanceHealthSeverity.Warning,
                    Title = "模组声明不兼容",
                    Detail = $"「{owner.DisplayName}」声明与「{targetDisplay}」（版本范围 {DisplayRange(incompatible.VersionRange)}）不兼容，同时安装可能崩溃。",
                    Suggestion = "只保留其中一个，或换用相互兼容的版本。",
                    Args = [owner.DisplayName, targetDisplay, incompatible.VersionRange],
                    Files = DistinctFiles(owner.FileName, filesById, targetId),
                });
            }
        }

        foreach (string fileName in unknown)
        {
            findings.Add(new InstanceHealthFinding
            {
                Code = "unknown-mod",
                Severity = InstanceHealthSeverity.Info,
                Title = "无法识别的模组文件",
                Detail = $"「{fileName}」中没有可识别的模组元数据（fabric.mod.json / quilt.mod.json / mods.toml / neoforge.mods.toml），已跳过依赖检查。",
                Suggestion = "确认它是模组而不是依赖库；旧版 coremod 等特殊格式无法体检。",
                Args = [fileName],
                Files = [fileName],
            });
        }

        findings.Sort((left, right) =>
        {
            int severity = ((int)left.Severity).CompareTo((int)right.Severity);
            if (severity != 0) return severity;
            int code = string.CompareOrdinal(left.Code, right.Code);
            if (code != 0) return code;
            return string.CompareOrdinal(left.Detail, right.Detail);
        });

        return new InstanceHealthReport
        {
            Request = request,
            ModFileCount = jarPaths.Length,
            RecognizedModCount = recognized,
            Findings = findings,
        };
    }

    /// <summary>
    /// 从实例的版本 JSON 链里解析真实的 Minecraft 版本：先看 clientVersion，
    /// 没有则沿 inheritsFrom 找父版本；都找不到时返回空字符串（由调用方决定回退）。
    /// </summary>
    public static string ResolveMinecraftVersion(string minecraftRoot, string instanceId)
    {
        if (string.IsNullOrWhiteSpace(minecraftRoot) || string.IsNullOrWhiteSpace(instanceId)) return "";

        try
        {
            string root = Path.GetFullPath(minecraftRoot);
            string current = instanceId.Trim();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int depth = 0; depth < 16 && current.Length > 0 && visited.Add(current); depth++)
            {
                string jsonPath = Path.Combine(root, "versions", current, current + ".json");
                if (!File.Exists(jsonPath)) return "";

                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(jsonPath));
                JsonElement element = document.RootElement;
                if (element.ValueKind != JsonValueKind.Object) return "";

                string clientVersion = ReadStringProperty(element, "clientVersion");
                if (clientVersion.Length > 0) return clientVersion;

                string inheritsFrom = ReadStringProperty(element, "inheritsFrom");
                if (inheritsFrom.Length > 0)
                {
                    current = inheritsFrom;
                    continue;
                }

                string id = ReadStringProperty(element, "id");
                return id.Length > 0 ? id : "";
            }
        }
        catch (Exception)
        {
            // 版本 JSON 损坏 / 不存在时静默回退，不阻断体检。
        }

        return "";
    }

    private sealed class MissingDependency
    {
        public SortedSet<string> Owners { get; } = new(StringComparer.OrdinalIgnoreCase);
        public SortedSet<string> Ranges { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static string[] EnumerateJars(string modsDirectory)
    {
        if (string.IsNullOrWhiteSpace(modsDirectory)) return [];
        try
        {
            if (!Directory.Exists(modsDirectory)) return [];
            return Directory.GetFiles(modsDirectory, "*.jar", SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static string NormalizeLoader(string loader)
    {
        string compact = new string((loader ?? "").Where(c => !char.IsWhiteSpace(c) && c != '_' && c != '-').ToArray())
            .ToLowerInvariant();
        return compact switch
        {
            "vanilla" => "vanilla",
            "fabric" => "fabric",
            "quilt" => "quilt",
            "forge" => "forge",
            "neoforge" => "neoforge",
            _ => "",
        };
    }

    private static string[] PreferredKinds(string normalizedLoader) => normalizedLoader switch
    {
        "fabric" => ["fabric"],
        "quilt" => ["quilt", "fabric"],
        "forge" => ["forge"],
        "neoforge" => ["neoforge", "forge"],
        _ => ["fabric", "quilt", "neoforge", "forge"],
    };

    private static string DisplayLoader(string normalizedLoader, string original) => normalizedLoader switch
    {
        "fabric" => "Fabric",
        "quilt" => "Quilt",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        "vanilla" => "Vanilla",
        _ => string.IsNullOrWhiteSpace(original) ? "未知" : original,
    };

    private static string DisplayKind(string kind) => kind switch
    {
        "fabric" => "Fabric",
        "quilt" => "Quilt",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        _ => kind,
    };

    private static string DisplayRange(string? range)
    {
        string trimmed = (range ?? "").Trim();
        return trimmed.Length == 0 || trimmed == "*" ? "任意" : trimmed;
    }

    private static InstanceHealthFinding MetadataInvalid(string fileName, ModMetadataError error) => new()
    {
        Code = "metadata-invalid",
        Severity = InstanceHealthSeverity.Warning,
        Title = "模组元数据损坏",
        Detail = $"无法解析「{fileName}」里的 {error.Entry}：{error.Message}",
        Suggestion = "重新下载该 jar；如果仍然失败，请向模组作者反馈。",
        Args = [fileName, error.Entry, error.Message],
        Files = [fileName],
    };

    private static string[] DistinctFiles(string ownerFile, Dictionary<string, List<string>> filesById, string targetId)
    {
        var files = new List<string>();
        if (!string.IsNullOrWhiteSpace(ownerFile)) files.Add(ownerFile);
        if (filesById.TryGetValue(targetId, out List<string>? others))
        {
            foreach (string other in others)
            {
                if (!files.Contains(other, StringComparer.OrdinalIgnoreCase)) files.Add(other);
            }
        }
        return files.ToArray();
    }

    private static string ReadStringProperty(JsonElement element, string name)
    {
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

    private static string FileNameOnly(string path)
    {
        try { return Path.GetFileName(path) ?? path; }
        catch (Exception) { return path; }
    }

    private static string ShortMessage(Exception ex)
    {
        string message = (ex.Message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return message.Length > 200 ? message[..200] : message;
    }
}
