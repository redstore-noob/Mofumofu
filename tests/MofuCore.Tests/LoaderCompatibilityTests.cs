using MofuCore.Download.Minecraft;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 旧版专用加载器（Cleanroom / LiteLoader / Legacy Fabric）的 Minecraft 版本支持范围回归：
/// 下载安装面板的禁用态与安装入口共用同一套 LoaderCompatibility 规则，且后端安装路径也要拒绝不支持的版本。
/// </summary>
public sealed class LoaderCompatibilityTests
{
    [Theory]
    [InlineData("1.12.2", true)]
    [InlineData(" 1.12.2 ", true)]
    [InlineData("1.12.1", false)]
    [InlineData("1.8.9", false)]
    [InlineData("1.20.1", false)]
    [InlineData("1.21.4", false)]
    [InlineData("26.1", false)]
    [InlineData("", false)]
    public void Cleanroom_only_supports_minecraft_1_12_2(string minecraftVersion, bool expected)
    {
        Assert.Equal(expected, CleanroomDownload.IsMinecraftVersionSupported(minecraftVersion));
        Assert.Equal(expected, LoaderCompatibility.IsMinecraftVersionSupported(ModLoaderKind.Cleanroom, minecraftVersion));
    }

    [Theory]
    [InlineData("1.5.2", true)]
    [InlineData("1.6.2", true)]
    [InlineData("1.7.10", true)]
    [InlineData("1.8", true)]
    [InlineData("1.8.9", true)]
    [InlineData("1.9", true)]
    [InlineData("1.10.2", true)]
    [InlineData("1.11.2", true)]
    [InlineData("1.12", true)]
    [InlineData("1.12.1", true)]
    [InlineData("1.12.2", true)]
    [InlineData("1.13.2", false)]
    [InlineData("1.14.4", false)]
    [InlineData("1.20.1", false)]
    [InlineData("1.21.4", false)]
    [InlineData("26.2", false)]
    [InlineData("", false)]
    public void LiteLoader_supports_only_versions_in_its_builtin_table(string minecraftVersion, bool expected)
    {
        Assert.Equal(expected, LiteLoaderDownload.IsMinecraftVersionSupported(minecraftVersion));
        Assert.Equal(expected, LoaderCompatibility.IsMinecraftVersionSupported(ModLoaderKind.LiteLoader, minecraftVersion));
    }

    [Fact]
    public void LiteLoader_support_helper_agrees_with_builtin_version_table()
    {
        IReadOnlyList<string> supported = LiteLoaderDownload.GetSupportedMinecraftVersions();
        Assert.Equal(16, supported.Count);
        Assert.All(supported, version => Assert.True(LiteLoaderDownload.IsMinecraftVersionSupported(version)));
        Assert.DoesNotContain("1.21.1", supported);
        Assert.False(LiteLoaderDownload.IsMinecraftVersionSupported("1.21.1"));
    }

    [Theory]
    [InlineData("1.3.1", true)]
    [InlineData("1.4.7", true)]
    [InlineData("1.5.2", true)]
    [InlineData("1.6.4", true)]
    [InlineData("1.7.10", true)]
    [InlineData("1.8.2-pre7", true)]
    [InlineData("1.8.9", true)]
    [InlineData("1.9.4", true)]
    [InlineData("1.10.2", true)]
    [InlineData("1.11.2", true)]
    [InlineData("1.12.2", true)]
    [InlineData("1.13.2", true)]
    [InlineData("15w14a", true)]
    [InlineData("1.3.3", false)]
    [InlineData("1.14.4", false)]
    [InlineData("1.16.5", false)]
    [InlineData("1.20.1", false)]
    [InlineData("1.21.4", false)]
    [InlineData("26.1", false)]
    [InlineData("", false)]
    public void LegacyFabric_support_range_matches_legacy_meta(string minecraftVersion, bool expected)
    {
        Assert.Equal(expected, LegacyFabricDownload.IsMinecraftVersionSupported(minecraftVersion));
        Assert.Equal(expected, LoaderCompatibility.IsMinecraftVersionSupported(ModLoaderKind.LegacyFabric, minecraftVersion));
    }

    [Theory]
    [InlineData(ModLoaderKind.Vanilla)]
    [InlineData(ModLoaderKind.Fabric)]
    [InlineData(ModLoaderKind.Quilt)]
    [InlineData(ModLoaderKind.Forge)]
    [InlineData(ModLoaderKind.NeoForge)]
    [InlineData(ModLoaderKind.OptiFine)]
    public void Still_supported_loader_families_are_not_restricted_by_legacy_rules(ModLoaderKind kind)
    {
        Assert.True(LoaderCompatibility.IsMinecraftVersionSupported(kind, "1.21.4"));
        Assert.True(LoaderCompatibility.IsMinecraftVersionSupported(kind, "26.1"));
    }

    [Fact]
    public async Task LegacyFabric_get_versions_returns_empty_without_network_for_unsupported_minecraft()
    {
        // 1.14+ 在 meta.legacyfabric.net 的 loader 端点返回 HTTP 400；应直接短路为空列表。
        Assert.Empty(await ModLoaderInstaller.GetVersionsAsync(ModLoaderKind.LegacyFabric, "1.21.4"));
        Assert.Empty(await LegacyFabricDownload.GetVersionsAsync("26.1"));
    }

    [Fact]
    public async Task Unsupported_legacy_install_is_rejected_before_touching_game_directory()
    {
        string root = Path.Combine(
            AppContext.BaseDirectory, "test-data", "loader-compat-" + Guid.NewGuid().ToString("N"));
        try
        {
            ModLoaderVersionInfo legacy = new(
                ModLoaderKind.LegacyFabric, "1.21.4", "0.20.1", "Legacy Fabric Loader 0.20.1", true,
                "https://meta.legacyfabric.net/v2/versions/loader/1.21.4/0.20.1/profile/json");
            InvalidOperationException legacyError = await Assert.ThrowsAsync<InvalidOperationException>(
                () => ModLoaderInstaller.InstallAsync(legacy, root, instanceName: "legacy-fabric-test"));
            Assert.Contains("不支持 1.21.4", legacyError.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(root, "versions")), "不支持的 Legacy Fabric 版本不应创建任何实例目录");

            ModLoaderVersionInfo cleanroom = new(
                ModLoaderKind.Cleanroom, "1.21.4", "0.6.13-alpha", "Cleanroom 0.6.13-alpha", false,
                CleanroomDownload.InstallerUrl("0.6.13-alpha"));
            InvalidOperationException cleanroomError = await Assert.ThrowsAsync<InvalidOperationException>(
                () => ModLoaderInstaller.InstallAsync(cleanroom, root, instanceName: "cleanroom-test"));
            Assert.Contains("只支持 Minecraft 1.12.2", cleanroomError.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(root, "versions")));

            ModLoaderVersionInfo liteLoader = new(
                ModLoaderKind.LiteLoader, "1.21.4", "20171128.144431-4", "LiteLoader 20171128.144431-4", false,
                "https://example.invalid/liteloader.jar");
            InvalidOperationException liteError = await Assert.ThrowsAsync<InvalidOperationException>(
                () => ModLoaderInstaller.InstallAsync(liteLoader, root, instanceName: "liteloader-test"));
            Assert.Contains("没有适用于 Minecraft 1.21.4", liteError.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(root, "versions")));
        }
        finally
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void CreateVersion_rejects_legacy_fabric_for_unsupported_minecraft()
    {
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => ModLoaderInstaller.CreateVersion(ModLoaderKind.LegacyFabric, "1.21.4", "0.20.1"));
        Assert.Contains("不支持 1.21.4", error.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(
            () => ModLoaderInstaller.CreateVersion(ModLoaderKind.LegacyFabric, "1.14.4", "0.20.1"));

        ModLoaderVersionInfo supported = ModLoaderInstaller.CreateVersion(ModLoaderKind.LegacyFabric, "1.12.2", "0.20.1");
        Assert.Equal(ModLoaderKind.LegacyFabric, supported.Kind);
        Assert.Equal("https://meta.legacyfabric.net/v2/versions/loader/1.12.2/0.20.1/profile/json", supported.InstallSource);
    }
}
