using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RZeroF1.Minecraft.SeedMap;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第三轮审计回归（SeedMap SDK）：
/// R7 Export 绘制航点前必须按导出边界过滤，边界外的航点不能在图像边缘画出半个标记；
/// R8 Engine.FindBiomeAsync 不能返回超出请求半径的位置（旧实现按 32 格网格环扫描且不过滤半径，半径 32 时能返回约 45 格外的角点），
/// 同时不能漏掉落在半径内、但位于 ceil(radius/32) 环上的网格点。
/// </summary>
public sealed class Round3SeedMapTests
{
    private const int WorldY = 64;

    private static int ReleaseOneTwentySix()
    {
        return Api.Versions.First(v => string.Equals(v.Key, "1.20.6", StringComparison.Ordinal)).Id;
    }

    private static uint[] BiomeColors(int version)
    {
        var colors = new uint[256];
        Array.Fill(colors, 0xff555555u);
        foreach (BiomeInfo biome in Api.Biomes(version, 0)) colors[biome.Id] = biome.Color;
        return colors;
    }

    [Trait("Category", "Native")]
    [Fact]
    public async Task Export_filters_waypoints_to_requested_bounds_and_paints_in_bounds_waypoints()
    {
        int version = ReleaseOneTwentySix();
        var world = new World(123, version, 0, WorldY);
        uint[] colors = BiomeColors(version);
        var bounds = new Bounds(0, 0, 16, 16);

        Profile MakeProfile(params Waypoint[] waypoints) => new()
        {
            Version = "1.20.6",
            Dimension = 0,
            Y = WorldY,
            Structures = new List<int>(),
            Waypoints = waypoints.ToList(),
        };

        Export.Image baseline = await Export.RenderAsync(world, bounds, 1, colors, MakeProfile(), CancellationToken.None);
        Assert.Equal(16, baseline.Width);
        Assert.Equal(16, baseline.Height);

        // 全部在导出边界之外 / 其它维度：不得在 16×16 图像里画出任何像素。
        Export.Image withOutside = await Export.RenderAsync(world, bounds, 1, colors, MakeProfile(
            new Waypoint { X = -4, Z = 8, Dimension = 0 },
            new Waypoint { X = 8, Z = -4, Dimension = 0 },
            new Waypoint { X = 18, Z = 8, Dimension = 0 },
            new Waypoint { X = 8, Z = 18, Dimension = 0 },
            new Waypoint { X = 8, Z = 8, Dimension = 1 }), CancellationToken.None);
        Assert.Equal(baseline.Pixels, withOutside.Pixels);

        // 边界内航点仍按黄色标记绘制。
        Export.Image withInside = await Export.RenderAsync(world, bounds, 1, colors, MakeProfile(
            new Waypoint { X = 8, Z = 8, Dimension = 0 }), CancellationToken.None);
        int offset = (8 * baseline.Width + 8) * 4;
        Assert.Equal((byte)0x18, withInside.Pixels[offset]);
        Assert.Equal((byte)0xbe, withInside.Pixels[offset + 1]);
        Assert.Equal((byte)0xff, withInside.Pixels[offset + 2]);
        Assert.Equal((byte)0xff, withInside.Pixels[offset + 3]);
    }

    [Trait("Category", "Native")]
    [Fact]
    public async Task FindBiome_never_returns_point_outside_requested_radius_and_scans_ceil_ring()
    {
        int version = ReleaseOneTwentySix();

        // ---- 1) 角点群系：半径 32 内网格点唯一出现在 (32,32) 这样的环 1 角点上（距离约 45 格）。 ----
        int cornerSeed = 0;
        int cornerBiome = -1;
        for (int seed = 1; seed <= 200 && cornerBiome < 0; seed++)
        {
            var world = new World(seed, version, 0, WorldY);
            using Generator generator = Api.Create(world);
            var biomes = new Dictionary<(int X, int Z), int>();
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                    biomes[(dx * 32, dz * 32)] = Api.Generate(generator, dx * 32, dz * 32, 1, 1, 1, WorldY)[0];

            foreach ((int X, int Z) corner in new[] { (32, 32), (-32, -32), (32, -32), (-32, 32) })
            {
                int biome = biomes[corner];
                if (biomes.Any(pair => pair.Key != corner && pair.Value == biome)) continue;
                cornerSeed = seed;
                cornerBiome = biome;
                break;
            }
        }
        Assert.True(cornerBiome >= 0, "没有找到用于复现角点越界的种子");

        using (var engine = new Engine(new World(cornerSeed, version, 0, WorldY)))
        {
            (int X, int Z)? found = await engine.FindBiomeAsync(cornerBiome, 0, 0, 32, CancellationToken.None);
            if (found is { } point)
            {
                long dx = point.X, dz = point.Z;
                Assert.True(dx * dx + dz * dz <= 32L * 32L,
                    $"FindBiomeAsync 返回了半径 32 之外的位置 ({point.X},{point.Z})（种子 {cornerSeed}，群系 {cornerBiome}）");
            }
        }

        // ---- 2) 半径内有效网格点：圆心 (31,31)、半径 40 时 (64,32) 距离 33，位于 ceil(40/32)=2 环。 ----
        int ringSeed = 0;
        int ringBiome = -1;
        for (int seed = 1; seed <= 200 && ringBiome < 0; seed++)
        {
            var world = new World(seed, version, 0, WorldY);
            using Generator generator = Api.Create(world);
            int target = Api.Generate(generator, 64, 32, 1, 1, 1, WorldY)[0];
            var valid = new List<(int X, int Z, int Biome)>();
            for (int dz = -2; dz <= 2; dz++)
                for (int dx = -2; dx <= 2; dx++)
                {
                    int x = dx * 32, z = dz * 32;
                    long ddx = x - 31, ddz = z - 31;
                    if (ddx * ddx + ddz * ddz > 40L * 40L) continue;
                    valid.Add((x, z, Api.Generate(generator, x, z, 1, 1, 1, WorldY)[0]));
                }
            int duplicates = valid.Count(item => item.Biome == target);
            if (duplicates != 1) continue;
            Assert.Contains(valid, item => item.X == 64 && item.Z == 32 && item.Biome == target);
            ringSeed = seed;
            ringBiome = target;
        }
        Assert.True(ringBiome >= 0, "没有找到用于复现 ceil 环漏查的种子");

        using (var engine = new Engine(new World(ringSeed, version, 0, WorldY)))
        {
            (int X, int Z)? found = await engine.FindBiomeAsync(ringBiome, 31, 31, 40, CancellationToken.None);
            Assert.NotNull(found);
            Assert.Equal(64, found!.Value.X);
            Assert.Equal(32, found.Value.Z);
        }

        // ---- 3) 半径 0 仍精确命中圆心所在网格点；负半径直接返回 null。 ----
        var zeroWorld = new World(123, version, 0, WorldY);
        int centerBiome;
        using (Generator generator = Api.Create(zeroWorld))
            centerBiome = Api.Generate(generator, 0, 0, 1, 1, 1, WorldY)[0];
        using (var engine = new Engine(zeroWorld))
        {
            (int X, int Z)? center = await engine.FindBiomeAsync(centerBiome, 0, 0, 0, CancellationToken.None);
            Assert.NotNull(center);
            Assert.Equal(0, center!.Value.X);
            Assert.Equal(0, center.Value.Z);
            Assert.Null(await engine.FindBiomeAsync(centerBiome, 0, 0, -8, CancellationToken.None));
        }
    }
}
