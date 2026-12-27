using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Config;
using MofuCore.Download;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Modrinth;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

// CurseForge 作为第二资源来源：目录搜索映射、离线错误、文件下载安装（模组 / 光影 / 资源包 / 整合包）。
public partial class DownloadView
{
    private CurseForgeCatalog? _curseForgeCatalogOverride;

    /// <summary>测试接缝：替换 CurseForge 目录客户端（为空时按 LocalSettings 的 API Key 创建真实客户端；测试注入假 HTTP）。</summary>
    internal CurseForgeCatalog? CurseForgeCatalogOverride
    {
        get => _curseForgeCatalogOverride;
        set => _curseForgeCatalogOverride = value;
    }

    /// <summary>测试接缝：替代真正的 CF 文件 HTTP 下载（把内容写到给定临时路径）；为空时走 FastDownloader（HTTPS 校验 + 重试 + 分段）。</summary>
    internal Func<string, string, long, string?, IProgress<long>?, CancellationToken, Task>? CurseForgeFileFetcher { get; set; }

    internal static bool IsCurseForgeSource(string? source) =>
        string.Equals(source, ResourceDetailRequest.CurseForgeSource, StringComparison.OrdinalIgnoreCase);

    private CurseForgeCatalog GetCurseForgeCatalog()
    {
        if (_curseForgeCatalogOverride is not null) return _curseForgeCatalogOverride;
        string key = (LocalSettings.Current.CurseForgeApiKey ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            throw new CurseForgeApiException(null, L.T("Download.Resource.CurseForge.NoKey", "CurseForge API Key 未配置。请在「设置 → 下载」填写 CurseForge API Key 后重试。"));
        }
        return new CurseForgeCatalog(key);
    }

    // ── 搜索映射 ──────────────────────────────────────────────────────────────

    /// <summary>排序下拉 → CurseForge 排序字段。CF 无「相关度」字段：relevance / follows 用 Popularity 近似，默认 downloads → TotalDownloads。</summary>
    internal static CurseForgeSortField MapCurseForgeSortField(string? sort) => (sort ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "newest" => CurseForgeSortField.ReleasedDate,
        "updated" => CurseForgeSortField.LastUpdated,
        "follows" => CurseForgeSortField.Popularity,
        "relevance" => CurseForgeSortField.Popularity,
        "downloads" => CurseForgeSortField.TotalDownloads,
        _ => CurseForgeSortField.TotalDownloads,
    };

    /// <summary>加载器下拉 → CF ModLoaderType。仅 mod / modpack，且必须同时有游戏版本（CF API 规则）；光影 / 资源包忽略。</summary>
    internal static CurseForgeModLoaderType? MapCurseForgeLoader(string type, string? loader, string? gameVersion)
    {
        if (type is not ("mod" or "modpack")) return null;
        if (string.IsNullOrWhiteSpace(gameVersion) || string.IsNullOrWhiteSpace(loader)) return null;
        return CurseForgeLoaders.TryFromName(loader, out CurseForgeModLoaderType mapped) && mapped != CurseForgeModLoaderType.Any ? mapped : null;
    }

    /// <summary>把界面筛选状态映射为 CF 搜索请求：资源类型 → classId；分页 offset = page * pageSize；默认按 API 返回顺序。</summary>
    internal static CurseForgeSearchQuery BuildCurseForgeSearchQuery(string type, string? query, string? gameVersion, string? loader, string sort, int page)
    {
        int classId = CurseForgeClassIds.FromProjectType(type);
        string? version = string.IsNullOrWhiteSpace(gameVersion) ? null : gameVersion.Trim();
        CurseForgeModLoaderType? loaderType = MapCurseForgeLoader(type, loader, version);
        return new CurseForgeSearchQuery
        {
            ResourceType = type,
            ClassId = classId,
            SearchFilter = string.IsNullOrWhiteSpace(query) ? null : query.Trim(),
            GameVersion = version,
            ModLoaderType = loaderType,
            SortField = MapCurseForgeSortField(sort),
            Descending = true,
            Index = Math.Max(0, page) * ResourcePageSize,
            PageSize = ResourcePageSize,
        };
    }

    private async Task RunCurseForgeSearchAsync(string type, ResourceTab tab, string? query, string? gameVersion, string? loader, string sort, int page, CancellationToken token)
    {
        CurseForgeCatalog catalog = GetCurseForgeCatalog();
        bool hasQuery = !string.IsNullOrWhiteSpace(query);
        if (!hasQuery && string.Equals(sort, "relevance", StringComparison.Ordinal)) sort = "downloads";
        CurseForgeSearchQuery searchQuery = BuildCurseForgeSearchQuery(type, query, gameVersion, loader, sort, page);
        CurseForgeSearchResult result = await catalog.SearchAsync(searchQuery, token);
        if (token.IsCancellationRequested) return;
        tab.PendingPage = null;
        tab.HasLoadedOnce = true;
        ApplyCurseForgeResults(type, result, page);
    }

    private static ResourceItem ToCurseForgeResourceItem(CurseForgeProject project, string type)
    {
        string icon = type switch
        {
            "modpack" => "IconFluentCube",
            "shader" => "IconFluentSparkle",
            "resourcepack" => "IconFluentImage",
            _ => "IconFluentBox",
        };
        string author = !string.IsNullOrWhiteSpace(project.AuthorsDisplay) ? project.AuthorsDisplay : "CurseForge";
        string title = ChineseResourceName.Display(project.Title, project.Slug);
        return new ResourceItem(
            title,
            author,
            project.Summary ?? string.Empty,
            project.DownloadsDisplay,
            "—",
            project.TypeDisplay,
            icon,
            CurseForgeResourceBadges(project, type));
    }

    private static IReadOnlyList<ResourceBadge> CurseForgeResourceBadges(CurseForgeProject project, string type)
    {
        const int categoryLimit = 2;
        List<ResourceBadge> badges = [];
        foreach (CurseForgeCategory category in project.Categories ?? [])
        {
            if (badges.Count >= categoryLimit) break;
            if (category is null) continue;
            string name = (category.Name ?? string.Empty).Trim();
            string slug = (category.Slug ?? string.Empty).Trim().ToLowerInvariant();
            if (name.Length == 0 && slug.Length == 0) continue;
            if (LoaderOrder.Contains(slug, StringComparer.OrdinalIgnoreCase)) continue;
            string display = slug.Length > 0 ? LocalizedModCategory(slug) : LocalizedModCategory(name.ToLowerInvariant().Replace(' ', '-'));
            if (!badges.Any(badge => badge.Label == display)) badges.Add(new ResourceBadge(display));
        }
        if (type is "mod" or "modpack")
        {
            foreach (string raw in project.Loaders ?? [])
            {
                string key = (raw ?? string.Empty).Trim().ToLowerInvariant();
                if (!LoaderOrder.Contains(key)) continue;
                string label = LoaderBadge(key);
                if (!badges.Any(badge => badge.Label == label)) badges.Add(new ResourceBadge(label, LoaderIcon(label)));
            }
        }
        // 可见的来源徽标：CurseForge 行与 Modrinth 行一眼可区分。
        badges.Add(new ResourceBadge("CurseForge"));
        return badges;
    }

    private void ApplyCurseForgeResults(string type, CurseForgeSearchResult result, int page)
    {
        IReadOnlyList<CurseForgeProject> projects = result.Items ?? [];
        List<ResourceItem> items = projects.Select(project => ToCurseForgeResourceItem(project, type)).ToList();
        for (int index = 0; index < items.Count && index < projects.Count; index++)
        {
            _resourceSources.Add(items[index], new ResourceSource(null, type) { CurseForge = projects[index] });
        }
        long total = result.TotalCount > 0 ? result.TotalCount : projects.Count;
        ApplyResourceListUi(type, items, total, page);
    }

    // ── 安装：文件解析 / 原子下载 / 任务 / 冲突适配 ─────────────────────────────

    private sealed record CurseForgeResourceResumePayload(
        int ModId, int FileId, string Type, string? GameVersion, string? Loader, string DisplayName, string? TargetInstanceId);

    private static string SanitizeCurseForgeFileName(string? fileName)
    {
        string name = Path.GetFileName((fileName ?? string.Empty).Trim());
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") return "curseforge-file.bin";
        foreach (char invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        return name.Length == 0 ? "curseforge-file.bin" : name;
    }

    private static async Task<string> ComputeSha1HexAsync(string path, CancellationToken token)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA1.HashDataAsync(stream, token).ConfigureAwait(true);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>构造 CurseForge CDN 文件的高速下载项：与整合包安装共用下载源策略，先试配置的镜像，校验失败再回退官方。</summary>
    internal static FastDownloadItem BuildCurseForgeDownloadItem(string url, string temporary, long expectedSize, string? sha1)
    {
        IReadOnlyList<string> sources = ModrinthResourceDownload.ResolveDownloadUrls(url);
        return new FastDownloadItem(
            sources[0],
            temporary,
            expectedSize > 0 ? expectedSize : 0,
            sha1,
            FallbackUrls: sources.Count > 1 ? sources.Skip(1).ToArray() : null,
            MaxBytes: SizeLimits.BundleEntryMaximumBytes,
            GuardRedirects: true);
    }

    /// <summary>下载单个 CF 文件到目标目录：先写同目录唯一临时文件 → 校验 SHA-1（提供时）→ 原子改名覆盖；失败清理临时文件。</summary>
    private async Task<string> DownloadCurseForgeFileAtomicAsync(
        string url, string targetDirectory, string fileName, long expectedSize, string? expectedSha1, IProgress<long>? progress, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException(L.T("Download.Resource.CurseForge.NoUrl", "CurseForge 未提供可用下载地址。"));
        Directory.CreateDirectory(targetDirectory);
        string safeName = SanitizeCurseForgeFileName(fileName);
        string targetPath = Path.Combine(targetDirectory, safeName);
        string temporary = targetPath + ".mofu-cf-" + Guid.NewGuid().ToString("N");
        string? sha1 = string.IsNullOrWhiteSpace(expectedSha1) ? null : expectedSha1!.Trim().ToLowerInvariant();
        try
        {
            if (CurseForgeFileFetcher is { } fetcher)
            {
                await fetcher(url, temporary, expectedSize, sha1, progress, token).ConfigureAwait(true);
            }
            else
            {
                long downloaded = 0;
                long ceiling = expectedSize > 0 ? expectedSize : SizeLimits.BundleEntryMaximumBytes;
                await FastDownloader.DownloadFileAsync(
                    BuildCurseForgeDownloadItem(url, temporary, expectedSize, sha1),
                    4,
                    delta =>
                    {
                        long value = Interlocked.Add(ref downloaded, delta);
                        progress?.Report(Math.Clamp(value, 0, ceiling));
                    },
                    token).ConfigureAwait(true);
            }
            token.ThrowIfCancellationRequested();
            if (!File.Exists(temporary))
            {
                throw new InvalidOperationException(L.T("Download.Resource.CurseForge.NoTempFile", "下载未产生文件：{0}", safeName));
            }
            if (sha1 is not null)
            {
                string actual = await ComputeSha1HexAsync(temporary, token).ConfigureAwait(true);
                if (!string.Equals(actual, sha1, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(L.T("Download.Resource.CurseForge.HashMismatch", "SHA-1 校验失败：文件 {0} 不完整或已被篡改，已放弃安装。", safeName));
                }
            }
            File.Move(temporary, targetPath, overwrite: true);
            return targetPath;
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>CF 详情页安装的真实执行路径：解析下载地址 → 不可用则报错不下载 → 启动下载任务 → 按类型落盘。</summary>
    private async Task InstallCurseForgeResourceAsync(ResourceInstallPlan plan)
    {
        ResourceDetailRequest? request = _detailRequest;
        CurseForgeFile? file = ResolveCurseForgeFile(plan.Version.Id);
        string displayName = string.IsNullOrWhiteSpace(plan.DisplayName) ? plan.ProjectTitle : plan.DisplayName;
        if (file is null)
        {
            DetailStatusText.Text = L.T("Download.Detail.NoVersion", "没有匹配的版本，换个游戏版本或加载器试试。");
            return;
        }
        int modId = file.ModId > 0
            ? file.ModId
            : int.TryParse(plan.ProjectId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedModId) ? parsedModId : 0;
        if (modId <= 0)
        {
            DetailStatusText.Text = L.T("Download.Resource.CurseForge.InvalidTarget", "无法安装「{0}」：CurseForge 项目编号无效。", displayName);
            Shell.Toast(DetailStatusText.Text);
            return;
        }

        // 先解析下载地址：403 / 404 / 作者禁止分发等不可用情况直接给出可读错误，不创建任务也不发起下载。
        CurseForgeCatalog catalog = GetCurseForgeCatalog();
        CurseForgeDownloadResult resolved;
        try
        {
            DetailStatusText.Text = L.T("Download.Resource.CurseForge.Resolving", "正在解析 CurseForge 下载地址…");
            resolved = await catalog.ResolveDownloadAsync(modId, file.Id, _detailCts?.Token ?? CancellationToken.None).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            string message = L.T("Download.Resource.CurseForge.Unavailable", "无法安装「{0}」：{1}", displayName, ex.Message);
            if (ReferenceEquals(_detailRequest, request)) DetailStatusText.Text = message;
            Shell.Toast(message);
            return;
        }
        if (!resolved.IsAvailable || string.IsNullOrWhiteSpace(resolved.Url))
        {
            string reason = string.IsNullOrWhiteSpace(resolved.Reason)
                ? L.T("Download.Resource.CurseForge.UnavailableGeneric", "CurseForge 未返回可用下载地址（作者可能未允许第三方分发，或文件已不可用）。")
                : resolved.Reason!;
            string message = L.T("Download.Resource.CurseForge.Unavailable", "无法安装「{0}」：{1}", displayName, reason);
            if (ReferenceEquals(_detailRequest, request)) DetailStatusText.Text = message;
            Shell.Toast(message);
            return;
        }
        if (resolved.File is not null) file = resolved.File;
        string url = resolved.Url!;

        string gameDirectory = EnsureGameDirectory();
        var resume = new DownloadTaskResume(
            "curseforge-resource",
            JsonSerializer.Serialize(new CurseForgeResourceResumePayload(modId, file.Id, plan.Type, plan.GameVersion, plan.Loader, displayName, plan.TargetInstanceId)));
        DownloadTaskHandle task = DownloadTaskService.Start(displayName,
            L.T("Download.Resource.CurseForge.Preparing", "正在准备安装 CurseForge 资源…"), canPause: false, resume);
        try
        {
            task.Report(0, detail: L.T("Download.Resource.CurseForge.Resolved", "已解析下载地址，正在准备…"));
            if (string.Equals(plan.Type, "modpack", StringComparison.OrdinalIgnoreCase))
            {
                string apiKey = (LocalSettings.Current.CurseForgeApiKey ?? string.Empty).Trim();
                await InstallCurseForgeModpackAsync(file, plan, url, gameDirectory, apiKey, task).ConfigureAwait(true);
                LaunchBarRefresh.Request();
            }
            else
            {
                string contentRoot = gameDirectory;
                if (!string.IsNullOrWhiteSpace(plan.TargetInstanceId) && YamlRead.DefaultVersionIsolation)
                {
                    contentRoot = Path.Combine(gameDirectory, "versions", plan.TargetInstanceId!);
                }
                string targetDirectory = Path.Combine(contentRoot, plan.Type switch
                {
                    "resourcepack" => "resourcepacks",
                    "shader" => "shaderpacks",
                    _ => "mods",
                });
                Directory.CreateDirectory(targetDirectory);
                // 模组先递归安装声明的必需前置，全部成功后再落主文件；进度按前置数量分给每个文件。
                int prerequisiteCount = await InstallCurseForgeDependenciesAsync(catalog, file, plan, targetDirectory, task).ConfigureAwait(true);
                string targetPath = Path.Combine(targetDirectory, SanitizeCurseForgeFileName(file.FileName));
                if (!File.Exists(targetPath)) task.RegisterCleanup(targetPath);
                long expectedSize = file.FileLength > 0 ? file.FileLength : 0;
                string sha1 = file.Sha1;
                task.Report(2, detail: L.T("Download.Resource.CurseForge.Downloading", "正在下载 {0}…", file.FileName));
                double rootBase = prerequisiteCount > 0 ? prerequisiteCount * 100.0 / (prerequisiteCount + 1) : 0;
                var fileProgress = new Progress<long>(received =>
                {
                    double percent;
                    if (prerequisiteCount > 0)
                    {
                        double share = expectedSize > 0 ? Math.Clamp(received * 1.0 / expectedSize, 0, 1) : 0.5;
                        percent = rootBase + share * (99 - rootBase);
                    }
                    else
                    {
                        percent = expectedSize > 0 ? Math.Clamp(received * 98.0 / expectedSize, 2, 99) : 50;
                    }
                    task.Report(percent, detail: file.FileName);
                });
                await DownloadCurseForgeFileAtomicAsync(url, targetDirectory, file.FileName, expectedSize, sha1, fileProgress, task.Token).ConfigureAwait(true);
                task.Report(100, detail: file.FileName);
            }

            task.Complete();
            if (ReferenceEquals(_detailRequest, request))
            {
                DetailStatusText.Text = L.T("Download.Resource.CurseForge.Installed", "已安装 {0}", file.DisplayTitle);
            }
            Shell.Toast(L.T("Download.Resource.InstallDone", "已安装「{0}」", displayName));
        }
        catch (OperationCanceledException)
        {
            task.MarkCancelled();
            Shell.Toast(L.T("Download.Resource.InstallCancelled", "已取消安装「{0}」", displayName));
        }
        catch (Exception ex)
        {
            task.Fail(ex.Message);
            string message = L.T("Download.Resource.InstallFailed", "安装「{0}」失败：{1}", displayName, ex.Message);
            if (ReferenceEquals(_detailRequest, request)) DetailStatusText.Text = message;
            Shell.Toast(message);
        }
    }

    /// <summary>
    /// 自动补齐 CurseForge 模组的必需前置：按依赖关系递归查找兼容文件（最新正式版优先），逐个解析地址、
    /// 校验哈希并原子写入目标目录，返回已安装的前置数量。任一必需前置无法解析时抛出可读错误，不静默跳过。
    /// </summary>
    private async Task<int> InstallCurseForgeDependenciesAsync(
        CurseForgeCatalog catalog, CurseForgeFile root, ResourceInstallPlan plan, string targetDirectory, DownloadTaskHandle task)
    {
        if (!plan.IncludeDependencies || !string.Equals(plan.Type, "mod", StringComparison.OrdinalIgnoreCase)) return 0;

        CurseForgeDependencyPlan dependencyPlan = await CurseForgeDependencyResolver
            .ResolveRequiredAsync(catalog, root, plan.GameVersion, plan.Loader, task.Token)
            .ConfigureAwait(true);
        if (dependencyPlan.UnresolvedModIds.Count > 0)
        {
            string ids = string.Join("、", dependencyPlan.UnresolvedModIds.Select(id => "#" + id.ToString(CultureInfo.InvariantCulture)));
            throw new InvalidOperationException(L.T(
                "Download.Resource.CurseForge.DependencyUnresolved",
                "无法自动安装必需前置：CurseForge 项目 {0} 没有适配 {1} / {2} 的文件。请先手动安装该前置，或更换目标实例的游戏版本 / 加载器后重试。",
                ids, plan.GameVersion ?? "任意版本", plan.Loader ?? "任意加载器"));
        }

        int total = dependencyPlan.Prerequisites.Count;
        for (int index = 0; index < total; index++)
        {
            task.Token.ThrowIfCancellationRequested();
            CurseForgeFile dependency = dependencyPlan.Prerequisites[index];
            task.Report(index * 100.0 / (total + 1), detail: L.T("Download.Resource.InstallingDependency", "正在安装前置 {0}…", dependency.DisplayTitle));
            CurseForgeDownloadResult dependencyResolved = await catalog
                .ResolveDownloadAsync(dependency.ModId, dependency.Id, task.Token)
                .ConfigureAwait(true);
            if (!dependencyResolved.IsAvailable || string.IsNullOrWhiteSpace(dependencyResolved.Url))
            {
                string reason = string.IsNullOrWhiteSpace(dependencyResolved.Reason)
                    ? L.T("Download.Resource.CurseForge.UnavailableGeneric", "CurseForge 未返回可用下载地址（作者可能未允许第三方分发，或文件已不可用）。")
                    : dependencyResolved.Reason!;
                throw new InvalidOperationException(L.T("Download.Resource.DependencyUnavailable", "无法自动安装前置「{0}」：{1}", dependency.DisplayTitle, reason));
            }

            CurseForgeFile actual = dependencyResolved.File ?? dependency;
            long expectedSize = actual.FileLength > 0 ? actual.FileLength : 0;
            string targetPath = Path.Combine(targetDirectory, SanitizeCurseForgeFileName(actual.FileName));
            if (!File.Exists(targetPath)) task.RegisterCleanup(targetPath);
            double start = index * 100.0 / (total + 1);
            double width = 100.0 / (total + 1);
            var dependencyProgress = new Progress<long>(received =>
            {
                double share = expectedSize > 0 ? Math.Clamp(received * 1.0 / expectedSize, 0, 1) : 0.5;
                task.Report(start + share * width, detail: actual.FileName);
            });
            await DownloadCurseForgeFileAtomicAsync(
                dependencyResolved.Url!, targetDirectory, actual.FileName, expectedSize, actual.Sha1, dependencyProgress, task.Token).ConfigureAwait(true);
        }
        return total;
    }

    /// <summary>CurseForge 整合包在线安装：解析出的 zip 下载到 downloads/（临时文件 + SHA-1 校验），再交给现有 CurseForgeBundleInstall 安装到新实例目录。</summary>
    private async Task InstallCurseForgeModpackAsync(CurseForgeFile file, ResourceInstallPlan plan, string url, string gameDirectory, string apiKey, DownloadTaskHandle task)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(L.T("Download.Resource.CurseForge.NoKeyForModpack", "安装 CurseForge 整合包需要 API Key，请先到「设置 → 下载」填写 CurseForge API Key。"));
        }
        string downloads = Path.Combine(gameDirectory, "downloads");
        Directory.CreateDirectory(downloads);
        string zipName = SanitizeCurseForgeFileName(file.FileName);
        if (!zipName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) zipName += ".zip";
        string zipPath = Path.Combine(downloads, zipName);
        if (!File.Exists(zipPath)) task.RegisterCleanup(zipPath);

        long size = file.FileLength > 0 ? file.FileLength : 0;
        task.Report(2, detail: L.T("Download.Resource.CurseForge.DownloadingModpack", "正在下载整合包 {0}…", file.FileName));
        var downloadProgress = new Progress<long>(received =>
        {
            double percent = size > 0 ? Math.Clamp(received * 15.0 / size, 2, 17) : 8;
            task.Report(percent, detail: file.FileName);
        });
        await DownloadCurseForgeFileAtomicAsync(url, downloads, zipName, size, file.Sha1, downloadProgress, task.Token).ConfigureAwait(true);

        string instanceName = SanitizeDirectoryName(plan.DisplayName);
        // 自包含实例：把真正的游戏根目录交给核心并显式传入实例 ID，
        // overrides/下载文件/加载器版本目录由核心统一写进 versions/<instanceName>。
        string instanceDirectory = Path.Combine(gameDirectory, "versions", instanceName);
        bool existed = Directory.Exists(instanceDirectory);

        var installProgress = new Progress<ModpackInstallProgress>(value => task.Report(
            17 + (value.TotalFiles > 0 ? Math.Clamp(value.CompletedFiles * 82.0 / value.TotalFiles, 0, 82) : 40),
            value.Phase));
        ModpackInstallResult result = await CurseForgeBundleInstall.InstallAsync(
            zipPath,
            gameDirectory,
            apiKey,
            new ModpackInstallOptions
            {
                InstallLoader = true,
                JavaExecutable = YamlRead.JavaExecutable,
                InstanceId = instanceName,
            },
            installProgress,
            task.Token).ConfigureAwait(true);
        if (result.Errors.Count > 0)
        {
            if (!existed && Directory.Exists(instanceDirectory)
                && !Directory.EnumerateFileSystemEntries(instanceDirectory).Any())
            {
                try { Directory.Delete(instanceDirectory); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            // 有错误时绝不报成功：任务失败并保留具体原因。
            throw new InvalidOperationException(string.Join("；", result.Errors));
        }
        if (result.Warnings.Count > 0)
        {
            task.Report(100, detail: L.T("Download.Resource.CurseForge.ModpackWarnings", "{0} 个文件未安装（作者可能关闭了第三方分发）", result.Warnings.Count));
        }
    }
}
