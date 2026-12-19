using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sdk = RZeroF1.Minecraft.SeedMap;

namespace Mofumofu.Launcher.Services.SeedMap;

public enum SeedMapDimension
{
    Overworld,
    Nether,
    End,
}

public static class SeedMapDimensions
{
    public static int ToSdk(SeedMapDimension dimension) => dimension switch
    {
        SeedMapDimension.Nether => -1,
        SeedMapDimension.End => 1,
        _ => 0,
    };

    public static SeedMapDimension FromSdk(int dimension) => dimension switch
    {
        -1 => SeedMapDimension.Nether,
        1 => SeedMapDimension.End,
        _ => SeedMapDimension.Overworld,
    };
}

/// <summary>One Java release supported by the seed map backend.</summary>
public sealed record SeedMapVersion(string Key, string Label, int NativeId)
{
    public string Id => Key;
}

public static class SeedMapVersions
{
    private static readonly IReadOnlyList<SeedMapVersion> s_all = Build();

    public static IReadOnlyList<SeedMapVersion> All => s_all;

    public static SeedMapVersion Default => s_all[0];

    public static SeedMapVersion Resolve(string? key)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            foreach (var version in s_all)
            {
                if (string.Equals(version.Key, key.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return version;
                }
            }
        }

        return Default;
    }

    private static IReadOnlyList<SeedMapVersion> Build()
    {
        return Sdk.Api.Versions
            .OrderByDescending(version => version.Key, SeedMapVersionKeyComparer.Instance)
            .Select(version => new SeedMapVersion(version.Key, "Java " + version.Key, version.Id))
            .ToArray();
    }

    private sealed class SeedMapVersionKeyComparer : IComparer<string>
    {
        public static readonly SeedMapVersionKeyComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            int[] left = Parse(x);
            int[] right = Parse(y);
            int length = Math.Max(left.Length, right.Length);
            for (int i = 0; i < length; i++)
            {
                int a = i < left.Length ? left[i] : 0;
                int b = i < right.Length ? right[i] : 0;
                if (a != b)
                {
                    return a.CompareTo(b);
                }
            }

            return string.CompareOrdinal(x, y);
        }

        private static int[] Parse(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return [];
            }

            string[] parts = value.Split('.');
            int[] numbers = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]);
            }

            return numbers;
        }
    }
}

/// <summary>Biome catalog entry, derived from the backend for a version and dimension.</summary>
public sealed record SeedMapBiomeInfo(
    int Id,
    string Key,
    string ChineseName,
    uint Rgb,
    bool IsOcean,
    bool IsLand)
{
    public string NameKey => "Creator.SeedMap.Biome." + Key;

    public string EnglishName => SeedMapText.Prettify(Key);

    public bool IsSpawnable => IsLand && Key is not (
        "beach" or "snowy_beach" or "stony_shore" or "stone_shore" or
        "mushroom_fields" or "mushroom_field_shore" or "snowy_slopes" or
        "frozen_peaks" or "jagged_peaks" or "stony_peaks" or
        "windswept_hills" or "windswept_gravelly_hills" or "windswept_savanna" or
        "windswept_forest" or "deep_dark" or "lush_caves" or "dripstone_caves" or
        "sulfur_caves" or "ice_caves" or
        "the_end" or "end_highlands" or "end_midlands" or "small_end_islands" or
        "end_barrens" or "nether_wastes" or "crimson_forest" or "warped_forest" or
        "soul_sand_valley" or "basalt_deltas");

    public static SeedMapBiomeInfo Unknown(int id) =>
        new(id, "unknown", "未知群系", 0x7F8C8D, false, false);
}

public static class SeedMapBiomes
{
    private static readonly ConcurrentDictionary<(int VersionId, int Dimension), IReadOnlyList<SeedMapBiomeInfo>> Cache = new();

    public static IReadOnlyList<SeedMapBiomeInfo> For(SeedMapVersion version, SeedMapDimension dimension)
    {
        int nativeDimension = SeedMapDimensions.ToSdk(dimension);
        return Cache.GetOrAdd(
            (version.NativeId, nativeDimension),
            static key => Sdk.Api.Biomes(key.VersionId, key.Dimension)
                .Select(Create)
                .ToArray());
    }

    private static SeedMapBiomeInfo Create(Sdk.BiomeInfo biome)
    {
        string key = biome.Key;
        bool isOcean = key.Contains("ocean", StringComparison.Ordinal) ||
                       key is "river" or "frozen_river";
        return new SeedMapBiomeInfo(
            biome.Id,
            key,
            biome.Name,
            biome.Color & 0x00FFFFFFu,
            isOcean,
            !isOcean);
    }
}

/// <summary>Structure catalog entry, derived from the backend for a version and dimension.</summary>
public sealed record SeedMapStructureDef(
    int Type,
    string Key,
    string ChineseName,
    string Icon,
    uint Rgb,
    SeedMapDimension Dimension,
    int RegionBlocks)
{
    public string NameKey => "Creator.SeedMap.Structure." + Key;

    public string EnglishName => SeedMapText.Prettify(Key);

    public bool IsStronghold => Key == "stronghold";
}

public static class SeedMapStructures
{
    private static readonly ConcurrentDictionary<(int VersionId, int Dimension), IReadOnlyList<SeedMapStructureDef>> Cache = new();

    private static readonly Dictionary<string, (string Icon, uint Rgb)> Styles = new(StringComparer.Ordinal)
    {
        ["village"] = ("村", 0xD6B36A),
        ["desert_pyramid"] = ("沙", 0xD9A441),
        ["jungle_pyramid"] = ("林", 0x5FA85F),
        ["swamp_hut"] = ("沼", 0x6F8F4E),
        ["igloo"] = ("冰", 0xA8D8E8),
        ["mansion"] = ("府", 0x8B6F47),
        ["pillager_outpost"] = ("哨", 0xB05C4D),
        ["monument"] = ("殿", 0x4FB3A5),
        ["ocean_ruin"] = ("废", 0x4F8FB3),
        ["shipwreck"] = ("船", 0x8A6F4F),
        ["buried_treasure"] = ("宝", 0xD4AF37),
        ["mineshaft"] = ("矿", 0x7D7D7D),
        ["ruined_portal"] = ("门", 0x9B59B6),
        ["ruined_portal_nether"] = ("门", 0x9B59B6),
        ["ancient_city"] = ("古", 0x3F51B5),
        ["bastion_remnant"] = ("堡", 0x8E6C4A),
        ["fortress"] = ("要", 0xA04040),
        ["end_city"] = ("城", 0xC7A6E8),
        ["stronghold"] = ("塞", 0x45A3A3),
        ["trail_ruins"] = ("迹", 0xB58B5A),
        ["trial_chambers"] = ("试", 0xC98A4B),
        ["abandoned_camp"] = ("营", 0xA9784A),
    };

    public static IReadOnlyList<SeedMapStructureDef> For(SeedMapVersion version, SeedMapDimension dimension)
    {
        int nativeDimension = SeedMapDimensions.ToSdk(dimension);
        return Cache.GetOrAdd(
            (version.NativeId, nativeDimension),
            static key =>
            {
                SeedMapDimension dimension = SeedMapDimensions.FromSdk(key.Dimension);
                return Sdk.Api.Structures(key.VersionId, key.Dimension)
                    .Select(structure => Create(structure, dimension))
                    .OrderBy(structure => structure.Key, StringComparer.Ordinal)
                    .ToArray();
            });
    }

    private static SeedMapStructureDef Create(Sdk.StructureInfo structure, SeedMapDimension dimension)
    {
        (string icon, uint rgb) = Styles.TryGetValue(structure.Key, out var style)
            ? style
            : ("构", 0x9CA3AFu);
        return new SeedMapStructureDef(
            structure.Id,
            structure.Key,
            structure.Name,
            icon,
            rgb,
            dimension,
            structure.RegionBlocks);
    }
}

/// <summary>A structure hit. Coordinates are normalized to the center of the candidate chunk.</summary>
public sealed record SeedMapStructure(SeedMapStructureDef Def, long Seed, int ChunkX, int ChunkZ)
{
    public double X => ChunkX * 16 + 8;

    public double Z => ChunkZ * 16 + 8;

    public double DistanceTo(double x, double z)
    {
        double dx = X - x;
        double dz = Z - z;
        return Math.Sqrt(dx * dx + dz * dz);
    }

    public double DistanceTo(SeedMapPoint point) => DistanceTo(point.X, point.Z);
}

public readonly record struct SeedMapPoint(double X, double Z);

public sealed record SeedMapTerrainImage(byte[] Pixels, int Width, int Height, int Step);

public sealed record SeedMapStructuresResult(
    IReadOnlyList<SeedMapStructure> Structures,
    bool Limited,
    bool StrongholdsPending);

public static class SeedMapText
{
    public static string Prettify(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        string[] words = key.Split(['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            string word = words[i];
            words[i] = char.ToUpperInvariant(word[0]) + word[1..];
        }

        return string.Join(' ', words);
    }
}
