using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Media;
using MofuCore.Launch;

namespace Mofumofu.Launcher.Services;

/// <summary>底栏实例选择器需要的轻量实例信息，不包含实例页的完整详情。</summary>
public sealed record InstanceSnapshot(
    string Id,
    string Name,
    string Version,
    string Loader,
    DateTime LastPlayed,
    int ModCount,
    string IconUri)
{
    private IImage? _icon;
    private bool _iconResolved;

    /// <summary>
    /// 示例图标延迟到第一次读取（绘制）时才解析：扫描可以完全跑在后台线程，
    /// 不会在后台创建任何 Avalonia 对象；同一种加载器共用一份缓存，代价只有一次字典查找。
    /// </summary>
    public IImage? Icon
    {
        get
        {
            if (_iconResolved) return _icon;
            _iconResolved = true;
            _icon = InstanceIcons.Load(IconUri);
            return _icon;
        }
    }
}

/// <summary>单个实例的稳定部分（版本名 / 加载器 / 版本类型 / 继承的父版本 / 自包含实例记录的基础原版版本），只在 version.json 变化时重算。</summary>
internal sealed record InstanceSummary(string Version, string Loader, string Type, string InheritsFrom, string ClientVersion);

/// <summary>versions 下的一个版本目录及其解析出的摘要。</summary>
internal sealed record VersionCatalogEntry(string Id, string JsonPath, long Stamp, InstanceSummary Summary);

/// <summary>实例页需要的轻量事实：与底栏快照共用同一份解析缓存。</summary>
public sealed record InstanceFacts(
    string Id,
    string Version,
    string Loader,
    string Type,
    DateTime LastPlayed,
    int ModCount);

/// <summary>
/// 扫描游戏目录下的实例，供底栏芯片和弹出面板共用。
///
/// 首页 / 开始栏 / 实例页 / 插件会反复要同一份列表，所以这里维护一份<b>共享快照</b>：
/// 快照在后台线程构建、并发请求合并成一次扫描、实例增删时显式失效。
/// 调用方拿到的都是不可变列表，可以在任意线程读取。
/// </summary>
public static class InstanceCatalog
{
    /// <summary>快照有效期：超过这个时间下一次请求会重新扫描（后台进行，不阻塞调用方等待旧值）。</summary>
    public static TimeSpan CacheLifetime { get; set; } = TimeSpan.FromSeconds(20);

    private static readonly object Gate = new();
    private static readonly object SummaryGate = new();
    private static readonly object ModCountGate = new();

    /// <summary>version.json 路径 → 解析结果；键里带文件修改时间，实例更新后自动失效。</summary>
    private static readonly Dictionary<string, (long Stamp, InstanceSummary Summary)> SummaryCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>mods 目录 → 文件数量；目录修改时间变化时重算。</summary>
    private static readonly Dictionary<string, (long Stamp, int Count)> ModCountCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<InstanceSnapshot> _snapshot = Array.Empty<InstanceSnapshot>();
    private static long _snapshotStamp;
    private static bool _hasSnapshot;
    private static Task<IReadOnlyList<InstanceSnapshot>>? _refreshing;
    private static int _generation;

    /// <summary>实例增删后通知开始栏 / 托盘重新取快照；在 UI 线程触发。</summary>
    public static event EventHandler? Changed;

    /// <summary>当前共享快照里的实例数量（诊断页 / 探针用，不触发扫描）。</summary>
    public static int CachedCount
    {
        get
        {
            lock (Gate) return _snapshot.Count;
        }
    }

    /// <summary>最近一次扫描结果；没有扫描过时返回空列表，不会触发 IO。</summary>
    public static IReadOnlyList<InstanceSnapshot> Cached()
    {
        lock (Gate) return _snapshot;
    }

    /// <summary>是否有可用快照（可能已经过期，但可以直接先显示）。</summary>
    public static bool HasSnapshot
    {
        get
        {
            lock (Gate) return _hasSnapshot;
        }
    }

    /// <summary>实例增删 / 游戏目录变更后调用：丢弃快照并让正在跑的扫描结果作废。</summary>
    public static void Invalidate()
    {
        lock (Gate)
        {
            _generation++;
            _hasSnapshot = false;
            _snapshotStamp = 0;
            // 关键：把在途扫描从「可合并」里摘掉。它属于旧代号，Refresh 不会发布它的结果；
            // 若还留着 _refreshing，失效后的下一次 ScanAsync 会直接拿到这份过期结果（且缓存仍为空）。
            _refreshing = null;
        }

        EventHandler? changed = Changed;
        if (changed is not null)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => changed(null, EventArgs.Empty));
        }
    }

    /// <summary>清空所有层级的缓存（实例 JSON 摘要、mod 计数、快照）。目录整体变化 / 测试用。</summary>
    public static void ClearCaches()
    {
        Invalidate();
        lock (SummaryGate) SummaryCache.Clear();
        lock (ModCountGate) ModCountCache.Clear();
    }

    /// <summary>
    /// 异步取实例列表：命中快照直接返回；否则在后台扫描。
    /// 并发调用共享同一次扫描，旧结果不会覆盖新结果。
    /// </summary>
    public static Task<IReadOnlyList<InstanceSnapshot>> ScanAsync(bool force = false)
    {
        Task<IReadOnlyList<InstanceSnapshot>> task;
        int generation;

        lock (Gate)
        {
            if (!force && _hasSnapshot &&
                Environment.TickCount64 - _snapshotStamp < (long)CacheLifetime.TotalMilliseconds)
            {
                return Task.FromResult(_snapshot);
            }

            // 已经有一次扫描在路上：无论是否 force 都合并进去——
            // 它是在最近一次 Invalidate 之后才启动的，结果不会比再扫一次更旧。
            if (_refreshing is { } running) return running;

            generation = _generation;
            task = Task.Run(() => Refresh(generation));
            _refreshing = task;
        }

        _ = task.ContinueWith(
            _ =>
            {
                lock (Gate)
                {
                    if (ReferenceEquals(_refreshing, task)) _refreshing = null;
                }
            },
            System.Threading.CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return task;
    }

    /// <summary>
    /// 同步扫描（插件 API 与已经处于后台线程的调用方使用）。
    /// 命中快照时直接返回，不再读盘。
    /// </summary>
    public static IReadOnlyList<InstanceSnapshot> Scan()
    {
        int generation;
        lock (Gate)
        {
            if (_hasSnapshot &&
                Environment.TickCount64 - _snapshotStamp < (long)CacheLifetime.TotalMilliseconds)
            {
                return _snapshot;
            }

            generation = _generation;
        }

        return Refresh(generation);
    }

    private static IReadOnlyList<InstanceSnapshot> Refresh(int generation)
    {
        IReadOnlyList<InstanceSnapshot> snapshot = ScanCore();
        lock (Gate)
        {
            // 扫描期间实例被增删 / 目录被改：这份结果已经过期，不发布。
            if (generation == _generation)
            {
                _snapshot = snapshot;
                _snapshotStamp = Environment.TickCount64;
                _hasSnapshot = true;
            }
        }

        return snapshot;
    }

    private static IReadOnlyList<InstanceSnapshot> ScanCore()
    {
        IReadOnlyList<string> roots = ResolveGameDirectories();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<InstanceSnapshot>();

        // 多个游戏目录之间互不依赖，用后台线程并行扫描；结果仍按目录登记顺序合并。
        List<IReadOnlyList<InstanceSnapshot>> perRoot;
        if (roots.Count > 1)
        {
            perRoot = new List<IReadOnlyList<InstanceSnapshot>>(roots.Count);
            var tasks = new Task<IReadOnlyList<InstanceSnapshot>>[roots.Count];
            for (int i = 0; i < roots.Count; i++)
            {
                string root = roots[i];
                tasks[i] = Task.Run(() => ScanDirectory(root));
            }

            Task.WaitAll(tasks);
            foreach (var task in tasks) perRoot.Add(task.Result);
        }
        else
        {
            perRoot = new List<IReadOnlyList<InstanceSnapshot>>(1);
            foreach (string root in roots) perRoot.Add(ScanDirectory(root));
        }

        foreach (IReadOnlyList<InstanceSnapshot> snapshots in perRoot)
        {
            foreach (InstanceSnapshot snapshot in snapshots)
            {
                if (seen.Add(snapshot.Id)) result.Add(snapshot);
            }
        }

        // 一个目录都没登记（且没有外部目录提供器）时才退回主目录；已登记的目录 / 提供器扫出 0 个实例时
        // 不能偷偷改扫未登记的默认 .minecraft，否则嵌入场景 / 测试会看到别的游戏目录里的实例。
        if (roots.Count == 0 && DirectoryProvider is null) return ScanDirectory(ResolveGameDirectory());

        result.Sort(CompareSnapshots);
        return result;
    }

    private static int CompareSnapshots(InstanceSnapshot left, InstanceSnapshot right)
    {
        int byTime = right.LastPlayed.CompareTo(left.LastPlayed);
        return byTime != 0 ? byTime : string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 可选的目录提供器：设置后优先于本地配置，供测试与嵌入场景限定扫描范围。
    /// 为 null 时读用户在设置里登记的游戏目录。
    /// </summary>
    public static Func<IReadOnlyList<string>>? DirectoryProvider { get; set; }
    /// <summary>已登记的所有 Minecraft 文件夹（主游戏目录 + 额外登记的目录）。</summary>
    public static IReadOnlyList<string> ResolveGameDirectories()
    {
        if (DirectoryProvider is { } provider)
        {
            try
            {
                return provider() ?? Array.Empty<string>();
            }
            catch (Exception)
            {
                return Array.Empty<string>();
            }
        }

        try
        {
            return MofuCore.Config.YamlRead.GameDirectories;
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>统计某个游戏目录里有多少个可见实例：只看 versions 下带版本 JSON 的目录，并隐藏被加载器继承的原版基础版本。</summary>
    public static int CountInstances(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return 0;

        List<VersionCatalogEntry> entries = LoadVersionEntries(root, new VersionLoader());
        if (entries.Count == 0) return 0;

        HashSet<string> hidden = FindHiddenBaseVersionIds(entries);
        int count = 0;
        foreach (VersionCatalogEntry entry in entries)
        {
            if (!hidden.Contains(entry.Id)) count++;
        }

        return count;
    }

    /// <summary>
    /// 被加载器版本通过 inheritsFrom 引用的原版基础版本 ID（大小写不敏感）。
    /// 这些目录只是加载器实例的依赖本体，不应作为独立实例再展示一份。
    /// </summary>
    internal static HashSet<string> GetHiddenBaseVersionIds(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        List<VersionCatalogEntry> entries = LoadVersionEntries(root, new VersionLoader());
        return FindHiddenBaseVersionIds(entries);
    }

    private static List<VersionCatalogEntry> LoadVersionEntries(string root, VersionLoader versionLoader)
    {
        var result = new List<VersionCatalogEntry>();
        string versionsRoot;
        try
        {
            versionsRoot = Path.Combine(root, "versions");
            if (!Directory.Exists(versionsRoot)) return result;
        }
        catch (Exception)
        {
            return result;
        }

        string[] directories;
        try
        {
            directories = Directory.GetDirectories(versionsRoot);
        }
        catch (Exception)
        {
            return result;
        }

        foreach (string directory in directories)
        {
            string id = Path.GetFileName(directory);
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (id.StartsWith(".mofu-update-", StringComparison.OrdinalIgnoreCase)) continue;

            string jsonPath = Path.Combine(directory, id + ".json");
            long stamp;
            try
            {
                if (!File.Exists(jsonPath)) continue;
                stamp = File.GetLastWriteTimeUtc(jsonPath).Ticks;
            }
            catch (Exception)
            {
                continue;
            }

            InstanceSummary summary = ResolveSummary(versionLoader, root, id, jsonPath, stamp);
            result.Add(new VersionCatalogEntry(id, jsonPath, stamp, summary));
        }

        return result;
    }

    /// <summary>
    /// 找出需要隐藏的基础版本：某个加载器版本继承了它（或自包含实例的 clientVersion 指向它），且它自己不是加载器版本。
    /// 例如 fabric-loader-1.21 的 inheritsFrom/clientVersion 指向 1.21，就只保留 fabric 实例，隐藏 1.21 本体。
    /// </summary>
    private static HashSet<string> FindHiddenBaseVersionIds(IReadOnlyList<VersionCatalogEntry> entries)
    {
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (entries.Count == 0) return hidden;

        var byId = new Dictionary<string, VersionCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (VersionCatalogEntry entry in entries)
        {
            byId[entry.Id] = entry;
        }

        foreach (VersionCatalogEntry entry in entries)
        {
            string parentId = !string.IsNullOrWhiteSpace(entry.Summary.InheritsFrom)
                ? entry.Summary.InheritsFrom
                : entry.Summary.ClientVersion;
            if (string.IsNullOrWhiteSpace(parentId)) continue;
            if (string.Equals(entry.Summary.Loader, "Vanilla", StringComparison.OrdinalIgnoreCase)) continue;
            if (!byId.TryGetValue(parentId, out VersionCatalogEntry? parent)) continue;
            if (string.Equals(parent.Id, entry.Id, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(parent.Summary.Loader, "Vanilla", StringComparison.OrdinalIgnoreCase)) continue;
            hidden.Add(parent.Id);
        }

        return hidden;
    }

    /// <summary>扫描指定游戏目录下的实例，被加载器继承的原版基础版本不会重复出现在结果里。</summary>
    public static IReadOnlyList<InstanceSnapshot> ScanDirectory(string root)
    {
        var result = new List<InstanceSnapshot>();
        if (string.IsNullOrWhiteSpace(root)) return result;

        List<VersionCatalogEntry> entries = LoadVersionEntries(root, new VersionLoader());
        if (entries.Count == 0) return result;

        HashSet<string> hidden = FindHiddenBaseVersionIds(entries);
        foreach (VersionCatalogEntry entry in entries)
        {
            if (hidden.Contains(entry.Id)) continue;

            InstanceSummary summary = entry.Summary;
            result.Add(new InstanceSnapshot(
                entry.Id,
                entry.Id,
                summary.Version,
                summary.Loader,
                SafeLastWriteTime(entry.JsonPath),
                CountFiles(ContentDirectoryFor(root, entry.Id, "mods")),
                IconUriFor(summary.Loader)));
        }

        result.Sort(CompareSnapshots);
        return result;
    }

    /// <summary>
    /// 读取单个实例的版本名 / 加载器 / 类型 / mod 数量，复用扫描缓存。
    /// 实例页与底栏因此不会各解析一遍版本 JSON；实例不存在时返回 null。
    /// </summary>
    public static InstanceFacts? ReadInstanceFacts(string root, string id)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(id)) return null;

        var jsonPath = Path.Combine(root, "versions", id, id + ".json");
        long stamp;
        try
        {
            if (!File.Exists(jsonPath)) return null;
            stamp = File.GetLastWriteTimeUtc(jsonPath).Ticks;
        }
        catch (Exception)
        {
            return null;
        }

        InstanceSummary summary = ResolveSummary(new VersionLoader(), root, id, jsonPath, stamp);
        return new InstanceFacts(
            id,
            summary.Version,
            summary.Loader,
            summary.Type,
            SafeLastWriteTime(jsonPath),
            CountFiles(ContentDirectoryFor(root, id, "mods")));
    }

    private static DateTime SafeLastWriteTime(string path)
    {
        try
        {
            return File.GetLastWriteTime(path);
        }
        catch (Exception)
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>
    /// 实例的版本名与加载器：只读实例自己的 version.json，命中缓存时零 IO 解析。
    /// 自己的 JSON 里没有 mainClass 时才回退到完整继承链解析（罕见，不缓存）。
    /// </summary>
    private static InstanceSummary ResolveSummary(
        VersionLoader versionLoader, string root, string id, string jsonPath, long stamp)
    {
        lock (SummaryGate)
        {
            if (SummaryCache.TryGetValue(jsonPath, out var cached) && cached.Stamp == stamp)
                return cached.Summary;
        }

        InstanceSummary? summary = null;
        bool needsFullLoad = false;
        bool failed = false;
        try
        {
            summary = ReadOwnJson(jsonPath, id, out needsFullLoad);
        }
        catch (Exception)
        {
            // JSON 损坏 / 被独占：保留实例，只显示最少信息；这种结果不写进缓存，下次扫描还会重试。
            failed = true;
        }

        if (needsFullLoad)
        {
            summary = LoadInheritedSummary(versionLoader, root, id);
        }

        summary ??= new InstanceSummary(id, "Vanilla", "release", string.Empty, string.Empty);
        if (failed) return summary;

        lock (SummaryGate)
        {
            // 上限只是兜底：正常玩家的实例数量远小于这个值。
            if (SummaryCache.Count > 512) SummaryCache.Clear();
            SummaryCache[jsonPath] = (stamp, summary);
        }

        return summary;
    }

    /// <summary>
    /// 读取实例自己的 version.json：id / inheritsFrom / mainClass / libraries[].name。
    /// 不解析完整继承链，因此在有几十个实例时也不会反复读父版本那份上千行 JSON。
    /// </summary>
    private static InstanceSummary? ReadOwnJson(string jsonPath, string id, out bool needsFullLoad)
    {
        needsFullLoad = false;

        using FileStream stream = File.OpenRead(jsonPath);
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        string declaredId = ReadString(root, "id");
        string inheritsFrom = ReadString(root, "inheritsFrom");
        string clientVersion = ReadString(root, "clientVersion");
        string mainClass = ReadString(root, "mainClass");
        string type = ReadString(root, "type");

        var source = string.IsNullOrWhiteSpace(declaredId) ? id : declaredId;
        string version = !string.IsNullOrWhiteSpace(inheritsFrom)
            ? inheritsFrom
            : !string.IsNullOrWhiteSpace(clientVersion) ? clientVersion : source;
        if (string.IsNullOrWhiteSpace(type)) type = "release";

        if (string.IsNullOrWhiteSpace(mainClass))
        {
            // 自己的 JSON 只做了继承声明：加载器信息在父版本里，必须走完整链。
            needsFullLoad = true;
            return new InstanceSummary(version, "Vanilla", type, inheritsFrom, clientVersion);
        }

        string loader = DetectLoader(mainClass, EnumerateLibraryNames(root), source);
        return new InstanceSummary(version, loader, type, inheritsFrom, clientVersion);
    }

    private static InstanceSummary LoadInheritedSummary(VersionLoader versionLoader, string root, string id)
    {
        try
        {
            var profile = versionLoader.TryLoad(root, id);
            if (profile is null) return new InstanceSummary(id, "Vanilla", "release", string.Empty, string.Empty);

            var source = string.IsNullOrWhiteSpace(profile.SourceId) ? id : profile.SourceId;
            var clientVersion = profile.ClientVersion?.Trim() ?? string.Empty;
            var version = !string.IsNullOrWhiteSpace(profile.InheritsFrom)
                ? profile.InheritsFrom
                : !string.IsNullOrWhiteSpace(clientVersion) ? clientVersion : source;
            var type = string.IsNullOrWhiteSpace(profile.VersionType) ? "release" : profile.VersionType;
            return new InstanceSummary(version, DetectLoader(profile, id), type,
                profile.InheritsFrom?.Trim() ?? string.Empty, clientVersion);
        }
        catch (Exception)
        {
            return new InstanceSummary(id, "Vanilla", "release", string.Empty, string.Empty);
        }
    }

    private static string ReadString(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out JsonElement value)) return string.Empty;
        if (value.ValueKind != JsonValueKind.String) return string.Empty;

        try
        {
            return value.GetString()?.Trim() ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static IEnumerable<string> EnumerateLibraryNames(JsonElement root)
    {
        if (!root.TryGetProperty("libraries", out JsonElement libraries) ||
            libraries.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (JsonElement library in libraries.EnumerateArray())
        {
            if (library.ValueKind != JsonValueKind.Object) continue;
            if (!library.TryGetProperty("name", out JsonElement name) ||
                name.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string? value = null;
            try
            {
                value = name.GetString();
            }
            catch (Exception)
            {
            }

            if (!string.IsNullOrEmpty(value)) yield return value;
            if (library.TryGetProperty("url", out JsonElement url) &&
                url.ValueKind == JsonValueKind.String)
            {
                string? urlValue = null;
                try
                {
                    urlValue = url.GetString();
                }
                catch (Exception)
                {
                }

                if (!string.IsNullOrEmpty(urlValue)) yield return urlValue;
            }
        }
    }

    public static string ResolveGameDirectory()
    {
        try
        {
            var configured = MofuCore.Config.YamlRead.GameDirectory;
            if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        }
        catch (Exception)
        {
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".minecraft"));
    }

    private static string ContentDirectoryFor(string root, string id, string name)
        => MofuCore.Launch.VersionIsolation.ResolveContentDirectory(
            root, id, name, MofuCore.Config.YamlRead.DefaultVersionIsolation);

    private static int CountFiles(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return 0;

        long stamp;
        try
        {
            if (!Directory.Exists(directory)) return 0;
            stamp = Directory.GetLastWriteTimeUtc(directory).Ticks;
        }
        catch (Exception)
        {
            return 0;
        }

        lock (ModCountGate)
        {
            if (ModCountCache.TryGetValue(directory, out var cached) && cached.Stamp == stamp) return cached.Count;
        }

        int count;
        try
        {
            count = Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly).Length;
        }
        catch (Exception)
        {
            count = 0;
        }

        lock (ModCountGate)
        {
            if (ModCountCache.Count > 512) ModCountCache.Clear();
            ModCountCache[directory] = (stamp, count);
        }

        return count;
    }

    /// <summary>从 mainClass 与依赖坐标里识别加载器；判断顺序和原先保持一致。</summary>
    private static string DetectLoader(
        string mainClass, IEnumerable<string> libraryNames, string instanceId)
    {
        // 先用 mainClass 判一遍常见情况，避免为原版实例拼整份依赖字符串。
        string? byMainClass = DetectLoader(mainClass);
        if (byMainClass is not null) return byMainClass;
        string? byId = DetectLoaderFromId(instanceId);
        if (byId is not null) return byId;

        var probe = new System.Text.StringBuilder(mainClass.Length + 64);
        probe.Append(mainClass);
        foreach (string name in libraryNames)
        {
            probe.Append(' ').Append(name);
        }

        return DetectLoader(probe.ToString()) ?? "Vanilla";
    }

    private static string DetectLoader(LaunchProfile profile, string instanceId)
    {
        string? fromId = DetectLoaderFromId(profile.SourceId) ?? DetectLoaderFromId(instanceId);
        if (fromId is not null) return fromId;

        var probe = new System.Text.StringBuilder(profile.MainClass.Length + 64);
        probe.Append(profile.MainClass);
        foreach (JsonElement library in profile.Libraries)
        {
            if (library.ValueKind != JsonValueKind.Object) continue;
            if (!library.TryGetProperty("name", out JsonElement name) ||
                name.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string? value = null;
            try
            {
                value = name.GetString();
            }
            catch (Exception)
            {
            }

            if (!string.IsNullOrEmpty(value)) probe.Append(' ').Append(value);
            if (library.TryGetProperty("url", out JsonElement url) &&
                url.ValueKind == JsonValueKind.String)
            {
                try
                {
                    string? urlValue = url.GetString();
                    if (!string.IsNullOrEmpty(urlValue)) probe.Append(' ').Append(urlValue);
                }
                catch (Exception)
                {
                }
            }
        }

        return DetectLoader(probe.ToString()) ?? "Vanilla";
    }

    private static string? DetectLoaderFromId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string value = id.Trim();
        if (value.StartsWith("legacy-fabric-", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("legacyfabric-", StringComparison.OrdinalIgnoreCase)) return "LegacyFabric";
        if (value.StartsWith("cleanroom-", StringComparison.OrdinalIgnoreCase)) return "Cleanroom";
        if (value.StartsWith("liteloader-", StringComparison.OrdinalIgnoreCase)) return "LiteLoader";
        return null;
    }

    /// <summary>返回 null 表示 mainClass 本身不足以判定，需要看依赖列表。</summary>
    private static string? DetectLoader(string probe)
    {
        if (probe.Contains("legacyfabric", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("legacy-fabric", StringComparison.OrdinalIgnoreCase)) return "LegacyFabric";
        if (probe.Contains("cleanroom", StringComparison.OrdinalIgnoreCase)) return "Cleanroom";
        if (probe.Contains("liteloader", StringComparison.OrdinalIgnoreCase)) return "LiteLoader";
        if (probe.Contains("org.quiltmc.loader", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("quilt-loader", StringComparison.OrdinalIgnoreCase)) return "Quilt";
        if (probe.Contains("net.fabricmc.loader", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("fabric-loader", StringComparison.OrdinalIgnoreCase)) return "Fabric";
        if (probe.Contains("net.neoforged", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("neoforge-", StringComparison.OrdinalIgnoreCase)) return "NeoForge";
        if (probe.Contains("optifine", StringComparison.OrdinalIgnoreCase)) return "OptiFine";
        if (probe.Contains("net.minecraftforge", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("minecraftforge", StringComparison.OrdinalIgnoreCase)) return "Forge";
        return null;
    }

    /// <summary>实例图标资源 URI：纯字符串运算，可以在任意线程计算，真正的解析交给 <see cref="InstanceSnapshot.Icon"/>。</summary>
    private static string IconUriFor(string loader) =>
        InstanceIcons.ForLoader(loader, string.Empty, "release");
}
