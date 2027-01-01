using System;
using System.Collections.Generic;
using System.IO;
using MofuCore.Config;
using MofuCore.Launch;
using MofuCore.Log;
using MofuCore.Net;
using Mofumofu.Launcher.Services.Agent;
using YamlDotNet.Serialization;

namespace Mofumofu.Launcher;

public sealed class DesktopWidgetPage
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<DesktopWidgetPlacement> Widgets { get; set; } = new();
}

public sealed class DesktopWidgetPlacement
{
    public string Id { get; set; } = string.Empty;
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
}

public sealed class PluginStateEntry
{
    public string Id { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public Dictionary<string, bool> Permissions { get; set; } = new();

    public string ConsentDllHash { get; set; } = string.Empty;

    public List<string> ConsentPermissions { get; set; } = new();

    public string ConsentTime { get; set; } = string.Empty;
}

public sealed class PluginSourceCustomEntry
{
    public string Url { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string IconUrl { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

public sealed class LocalSettings
{
    private static string SettingsPath => Path.Combine(YamlRead.ConfigDirectory, "settings.yaml");

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithIndentedSequences()
        .Build();

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .IgnoreUnmatchedProperties()
        .Build();


    public string Theme { get; set; } = "dark";

    /// <summary>界面风格：neko（NekoUI，默认）/ oreui（Minecraft 官方风格，由 OreUI 类库提供）。</summary>
    public string UiStyle { get; set; } = "neko";

    public string Language { get; set; } = "zh-CN";
    public string SelectedInstanceId { get; set; } = string.Empty;
    public string SelectedAccountName { get; set; } = string.Empty;
    public string StartBarPlacement { get; set; } = "bottom";
    public bool StartBarAutoHide { get; set; }

    /// <summary>二合一模式：开始栏并入自绘标题栏，位置与自动隐藏不生效（关闭自绘标题栏时退回顶部独立栏）。</summary>
    public bool StartBarMerged { get; set; }

    /// <summary>开始栏样式：land（陆式，整条贴边）/ island（岛式，贴边悬浮的独立面板，长度随内容）。二合一下固定为陆式。</summary>
    public string StartBarStyle { get; set; } = "land";

    /// <summary>岛式铺满：开启后面板沿所在边铺满（保留间距与圆角）；关闭则长度随内容。</summary>
    public bool StartBarIslandFill { get; set; }

    /// <summary>开始菜单全屏：开启后点开始按钮改为铺满内容区的启动台（图标网格 + 搜索框），关闭则用卡片式菜单。</summary>
    public bool StartMenuFullscreen { get; set; }

    /// <summary>
    /// 全屏开始菜单（启动台）的背景遮罩，默认开启：毛玻璃可用时铺带模糊的玻璃底；
    /// 没有毛玻璃（面板毛玻璃关闭 / OreUI 风格 / 视频壁纸无法采样）时，深色主题罩黑色、浅色主题罩白色的半透明遮罩。
    /// 关闭后启动台直接透出背景，不铺任何底板。只影响全屏开始菜单，不影响卡片式开始菜单与页面。
    /// </summary>
    public bool StartMenuFullscreenMask { get; set; } = true;

    public bool PanelBlur { get; set; } = true;

    /// <summary>强调色控件在悬停 / 选中 / 开启时的辉光。</summary>
    public bool ControlGlow { get; set; } = true;

    public const int DefaultPanelOpacity = 100;

    /// <summary>面板不透明度的下限：再低面板就几乎看不见，正文会直接压在壁纸上。</summary>
    public const int MinPanelOpacity = 20;

    public const int DefaultBackgroundOpacity = 80;

    public int PanelOpacity { get; set; } = DefaultPanelOpacity;

    /// <summary>页面 / 侧栏 / 标签切换等 UI 过渡动画。</summary>
    public bool UiAnimations { get; set; } = true;

    /// <summary>NekoWindow 打开、关闭、最大化 / 还原的动画。</summary>
    public bool WindowAnimations { get; set; } = true;

    /// <summary>使用 NekoUI 自绘标题栏；关闭后使用系统原生窗口栏。</summary>
    public bool CustomWindowChrome { get; set; } = true;

    /// <summary>主窗口上次记住的宽度（与 Avalonia 的 Width 同为设备无关像素）；0 表示还没有记忆值，启动时按最小尺寸。</summary>
    public double WindowWidth { get; set; }

    /// <summary>主窗口上次记住的高度（与 Avalonia 的 Height 同为设备无关像素）；0 表示还没有记忆值，启动时按最小尺寸。</summary>
    public double WindowHeight { get; set; }

    /// <summary>关于页 5 连点版本号后解锁。CI 构建默认不显示调试入口。</summary>
    public bool DebugModeEnabled { get; set; }

    /// <summary>
    /// 性能策略档位：Beautiful（精美）/ Off（关闭）/ Dynamic（动态，游戏运行时关闭）。
    /// 旧配置没有这个键时按「精美」处理，外观与动画和以前完全一致。
    /// </summary>
    public string PerformanceProfile { get; set; } = "Beautiful";

    /// <summary>
    /// 「省内存渲染」：改用 CPU 软件渲染（不创建 ANGLE/D3D 的纹理与暂存资源），默认关闭保持 GPU 加速。
    /// 渲染后端只在进程启动时选定，所以打开/关闭都要下次启动才生效。
    /// </summary>
    public bool SoftwareRendering { get; set; }

    /// <summary>在日志里记录启动阶段耗时与内存快照（一次启动一行，开销可忽略）。</summary>
    public bool PerfDiagnostics { get; set; }

    public int BackgroundOpacity { get; set; } = DefaultBackgroundOpacity;
    public bool AccentFollowBackground { get; set; }
    public string AccentColor { get; set; } = "klein";

    public List<string> RecentAccentColors { get; set; } = new();

    public List<string> TaskbarPages { get; set; } = new() { "home", "download", "instances", "settings" };

    public string IconPalette { get; set; } = "colorful";

    public string CloseAction { get; set; } = "first";

    public bool SingleInstance { get; set; } = true;

    public const int DefaultHomeGridColumns = 20;
    public const int MinHomeGridColumns = 8;
    public const int MaxHomeGridColumns = 24;
    public const int DefaultHomeGridRows = 9;
    public const int MinHomeGridRows = 4;
    public const int MaxHomeGridRows = 12;

    /// <summary>主页网格列数（横向分割）。</summary>
    public int HomeGridColumns { get; set; } = DefaultHomeGridColumns;

    /// <summary>主页网格行数（纵向分割）。</summary>
    public int HomeGridRows { get; set; } = DefaultHomeGridRows;

    /// <summary>关闭时组件必须摆进固定网格；开启后可以无限向下放置并滚动。</summary>
    public bool HomeFreeScroll { get; set; }

    public List<string> ShownAnnouncementIds { get; set; } = new();

    public string DownloadSource { get; set; } = "official";
    public string DownloadFallbackSource { get; set; } = "official";
    public string CustomDownloadSourceName { get; set; } = "自定义源";
    public string CustomDownloadSourceUrl { get; set; } = "";

    public int ParallelDownloads { get; set; } = 32;

    /// <summary>
    /// 启动器与游戏的共享代理模式：system（跟随系统）/ direct（直连）/ http / socks5。
    /// 启动器自身的账号、下载、更新等 .NET HTTP 请求也立即使用同一代理；游戏 JVM 仍由 BuildLaunchProxySettings 生成参数。
    /// </summary>
    public string GameProxyMode { get; set; } = "system";

    public string GameProxyHost { get; set; } = string.Empty;
    public int GameProxyPort { get; set; }
    public string GameProxyUsername { get; set; } = string.Empty;

    [YamlIgnore]
    public string GameProxyPassword { get; set; } = string.Empty;

    [YamlMember(Alias = "GameProxyPassword")]
    public string GameProxyPasswordProtected
    {
        get
        {
            try
            {
                return AgentSecretProtector.Protect(GameProxyPassword);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                AgentSecretProtector.MarkSecretDropped();
                return string.Empty;
            }
        }
        set => GameProxyPassword = AgentSecretProtector.Unprotect(value);
    }

    /// <summary>把当前设置转换为启动器核心使用的代理参数；模式非法时回退为跟随系统。</summary>
    public LaunchProxySettings BuildLaunchProxySettings()
    {
        string mode = (GameProxyMode ?? string.Empty).Trim().ToLowerInvariant();
        return mode switch
        {
            "direct" => LaunchProxySettings.Direct,
            "http" => LaunchProxySettings.Http(GameProxyHost ?? string.Empty, GameProxyPort, GameProxyUsername, GameProxyPassword),
            "socks5" => LaunchProxySettings.Socks5(GameProxyHost ?? string.Empty, GameProxyPort, GameProxyUsername, GameProxyPassword),
            _ => LaunchProxySettings.System,
        };
    }

    /// <summary>设置页改动代理后立即刷新当前进程的应用程序代理，无需等待下一次保存或重启。</summary>
    internal static void RefreshApplicationProxy() => ApplyApplicationProxy(Current);

    private static void ApplyApplicationProxy(LocalSettings settings)
    {
        try
        {
            ApplicationProxy.Apply(settings.BuildLaunchProxySettings());
        }
        catch (Exception ex)
        {
            LogWrite.Write("WARN", "[LocalSettings] 应用网络代理失败，保留系统默认代理：" + ex.Message);
        }
    }

    [YamlIgnore]
    public string CurseForgeApiKey { get; set; } = string.Empty;

    [YamlMember(Alias = "CurseForgeApiKey")]
    public string CurseForgeApiKeyProtected
    {
        get
        {
            try
            {
                return AgentSecretProtector.Protect(CurseForgeApiKey);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                // 主密钥不可用：写空串而不是明文，也别让整份启动器设置存不下来。
                AgentSecretProtector.MarkSecretDropped();
                return string.Empty;
            }
        }
        set => CurseForgeApiKey = AgentSecretProtector.Unprotect(value);
    }

    public bool AutoInstallDependencies { get; set; } = true;

    public bool AutoCheckUpdates { get; set; } = false;
    public string? LastUpdateCheckAt { get; set; }

    /// <summary>更新通道：stable（正式版）/ preview（预览版）。</summary>
    public string UpdateChannel { get; set; } = "stable";

    /// <summary>更新来源：proxy（Cloudflare 代理，默认）/ github（直连）。</summary>
    public string UpdateSource { get; set; } = "proxy";

    /// <summary>用户主动跳过、不要再自动提示的版本 tag；手动检查时仍然会显示。</summary>
    public string? SkippedUpdateTag { get; set; }

    public bool OobeCompleted { get; set; }

    /// <summary>首次运行已按硬件配置预设过毛玻璃 / 控件辉光；之后不再自动改写用户的选择。</summary>
    public bool HardwarePresetApplied { get; set; }

    public List<PluginStateEntry> PluginStates { get; set; } = new();

    /// <summary>首次启动默认预置的插件镜像源。</summary>
    public const string DefaultPluginRepoUrl = "https://gitcode.com/redstore_noob/Mofumofu-Plugin-Repository";

    public List<string> PluginRepos { get; set; } = new() { DefaultPluginRepoUrl };

    /// <summary>是否已把内置默认插件源补进配置；只补一次，用户手动移除后不会再自动加回。</summary>
    public bool DefaultPluginRepoSeeded { get; set; }

    public List<PluginSourceCustomEntry> PluginSourceCustoms { get; set; } = new();

    public List<QuickServerEntry> QuickServers { get; set; } = new();

    public List<DesktopWidgetPlacement> DesktopWidgets { get; set; } = new();

    public List<DesktopWidgetPage> DesktopWidgetPages { get; set; } = new();

    public int ActiveDesktopWidgetPage { get; set; }

    public int DesktopLayoutVersion { get; set; }

    public int ZhongkaoMonth { get; set; }
    public int ZhongkaoDay { get; set; }

    // ---- 各页面「当前选中项 / 当前标签页 / 当前排序」等界面状态 ----
    // 这些都是用户主动选过、期望下次启动还在的东西，统一挂在本地设置里。

    /// <summary>下载页当前所在的标签（minecraft/mod/modpack/shader/resourcepack/java/extension/tasks）。</summary>
    public string DownloadActiveTab { get; set; } = "minecraft";

    /// <summary>音乐页当前所在的来源（local/cloud/favorites/roam/playlists）。</summary>
    public string MusicSource { get; set; } = "local";

    /// <summary>音乐列表的排序方式（title 按标题 / duration 按时长）。</summary>
    public string MusicSortOrder { get; set; } = "title";

    /// <summary>音乐页当前选中的歌单 ID（对应 MusicSettings.Playlists 里的条目）。</summary>
    public string MusicActivePlaylistId { get; set; } = string.Empty;

    /// <summary>上次播放的歌曲 ID（local:文件路径 或 netease:数字）。</summary>
    public string LastMusicTrackId { get; set; } = string.Empty;

    /// <summary>上次播放的歌曲标题：曲目已经不在曲库里时用它兜底提示。</summary>
    public string LastMusicTrackTitle { get; set; } = string.Empty;

    /// <summary>上次播放的歌曲作者。</summary>
    public string LastMusicTrackArtist { get; set; } = string.Empty;

    /// <summary>上次播放停下的位置（秒）。</summary>
    public double LastMusicPositionSeconds { get; set; }

    /// <summary>插件页当前选中的插件 ID。</summary>
    public string PluginsSelectedId { get; set; } = string.Empty;

    /// <summary>服务器页当前所在的来源标签（local 本地 / remote 远程）。</summary>
    public string ServersSourceTab { get; set; } = "local";

    /// <summary>服务器详情当前所在的标签（overview/files/backups/properties/actions）。</summary>
    public string ServersDetailTab { get; set; } = "overview";

    /// <summary>服务器页当前选中的服务器 ID。</summary>
    public string ServersSelectedId { get; set; } = string.Empty;

    /// <summary>创作中心当前打开的工具 ID。</summary>
    public string CreatorToolId { get; set; } = string.Empty;

    /// <summary>命令生成器当前的分类筛选（all/player/world/block/entity/message）。</summary>
    public string CreatorCommandCategory { get; set; } = "all";

    /// <summary>命令生成器当前选中的命令规格 ID。</summary>
    public string CreatorCommandSpecId { get; set; } = string.Empty;

    /// <summary>命令生成器「历史与收藏」当前所在的标签：true 收藏 / false 最近使用。</summary>
    public bool CreatorCommandFavoritesTab { get; set; }

    /// <summary>设置页当前所在的分栏索引（0 游戏 / 1 通用 / 2 界面 / 3 网络 / 4 MofuAgent / 5 关于）。</summary>
    public int SettingsActiveTab { get; set; }

    /// <summary>实例详情页当前停在哪个标签（0 概览 / 1 启动设置 / 2 Java / 3 内容 / 4 游戏设置 / 5 管理）。</summary>
    public int InstancesActiveTab { get; set; }

    public static LocalSettings Current { get; private set; } = CreateDefaultSettings();

    private static LocalSettings CreateDefaultSettings()
    {
        var settings = new LocalSettings();
        settings.Normalize();
        return settings;
    }

    private static readonly object Gate = new();

    private static bool _loadedOnce;

    /// <summary>
    /// 进程内只读一次磁盘：Program 与 App 都会走到这里，重复解析同一份 YAML 没有意义。
    /// 需要强制重读时用 <see cref="Load"/>。
    /// </summary>
    public static void LoadOnce()
    {
        lock (Gate)
        {
            if (_loadedOnce) return;
            _loadedOnce = true;
        }

        Load();
    }

    public static void Load()
    {
        lock (Gate)
        {
            _loadedOnce = true;
            if (!File.Exists(SettingsPath))
            {
                ApplyApplicationProxy(Current);
                return;
            }
            bool decryptFailed = false;
            try
            {
                AgentSecretProtector.ResetFlags();
                var parsed = Deserializer.Deserialize<LocalSettings>(File.ReadAllText(SettingsPath));
                if (parsed is not null)
                {
                    parsed.DesktopWidgets ??= new();
                    parsed.DesktopWidgetPages ??= new();
                    parsed.PluginStates ??= new();
                    foreach (PluginStateEntry entry in parsed.PluginStates)
                    {
                        entry.Permissions ??= new();
                        entry.ConsentPermissions ??= new();
                    }
                    parsed.PluginRepos ??= new();
                    parsed.PluginSourceCustoms ??= new();
                    parsed.QuickServers ??= new();
                    parsed.RecentAccentColors ??= new();
                    parsed.TaskbarPages ??= new() { "home", "download", "instances", "settings" };
                    parsed.IconPalette ??= "colorful";
                    parsed.UpdateChannel ??= "stable";
                    parsed.UpdateSource ??= "proxy";
                    parsed.DownloadFallbackSource ??= "official";
                    parsed.CustomDownloadSourceName ??= "自定义源";
                    parsed.CustomDownloadSourceUrl ??= "";
                    // 兼容反序列化直接命中明文属性的情形：仍带密文前缀时补做解密。
                    if (AgentSecretProtector.LooksEncrypted(parsed.CurseForgeApiKey))
                        parsed.CurseForgeApiKey = AgentSecretProtector.Unprotect(parsed.CurseForgeApiKey);
                    if (AgentSecretProtector.LooksEncrypted(parsed.GameProxyPassword))
                        parsed.GameProxyPassword = AgentSecretProtector.Unprotect(parsed.GameProxyPassword);
                    parsed.Normalize();
                    Current = parsed;
                    decryptFailed = AgentSecretProtector.DecryptFailed;
                }
            }
            catch (Exception ex)
            {
                LogWrite.Write("ERROR", "[LocalSettings] 设置文件读取/解析失败，已改用默认设置：" + ex.Message);
                BackupCorruptedFile();
            }
            finally
            {
                // 清除与 Agent 子系统共享的全局标志，避免串扰。
                AgentSecretProtector.ResetFlags();
            }

            if (decryptFailed)
                LogWrite.Write("ERROR", "[LocalSettings] 部分加密凭据无法解密（可能换过账户/机器或主密钥丢失），未改动的值不会被覆盖。");
            ApplyApplicationProxy(Current);
        }
    }

    /// <summary>
    /// 归一化：空值兜底 + 非法值夹回合法范围。
    /// 老配置文件没有这些键时用默认值兜底，手改坏的键也不会把界面切到不存在的标签。
    /// </summary>
    public void Normalize()
    {
        ShownAnnouncementIds ??= new();
        PluginRepos ??= new();
        if (!DefaultPluginRepoSeeded)
        {
            bool hasDefaultRepo = PluginRepos.Exists(repo =>
                string.Equals((repo ?? string.Empty).Trim().TrimEnd('/'),
                    DefaultPluginRepoUrl, StringComparison.OrdinalIgnoreCase));
            if (!hasDefaultRepo) PluginRepos.Add(DefaultPluginRepoUrl);
            DefaultPluginRepoSeeded = true;
        }

        DownloadActiveTab = LauncherUiState.NormalizeDownloadTab(DownloadActiveTab);
        MusicSource = LauncherUiState.NormalizeMusicSource(MusicSource);
        MusicSortOrder = LauncherUiState.NormalizeMusicSortOrder(MusicSortOrder);
        MusicActivePlaylistId ??= string.Empty;
        LastMusicTrackId ??= string.Empty;
        LastMusicTrackTitle ??= string.Empty;
        LastMusicTrackArtist ??= string.Empty;
        if (double.IsNaN(LastMusicPositionSeconds) || double.IsInfinity(LastMusicPositionSeconds) ||
            LastMusicPositionSeconds < 0)
        {
            LastMusicPositionSeconds = 0;
        }

        PluginsSelectedId ??= string.Empty;
        ServersSourceTab = LauncherUiState.NormalizeServerSource(ServersSourceTab);
        ServersDetailTab = LauncherUiState.NormalizeServerDetailTab(ServersDetailTab);
        ServersSelectedId ??= string.Empty;
        CreatorToolId ??= string.Empty;
        CreatorCommandCategory = LauncherUiState.NormalizeCommandCategory(CreatorCommandCategory);
        CreatorCommandSpecId ??= string.Empty;
        SettingsActiveTab = LauncherUiState.NormalizeSettingsTab(SettingsActiveTab);
        if (string.IsNullOrWhiteSpace(PerformanceProfile)) PerformanceProfile = "Beautiful";
        // 旧版本曾把外观滑块 / 开关成对写成 0 / 关（面板全透明、毛玻璃关闭）：
        // 这种明显损坏的配置整体回到默认外观预设，避免启动后界面像“面板消失、毛玻璃没了”。
        if (PanelOpacity <= 0 && BackgroundOpacity <= 0)
        {
            PanelOpacity = DefaultPanelOpacity;
            BackgroundOpacity = DefaultBackgroundOpacity;
            PanelBlur = true;
            ControlGlow = true;
        }

        PanelOpacity = NormalizePanelOpacity(PanelOpacity);
        BackgroundOpacity = Math.Clamp(BackgroundOpacity, 0, 100);
        HomeGridColumns = NormalizeHomeGridColumns(HomeGridColumns);
        HomeGridRows = NormalizeHomeGridRows(HomeGridRows);

        // 启动代理：未知模式回退跟随系统；旧别名 socks 归一为 socks5。
        GameProxyMode = (GameProxyMode ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "direct" => "direct",
            "http" => "http",
            "socks" or "socks5" => "socks5",
            _ => "system",
        };
        GameProxyHost = (GameProxyHost ?? string.Empty).Trim();
        GameProxyPort = Math.Clamp(GameProxyPort, 0, 65535);
        GameProxyUsername = (GameProxyUsername ?? string.Empty).Trim();
        GameProxyPassword ??= string.Empty;
    }

    /// <summary>面板不透明度归一：0 / 负数视为损坏配置回默认值，其余夹到可读下限以上。</summary>
    public static int NormalizePanelOpacity(int value) =>
        value <= 0 ? DefaultPanelOpacity : Math.Clamp(value, MinPanelOpacity, 100);

    /// <summary>
    /// 主页网格列数归一到可调范围；缺失或损坏成 0 / 负数的旧配置回默认值，
    /// 不能像普通越界值那样夹到最小值，否则格子会被撑到数倍大。
    /// </summary>
    public static int NormalizeHomeGridColumns(int value) =>
        value <= 0 ? DefaultHomeGridColumns : Math.Clamp(value, MinHomeGridColumns, MaxHomeGridColumns);

    /// <summary>主页网格行数归一：语义同列数。</summary>
    public static int NormalizeHomeGridRows(int value) =>
        value <= 0 ? DefaultHomeGridRows : Math.Clamp(value, MinHomeGridRows, MaxHomeGridRows);

    /// <summary>把设置序列化成 YAML（与 Save() 落盘用的格式一致）。</summary>
    public static string SerializeToYaml(LocalSettings settings) => Serializer.Serialize(settings);

    /// <summary>
    /// 从 YAML 反序列化设置并归一化。
    /// 老配置文件缺键时用默认值兜底，非法值夹回合法范围。
    /// </summary>
    public static LocalSettings DeserializeFromYaml(string yaml)
    {
        LocalSettings parsed = Deserializer.Deserialize<LocalSettings>(yaml) ?? new LocalSettings();
        parsed.Normalize();
        return parsed;
    }

    /// <summary>把损坏的设置文件重命名备份，避免后续 Save 覆盖原始内容。</summary>
    private static void BackupCorruptedFile()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            string backup = SettingsPath + ".bad-" + stamp;
            int index = 0;
            while (File.Exists(backup)) backup = SettingsPath + ".bad-" + stamp + "-" + (++index);
            File.Move(SettingsPath, backup);
            LogWrite.Write("WARN", "[LocalSettings] 已将损坏的设置文件备份为 " + Path.GetFileName(backup) + "，原数据可手动恢复。");
        }
        catch (Exception ex)
        {
            LogWrite.Write("ERROR", "[LocalSettings] 损坏文件备份失败，原文件仍保留在磁盘：" + ex.Message);
        }
    }

    /// <summary>性能探针模式下不写盘：避免测量进程改动真实用户配置。</summary>
    internal static bool SuppressPersistence { get; set; }

    /// <summary>保存设置到磁盘；返回是否真正写入成功（调用方可据此避免假装保存成功）。</summary>
    public static bool Save()
    {
        if (SuppressPersistence) return true;

        lock (Gate)
        {
            return SaveCore();
        }
    }

    /// <summary>
    /// 在 Gate 内只读访问 PluginStates：与 SaveCore 的序列化互斥，避免并发枚举时抛「集合已修改」。
    /// 所有对插件状态的读取（FirstOrDefault / 遍历等）都应走这里。
    /// </summary>
    public static T WithPluginStates<T>(Func<List<PluginStateEntry>, T> read)
    {
        lock (Gate) return read(Current.PluginStates);
    }

    /// <summary>
    /// 在 Gate 内修改 PluginStates（新增条目 / 改权限字典等），与 SaveCore 的序列化互斥；
    /// 回调里可安全调用 <see cref="Save"/>（Monitor 可重入）。
    /// </summary>
    public static void MutatePluginStates(Action<List<PluginStateEntry>> mutate)
    {
        lock (Gate) mutate(Current.PluginStates);
    }

    private static bool SaveCore()
    {
        ApplyApplicationProxy(Current);
        // 先写临时文件再原子替换，避免写一半把原文件损坏。
        string temp = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(temp, Serializer.Serialize(Current));
            File.Move(temp, SettingsPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            LogWrite.Write("ERROR", "[LocalSettings] 设置保存失败：" + ex.Message);
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 重置启动器偏好与个性化配置；保留当前账号/实例选择，OOBE 完成状态恢复默认，
    /// 让首次设置向导在下次启动时重新弹出。不删除账号、实例、游戏文件或插件文件。
    /// </summary>
    public static void ResetToDefaults()
    {
        lock (Gate)
        {
            Current = new LocalSettings
            {
                SelectedInstanceId = Current.SelectedInstanceId,
                SelectedAccountName = Current.SelectedAccountName,
            };
            Current.Normalize();
            SaveCore();
        }
    }
}

public sealed class QuickServerEntry
{
    public string Name { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
}

/// <summary>
/// 各页面「当前选中项 / 当前标签页」这类界面状态的合法取值与归一化。
/// <see cref="LocalSettings"/> 里的相关键都由这里兜底：配置文件被手改坏时不会把界面切到不存在的标签。
/// </summary>
public static class LauncherUiState
{
    /// <summary>下载页的标签页 id（与 DownloadView 侧栏项的 Tag 一致）。</summary>
    public static readonly string[] DownloadTabs =
        ["minecraft", "mod", "modpack", "shader", "resourcepack", "java", "extension", "tasks"];

    /// <summary>音乐页的来源 id（与 MusicView 侧栏项的 Tag 一致）。</summary>
    public static readonly string[] MusicSources = ["local", "cloud", "favorites", "roam", "playlists"];

    /// <summary>音乐列表的排序方式：title 按标题 / duration 按时长。</summary>
    public static readonly string[] MusicSortOrders = ["title", "duration"];

    /// <summary>服务器页的来源标签。</summary>
    public static readonly string[] ServerSources = ["local", "remote"];

    /// <summary>服务器详情的标签页 id。</summary>
    public static readonly string[] ServerDetailTabs =
        ["overview", "files", "backups", "properties", "actions"];

    /// <summary>命令生成器的分类筛选（all 之外与 CommandSpecs.Categories 一致）。</summary>
    public static readonly string[] CommandCategories =
        ["all", "player", "world", "block", "entity", "message"];

    /// <summary>设置页的分栏数量（游戏 / 通用 / 界面 / 网络 / MofuAgent / 关于）。</summary>
    public const int SettingsTabCount = 6;

    /// <summary>下载页标签：不是已知值就退回第一个标签。</summary>
    public static string NormalizeDownloadTab(string? value) => Pick(DownloadTabs, value, DownloadTabs[0]);

    /// <summary>音乐页来源：不是已知值就退回本地音乐。</summary>
    public static string NormalizeMusicSource(string? value) => Pick(MusicSources, value, MusicSources[0]);

    /// <summary>音乐排序：不是已知值就退回按标题。</summary>
    public static string NormalizeMusicSortOrder(string? value) => Pick(MusicSortOrders, value, MusicSortOrders[0]);

    /// <summary>服务器来源标签：不是已知值就退回本地。</summary>
    public static string NormalizeServerSource(string? value) => Pick(ServerSources, value, ServerSources[0]);

    /// <summary>服务器详情标签：不是已知值就退回概览。</summary>
    public static string NormalizeServerDetailTab(string? value) => Pick(ServerDetailTabs, value, ServerDetailTabs[0]);

    /// <summary>命令生成器分类：不是已知值就退回全部。</summary>
    public static string NormalizeCommandCategory(string? value) => Pick(CommandCategories, value, CommandCategories[0]);

    /// <summary>设置页分栏：夹回 0 .. 分栏数-1。</summary>
    public static int NormalizeSettingsTab(int value) => Math.Clamp(value, 0, SettingsTabCount - 1);

    private static string Pick(string[] allowed, string? value, string fallback)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0) return fallback;
        foreach (string candidate in allowed)
        {
            if (string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase)) return candidate;
        }

        return fallback;
    }
}
