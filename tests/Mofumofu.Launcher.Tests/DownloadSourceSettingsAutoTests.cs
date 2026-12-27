using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download.Minecraft;
using MofuCore.Download.Modrinth;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>下载源键归一化、区域/自动选源启发式、auto 的互补回退源与基于延迟探测的 ApplyAsync。</summary>
[CollectionDefinition("DownloadSourceSettingsState", DisableParallelization = true)]
public sealed class DownloadSourceSettingsStateCollection;

[Collection("DownloadSourceSettingsState")]
public sealed class DownloadSourceSettingsAutoTests : IDisposable
{
    private readonly DownloadSource _previousActive = DownloadSourceProvider.Active;
    private readonly DownloadSource? _previousFallback = DownloadSourceProvider.Fallback;
    private readonly HttpClient _client;
    private int _requests;

    public DownloadSourceSettingsAutoTests()
    {
        _client = new HttpClient(new DelegateHandler(Respond));
        DownloadSourceProvider.SetHttpForTests(_client);
        DownloadSourceSettings.InvalidateAutoSelection();
    }

    public void Dispose()
    {
        DownloadSourceSettings.InvalidateAutoSelection();
        DownloadSourceProvider.SetHttpForTests(null);
        DownloadSourceProvider.SetActive(_previousActive);
        DownloadSourceProvider.SetFallback(_previousFallback);
        ModrinthResourceSearch.ResetEndpoints();
        _client.Dispose();
    }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        Interlocked.Increment(ref _requests);
        string host = request.RequestUri?.Host ?? string.Empty;
        // 只让 BMCLAPI 延迟探测成功，官方源一律 503。
        if (host.Contains("bmclapi", StringComparison.OrdinalIgnoreCase))
        {
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private static LocalSettings Settings(string source, string fallback) => new()
    {
        DownloadSource = source,
        DownloadFallbackSource = fallback,
    };

    [Theory]
    [InlineData("official", "official", false, false)]
    [InlineData("official", "none", false, false)]
    [InlineData("official", "bmcl", true, false)]
    [InlineData("region-global", "bmcl", true, false)]
    [InlineData("bmcl", "official", true, true)]
    [InlineData("bmcl", "none", true, true)]
    [InlineData("bmcl", "bmcl", true, true)]
    [InlineData("region-cn", "none", true, true)]
    [InlineData("none", "none", false, false)]
    public void Modrinth_mirror_policy_follows_resolved_download_source(string source, string fallback, bool mirrorAllowed, bool mirrorPreferred)
    {
        LocalSettings settings = Settings(source, fallback);
        DownloadSourceSettings.Apply(settings);

        Assert.Equal(mirrorAllowed, ModrinthResourceSearch.MirrorAllowed);
        Assert.Equal(mirrorPreferred, ModrinthResourceSearch.MirrorPreferred);
    }

    [Fact]
    public void Custom_source_does_not_enable_the_modrinth_community_mirror()
    {
        LocalSettings settings = Settings(DownloadSourceSettings.Custom, DownloadSourceSettings.Official);
        settings.CustomDownloadSourceUrl = "https://downloads.example.test/maven/";
        settings.CustomDownloadSourceName = "Example";

        DownloadSourceSettings.Apply(settings);

        Assert.False(ModrinthResourceSearch.MirrorAllowed);
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
    }

    [Fact]
    public void Normalized_keys_cover_auto_region_and_legacy_aliases()
    {
        Assert.Equal("auto", DownloadSourceSettings.Auto);
        Assert.Equal("region-cn", DownloadSourceSettings.RegionCn);
        Assert.Equal("region-global", DownloadSourceSettings.RegionGlobal);

        Assert.Equal(DownloadSourceSettings.Auto, DownloadSourceSettings.NormalizeKey(" AUTO "));
        Assert.Equal(DownloadSourceSettings.RegionCn, DownloadSourceSettings.NormalizeKey("cn"));
        Assert.Equal(DownloadSourceSettings.RegionCn, DownloadSourceSettings.NormalizeKey("china"));
        Assert.Equal(DownloadSourceSettings.RegionGlobal, DownloadSourceSettings.NormalizeKey("global"));
        Assert.Equal(DownloadSourceSettings.RegionGlobal, DownloadSourceSettings.NormalizeKey("overseas"));
        Assert.Equal(DownloadSourceSettings.Bmcl, DownloadSourceSettings.NormalizeKey("mirror"));
        Assert.Equal(DownloadSourceSettings.Bmcl, DownloadSourceSettings.NormalizeKey("BMCL"));
        Assert.Equal(DownloadSourceSettings.Official, DownloadSourceSettings.NormalizeKey("Official"));
        Assert.Equal(DownloadSourceSettings.Custom, DownloadSourceSettings.NormalizeKey("custom"));
        Assert.Equal(DownloadSourceSettings.None, DownloadSourceSettings.NormalizeKey("none"));
        Assert.Equal("unknown", DownloadSourceSettings.NormalizeKey("unknown"));
        Assert.Equal(string.Empty, DownloadSourceSettings.NormalizeKey(null));
    }

    [Fact]
    public void Sync_resolve_and_apply_use_heuristics_and_never_touch_the_network()
    {
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceSettings.Resolve(DownloadSourceSettings.RegionCn, Settings("region-cn", "auto"))!.Name);
        Assert.Equal(DownloadSources.Official.Name, DownloadSourceSettings.Resolve(DownloadSourceSettings.RegionGlobal, Settings("region-global", "auto"))!.Name);
        Assert.Equal(DownloadSources.Official.Name, DownloadSourceSettings.Resolve(DownloadSourceSettings.Official, Settings("official", "official"))!.Name);
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceSettings.Resolve(DownloadSourceSettings.Bmcl, Settings("bmcl", "official"))!.Name);
        Assert.Null(DownloadSourceSettings.Resolve(DownloadSourceSettings.None, Settings("official", "none")));

        // 未探测时 auto 走本地启发式（中文界面/UTC+8 → BMCL，其余官方）。
        DownloadSource heuristic = DownloadSourceSettings.HeuristicAutoSource();
        Assert.Equal(heuristic.Name, DownloadSourceSettings.Resolve(DownloadSourceSettings.Auto, Settings("auto", "none"))!.Name);
        Assert.Null(DownloadSourceSettings.AutoSelected);
        Assert.Equal(0, _requests);

        // 自动主源 + 回退 none：保留无回退。
        DownloadSourceSettings.Apply(Settings(DownloadSourceSettings.Auto, DownloadSourceSettings.None));
        Assert.Equal(heuristic.Name, DownloadSourceProvider.Active.Name);
        Assert.Null(DownloadSourceProvider.Fallback);
        Assert.True(DownloadSourceProvider.FallbackDisabled);

        // 自动主源 + 回退 auto：回退到互补的内置源。
        DownloadSourceSettings.Apply(Settings(DownloadSourceSettings.Auto, DownloadSourceSettings.Auto));
        Assert.Equal(heuristic.Name, DownloadSourceProvider.Active.Name);
        Assert.NotNull(DownloadSourceProvider.Fallback);
        Assert.NotEqual(DownloadSourceProvider.Active.Name, DownloadSourceProvider.Fallback!.Name);

        // 区域主源 + 回退 auto：回退到互补的内置源。
        DownloadSourceSettings.Apply(Settings(DownloadSourceSettings.RegionCn, DownloadSourceSettings.Auto));
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceProvider.Active.Name);
        Assert.Equal(DownloadSources.Official.Name, DownloadSourceProvider.Fallback!.Name);
        Assert.False(DownloadSourceProvider.FallbackDisabled);

        DownloadSourceSettings.Apply(Settings(DownloadSourceSettings.RegionGlobal, DownloadSourceSettings.Auto));
        Assert.Equal(DownloadSources.Official.Name, DownloadSourceProvider.Active.Name);
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceProvider.Fallback!.Name);

        // 显式重复的主源/回退源去重为空。
        DownloadSourceSettings.Apply(Settings(DownloadSourceSettings.Bmcl, DownloadSourceSettings.Bmcl));
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceProvider.Active.Name);
        Assert.Null(DownloadSourceProvider.Fallback);
        Assert.True(DownloadSourceProvider.FallbackDisabled);
        Assert.Single(DownloadSourceProvider.GetCandidateUrls("https://libraries.minecraft.net/org/ow2/asm/asm/9.7/asm-9.7.jar"));

        Assert.Equal(0, _requests);
    }

    [Fact]
    public void Custom_source_maps_https_base_and_falls_back_to_official_when_fallback_auto()
    {
        LocalSettings custom = Settings(DownloadSourceSettings.Custom, DownloadSourceSettings.Auto);
        custom.CustomDownloadSourceName = "我的镜像";
        custom.CustomDownloadSourceUrl = "https://mirror.example.com/";

        DownloadSourceSettings.Apply(custom);
        Assert.Equal("我的镜像", DownloadSourceProvider.Active.Name);
        Assert.Equal("https://mirror.example.com/mc/game/version_manifest_v2.json", DownloadSourceProvider.Active.LauncherMeta);
        Assert.Equal("https://mirror.example.com/assets", DownloadSourceProvider.Active.Resources);
        Assert.Equal("https://mirror.example.com/maven", DownloadSourceProvider.Active.Maven);
        Assert.NotNull(DownloadSourceProvider.Fallback);
        Assert.NotEqual("我的镜像", DownloadSourceProvider.Fallback!.Name);
        Assert.Contains(DownloadSourceProvider.Fallback.Name, new[] { DownloadSources.Bmcl.Name, DownloadSources.Official.Name });

        // 非 https 的自定义源无效 → 回落到官方主源。
        custom.CustomDownloadSourceUrl = "http://insecure.example.com";
        DownloadSourceSettings.Apply(custom);
        Assert.Equal(DownloadSources.Official.Name, DownloadSourceProvider.Active.Name);
    }

    [Fact]
    public async Task ApplyAsync_probes_latency_only_for_auto_and_selects_the_faster_reachable_source()
    {
        // 显式源（非 auto）：不探测、无任何网络请求。
        await DownloadSourceSettings.ApplyAsync(Settings(DownloadSourceSettings.RegionGlobal, DownloadSourceSettings.RegionCn));
        Assert.Equal(0, _requests);
        Assert.Equal(DownloadSources.Official.Name, DownloadSourceProvider.Active.Name);
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceProvider.Fallback!.Name);
        Assert.Null(DownloadSourceSettings.AutoSelected);

        // 主源 auto + 回退 auto：探测官方 / BMCL；官方 503 → 自动选 BMCL，回退为互补的官方。
        await DownloadSourceSettings.ApplyAsync(Settings(DownloadSourceSettings.Auto, DownloadSourceSettings.Auto));
        Assert.True(_requests >= 2);
        Assert.NotNull(DownloadSourceSettings.AutoSelected);
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceSettings.AutoSelected!.Name);
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceProvider.Active.Name);
        Assert.Equal(DownloadSources.Official.Name, DownloadSourceProvider.Fallback!.Name);

        // 探测结果会被缓存，同步 Apply / Resolve 立即使用，不再发请求。
        int requestsAfterProbe = _requests;
        DownloadSourceSettings.Apply(Settings(DownloadSourceSettings.Auto, DownloadSourceSettings.None));
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceProvider.Active.Name);
        Assert.Equal(requestsAfterProbe, _requests);
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceSettings.Resolve(DownloadSourceSettings.Auto, Settings("auto", "none"))!.Name);
        Assert.Equal(requestsAfterProbe, _requests);

        // 只有回退源是 auto 时也会先探测；主源保持显式官方源，回退源采用探测得到的 BMCLAPI。
        DownloadSourceSettings.InvalidateAutoSelection();
        await DownloadSourceSettings.ApplyAsync(Settings(DownloadSourceSettings.RegionGlobal, DownloadSourceSettings.Auto));
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceSettings.AutoSelected!.Name);
        Assert.Equal(DownloadSources.Official.Name, DownloadSourceProvider.Active.Name);
        Assert.Equal(DownloadSources.Bmcl.Name, DownloadSourceProvider.Fallback!.Name);
        Assert.True(_requests >= 4);

        // 所有探测失败时退回启发式，而不是抛异常。
        DownloadSourceSettings.InvalidateAutoSelection();
        DownloadSourceProvider.SetHttpForTests(new HttpClient(new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
        await DownloadSourceSettings.ApplyAsync(Settings(DownloadSourceSettings.Auto, DownloadSourceSettings.None));
        Assert.Equal(DownloadSourceSettings.HeuristicAutoSource().Name, DownloadSourceSettings.AutoSelected!.Name);
        Assert.Equal(DownloadSourceSettings.HeuristicAutoSource().Name, DownloadSourceProvider.Active.Name);
    }
}
