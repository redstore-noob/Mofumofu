using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download.Minecraft;
using MofuCore.Mods;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>安装前冲突检查接缝。默认实现调用 MofuCore.Mods.ModConflictChecker；无头测试可注入假报告。</summary>
internal interface IInstallConflictChecker
{
    Task<InstallConflictReport> CheckAsync(InstallConflictRequest request, CancellationToken cancellationToken);
}

/// <summary>把 MofuCore.Mods 的冲突报告映射为界面层视图模型。</summary>
internal static class ModConflictReportMapper
{
    public static InstallConflictReport Map(ModConflictReport report)
    {
        var items = new List<InstallConflictItem>();
        foreach (ModConflictIssue issue in report.Errors ?? []) items.Add(MapIssue(issue, InstallConflictSeverity.Error));
        foreach (ModConflictIssue issue in report.Warnings ?? []) items.Add(MapIssue(issue, InstallConflictSeverity.Warning));
        foreach (ModConflictIssue issue in report.Infos ?? []) items.Add(MapIssue(issue, InstallConflictSeverity.Info));

        var missing = new List<MissingDependencyItem>();
        foreach (MissingRequiredDependency dependency in report.MissingRequiredDependencies ?? [])
        {
            string title = !string.IsNullOrWhiteSpace(dependency.Title)
                ? dependency.Title
                : !string.IsNullOrWhiteSpace(dependency.Slug)
                    ? dependency.Slug
                    : !string.IsNullOrWhiteSpace(dependency.ModId) ? dependency.ModId : dependency.ProjectId;
            missing.Add(new MissingDependencyItem
            {
                ProjectId = dependency.ProjectId ?? string.Empty,
                VersionId = string.IsNullOrWhiteSpace(dependency.VersionId) ? null : dependency.VersionId,
                Title = title ?? string.Empty,
                VersionRange = string.IsNullOrWhiteSpace(dependency.VersionRange) || dependency.VersionRange == "*" ? null : dependency.VersionRange,
                RequiredBy = dependency.RequiredBy?.Where(name => !string.IsNullOrWhiteSpace(name)).ToList() ?? [],
                AutoInstallable = dependency.AutoInstallable,
            });
        }

        return new InstallConflictReport { Items = items, MissingDependencies = missing };
    }

    public static InstallConflictItem MapIssue(ModConflictIssue issue, InstallConflictSeverity severity) => new()
    {
        Severity = severity,
        Kind = issue.Code.ToString(),
        Title = TitleFor(issue.Code),
        Detail = issue.Message,
        OtherProjectId = string.IsNullOrWhiteSpace(issue.RelatedProjectId) ? null : issue.RelatedProjectId,
        OtherProjectTitle = string.IsNullOrWhiteSpace(issue.RelatedProjectId) ? null : issue.RelatedProjectId,
        OtherVersion = null,
        IconUrl = null,
    };

    public static string TitleFor(ModConflictCode code) => code switch
    {
        ModConflictCode.LoaderMismatch => L.T("Download.Conflict.Code.LoaderMismatch", "加载器不匹配"),
        ModConflictCode.GameVersionMismatch => L.T("Download.Conflict.Code.GameVersionMismatch", "游戏版本不匹配"),
        ModConflictCode.IncompatibleMod => L.T("Download.Conflict.Code.IncompatibleMod", "不兼容冲突"),
        ModConflictCode.ModIdCollision => L.T("Download.Conflict.Code.ModIdCollision", "模组 ID 冲突"),
        ModConflictCode.MissingRequiredDependency => L.T("Download.Conflict.Code.MissingRequiredDependency", "缺少必需前置"),
        ModConflictCode.DependencyVersionMismatch => L.T("Download.Conflict.Code.DependencyVersionMismatch", "前置版本不匹配"),
        ModConflictCode.DuplicateMod => L.T("Download.Conflict.Code.DuplicateMod", "重复安装"),
        ModConflictCode.CandidateJarUnreadable => L.T("Download.Conflict.Code.CandidateJarUnreadable", "本地文件无法读取"),
        ModConflictCode.MalformedModFile => L.T("Download.Conflict.Code.MalformedModFile", "已安装模组损坏"),
        ModConflictCode.OptionalDependencyMissing => L.T("Download.Conflict.Code.OptionalDependencyMissing", "缺少可选前置"),
        _ => code.ToString(),
    };
}

/// <summary>
/// 默认冲突检查器：调用 MofuCore.Mods.ModConflictChecker（只读扫描目标 mods 目录 + 候选元数据）。
/// 仅处理模组（.jar）；检查本身失败时返回 CheckUnavailable 报告，界面提示后仍允许继续安装。
/// </summary>
internal sealed class CoreInstallConflictChecker : IInstallConflictChecker
{
    public async Task<InstallConflictReport> CheckAsync(InstallConflictRequest request, CancellationToken cancellationToken)
    {
        try
        {
            ModInstallCandidate candidate = BuildCandidate(request);
            ModLoaderKind loader = MapLoaderKind(request.Loader);
            ModTargetContext target;
            if (!string.IsNullOrWhiteSpace(request.TargetInstanceId))
            {
                target = ModTargetContextResolver.Resolve(
                    request.GameDirectory,
                    request.TargetInstanceId!,
                    instanceName: request.TargetInstanceId,
                    modsDirectory: request.TargetDirectory,
                    gameVersion: request.GameVersion,
                    loader: loader);
            }
            else
            {
                // 目标是游戏根目录（共享 mods）：没有实例可解析时，用候选自身的加载器 / 游戏版本做兼容性基准，
                // 仍会检查重复安装、显式不兼容声明与缺失必需前置。
                ModLoaderKind fallbackLoader = loader;
                string? fallbackVersion = request.GameVersion;
                if (fallbackLoader == ModLoaderKind.Vanilla)
                {
                    fallbackLoader = MapLoaderKind(candidate.Loaders.FirstOrDefault());
                    fallbackVersion ??= candidate.GameVersions.FirstOrDefault();
                }
                target = ModTargetContextResolver.Resolve(
                    request.GameDirectory,
                    string.Empty,
                    instanceName: null,
                    modsDirectory: request.TargetDirectory,
                    gameVersion: fallbackVersion,
                    loader: fallbackLoader);
            }

            ModConflictCheckRequest checkRequest = new()
            {
                Target = target,
                Candidate = candidate,
            };
            ModConflictReport report = await ModConflictChecker.CheckAsync(checkRequest, cancellationToken).ConfigureAwait(true);
            return ModConflictReportMapper.Map(report);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return InstallConflictReport.Unavailable(ex.Message);
        }
    }

    internal static ModInstallCandidate BuildCandidate(InstallConflictRequest request)
    {
        List<ModInstallDependency> dependencies = (request.Dependencies ?? [])
            .Where(dependency => dependency is not null)
            .Select(dependency => new ModInstallDependency
            {
                ProjectId = dependency.ProjectId ?? string.Empty,
                VersionId = dependency.VersionId ?? string.Empty,
                Kind = MapDependencyKind(dependency.Kind),
                FileName = dependency.FileName ?? string.Empty,
            })
            .ToList();
        return new ModInstallCandidate
        {
            ProjectId = request.ProjectId ?? string.Empty,
            Slug = request.Slug ?? string.Empty,
            Title = string.IsNullOrWhiteSpace(request.ProjectTitle) ? request.ProjectId ?? string.Empty : request.ProjectTitle,
            VersionId = request.VersionId ?? string.Empty,
            VersionName = request.VersionName ?? string.Empty,
            GameVersions = request.GameVersions?.ToList() ?? [],
            Loaders = request.Loaders?.ToList() ?? [],
            Dependencies = dependencies,
            FileName = request.FileName ?? string.Empty,
            ModId = string.Empty,
        };
    }

    internal static ModDependencyKind MapDependencyKind(string? kind) => (kind ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "optional" => ModDependencyKind.Optional,
        "incompatible" => ModDependencyKind.Incompatible,
        "embedded" => ModDependencyKind.Embedded,
        _ => ModDependencyKind.Required,
    };

    internal static ModLoaderKind MapLoaderKind(string? loader) => (loader ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "fabric" => ModLoaderKind.Fabric,
        "quilt" => ModLoaderKind.Quilt,
        "forge" => ModLoaderKind.Forge,
        "neoforge" => ModLoaderKind.NeoForge,
        "liteloader" => ModLoaderKind.LiteLoader,
        "legacyfabric" => ModLoaderKind.LegacyFabric,
        "cleanroom" => ModLoaderKind.Cleanroom,
        _ => ModLoaderKind.Vanilla,
    };
}
