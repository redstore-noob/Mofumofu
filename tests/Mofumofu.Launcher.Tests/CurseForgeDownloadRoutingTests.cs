using System.Collections.Generic;
using System.IO;
using MofuCore.Config;
using MofuCore.Download;
using MofuCore.Download.Modrinth;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

public sealed class CurseForgeDownloadRoutingTests
{
    [Fact]
    public void Resource_install_follows_official_priority_with_a_verified_mirror_fallback()
    {
        RunWithPolicy(allowMirror: true, preferMirror: false, () =>
        {
            string official = "https://edge.forgecdn.net/files/1234/567/example-mod.jar?token=abc";
            FastDownloadItem item = DownloadView.BuildCurseForgeDownloadItem(official, "temp.jar", 4096, "abc123");
            Assert.Equal(official, item.Url);
            Assert.Equal(["https://mod.mcimirror.top/files/1234/567/example-mod.jar?token=abc"], item.FallbackUrls);
            Assert.Equal(4096, item.Size);
            Assert.Equal("abc123", item.Sha1);
            Assert.Equal(SizeLimits.BundleEntryMaximumBytes, item.MaxBytes);
            Assert.True(item.GuardRedirects);
        });
    }

    [Fact]
    public void Mirror_primary_resource_install_keeps_the_official_url_as_fallback()
    {
        RunWithPolicy(allowMirror: true, preferMirror: true, () =>
        {
            string official = "https://edge.forgecdn.net/files/1234/567/example-mod.jar";
            FastDownloadItem item = DownloadView.BuildCurseForgeDownloadItem(official, "temp.jar", 0, null);
            Assert.Equal("https://mod.mcimirror.top/files/1234/567/example-mod.jar", item.Url);
            Assert.Equal([official], item.FallbackUrls);
            Assert.Equal(0, item.Size);
            Assert.Null(item.Sha1);
        });
    }

    [Fact]
    public void Disabled_mirror_never_builds_a_mirror_url_for_resource_installs()
    {
        RunWithPolicy(allowMirror: false, preferMirror: false, () =>
        {
            string official = "https://edge.forgecdn.net/files/1234/567/example-mod.jar";
            FastDownloadItem item = DownloadView.BuildCurseForgeDownloadItem(official, "temp.jar", 100, null);
            Assert.Equal(official, item.Url);
            Assert.Null(item.FallbackUrls);
        });
    }

    private static void RunWithPolicy(bool allowMirror, bool preferMirror, System.Action assertions)
    {
        bool previousAllowed = ModrinthResourceSearch.MirrorAllowed;
        bool previousPreferred = ModrinthResourceSearch.MirrorPreferred;
        ModrinthResourceSearch.SetMirrorPolicy(allowMirror, preferMirror);
        try
        {
            assertions();
        }
        finally
        {
            ModrinthResourceSearch.SetMirrorPolicy(previousAllowed, previousPreferred);
        }
    }
}
