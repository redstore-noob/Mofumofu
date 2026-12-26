using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using MofuCore.ServerList;

namespace Mofumofu.Launcher.Services;

/// <summary>当前 <c>servers.dat</c> 的状态；界面据此区分「正常」「文件损坏」「I/O 失败」「被外部修改」。</summary>
public enum ServerListErrorKind
{
    None = 0,
    /// <summary>文件存在但不是合法 NBT / 缺少 servers 列表 / 条目损坏；原文件未被改写。</summary>
    MalformedFile,
    /// <summary>读取或写入失败（权限、磁盘、IO 异常等）；内部保留原始异常消息。</summary>
    IoError,
    /// <summary>加载后文件被其它程序（通常是游戏）修改/创建/删除，已拒绝覆盖写入；重新加载后可恢复。</summary>
    ModifiedExternally,
    /// <summary>未选择实例或实例 ID 非法，服务没有绑定任何文件。</summary>
    NoInstance,
}

public enum ServerListOperationStatus
{
    Ok = 0,
    ValidationFailed,
    /// <summary>没有可用的列表（未选择实例，或 servers.dat 加载失败）；操作没有触碰磁盘。</summary>
    LoadFailed,
    /// <summary>写盘失败（含被外部修改导致的拒绝覆盖）；核心已回滚内存状态，磁盘文件未被本服务覆盖。</summary>
    SaveFailed,
    EntryNotFound,
}

/// <summary>一次增删改/刷新操作的结果。<see cref="Detail"/> 是底层异常原文（诊断用），界面文案由错误码翻译。</summary>
public sealed record ServerListOperationResult(
    bool Success,
    ServerListOperationStatus Status,
    ServerListInputError InputError = ServerListInputError.None,
    string? Detail = null)
{
    public static ServerListOperationResult Ok { get; } = new(true, ServerListOperationStatus.Ok);

    public static ServerListOperationResult Invalid(ServerListInputError error) =>
        new(false, ServerListOperationStatus.ValidationFailed, error);

    public static ServerListOperationResult Failed(ServerListOperationStatus status, string? detail = null) =>
        new(false, status, ServerListInputError.None, detail);
}

/// <summary><c>servers.dat</c> 里一个条目的只读快照。未知字段、隐藏标记与原始图标 Base64 之外的 NBT 由核心保留。</summary>
public sealed record ServerListEntry(
    int Index,
    string Name,
    string Address,
    bool Hidden,
    ServerPackPolicy PackPolicy,
    byte[]? IconPng)
{
    public bool HasIcon => IconPng is { Length: > 0 };

    /// <summary>原名称为空时退回地址，列表行不会出现空白标题。</summary>
    public string EffectiveName => string.IsNullOrWhiteSpace(Name) ? Address : Name;
}

/// <summary>
/// 当前（或指定）实例的 <c>servers.dat</c> 列表服务，包装 <see cref="ServerListFile"/> 并补齐界面需要的容错：
/// <list type="bullet">
/// <item>路径解析与实例 ID 防逃逸：隔离开启时是 <c>versions/&lt;id&gt;/servers.dat</c>，关闭时是游戏根目录的 <c>servers.dat</c>；</item>
/// <item>文件不存在 = 空列表（首次添加才创建文件）；文件损坏 = 暴露 <see cref="ServerListErrorKind.MalformedFile"/>，条目为空，拒绝一切写入，原文件保持原样；</item>
/// <item>增删改直接委托核心（原子写回 + 外部修改检测 + 失败回滚），成功后刷新快照；</item>
/// <item>输入校验只返回错误码，不依赖 UI / 本地化；所有方法可在无头测试里直接调用。</item>
/// </list>
/// </summary>
public sealed class InstanceServerListService
{
    private IReadOnlyList<ServerListEntry> _entries = Array.Empty<ServerListEntry>();
    private ServerListFile? _file;

    /// <summary>直接绑定某个 <c>servers.dat</c> 路径（测试或高级调用方）。构造时立即加载。</summary>
    public InstanceServerListService(string serversDatPath)
        : this(serversDatPath, null, null)
    {
    }

    private InstanceServerListService(string serversDatPath, string? instanceId, string? gameDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serversDatPath);
        FilePath = Path.GetFullPath(serversDatPath);
        InstanceId = instanceId;
        GameDirectory = gameDirectory;
        Refresh();
    }

    /// <summary>为指定实例构造服务；路径规则见 <see cref="ResolveServersDatPath"/>。</summary>
    public static InstanceServerListService ForInstance(string gameDirectory, string instanceId, bool isolated = true)
    {
        string path = ResolveServersDatPath(gameDirectory, instanceId, isolated);
        string id = (instanceId ?? string.Empty).Trim();
        return new InstanceServerListService(path, id, Path.GetFullPath((gameDirectory ?? string.Empty).Trim()));
    }

    /// <summary>绝对路径形式的 <c>servers.dat</c>。</summary>
    public string FilePath { get; }

    public string? InstanceId { get; }

    public string? GameDirectory { get; }

    /// <summary>当前条目快照（按文件顺序）；每次刷新/增删改后整体替换，旧快照仍可安全读取。</summary>
    public IReadOnlyList<ServerListEntry> Entries => _entries;

    public ServerListErrorKind ErrorKind { get; private set; }

    /// <summary>底层异常原文（可能为空）；不用于直接展示给用户的主文案。</summary>
    public string? ErrorDetail { get; private set; }

    public bool HasError => ErrorKind != ServerListErrorKind.None;

    /// <summary>当前能否对列表进行增删改：只有成功加载（含文件尚不存在）且没有未解决的错误时为 true。</summary>
    public bool CanEdit => _file is not null && ErrorKind == ServerListErrorKind.None;

    /// <summary>文件当前是否真实存在于磁盘（加载/保存后更新）。</summary>
    public bool FileExists
    {
        get
        {
            try
            {
                return _file is not null ? _file.Exists : File.Exists(FilePath);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 解析实例的 <c>servers.dat</c> 路径。无论是否隔离都先校验实例 ID：
    /// 空、<c>.</c>/<c>..</c>、包含目录分隔符/盘符/控制字符/非法文件名字符的 ID 一律抛 <see cref="ArgumentException"/>，
    /// 并用完整路径前缀再次确认结果没有逃出 <c>versions</c> 目录。
    /// </summary>
    public static string ResolveServersDatPath(string gameDirectory, string instanceId, bool isolated = true)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            throw new ArgumentException("游戏目录不能为空", nameof(gameDirectory));
        }

        string root = Path.GetFullPath(gameDirectory.Trim());
        string id = ValidateInstanceId(instanceId);
        if (!isolated)
        {
            // 共享根目录的 servers.dat 与实例无关，但非法 ID 仍然直接拒绝，调用方不能靠关闭隔离绕过校验。
            return Path.Combine(root, "servers.dat");
        }

        string versionsRoot = Path.Combine(root, "versions");
        string versionsRootFull = Path.GetFullPath(versionsRoot);
        string instanceDirectory = Path.GetFullPath(Path.Combine(versionsRootFull, id));
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string prefix = versionsRootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar;
        string leaf = Path.GetFileName(instanceDirectory);
        string? parent = Path.GetDirectoryName(instanceDirectory);

        if (!instanceDirectory.StartsWith(prefix, comparison)
            || !string.Equals(leaf, id, comparison)
            || !string.Equals(parent?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                versionsRootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), comparison))
        {
            throw new ArgumentException("实例 ID 不能逃出 versions 目录：" + instanceId, nameof(instanceId));
        }

        return Path.Combine(instanceDirectory, "servers.dat");
    }

    private static string ValidateInstanceId(string? instanceId)
    {
        string id = (instanceId ?? string.Empty).Trim();
        if (id.Length == 0)
        {
            throw new ArgumentException("实例 ID 不能为空", nameof(instanceId));
        }

        if (id is "." or "..")
        {
            throw new ArgumentException("实例 ID 不能是 . 或 ..", nameof(instanceId));
        }

        if (id.IndexOfAny(['/', '\\']) >= 0 || Path.IsPathRooted(id) || id.Contains(':'))
        {
            throw new ArgumentException("实例 ID 不能包含目录分隔符、盘符或路径根：" + instanceId, nameof(instanceId));
        }

        if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("实例 ID 含有非法文件名字符：" + instanceId, nameof(instanceId));
        }

        foreach (char c in id)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException("实例 ID 不能包含控制字符", nameof(instanceId));
            }
        }

        return id;
    }

    /// <summary>
    /// 重新从磁盘加载。文件不存在 → 空列表且不创建文件；文件损坏/读取失败 → 记录错误、丢弃内存列表、绝不改写原文件；
    /// 之后文件被修好或游戏改写后再次刷新即可恢复（并清掉冲突错误）。
    /// </summary>
    public ServerListOperationResult Refresh()
    {
        try
        {
            ServerListFile file = ServerListFile.Load(FilePath);
            _file = file;
            ClearError();
            Snapshot(file);
            return ServerListOperationResult.Ok;
        }
        catch (ServerListFormatException ex)
        {
            ResetToError(ServerListErrorKind.MalformedFile, ex.Message);
            return ServerListOperationResult.Failed(ServerListOperationStatus.LoadFailed, ex.Message);
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            ResetToError(ServerListErrorKind.IoError, ex.Message);
            return ServerListOperationResult.Failed(ServerListOperationStatus.LoadFailed, ex.Message);
        }
    }

    /// <summary>在列表末尾添加服务器并立即写入 <c>servers.dat</c>；输入非法时返回校验错误且不触碰磁盘。</summary>
    public ServerListOperationResult Add(string? name, string? address, ServerPackPolicy packPolicy = ServerPackPolicy.Prompt)
    {
        if (!ServerListValidation.TryNormalizeName(name, out string normalizedName, out ServerListInputError nameError))
        {
            return ServerListOperationResult.Invalid(nameError);
        }

        if (!ServerListValidation.TryNormalizeAddress(address, out string normalizedAddress, out ServerListInputError addressError))
        {
            return ServerListOperationResult.Invalid(addressError);
        }

        if (_file is null)
        {
            return Unavailable();
        }

        try
        {
            _file.Add(MinecraftServer.Create(normalizedName, normalizedAddress, packPolicy));
            ClearError();
            Snapshot(_file);
            return ServerListOperationResult.Ok;
        }
        catch (Exception ex) when (IsSaveFailure(ex))
        {
            return FailSave(ex);
        }
    }

    /// <summary>
    /// 编辑第 <paramref name="index"/> 个条目的名称、地址与资源包策略并立即写盘。
    /// <paramref name="hidden"/> 为 null 时保留原隐藏标记；图标与未知 NBT 字段始终保留。
    /// </summary>
    public ServerListOperationResult Edit(
        int index,
        string? name,
        string? address,
        ServerPackPolicy packPolicy = ServerPackPolicy.Prompt,
        bool? hidden = null)
    {
        if (!ServerListValidation.TryNormalizeName(name, out string normalizedName, out ServerListInputError nameError))
        {
            return ServerListOperationResult.Invalid(nameError);
        }

        if (!ServerListValidation.TryNormalizeAddress(address, out string normalizedAddress, out ServerListInputError addressError))
        {
            return ServerListOperationResult.Invalid(addressError);
        }

        if (_file is null)
        {
            return Unavailable();
        }

        ServerListFile.ServerEntry? entry = EntryAt(_file, index);
        if (entry is null)
        {
            return ServerListOperationResult.Failed(ServerListOperationStatus.EntryNotFound);
        }

        try
        {
            entry.Modify(server =>
            {
                MinecraftServer updated = server
                    .WithName(normalizedName)
                    .WithAddress(normalizedAddress)
                    .WithPackPolicy(packPolicy);
                return hidden is { } value ? updated.WithHidden(value) : updated;
            });
            ClearError();
            Snapshot(_file);
            return ServerListOperationResult.Ok;
        }
        catch (InvalidOperationException ex)
        {
            // 条目在两次调用之间被删除（例如外部刷新）——内存状态未受影响。
            Snapshot(_file);
            return ServerListOperationResult.Failed(ServerListOperationStatus.EntryNotFound, ex.Message);
        }
        catch (Exception ex) when (IsSaveFailure(ex))
        {
            return FailSave(ex);
        }
    }

    /// <summary>删除第 <paramref name="index"/> 个条目并立即写盘；写盘失败时核心会把条目恢复到原位置。</summary>
    public ServerListOperationResult Delete(int index)
    {
        if (_file is null)
        {
            return Unavailable();
        }

        ServerListFile.ServerEntry? entry = EntryAt(_file, index);
        if (entry is null)
        {
            return ServerListOperationResult.Failed(ServerListOperationStatus.EntryNotFound);
        }

        try
        {
            entry.Delete();
            ClearError();
            Snapshot(_file);
            return ServerListOperationResult.Ok;
        }
        catch (InvalidOperationException ex)
        {
            Snapshot(_file);
            return ServerListOperationResult.Failed(ServerListOperationStatus.EntryNotFound, ex.Message);
        }
        catch (Exception ex) when (IsSaveFailure(ex))
        {
            return FailSave(ex);
        }
    }

    private static ServerListFile.ServerEntry? EntryAt(ServerListFile file, int index)
    {
        IReadOnlyList<ServerListFile.ServerEntry> entries = file.Entries;
        return index >= 0 && index < entries.Count ? entries[index] : null;
    }

    private ServerListOperationResult Unavailable()
    {
        return ServerListOperationResult.Failed(
            ServerListOperationStatus.LoadFailed,
            ErrorDetail ?? "servers.dat 未加载");
    }

    private ServerListOperationResult FailSave(Exception ex)
    {
        ServerListErrorKind kind = ex is ServerListModifiedException
            ? ServerListErrorKind.ModifiedExternally
            : ServerListErrorKind.IoError;
        ErrorKind = kind;
        ErrorDetail = ex.Message;
        // 核心失败时已回滚内存状态；按回滚后的条目重建快照，界面不会显示未落盘的内容。
        if (_file is not null)
        {
            Snapshot(_file);
        }

        return ServerListOperationResult.Failed(ServerListOperationStatus.SaveFailed, ex.Message);
    }

    private void ResetToError(ServerListErrorKind kind, string detail)
    {
        _file = null;
        _entries = Array.Empty<ServerListEntry>();
        ErrorKind = kind;
        ErrorDetail = detail;
    }

    private void ClearError()
    {
        ErrorKind = ServerListErrorKind.None;
        ErrorDetail = null;
    }

    private void Snapshot(ServerListFile file)
    {
        IReadOnlyList<ServerListFile.ServerEntry> source = file.Entries;
        var list = new List<ServerListEntry>(source.Count);
        for (int i = 0; i < source.Count; i++)
        {
            MinecraftServer server = source[i].Server;
            list.Add(new ServerListEntry(
                i,
                server.Name ?? string.Empty,
                server.Address ?? string.Empty,
                server.Hidden,
                server.PackPolicy,
                TryDecodeIcon(server.Icon)));
        }

        _entries = list;
    }

    private static byte[]? TryDecodeIcon(string? iconBase64)
    {
        if (string.IsNullOrWhiteSpace(iconBase64))
        {
            return null;
        }

        try
        {
            byte[] bytes = Convert.FromBase64String(iconBase64.Trim());
            return bytes.Length > 0 ? bytes : null;
        }
        catch (FormatException)
        {
            // 图标只是装饰：坏 Base64 或非 PNG 字节不应让整份列表加载失败；界面退回默认图标。
            return null;
        }
    }

    private static bool IsIoFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException or ArgumentException;

    private static bool IsSaveFailure(Exception ex) =>
        ex is ServerListModifiedException or IOException or UnauthorizedAccessException or NotSupportedException or SecurityException;
}
