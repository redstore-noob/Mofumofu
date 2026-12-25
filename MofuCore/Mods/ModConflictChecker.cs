using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download.Minecraft;
using MofuCore.Tools;

namespace MofuCore.Mods;

/// <summary>
/// 安装前模组冲突检测。纯本地只读、确定性：相同输入（目标上下文、候选、mods 目录内容）返回相同的结论；
/// 不联网、不加载 / 执行任何 jar 代码、不修改任何文件、不读取启动器配置。
///
/// 检测内容：
/// 1. 已安装 / 重复模组（同项目 / 同模组 ID）→ Warning DuplicateMod；不同模组占用同一 ID → Error ModIdCollision；
/// 2. 不兼容声明：候选（本地元数据 breaks/conflicts/incompatible，或候选依赖里的 incompatible）指向已安装 / 同批候选，
///    或已安装 / 同批候选的 breaks/conflicts/incompatible 指向待安装候选 → Error IncompatibleMod；
/// 3. 缺失必需前置（未安装且不在批次中）→ Error MissingRequiredDependency，并进入 MissingRequiredDependencies；
/// 4. 加载器不匹配 → Error LoaderMismatch；游戏版本不匹配 → Error GameVersionMismatch；
/// 5. 可选 / 推荐前置缺失 → Info OptionalDependencyMissing；
/// 6. 前置已存在但版本范围不满足 → Error DependencyVersionMismatch（best effort，无法判断时不报）。
/// </summary>
public static class ModConflictChecker
{
    private static readonly HashSet<string> LoaderProvidedIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "java", "fabricloader", "fabric-loader", "fabric_loader", "fabricloom",
        "quilt_loader", "quilt-loader", "quiltloader",
        "forge", "neoforge", "neoforge-loader", "neoforged", "neoforgeloader",
    };

    private static readonly Regex TrailingVersionPattern = new(
        @"(\d+(?:\.\d+)+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FileNameVersionPattern = new(
        @"^(?<id>.+?)[-_ ]v?(?<ver>\d+(?:\.\d+)+(?:[-+._][0-9A-Za-z.+_-]+)?)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex McPrefixPattern = new(
        @"^mc\d+(?:\.\d+)+[-_]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// 异步检测入口：把本地只读扫描放到线程池，不阻塞 UI 线程；支持取消。除 <paramref name="request"/> 为 null
    /// 抛 <see cref="ArgumentNullException"/> 或取消抛 <see cref="OperationCanceledException"/> 外不会抛出：损坏文件只产生 Warning。
    /// </summary>
    public static Task<ModConflictReport> CheckAsync(ModConflictCheckRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => Check(request, cancellationToken), cancellationToken);
    }

    /// <summary>同步版本（测试或已在后台线程时使用）。语义与 <see cref="CheckAsync"/> 完全一致。</summary>
    public static ModConflictReport Check(ModConflictCheckRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        ModTargetContext target = request.Target ?? new ModTargetContext();
        ModInstallCandidate primary = request.Candidate ?? new ModInstallCandidate();
        IReadOnlyList<ModInstallCandidate> additional = request.AdditionalCandidates ?? [];

        var issues = new List<ModConflictIssue>();
        var missingBuilders = new List<MissingBuilder>();
        var optionalBuilders = new List<MissingBuilder>();
        var pairKeys = new HashSet<string>(StringComparer.Ordinal);

        // ---------------- 1. 批次归一化 + 候选本地 jar 元数据 ----------------
        var infos = new List<CandidateInfo>();
        for (int index = 0; index < 1 + additional.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ModInstallCandidate raw;
            bool isPrimary = index == 0;
            if (isPrimary)
            {
                raw = primary;
            }
            else
            {
                raw = additional[index - 1];
                if (raw is null || IsEmptyCandidate(raw)) continue;
                bool duplicateEntry = false;
                foreach (CandidateInfo existing in infos)
                {
                    if (IsSameEntry(existing.Candidate, raw)) { duplicateEntry = true; break; }
                }
                if (duplicateEntry) continue;
            }

            CandidateInfo info = BuildCandidateInfo(infos.Count, raw, isPrimary, issues, cancellationToken);
            infos.Add(info);
        }

        // ---------------- 2. 扫描已安装模组 ----------------
        InstalledModScanResult scan = InstalledModScanner.Scan(target.ModsDirectory, ModScannerLimits.Default, cancellationToken);
        foreach (ModScanWarning warning in scan.Warnings)
        {
            issues.Add(new ModConflictIssue
            {
                Code = ModConflictCode.MalformedModFile,
                Severity = ModConflictSeverity.Warning,
                Message = warning.Message,
                InstalledFileName = warning.FileName,
                Files = warning.FileName.Length > 0 ? [warning.FileName] : [],
            });
        }

        IReadOnlyList<InstalledMod> installed = scan.Mods;
        var activeInstalled = new List<InstalledMod>();
        foreach (InstalledMod im in installed)
        {
            if (IsInstalledModActive(im, target.Loader)) activeInstalled.Add(im);
        }

        // ---------------- 3. 加载器 / 游戏版本 ----------------
        foreach (CandidateInfo info in infos)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (target.Loader == ModLoaderKind.Vanilla)
            {
                issues.Add(CreateIssue(
                    ModConflictCode.LoaderMismatch,
                    ModConflictSeverity.Error,
                    $"当前实例是原版（Vanilla），没有安装模组加载器，无法安装 {CandidateLabel(info)}。",
                    info));
            }
            else
            {
                List<string> declaredLoaders = NormalizeLoaderList(info.Candidate.Loaders);
                IReadOnlyList<string> compatible = ModLoaderNames.CompatibleModLoaderKeys(target.Loader);
                if (declaredLoaders.Count > 0 && !declaredLoaders.Any(key => compatible.Contains(key, StringComparer.Ordinal)))
                {
                    issues.Add(CreateIssue(
                        ModConflictCode.LoaderMismatch,
                        ModConflictSeverity.Error,
                        $"待安装的 {CandidateLabel(info)} 不支持当前实例的加载器：所选版本仅支持 {DisplayLoaderList(declaredLoaders)}，而实例使用 {ModLoaderNames.DisplayName(target.Loader)} 加载器。",
                        info));
                }
                else if (info.MetadataLoaders.Count > 0 && !info.MetadataLoaders.Any(key => compatible.Contains(key, StringComparer.Ordinal)))
                {
                    issues.Add(CreateIssue(
                        ModConflictCode.LoaderMismatch,
                        ModConflictSeverity.Error,
                        $"待安装的 {CandidateLabel(info)} 本地文件元数据只适配 {DisplayLoaderList(info.MetadataLoaders)}，与当前实例的 {ModLoaderNames.DisplayName(target.Loader)} 加载器不匹配。",
                        info));
                }
            }

            string targetVersion = (target.GameVersion ?? "").Trim();
            if (targetVersion.Length > 0)
            {
                List<string> listedVersions = NormalizeStringList(info.Candidate.GameVersions);
                if (listedVersions.Count > 0)
                {
                    if (!listedVersions.Any(version => MatchesGameVersion(version, targetVersion)))
                    {
                        issues.Add(CreateIssue(
                            ModConflictCode.GameVersionMismatch,
                            ModConflictSeverity.Error,
                            $"待安装的 {CandidateLabel(info)} 不支持当前游戏版本 {targetVersion}（所选版本仅支持：{string.Join("、", listedVersions)}）。",
                            info));
                    }
                }
                else if (info.LocalDepends.Count > 0)
                {
                    // 版本列表缺失时，退而使用候选本地元数据里声明的 minecraft 版本范围（best effort）。
                    foreach (ModDependency dependency in info.LocalDepends)
                    {
                        if (!dependency.ModId.Equals("minecraft", StringComparison.OrdinalIgnoreCase)) continue;
                        string range = (dependency.VersionRange ?? "").Trim();
                        if (range.Length == 0 || range == "*") continue;
                        if (ModVersionRange.TryMatch(range, targetVersion, out bool matched) && !matched)
                        {
                            issues.Add(CreateIssue(
                                ModConflictCode.GameVersionMismatch,
                                ModConflictSeverity.Error,
                                $"待安装的 {CandidateLabel(info)} 在元数据中声明需要 Minecraft {range}，但当前实例是 {targetVersion}。",
                                info));
                            break;
                        }
                    }
                }
            }
        }

        // ---------------- 4. 已安装 / 重复模组与模组 ID 冲突 ----------------
        foreach (CandidateInfo info in infos)
        {
            foreach (InstalledMod im in activeInstalled)
            {
                string installedIdNorm = NormalizeId(im.ModId);
                if (installedIdNorm.Length == 0 || !info.DuplicateIds.Contains(installedIdNorm)) continue;

                if (IsSameInstalledMod(info, im))
                {
                    issues.Add(CreateIssue(
                        ModConflictCode.DuplicateMod,
                        ModConflictSeverity.Warning,
                        BuildDuplicateMessage(info, im),
                        info,
                        installedModId: im.ModId,
                        installedFileName: im.FileName,
                        files: [im.FileName]));
                }
                else
                {
                    issues.Add(CreateIssue(
                        ModConflictCode.ModIdCollision,
                        ModConflictSeverity.Error,
                        $"模组 ID「{im.ModId}」已被已安装的 {InstalledLabel(im)} 占用；待安装的 {CandidateLabel(info)} 也声明了同一个模组 ID，两个不同的模组不能同时安装。",
                        info,
                        installedModId: im.ModId,
                        installedFileName: im.FileName,
                        files: [im.FileName]));
                }
            }
        }

        // ---------------- 5. 批次内部重复 / 模组 ID 冲突 ----------------
        for (int i = 0; i < infos.Count; i++)
        {
            for (int j = i + 1; j < infos.Count; j++)
            {
                CandidateInfo left = infos[i];
                CandidateInfo right = infos[j];
                bool sameProject = left.ProjectId.Length > 0 && right.ProjectId.Length > 0 &&
                                   string.Equals(left.ProjectId, right.ProjectId, StringComparison.OrdinalIgnoreCase);
                var shared = new List<string>();
                foreach (string normalized in left.DuplicateIds)
                {
                    if (right.DuplicateIds.Contains(normalized)) shared.Add(normalized);
                }
                if (!sameProject && shared.Count == 0) continue;

                if (sameProject)
                {
                    issues.Add(CreateIssue(
                        ModConflictCode.DuplicateMod,
                        ModConflictSeverity.Warning,
                        $"同一批次中重复选择了模组「{left.DisplayName}」的多个版本：{CandidateLabel(left)} 与 {CandidateLabel(right)}；同时安装会产生重复的模组 ID，请只保留一个版本。",
                        right,
                        relatedProjectId: left.ProjectId));
                    continue;
                }

                bool bothProjectsKnown = left.ProjectId.Length > 0 && right.ProjectId.Length > 0;
                bool sameSlug = left.Slug.Length > 0 && right.Slug.Length > 0 &&
                                string.Equals(NormalizeId(left.Slug), NormalizeId(right.Slug), StringComparison.Ordinal);
                bool sharedName = left.Names.Overlaps(right.Names);
                bool sharedFileName = left.FileNameIds.Overlaps(right.FileNameIds);
                bool sameMod = !bothProjectsKnown && (sameSlug || sharedName || sharedFileName);
                string sharedRaw = RawId(left, shared[0]) ?? RawId(right, shared[0]) ?? shared[0];
                if (sameMod)
                {
                    issues.Add(CreateIssue(
                        ModConflictCode.DuplicateMod,
                        ModConflictSeverity.Warning,
                        $"同一批次中的 {CandidateLabel(left)} 与 {CandidateLabel(right)} 看起来是同一个模组（模组 ID「{sharedRaw}」重复），同时安装可能产生重复的模组 ID，请只保留一个。",
                        right,
                        relatedProjectId: left.ProjectId));
                }
                else
                {
                    issues.Add(CreateIssue(
                        ModConflictCode.ModIdCollision,
                        ModConflictSeverity.Error,
                        $"同一批次中的 {CandidateLabel(left)} 与 {CandidateLabel(right)} 声明了相同的模组 ID「{sharedRaw}」，两个不同的模组不能一起安装。",
                        right,
                        relatedProjectId: left.ProjectId));
                }
            }
        }

        // ---------------- 6. 不兼容声明：已安装 / 同批候选 → 待安装候选 ----------------
        foreach (InstalledMod im in activeInstalled)
        {
            foreach (ModDependency breaks in im.Breaks)
            {
                string targetNorm = NormalizeId(breaks.ModId);
                if (targetNorm.Length == 0) continue;
                foreach (CandidateInfo info in infos)
                {
                    if (!info.ConflictTargetIds.Contains(targetNorm)) continue;
                    if (!RangeConflicts(breaks.VersionRange, info.VersionText)) continue;
                    if (!pairKeys.Add(PairKey(info.Key, InstalledKey(im)))) continue;
                    issues.Add(CreateIssue(
                        ModConflictCode.IncompatibleMod,
                        ModConflictSeverity.Error,
                        $"已安装的 {InstalledLabel(im)} 声明与待安装的 {CandidateLabel(info)} 不兼容（版本范围 {RangeText(breaks.VersionRange)}），同时安装可能导致游戏启动失败或崩溃。",
                        info,
                        installedModId: im.ModId,
                        installedFileName: im.FileName,
                        files: [im.FileName]));
                }
            }
        }

        // ---------------- 7. 不兼容声明：待安装候选 → 已安装 / 同批候选 ----------------
        foreach (CandidateInfo info in infos)
        {
            foreach (ModInstallDependency dependency in info.Dependencies)
            {
                if (dependency.Kind != ModDependencyKind.Incompatible) continue;
                DependencyQuery query = FromInstallDependency(dependency, ModDependencyKind.Incompatible);
                if (!query.HasIdentity) continue;

                foreach (InstalledMod im in activeInstalled)
                {
                    if (!MatchesInstalledDependency(query, im)) continue;
                    if (!pairKeys.Add(PairKey(info.Key, InstalledKey(im)))) continue;
                    issues.Add(CreateIssue(
                        ModConflictCode.IncompatibleMod,
                        ModConflictSeverity.Error,
                        $"待安装的 {CandidateLabel(info)} 声明与已安装的 {InstalledLabel(im)} 不兼容，同时安装可能导致游戏启动失败或崩溃。",
                        info,
                        relatedProjectId: query.ProjectId,
                        installedModId: im.ModId,
                        installedFileName: im.FileName,
                        files: [im.FileName]));
                }

                foreach (CandidateInfo other in infos)
                {
                    if (ReferenceEquals(other, info)) continue;
                    if (!MatchesBatchDependency(query, other, isSelf: false)) continue;
                    if (!pairKeys.Add(PairKey(info.Key, other.Key))) continue;
                    issues.Add(CreateIssue(
                        ModConflictCode.IncompatibleMod,
                        ModConflictSeverity.Error,
                        $"待安装的 {CandidateLabel(info)} 声明与同批安装的 {CandidateLabel(other)} 不兼容，不能一起安装。",
                        info,
                        relatedProjectId: other.ProjectId));
                }
            }

            foreach (ModDependency breaks in info.LocalBreaks)
            {
                string targetNorm = NormalizeId(breaks.ModId);
                if (targetNorm.Length == 0 || info.DuplicateIds.Contains(targetNorm)) continue;

                foreach (InstalledMod im in activeInstalled)
                {
                    if (!InstalledHasId(im, targetNorm)) continue;
                    if (!RangeConflicts(breaks.VersionRange, im.Version)) continue;
                    if (!pairKeys.Add(PairKey(info.Key, InstalledKey(im)))) continue;
                    issues.Add(CreateIssue(
                        ModConflictCode.IncompatibleMod,
                        ModConflictSeverity.Error,
                        $"待安装的 {CandidateLabel(info)} 在元数据中声明与已安装的 {InstalledLabel(im)} 不兼容（版本范围 {RangeText(breaks.VersionRange)}），同时安装可能导致游戏启动失败或崩溃。",
                        info,
                        installedModId: im.ModId,
                        installedFileName: im.FileName,
                        files: [im.FileName]));
                }

                foreach (CandidateInfo other in infos)
                {
                    if (ReferenceEquals(other, info)) continue;
                    if (!other.ConflictTargetIds.Contains(targetNorm)) continue;
                    if (!RangeConflicts(breaks.VersionRange, other.VersionText)) continue;
                    if (!pairKeys.Add(PairKey(info.Key, other.Key))) continue;
                    issues.Add(CreateIssue(
                        ModConflictCode.IncompatibleMod,
                        ModConflictSeverity.Error,
                        $"待安装的 {CandidateLabel(info)} 在元数据中声明与同批安装的 {CandidateLabel(other)} 不兼容（版本范围 {RangeText(breaks.VersionRange)}），不能一起安装。",
                        info,
                        relatedProjectId: other.ProjectId));
                }
            }
        }

        // ---------------- 8. 依赖：缺失必需 / 可选 / 版本范围 ----------------
        foreach (CandidateInfo info in infos)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (ModInstallDependency dependency in info.Dependencies)
            {
                if (dependency.Kind is ModDependencyKind.Incompatible or ModDependencyKind.Embedded) continue;
                DependencyQuery query = FromInstallDependency(dependency, dependency.Kind);
                if (!query.HasIdentity) continue;
                ResolveDependency(query, info, infos, activeInstalled, issues, missingBuilders, optionalBuilders, optional: dependency.Kind == ModDependencyKind.Optional);
            }

            foreach (ModDependency dependency in info.LocalDepends)
            {
                if (IsLoaderOrMinecraft(dependency.ModId)) continue;
                string norm = NormalizeId(dependency.ModId);
                if (norm.Length == 0 || info.TopIds.Contains(norm)) continue;
                var query = new DependencyQuery
                {
                    ModId = dependency.ModId.Trim(),
                    VersionRange = (dependency.VersionRange ?? "*").Trim(),
                    Kind = ModDependencyKind.Required,
                };
                ResolveDependency(query, info, infos, activeInstalled, issues, missingBuilders, optionalBuilders, optional: false);
            }

            foreach (ModDependency dependency in info.LocalRecommends)
            {
                if (IsLoaderOrMinecraft(dependency.ModId)) continue;
                string norm = NormalizeId(dependency.ModId);
                if (norm.Length == 0 || info.TopIds.Contains(norm)) continue;
                var query = new DependencyQuery
                {
                    ModId = dependency.ModId.Trim(),
                    VersionRange = (dependency.VersionRange ?? "*").Trim(),
                    Kind = ModDependencyKind.Optional,
                };
                ResolveDependency(query, info, infos, activeInstalled, issues, missingBuilders, optionalBuilders, optional: true);
            }
        }

        // ---------------- 9. 汇总缺失前置 → 问题与报告 ----------------
        var missing = new List<MissingRequiredDependency>();
        foreach (MissingBuilder builder in missingBuilders
                     .OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(item => item.ProjectId, StringComparer.Ordinal))
        {
            string title = builder.Title.Length > 0 ? builder.Title : FirstNonEmpty(builder.Slug, builder.ModId, builder.ProjectId, builder.VersionId, "未知前置");
            var entry = new MissingRequiredDependency
            {
                ProjectId = builder.ProjectId,
                VersionId = builder.VersionId,
                Title = title,
                Slug = builder.Slug,
                ModId = builder.ModId,
                VersionRange = string.Join("；", builder.Ranges),
                RequiredBy = builder.RequiredBy.ToArray(),
                RequiredByProjectIds = builder.RequiredByProjectIds.ToArray(),
            };
            missing.Add(entry);

            string rangeText = entry.VersionRange.Length > 0 ? $"（要求版本：{entry.VersionRange}）" : "";
            string idText = "";
            if (entry.ProjectId.Length > 0 || entry.VersionId.Length > 0)
            {
                var parts = new List<string>();
                if (entry.ProjectId.Length > 0) parts.Add($"项目 {entry.ProjectId}");
                if (entry.VersionId.Length > 0) parts.Add($"版本 {entry.VersionId}");
                idText = $"（{string.Join("，", parts)}）";
            }
            string autoText = entry.AutoInstallable ? "可在安装时自动下载安装。" : "未提供项目或版本信息，需要手动安装。";
            string owners = entry.RequiredBy.Count > 0 ? string.Join("、", entry.RequiredBy) : "";
            CandidateInfo? ownerInfo = infos.FirstOrDefault(item => entry.RequiredByProjectIds.Contains(item.ProjectId, StringComparer.OrdinalIgnoreCase));
            issues.Add(CreateIssue(
                ModConflictCode.MissingRequiredDependency,
                ModConflictSeverity.Error,
                $"缺少必需的前置模组「{title}」{rangeText}{idText}，安装「{owners}」前需要先安装它；{autoText}",
                ownerInfo,
                relatedProjectId: entry.ProjectId,
                installedModId: entry.ModId));
        }

        foreach (MissingBuilder builder in optionalBuilders
                     .OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(item => item.ProjectId, StringComparer.Ordinal))
        {
            string title = builder.Title.Length > 0 ? builder.Title : FirstNonEmpty(builder.Slug, builder.ModId, builder.ProjectId, builder.VersionId, "未知前置");
            string owners = builder.RequiredBy.Count > 0 ? string.Join("、", builder.RequiredBy) : "";
            CandidateInfo? ownerInfo = infos.FirstOrDefault(item => builder.RequiredByProjectIds.Contains(item.ProjectId, StringComparer.OrdinalIgnoreCase));
            issues.Add(CreateIssue(
                ModConflictCode.OptionalDependencyMissing,
                ModConflictSeverity.Info,
                $"可选 / 推荐前置「{title}」未安装（{owners} 推荐安装），不影响本次安装。",
                ownerInfo,
                relatedProjectId: builder.ProjectId,
                installedModId: builder.ModId));
        }

        IReadOnlyList<ModConflictIssue> errors = issues
            .Where(issue => issue.Severity == ModConflictSeverity.Error)
            .OrderBy(issue => issue.Code)
            .ThenBy(issue => issue.Message, StringComparer.Ordinal)
            .ToArray();
        IReadOnlyList<ModConflictIssue> warnings = issues
            .Where(issue => issue.Severity == ModConflictSeverity.Warning)
            .OrderBy(issue => issue.Code)
            .ThenBy(issue => issue.Message, StringComparer.Ordinal)
            .ToArray();
        IReadOnlyList<ModConflictIssue> infosList = issues
            .Where(issue => issue.Severity == ModConflictSeverity.Info)
            .OrderBy(issue => issue.Code)
            .ThenBy(issue => issue.Message, StringComparer.Ordinal)
            .ToArray();

        return new ModConflictReport
        {
            Target = target,
            Candidate = primary,
            Batch = infos.Select(info => info.Candidate).ToArray(),
            Errors = errors,
            Warnings = warnings,
            Infos = infosList,
            MissingRequiredDependencies = missing,
            InstalledMods = installed,
        };
    }

    // ======================= 依赖解析 =======================

    private static void ResolveDependency(
        DependencyQuery query,
        CandidateInfo owner,
        List<CandidateInfo> infos,
        List<InstalledMod> activeInstalled,
        List<ModConflictIssue> issues,
        List<MissingBuilder> missingBuilders,
        List<MissingBuilder> optionalBuilders,
        bool optional)
    {
        // 自己依赖自己：忽略。
        if (query.ProjectId.Length > 0 && owner.ProjectId.Length > 0 && string.Equals(query.ProjectId, owner.ProjectId, StringComparison.OrdinalIgnoreCase)) return;
        if (query.VersionId.Length > 0 && owner.VersionId.Length > 0 && string.Equals(query.VersionId, owner.VersionId, StringComparison.OrdinalIgnoreCase)) return;

        var matches = new List<DependencyMatch>();
        foreach (InstalledMod im in activeInstalled)
        {
            if (MatchesInstalledDependency(query, im)) matches.Add(new DependencyMatch(im.Version, im.FileName, "installed", im.DisplayName));
        }
        foreach (CandidateInfo other in infos)
        {
            bool isSelf = ReferenceEquals(other, owner);
            if (MatchesBatchDependency(query, other, isSelf))
            {
                // 自身内嵌 / provides 提供的依赖版本无法从外层版本推断，按「版本未知」处理，避免用外层版本误判范围。
                matches.Add(new DependencyMatch(isSelf ? "" : other.VersionText, other.FileName, "batch", other.DisplayName));
            }
        }

        if (optional)
        {
            if (matches.Count == 0) AddMissing(optionalBuilders, query, owner);
            return;
        }

        if (matches.Count == 0)
        {
            AddMissing(missingBuilders, query, owner);
            return;
        }

        string range = (query.VersionRange ?? "").Trim();
        if (range.Length == 0 || range == "*") return;

        bool satisfied = false;
        var mismatchedVersions = new List<string>();
        var files = new List<string>();
        foreach (DependencyMatch match in matches)
        {
            if (match.Source == "installed" && match.FileName.Length > 0 && !files.Contains(match.FileName, StringComparer.OrdinalIgnoreCase))
                files.Add(match.FileName);

            string version = (match.Version ?? "").Trim();
            if (version.Length == 0) { satisfied = true; break; } // 版本未知（例如由候选自身内嵌模块提供）：不误报。
            if (!TryEvaluateRange(range, version, out bool matched)) { satisfied = true; break; } // 无法判断区间语义：不误报。
            if (matched) { satisfied = true; break; }
            if (!mismatchedVersions.Contains(version, StringComparer.OrdinalIgnoreCase)) mismatchedVersions.Add(version);
        }
        if (satisfied) return;

        // 提示里优先使用已安装 / 同批候选的展示名（如 Fabric API），没有时退回依赖标识（如 fabric-api）。
        string depName = matches.Select(match => match.Label).FirstOrDefault(label => !string.IsNullOrWhiteSpace(label)) ?? "";
        if (depName.Length == 0) depName = DisplayDependency(query);
        string provided = mismatchedVersions.Count > 0 ? string.Join(" / ", mismatchedVersions) : "未知版本";
        issues.Add(CreateIssue(
            ModConflictCode.DependencyVersionMismatch,
            ModConflictSeverity.Error,
            $"前置「{depName}」的版本不满足要求：{CandidateLabel(owner)} 需要版本范围 {range}，但现有的是 {provided}。请升级或更换该前置，或改用适配现有前置的模组版本。",
            owner,
            relatedProjectId: query.ProjectId,
            installedModId: query.ModId,
            installedFileName: files.Count > 0 ? files[0] : "",
            files: files));
    }

    private static void AddMissing(List<MissingBuilder> builders, DependencyQuery query, CandidateInfo owner)
    {
        var tokens = new List<string>();
        if (query.ProjectId.Length > 0) tokens.Add("p:" + query.ProjectId.ToLowerInvariant());
        if (query.VersionId.Length > 0) tokens.Add("v:" + query.VersionId.ToLowerInvariant());
        string modNorm = NormalizeId(query.ModId);
        if (modNorm.Length > 0) tokens.Add("m:" + modNorm);
        string slugNorm = NormalizeId(query.Slug);
        if (slugNorm.Length > 0) tokens.Add("m:" + slugNorm);
        string titleNorm = NormalizeName(query.Title);
        if (titleNorm.Length > 0) tokens.Add("t:" + titleNorm);
        // 依赖的文件名（Modrinth dependency.file_name）也能提示模组 ID：fabric-api-0.92.2+1.21.4.jar → fabric-api。
        var fileNameIds = DeriveIdsFromFileName(query.FileName);
        foreach (string derived in fileNameIds) tokens.Add("m:" + derived);

        MissingBuilder? builder = null;
        foreach (MissingBuilder existing in builders)
        {
            if (tokens.Any(token => existing.Tokens.Contains(token))) { builder = existing; break; }
        }
        if (builder is null)
        {
            builder = new MissingBuilder();
            builders.Add(builder);
        }
        foreach (string token in tokens) builder.Tokens.Add(token);

        if (builder.ProjectId.Length == 0 && query.ProjectId.Length > 0) builder.ProjectId = query.ProjectId;
        if (builder.VersionId.Length == 0 && query.VersionId.Length > 0) builder.VersionId = query.VersionId;
        if (builder.ModId.Length == 0 && query.ModId.Length > 0) builder.ModId = query.ModId;
        if (builder.Slug.Length == 0 && query.Slug.Length > 0) builder.Slug = query.Slug;

        if (query.Title.Length > 0 && (builder.Title.Length == 0 || builder.TitleWasFallback))
        {
            builder.Title = query.Title;
            builder.TitleWasFallback = false;
        }
        else if (builder.Title.Length == 0)
        {
            builder.Title = FirstNonEmpty(query.Slug, query.ModId, FileNameTitle(query.FileName), query.ProjectId, query.VersionId, "未知前置");
            builder.TitleWasFallback = true;
        }

        string range = (query.VersionRange ?? "").Trim();
        if (range.Length > 0 && range != "*" && !builder.Ranges.Contains(range, StringComparer.Ordinal)) builder.Ranges.Add(range);

        string ownerName = owner.DisplayName;
        if (!builder.RequiredBy.Contains(ownerName, StringComparer.OrdinalIgnoreCase)) builder.RequiredBy.Add(ownerName);
        if (owner.ProjectId.Length > 0 && !builder.RequiredByProjectIds.Contains(owner.ProjectId, StringComparer.OrdinalIgnoreCase))
            builder.RequiredByProjectIds.Add(owner.ProjectId);
    }

    private static DependencyQuery FromInstallDependency(ModInstallDependency dependency, ModDependencyKind kind) => new()
    {
        ProjectId = (dependency.ProjectId ?? "").Trim(),
        VersionId = (dependency.VersionId ?? "").Trim(),
        ModId = (dependency.ModId ?? "").Trim(),
        Slug = (dependency.Slug ?? "").Trim(),
        Title = (dependency.Title ?? "").Trim(),
        FileName = (dependency.FileName ?? "").Trim(),
        VersionRange = (dependency.VersionRange ?? "").Trim(),
        Kind = kind,
    };

    private static string DisplayDependency(DependencyQuery query) =>
        FirstNonEmpty(query.Title, query.Slug, query.ModId, query.ProjectId, query.VersionId, "未知前置");

    // ======================= 候选构建 =======================

    private static CandidateInfo BuildCandidateInfo(
        int index,
        ModInstallCandidate candidate,
        bool isPrimary,
        List<ModConflictIssue> issues,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new CandidateInfo
        {
            Index = index,
            Candidate = candidate,
            IsPrimary = isPrimary,
            Key = "cand#" + index.ToString(CultureInfo.InvariantCulture),
            ProjectId = (candidate.ProjectId ?? "").Trim(),
            VersionId = (candidate.VersionId ?? "").Trim(),
            Slug = (candidate.Slug ?? "").Trim(),
            FileName = (candidate.FileName ?? "").Trim(),
        };
        foreach (ModInstallDependency dependency in candidate.Dependencies ?? []) info.Dependencies.Add(dependency);
        AddRawId(info.TopIds, info.RawIds, candidate.ModId);

        var localMods = new List<InstalledMod>();
        var localEmbedded = new List<InstalledMod>();
        string localFileName = "";
        string localPath = (candidate.LocalJarPath ?? "").Trim();
        if (localPath.Length > 0)
        {
            try { localFileName = Path.GetFileName(localPath); } catch (Exception) { localFileName = localPath; }
            if (File.Exists(localPath))
            {
                JarReadResult read;
                try
                {
                    read = ModJarReader.ReadFile(localPath, localFileName, ModScannerLimits.Default, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    read = new JarReadResult();
                    read.Warnings.Add(new JarWarning("unreadable-jar", "", $"待安装模组本地文件「{localFileName}」无法读取：{ex.Message}"));
                }
                localMods.AddRange(read.Mods);
                localEmbedded.AddRange(read.EmbeddedMods);
                foreach (JarWarning warning in read.Warnings)
                {
                    issues.Add(CreateIssue(ModConflictCode.CandidateJarUnreadable, ModConflictSeverity.Warning, warning.Message, info));
                }
            }
            else
            {
                string provisional = FirstNonEmpty(candidate.Title, candidate.Slug, candidate.ModId, candidate.ProjectId, localFileName, "未知模组");
                issues.Add(CreateIssue(
                    ModConflictCode.CandidateJarUnreadable,
                    ModConflictSeverity.Warning,
                    $"待安装的「{provisional}」的本地文件不存在：{localPath}，已仅按版本信息检查。",
                    info));
            }
        }
        if (info.FileName.Length == 0 && localFileName.Length > 0) info.FileName = localFileName;

        foreach (InstalledMod mod in localMods)
        {
            AddRawId(info.TopIds, info.RawIds, mod.ModId);
            AddName(info.Names, mod.Name);
            string loaderKey = ModLoaderNames.NormalizeKey(mod.Loader);
            if (loaderKey.Length > 0 && !info.MetadataLoaders.Contains(loaderKey)) info.MetadataLoaders.Add(loaderKey);
            info.LocalDepends.AddRange(mod.Depends);
            info.LocalRecommends.AddRange(mod.Recommends);
            info.LocalBreaks.AddRange(mod.Breaks);
        }
        foreach (InstalledMod mod in localEmbedded)
        {
            AddRawId(info.SelfProvidedIds, info.RawIds, mod.ModId);
            AddName(info.Names, mod.Name);
            string loaderKey = ModLoaderNames.NormalizeKey(mod.Loader);
            if (loaderKey.Length > 0 && !info.MetadataLoaders.Contains(loaderKey)) info.MetadataLoaders.Add(loaderKey);
            info.LocalDepends.AddRange(mod.Depends);
            info.LocalRecommends.AddRange(mod.Recommends);
            info.LocalBreaks.AddRange(mod.Breaks);
        }
        foreach (InstalledMod mod in localMods) info.SelfProvidedIds.UnionWith(info.TopIds);
        foreach (InstalledMod mod in localMods.Concat(localEmbedded))
        {
            foreach (string provided in mod.Provides) AddRawId(info.SelfProvidedIds, info.RawIds, provided);
        }
        foreach (string ownId in info.TopIds) info.SelfProvidedIds.Add(ownId);

        if (info.Slug.Length > 0)
        {
            string slugNorm = NormalizeId(info.Slug);
            if (slugNorm.Length > 0)
            {
                info.DuplicateIds.Add(slugNorm);
                if (!info.RawIds.ContainsKey(slugNorm)) info.RawIds[slugNorm] = info.Slug;
            }
        }
        foreach (string ownId in info.TopIds) info.DuplicateIds.Add(ownId);
        foreach (string fileNameId in DeriveIdsFromFileName(info.FileName)) info.FileNameIds.Add(fileNameId);
        foreach (string fileNameId in info.FileNameIds) info.DuplicateIds.Add(fileNameId);
        info.ConflictTargetIds.UnionWith(info.DuplicateIds);
        info.ConflictTargetIds.UnionWith(info.SelfProvidedIds);
        AddName(info.Names, candidate.Title);

        string localName = localMods.Select(mod => mod.Name).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "";
        info.DisplayName = FirstNonEmpty(candidate.Title, localName, candidate.Slug, candidate.ModId, candidate.ProjectId, info.FileName, "未知模组");
        string localVersion = localMods.Select(mod => mod.Version).FirstOrDefault(version => !string.IsNullOrWhiteSpace(version)) ?? "";
        if (localVersion.Length == 0)
            localVersion = localEmbedded.Select(mod => mod.Version).FirstOrDefault(version => !string.IsNullOrWhiteSpace(version)) ?? "";
        info.VersionText = FirstNonEmpty(localVersion, candidate.VersionName, candidate.VersionId, "");
        info.HasLocalMetadata = localMods.Count > 0 || localEmbedded.Count > 0;
        return info;
    }

    // ======================= 匹配谓词 =======================

    private static bool MatchesInstalledDependency(DependencyQuery query, InstalledMod im)
    {
        if (query.FileName.Length > 0 && string.Equals(query.FileName, im.FileName, StringComparison.OrdinalIgnoreCase)) return true;
        // 文件名不同（例如已安装的是旧版本）时，从依赖文件名推断模组 ID 再比对：fabric-api-0.92.2+1.21.4.jar → fabric-api。
        foreach (string derived in DeriveIdsFromFileName(query.FileName))
        {
            if (InstalledHasId(im, derived)) return true;
        }
        if (query.ModId.Length > 0 && InstalledHasId(im, NormalizeId(query.ModId))) return true;
        if (query.Slug.Length > 0 && InstalledHasId(im, NormalizeId(query.Slug))) return true;
        if (query.Title.Length > 0)
        {
            string titleNorm = NormalizeName(query.Title);
            if (titleNorm.Length > 0 && string.Equals(titleNorm, NormalizeName(im.Name), StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool MatchesBatchDependency(DependencyQuery query, CandidateInfo other, bool isSelf)
    {
        if (isSelf)
        {
            if (query.ModId.Length > 0 && other.SelfProvidedIds.Contains(NormalizeId(query.ModId))) return true;
            if (query.Slug.Length > 0 && other.SelfProvidedIds.Contains(NormalizeId(query.Slug))) return true;
            return false;
        }
        if (query.ProjectId.Length > 0 && other.ProjectId.Length > 0 && string.Equals(query.ProjectId, other.ProjectId, StringComparison.OrdinalIgnoreCase)) return true;
        if (query.VersionId.Length > 0 && other.VersionId.Length > 0 && string.Equals(query.VersionId, other.VersionId, StringComparison.OrdinalIgnoreCase)) return true;
        if (query.FileName.Length > 0 && other.FileName.Length > 0 && string.Equals(query.FileName, other.FileName, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string derived in DeriveIdsFromFileName(query.FileName))
        {
            if (other.ConflictTargetIds.Contains(derived)) return true;
        }
        if (query.ModId.Length > 0 && other.ConflictTargetIds.Contains(NormalizeId(query.ModId))) return true;
        if (query.Slug.Length > 0 && other.ConflictTargetIds.Contains(NormalizeId(query.Slug))) return true;
        if (query.Title.Length > 0 && other.Names.Contains(NormalizeName(query.Title))) return true;
        return false;
    }

    private static bool InstalledHasId(InstalledMod im, string normalizedId)
    {
        if (normalizedId.Length == 0) return false;
        if (string.Equals(NormalizeId(im.ModId), normalizedId, StringComparison.Ordinal)) return true;
        foreach (string provided in im.Provides)
        {
            if (string.Equals(NormalizeId(provided), normalizedId, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool IsSameInstalledMod(CandidateInfo info, InstalledMod im)
    {
        string installedIdNorm = NormalizeId(im.ModId);
        if (info.Slug.Length > 0 && installedIdNorm.Length > 0 && string.Equals(NormalizeId(info.Slug), installedIdNorm, StringComparison.Ordinal)) return true;
        if (installedIdNorm.Length > 0 && info.FileNameIds.Contains(installedIdNorm)) return true;
        string nameNorm = NormalizeName(im.Name);
        if (nameNorm.Length > 0 && info.Names.Contains(nameNorm)) return true;
        return false;
    }

    private static bool IsInstalledModActive(InstalledMod im, ModLoaderKind target)
    {
        if (target is not (ModLoaderKind.Fabric or ModLoaderKind.Quilt or ModLoaderKind.Forge or ModLoaderKind.NeoForge)) return true;
        string loader = (im.Loader ?? "").Trim();
        if (loader.Length == 0) return true; // 文件名退化条目无法判断加载器，按存在处理。
        return ModLoaderNames.IsLoaderCompatible(target, loader);
    }

    private static bool IsLoaderOrMinecraft(string? modId)
    {
        string value = (modId ?? "").Trim();
        if (value.Length == 0) return true;
        if (value.Equals("minecraft", StringComparison.OrdinalIgnoreCase)) return true;
        return LoaderProvidedIds.Contains(value);
    }

    private static bool MatchesGameVersion(string candidateVersion, string targetVersion)
    {
        string candidate = (candidateVersion ?? "").Trim();
        string target = (targetVersion ?? "").Trim();
        if (candidate.Length == 0 || target.Length == 0) return false;
        if (candidate == "*" || candidate.Equals("any", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(candidate, target, StringComparison.OrdinalIgnoreCase)) return true;
        if (candidate.EndsWith(".x", StringComparison.OrdinalIgnoreCase) || candidate.EndsWith(".*", StringComparison.Ordinal))
        {
            string prefix = candidate[..^2];
            if (prefix.Length == 0) return true;
            return string.Equals(target, prefix, StringComparison.OrdinalIgnoreCase) ||
                   target.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    // ======================= 版本区间（best effort） =======================

    private static bool TryEvaluateRange(string? range, string? version, out bool matched)
    {
        matched = false;
        string r = (range ?? "").Trim();
        if (r.Length == 0 || r == "*") { matched = true; return true; }
        string v = (version ?? "").Trim();
        if (v.Length == 0) return false;
        if (ModVersionRange.TryMatch(r, v, out matched)) return true;
        string lenient = LenientVersion(v);
        if (!string.Equals(lenient, v, StringComparison.Ordinal) && ModVersionRange.TryMatch(r, lenient, out matched)) return true;
        return false;
    }

    /// <summary>不兼容声明的版本范围判断：范围 / 版本未知或无法解析时保守地按「可能冲突」处理。</summary>
    private static bool RangeConflicts(string? range, string? version)
    {
        string r = (range ?? "").Trim();
        if (r.Length == 0 || r == "*") return true;
        string v = (version ?? "").Trim();
        if (v.Length == 0) return true;
        if (!TryEvaluateRange(r, v, out bool matched)) return true;
        return matched;
    }

    /// <summary>从 "mc1.20.1-0.5.8"、"v0.5.8+mc1.20.1" 这类混写版本号里取出可比较的版本部分；解析不了就原样返回。</summary>
    private static string LenientVersion(string? version)
    {
        string value = (version ?? "").Trim();
        if (value.Length == 0) return "";
        if (ModVersion.TryParse(value, out _, out _)) return value;
        int plus = value.IndexOf('+');
        string core = plus > 0 ? value[..plus] : value;
        Match match = TrailingVersionPattern.Match(core);
        return match.Success ? match.Value : value;
    }

    // ======================= 文本 / 归一化小工具 =======================

    private static ModConflictIssue CreateIssue(
        ModConflictCode code,
        ModConflictSeverity severity,
        string message,
        CandidateInfo? candidate = null,
        string relatedProjectId = "",
        string installedModId = "",
        string installedFileName = "",
        IReadOnlyList<string>? files = null) => new()
        {
            Code = code,
            Severity = severity,
            Message = message,
            CandidateProjectId = candidate?.ProjectId ?? "",
            RelatedProjectId = relatedProjectId ?? "",
            InstalledModId = installedModId ?? "",
            InstalledFileName = installedFileName ?? "",
            Files = files ?? [],
        };

    private static string CandidateLabel(CandidateInfo info) => ModLabel(info.DisplayName, info.VersionText);

    private static string InstalledLabel(InstalledMod im) => ModLabel(im.DisplayName, im.Version) + $"（{im.Location}）";

    private static string ModLabel(string name, string? version) =>
        string.IsNullOrWhiteSpace(version) ? $"「{name}」" : $"「{name}」{version.Trim()}";

    private static string BuildDuplicateMessage(CandidateInfo info, InstalledMod im)
    {
        if (VersionsLookEqual(info.VersionText, im.Version))
            return $"已安装相同版本的 {InstalledLabel(im)}，无需重复安装 {CandidateLabel(info)}。";
        string candidate = info.VersionText.Length > 0 ? CandidateLabel(info) : $"「{info.DisplayName}」（版本未知）";
        return $"已安装 {InstalledLabel(im)}，而待安装的是 {candidate}；同一模组同时存在两个版本会产生重复的模组 ID「{im.ModId}」，建议先移除旧版本或覆盖安装。";
    }

    private static string RangeText(string? range)
    {
        string value = (range ?? "").Trim();
        return value.Length == 0 || value == "*" ? "任意版本" : value;
    }

    private static string DisplayLoaderList(IEnumerable<string> keys)
    {
        var names = new List<string>();
        foreach (string key in keys)
        {
            string display = ModLoaderNames.DisplayKey(key);
            if (display.Length > 0 && !names.Contains(display, StringComparer.OrdinalIgnoreCase)) names.Add(display);
        }
        return names.Count > 0 ? string.Join(" / ", names) : "未知加载器";
    }

    private static List<string> NormalizeLoaderList(IReadOnlyList<string>? loaders)
    {
        var result = new List<string>();
        if (loaders is null) return result;
        foreach (string loader in loaders)
        {
            string key = ModLoaderNames.NormalizeKey(loader);
            if (key.Length > 0 && !result.Contains(key, StringComparer.Ordinal)) result.Add(key);
        }
        return result;
    }

    private static List<string> NormalizeStringList(IReadOnlyList<string>? values)
    {
        var result = new List<string>();
        if (values is null) return result;
        foreach (string value in values)
        {
            string trimmed = (value ?? "").Trim();
            if (trimmed.Length > 0 && !result.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) result.Add(trimmed);
        }
        return result;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return "";
    }

    private static string NormalizeId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (char.IsLetterOrDigit(c)) builder.Append(char.ToLowerInvariant(c));
        }
        return builder.ToString();
    }

    private static string NormalizeName(string? value) => NormalizeId(value);

    private static void AddName(HashSet<string> names, string? value)
    {
        string normalized = NormalizeName(value);
        if (normalized.Length > 0) names.Add(normalized);
    }

    private static void AddRawId(HashSet<string> target, Dictionary<string, string> rawIds, string? value)
    {
        string raw = (value ?? "").Trim();
        string normalized = NormalizeId(raw);
        if (normalized.Length == 0) return;
        target.Add(normalized);
        if (!rawIds.ContainsKey(normalized)) rawIds[normalized] = raw;
    }

    private static string? RawId(CandidateInfo info, string normalized) =>
        info.RawIds.TryGetValue(normalized, out string? raw) ? raw : null;

    /// <summary>从文件名（可带目录 / .jar）还原展示用的模组名：sodium-fabric-0.5.8+mc1.20.1.jar → sodium-fabric。</summary>
    private static string FileNameTitle(string? fileName)
    {
        string stem = FileStem(fileName);
        if (stem.Length == 0) return "";
        Match match = FileNameVersionPattern.Match(stem);
        string id = match.Success ? match.Groups["id"].Value.Trim(' ', '-', '_', '.') : stem;
        return id.Length > 0 ? id : stem;
    }

    private static string FileStem(string? fileName)
    {
        string name = (fileName ?? "").Trim();
        if (name.Length == 0) return "";
        try { name = Path.GetFileName(name); } catch (Exception) { }
        if (name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.Trim();
    }

    /// <summary>
    /// 从文件名推断可能的模组 ID（规范化后）：sodium-fabric-0.5.8+mc1.20.1.jar → sodiumfabric、sodium；
    /// jei-1.21.1-forge-19.21.0.247.jar → jei；mc1.20.1-sodium-0.5.8.jar → mc1201sodium、sodium。
    /// 仅作为匹配线索（依赖文件 / 候选目标文件名），不替代 jar 元数据里的真实 ID。
    /// </summary>
    private static List<string> DeriveIdsFromFileName(string? fileName)
    {
        var result = new List<string>();
        string id = FileNameTitle(fileName);
        if (id.Length == 0) return result;

        void Add(string? value)
        {
            string normalized = NormalizeId(value);
            if (normalized.Length > 0 && !result.Contains(normalized, StringComparer.Ordinal)) result.Add(normalized);
        }

        Add(id);
        string stripped = McPrefixPattern.Replace(id, "");
        Add(stripped);
        foreach (string suffix in new[] { "-fabric", "-forge", "-neoforge", "-quilt", "-common", "_fabric", "_forge", "_neoforge", "_quilt" })
        {
            if (stripped.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && stripped.Length > suffix.Length)
            {
                Add(stripped[..^suffix.Length]);
                break;
            }
        }
        return result;
    }

    private static string NormalizeVersionText(string? value)
    {
        string text = (value ?? "").Trim();
        if (text.Length > 1 && (text[0] == 'v' || text[0] == 'V') && char.IsDigit(text[1])) text = text[1..];
        int plus = text.IndexOf('+');
        if (plus > 0) text = text[..plus];
        return text.Trim().ToLowerInvariant();
    }

    private static bool VersionsLookEqual(string? left, string? right)
    {
        string a = NormalizeVersionText(left);
        string b = NormalizeVersionText(right);
        return a.Length > 0 && b.Length > 0 && string.Equals(a, b, StringComparison.Ordinal);
    }

    private static string PairKey(string left, string right) =>
        string.CompareOrdinal(left, right) <= 0 ? left + "\u0001" + right : right + "\u0001" + left;

    private static string InstalledKey(InstalledMod im) => "inst|" + im.FileName + "|" + im.EntryPath + "|" + NormalizeId(im.ModId);

    private static bool IsEmptyCandidate(ModInstallCandidate candidate) =>
        string.IsNullOrWhiteSpace(candidate.ProjectId) &&
        string.IsNullOrWhiteSpace(candidate.VersionId) &&
        string.IsNullOrWhiteSpace(candidate.Slug) &&
        string.IsNullOrWhiteSpace(candidate.Title) &&
        string.IsNullOrWhiteSpace(candidate.ModId) &&
        string.IsNullOrWhiteSpace(candidate.LocalJarPath) &&
        string.IsNullOrWhiteSpace(candidate.FileName) &&
        (candidate.Dependencies is null || candidate.Dependencies.Count == 0) &&
        (candidate.GameVersions is null || candidate.GameVersions.Count == 0) &&
        (candidate.Loaders is null || candidate.Loaders.Count == 0);

    private static bool IsSameEntry(ModInstallCandidate left, ModInstallCandidate right)
    {
        string leftProject = (left.ProjectId ?? "").Trim();
        string rightProject = (right.ProjectId ?? "").Trim();
        string leftVersion = (left.VersionId ?? "").Trim();
        string rightVersion = (right.VersionId ?? "").Trim();
        if (leftProject.Length > 0 && rightProject.Length > 0)
            return string.Equals(leftProject, rightProject, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(leftVersion, rightVersion, StringComparison.OrdinalIgnoreCase);

        string leftPath = (left.LocalJarPath ?? "").Trim();
        string rightPath = (right.LocalJarPath ?? "").Trim();
        if (leftPath.Length > 0 && rightPath.Length > 0)
            return string.Equals(leftPath, rightPath, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(leftVersion, rightVersion, StringComparison.OrdinalIgnoreCase);

        string leftSlug = (left.Slug ?? "").Trim();
        string rightSlug = (right.Slug ?? "").Trim();
        if (leftSlug.Length > 0 && rightSlug.Length > 0)
            return string.Equals(leftSlug, rightSlug, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(leftVersion, rightVersion, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals((left.VersionName ?? "").Trim(), (right.VersionName ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        return false;
    }

    // ======================= 私有数据类型 =======================

    private sealed class CandidateInfo
    {
        public int Index;
        public ModInstallCandidate Candidate = new();
        public string Key = "";
        public string DisplayName = "";
        public string VersionText = "";
        public string ProjectId = "";
        public string VersionId = "";
        public string Slug = "";
        public string FileName = "";
        public bool IsPrimary;
        public bool HasLocalMetadata;
        public HashSet<string> TopIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FileNameIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> DuplicateIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> SelfProvidedIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ConflictTargetIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> RawIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);
        public List<string> MetadataLoaders { get; } = [];
        public List<ModInstallDependency> Dependencies { get; } = [];
        public List<ModDependency> LocalDepends { get; } = [];
        public List<ModDependency> LocalRecommends { get; } = [];
        public List<ModDependency> LocalBreaks { get; } = [];
    }

    private sealed class DependencyQuery
    {
        public string ProjectId { get; init; } = "";
        public string VersionId { get; init; } = "";
        public string ModId { get; init; } = "";
        public string Slug { get; init; } = "";
        public string Title { get; init; } = "";
        public string FileName { get; init; } = "";
        public string VersionRange { get; init; } = "";
        public ModDependencyKind Kind { get; init; }
        public bool HasIdentity =>
            ProjectId.Length > 0 || VersionId.Length > 0 || ModId.Length > 0 ||
            Slug.Length > 0 || Title.Length > 0 || FileName.Length > 0;
    }

    private sealed record DependencyMatch(string Version, string FileName, string Source, string Label);

    private sealed class MissingBuilder
    {
        public HashSet<string> Tokens { get; } = new(StringComparer.Ordinal);
        public string ProjectId { get; set; } = "";
        public string VersionId { get; set; } = "";
        public string Title { get; set; } = "";
        public bool TitleWasFallback { get; set; }
        public string Slug { get; set; } = "";
        public string ModId { get; set; } = "";
        public List<string> Ranges { get; } = [];
        public List<string> RequiredBy { get; } = [];
        public List<string> RequiredByProjectIds { get; } = [];
    }
}
