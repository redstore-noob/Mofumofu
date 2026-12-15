using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services.SeedMap;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;
using Sdk = RZeroF1.Minecraft.SeedMap;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 种子地图后端与工具页：解析、版本/群系/结构目录、SDK 对齐、地形渲染、结构与史莱姆查询，
/// 以及工具页在无头平台上的真实加载与绘制。
/// </summary>
public class SeedMapTests
{
    [Fact]
    public void MinecraftSeedMatchesJavaSeedInputRules()
    {
        Assert.True(MinecraftSeed.TryParse("", out long seed));
        Assert.Equal(0, seed);
        Assert.True(MinecraftSeed.TryParse(null, out seed));
        Assert.Equal(0, seed);
        Assert.True(MinecraftSeed.TryParse("   ", out seed));
        Assert.Equal(0, seed);

        Assert.True(MinecraftSeed.TryParse("  -9223372036854775808 ", out seed));
        Assert.Equal(long.MinValue, seed);
        Assert.True(MinecraftSeed.TryParse("+42", out seed));
        Assert.Equal(42, seed);

        Assert.False(MinecraftSeed.TryParse("999999999999999999999999999999", out seed));
        Assert.Equal(0, seed);
        Assert.False(MinecraftSeed.TryParse("-999999999999999999999999999999", out seed));
        Assert.Equal(0, seed);

        Assert.True(MinecraftSeed.TryParse("hello", out seed));
        Assert.Equal(99162322, seed);
        Assert.Equal(99162322, MinecraftSeed.FromText("hello"));

        // UTF-16 代码单元上的 31 进制哈希（"我的世界"）
        Assert.Equal(777709513, MinecraftSeed.FromText("我的世界"));
        Assert.True(MinecraftSeed.TryParse("我的世界", out seed));
        Assert.Equal(777709513, seed);

        Assert.Equal("123", MinecraftSeed.Format(123));
        Assert.Equal("-123", MinecraftSeed.Format(-123));
    }

    [Fact]
    public void SeedMapCatalogsCoverEveryVersionAndAreLocalized()
    {
        // 本地化表是进程级静态数据，Initialize 会清空重载；放到无头线程里与其他 UI 测试串行，
        // 避免并行测试重载期间读到空表造成假失败。
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();

            Assert.NotEmpty(SeedMapVersions.All);
            Assert.Equal(
                SeedMapVersions.All.Count,
                SeedMapVersions.All.Select(version => version.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Same(SeedMapVersions.Default, SeedMapVersions.Resolve(null));
            Assert.Same(SeedMapVersions.Default, SeedMapVersions.Resolve("not-a-version"));
            SeedMapVersion last = SeedMapVersions.All[^1];
            Assert.Equal(last, SeedMapVersions.Resolve(last.Key.ToUpperInvariant()));

            foreach (SeedMapVersion version in SeedMapVersions.All)
            {
                foreach (SeedMapDimension dimension in new[]
                         {
                             SeedMapDimension.Overworld,
                             SeedMapDimension.Nether,
                             SeedMapDimension.End,
                         })
                {
                    var biomes = SeedMapBiomes.For(version, dimension);
                    Assert.NotEmpty(biomes);
                    Assert.Equal(biomes.Count, biomes.Select(biome => biome.Id).Distinct().Count());
                    foreach (SeedMapBiomeInfo biome in biomes)
                    {
                        Assert.True(
                            L.Has(biome.NameKey),
                            $"{version.Key}/{dimension} 缺少群系文案：{biome.NameKey}");
                    }

                    var structures = SeedMapStructures.For(version, dimension);
                    if (dimension == SeedMapDimension.Overworld)
                    {
                        Assert.NotEmpty(structures);
                    }

                    Assert.Equal(structures.Count, structures.Select(structure => structure.Type).Distinct().Count());
                    foreach (SeedMapStructureDef structure in structures)
                    {
                        Assert.True(
                            L.Has(structure.NameKey),
                            $"{version.Key}/{dimension} 缺少结构文案：{structure.NameKey}");
                    }
                }
            }
        });
    }

    [Fact]
    public async Task SeedMapEngineMatchesSdkSamplesAndRendersTerrain()
    {
        SeedMapVersion version = SeedMapVersions.Resolve("1.20.6");
        using Sdk.Generator sdkGenerator = Sdk.Api.Create(new Sdk.World(0, version.NativeId, 0, 64));
        int[] expected = Sdk.Api.Generate(sdkGenerator, 0, 0, 4, 4, 4, 64);
        Assert.Equal(16, expected.Length);

        using SeedMapEngine engine = new(0, version, SeedMapDimension.Overworld);
        for (int z = 0; z < 4; z++)
        {
            for (int x = 0; x < 4; x++)
            {
                int sample = expected[z * 4 + x];
                Assert.Equal(sample, engine.GetBiomeIdAt(x * 4 + 1.5, z * 4 + 2.5));
                Assert.Equal(engine.GetBiomeInfo(sample), engine.GetBiomeAt(x * 4 + 1.5, z * 4 + 2.5));
            }
        }

        SeedMapTerrainImage image = await engine.RenderTerrainAsync(0, 0, 2.5, 64, 48);
        Assert.Equal(64 * 48 * 4, image.Pixels.Length);
        Assert.True(image.Step > 0);
        for (int pixel = 0; pixel < image.Width * image.Height; pixel++)
        {
            Assert.Equal(255, image.Pixels[pixel * 4 + 3]);
        }

        SeedMapTerrainImage second = await engine.RenderTerrainAsync(0, 0, 2.5, 64, 48);
        Assert.Equal(image.Pixels, second.Pixels);
    }

    [Fact]
    public async Task SeedMapEngineQueriesStructuresStrongholdsSlimeAndSpawn()
    {
        SeedMapVersion version = SeedMapVersions.Resolve("1.20.6");
        using SeedMapEngine engine = new(0, version, SeedMapDimension.Overworld);

        Assert.NotEmpty(engine.Structures);
        SeedMapStructureDef village = engine.Structures.First(structure => structure.Key == "village");
        SeedMapStructuresResult beforeStrongholds = await engine.GetStructuresInAreaAsync(-4096, -4096, 4096, 4096);
        Assert.NotEmpty(beforeStrongholds.Structures);
        Assert.Contains(beforeStrongholds.Structures, structure => structure.Def.IsStronghold == false);
        foreach (SeedMapStructure structure in beforeStrongholds.Structures)
        {
            Assert.Equal(0, ((long)structure.X - 8) % 16);
            Assert.Equal(0, ((long)structure.Z - 8) % 16);
            Assert.InRange(structure.X, -4096, 4096);
            Assert.InRange(structure.Z, -4096, 4096);
        }

        var strongholds = await engine.GetStrongholdsAsync();
        Assert.True(engine.StrongholdsReady);
        Assert.NotEmpty(strongholds);
        Assert.All(strongholds, structure => Assert.True(structure.Def.IsStronghold));
        SeedMapStructuresResult afterStrongholds = await engine.GetStructuresInAreaAsync(-4096, -4096, 4096, 4096);
        Assert.False(afterStrongholds.StrongholdsPending);
        Assert.Contains(afterStrongholds.Structures, structure => structure.Def.IsStronghold);

        SeedMapStructure? nearest = await engine.FindNearestAsync(village, 0, 0);
        Assert.NotNull(nearest);
        Assert.Equal(village.Key, nearest!.Def.Key);
        Assert.Equal(0, ((long)nearest.X - 8) % 16);

        SeedMapPoint spawn = await engine.FindSpawnAsync();
        SeedMapBiomeInfo spawnBiome = engine.GetBiomeAt(spawn.X, spawn.Z);
        Assert.True(spawnBiome.IsSpawnable, $"spawn=({spawn.X},{spawn.Z}) biome={spawnBiome.Key} id={spawnBiome.Id}");

        for (int chunkX = -4; chunkX <= 4; chunkX++)
        {
            for (int chunkZ = -4; chunkZ <= 4; chunkZ++)
            {
                Assert.Equal(Sdk.Api.IsSlimeChunk(0, chunkX, chunkZ), engine.IsSlimeChunk(chunkX, chunkZ));
            }
        }

        using SeedMapEngine nether = new(0, version, SeedMapDimension.Nether);
        SeedMapStructuresResult netherResult = await nether.GetStructuresInAreaAsync(-2048, -2048, 2048, 2048);
        Assert.NotEmpty(netherResult.Structures);
        Assert.False(netherResult.StrongholdsPending);
        Assert.All(netherResult.Structures, structure =>
            Assert.Equal(SeedMapDimension.Nether, structure.Def.Dimension));
    }

    [Fact]
    public void SeedMapPageBuildsAndRendersMap()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();

            var page = new SeedMapPage();
            Window window = ViewSmokeTests.Host(page);

            SeedMapCanvas? canvas = page.GetVisualDescendants().OfType<SeedMapCanvas>().FirstOrDefault();
            Assert.NotNull(canvas);
            Assert.True(canvas!.Bounds.Width > 100);
            Assert.True(canvas.Bounds.Height > 100);

            // 首次捕获会触发 Render，进而发出地形与结构请求。
            using (window.CaptureRenderedFrame())
            {
            }

            DateTime deadline = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < deadline &&
                   !(canvas.TerrainReady && canvas.StructureCount > 0 && canvas.SpawnReady))
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(30);
            }

            Assert.True(canvas.TerrainReady, "种子地图地形没有在超时前加载完成");
            Assert.False(canvas.TerrainFailed, "种子地图地形加载失败");
            Assert.False(canvas.StructuresLoadFailed, "种子地图结构加载失败");
            Assert.True(canvas.StructureCount > 0, "种子地图结构没有在超时前加载完成");
            Assert.True(canvas.SpawnReady, "种子地图出生点没有在超时前计算完成");

            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.True(frame!.PixelSize.Width > 0);
            Assert.True(frame.PixelSize.Height > 0);

            window.Close();
        });
    }
}
