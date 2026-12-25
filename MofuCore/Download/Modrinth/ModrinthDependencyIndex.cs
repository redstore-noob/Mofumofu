using System.Text.Json;
using System.Text.Json.Serialization;

namespace MofuCore.Download.Modrinth;

/// <summary>
/// 一条反向依赖边：SourceProject（某个版本）声明依赖了 TargetProject。
/// 由 <see cref="ModrinthDependencyGraphBuilder"/> 在构建星图时记录；用于弥补 Modrinth 公开 API 不提供「被依赖」查询的限制。
/// </summary>
public sealed class ModrinthReverseDependency
{
    public string TargetProjectId { get; set; } = string.Empty;
    public string TargetTitle { get; set; } = string.Empty;

    public string SourceProjectId { get; set; } = string.Empty;
    public string SourceSlug { get; set; } = string.Empty;
    public string SourceTitle { get; set; } = string.Empty;
    public string SourceDescription { get; set; } = string.Empty;
    public string SourceIconUrl { get; set; } = string.Empty;
    public string SourceProjectType { get; set; } = string.Empty;

    public string SourceVersionId { get; set; } = string.Empty;
    public string SourceVersionName { get; set; } = string.Empty;
    public string SourceVersionNumber { get; set; } = string.Empty;

    /// <summary>原始 Modrinth 依赖类型：required / optional / embedded（incompatible 不算依赖，不记录）。</summary>
    public string DependencyType { get; set; } = "required";

    public DateTimeOffset RecordedAtUtc { get; set; }

    [JsonIgnore] public ModrinthDependencyKind Kind => ModrinthDependencyKinds.MapDependencyType(DependencyType);

    public ModrinthReverseDependency Clone() => (ModrinthReverseDependency)MemberwiseClone();
}

/// <summary>
/// 反向依赖（被依赖）索引。Modrinth 公开 API 不提供「哪些项目依赖了我」的查询，
/// 因此这里维护一份由星图构建过程观察到的反向边：
/// <list type="bullet">
/// <item>内存中默认使用 <see cref="Shared"/> 单例，进程存活期间有效；</item>
/// <item>传入文件路径构造时自动从 JSON 文件加载，构建星图后自动保存（原子替换），可跨会话保留；</item>
/// <item>只记录构建过星图的项目的依赖声明，不是全量索引；每个 (target, source, dependencyType, sourceVersionId) 只保留一条。</item>
/// </list>
/// 线程安全。
/// </summary>
public sealed class ModrinthDependencyIndex
{
    public const int DefaultMaxEdges = 4000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, List<ModrinthReverseDependency>> _byTarget = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ModrinthReverseDependency> _edges = [];

    /// <summary>进程内共享的内存索引（不持久化）。测试或需要隔离时请自行 new 一个实例。</summary>
    public static ModrinthDependencyIndex Shared { get; } = new();

    /// <summary>持久化文件路径（绝对路径）；为 null 时纯内存。</summary>
    public string? FilePath { get; }

    /// <summary>最多保留的边数，超出时丢弃最旧的记录。</summary>
    public int MaxEdges { get; set; } = DefaultMaxEdges;

    /// <summary>最近一次 <see cref="Save"/> 失败的原因（成功或未调用时为 null），便于调用方记录日志。</summary>
    public string? LastError { get; private set; }

    public ModrinthDependencyIndex(string? filePath = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath.Trim());
        if (FilePath is not null) Load();
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _edges.Count;
            }
        }
    }

    /// <summary>返回依赖 <paramref name="projectIdOrSlug"/> 的项目（按记录时间倒序、标题升序）。返回的是副本。</summary>
    public IReadOnlyList<ModrinthReverseDependency> GetDependents(string projectIdOrSlug)
    {
        string key = (projectIdOrSlug ?? string.Empty).Trim();
        if (key.Length == 0) return [];
        lock (_gate)
        {
            if (!_byTarget.TryGetValue(key, out List<ModrinthReverseDependency>? list) || list.Count == 0) return [];
            return list
                .OrderByDescending(edge => edge.RecordedAtUtc)
                .ThenBy(edge => edge.SourceTitle, StringComparer.OrdinalIgnoreCase)
                .Select(edge => edge.Clone())
                .ToList();
        }
    }

    /// <summary>全部已记录反向边（副本）。</summary>
    public IReadOnlyList<ModrinthReverseDependency> Snapshot()
    {
        lock (_gate)
        {
            return _edges.Select(edge => edge.Clone()).ToList();
        }
    }

    /// <summary>
    /// 记录一批反向边（仅更新内存；持久化请再调用 <see cref="Save"/>，或由星图构建器自动保存）。
    /// 自动忽略空字段、自依赖与 incompatible 类型；相同 (target, source, dependencyType, sourceVersionId) 会更新已有记录。
    /// </summary>
    public void RecordRange(IEnumerable<ModrinthReverseDependency> edges)
    {
        ArgumentNullException.ThrowIfNull(edges);
        lock (_gate)
        {
            foreach (ModrinthReverseDependency? raw in edges)
            {
                if (raw is null) continue;
                ModrinthReverseDependency edge = Normalize(raw);
                if (edge.TargetProjectId.Length == 0 || edge.SourceProjectId.Length == 0) continue;
                if (string.Equals(edge.TargetProjectId, edge.SourceProjectId, StringComparison.OrdinalIgnoreCase)) continue;
                if (edge.DependencyType == "incompatible") continue;

                if (!_byTarget.TryGetValue(edge.TargetProjectId, out List<ModrinthReverseDependency>? list))
                {
                    list = [];
                    _byTarget[edge.TargetProjectId] = list;
                }

                int existingIndex = list.FindIndex(item => SameEdge(item, edge));
                if (existingIndex >= 0)
                {
                    ModrinthReverseDependency existing = list[existingIndex];
                    if (edge.TargetTitle.Length > 0) existing.TargetTitle = edge.TargetTitle;
                    if (edge.SourceSlug.Length > 0) existing.SourceSlug = edge.SourceSlug;
                    if (edge.SourceTitle.Length > 0) existing.SourceTitle = edge.SourceTitle;
                    if (edge.SourceDescription.Length > 0) existing.SourceDescription = edge.SourceDescription;
                    if (edge.SourceIconUrl.Length > 0) existing.SourceIconUrl = edge.SourceIconUrl;
                    if (edge.SourceProjectType.Length > 0) existing.SourceProjectType = edge.SourceProjectType;
                    if (edge.SourceVersionName.Length > 0) existing.SourceVersionName = edge.SourceVersionName;
                    if (edge.SourceVersionNumber.Length > 0) existing.SourceVersionNumber = edge.SourceVersionNumber;
                    existing.RecordedAtUtc = edge.RecordedAtUtc == default ? DateTimeOffset.UtcNow : edge.RecordedAtUtc;
                }
                else
                {
                    edge.RecordedAtUtc = edge.RecordedAtUtc == default ? DateTimeOffset.UtcNow : edge.RecordedAtUtc;
                    list.Add(edge);
                    _edges.Add(edge);
                }
            }
            TrimLocked();
        }
    }

    /// <summary>记录单条反向边（仅内存）。</summary>
    public void Record(ModrinthReverseDependency edge) => RecordRange([edge]);

    /// <summary>从 <see cref="FilePath"/> 加载并合并到内存；文件不存在或损坏时返回 0（不抛出）。</summary>
    public int Load()
    {
        string? path = FilePath;
        if (path is null || !File.Exists(path)) return 0;
        try
        {
            string json = File.ReadAllText(path);
            List<ModrinthReverseDependency>? edges = JsonSerializer.Deserialize<List<ModrinthReverseDependency>>(json, JsonOptions);
            if (edges is null || edges.Count == 0) return 0;
            RecordRange(edges);
            return edges.Count;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return 0;
        }
    }

    /// <summary>把当前内存索引写入 <see cref="FilePath"/>（先写临时文件再原子替换）；成功返回 true。纯内存索引返回 false。</summary>
    public bool Save()
    {
        string? path = FilePath;
        if (path is null) return false;
        LastError = null;
        try
        {
            string json;
            lock (_gate)
            {
                json = JsonSerializer.Serialize(_edges, JsonOptions);
            }
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temporary, json);
                File.Move(temporary, path, true);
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
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LastError = e.GetType().Name + ": " + e.Message;
            return false;
        }
    }

    /// <summary>清空内存中的索引（不会删除磁盘文件；如需同步持久化，清空后再调用 <see cref="Save"/>）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _edges.Clear();
            _byTarget.Clear();
        }
    }

    private void TrimLocked()
    {
        int limit = MaxEdges <= 0 ? DefaultMaxEdges : MaxEdges;
        while (_edges.Count > limit)
        {
            int oldestIndex = 0;
            for (int index = 1; index < _edges.Count; index++)
            {
                if (_edges[index].RecordedAtUtc < _edges[oldestIndex].RecordedAtUtc) oldestIndex = index;
            }
            ModrinthReverseDependency oldest = _edges[oldestIndex];
            _edges.RemoveAt(oldestIndex);
            if (_byTarget.TryGetValue(oldest.TargetProjectId, out List<ModrinthReverseDependency>? list))
            {
                list.Remove(oldest);
                if (list.Count == 0) _byTarget.Remove(oldest.TargetProjectId);
            }
        }
    }

    private static ModrinthReverseDependency Normalize(ModrinthReverseDependency raw) => new()
    {
        TargetProjectId = (raw.TargetProjectId ?? string.Empty).Trim(),
        TargetTitle = (raw.TargetTitle ?? string.Empty).Trim(),
        SourceProjectId = (raw.SourceProjectId ?? string.Empty).Trim(),
        SourceSlug = (raw.SourceSlug ?? string.Empty).Trim(),
        SourceTitle = (raw.SourceTitle ?? string.Empty).Trim(),
        SourceDescription = raw.SourceDescription ?? string.Empty,
        SourceIconUrl = (raw.SourceIconUrl ?? string.Empty).Trim(),
        SourceProjectType = (raw.SourceProjectType ?? string.Empty).Trim(),
        SourceVersionId = (raw.SourceVersionId ?? string.Empty).Trim(),
        SourceVersionName = (raw.SourceVersionName ?? string.Empty).Trim(),
        SourceVersionNumber = (raw.SourceVersionNumber ?? string.Empty).Trim(),
        DependencyType = NormalizeType(raw.DependencyType),
        RecordedAtUtc = raw.RecordedAtUtc,
    };

    private static string NormalizeType(string? value)
    {
        string normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return normalized.Length == 0 ? "required" : normalized;
    }

    private static bool SameEdge(ModrinthReverseDependency left, ModrinthReverseDependency right) =>
        string.Equals(left.TargetProjectId, right.TargetProjectId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.SourceProjectId, right.SourceProjectId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.DependencyType, right.DependencyType, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.SourceVersionId, right.SourceVersionId, StringComparison.OrdinalIgnoreCase);
}
