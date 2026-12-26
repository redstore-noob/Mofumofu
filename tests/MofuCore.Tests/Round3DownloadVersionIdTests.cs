using MofuCore.Download.Minecraft;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 第三轮下载管线回归：MinecraftDownload 的版本 ID / 日志配置 ID 校验与启动器 VersionLoader 对齐，
/// 拒绝 Windows 保留设备名（CON / NUL / COM1 / CON.txt 等）、交叉平台非法字符与结尾点。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class Round3DownloadVersionIdTests
{
    [Theory]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("NUL")]
    [InlineData("nul")]
    [InlineData("COM1")]
    [InlineData("com9")]
    [InlineData("LPT1")]
    [InlineData("lpt9")]
    [InlineData("CON.txt")]
    [InlineData("nul.json")]
    [InlineData("COM1.profile")]
    [InlineData("con.extra.id")]
    [InlineData("1.20.1.")]
    [InlineData("bad:id")]
    [InlineData("bad*id")]
    [InlineData("bad|id")]
    public void ValidateVersionId_rejects_windows_device_names_trailing_dot_and_illegal_chars(string versionId)
    {
        Assert.Throws<InvalidOperationException>(() => MinecraftDownload.ValidateVersionId(versionId));
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("nul.json")]
    [InlineData("COM1.profile")]
    [InlineData("1.20.1.")]
    [InlineData("bad:id")]
    public void ResolveLoggingConfigPath_rejects_windows_device_names_trailing_dot_and_illegal_chars(string id)
    {
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", "logging-config-root");
        Assert.Throws<InvalidOperationException>(() => MinecraftDownload.ResolveLoggingConfigPath(root, id));
    }

    [Theory]
    [InlineData("1.21.4")]
    [InlineData("fabric-loader-0.16.9-1.20.1")]
    [InlineData("Console")]
    [InlineData("COM10")]
    [InlineData("LPT10")]
    [InlineData("nul-mod")]
    [InlineData("neoforge-21.1.9")]
    public void ValidateVersionId_keeps_accepting_ordinary_ids(string versionId)
    {
        MinecraftDownload.ValidateVersionId(versionId);
    }

    [Fact]
    public void ResolveLoggingConfigPath_keeps_accepting_ordinary_ids()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", "logging-config-root");
        string path = MinecraftDownload.ResolveLoggingConfigPath(root, "client-1.12.xml");
        Assert.Equal(Path.Combine(root, "assets", "log_configs", "client-1.12.xml"), path);
    }
}
