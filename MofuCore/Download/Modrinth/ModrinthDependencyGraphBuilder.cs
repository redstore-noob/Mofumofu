using System.Globalization;

namespace MofuCore.Download.Modrinth;

/// <summary>
/// Modrinth 依赖星图构建器。
/// <para>
/// 解析流程：GET /v2/project/{id} 取根项目 → 选定根版本（指定 versionId 或按 gameVersion/loader 取最新匹配）→
/// 广度优先展开「前置(required)」依赖：对每个依赖项解析 project_id（仅有 version_id 时回退 GET /v2/version/{id} 取 project_id）
/// 与版本（仅有 project_id 的前置依赖按 gameVersion/loader 取最新兼容版本）→ 批量 GET /v2/projects?ids=[...] 取展示信息
/// → 记录所有类型的边（required / optional / incompatible / embedded）→ 仅继续展开 required 到 MaxDepth，节点数上限 MaxNodes。
/// </para>
/// <para>
/// 「被依赖(dependents)」由两部分组成：本次构建记录的依赖边进入反向索引（<see cref="ModrinthDependencyIndex"/>），
/// 以及调用方传入的已安装项中依赖根项目者。Modrinth 公开 API 不提供反向依赖查询，因此该分组只覆盖观察到的范围。
/// 所有部分失败（依赖版本/项目信息缺失、批量请求失败、已安装项解析失败）都写入 Warnings，不中断整张图。
/// </para>
/// </summary>
public static class ModrinthDependencyGraphBuilder
{
    public const int DefaultMaxDepth = 3;
    public const int DefaultMaxNodes = 80;
    public const int MinimumMaxNodes = 1;
    public const int MaximumMaxNodes = 500;
    public const int MaximumMaxDepth = 10;

    /// <summary>构建依赖星图。根项目不存在（404）时抛出 <see cref="InvalidOperationException"/>；根项目网络失败同样抛出。</summary>
    public static async Task<ModrinthDependencyGraph> BuildAsync(
        string projectId,
        ModrinthDependencyGraphOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        string root = (projectId ?? string.Empty).Trim();
        if (root.Length == 0) throw new ArgumentException("projectId 不能为空。", nameof(projectId));
        options ??= new ModrinthDependencyGraphOptions();
        BuildState state = new(options);
        return await state.BuildAsync(root, cancellationToken).ConfigureAwait(false);
    }

    private sealed class PendingDependency
    {
        public ModrinthDependencyKind Kind { get; init; }
        public string ProjectId { get; init; } = string.Empty;
        public string DeclaredVersionId { get; init; } = string.Empty;
        public ModrinthVersion? Version { get; init; }
        public string? VersionError { get; init; }
    }

    private sealed class BuildState
    {
        private readonly ModrinthDependencyGraphOptions _options;
        private readonly int _maxDepth;
        private readonly int _maxNodes;
        private readonly string? _gameVersion;
        private readonly string? _loader;
        private readonly ModrinthDependencyIndex _index;

        private readonly List<string> _warnings = [];
        private readonly HashSet<string> _warningSet = new(StringComparer.Ordinal);
        private readonly List<ModrinthGraphNode> _nodes = [];
        private readonly Dictionary<string, ModrinthGraphNode> _nodeByKey = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _queuedForExpansion = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ModrinthGraphEdge> _edges = [];
        private readonly HashSet<string> _edgeKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ModrinthDependencyKind, List<string>> _groupNodeKeys = new();
        private readonly Dictionary<ModrinthDependencyKind, List<ModrinthGraphEdge>> _groupEdges = new();
        private readonly List<ModrinthReverseDependency> _reverseEdges = [];
        private readonly HashSet<string> _installed = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _installedOrdered = [];

        private ModrinthProjectDetails _rootProject = new();
        private ModrinthVersion? _rootVersion;
        private string _rootKey = string.Empty;
        private bool _truncated;

        public BuildState(ModrinthDependencyGraphOptions options)
        {
            _options = options;
            _maxDepth = Math.Clamp(options.MaxDepth <= 0 ? DefaultMaxDepth : options.MaxDepth, 1, MaximumMaxDepth);
            _maxNodes = Math.Clamp(options.MaxNodes <= 0 ? DefaultMaxNodes : options.MaxNodes, MinimumMaxNodes, MaximumMaxNodes);
            _gameVersion = string.IsNullOrWhiteSpace(options.GameVersion) ? null : options.GameVersion!.Trim();
            _loader = string.IsNullOrWhiteSpace(options.Loader) ? null : options.Loader!.Trim().ToLowerInvariant();
            _index = options.ReverseIndex ?? ModrinthDependencyIndex.Shared;
            foreach (ModrinthDependencyKind kind in ModrinthDependencyKinds.GraphOrder)
            {
                _groupNodeKeys[kind] = [];
                _groupEdges[kind] = [];
            }
            if (options.InstalledProjectIds is not null)
            {
                foreach (string? raw in options.InstalledProjectIds)
                {
                    string identifier = (raw ?? string.Empty).Trim();
                    if (identifier.Length == 0 || !_installed.Add(identifier)) continue;
                    _installedOrdered.Add(identifier);
                }
            }
        }

        public async Task<ModrinthDependencyGraph> BuildAsync(string rootIdOrSlug, CancellationToken cancellationToken)
        {
            ModrinthProjectDetails? rootProject = await ModrinthResourceDetails.GetProjectAsync(rootIdOrSlug, cancellationToken).ConfigureAwait(false);
            if (rootProject is null) throw new InvalidOperationException($"未找到 Modrinth 项目：{rootIdOrSlug}");
            _rootProject = rootProject;
            _rootKey = rootProject.ProjectId;

            ModrinthVersion? rootVersion = null;
            if (!string.IsNullOrWhiteSpace(_options.VersionId))
            {
                string requested = _options.VersionId!.Trim();
                rootVersion = await ModrinthResourceDetails.GetVersionAsync(requested, cancellationToken).ConfigureAwait(false);
                if (rootVersion is null)
                {
                    Warn($"指定版本 {requested} 不存在或已删除，已回退到最新匹配版本。");
                }
                else if (rootVersion.ProjectId.Length > 0 && !string.Equals(rootVersion.ProjectId, rootProject.ProjectId, StringComparison.OrdinalIgnoreCase))
                {
                    Warn($"指定版本 {requested} 不属于项目 {rootProject.Title}，已回退到最新匹配版本。");
                    rootVersion = null;
                }
            }
            if (rootVersion is null)
            {
                try
                {
                    IReadOnlyList<ModrinthVersion> versions = await ModrinthResourceDetails
                        .GetVersionsAsync(rootProject.ProjectId, _gameVersion, _loader, cancellationToken)
                        .ConfigureAwait(false);
                    rootVersion = ModrinthResourceDetails.SelectLatestVersion(versions, _options.PreferReleaseVersions);
                    if (rootVersion is null)
                    {
                        Warn(_gameVersion is null && _loader is null
                            ? "项目没有可用版本，无法解析依赖。"
                            : $"项目没有匹配的版本（游戏版本 {_gameVersion ?? "*"} / 加载器 {_loader ?? "*"}），无法解析依赖。");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    Warn("读取项目版本列表失败，无法解析依赖：" + e.Message);
                }
            }
            _rootVersion = rootVersion;

            ModrinthGraphNode rootNode = CreateNode(rootProject, rootProject.ProjectId, rootVersion, 0, isRoot: true, error: rootVersion is null ? "没有可用版本" : null);
            if (!TryUpsertNode(rootNode, out ModrinthGraphNode actualRoot, out _))
            {
                // 根节点始终应能放入（MaxNodes >= 1）；兜底直接返回根节点图
                return BuildResult(actualRoot);
            }
            _rootKey = actualRoot.Key;

            if (rootVersion is not null)
            {
                Queue<(string Key, ModrinthVersion Version)> queue = new();
                queue.Enqueue((_rootKey, rootVersion));
                _queuedForExpansion.Add(_rootKey);
                while (queue.Count > 0 && !_truncated)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    (string key, ModrinthVersion version) = queue.Dequeue();
                    if (!_nodeByKey.TryGetValue(key, out ModrinthGraphNode? sourceNode)) continue;
                    // 节点可能已被升级为另一个版本：以节点当前持有的版本为准
                    if (sourceNode.VersionId.Length > 0 && !string.Equals(sourceNode.VersionId, version.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.Equals(sourceNode.VersionId, version.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            ModrinthVersion? current = await ModrinthResourceDetails.GetVersionAsync(sourceNode.VersionId, cancellationToken).ConfigureAwait(false);
                            if (current is not null) version = current;
                        }
                    }
                    List<(string Key, ModrinthVersion Version)> next = await ExpandNodeAsync(sourceNode, version, cancellationToken).ConfigureAwait(false);
                    foreach ((string nextKey, ModrinthVersion nextVersion) in next)
                    {
                        if (_queuedForExpansion.Add(nextKey)) queue.Enqueue((nextKey, nextVersion));
                    }
                }
            }

            await AddDependentsAsync(cancellationToken).ConfigureAwait(false);

            if (_options.RecordReverseEdges && _reverseEdges.Count > 0)
            {
                try
                {
                    _index.RecordRange(_reverseEdges);
                    if (_index.FilePath is not null && !_index.Save()) Warn("反向依赖索引保存失败（不影响本次星图结果）。");
                }
                catch (Exception e)
                {
                    Warn("反向依赖索引更新失败：" + e.Message);
                }
            }

            return BuildResult(_nodeByKey.TryGetValue(_rootKey, out ModrinthGraphNode? finalRoot) ? finalRoot : actualRoot);
        }

        private async Task<List<(string Key, ModrinthVersion Version)>> ExpandNodeAsync(
            ModrinthGraphNode sourceNode,
            ModrinthVersion sourceVersion,
            CancellationToken cancellationToken)
        {
            List<(string Key, ModrinthVersion Version)> next = [];
            List<PendingDependency> pending = [];

            foreach (ModrinthDependency dependency in sourceVersion.Dependencies ?? [])
            {
                if (_truncated) break;
                cancellationToken.ThrowIfCancellationRequested();

                string rawType = (dependency.DependencyType ?? string.Empty).Trim().ToLowerInvariant();
                if (!ModrinthDependencyKinds.IsKnownDependencyType(rawType))
                {
                    Warn($"{sourceNode.DisplayTitle} 的依赖项使用了未知类型「{dependency.DependencyType}」，已按前置处理。");
                }
                ModrinthDependencyKind kind = ModrinthDependencyKinds.MapDependencyType(rawType);
                string depProjectId = dependency.ProjectId?.Trim() ?? string.Empty;
                string depVersionId = dependency.VersionId?.Trim() ?? string.Empty;
                if (depProjectId.Length == 0 && depVersionId.Length == 0)
                {
                    Warn($"{sourceNode.DisplayTitle} 存在缺少 project_id 与 version_id 的依赖项，已忽略。");
                    continue;
                }

                ModrinthVersion? depVersion = null;
                string? versionError = null;
                if (depVersionId.Length > 0)
                {
                    try
                    {
                        depVersion = await ModrinthResourceDetails.GetVersionAsync(depVersionId, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        versionError = "读取版本 " + depVersionId + " 失败：" + e.Message;
                    }
                    if (depVersion is null)
                    {
                        versionError ??= "版本 " + depVersionId + " 不存在或已删除";
                        Warn($"{sourceNode.DisplayTitle} 的依赖版本 {depVersionId} 无法解析：{versionError}");
                    }
                    else if (depProjectId.Length == 0)
                    {
                        depProjectId = depVersion.ProjectId?.Trim() ?? string.Empty;
                    }
                }

                bool isRequired = kind == ModrinthDependencyKind.Required;
                ModrinthVersion? targetVersion = depVersion;
                string? targetVersionError = depVersion is null && depVersionId.Length > 0 ? versionError : null;
                if (isRequired && depProjectId.Length > 0 && targetVersion is null)
                {
                    // 前置依赖缺少 version_id，或指定版本已失效：解析项目的最新兼容版本
                    try
                    {
                        IReadOnlyList<ModrinthVersion> candidates = await ModrinthResourceDetails
                            .GetVersionsAsync(depProjectId, _gameVersion, _loader, cancellationToken)
                            .ConfigureAwait(false);
                        targetVersion = ModrinthResourceDetails.SelectLatestVersion(candidates, _options.PreferReleaseVersions);
                        if (targetVersion is null)
                        {
                            targetVersionError = _gameVersion is null && _loader is null
                                ? "没有可用版本（项目可能不存在）"
                                : $"没有可用或匹配的版本（项目可能不存在，或没有匹配 游戏版本 {_gameVersion ?? "*"} / 加载器 {_loader ?? "*"} 的版本）";
                            Warn($"依赖 {DescribeDependency(depProjectId, depVersionId)} 无法解析版本：{targetVersionError}");
                        }
                        else
                        {
                            targetVersionError = null;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        targetVersionError = "读取依赖版本列表失败：" + e.Message;
                        Warn($"依赖 {DescribeDependency(depProjectId, depVersionId)} 版本解析失败：{e.Message}");
                    }
                }

                pending.Add(new PendingDependency
                {
                    Kind = kind,
                    ProjectId = depProjectId,
                    DeclaredVersionId = depVersionId,
                    Version = targetVersion,
                    VersionError = targetVersionError,
                });
            }

            if (pending.Count == 0) return next;

            // 批量拉取展示信息（/v2/projects?ids=[...]），失败不影响节点/边的建立
            Dictionary<string, ModrinthProjectDetails> projectMap = await FetchProjectsAsync(pending, cancellationToken).ConfigureAwait(false);

            foreach (PendingDependency dep in pending)
            {
                if (_truncated) break;
                cancellationToken.ThrowIfCancellationRequested();

                ModrinthProjectDetails? project = null;
                if (dep.ProjectId.Length > 0) projectMap.TryGetValue(dep.ProjectId, out project);
                string? error = dep.VersionError;
                if (project is null && dep.ProjectId.Length > 0)
                {
                    error ??= "未找到项目信息（可能已下架或删除）";
                    Warn($"依赖 {dep.ProjectId} 的项目信息未能加载。");
                }

                int targetDepth = sourceNode.Depth + 1;
                string? versionIdFallback = dep.Version is null && dep.ProjectId.Length == 0 && dep.DeclaredVersionId.Length > 0 ? dep.DeclaredVersionId : null;
                ModrinthGraphNode candidate = CreateNode(project, dep.ProjectId.Length > 0 ? dep.ProjectId : null, dep.Version, targetDepth, isRoot: false, error: error, versionIdFallback: versionIdFallback);
                if (!TryUpsertNode(candidate, out ModrinthGraphNode targetNode, out _)) break;

                ModrinthGraphEdge edge = new()
                {
                    SourceKey = sourceNode.Key,
                    TargetKey = targetNode.Key,
                    SourceProjectId = sourceNode.ProjectId,
                    TargetProjectId = targetNode.ProjectId,
                    SourceVersionId = sourceVersion.Id ?? string.Empty,
                    SourceTitle = sourceNode.DisplayTitle,
                    TargetTitle = targetNode.DisplayTitle,
                    Kind = dep.Kind,
                };
                bool edgeAdded = AddEdge(edge);
                if (!targetNode.IsRoot) AddGroupNode(dep.Kind, targetNode.Key);
                if (edgeAdded)
                {
                    string targetProjectId = targetNode.ProjectId.Length > 0 ? targetNode.ProjectId : dep.ProjectId;
                    RecordReverse(sourceNode.ProjectId, sourceNode.Slug, sourceNode.Title, sourceNode.Description, sourceNode.IconUrl, sourceNode.ProjectType, sourceVersion, project, targetProjectId, dep.Kind);
                }

                if (dep.Kind == ModrinthDependencyKind.Required
                    && dep.Version is not null
                    && targetDepth < _maxDepth
                    && !targetNode.IsRoot
                    && string.Equals(targetNode.VersionId, dep.Version.Id, StringComparison.OrdinalIgnoreCase))
                {
                    next.Add((targetNode.Key, dep.Version));
                }
            }
            return next;
        }

        private async Task<Dictionary<string, ModrinthProjectDetails>> FetchProjectsAsync(List<PendingDependency> pending, CancellationToken cancellationToken)
        {
            Dictionary<string, ModrinthProjectDetails> projectMap = new(StringComparer.OrdinalIgnoreCase);
            List<string> projectIds = pending
                .Select(dep => dep.ProjectId)
                .Where(id => id.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (projectIds.Count == 0) return projectMap;
            try
            {
                IReadOnlyDictionary<string, ModrinthProjectDetails> fetched = await ModrinthResourceDetails.GetProjectsAsync(projectIds, cancellationToken).ConfigureAwait(false);
                foreach (KeyValuePair<string, ModrinthProjectDetails> pair in fetched) projectMap[pair.Key] = pair.Value;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                Warn("批量读取依赖项目信息失败：" + e.Message);
            }
            return projectMap;
        }

        private async Task AddDependentsAsync(CancellationToken cancellationToken)
        {
            if (_options.IncludeIndexDependents)
            {
                IReadOnlyList<ModrinthReverseDependency> indexed = _index.GetDependents(_rootProject.ProjectId);
                foreach (ModrinthReverseDependency entry in indexed)
                {
                    if (_truncated) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    string sourceId = (entry.SourceProjectId ?? string.Empty).Trim();
                    if (sourceId.Length == 0) continue;
                    if (string.Equals(sourceId, _rootProject.ProjectId, StringComparison.OrdinalIgnoreCase)) continue;

                    ModrinthGraphNode candidate = new()
                    {
                        Key = sourceId,
                        ProjectId = sourceId,
                        Slug = entry.SourceSlug ?? string.Empty,
                        Title = entry.SourceTitle ?? string.Empty,
                        Description = entry.SourceDescription ?? string.Empty,
                        IconUrl = entry.SourceIconUrl ?? string.Empty,
                        ProjectType = entry.SourceProjectType ?? string.Empty,
                        VersionId = entry.SourceVersionId ?? string.Empty,
                        VersionName = entry.SourceVersionName ?? string.Empty,
                        VersionNumber = entry.SourceVersionNumber ?? string.Empty,
                        Depth = 1,
                        IsRoot = false,
                        IsInstalled = MatchesInstalled(sourceId, entry.SourceSlug ?? string.Empty, entry.SourceVersionId ?? string.Empty),
                        IsResolved = true,
                        Error = null,
                    };
                    if (!TryUpsertNode(candidate, out ModrinthGraphNode node, out _)) break;
                    AddDependentEdge(node, entry.SourceVersionId ?? string.Empty);
                }
            }

            if (_options.IncludeInstalledDependents && _installedOrdered.Count > 0)
            {
                foreach (string identifier in _installedOrdered)
                {
                    if (_truncated) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await InspectInstalledAsync(identifier, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        Warn($"已安装项 {identifier} 的依赖分析失败：{e.Message}");
                    }
                }
            }
        }

        private async Task InspectInstalledAsync(string identifier, CancellationToken cancellationToken)
        {
            if (string.Equals(identifier, _rootProject.ProjectId, StringComparison.OrdinalIgnoreCase)
                || (_rootProject.Slug.Length > 0 && string.Equals(identifier, _rootProject.Slug, StringComparison.OrdinalIgnoreCase))
                || (_rootVersion is not null && string.Equals(identifier, _rootVersion.Id, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            ModrinthGraphNode? known = FindNodeByIdentifier(identifier);
            ModrinthProjectDetails? project = null;
            ModrinthVersion? version = null;
            ModrinthVersion? identifierVersion = null;

            if (known is null)
            {
                project = await ModrinthResourceDetails.GetProjectAsync(identifier, cancellationToken).ConfigureAwait(false);
                if (project is null)
                {
                    // 调用方可能传入的是版本 ID
                    identifierVersion = await ModrinthResourceDetails.GetVersionAsync(identifier, cancellationToken).ConfigureAwait(false);
                    if (identifierVersion is not null)
                    {
                        project = await ModrinthResourceDetails.GetProjectAsync(identifierVersion.ProjectId, cancellationToken).ConfigureAwait(false);
                        version = identifierVersion;
                    }
                }
            }
            else
            {
                project = await ModrinthResourceDetails.GetProjectAsync(known.ProjectId, cancellationToken).ConfigureAwait(false);
            }

            if (project is null)
            {
                Warn($"已安装项 {identifier} 未在 Modrinth 找到对应项目或版本，已跳过被依赖分析。");
                return;
            }
            if (string.Equals(project.ProjectId, _rootProject.ProjectId, StringComparison.OrdinalIgnoreCase)) return;

            if (version is null)
            {
                string? versionId = known is not null && known.VersionId.Length > 0 ? known.VersionId : identifierVersion?.Id;
                if (!string.IsNullOrWhiteSpace(versionId))
                {
                    version = await ModrinthResourceDetails.GetVersionAsync(versionId!, cancellationToken).ConfigureAwait(false);
                }
            }
            if (version is null)
            {
                IReadOnlyList<ModrinthVersion> candidates = await ModrinthResourceDetails
                    .GetVersionsAsync(project.ProjectId, _gameVersion, _loader, cancellationToken)
                    .ConfigureAwait(false);
                version = ModrinthResourceDetails.SelectLatestVersion(candidates, _options.PreferReleaseVersions);
            }
            if (version is null)
            {
                Warn($"已安装项目 {project.Title} 没有匹配的版本，无法判断是否依赖根项目。");
                return;
            }

            bool dependsOnRoot = false;
            string relationType = "required";
            foreach (ModrinthDependency dependency in version.Dependencies ?? [])
            {
                ModrinthDependencyKind kind = ModrinthDependencyKinds.MapDependencyType(dependency.DependencyType);
                if (kind == ModrinthDependencyKind.Incompatible) continue;
                string targetProjectId = dependency.ProjectId?.Trim() ?? string.Empty;
                if (targetProjectId.Length == 0 && !string.IsNullOrWhiteSpace(dependency.VersionId))
                {
                    ModrinthVersion? dependencyVersion = null;
                    try
                    {
                        dependencyVersion = await ModrinthResourceDetails.GetVersionAsync(dependency.VersionId!, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                    }
                    targetProjectId = dependencyVersion?.ProjectId?.Trim() ?? string.Empty;
                }
                if (targetProjectId.Length == 0) continue;
                if (!string.Equals(targetProjectId, _rootProject.ProjectId, StringComparison.OrdinalIgnoreCase)) continue;
                dependsOnRoot = true;
                relationType = ModrinthDependencyKinds.ToModrinthType(kind);
                break;
            }
            if (!dependsOnRoot) return;

            ModrinthGraphNode candidate = CreateNode(project, project.ProjectId, version, 1, isRoot: false, error: null);
            if (!TryUpsertNode(candidate, out ModrinthGraphNode node, out _)) return;
            AddDependentEdge(node, version.Id);
            RecordReverse(project.ProjectId, project.Slug, project.Title, project.Description, project.IconUrl, project.ProjectType, version, _rootProject, _rootProject.ProjectId, ModrinthDependencyKinds.MapDependencyType(relationType));
        }

        private ModrinthGraphNode? FindNodeByIdentifier(string identifier)
        {
            foreach (ModrinthGraphNode node in _nodes)
            {
                if ((node.ProjectId.Length > 0 && string.Equals(node.ProjectId, identifier, StringComparison.OrdinalIgnoreCase))
                    || (node.Slug.Length > 0 && string.Equals(node.Slug, identifier, StringComparison.OrdinalIgnoreCase))
                    || (node.VersionId.Length > 0 && string.Equals(node.VersionId, identifier, StringComparison.OrdinalIgnoreCase)))
                {
                    return node;
                }
            }
            return null;
        }

        private ModrinthGraphNode CreateNode(ModrinthProjectDetails? project, string? projectIdFallback, ModrinthVersion? version, int depth, bool isRoot, string? error, string? versionIdFallback = null)
        {
            string projectId = (project?.ProjectId ?? string.Empty).Trim();
            if (projectId.Length == 0) projectId = (projectIdFallback ?? string.Empty).Trim();
            string slug = (project?.Slug ?? string.Empty).Trim();
            // 仅有 version_id 且版本解析失败时，保留声明的版本 ID 作为占位节点键与展示依据
            string versionId = !string.IsNullOrEmpty(version?.Id) ? version!.Id : (versionIdFallback ?? string.Empty).Trim();
            string key = projectId.Length > 0 ? projectId : "version:" + versionId.ToLowerInvariant();
            return new ModrinthGraphNode
            {
                Key = key,
                ProjectId = projectId,
                Slug = slug,
                Title = (project?.Title ?? string.Empty).Trim(),
                Description = project?.Description ?? string.Empty,
                IconUrl = project?.IconUrl ?? string.Empty,
                ProjectType = (project?.ProjectType ?? string.Empty).Trim(),
                VersionId = versionId,
                VersionName = VersionDisplayName(version),
                VersionNumber = (version?.VersionNumber ?? string.Empty).Trim(),
                VersionType = (version?.VersionType ?? string.Empty).Trim().ToLowerInvariant(),
                VersionTypeDisplay = VersionTypeDisplay(version?.VersionType),
                DatePublished = version?.DatePublished ?? string.Empty,
                Depth = depth,
                IsRoot = isRoot,
                IsInstalled = MatchesInstalled(projectId, slug, versionId),
                IsResolved = project is not null,
                Error = error,
                GameVersions = version?.GameVersions?.ToArray() ?? [],
                Loaders = version?.Loaders?.ToArray() ?? [],
            };
        }

        private bool TryUpsertNode(ModrinthGraphNode candidate, out ModrinthGraphNode actual, out bool isNew)
        {
            isNew = false;
            if (_nodeByKey.TryGetValue(candidate.Key, out ModrinthGraphNode? existing))
            {
                ModrinthGraphNode merged = MergeNode(existing, candidate);
                if (!ReferenceEquals(merged, existing))
                {
                    int position = _nodes.FindIndex(node => ReferenceEquals(node, existing));
                    if (position >= 0) _nodes[position] = merged;
                    _nodeByKey[merged.Key] = merged;
                }
                actual = merged;
                return true;
            }
            if (_nodes.Count >= _maxNodes)
            {
                MarkTruncated();
                actual = candidate;
                return false;
            }
            _nodes.Add(candidate);
            _nodeByKey[candidate.Key] = candidate;
            actual = candidate;
            isNew = true;
            return true;
        }

        private static ModrinthGraphNode MergeNode(ModrinthGraphNode existing, ModrinthGraphNode candidate)
        {
            bool upgradeVersion = candidate.VersionId.Length > 0 && existing.VersionId.Length == 0;
            bool resolveExisting = !existing.IsResolved && candidate.IsResolved;
            bool markInstalled = !existing.IsInstalled && candidate.IsInstalled;
            if (!upgradeVersion && !resolveExisting && !markInstalled) return existing;

            bool preferCandidate = upgradeVersion || resolveExisting;
            ModrinthGraphNode newer = preferCandidate ? candidate : existing;
            ModrinthGraphNode older = preferCandidate ? existing : candidate;
            return new ModrinthGraphNode
            {
                Key = existing.Key,
                ProjectId = FirstNonEmpty(newer.ProjectId, older.ProjectId),
                Slug = FirstNonEmpty(newer.Slug, older.Slug),
                Title = FirstNonEmpty(newer.Title, older.Title),
                Description = FirstNonEmpty(newer.Description, older.Description),
                IconUrl = FirstNonEmpty(newer.IconUrl, older.IconUrl),
                ProjectType = FirstNonEmpty(newer.ProjectType, older.ProjectType),
                VersionId = FirstNonEmpty(newer.VersionId, older.VersionId),
                VersionName = FirstNonEmpty(newer.VersionName, older.VersionName),
                VersionNumber = FirstNonEmpty(newer.VersionNumber, older.VersionNumber),
                VersionType = FirstNonEmpty(newer.VersionType, older.VersionType),
                VersionTypeDisplay = FirstNonEmpty(newer.VersionTypeDisplay, older.VersionTypeDisplay),
                DatePublished = FirstNonEmpty(newer.DatePublished, older.DatePublished),
                Depth = Math.Min(existing.Depth, candidate.Depth),
                IsRoot = existing.IsRoot || candidate.IsRoot,
                IsInstalled = existing.IsInstalled || candidate.IsInstalled,
                IsResolved = existing.IsResolved || candidate.IsResolved,
                Error = newer.Error ?? (newer.IsResolved ? null : older.Error),
                GameVersions = newer.GameVersions.Count > 0 ? newer.GameVersions : older.GameVersions,
                Loaders = newer.Loaders.Count > 0 ? newer.Loaders : older.Loaders,
            };
        }

        private bool MatchesInstalled(string projectId, string slug, string versionId)
        {
            if (_installed.Count == 0) return false;
            if (projectId.Length > 0 && _installed.Contains(projectId)) return true;
            if (slug.Length > 0 && _installed.Contains(slug)) return true;
            if (versionId.Length > 0 && _installed.Contains(versionId)) return true;
            return false;
        }

        private bool AddEdge(ModrinthGraphEdge edge)
        {
            string key = edge.SourceKey + "|" + edge.TargetKey + "|" + ((int)edge.Kind).ToString(CultureInfo.InvariantCulture);
            if (!_edgeKeys.Add(key)) return false;
            _edges.Add(edge);
            _groupEdges[edge.Kind].Add(edge);
            return true;
        }

        private void AddGroupNode(ModrinthDependencyKind kind, string nodeKey)
        {
            if (string.IsNullOrWhiteSpace(nodeKey)) return;
            List<string> keys = _groupNodeKeys[kind];
            if (keys.Contains(nodeKey, StringComparer.OrdinalIgnoreCase)) return;
            keys.Add(nodeKey);
        }

        private void AddDependentEdge(ModrinthGraphNode source, string sourceVersionId)
        {
            ModrinthGraphEdge edge = new()
            {
                SourceKey = source.Key,
                TargetKey = _rootKey,
                SourceProjectId = source.ProjectId,
                TargetProjectId = _rootProject.ProjectId,
                SourceVersionId = !string.IsNullOrWhiteSpace(sourceVersionId) ? sourceVersionId : source.VersionId,
                SourceTitle = source.DisplayTitle,
                TargetTitle = string.IsNullOrWhiteSpace(_rootProject.Title) ? _rootProject.ProjectId : _rootProject.Title,
                Kind = ModrinthDependencyKind.Dependent,
            };
            AddEdge(edge);
            AddGroupNode(ModrinthDependencyKind.Dependent, source.Key);
        }

        private void RecordReverse(
            string sourceProjectId,
            string sourceSlug,
            string sourceTitle,
            string sourceDescription,
            string sourceIconUrl,
            string sourceProjectType,
            ModrinthVersion sourceVersion,
            ModrinthProjectDetails? targetProject,
            string targetProjectId,
            ModrinthDependencyKind kind)
        {
            if (!_options.RecordReverseEdges) return;
            if (kind is not (ModrinthDependencyKind.Required or ModrinthDependencyKind.Optional or ModrinthDependencyKind.Embedded)) return;
            if (string.IsNullOrWhiteSpace(sourceProjectId) || string.IsNullOrWhiteSpace(targetProjectId)) return;
            if (string.Equals(sourceProjectId, targetProjectId, StringComparison.OrdinalIgnoreCase)) return;
            _reverseEdges.Add(new ModrinthReverseDependency
            {
                TargetProjectId = targetProjectId.Trim(),
                TargetTitle = string.IsNullOrWhiteSpace(targetProject?.Title) ? targetProjectId.Trim() : targetProject!.Title,
                SourceProjectId = sourceProjectId.Trim(),
                SourceSlug = sourceSlug ?? string.Empty,
                SourceTitle = string.IsNullOrWhiteSpace(sourceTitle) ? sourceProjectId.Trim() : sourceTitle,
                SourceDescription = sourceDescription ?? string.Empty,
                SourceIconUrl = sourceIconUrl ?? string.Empty,
                SourceProjectType = sourceProjectType ?? string.Empty,
                SourceVersionId = sourceVersion.Id ?? string.Empty,
                SourceVersionName = VersionDisplayName(sourceVersion),
                SourceVersionNumber = (sourceVersion.VersionNumber ?? string.Empty).Trim(),
                DependencyType = ModrinthDependencyKinds.ToModrinthType(kind),
                RecordedAtUtc = DateTimeOffset.UtcNow,
            });
        }

        private ModrinthDependencyGraph BuildResult(ModrinthGraphNode rootNode)
        {
            Dictionary<ModrinthDependencyKind, IReadOnlyList<ModrinthGraphNode>> nodesByKind = new();
            Dictionary<ModrinthDependencyKind, IReadOnlyList<ModrinthGraphEdge>> edgesByKind = new();
            List<ModrinthDependencyGroup> groups = [];
            foreach (ModrinthDependencyKind kind in ModrinthDependencyKinds.GraphOrder)
            {
                List<ModrinthGraphNode> groupNodes = [];
                HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
                foreach (string key in _groupNodeKeys[kind])
                {
                    if (!seen.Add(key)) continue;
                    if (!_nodeByKey.TryGetValue(key, out ModrinthGraphNode? node)) continue;
                    if (node.IsRoot) continue;
                    groupNodes.Add(node);
                }
                List<ModrinthGraphEdge> groupEdges = _groupEdges[kind].ToList();
                IReadOnlyList<ModrinthGraphNode> readOnlyNodes = groupNodes.AsReadOnly();
                IReadOnlyList<ModrinthGraphEdge> readOnlyEdges = groupEdges.AsReadOnly();
                nodesByKind[kind] = readOnlyNodes;
                edgesByKind[kind] = readOnlyEdges;
                groups.Add(new ModrinthDependencyGroup { Kind = kind, Nodes = readOnlyNodes, Edges = readOnlyEdges });
            }

            return new ModrinthDependencyGraph
            {
                RootProjectId = _rootProject.ProjectId,
                RootSlug = _rootProject.Slug,
                RootTitle = _rootProject.Title,
                RootVersionId = _rootVersion?.Id ?? string.Empty,
                RootVersionName = VersionDisplayName(_rootVersion),
                RootKey = rootNode.Key,
                Root = rootNode,
                Nodes = _nodes.AsReadOnly(),
                Edges = _edges.AsReadOnly(),
                Groups = groups.AsReadOnly(),
                NodesByKind = nodesByKind,
                EdgesByKind = edgesByKind,
                Warnings = _warnings.AsReadOnly(),
                Truncated = _truncated,
                MaxDepth = _maxDepth,
                MaxNodes = _maxNodes,
                GameVersion = _gameVersion,
                Loader = _loader,
            };
        }

        private void MarkTruncated()
        {
            if (_truncated) return;
            _truncated = true;
            Warn($"节点数量达到上限 {_maxNodes}，其后发现的依赖已截断。");
        }

        private void Warn(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            if (_warningSet.Add(message)) _warnings.Add(message);
        }

        private static string DescribeDependency(string projectId, string versionId) =>
            projectId.Length > 0 ? projectId : versionId;

        private static string VersionDisplayName(ModrinthVersion? version)
        {
            if (version is null) return string.Empty;
            string name = (version.Name ?? string.Empty).Trim();
            return name.Length > 0 ? name : (version.VersionNumber ?? string.Empty).Trim();
        }

        private static string VersionTypeDisplay(string? type) => (type ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "release" => "正式版",
            "beta" => "测试版",
            "alpha" => "内测版",
            _ => string.Empty,
        };

        private static string FirstNonEmpty(string? first, string? second)
        {
            if (!string.IsNullOrWhiteSpace(first)) return first;
            if (!string.IsNullOrWhiteSpace(second)) return second;
            return string.Empty;
        }
    }
}
