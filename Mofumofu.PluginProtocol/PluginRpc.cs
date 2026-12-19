using System.Text.Json;
using Mofumofu.ExtensionAPI;

namespace Mofumofu.PluginProtocol;

/// <summary>插件工作进程 → 宿主 的请求方法名（API 1.0）。</summary>
public static class PluginHostApi
{
    public const string Log = "log";
    public const string IconHas = "icons.has";
    public const string IconKinds = "icons.kinds";

    public const string PopupToast = "popup.toast";
    public const string PopupDialog = "popup.dialog";

    public const string PagesInject = "pages.inject";
    public const string PagesRegister = "pages.register";
    public const string PagesRegisterTool = "pages.registerTool";

    public const string WidgetsAdd = "widgets.add";
    public const string WidgetsAddResponsive = "widgets.addResponsive";
    public const string WidgetsEdit = "widgets.edit";
    public const string WidgetsSetTitle = "widgets.setTitle";

    public const string TaskbarAdd = "taskbar.add";
    public const string TaskbarNavigateTo = "taskbar.navigateTo";
    public const string TrayAddMenuItem = "tray.addMenuItem";
    public const string TrayNotify = "tray.notify";
    public const string WallpaperTakeOver = "wallpaper.takeOver";
    public const string StylesAddXaml = "styles.addXaml";
    public const string StylesAddFile = "styles.addFile";

    public const string Dispose = "dispose";

    public const string ThemeGet = "theme.get";
    public const string ThemeSubscribe = "theme.subscribe";

    public const string GameGetInstances = "game.getInstances";
    public const string GameGetSelectedInstance = "game.getSelectedInstance";
    public const string GameLaunchSelected = "game.launchSelected";
    public const string GameIsRunning = "game.isRunning";
    public const string GameSubscribe = "game.subscribe";

    public const string InstancesGetMods = "instances.getMods";
    public const string InstancesSetModEnabled = "instances.setModEnabled";
    public const string InstancesDeleteMod = "instances.deleteMod";

    public const string DownloadsGetVersions = "downloads.getVersions";
    public const string DownloadsGetLoaderVersions = "downloads.getLoaderVersions";
    public const string DownloadsInstallInstance = "downloads.installInstance";
    public const string DownloadsSearchResources = "downloads.searchResources";
    public const string DownloadsGetResourceFiles = "downloads.getResourceFiles";
    public const string DownloadsDownloadResource = "downloads.downloadResource";
    public const string DownloadsDownloadCurseForgeMod = "downloads.downloadCurseForgeMod";
    public const string DownloadsSupportedJavaMajors = "downloads.supportedJavaMajors";
    public const string DownloadsGetJavaRuntimes = "downloads.getJavaRuntimes";
    public const string DownloadsInstallJava = "downloads.installJava";
    public const string DownloadsGetInstalledJava = "downloads.getInstalledJava";
    public const string TasksGet = "tasks.get";
    public const string TasksCancel = "tasks.cancel";
    public const string TasksSetPaused = "tasks.setPaused";
    public const string TasksSubscribe = "tasks.subscribe";

    public const string ConfigGet = "config.get";
    public const string ConfigSet = "config.set";
    public const string ConfigRemove = "config.remove";

    public const string SandboxResolvePath = "sandbox.resolvePath";
    public const string SandboxContains = "sandbox.contains";
    public const string SandboxGetSecret = "sandbox.getSecret";
    public const string SandboxSetSecret = "sandbox.setSecret";
    public const string SandboxRemoveSecret = "sandbox.removeSecret";

    public const string HostInfo = "host.info";
    public const string HostServerStatus = "host.serverStatus";
}

/// <summary>宿主 → 插件工作进程 的请求方法名。</summary>
public static class PluginWorkerApi
{
    public const string Init = "plugin.init";
    public const string UiBuild = "ui.build";
    public const string LaunchHook = "hook.launching";
}

/// <summary>双向通知的方法名。</summary>
public static class PluginNotify
{
    /// <summary>宿主 → 插件：调用一个已登记的回调（按钮点击 / 输入 / 开关）。</summary>
    public const string Callback = "callback.invoke";

    /// <summary>宿主 → 插件：上报某个调用（按 progressId 关联）的进度值。</summary>
    public const string Progress = "progress";

    /// <summary>宿主 → 插件：主题变化。</summary>
    public const string ThemeChanged = "theme.changed";

    /// <summary>宿主 → 插件：游戏已启动。</summary>
    public const string GameLaunched = "game.launched";

    /// <summary>宿主 → 插件：游戏已退出。</summary>
    public const string GameExited = "game.exited";

    /// <summary>宿主 → 插件：启动钩子 - 游戏崩溃。</summary>
    public const string GameCrashed = "hook.gameCrashed";

    /// <summary>宿主 → 插件：启动钩子 - 游戏正常结束。</summary>
    public const string GameStopped = "hook.gameStopped";

    /// <summary>宿主 → 插件：下载任务完成。</summary>
    public const string TaskCompleted = "downloads.taskCompleted";

    /// <summary>宿主 → 插件：下载任务失败。</summary>
    public const string TaskFailed = "downloads.taskFailed";
}

// ---------------------------------------------------------------------------
// 参数 / 结果 DTO
// ---------------------------------------------------------------------------

public sealed class RpcLogArgs { public string Message { get; set; } = string.Empty; }
public sealed class RpcKindArgs { public string Kind { get; set; } = string.Empty; }
public sealed class RpcToastArgs { public string Message { get; set; } = string.Empty; }

public sealed class RpcDialogArgs
{
    public string Title { get; set; } = string.Empty;
    public UiNode Content { get; set; } = new();
}

public sealed class RpcPagesInjectArgs
{
    public string PageId { get; set; } = string.Empty;
    public PageSlot Slot { get; set; }
    public int Order { get; set; }
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcPagesRegisterArgs
{
    public string Name { get; set; } = string.Empty;
    public UiNode? Icon { get; set; }
    public bool IsTool { get; set; }
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcPagesRegisterToolArgs
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string IconKind { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcWidgetsAddArgs
{
    public string Id { get; set; } = string.Empty;
    public UiNode Content { get; set; } = new();
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcWidgetsAddResponsiveArgs
{
    public string Id { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcWidgetsEditArgs
{
    public string Id { get; set; } = string.Empty;
    public UiNode Content { get; set; } = new();
}

public sealed class RpcWidgetsSetTitleArgs
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
}

public sealed class RpcTaskbarAddArgs
{
    public string Id { get; set; } = string.Empty;
    public UiNode Icon { get; set; } = new();
    public string CallbackId { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcNavigateArgs { public string PageId { get; set; } = string.Empty; }

public sealed class RpcTrayMenuItemArgs
{
    public string Label { get; set; } = string.Empty;
    public string CallbackId { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcTrayNotifyArgs
{
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class RpcWallpaperArgs
{
    public UiNode Content { get; set; } = new();
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcStyleXamlArgs
{
    public string Xaml { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcStylePathArgs
{
    public string Path { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcHandleArgs { public string Handle { get; set; } = string.Empty; }

public sealed class RpcThemeState
{
    public string AccentHex { get; set; } = "#2F88FF";
    public string Mode { get; set; } = "dark";
    public bool IsLight { get; set; }
}

public sealed class RpcGameExitedArgs { public int ExitCode { get; set; } }
public sealed class RpcInstanceArgs { public string InstanceId { get; set; } = string.Empty; }

public sealed class RpcModSetArgs
{
    public string InstanceId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public bool Enabled { get; set; }
}

public sealed class RpcModDeleteArgs
{
    public string InstanceId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
}

public sealed class RpcLoaderVersionsArgs
{
    public ModLoaderType Loader { get; set; }
    public string GameVersion { get; set; } = string.Empty;
}

public sealed class RpcInstallInstanceArgs
{
    public InstanceInstallRequest Request { get; set; } = new(string.Empty);
    public string? ProgressId { get; set; }
}

public sealed class RpcSearchResourcesArgs
{
    public string Query { get; set; } = string.Empty;
    public ResourceKind Kind { get; set; }
    public string? GameVersion { get; set; }
    public string? Loader { get; set; }
    public int Limit { get; set; }
    public int Offset { get; set; }
}

public sealed class RpcResourceFilesArgs
{
    public string ProjectId { get; set; } = string.Empty;
    public string? GameVersion { get; set; }
    public string? Loader { get; set; }
}

public sealed class RpcDownloadResourceArgs
{
    public string VersionId { get; set; } = string.Empty;
    public ResourceKind Kind { get; set; }
    public string InstanceId { get; set; } = string.Empty;
    public string? GameVersion { get; set; }
    public string? Loader { get; set; }
    public bool IncludeDependencies { get; set; }
    public string? ProgressId { get; set; }
}

public sealed class RpcCurseForgeArgs
{
    public int ModId { get; set; }
    public int FileId { get; set; }
    public string InstanceId { get; set; } = string.Empty;
    public string? ProgressId { get; set; }
}

public sealed class RpcJavaInstallArgs
{
    public int MajorVersion { get; set; }
    public string? ProgressId { get; set; }
}

public sealed class RpcTaskNumberArgs { public int TaskNumber { get; set; } }

public sealed class RpcTaskPauseArgs
{
    public int TaskNumber { get; set; }
    public bool Paused { get; set; }
}

public sealed class RpcConfigSetArgs
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public sealed class RpcConfigKeyArgs { public string Key { get; set; } = string.Empty; }
public sealed class RpcServerStatusArgs { public string ServerUrl { get; set; } = string.Empty; }
public sealed class RpcSandboxResolveArgs { public string RelativePath { get; set; } = string.Empty; }
public sealed class RpcSandboxContainsArgs { public string Path { get; set; } = string.Empty; }

public sealed class RpcSecretGetResult
{
    public bool Found { get; set; }
    public string Value { get; set; } = string.Empty;
}

public sealed class RpcSecretSetArgs
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public sealed class RpcSecretRemoveArgs { public string Name { get; set; } = string.Empty; }

public sealed class RpcHostInfoData
{
    public string LauncherVersion { get; set; } = string.Empty;
    public string PluginApiVersion { get; set; } = string.Empty;
    public int InstanceCount { get; set; }
    public int AccountCount { get; set; }
    public string ThemeName { get; set; } = string.Empty;
    public int RemainingMemoryMb { get; set; }
}

public sealed class RpcPluginInitArgs
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int ExtensionType { get; set; }
    public string[] Permissions { get; set; } = [];
    public string PluginDirectory { get; set; } = string.Empty;
    public string SandboxDirectory { get; set; } = string.Empty;
    public string ApiVersion { get; set; } = string.Empty;
}

public sealed class RpcPluginInitResult
{
    public bool Accepted { get; set; }
    public bool LaunchHook { get; set; }
    public string? ExtensionType { get; set; }
    public string? Error { get; set; }
}

public sealed class RpcUiBuildArgs
{
    public string Kind { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
    public int? Width { get; set; }
    public int? Height { get; set; }
    public int? Breakpoint { get; set; }
}

public sealed class RpcUiBuildResult
{
    public UiNode? Node { get; set; }
    public string? Error { get; set; }
}

public sealed class RpcLaunchHookArgs
{
    public string InstanceId { get; set; } = string.Empty;
    public string VersionId { get; set; } = string.Empty;
    public string GameDirectory { get; set; } = string.Empty;
    public string[] JvmArguments { get; set; } = [];
}

public sealed class RpcLaunchHookResult
{
    public bool Allow { get; set; } = true;
    public string? CancelReason { get; set; }
    public string[]? JvmArguments { get; set; }
    public string? Error { get; set; }
}

public sealed class RpcGameStoppedArgs { public GameSession Session { get; set; } = null!; }
public sealed class RpcGameCrashedArgs { public string CrashedLog { get; set; } = string.Empty; }

public sealed class RpcTaskHookArgs
{
    public int TaskNumber { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Reason { get; set; }
}

public sealed class RpcCallbackArgs
{
    public string Id { get; set; } = string.Empty;
    public string? Text { get; set; }
    public bool? Flag { get; set; }
}

public sealed class RpcProgressArgs
{
    public string ProgressId { get; set; } = string.Empty;
    public JsonElement Value { get; set; }
}
