using System;
using System.Linq;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>页面缓存回收：最近最少使用的页面先被淘汰，当前页 / 过渡中的页 / 会话页受保护。</summary>
public sealed class PageCacheLruTests
{
    [Fact]
    public void Victim_is_the_least_recently_used_page()
    {
        var lru = new PageCacheLru();
        lru.Touch("home");
        lru.Touch("download");
        lru.Touch("instances");

        // 回到 home：download 变成最久没用的。
        lru.Touch("home");

        string? victim = lru.SelectVictim(new[] { "home", "download", "instances" }, _ => false);
        Assert.Equal("download", victim);
    }

    [Fact]
    public void Protected_pages_are_never_selected()
    {
        var lru = new PageCacheLru();
        lru.Touch("download");
        lru.Touch("instances");
        lru.Touch("home");

        string? victim = lru.SelectVictim(
            new[] { "download", "instances", "home" },
            id => id is "download" or "instances");

        Assert.Equal("home", victim);
    }

    [Fact]
    public void Returns_null_when_every_page_is_protected()
    {
        var lru = new PageCacheLru();
        lru.Touch("home");
        lru.Touch("settings");

        Assert.Null(lru.SelectVictim(new[] { "home", "settings" }, _ => true));
    }

    [Fact]
    public void Forgotten_pages_are_treated_as_oldest()
    {
        var lru = new PageCacheLru();
        lru.Touch("home");
        lru.Touch("music");
        lru.Forget("home");

        Assert.False(lru.Contains("home"));
        Assert.Equal("home", lru.SelectVictim(new[] { "music", "home" }, _ => false));
    }

    [Fact]
    public void Page_budget_evicts_down_to_the_limit()
    {
        var lru = new PageCacheLru();
        string[] cached = { "home", "download", "instances", "music", "settings", "creator" };
        foreach (string id in cached) lru.Touch(id);

        var remaining = cached.ToList();
        const int budget = 4;
        while (remaining.Count > budget)
        {
            // settings 是当前页：受保护，永远不会被选中。
            string victim = lru.SelectVictim(remaining, id => id == "settings")!;
            lru.Forget(victim);
            remaining.Remove(victim);
        }

        // 留下的是最近使用的四个：instances / music / settings / creator。
        Assert.Equal(new[] { "creator", "instances", "music", "settings" }, remaining.OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.Contains("settings", remaining);
    }
}
