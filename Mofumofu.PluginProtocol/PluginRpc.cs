using System.Text.Json;
using Mofumofu.ExtensionAPI.Data;
using Mofumofu.ExtensionAPI.Tools;
using Mofumofu.ExtensionAPI.UI;

namespace Mofumofu.PluginProtocol;

/// <summary>插件工作进程 → 宿主 的请求方法名。</summary>
public static class PluginHostApi
{
    public const string Log = "log";
    public const string IconHas = "icon.has";
    public const string IconKinds = "icon.kinds";
    public const string PopupToast = "popup.toast";
    public const string PopupDialog = "popup.dialog";
    public const string PageContentAdd = "pageContent.add";
    public const string PageRegister = "page.register";
    public const string CreatorToolRegister = "creatorTool.register";
    public const string WidgetAdd = "widget.add";
    public const string WidgetAddResponsive = "widget.addResponsive";
    public const string WidgetTitleEdit = "widget.titleEdit";
    public const string WidgetEdit = "widget.edit";
    public const string WallpaperTakeover = "wallpaper.takeover";
    public const string StyleEditXaml = "style.editXaml";
    public const string StyleEditPath = "style.editPath";
    public const string TaskbarAddWidget = "taskbar.addWidget";
    public const string TaskbarNavigateTo = "taskbar.navigateTo";
    public const string SystemTrayAddMenuItem = "systemTray.addMenuItem";
    public const string SystemTrayNotify = "systemTray.notify";
    public const string Dispose = "dispose";
    public const string ThemeGet = "theme.get";
    public const string ThemeSubscribe = "theme.subscribe";
    public const string GameGetInstances = "game.getInstances";
    public const string GameGetSelectedInstance = "game.getSelectedInstance";
    public const string GameLaunchSelected = "game.launchSelected";
    public const string GameIsRunning = "game.isRunning";
    public const string GameSubscribe = "game.subscribe";
    public const string InstanceGetMods = "instance.getMods";
    public const string InstanceSetModEnabled = "instance.setModEnabled";
    public const string InstanceDeleteMod = "instance.deleteMod";
    public const string DownloadGetVersions = "download.getVersions";
    public const string DownloadGetLoaderVersions = "download.getLoaderVersions";
    public const string DownloadInstance = "download.instance";
    public const string ResourceSearch = "resource.search";
    public const string ResourceGetFiles = "resource.getFiles";
    public const string ResourceDownload = "resource.download";
    public const string ResourceDownloadCurseForge = "resource.downloadCurseForge";
    public const string JavaSupportedVersions = "java.supportedVersions";
    public const string JavaGetAvailable = "java.getAvailable";
    public const string JavaInstall = "java.install";
    public const string JavaGetInstalled = "java.getInstalled";
    public const string TaskGet = "task.get";
    public const string TaskCancel = "task.cancel";
    public const string TaskSetPaused = "task.setPaused";
    public const string ConfigAdd = "config.add";
    public const string ConfigRemove = "config.remove";
    public const string ConfigGet = "config.get";
    public const string LogWriteAdd = "logWrite.add";
    public const string MemoryRemaining = "memory.remaining";
    public const string ServerStatusGet = "serverStatus.get";
    public const string SandboxId = "sandbox.id";
    public const string SandboxDataDirectory = "sandbox.dataDirectory";
    public const string SandboxResolvePath = "sandbox.resolvePath";
    public const string SandboxContains = "sandbox.contains";
    public const string SandboxGetSecret = "sandbox.getSecret";
    public const string SandboxSetSecret = "sandbox.setSecret";
    public const string SandboxRemoveSecret = "sandbox.removeSecret";
    public const string HostInfo = "host.info";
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

    /// <summary>宿主 → 插件：下载完成钩子。</summary>
    public const string DownloadCompleted = "hook.downloadCompleted";

    /// <summary>宿主 → 插件：下载失败钩子。</summary>
    public const string DownloadFailed = "hook.downloadFailed";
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

public sealed class RpcPageContentAddArgs
{
    public string PageId { get; set; } = string.Empty;
    public PageSlot Slot { get; set; }
    public int Order { get; set; }
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcPageRegisterArgs
{
    public string PageName { get; set; } = string.Empty;
    public UiNode? Icon { get; set; }
    public bool IsTool { get; set; }
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcCreatorToolRegisterArgs
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string IconKind { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcWidgetAddArgs
{
    public string Id { get; set; } = string.Empty;
    public UiNode Widget { get; set; } = new();
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcWidgetAddResponsiveArgs
{
    public string Id { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcWidgetTitleEditArgs
{
    public string Id { get; set; } = string.Empty;
    public string NewTitle { get; set; } = string.Empty;
}

public sealed class RpcWidgetEditArgs
{
    public string Id { get; set; } = string.Empty;
    public UiNode Widget { get; set; } = new();
}

public sealed class RpcWallpaperTakeoverArgs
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

public sealed class RpcTaskbarAddArgs
{
    public string Id { get; set; } = string.Empty;
    public UiNode Icon { get; set; } = new();
    public string CallbackId { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcNavigateArgs { public string PageId { get; set; } = string.Empty; }

public sealed class RpcMenuItemArgs
{
    public string Label { get; set; } = string.Empty;
    public string CallbackId { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public sealed class RpcNotificationArgs
{
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class RpcHandleArgs { public string Handle { get; set; } = string.Empty; }

public sealed class RpcThemeState
{
    public string AccentColorHex { get; set; } = "#2F88FF";
    public string ThemeMode { get; set; } = "dark";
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

public sealed class RpcInstanceDownloadArgs
{
    public InstanceDownloadRequest Request { get; set; } = new(string.Empty);
    public string? ProgressId { get; set; }
}

public sealed class RpcResourceSearchArgs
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

public sealed class RpcResourceDownloadArgs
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
    public bool LaunchAction { get; set; }
    public bool DownloadAction { get; set; }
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

public sealed class RpcGameStoppedArgs { public GameSessionData Session { get; set; } = null!; }

public sealed class RpcGameCrashedArgs { public string CrashedLog { get; set; } = string.Empty; }

public sealed class RpcDownloadHookArgs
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
