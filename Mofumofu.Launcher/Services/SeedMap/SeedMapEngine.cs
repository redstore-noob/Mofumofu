using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sdk = RZeroF1.Minecraft.SeedMap;

namespace Mofumofu.Launcher.Services.SeedMap;

/// <summary>
/// Adapter over the Cubiomes-backed seed map SDK. Terrain samples, structure placements and
/// stronghold positions come from the SDK; the spawn estimate and nearest-structure search
/// are the only locally computed helpers because the SDK exposes no spawn API.
/// </summary>
public sealed class SeedMapEngine : IDisposable
{
    private const int WorldLimit = 30_000_000;
    private const int SamplingY = 64;
    private const int BiomeSampleStep = 4;
    private const int TerrainCellSize = 4;
    private const int MaximumTilesPerRender = 36;
    private const int MinimumStructureSearchRadius = 8;
    private const int MaximumStructureSearchRadius = 64;

    private readonly Sdk.World _world;
    private readonly Sdk.Engine _engine;
    private readonly Sdk.Generator _generator;
    private readonly IReadOnlyList<SeedMapBiomeInfo> _biomes;
    private readonly IReadOnlyDictionary<int, SeedMapBiomeInfo> _biomeById;
    private readonly IReadOnlyList<SeedMapStructureDef> _structures;
    private readonly IReadOnlyDictionary<int, SeedMapStructureDef> _structureByType;
    private readonly IReadOnlyDictionary<int, Sdk.StructureInfo> _sdkStructuresByType;
    private readonly bool _hasStronghold;
    private readonly object _generatorGate = new();
    private readonly object _strongholdGate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Task<IReadOnlyList<SeedMapStructure>>? _strongholdTask;
    private IReadOnlyList<SeedMapStructure>? _strongholds;
    private bool _disposed;

    public SeedMapEngine(long seed, SeedMapVersion version, SeedMapDimension dimension)
    {
        Seed = seed;
        Version = version;
        Dimension = dimension;
        _world = new Sdk.World(seed, version.NativeId, SeedMapDimensions.ToSdk(dimension), SamplingY);
        _generator = Sdk.Api.Create(_world);
        try
        {
            _engine = new Sdk.Engine(_world);
        }
        catch
        {
            _generator.Dispose();
            throw;
        }

        _biomes = SeedMapBiomes.For(version, dimension);
        _biomeById = _biomes.GroupBy(biome => biome.Id).ToDictionary(group => group.Key, group => group.First());
        _structures = SeedMapStructures.For(version, dimension);
        _structureByType = _structures.GroupBy(def => def.Type).ToDictionary(group => group.Key, group => group.First());
        _sdkStructuresByType = Sdk.Api.Structures(version.NativeId, _world.Dimension)
            .GroupBy(info => info.Id)
            .ToDictionary(group => group.Key, group => group.First());
        _hasStronghold = dimension == SeedMapDimension.Overworld && _structures.Any(def => def.IsStronghold);
        if (!_hasStronghold)
        {
            _strongholds = [];
        }
    }

    public long Seed { get; }

    public SeedMapVersion Version { get; }

    public SeedMapDimension Dimension { get; }

    public IReadOnlyList<SeedMapBiomeInfo> Biomes => _biomes;

    public IReadOnlyList<SeedMapStructureDef> Structures => _structures;

    public bool StrongholdsReady => !_hasStronghold || Volatile.Read(ref _strongholds) is not null;

    public SeedMapBiomeInfo GetBiomeInfo(int biomeId)
    {
        return _biomeById.TryGetValue(biomeId, out SeedMapBiomeInfo? info)
            ? info
            : SeedMapBiomeInfo.Unknown(biomeId);
    }

    /// <summary>Single-point biome query at Y=64. Slow-ish; use for the cursor and tests, not for tile rendering.</summary>
    public int GetBiomeIdAt(double x, double z)
    {
        ThrowIfDisposed();
        long sampleX = ClampAligned(AlignToStep(x, BiomeSampleStep), BiomeSampleStep);
        long sampleZ = ClampAligned(AlignToStep(z, BiomeSampleStep), BiomeSampleStep);
        lock (_generatorGate)
        {
            ThrowIfDisposed();
            int[] samples = Sdk.Api.Generate(_generator, sampleX, sampleZ, 1, 1, BiomeSampleStep, SamplingY);
            return samples.Length > 0 ? samples[0] : 0;
        }
    }

    public SeedMapBiomeInfo GetBiomeAt(double x, double z) => GetBiomeInfo(GetBiomeIdAt(x, z));

    /// <summary>
    /// Renders a terrain image for the current viewport using SDK biome tiles. Sampling density is
    /// chosen from <paramref name="blocksPerPixel"/>; the result is a BGRA buffer.
    /// </summary>
    public async Task<SeedMapTerrainImage> RenderTerrainAsync(
        double centerX,
        double centerZ,
        double blocksPerPixel,
        int pixelWidth,
        int pixelHeight,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        pixelWidth = Math.Clamp(pixelWidth, 1, 4096);
        pixelHeight = Math.Clamp(pixelHeight, 1, 4096);
        blocksPerPixel = Math.Clamp(blocksPerPixel, 0.01, 64.0);

        int step = SelectSamplingStep(blocksPerPixel);
        int tileBlocks = step * 128;
        int minTileX;
        int maxTileX;
        int minTileZ;
        int maxTileZ;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double halfWidth = pixelWidth / 2.0 * blocksPerPixel;
            double halfHeight = pixelHeight / 2.0 * blocksPerPixel;
            long firstTile = FloorDiv(-WorldLimit, tileBlocks);
            long lastTile = FloorDiv(WorldLimit - 1, tileBlocks);
            minTileX = (int)Math.Clamp(
                FloorDiv((long)Math.Floor(centerX - halfWidth), tileBlocks),
                firstTile,
                lastTile);
            maxTileX = (int)Math.Clamp(
                FloorDiv((long)Math.Floor(centerX + halfWidth), tileBlocks),
                firstTile,
                lastTile);
            minTileZ = (int)Math.Clamp(
                FloorDiv((long)Math.Floor(centerZ - halfHeight), tileBlocks),
                firstTile,
                lastTile);
            maxTileZ = (int)Math.Clamp(
                FloorDiv((long)Math.Floor(centerZ + halfHeight), tileBlocks),
                firstTile,
                lastTile);

            long tileCount = (long)(maxTileX - minTileX + 1) * (maxTileZ - minTileZ + 1);
            if (tileCount <= MaximumTilesPerRender || step >= 256)
            {
                break;
            }

            step = NextSamplingStep(step);
            tileBlocks = step * 128;
        }

        var tiles = new Dictionary<(int X, int Z), int[]>();
        var tileGate = new object();
        var tileTasks = new List<Task>();
        for (int tileZ = minTileZ; tileZ <= maxTileZ; tileZ++)
        {
            for (int tileX = minTileX; tileX <= maxTileX; tileX++)
            {
                int x = tileX;
                int z = tileZ;
                tileTasks.Add(FetchTileAsync(x, z));
            }
        }

        await Task.WhenAll(tileTasks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] pixels = new byte[pixelWidth * pixelHeight * 4];
        double originX = centerX - pixelWidth / 2.0 * blocksPerPixel;
        double originZ = centerZ - pixelHeight / 2.0 * blocksPerPixel;

        // Per-pixel sampling from the fetched biome tiles keeps every biome border crisp
        // regardless of zoom level; the tile probe coordinates are precomputed per column/row.
        var tileXs = new int[pixelWidth];
        var sampleXs = new int[pixelWidth];
        for (int x = 0; x < pixelWidth; x++)
        {
            double worldX = originX + (x + 0.5) * blocksPerPixel;
            long clampedX = (long)Math.Clamp(Math.Floor(worldX), -WorldLimit, WorldLimit - 1);
            int tileX = (int)FloorDiv(clampedX, tileBlocks);
            long localX = clampedX - (long)tileX * tileBlocks;
            tileXs[x] = tileX;
            sampleXs[x] = (int)Math.Clamp(localX / step, 0, 127);
        }

        var tileZs = new int[pixelHeight];
        var sampleZs = new int[pixelHeight];
        for (int y = 0; y < pixelHeight; y++)
        {
            double worldZ = originZ + (y + 0.5) * blocksPerPixel;
            long clampedZ = (long)Math.Clamp(Math.Floor(worldZ), -WorldLimit, WorldLimit - 1);
            int tileZ = (int)FloorDiv(clampedZ, tileBlocks);
            long localZ = clampedZ - (long)tileZ * tileBlocks;
            tileZs[y] = tileZ;
            sampleZs[y] = (int)Math.Clamp(localZ / step, 0, 127);
        }

        int[] biomeIds = new int[pixelWidth * pixelHeight];
        for (int y = 0; y < pixelHeight; y++)
        {
            if ((y & 31) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int tileZ = tileZs[y];
            int sampleZ = sampleZs[y];
            int row = y * pixelWidth;
            int activeTileX = int.MinValue;
            int[]? activeTile = null;
            for (int x = 0; x < pixelWidth; x++)
            {
                int tileX = tileXs[x];
                if (tileX != activeTileX)
                {
                    activeTileX = tileX;
                    activeTile = tiles.TryGetValue((tileX, tileZ), out int[]? found) ? found : null;
                }

                int biomeId;
                if (activeTile is not null)
                {
                    biomeId = activeTile[sampleZ * 128 + sampleXs[x]];
                }
                else
                {
                    biomeId = GetBiomeIdAt(
                        originX + (x + 0.5) * blocksPerPixel,
                        originZ + (y + 0.5) * blocksPerPixel);
                }

                biomeIds[row + x] = biomeId;
            }
        }

        // Palette lookup cache so per-pixel shading does not re-resolve biome colors.
        var palette = new Dictionary<int, (int Red, int Green, int Blue)>();
        for (int y = 0; y < pixelHeight; y++)
        {
            if ((y & 31) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            double worldZ = originZ + (y + 0.5) * blocksPerPixel;
            int row = y * pixelWidth;
            for (int x = 0; x < pixelWidth; x++)
            {
                int biomeId = biomeIds[row + x];
                if (!palette.TryGetValue(biomeId, out (int Red, int Green, int Blue) color))
                {
                    uint rgb = GetBiomeInfo(biomeId).Rgb;
                    color = ((int)(rgb >> 16 & 0xFF), (int)(rgb >> 8 & 0xFF), (int)(rgb & 0xFF));
                    palette[biomeId] = color;
                }

                double worldX = originX + (x + 0.5) * blocksPerPixel;
                // Soft value-noise relief: gentle brightness drift plus a light-from-top-left
                // emboss so large flat regions do not look like a solid paint bucket.
                double noise = ValueNoise(worldX / 112.0, worldZ / 112.0);
                double noiseRight = ValueNoise((worldX + 12.0) / 112.0, worldZ / 112.0);
                double noiseDown = ValueNoise(worldX / 112.0, (worldZ + 12.0) / 112.0);
                double shade = 0.955
                    + (noise - 0.5) * 0.055
                    + ((noiseRight - noise) * 0.45 + (noiseDown - noise) * 0.85) * 0.65;

                // A single-side 1px border line where the biome changes like a cartographic outline.
                bool border = (x + 1 < pixelWidth && biomeIds[row + x + 1] != biomeId)
                    || (y + 1 < pixelHeight && biomeIds[row + pixelWidth + x] != biomeId);
                if (border)
                {
                    shade *= 0.82;
                }

                shade = Math.Clamp(shade, 0.78, 1.05);
                byte red = (byte)Math.Clamp((int)(color.Red * shade), 0, 255);
                byte green = (byte)Math.Clamp((int)(color.Green * shade), 0, 255);
                byte blue = (byte)Math.Clamp((int)(color.Blue * shade), 0, 255);
                int offset = (row + x) * 4;
                pixels[offset] = blue;
                pixels[offset + 1] = green;
                pixels[offset + 2] = red;
                pixels[offset + 3] = 255;
            }
        }

        return new SeedMapTerrainImage(pixels, pixelWidth, pixelHeight, step);

        async Task FetchTileAsync(int tileX, int tileZ)
        {
            int[] data = await _engine
                .TileAsync(new Sdk.Engine.TileKey(Step: step, X: tileX, Z: tileZ), cancellationToken)
                .ConfigureAwait(false);
            lock (tileGate)
            {
                tiles[(tileX, tileZ)] = data;
            }
        }
    }

    /// <summary>
    /// Queries regular structure placements for the area. Strongholds are returned once the
    /// background warmup has finished; the caller can refresh when <see cref="SeedMapStructuresResult.StrongholdsPending"/> is set.
    /// </summary>
    public async Task<SeedMapStructuresResult> GetStructuresInAreaAsync(
        double minX,
        double minZ,
        double maxX,
        double maxZ,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var results = new List<SeedMapStructure>();
        bool limited = false;

        List<SeedMapStructureDef> regularDefs = _structures.Where(def => !def.IsStronghold && def.RegionBlocks > 0).ToList();
        if (regularDefs.Count > 0)
        {
            var sdkTypes = new List<Sdk.StructureInfo>();
            foreach (SeedMapStructureDef def in regularDefs)
            {
                if (_sdkStructuresByType.TryGetValue(def.Type, out Sdk.StructureInfo? info))
                {
                    sdkTypes.Add(info);
                }
            }

            if (sdkTypes.Count > 0 && TryGetQueryBounds(minX, minZ, maxX, maxZ, out Sdk.Bounds bounds))
            {
                var (hits, isLimited) = await _engine
                    .QueryStructuresAsync(bounds, sdkTypes, cancellationToken)
                    .ConfigureAwait(false);
                limited = isLimited;
                foreach (Sdk.StructureHit hit in hits)
                {
                    if (!_structureByType.TryGetValue(hit.Type, out SeedMapStructureDef? def))
                    {
                        continue;
                    }

                    SeedMapStructure structure = ToStructure(def, hit);
                    if (structure.X >= minX && structure.X <= maxX &&
                        structure.Z >= minZ && structure.Z <= maxZ)
                    {
                        results.Add(structure);
                    }
                }
            }
        }

        bool strongholdsPending = false;
        SeedMapStructureDef? strongholdDef = _structures.FirstOrDefault(def => def.IsStronghold);
        if (strongholdDef is not null)
        {
            IReadOnlyList<SeedMapStructure>? strongholds = Volatile.Read(ref _strongholds);
            if (strongholds is null)
            {
                strongholdsPending = true;
            }
            else
            {
                foreach (SeedMapStructure structure in strongholds)
                {
                    if (structure.X >= minX && structure.X <= maxX &&
                        structure.Z >= minZ && structure.Z <= maxZ)
                    {
                        results.Add(structure);
                    }
                }
            }
        }

        return new SeedMapStructuresResult(
            results.OrderBy(structure => structure.Def.Key, StringComparer.Ordinal)
                .ThenBy(structure => structure.X)
                .ThenBy(structure => structure.Z)
                .ToList(),
            limited,
            strongholdsPending);
    }

    /// <summary>Computes stronghold positions once in the background (SDK has no cancellation for this call).</summary>
    public Task<IReadOnlyList<SeedMapStructure>> GetStrongholdsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (Volatile.Read(ref _strongholds) is { } ready)
        {
            return Task.FromResult(ready);
        }

        Task<IReadOnlyList<SeedMapStructure>> task;
        lock (_strongholdGate)
        {
            if (Volatile.Read(ref _strongholds) is { } existing)
            {
                return Task.FromResult(existing);
            }

            _strongholdTask ??= Task.Run(ComputeStrongholds, _lifetime.Token);
            task = _strongholdTask;
        }

        return task.WaitAsync(cancellationToken);
    }

    /// <summary>Finds the nearest structure of one type by walking structure regions around the center.</summary>
    public Task<SeedMapStructure?> FindNearestAsync(
        SeedMapStructureDef def,
        double centerX,
        double centerZ,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return Task.Run(() => FindNearestCore(def, centerX, centerZ, cancellationToken), cancellationToken);
    }

    /// <summary>Searches a biome through the SDK; small biomes may be missed (SDK limitation).</summary>
    public async Task<SeedMapPoint?> FindBiomeAsync(
        int biomeId,
        int centerX,
        int centerZ,
        int radius,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var found = await _engine.FindBiomeAsync(biomeId, centerX, centerZ, radius, cancellationToken)
            .ConfigureAwait(false);
        return found is { } location
            ? new SeedMapPoint(location.Item1 + 0.5, location.Item2 + 0.5)
            : null;
    }

    public bool IsSlimeChunk(int chunkX, int chunkZ)
    {
        ThrowIfDisposed();
        return Sdk.Api.IsSlimeChunk(Seed, chunkX, chunkZ);
    }

    /// <summary>Approximate world-spawn estimate; the SDK has no spawn API.</summary>
    public Task<SeedMapPoint> FindSpawnAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return Task.Run(() => FindSpawnCore(cancellationToken), cancellationToken);
    }

    private SeedMapPoint FindSpawnCore(CancellationToken cancellationToken)
    {
        if (Dimension != SeedMapDimension.Overworld)
        {
            return new SeedMapPoint(0, 0);
        }

        const int step = 64;
        using Sdk.Generator generator = Sdk.Api.Create(_world);
        for (int ring = 0; ring <= 300; ring++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = -ring; x <= ring; x++)
            {
                for (int z = -ring; z <= ring; z++)
                {
                    if (ring > 0 && Math.Abs(x) != ring && Math.Abs(z) != ring)
                    {
                        continue;
                    }

                    // Sample at biome scale 4 rather than the coarse step-64 grid: coarse
                    // samples describe an area and can disagree with the point biome the map
                    // shows, which would make the estimated spawn point lie in a river/ocean.
                    int[] samples = Sdk.Api.Generate(
                        generator,
                        (long)x * step,
                        (long)z * step,
                        1,
                        1,
                        BiomeSampleStep,
                        SamplingY);
                    if (samples.Length > 0 && GetBiomeInfo(samples[0]).IsSpawnable)
                    {
                        return new SeedMapPoint(x * step + 0.5, z * step + 0.5);
                    }
                }
            }
        }

        return new SeedMapPoint(0, 0);
    }

    private IReadOnlyList<SeedMapStructure> ComputeStrongholds()
    {
        SeedMapStructureDef? def = _structures.FirstOrDefault(structure => structure.IsStronghold);
        if (def is null)
        {
            return [];
        }

        try
        {
            using Sdk.Generator generator = Sdk.Api.Create(_world);
            Sdk.StructureHit[] hits = Sdk.Api.Strongholds(generator);
            IReadOnlyList<SeedMapStructure> completed = hits
                .Select(hit => ToStructure(def, hit))
                .OrderBy(structure => structure.X)
                .ThenBy(structure => structure.Z)
                .ToArray();
            Volatile.Write(ref _strongholds, completed);
            return completed;
        }
        catch (Exception)
        {
            // An unsupported backend version yields no stronghold overlay rather than breaking the map.
            IReadOnlyList<SeedMapStructure> empty = [];
            Volatile.Write(ref _strongholds, empty);
            return empty;
        }
    }

    private SeedMapStructure? FindNearestCore(
        SeedMapStructureDef def,
        double centerX,
        double centerZ,
        CancellationToken cancellationToken)
    {
        if (!_structureByType.TryGetValue(def.Type, out SeedMapStructureDef? known))
        {
            return null;
        }

        if (known.IsStronghold)
        {
            IReadOnlyList<SeedMapStructure> strongholds = GetStrongholdsAsync(cancellationToken).GetAwaiter().GetResult();
            SeedMapStructure? closest = null;
            double closestDistance = double.MaxValue;
            foreach (SeedMapStructure structure in strongholds)
            {
                double distance = structure.DistanceTo(centerX, centerZ);
                if (distance < closestDistance)
                {
                    closest = structure;
                    closestDistance = distance;
                }
            }

            return closest;
        }

        if (known.RegionBlocks <= 0)
        {
            return null;
        }

        int regionBlocks = known.RegionBlocks;
        int centerRegionX = (int)FloorDiv((long)Math.Floor(centerX), regionBlocks);
        int centerRegionZ = (int)FloorDiv((long)Math.Floor(centerZ), regionBlocks);
        int maxRadius = Math.Clamp(6000 / regionBlocks, MinimumStructureSearchRadius, MaximumStructureSearchRadius);
        using Sdk.Generator generator = Sdk.Api.Create(_world);
        SeedMapStructure? best = null;
        double bestDistance = double.MaxValue;

        for (int radius = 0; radius <= maxRadius; radius++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int dx = -radius; dx <= radius; dx++)
            {
                for (int dz = -radius; dz <= radius; dz++)
                {
                    if (radius > 0 && Math.Abs(dx) != radius && Math.Abs(dz) != radius)
                    {
                        continue;
                    }

                    Sdk.StructureHit? hit = Sdk.Api.QueryRegion(
                        generator,
                        known.Type,
                        centerRegionX + dx,
                        centerRegionZ + dz);
                    if (hit is null)
                    {
                        continue;
                    }

                    SeedMapStructure candidate = ToStructure(known, hit);
                    double distance = candidate.DistanceTo(centerX, centerZ);
                    if (distance < bestDistance)
                    {
                        best = candidate;
                        bestDistance = distance;
                    }
                }
            }

            if (best is not null && radius * regionBlocks > bestDistance + regionBlocks)
            {
                break;
            }
        }

        return best;
    }

    private SeedMapStructure ToStructure(SeedMapStructureDef def, Sdk.StructureHit hit)
    {
        // SDK hits are candidate chunk block origins; normalize to the chunk center used by the map UI.
        return new SeedMapStructure(def, Seed, hit.X >> 4, hit.Z >> 4);
    }

    private static bool TryGetQueryBounds(
        double minX,
        double minZ,
        double maxX,
        double maxZ,
        out Sdk.Bounds bounds)
    {
        long minBlockX = Clamp(Math.Floor(minX), -WorldLimit, WorldLimit - 1);
        long minBlockZ = Clamp(Math.Floor(minZ), -WorldLimit, WorldLimit - 1);
        long maxBlockX = Clamp(Math.Floor(maxX), -WorldLimit, WorldLimit - 1);
        long maxBlockZ = Clamp(Math.Floor(maxZ), -WorldLimit, WorldLimit - 1);
        if (maxBlockX < minBlockX || maxBlockZ < minBlockZ)
        {
            bounds = default;
            return false;
        }

        bounds = new Sdk.Bounds(
            (int)minBlockX,
            (int)minBlockZ,
            (int)Math.Min(maxBlockX + 1, WorldLimit),
            (int)Math.Min(maxBlockZ + 1, WorldLimit));
        return true;
    }

    private static int SelectSamplingStep(double blocksPerPixel)
    {
        double blocksPerCell = Math.Max(0.01, blocksPerPixel * TerrainCellSize);
        int step = 1;
        foreach (int candidate in new[] { 1, 4, 16, 64, 256 })
        {
            step = candidate;
            if (candidate >= blocksPerCell)
            {
                break;
            }
        }

        return step;
    }

    private static int NextSamplingStep(int step)
    {
        return step switch
        {
            < 4 => 4,
            < 16 => 16,
            < 64 => 64,
            _ => 256,
        };
    }

    private static long AlignToStep(double value, int step)
    {
        return (long)Math.Floor(value / step) * step;
    }

    private static long ClampAligned(long value, int step)
    {
        long first = FloorDiv(-WorldLimit, step) * step;
        long last = (WorldLimit - 1) / step * step;
        return Math.Clamp(value, first, last);
    }

    private static long Clamp(double value, double min, double max)
    {
        return (long)Math.Clamp(value, min, max);
    }

    private static long FloorDiv(long value, long divisor)
    {
        long quotient = value / divisor;
        if (value % divisor != 0 && value < 0)
        {
            quotient--;
        }

        return quotient;
    }

    private static double ValueNoise(double x, double z)
    {
        double floorX = Math.Floor(x);
        double floorZ = Math.Floor(z);
        int cellX = (int)floorX;
        int cellZ = (int)floorZ;
        double tx = x - floorX;
        double tz = z - floorZ;
        tx = tx * tx * (3.0 - 2.0 * tx);
        tz = tz * tz * (3.0 - 2.0 * tz);
        double topLeft = Hash01(cellX, cellZ);
        double topRight = Hash01(cellX + 1, cellZ);
        double bottomLeft = Hash01(cellX, cellZ + 1);
        double bottomRight = Hash01(cellX + 1, cellZ + 1);
        return topLeft
            + (topRight - topLeft) * tx
            + (bottomLeft - topLeft) * tz
            + (topLeft - topRight - bottomLeft + bottomRight) * tx * tz;
    }

    private static double Hash01(int x, int z)
    {
        unchecked
        {
            uint hash = (uint)x * 374761393u + (uint)z * 668265263u;
            hash = (hash ^ (hash >> 13)) * 1274126177u;
            hash ^= hash >> 16;
            return (hash & 0xFFFFFF) / 16777216.0;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SeedMapEngine));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetime.Cancel();
        _engine.Dispose();
        _generator.Dispose();
        _lifetime.Dispose();
    }
}
