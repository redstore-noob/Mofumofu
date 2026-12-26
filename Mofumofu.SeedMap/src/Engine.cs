// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// Copyright (c) 2026 RZeroF1.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
namespace RZeroF1.Minecraft.SeedMap;

/// <summary>为单个视口提供有容量上限的数据缓存，不持有 XAML 对象或长期存活的 Native 句柄。</summary>
public sealed class Engine : IDisposable
{
    public const int TileSize = 128;
    public const long CacheBudget = 48 * 1024 * 1024;
    public readonly record struct TileKey(int Step, int X, int Z);
    private sealed record CacheEntry(int[] Ids, LinkedListNode<TileKey> Node);
    private readonly World _world;
    private readonly SemaphoreSlim _workers = new(2);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<TileKey, CacheEntry> _cache = new();
    private readonly LinkedList<TileKey> _lru = new();
    private readonly object _gate = new();
    private readonly Dictionary<(int Type, int X, int Z), StructureHit?> _regions = new();
    private readonly Queue<(int Type, int X, int Z)> _regionOrder = new();
    private StructureHit[]? _strongholds;
    private long _bytes;
    private bool _disposed;
    public long CacheBytes { get { lock (_gate) return _bytes; } }
    public int CacheCount { get { lock (_gate) return _cache.Count; } }
    public World World => _world;
    public Engine(World world) => _world = world;

    public async Task<int[]> TileAsync(TileKey key, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cache.TryGetValue(key, out var entry))
            {
                _lru.Remove(entry.Node); _lru.AddFirst(entry.Node);
                return entry.Ids;
            }
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _lifetime.Token);
        var ct = linked.Token;
        await _workers.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ids = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var generator = Api.Create(_world);
                var data = new int[TileSize * TileSize];
                Array.Fill(data, -1);
                long x = (long)key.X * TileSize * key.Step, z = (long)key.Z * TileSize * key.Step;
                for (int row = 0; row < TileSize; row += 16)
                {
                    ct.ThrowIfCancellationRequested();
                    long wz = z + (long)row * key.Step;
                    int left = Math.Max(0, (int)Math.Ceiling((-Api.WorldLimit - (double)x) / key.Step));
                    int top = Math.Max(0, (int)Math.Ceiling((-Api.WorldLimit - (double)wz) / key.Step));
                    int right = Math.Min(TileSize, (int)Math.Ceiling((Api.WorldLimit - (double)x) / key.Step));
                    int bottom = Math.Min(16, (int)Math.Ceiling((Api.WorldLimit - (double)wz) / key.Step));
                    if (right <= left || bottom <= top) continue;
                    int[] strip = Api.Generate(generator, x + (long)left * key.Step, wz + (long)top * key.Step,
                        right - left, bottom - top, key.Step, _world.Y);
                    for (int r = top; r < bottom; r++)
                        Array.Copy(strip, (r - top) * (right - left), data, (row + r) * TileSize + left, right - left);
                }
                return data;
            }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed) throw new OperationCanceledException(ct);
                if (!_cache.ContainsKey(key))
                {
                    _cache.Add(key, new(ids, _lru.AddFirst(key)));
                    _bytes += ids.LongLength * sizeof(int);
                }
                while (_bytes > CacheBudget && _lru.Last is { } last)
                {
                    _bytes -= _cache[last.Value].Ids.LongLength * sizeof(int);
                    _cache.Remove(last.Value); _lru.RemoveLast();
                }
            }
            return ids;
        }
        finally { _workers.Release(); }
    }

    public async Task<(List<StructureHit> Hits, bool Limited)> QueryStructuresAsync(
        Bounds bounds, IReadOnlyList<StructureInfo> types, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _lifetime.Token);
        var ct = linked.Token;
        await _workers.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var generator = Api.Create(_world);
                var hits = new List<StructureHit>();
                var seen = new HashSet<(int, int, int)>();
                bool limited = false;
                int work = 0;
                foreach (var type in types)
                {
                    ct.ThrowIfCancellationRequested();
                    if (type.Id == 100)
                    {
                        StructureHit[]? strongholds;
                        lock (_gate) strongholds = _strongholds;
                        strongholds ??= Api.Strongholds(generator);
                        lock (_gate) { if (!_disposed) _strongholds = strongholds; }
                        ct.ThrowIfCancellationRequested();
                        foreach (var hit in strongholds)
                            if (bounds.Contains(hit.X, hit.Z)) hits.Add(hit);
                        continue;
                    }
                    int size = type.RegionBlocks;
                    int x0 = Api.FloorDiv(bounds.MinX, size), x1 = Api.FloorDiv(bounds.MaxX - 1, size);
                    int z0 = Api.FloorDiv(bounds.MinZ, size), z1 = Api.FloorDiv(bounds.MaxZ - 1, size);
                    long count = (long)(x1 - x0 + 1) * (z1 - z0 + 1);
                    if (count > 6000 || count + work > 12000) { limited = true; continue; }
                    work += (int)count;
                    for (int z = z0; z <= z1; z++)
                        for (int x = x0; x <= x1; x++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var key = (type.Id, x, z);
                            StructureHit? hit;
                            bool cached;
                            lock (_gate) cached = _regions.TryGetValue(key, out hit);
                            if (!cached)
                            {
                                hit = Api.QueryRegion(generator, type.Id, x, z);
                                lock (_gate)
                                {
                                    if (!_disposed && !_regions.ContainsKey(key))
                                    {
                                        _regions.Add(key, hit); _regionOrder.Enqueue(key);
                                        while (_regions.Count > 8192) _regions.Remove(_regionOrder.Dequeue());
                                    }
                                }
                            }
                            if (hit is not null && bounds.Contains(hit.X, hit.Z) && seen.Add((hit.Type, hit.X, hit.Z)))
                                hits.Add(hit);
                        }
                }
                return (hits, limited);
            }, ct).ConfigureAwait(false);
        }
        finally { _workers.Release(); }
    }

    public async Task<(int X, int Z)?> FindBiomeAsync(int biome, int centerX, int centerZ, int radius, CancellationToken ct)
    {
        const int step = 32;
        if (radius < 0) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        ct = linked.Token;
        await _workers.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var generator = Api.Create(_world);
                long cx = Api.FloorDiv(centerX, step), cz = Api.FloorDiv(centerZ, step);
                // 扫描到 ceil(radius / step) 环：多出来的外环里仍可能有距离 <= radius 的网格点
                //（例如圆心 (31,31)、半径 40 时 (64,32) 距离 33，落在第 2 环）。
                long maxRing = ((long)radius + step - 1) / step;
                long worldRing = 2L * (Api.WorldLimit / step) + 2;
                if (maxRing > worldRing) maxRing = worldRing;
                long radiusSquared = (long)radius * radius;
                for (long ring = 0; ring <= maxRing; ring++)
                    for (long dz = -ring; dz <= ring; dz++)
                        for (long dx = -ring; dx <= ring; dx++)
                        {
                            if (ring > 0 && Math.Abs(dx) != ring && Math.Abs(dz) != ring) continue;
                            ct.ThrowIfCancellationRequested();
                            long x = (cx + dx) * step, z = (cz + dz) * step;
                            if (Math.Abs(x) >= Api.WorldLimit || Math.Abs(z) >= Api.WorldLimit) continue;
                            // 旧实现只按网格环号限制，角点 / 取整偏移会把半径外的点当结果返回；
                            // 这里按真实欧氏距离过滤，保证返回值一定落在请求半径内。
                            long ox = x - centerX, oz = z - centerZ;
                            if (ox * ox + oz * oz > radiusSquared) continue;
                            if (Api.Generate(generator, x, z, 1, 1, 1, _world.Y)[0] == biome) return ((int X, int Z)?)((int)x, (int)z);
                        }
                return null;
            }, ct).ConfigureAwait(false);
        }
        finally { _workers.Release(); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            _cache.Clear(); _lru.Clear(); _bytes = 0;
            _regions.Clear(); _regionOrder.Clear(); _strongholds = null;
        }
        // In-flight work owns callbacks until it finishes; no unmanaged handles here.
    }
}
