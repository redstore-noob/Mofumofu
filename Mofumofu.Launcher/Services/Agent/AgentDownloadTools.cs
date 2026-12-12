using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Config;
using MofuCore.Download;
using MofuCore.Download.Modrinth;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>
/// 复用下载页背后的 Modrinth 检索与下载服务：检索可下载的 Minecraft 资源，并把其中一个装进本机。
/// 服务层不依赖 UI 线程，工具里直接 await 即可。
/// </summary>
public static class AgentDownloadTools
{
    public static IEnumerable<AgentToolDefinition> Create()
    {
        yield return new AgentToolDefinition
        {
            Name = "download.search",
            Description = "在 Modrinth 上搜索可下载的 Minecraft 资源（模组、资源包、光影、数据包、插件）。返回 project_id、标题、简介与下载量，装东西前先用它确认 project_id。",
            ParametersSchema = """
                {"type":"object","properties":{"query":{"type":"string","description":"关键词，中英文都可以"},"type":{"type":"string","description":"资源类型，默认 mod","enum":["mod","resourcepack","shader","datapack","plugin","modpack"]},"game_version":{"type":"string","description":"游戏版本，如 1.20.1，可省略"},"loader":{"type":"string","description":"加载器，如 fabric / forge / neoforge，可省略"},"limit":{"type":"integer","description":"返回条数，1~20，默认 8"},"offset":{"type":"integer","description":"跳过前几条，用于翻页，默认 0"}},"required":["query"]}
                """,
            Handler = SearchAsync,
        };

        yield return new AgentToolDefinition
        {
            Name = "download.install",
            MaxTimeoutSeconds = 600,
            Description = "从 Modrinth 下载一个资源并装进本机对应目录（模组含必需依赖）。需要先用 download.search 拿到 project_id；整合包要建新实例，请让玩家在下载页手动安装。",
            ParametersSchema = """
                {"type":"object","properties":{"project_id":{"type":"string","description":"download.search 返回的 project_id"},"type":{"type":"string","description":"资源类型，默认 mod","enum":["mod","resourcepack","shader","datapack","plugin"]},"game_version":{"type":"string","description":"游戏版本，如 1.20.1，可省略"},"loader":{"type":"string","description":"加载器，如 fabric / forge / neoforge，可省略"},"instance":{"type":"string","description":"实例目录名，可省略，默认当前选中实例"},"include_dependencies":{"type":"boolean","description":"模组是否连必需依赖一起装，默认 true"}},"required":["project_id"]}
                """,
            Risk = AgentToolRisk.Write,
            RequiresConfirm = true,
            Handler = InstallAsync,
        };
    }

    private static async Task<string> SearchAsync(
        JsonElement arguments, AgentToolContext context, CancellationToken cancellationToken)
    {
        string query = (AgentToolArgs.String(arguments, "query") ?? string.Empty).Trim();
        if (query.Length == 0) throw new ArgumentException("query 不能为空。");

        string type = NormalizeType(AgentToolArgs.String(arguments, "type"));
        string? gameVersion = Trimmed(arguments, "game_version");
        string? loader = Trimmed(arguments, "loader");
        int limit = Math.Clamp(AgentToolArgs.Int(arguments, "limit", 8), 1, 20);
        int offset = Math.Max(0, AgentToolArgs.Int(arguments, "offset", 0));

        ModrinthSearchResult result = await ModrinthResourceSearch.SearchPageAsync(
            ChineseResourceName.ToSearchKeyword(query),
            type,
            gameVersion,
            loader is null ? null : new[] { loader },
            limit,
            offset,
            "relevance",
            cancellationToken).ConfigureAwait(false);

        if (result.Hits.Count == 0)
            return $"没有找到匹配「{query}」的{TypeName(type)}。可以换个关键词，或放宽 game_version / loader。";

        var builder = new StringBuilder();
        builder.Append($"「{query}」共 {result.TotalHits} 个结果，显示第 {offset + 1}-{offset + result.Hits.Count} 个：").AppendLine();
        for (int index = 0; index < result.Hits.Count; index++)
        {
            ModrinthProject hit = result.Hits[index];
            builder.Append(index + 1).Append(". [").Append(TypeName(hit.ProjectType)).Append("] ")
                .Append(string.IsNullOrWhiteSpace(hit.Title) ? hit.Slug : hit.Title)
                .Append("（project_id: ").Append(hit.ProjectId).Append("）· ")
                .Append(hit.DownloadsDisplay).AppendLine();
            string description = (hit.Description ?? string.Empty).ReplaceLineEndings(" ").Trim();
            if (description.Length > 90) description = description[..90] + "…";
            if (description.Length > 0) builder.Append("   ").Append(description).AppendLine();
        }

        builder.Append("要安装就调用 download.install，project_id 用上面的值。");
        return builder.ToString().TrimEnd();
    }

    private static async Task<string> InstallAsync(
        JsonElement arguments, AgentToolContext context, CancellationToken cancellationToken)
    {
        string projectId = (AgentToolArgs.String(arguments, "project_id") ?? string.Empty).Trim();
        if (projectId.Length == 0) throw new ArgumentException("project_id 不能为空。");

        string type = NormalizeType(AgentToolArgs.String(arguments, "type"));
        if (type == "modpack")
            return "整合包要新建实例并安装加载器，请让玩家在下载页手动安装；这里只支持模组、资源包、光影、数据包和插件。";

        string? gameVersion = Trimmed(arguments, "game_version");
        string? loader = Trimmed(arguments, "loader");
        bool withDependencies = AgentToolArgs.Bool(arguments, "include_dependencies", type == "mod");

        IReadOnlyList<ModrinthVersion> versions = await ModrinthResourceDownload.GetVersionsAsync(
            projectId,
            gameVersion is null ? null : new[] { gameVersion },
            loader is null ? null : new[] { loader },
            cancellationToken).ConfigureAwait(false);

        ModrinthVersion? version = versions.FirstOrDefault(HasDownloadableFile);
        if (version is null)
            throw new InvalidOperationException(
                "没有匹配的游戏版本 / 加载器的可下载版本。可先用 download.search 确认支持的版本，或省略 game_version 与 loader。");

        string directory = ResolveTargetDirectory(type, AgentToolArgs.String(arguments, "instance"));

        ModrinthDownloadResult result = await ModrinthResourceDownload.DownloadWithDependenciesAsync(
            version.Id, directory, withDependencies, gameVersion, loader, null, cancellationToken).ConfigureAwait(false);

        if (result.Files.Count == 0)
            throw new InvalidOperationException("下载完成但没有拿到任何文件：" + string.Join("；", result.Warnings));

        var builder = new StringBuilder();
        builder.Append("已安装 ").Append(TypeName(type)).Append(' ').Append(version.DisplayName)
            .Append(" 到 ").Append(directory).AppendLine();
        foreach (ModrinthDownloadedFile file in result.Files)
        {
            builder.Append("- ").Append(file.Filename)
                .Append(file.IsDependency ? "（依赖）" : string.Empty)
                .Append(" · ").Append(FormatSize(file.Size)).AppendLine();
        }

        foreach (string warning in result.Warnings.Take(5))
            builder.Append("注意：").Append(warning).AppendLine();

        return builder.ToString().TrimEnd();
    }

    private static bool HasDownloadableFile(ModrinthVersion version)
    {
        ModrinthVersionFile? file = version.PrimaryFile();
        return file is not null && !string.IsNullOrWhiteSpace(file.Url) && !string.IsNullOrWhiteSpace(file.Sha1);
    }

    /// <summary>落盘目录规则与下载页一致：开启版本隔离时进 versions/&lt;实例&gt;/，再按类型进子目录。</summary>
    private static string ResolveTargetDirectory(string type, string? instance)
    {
        string gameDirectory = (YamlRead.GameDirectory ?? string.Empty).Trim();
        if (gameDirectory.Length == 0) gameDirectory = Path.GetFullPath(".minecraft");

        string contentRoot = gameDirectory;
        string instanceId = (instance ?? string.Empty).Trim();
        if (instanceId.Length == 0) instanceId = (LocalSettings.Current.SelectedInstanceId ?? string.Empty).Trim();

        if (instanceId.Length > 0 && YamlRead.DefaultVersionIsolation)
        {
            if (Path.IsPathRooted(instanceId) ||
                instanceId.Contains("..", StringComparison.Ordinal) ||
                instanceId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new ArgumentException("实例名不合法：只能是 versions 目录下的单个目录名。");
            }

            contentRoot = Path.Combine(gameDirectory, "versions", instanceId);
        }

        string folder = type switch
        {
            "resourcepack" => "resourcepacks",
            "shader" => "shaderpacks",
            "datapack" => "datapacks",
            "plugin" => "plugins",
            _ => "mods",
        };

        string directory = Path.Combine(contentRoot, folder);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string NormalizeType(string? value)
    {
        string type = (value ?? string.Empty).Trim().ToLowerInvariant();
        return type switch
        {
            "modpack" or "resourcepack" or "shader" or "datapack" or "plugin" => type,
            _ => "mod",
        };
    }

    private static string TypeName(string type) => type switch
    {
        "mod" => "模组",
        "modpack" => "整合包",
        "resourcepack" => "资源包",
        "shader" => "光影",
        "datapack" => "数据包",
        "plugin" => "插件",
        _ => type,
    };

    private static string? Trimmed(JsonElement arguments, string name)
    {
        string? value = AgentToolArgs.String(arguments, name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1048576 => $"{bytes / 1048576.0:0.0} MB",
        >= 1024 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B",
    };
}
