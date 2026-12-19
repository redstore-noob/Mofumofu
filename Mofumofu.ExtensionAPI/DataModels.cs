namespace Mofumofu.ExtensionAPI;

/// <summary>插件内容可以插到页面的哪一层边缘；页面本体始终在中间。</summary>
public enum PageSlot
{
    /// <summary>顶部，占布局高度。</summary>
    Banner = 0,

    /// <summary>底部，占布局高度。</summary>
    Footer = 1,

    /// <summary>悬浮层，不占布局高度。</summary>
    Overlay = 2,
}

/// <summary>实例使用的模组加载器类型；原版（无加载器）用 null 表示。</summary>
public enum ModLoaderType
{
    /// <summary>显式固定序号，禁止依赖隐式序号，新增成员只能追加在末尾。</summary>
    NeoForge = 0,

    Fabric = 1,

    Quilt = 2,

    Forge = 3,
}

/// <summary>可下载资源的种类。</summary>
public enum ResourceKind
{
    /// <summary>装进实例 mods/ 目录，支持依赖自动补齐。</summary>
    Mod = 0,

    Shader = 1,

    ResourcePack = 2,
}

/// <summary>下载任务状态。</summary>
public enum DownloadTaskState
{
    Downloading = 0,
    Paused = 1,
    Done = 2,
    Cancelled = 3,
    Failed = 4,
}

/// <summary>一个实例的摘要。</summary>
public sealed record InstanceInfo(
    string Id,
    string Name,
    string GameVersion,
    string Loader,
    DateTime? LastPlayed,
    TimeSpan TotalPlaytime,
    int ModCount,
    int WorldCount,
    int MemoryMb);

/// <summary>官方清单中的一个可下载版本。</summary>
public sealed record DownloadableVersionInfo(
    string VersionId,
    string Type,
    DateTime ReleaseTime);

/// <summary>一次实例安装请求。</summary>
public sealed record InstanceInstallRequest(
    string VersionId,
    ModLoaderType? Loader = null,
    string? LoaderVersion = null,
    string? DisplayName = null);

/// <summary>实例安装进度；Percent 为按字节计算的百分比（0–100）。</summary>
public sealed record InstanceInstallProgress(
    string Phase,
    long CompletedBytes,
    long TotalBytes,
    long BytesPerSecond,
    int FilesDone,
    int FilesTotal)
{
    public double Percent => TotalBytes > 0 ? Math.Clamp((double)CompletedBytes / TotalBytes * 100d, 0, 100) : 0;
}

/// <summary>某个游戏版本可用的加载器版本；<c>LoaderVersion</c> 可回传给 <see cref="IDownloads.InstallInstanceAsync"/>。</summary>
public sealed record LoaderVersionInfo(
    ModLoaderType Loader,
    string GameVersion,
    string LoaderVersion,
    bool IsStable);

/// <summary>资源搜索结果里的一条项目。</summary>
public sealed record ResourceProject(
    string ProjectId,
    string Title,
    string Description,
    string Author,
    long Downloads,
    string? IconUrl);

/// <summary>某个项目在指定游戏版本 / 加载器下的一个可下载版本。</summary>
public sealed record ResourceFileInfo(
    string VersionId,
    string VersionNumber,
    string FileName,
    long SizeBytes);

/// <summary>资源下载的结果：目标目录与装入的文件列表。</summary>
public sealed record ResourceDownloadResult(
    string TargetDirectory,
    IReadOnlyList<string> InstalledFiles);

/// <summary>Mojang 官方运行时清单里的一条。</summary>
public sealed record JavaRuntimeChoice(
    string Component,
    string VersionName,
    int? MajorVersion,
    DateTimeOffset Released);

/// <summary>一个已安装 / 刚装好的 Java 运行时。</summary>
public sealed record InstalledJavaInfo(
    string JavaPath,
    string HomePath,
    string Component,
    int? MajorVersion);

/// <summary>实例 mods/ 目录里的一个模组文件；FileName 是启用态名字（如 "sodium.jar"）。</summary>
public sealed record ModFileInfo(
    string FileName,
    bool Enabled,
    long SizeBytes);

/// <summary>一次游戏会话的数据；PlayDuration 是本次会话时长，手动停止时 ExitCode 为 -1。</summary>
public sealed record GameSession(
    string InstanceId,
    string InstanceName,
    string GameVersion,
    DateTime StartedAt,
    TimeSpan PlayDuration,
    int ExitCode,
    bool Crashed,
    string? CrashLog);

/// <summary>一个下载任务的快照；用 <see cref="Number"/>（4 位数字编号）在 <see cref="IDownloads"/> 里定位任务。</summary>
public sealed record DownloadTask(
    int Number,
    string Title,
    DownloadTaskState State,
    double Percent,
    string SpeedText,
    string SizeText,
    bool CanPause);

/// <summary>服务器状态；<see cref="Icon"/> 是宿主生成的图片节点，服务器无图标时为占位节点，永不为 null。</summary>
public sealed record ServerStatus(
    string Motd,
    UiNode Icon,
    int OnlinePlayers,
    int MaxPlayers,
    int HighestVersion,
    int LowestVersion);
