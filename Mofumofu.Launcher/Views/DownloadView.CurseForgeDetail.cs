using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Modrinth;
using MofuCore.Tools;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

// CurseForge 详情页接入：同一套 下载 / Mod信息 / 星图 标签，CF 文件映射为版本行；更新日志按项目汇总全部文件的日志并分页懒加载。
public partial class DownloadView
{
    private CurseForgeResourceDetailProvider? _curseForgeDetailProvider;
    private readonly List<CurseForgeFile> _cfFiles = [];
    private readonly Dictionary<string, CurseForgeFile> _cfFilesById = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cfChangelogAttempted = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cfChangelogCts;

    private bool IsCurseForgeDetail => IsCurseForgeSource(_detailRequest?.Source);

    private CurseForgeResourceDetailProvider EnsureCurseForgeDetailProvider() =>
        _curseForgeDetailProvider ??= new CurseForgeResourceDetailProvider(GetCurseForgeCatalog);

    private void ResetCurseForgeDetailState()
    {
        CancelCts(ref _cfChangelogCts);
        _cfFiles.Clear();
        _cfFilesById.Clear();
        _cfChangelogAttempted.Clear();
    }

    private CurseForgeFile? ResolveCurseForgeFile(string? versionId)
    {
        if (string.IsNullOrWhiteSpace(versionId)) return null;
        if (_cfFilesById.TryGetValue(versionId!, out CurseForgeFile? file)) return file;
        return _cfFiles.FirstOrDefault(candidate => string.Equals(candidate.Id.ToString(CultureInfo.InvariantCulture), versionId, StringComparison.Ordinal));
    }

    /// <summary>加载 CF 项目文件并映射成详情页版本列表（与 Modrinth 的 ModrinthVersion 行模型共用同一套筛选 / 渲染）。</summary>
    private async Task<IReadOnlyList<ModrinthVersion>> LoadCurseForgeVersionsAsync(ResourceDetailRequest request, CancellationToken token)
    {
        CurseForgeResourceDetailProvider provider = EnsureCurseForgeDetailProvider();
        IReadOnlyList<CurseForgeFile> files = await provider.LoadFilesAsync(request, token);
        if (token.IsCancellationRequested) return [];
        _cfFiles.Clear();
        _cfFilesById.Clear();
        foreach (CurseForgeFile file in files)
        {
            if (file is null) continue;
            _cfFiles.Add(file);
            _cfFilesById[file.Id.ToString(CultureInfo.InvariantCulture)] = file;
        }
        return _cfFiles.Select(ToCurseForgeVersion).ToList();
    }

    private static ModrinthVersion ToCurseForgeVersion(CurseForgeFile file)
    {
        (List<string> gameVersions, List<string> loaders) = SplitCurseForgeGameVersions(file.GameVersions);
        var hashes = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(file.Sha1)) hashes["sha1"] = file.Sha1;
        return new ModrinthVersion
        {
            Id = file.Id.ToString(CultureInfo.InvariantCulture),
            ProjectId = file.ModId.ToString(CultureInfo.InvariantCulture),
            Name = file.DisplayTitle,
            VersionNumber = file.DateDisplay,
            GameVersions = gameVersions,
            Loaders = loaders,
            DatePublished = file.FileDate,
            VersionType = file.ReleaseTypeName,
            Files =
            [
                new ModrinthVersionFile
                {
                    Url = file.DownloadUrl ?? string.Empty,
                    Filename = file.FileName,
                    Size = file.FileLength,
                    Primary = true,
                    Hashes = hashes,
                },
            ],
            Dependencies = MapCurseForgeDependencies(file),
        };
    }

    private static (List<string> GameVersions, List<string> Loaders) SplitCurseForgeGameVersions(IEnumerable<string>? values)
    {
        List<string> gameVersions = [];
        List<string> loaders = [];
        foreach (string raw in values ?? [])
        {
            string value = (raw ?? string.Empty).Trim();
            if (value.Length == 0 || string.Equals(value, "any", StringComparison.OrdinalIgnoreCase)) continue;
            if (CurseForgeVersionTags.TryLoader(value, out string loaderKey))
            {
                if (!loaders.Contains(loaderKey, StringComparer.OrdinalIgnoreCase)) loaders.Add(loaderKey);
            }
            else if (!gameVersions.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                gameVersions.Add(value);
            }
        }
        return (gameVersions, loaders);
    }

    /// <summary>CF 文件依赖 → Modrinth 依赖形状（required / optional / incompatible / embedded）；Tool / Include 不参与冲突检查。</summary>
    private static List<ModrinthDependency> MapCurseForgeDependencies(CurseForgeFile file)
    {
        List<ModrinthDependency> dependencies = [];
        foreach (CurseForgeFileRelation relation in file.Dependencies ?? [])
        {
            if (relation is null || relation.ModId <= 0) continue;
            string? kind = relation.RelationTypeName switch
            {
                "required" => "required",
                "optional" => "optional",
                "incompatible" => "incompatible",
                "embedded" => "embedded",
                _ => null,
            };
            if (kind is null) continue;
            dependencies.Add(new ModrinthDependency
            {
                ProjectId = relation.ModId.ToString(CultureInfo.InvariantCulture),
                VersionId = string.Empty,
                FileName = string.Empty,
                DependencyType = kind,
            });
        }
        return dependencies;
    }

    /// <summary>是否还有尚未拉取过更新日志的 CurseForge 文件（决定项目级日志是否显示「显示更多」）。</summary>
    private bool HasPendingCurseForgeChangelogFiles()
    {
        if (!IsCurseForgeDetail || _cfFiles.Count == 0) return false;
        foreach (CurseForgeFile file in _cfFiles)
        {
            if (!_cfChangelogAttempted.Contains(file.Id.ToString(CultureInfo.InvariantCulture))) return true;
        }
        return false;
    }

    /// <summary>
    /// CurseForge 的更新日志按文件提供，这里按项目汇总：信息快照已带出主文件日志，文件列表就绪后每次再懒加载
    /// 一页（<see cref="ChangelogPageSize"/> 个最新文件）并以 HTML 富文本追加到项目级列表；空日志与失败的文件会被跳过，
    /// 若整页都没有新日志则自动继续下一页，直到拿到新条目或所有文件都尝试过。切换下载版本不会影响已加载的条目。
    /// </summary>
    private async Task EnsureCurseForgeChangelogAsync()
    {
        if (!IsCurseForgeDetail || _changelogLoadingMore) return;
        ResourceDetailRequest? request = _detailRequest;
        if (request is null || _detailInfo is null || !ReferenceEquals(_changelogSeedInfo, _detailInfo)) return;
        if (_cfFiles.Count == 0)
        {
            // 文件列表还没到（或加载失败）：刷新一次日志区域，避免信息快照先到时空态一直被隐藏。
            RenderChangelog();
            return;
        }
        List<CurseForgeFile> batch = _cfFiles
            .Where(file => !_cfChangelogAttempted.Contains(file.Id.ToString(CultureInfo.InvariantCulture)))
            .OrderByDescending(file => ParseDate(file.FileDate))
            .ThenByDescending(file => file.Id)
            .Take(ChangelogPageSize)
            .ToList();
        if (batch.Count == 0)
        {
            RenderChangelog();
            return;
        }
        foreach (CurseForgeFile file in batch) _cfChangelogAttempted.Add(file.Id.ToString(CultureInfo.InvariantCulture));
        CancelCts(ref _cfChangelogCts);
        var source = new CancellationTokenSource();
        _cfChangelogCts = source;
        CancellationToken token = source.Token;
        _changelogLoadingMore = true;
        RenderChangelog();
        bool changed = false;
        try
        {
            foreach (CurseForgeFile file in batch)
            {
                token.ThrowIfCancellationRequested();
                int modId = file.ModId > 0 ? file.ModId : CurseForgeResourceDetailProvider.ParseModId(request.ProjectId);
                string? text;
                try
                {
                    text = await EnsureCurseForgeDetailProvider().LoadChangelogTextAsync(modId, file.Id, token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // 单个文件失败不影响其它文件；重试按钮会清空已尝试标记后重新拉取。
                    continue;
                }
                if (token.IsCancellationRequested || !ReferenceEquals(_detailRequest, request) || !ReferenceEquals(_changelogSeedInfo, _detailInfo)) return;
                if (string.IsNullOrWhiteSpace(text)) continue;
                string key = file.Id.ToString(CultureInfo.InvariantCulture);
                if (_changelogEntries.Any(entry => string.Equals(entry.VersionId, key, StringComparison.Ordinal))) continue;
                string title = string.IsNullOrWhiteSpace(file.DisplayTitle) ? file.FileName : file.DisplayTitle;
                string date = file.DateDisplay;
                _changelogEntries.Add(new ResourceChangelogEntry
                {
                    VersionId = key,
                    Title = string.IsNullOrWhiteSpace(date) ? title : title + " · " + date,
                    Date = string.IsNullOrWhiteSpace(date) ? null : date,
                    VersionType = file.ReleaseTypeDisplay,
                    Changelog = text,
                    IsHtml = true,
                });
                changed = true;
            }
            if (changed) _changelogShown = _changelogEntries.Count;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            // 只有本次加载仍是最新的一次时才更新界面状态：重试 / 切换项目 / 重新进入详情都会取消并替换 _cfChangelogCts，
            // 旧任务收尾时不能把新任务的加载标记清掉，也不能用旧数据重绘。
            if (ReferenceEquals(_cfChangelogCts, source) && ReferenceEquals(_detailRequest, request) && ReferenceEquals(_changelogSeedInfo, _detailInfo))
            {
                _changelogLoadingMore = false;
                RenderChangelog();
                // 这一页全是空日志 / 失败：如果还有未尝试的文件，自动接着拉下一页，避免「显示更多」看似无反应。
                if (!changed && HasPendingCurseForgeChangelogFiles()) _ = EnsureCurseForgeChangelogAsync();
            }
        }
    }

    /// <summary>星图：CurseForge 目录没有依赖图接口，直接展示现有的空状态 UI 并给出诚实说明；不显示无意义的重试按钮。</summary>
    private void ApplyCurseForgeStarMapUnsupportedState()
    {
        _detailGraph = null;
        _detailGraphSignature = string.Empty;
        _detailGraphLoading = false;
        DetailStarMap.Graph = null;
        DetailStarMapLoading.IsVisible = false;
        DetailStarMapEmpty.IsVisible = true;
        DetailStarMapEmptyText.Text = L.T("Download.Detail.StarMap.CurseForgeUnsupported", "CurseForge 暂不支持依赖星图（仅 Modrinth 提供）");
        DetailStarMapEmptyHint.Text = L.T("Download.Detail.StarMap.CurseForgeUnsupportedHint", "CurseForge 不提供依赖关系数据；可切换到 Modrinth 来源查看。");
        DetailStarMapRetryButton.IsVisible = false;
        DetailStarMapCountText.Text = string.Empty;
        DetailStarMapHintText.Text = string.Empty;
    }

    /// <summary>CF 详情页安装入口：模组走冲突检查（映射 CF 依赖）；仅缺必需前置时直接自动补齐，有警告 / 硬冲突时走确认浮层；光影 / 资源包直接安装；整合包走现有 CF 捆绑安装器。</summary>
    private async Task BeginCurseForgeDetailInstallAsync()
    {
        ResourceDetailRequest? currentRequest = _detailRequest;
        ModrinthVersion? selected = _detailSelectedVersion;
        CurseForgeFile? selectedFile = ResolveCurseForgeFile(selected?.Id);
        if (currentRequest is null || selected is null || selectedFile is null)
        {
            DetailStatusText.Text = L.T("Download.Detail.NoVersion", "没有匹配的版本，换个游戏版本或加载器试试。");
            return;
        }
        if (_detailInstallBusy) return;

        string? targetId = (DetailTargetCombo.SelectedItem as TargetInstance)?.Id;
        string? targetName = (DetailTargetCombo.SelectedItem as TargetInstance)?.DisplayName;
        string? gameVersion = string.IsNullOrWhiteSpace(targetId) ? _detailGameVersion : GameVersionOfInstance(targetId) ?? _detailGameVersion;
        string? loader = LoaderOfInstance(targetId);
        if (string.IsNullOrWhiteSpace(targetId) && (string.IsNullOrWhiteSpace(loader) || string.Equals(loader, "vanilla", StringComparison.OrdinalIgnoreCase)) && _detailType is "mod" or "modpack")
        {
            // 目标是共享游戏根目录：优先用所选 CF 文件声明的加载器作为冲突检查基准，没有声明时再退回详情页勾选的加载器。
            loader = selected.Loaders.FirstOrDefault() ?? SelectedLoaders().FirstOrDefault();
        }
        if (string.IsNullOrWhiteSpace(targetId) && string.IsNullOrWhiteSpace(gameVersion))
        {
            gameVersion = _detailGameVersion ?? SelectedGameVersion();
        }
        string displayName = DetailTitleText.Text ?? ChineseResourceName.Display(_detailProject?.Title ?? selectedFile.DisplayTitle, _detailProject?.Slug ?? string.Empty);
        var plan = new ResourceInstallPlan
        {
            Version = selected,
            Type = _detailType,
            GameVersion = gameVersion,
            Loader = loader,
            DisplayName = displayName,
            TargetInstanceId = targetId,
            ProjectId = currentRequest.ProjectId,
            ProjectTitle = displayName,
            ProjectIconUrl = currentRequest.IconUrl,
            IncludeDependencies = false,
        };
        _pendingInstall = null;
        HideConflictOverlay();

        if (!string.Equals(_detailType, "mod", StringComparison.OrdinalIgnoreCase))
        {
            // 整合包 / 光影 / 资源包：不走模组冲突检查，直接安装。
            await ExecuteInstallPlanAsync(plan);
            return;
        }

        string targetDirectory = ResolveInstallTargetDirectory(plan.Type, targetId);
        InstallConflictRequest checkRequest = BuildConflictRequest(plan, targetDirectory);
        InstallConflictReport report;
        _detailInstallBusy = true;
        DetailInstallButton.IsEnabled = false;
        DetailStatusText.Text = L.T("Download.Detail.Checking", "正在检查模组冲突…");
        try
        {
            CancellationToken token = _detailCts?.Token ?? CancellationToken.None;
            report = await _conflictChecker.CheckAsync(checkRequest, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            report = InstallConflictReport.Unavailable(ex.Message);
        }
        finally
        {
            _detailInstallBusy = false;
            DetailInstallButton.IsEnabled = true;
        }
        if (!ReferenceEquals(_detailRequest, currentRequest) || !ReferenceEquals(_detailSelectedVersion, selected)) return;
        DetailStatusText.Text = L.T("Download.Detail.Selected", "已选择 {0}", selected.DisplayName);
        if (report.CheckUnavailable)
        {
            DetailStatusText.Text = L.T("Download.Detail.ConflictUnavailable", "冲突检查暂不可用（{0}），继续安装。", report.UnavailableReason ?? "未知错误");
            await ExecuteInstallPlanAsync(plan);
            return;
        }

        bool autoFix = IsAutoFixable(report);
        bool blocking = IsBlocking(report, autoFix);
        bool needsOverlay = report.HasErrors || report.HasWarnings || report.HasMissingDependencies;
        if (autoFix && !report.HasWarnings)
        {
            // 只缺必需前置：点击安装即自动下载兼容的 CurseForge 前置并递归补齐它们的前置，再安装主文件。
            DetailStatusText.Text = L.T("Download.Detail.AutoInstallingWithDeps", "正在自动安装「{0}」并补齐必需前置…", plan.DisplayName);
            await ExecuteInstallPlanAsync(WithAutoDependencies(plan, report));
            return;
        }
        if (!needsOverlay)
        {
            await ExecuteInstallPlanAsync(plan);
            return;
        }
        ShowConflictOverlay(plan, report, autoFix, blocking, targetName);
    }
}
