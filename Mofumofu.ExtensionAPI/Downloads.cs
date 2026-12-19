namespace Mofumofu.ExtensionAPI;

/// <summary>
/// 下载域：实例安装、Modrinth / CurseForge 资源、Java 运行时与下载任务。
/// 权限：只读查询与下载任务完成通知需要 <see cref="PluginPermissionZones.NetworkReadonly"/>，
/// 安装 / 取消 / 暂停需要 <see cref="PluginPermissionZones.Network"/>。
/// </summary>
public interface IDownloads
{
    /// <summary>官方 Minecraft 版本清单（原版）。</summary>
    Task<IReadOnlyList<DownloadableVersionInfo>> GetVersionsAsync(CancellationToken cancellationToken = default);

    /// <summary>某个游戏版本可用的加载器版本（Fabric / Forge / NeoForge / Quilt）。</summary>
    Task<IReadOnlyList<LoaderVersionInfo>> GetLoaderVersionsAsync(ModLoaderType loader, string gameVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 安装一个实例（原版或带加载器；带加载器时自动补装原版依赖），安装完成后才返回。
    /// request.LoaderVersion 传 null 表示自动选择最新稳定版。
    /// </summary>
    Task<InstanceInfo> InstallInstanceAsync(InstanceInstallRequest request,
        IProgress<InstanceInstallProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>搜索 / 浏览资源；query 为空表示热门浏览。只读，不安装。</summary>
    Task<IReadOnlyList<ResourceProject>> SearchResourcesAsync(string query, ResourceKind kind,
        string? gameVersion = null, string? loader = null, int limit = 20, int offset = 0,
        CancellationToken cancellationToken = default);

    /// <summary>列出某个项目在指定游戏版本 / 加载器下的可下载版本。</summary>
    Task<IReadOnlyList<ResourceFileInfo>> GetResourceFilesAsync(string projectId,
        string? gameVersion = null, string? loader = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// 下载并装入实例（mods / shaderpacks / resourcepacks 按种类自动选目录；mod 自动补依赖）。
    /// 进度中的 Completed / Total 是文件计数。
    /// </summary>
    Task<ResourceDownloadResult> DownloadResourceAsync(string versionId, ResourceKind kind, string instanceId,
        string? gameVersion = null, string? loader = null, bool includeDependencies = true,
        IProgress<ResourceDownloadProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// 按玩家明确给出的 modId / fileId 从 CurseForge 安装单个模组到实例 mods/。
    /// 只读插件自己沙箱里的密钥 curseforgeApiKey（IPluginSandbox.SetSecret），
    /// 读不到启动器的全局密钥；不提供搜索 / 浏览 / 推荐。
    /// </summary>
    Task<ResourceDownloadResult> DownloadCurseForgeModAsync(int modId, int fileId, string instanceId,
        IProgress<ResourceDownloadProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>宿主支持的 Java 主版本（如 8 / 11 / 17 / 21 / 25）。</summary>
    IReadOnlyList<int> SupportedJavaMajors { get; }

    /// <summary>Mojang 官方 Java 运行时清单。</summary>
    Task<IReadOnlyList<JavaRuntimeChoice>> GetJavaRuntimesAsync(CancellationToken cancellationToken = default);

    /// <summary>按主版本把 Java 装到游戏目录 runtime/；已存在自动跳过；清单没有该主版本返回 null。</summary>
    Task<InstalledJavaInfo?> InstallJavaAsync(int majorVersion,
        IProgress<JavaInstallProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>本机检测到的全部 Java（环境变量 / 常见目录 / 游戏目录 runtime/）。需要 readonly 权限。</summary>
    Task<IReadOnlyList<InstalledJavaInfo>> GetInstalledJavaAsync(CancellationToken cancellationToken = default);

    /// <summary>按 4 位编号查询下载任务快照；不存在返回 null。</summary>
    Task<DownloadTask?> GetTaskAsync(int taskNumber, CancellationToken cancellationToken = default);

    /// <summary>按编号取消一个下载任务（含清理已下载文件）；失败 / 不存在返回 false。</summary>
    Task<bool> CancelTaskAsync(int taskNumber);

    /// <summary>按编号暂停或恢复一个下载任务；失败 / 不存在返回 false。</summary>
    Task<bool> SetTaskPausedAsync(int taskNumber, bool paused);

    /// <summary>下载任务完成时通知（编号、标题）；需要 networkReadonly 权限。</summary>
    event Action<int, string> TaskCompleted;

    /// <summary>下载任务失败时通知（编号、标题、原因）；需要 networkReadonly 权限。</summary>
    event Action<int, string, string> TaskFailed;
}

/// <summary>资源下载进度：已完成 / 总数是文件计数。</summary>
public readonly record struct ResourceDownloadProgress(int Completed, int Total, string Detail);

/// <summary>Java 运行时安装进度。</summary>
public readonly record struct JavaInstallProgress(string Phase, long CompletedBytes, long TotalBytes);
