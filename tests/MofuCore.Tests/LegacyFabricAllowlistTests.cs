using MofuCore.Download.Minecraft;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Legacy Fabric 官方 profile 的元数据与 intermediary 库位于 meta.legacyfabric.net / maven.legacyfabric.net；
/// 首次安装与版本配置修复后进入 MinecraftDownload 下载管线时必须通过主机白名单，否则 1.3–1.13.2 实例永远缺库。
/// </summary>
public sealed class LegacyFabricAllowlistTests
{
    [Fact]
    public void Legacy_fabric_meta_and_maven_are_allowed_download_hosts()
    {
        DownloadSourceProvider.EnsureAllowedUrl("https://meta.legacyfabric.net/v2/versions/loader/1.12.2/0.20.1/profile/json");
        DownloadSourceProvider.EnsureAllowedUrl("https://meta.legacyfabric.net/v2/versions/loader/1.12.2");
        DownloadSourceProvider.EnsureAllowedUrl("https://maven.legacyfabric.net/net/legacyfabric/intermediary/1.12.2/intermediary-1.12.2-v2.jar");
    }

    [Fact]
    public void Legacy_fabric_allowlist_does_not_open_arbitrary_hosts()
    {
        Assert.Throws<InvalidOperationException>(() =>
            DownloadSourceProvider.EnsureAllowedUrl("https://maven.legacyfabric.net.evil.example/net/legacyfabric/intermediary/1.12.2/intermediary.jar"));
        Assert.Throws<InvalidOperationException>(() =>
            DownloadSourceProvider.EnsureAllowedUrl("https://evil.example/net/legacyfabric/intermediary/1.12.2/intermediary.jar"));
        Assert.Throws<InvalidOperationException>(() =>
            DownloadSourceProvider.EnsureAllowedUrl("http://maven.legacyfabric.net/net/legacyfabric/intermediary/1.12.2/intermediary.jar"));
    }
}
