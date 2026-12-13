using System;
using System.Collections.Generic;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 页面缓存的最近使用排序：只记录「哪个页面最近被打开过」，
/// 由调用方决定哪些键受保护（当前页、正在过渡的页、持有会话的页）。
/// 淘汰逻辑独立出来才能在没有窗口的情况下直接测试。
/// </summary>
public sealed class PageCacheLru
{
    private readonly Dictionary<string, long> _lastUsed = new(StringComparer.Ordinal);
    private long _counter;

    /// <summary>记一次使用。</summary>
    public void Touch(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        _lastUsed[id] = ++_counter;
    }

    public void Forget(string id) => _lastUsed.Remove(id);

    public void Clear() => _lastUsed.Clear();

    public bool Contains(string id) => _lastUsed.ContainsKey(id);

    public int Count => _lastUsed.Count;

    /// <summary>
    /// 在 <paramref name="cached"/> 里挑一个最久没用的键；
    /// <paramref name="isProtected"/> 返回 true 的键永不淘汰。没有可淘汰的键时返回 null。
    /// </summary>
    public string? SelectVictim(IEnumerable<string> cached, Func<string, bool> isProtected)
    {
        string? victim = null;
        long oldest = long.MaxValue;

        foreach (string id in cached)
        {
            if (isProtected(id)) continue;

            long used = _lastUsed.TryGetValue(id, out long value) ? value : 0;
            if (victim is not null && used >= oldest) continue;

            oldest = used;
            victim = id;
        }

        return victim;
    }
}
