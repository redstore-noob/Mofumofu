using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 更新来源（代理 / 直连）的存储解析。默认必须是代理：老配置文件没有这个键时会走这里，
/// 只有明确写成 github 才切到直连，乱写的值也不该把用户丢到慢线路上。
/// </summary>
public sealed class UpdateSourceTests
{
    [Theory]
    [InlineData("github", UpdateSource.GitHub)]
    [InlineData("GitHub", UpdateSource.GitHub)]
    [InlineData(" GITHUB ", UpdateSource.GitHub)]
    [InlineData("proxy", UpdateSource.Proxy)]
    [InlineData("PROXY", UpdateSource.Proxy)]
    [InlineData("unknown", UpdateSource.Proxy)]
    [InlineData("", UpdateSource.Proxy)]
    [InlineData(null, UpdateSource.Proxy)]
    public void Stored_source_defaults_to_proxy(string? stored, UpdateSource expected)
    {
        Assert.Equal(expected, UpdateSources.Parse(stored));
    }

    [Fact]
    public void Source_storage_round_trips()
    {
        Assert.Equal("proxy", UpdateSources.ToStorage(UpdateSource.Proxy));
        Assert.Equal("github", UpdateSources.ToStorage(UpdateSource.GitHub));
        Assert.Equal(UpdateSource.Proxy, UpdateSources.Parse(UpdateSources.ToStorage(UpdateSource.Proxy)));
        Assert.Equal(UpdateSource.GitHub, UpdateSources.Parse(UpdateSources.ToStorage(UpdateSource.GitHub)));
    }

    [Fact]
    public void Settings_default_to_the_proxy_route()
    {
        Assert.Equal("proxy", new LocalSettings().UpdateSource);
    }

    [Fact]
    public void Proxy_base_stays_https_and_on_the_project_domain()
    {
        var uri = new System.Uri(GitHubUpdater.ProxyBase);

        Assert.Equal(System.Uri.UriSchemeHttps, uri.Scheme);
        Assert.EndsWith("project-mofumofu.online", uri.Host, System.StringComparison.Ordinal);
    }
}
