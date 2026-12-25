using System;
using System.IO;
using MofuCore.Config;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 启动器界面状态持久化的回归：
/// 新加的「当前选中项 / 当前标签页 / 当前排序」等键要能 YAML 往返、
/// 老配置文件没有这些键时要退回默认值、手改坏的非法值要夹回合法范围。
/// </summary>
[Collection("AgentSettings")]
public sealed class LocalSettingsPersistenceTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;

    public LocalSettingsPersistenceTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "localsettings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
    }

    public void Dispose()
    {
        YamlRead.DataRoot = _previousDataRoot;

        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch
        {
        }
    }

    /// <summary>把所有新加的界面状态键都填上非默认值，方便检查往返是否丢字段。</summary>
    private static LocalSettings FilledSettings() => new()
    {
        DownloadActiveTab = "mod",
        MusicSource = "playlists",
        MusicSortOrder = "duration",
        MusicActivePlaylistId = "playlist-42",
        LastMusicTrackId = "netease:123456",
        LastMusicTrackTitle = "夜曲",
        LastMusicTrackArtist = "周杰伦",
        LastMusicPositionSeconds = 87.5,
        PluginsSelectedId = "com.example.plugin",
        ServersSourceTab = "remote",
        ServersDetailTab = "files",
        ServersSelectedId = "server-7",
        CreatorToolId = "gradient",
        CreatorCommandCategory = "block",
        CreatorCommandSpecId = "give",
        CreatorCommandFavoritesTab = true,
        SettingsActiveTab = 3,
    };

    [Fact]
    public void New_keys_survive_a_yaml_round_trip()
    {
        string yaml = LocalSettings.SerializeToYaml(FilledSettings());

        LocalSettings parsed = LocalSettings.DeserializeFromYaml(yaml);

        Assert.Equal("mod", parsed.DownloadActiveTab);
        Assert.Equal("playlists", parsed.MusicSource);
        Assert.Equal("duration", parsed.MusicSortOrder);
        Assert.Equal("playlist-42", parsed.MusicActivePlaylistId);
        Assert.Equal("netease:123456", parsed.LastMusicTrackId);
        Assert.Equal("夜曲", parsed.LastMusicTrackTitle);
        Assert.Equal("周杰伦", parsed.LastMusicTrackArtist);
        Assert.Equal(87.5, parsed.LastMusicPositionSeconds);
        Assert.Equal("com.example.plugin", parsed.PluginsSelectedId);
        Assert.Equal("remote", parsed.ServersSourceTab);
        Assert.Equal("files", parsed.ServersDetailTab);
        Assert.Equal("server-7", parsed.ServersSelectedId);
        Assert.Equal("gradient", parsed.CreatorToolId);
        Assert.Equal("block", parsed.CreatorCommandCategory);
        Assert.Equal("give", parsed.CreatorCommandSpecId);
        Assert.True(parsed.CreatorCommandFavoritesTab);
        Assert.Equal(3, parsed.SettingsActiveTab);
    }

    [Fact]
    public void Old_config_without_the_new_keys_falls_back_to_defaults()
    {
        // 老配置文件里只有这些键：新增的界面状态一个都没有。
        LocalSettings parsed = LocalSettings.DeserializeFromYaml("Theme: light\nLanguage: en-US\n");

        Assert.Equal("light", parsed.Theme);
        Assert.Equal("en-US", parsed.Language);

        Assert.Equal("minecraft", parsed.DownloadActiveTab);
        Assert.Equal("local", parsed.MusicSource);
        Assert.Equal("title", parsed.MusicSortOrder);
        Assert.Equal(string.Empty, parsed.MusicActivePlaylistId);
        Assert.Equal(string.Empty, parsed.LastMusicTrackId);
        Assert.Equal(string.Empty, parsed.LastMusicTrackTitle);
        Assert.Equal(string.Empty, parsed.LastMusicTrackArtist);
        Assert.Equal(0, parsed.LastMusicPositionSeconds);
        Assert.Equal(string.Empty, parsed.PluginsSelectedId);
        Assert.Equal("local", parsed.ServersSourceTab);
        Assert.Equal("overview", parsed.ServersDetailTab);
        Assert.Equal(string.Empty, parsed.ServersSelectedId);
        Assert.Equal(string.Empty, parsed.CreatorToolId);
        Assert.Equal("all", parsed.CreatorCommandCategory);
        Assert.Equal(string.Empty, parsed.CreatorCommandSpecId);
        Assert.False(parsed.CreatorCommandFavoritesTab);
        Assert.Equal(0, parsed.SettingsActiveTab);
    }

    [Fact]
    public void Illegal_values_are_clamped_back_into_range()
    {
        string yaml = string.Join("\n", new[]
        {
            "DownloadActiveTab: not-a-tab",
            "MusicSource: nowhere",
            "MusicSortOrder: by-vibes",
            "ServersSourceTab: middle",
            "ServersDetailTab: secrets",
            "CreatorCommandCategory: potions",
            "SettingsActiveTab: 99",
            "LastMusicPositionSeconds: -12.5",
            "MusicActivePlaylistId: ",
        });

        LocalSettings parsed = LocalSettings.DeserializeFromYaml(yaml);

        Assert.Equal("minecraft", parsed.DownloadActiveTab);
        Assert.Equal("local", parsed.MusicSource);
        Assert.Equal("title", parsed.MusicSortOrder);
        Assert.Equal("local", parsed.ServersSourceTab);
        Assert.Equal("overview", parsed.ServersDetailTab);
        Assert.Equal("all", parsed.CreatorCommandCategory);
        // 越界的分栏索引夹回最后一个合法分栏，负数播放位置归零。
        Assert.Equal(LauncherUiState.SettingsTabCount - 1, parsed.SettingsActiveTab);
        Assert.Equal(0, parsed.LastMusicPositionSeconds);
        Assert.Equal(string.Empty, parsed.MusicActivePlaylistId);
    }

    [Fact]
    public void Home_grid_settings_treat_zero_as_default_and_clamp_other_outliers()
    {
        LocalSettings zero = LocalSettings.DeserializeFromYaml("HomeGridColumns: 0\nHomeGridRows: 0\n");
        Assert.Equal(LocalSettings.DefaultHomeGridColumns, zero.HomeGridColumns);
        Assert.Equal(LocalSettings.DefaultHomeGridRows, zero.HomeGridRows);

        LocalSettings high = LocalSettings.DeserializeFromYaml("HomeGridColumns: 99\nHomeGridRows: 99\n");
        Assert.Equal(LocalSettings.MaxHomeGridColumns, high.HomeGridColumns);
        Assert.Equal(LocalSettings.MaxHomeGridRows, high.HomeGridRows);

        LocalSettings low = LocalSettings.DeserializeFromYaml("HomeGridColumns: 1\nHomeGridRows: 1\n");
        Assert.Equal(LocalSettings.MinHomeGridColumns, low.HomeGridColumns);
        Assert.Equal(LocalSettings.MinHomeGridRows, low.HomeGridRows);

        Assert.Equal(LocalSettings.DefaultHomeGridColumns, LocalSettings.NormalizeHomeGridColumns(-4));
        Assert.Equal(LocalSettings.DefaultHomeGridRows, LocalSettings.NormalizeHomeGridRows(-4));
    }

    [Fact]
    public void Normalize_repairs_legacy_zeroed_appearance_and_keeps_panels_readable()
    {
        LocalSettings broken = LocalSettings.DeserializeFromYaml(
            "PanelOpacity: 0\nBackgroundOpacity: 0\nPanelBlur: false\nControlGlow: false\n");
        Assert.Equal(LocalSettings.DefaultPanelOpacity, broken.PanelOpacity);
        Assert.Equal(LocalSettings.DefaultBackgroundOpacity, broken.BackgroundOpacity);
        Assert.True(broken.PanelBlur);
        Assert.True(broken.ControlGlow);

        // 只有面板不透明度掉到 0 / 过低时才单独归一，合法的关闭毛玻璃开关要保留。
        LocalSettings lowPanel = LocalSettings.DeserializeFromYaml(
            "PanelOpacity: 0\nBackgroundOpacity: 60\nPanelBlur: false\nControlGlow: false\n");
        Assert.Equal(LocalSettings.DefaultPanelOpacity, lowPanel.PanelOpacity);
        Assert.Equal(60, lowPanel.BackgroundOpacity);
        Assert.False(lowPanel.PanelBlur);
        Assert.False(lowPanel.ControlGlow);

        Assert.Equal(LocalSettings.MinPanelOpacity, LocalSettings.NormalizePanelOpacity(5));
        Assert.Equal(LocalSettings.DefaultPanelOpacity, LocalSettings.NormalizePanelOpacity(0));
        Assert.Equal(LocalSettings.DefaultPanelOpacity, LocalSettings.NormalizePanelOpacity(-8));
        Assert.Equal(65, LocalSettings.NormalizePanelOpacity(65));
        Assert.Equal(100, LocalSettings.NormalizePanelOpacity(140));
    }

    [Fact]
    public void Settings_tab_index_is_clamped_on_both_ends()
    {
        Assert.Equal(0, LauncherUiState.NormalizeSettingsTab(-5));
        Assert.Equal(LauncherUiState.SettingsTabCount - 1, LauncherUiState.NormalizeSettingsTab(99));
        Assert.Equal(2, LauncherUiState.NormalizeSettingsTab(2));
    }

    [Theory]
    [InlineData(null, "minecraft")]
    [InlineData("", "minecraft")]
    [InlineData("   ", "minecraft")]
    [InlineData("unknown-tab", "minecraft")]
    [InlineData("MOD", "mod")]
    [InlineData(" mod ", "mod")]
    public void Download_tab_normalizer_rejects_unknown_values(string? stored, string expected)
    {
        Assert.Equal(expected, LauncherUiState.NormalizeDownloadTab(stored));
    }

    [Theory]
    [InlineData(null, "local")]
    [InlineData("", "local")]
    [InlineData("unknown-source", "local")]
    [InlineData("CLOUD", "cloud")]
    public void Music_source_normalizer_rejects_unknown_values(string? stored, string expected)
    {
        Assert.Equal(expected, LauncherUiState.NormalizeMusicSource(stored));
    }

    [Theory]
    [InlineData(null, "title")]
    [InlineData("", "title")]
    [InlineData("random", "title")]
    [InlineData("duration", "duration")]
    public void Music_sort_normalizer_rejects_unknown_values(string? stored, string expected)
    {
        Assert.Equal(expected, LauncherUiState.NormalizeMusicSortOrder(stored));
    }

    [Theory]
    [InlineData(null, "local")]
    [InlineData("", "local")]
    [InlineData("nearby", "local")]
    [InlineData("remote", "remote")]
    public void Server_source_normalizer_rejects_unknown_values(string? stored, string expected)
    {
        Assert.Equal(expected, LauncherUiState.NormalizeServerSource(stored));
    }

    [Theory]
    [InlineData(null, "overview")]
    [InlineData("", "overview")]
    [InlineData("console", "overview")]
    [InlineData("backups", "backups")]
    public void Server_detail_tab_normalizer_rejects_unknown_values(string? stored, string expected)
    {
        Assert.Equal(expected, LauncherUiState.NormalizeServerDetailTab(stored));
    }

    [Theory]
    [InlineData(null, "all")]
    [InlineData("", "all")]
    [InlineData("potions", "all")]
    [InlineData("entity", "entity")]
    public void Command_category_normalizer_rejects_unknown_values(string? stored, string expected)
    {
        Assert.Equal(expected, LauncherUiState.NormalizeCommandCategory(stored));
    }

    [Fact]
    public void Load_reads_an_old_settings_file_and_Save_writes_the_new_keys()
    {
        Directory.CreateDirectory(YamlRead.ConfigDirectory);
        string path = Path.Combine(YamlRead.ConfigDirectory, "settings.yaml");
        File.WriteAllText(path, "Theme: light\nLanguage: en-US\n");

        LocalSettings.Load();

        Assert.Equal("light", LocalSettings.Current.Theme);
        Assert.Equal("minecraft", LocalSettings.Current.DownloadActiveTab);
        Assert.Equal("local", LocalSettings.Current.MusicSource);
        Assert.Equal(0, LocalSettings.Current.SettingsActiveTab);
        Assert.False(LocalSettings.Current.SoftwareRendering);

        LocalSettings.Current.DownloadActiveTab = "shader";
        LocalSettings.Current.SettingsActiveTab = 2;
        LocalSettings.Current.CreatorCommandFavoritesTab = true;
        LocalSettings.Current.SoftwareRendering = true;
        LocalSettings.Save();

        string written = File.ReadAllText(path);
        Assert.Contains("DownloadActiveTab: shader", written);
        Assert.Contains("SettingsActiveTab: 2", written);
        Assert.Contains("CreatorCommandFavoritesTab: true", written);
        Assert.Contains("SoftwareRendering: true", written);

        LocalSettings.Load();

        Assert.Equal("shader", LocalSettings.Current.DownloadActiveTab);
        Assert.Equal(2, LocalSettings.Current.SettingsActiveTab);
        Assert.True(LocalSettings.Current.CreatorCommandFavoritesTab);
        Assert.True(LocalSettings.Current.SoftwareRendering);
    }

    [Fact]
    public void LoadOnce_does_not_reparse_the_settings_file_again()
    {
        Directory.CreateDirectory(YamlRead.ConfigDirectory);
        string path = Path.Combine(YamlRead.ConfigDirectory, "settings.yaml");
        File.WriteAllText(path, "Theme: dark\n");

        // 先强制读一次，保证进程内「已加载」标记就位，测试不受执行顺序影响。
        LocalSettings.Load();
        Assert.Equal("dark", LocalSettings.Current.Theme);

        // 磁盘内容变了，但 LoadOnce 在进程内只读一次：不应覆盖内存里的当前值。
        File.WriteAllText(path, "Theme: light\n");
        LocalSettings.Current.Theme = "midnight";
        LocalSettings.LoadOnce();
        Assert.Equal("midnight", LocalSettings.Current.Theme);

        // 需要强制重读时 Load() 仍然可用。
        LocalSettings.Load();
        Assert.Equal("light", LocalSettings.Current.Theme);
    }

    [Fact]
    public void Second_startup_load_is_skipped_so_the_yaml_is_parsed_once()
    {
        Directory.CreateDirectory(YamlRead.ConfigDirectory);
        string path = Path.Combine(YamlRead.ConfigDirectory, "settings.yaml");
        File.WriteAllText(path, """
            Theme: dark
            Language: zh-CN
            SelectedInstanceId: Mofu
            StartBarPlacement: bottom
            PanelBlur: true
            AccentColor: klein
            TaskbarPages:
              - home
              - download
              - instances
              - settings
            PluginStates:
              - Id: sample
                Enabled: true
                Permissions:
                  network: true
                  files: false
            DesktopWidgets:
              - Id: clock
                X: 0
                Y: 0
                W: 4
                H: 2
            """);

        // 预热一次：YamlDotNet 的类型映射是惰性构建的，不能算进「重复解析」的成本。
        LocalSettings.Load();

        // 旧行为：Program 与 App 各读一次磁盘。
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        LocalSettings.Load();
        LocalSettings.Load();
        double doubleParse = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

        // 新行为：进程内只读一次，第二次是纯空操作。
        startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        LocalSettings.LoadOnce();
        double skipped = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

        System.Console.WriteLine($"[perf] settings doubleLoad={doubleParse:F3}ms loadOnce={skipped:F3}ms");

        Assert.Equal("Mofu", LocalSettings.Current.SelectedInstanceId);
        Assert.True(skipped <= doubleParse,
            $"第二次启动加载应当是空操作：loadOnce={skipped:F3}ms doubleLoad={doubleParse:F3}ms");
    }

    [Fact]
    public void Normalize_repairs_a_hand_edited_settings_file()
    {
        LocalSettings broken = new()
        {
            DownloadActiveTab = "hacked",
            MusicSource = "hacked",
            ServersDetailTab = "hacked",
            SettingsActiveTab = 42,
            LastMusicPositionSeconds = double.NaN,
        };

        broken.Normalize();

        Assert.Equal("minecraft", broken.DownloadActiveTab);
        Assert.Equal("local", broken.MusicSource);
        Assert.Equal("overview", broken.ServersDetailTab);
        Assert.Equal(LauncherUiState.SettingsTabCount - 1, broken.SettingsActiveTab);
        Assert.Equal(0, broken.LastMusicPositionSeconds);
    }
}
