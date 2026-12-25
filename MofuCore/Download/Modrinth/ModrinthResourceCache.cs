namespace MofuCore.Download.Modrinth;

/// <summary>Modrinth 资源详情的轻量内存 TTL 缓存（项目详情、单个版本、版本列表）。</summary>
internal sealed class ModrinthResourceCache
{
    private sealed record Entry(object? Value, DateTimeOffset ExpiresAt);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public static ModrinthResourceCache Shared { get; } = new();

    /// <summary>测试可注入假时钟；生产使用系统时钟。</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    public TimeSpan Duration { get; set; } = TimeSpan.FromMinutes(5);

    public bool TryGet<T>(string key, out T? value) where T : class
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out Entry? entry))
            {
                if (Clock.GetUtcNow() < entry.ExpiresAt)
                {
                    if (entry.Value is null)
                    {
                        value = null;
                        return true;
                    }
                    if (entry.Value is T typed)
                    {
                        value = typed;
                        return true;
                    }
                }
                else
                {
                    _entries.Remove(key);
                }
            }
        }
        value = null;
        return false;
    }

    public void Set(string key, object? value)
    {
        lock (_gate)
        {
            _entries[key] = new Entry(value, Clock.GetUtcNow() + Duration);
        }
    }

    public void Remove(string key)
    {
        lock (_gate)
        {
            _entries.Remove(key);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }
}
