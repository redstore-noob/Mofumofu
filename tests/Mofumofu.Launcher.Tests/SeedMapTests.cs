using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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

    [Trait("Category", "Native")]
    [Fact]
    public void SeedMapNativeMatchesWindowsGoldenVectors()
    {
        static string HashBytes(IEnumerable<byte> bytes) =>
            Convert.ToHexString(SHA256.HashData(bytes.ToArray())).ToLowerInvariant();

        static string HashInts(IEnumerable<int> values) =>
            HashBytes(values.SelectMany(BitConverter.GetBytes));

        static string HashStrings(IEnumerable<string> values) =>
            HashBytes(Encoding.UTF8.GetBytes(string.Join("\n", values)));

        SeedMapVersion version = SeedMapVersions.Resolve("1.20.6");
        Assert.Equal(93, SeedMapVersions.All.Count);
        Assert.Equal(
            "7f14eeb7428d44385a1bc3d2190ee19763ae51ce5bdfdad23d1ca6142fdd542e",
            HashStrings(Sdk.Api.Versions.Select(item => item.Key)));

        var biomes = Sdk.Api.Biomes(version.NativeId, 0);
        Assert.Equal(53, biomes.Length);
        Assert.Equal(
            "0639bce318e0de0156335a5db2cf0867cc79027915239e60bf0d2a64373e393c",
            HashStrings(biomes.Select(biome => $"{biome.Id}|{biome.Key}|{biome.Name}|{biome.Color:X8}")));

        var structures = Sdk.Api.Structures(version.NativeId, 0);
        Assert.Equal(16, structures.Length);
        Assert.Equal(
            "16acbb34f76bb593e2c6ca68ece799e43de6d61ad1c9c30361483837605eb677",
            HashStrings(structures.Select(structure => $"{structure.Id}|{structure.Key}|{structure.Name}|{structure.RegionBlocks}")));

        using Sdk.Generator generator = Sdk.Api.Create(new Sdk.World(0, version.NativeId, 0, 64));
        int[] samples = Sdk.Api.Generate(generator, 0, 0, 16, 16, 4, 64);
        Assert.Equal("2ed5b48d387f016230f089c657280f2de0f4ddafa418ea19969b27d8e78d40e6", HashInts(samples));

        int[] heights = Sdk.Api.GenerateTerrainHeights(generator, 0, 0, 8, 8, 4);
        Assert.Equal("7577380584cabf66ea766faca1f2ff815cfb0f63f2e0efd683d112e406d12d0d", HashInts(heights));

        int[] oceanHeights = Sdk.Api.GenerateTerrainHeights(
            generator, 0, 0, 8, 8, 4, Sdk.TerrainHeightmap.OceanFloorWorldGen);
        Assert.Equal("061995ef3823e43bb721612e78a9d2eb44d7ececce274773f58a5c53289350a9", HashInts(oceanHeights));

        var strongholds = Sdk.Api.Strongholds(generator);
        Assert.Equal(
            "be81340c04017e118319d8ecea60211a9874270a080cebc7247107fc60a345bd",
            HashStrings(strongholds.Select(hit => $"{hit.Type}|{hit.X}|{hit.Z}|{hit.Flags}")));

        var village = structures.Single(structure => structure.Key == "village");
        var villageHits = new List<string>();
        for (int z = -4; z <= 4; z++)
        {
            for (int x = -4; x <= 4; x++)
            {
                if (Sdk.Api.QueryRegion(generator, village.Id, x, z) is { } hit)
                {
                    villageHits.Add($"{x}|{z}|{hit.Type}|{hit.X}|{hit.Z}|{hit.Flags}");
                }
            }
        }

        Assert.Equal(11, villageHits.Count);
        Assert.Equal("6d6e612546fc3a7ff72062330b5d94caf8fc23fa70ac7dff80f7e1967cea4c8d", HashStrings(villageHits));

        var slime = new List<int>();
        for (int z = -4; z <= 4; z++)
        {
            for (int x = -4; x <= 4; x++)
            {
                slime.Add(Sdk.Api.IsSlimeChunk(0, x, z) ? 1 : 0);
            }
        }

        Assert.Equal("ff214ffe120f98208ac6694736ed0e92278ab6025893be1dc1250c102b364e58", HashInts(slime));

        SeedMapVersion legacy = SeedMapVersions.Resolve("1.8.9");
        using Sdk.Generator legacyGenerator = Sdk.Api.Create(new Sdk.World(0, legacy.NativeId, 0, 64));
        int[] legacySamples = Sdk.Api.Generate(legacyGenerator, 0, 0, 16, 16, 4, 64);
        Assert.Equal("cd950e58b7dcc86e51d6c8843fa4e7bad2fd1749f58801e2a13a1916f62a86c7", HashInts(legacySamples));

        using Sdk.Generator netherGenerator = Sdk.Api.Create(new Sdk.World(0, version.NativeId, -1, 64));
        int[] netherSamples = Sdk.Api.Generate(netherGenerator, 0, 0, 16, 16, 4, 64);
        Assert.Equal("9fc385e8a905cfbb336461a511c21be81b4ce468b9be422ee5f874438dadcc97", HashInts(netherSamples));
    }



    [Trait("Category", "Native")]
    [Fact]
    public void SeedMap26StrongholdsAvoidDappledForest()
    {
        // 26.3 removed dappled_forest from stronghold biomes. Before porting the rule,
        // 26.3 seed 0 placed a stronghold at (-16060, -12060), which is dappled_forest;
        // seed 4 likewise placed strongholds at (2708, 10884) and (-20460, 1092) there.
        SeedMapVersion v263 = SeedMapVersions.Resolve("26.3");
        int dappledId = Sdk.Api.Biomes(v263.NativeId, 0).Single(biome => biome.Key == "dappled_forest").Id;
        using (Sdk.Generator generator = Sdk.Api.Create(new Sdk.World(0, v263.NativeId, 0, 64)))
        {
            Assert.Equal(dappledId, Sdk.Api.Generate(generator, -16060, -12060, 1, 1, 1, 0)[0]);
            Sdk.StructureHit[] strongholds = Sdk.Api.Strongholds(generator);
            Assert.NotEmpty(strongholds);
            Assert.DoesNotContain(strongholds, hit => hit.X == -16060 && hit.Z == -12060);
        }
        using (Sdk.Generator generator = Sdk.Api.Create(new Sdk.World(4, v263.NativeId, 0, 64)))
        {
            Sdk.StructureHit[] strongholds = Sdk.Api.Strongholds(generator);
            Assert.NotEmpty(strongholds);
            Assert.DoesNotContain(strongholds, hit => hit.X == 2708 && hit.Z == 10884);
            Assert.DoesNotContain(strongholds, hit => hit.X == -20460 && hit.Z == 1092);
        }
    }

    [Trait("Category", "Native")]
    [Fact]
    public void SeedMapSupportsJava26WorldGeneration()
    {
        static string BiomeKey(SeedMapVersion version, SeedMapDimension dimension, int id) =>
            Sdk.Api.Biomes(version.NativeId, SeedMapDimensions.ToSdk(dimension))
                .Single(biome => biome.Id == id).Key;

        SeedMapVersion v262 = SeedMapVersions.Resolve("26.2");
        SeedMapVersion v263 = SeedMapVersions.Resolve("26.3");
        SeedMapVersion v264 = SeedMapVersions.Resolve("26.4");
        Assert.Equal("26.2", v262.Key);
        Assert.Equal("26.3", v263.Key);
        Assert.Equal("26.4", v264.Key);
        Assert.Equal("26.4.1", SeedMapVersions.Resolve("26.4.1").Key);
        Assert.Equal(v264.NativeId, SeedMapVersions.Resolve("26.4.1").NativeId);

        // 26.2 adds sulfur caves; 26.3 adds dappled forest and abandoned camps; 26.4 adds ice caves.
        Assert.Contains(SeedMapBiomes.For(v262, SeedMapDimension.Overworld), biome => biome.Key == "sulfur_caves");
        Assert.DoesNotContain(SeedMapBiomes.For(SeedMapVersions.Resolve("26.1"), SeedMapDimension.Overworld), biome => biome.Key is "sulfur_caves" or "dappled_forest" or "ice_caves");
        Assert.Contains(SeedMapBiomes.For(v263, SeedMapDimension.Overworld), biome => biome.Key == "dappled_forest");
        Assert.DoesNotContain(SeedMapBiomes.For(v262, SeedMapDimension.Overworld), biome => biome.Key is "dappled_forest" or "ice_caves");
        Assert.Contains(SeedMapBiomes.For(v264, SeedMapDimension.Overworld), biome => biome.Key == "ice_caves");
        Assert.Contains(SeedMapStructures.For(v263, SeedMapDimension.Overworld), structure => structure.Key == "abandoned_camp");
        Assert.DoesNotContain(SeedMapStructures.For(v262, SeedMapDimension.Overworld), structure => structure.Key == "abandoned_camp");

        // Reference fixtures from the 26.x Cubiomes implementation.
        using (Sdk.Generator generator = Sdk.Api.Create(new Sdk.World(-3829811542736183482, v263.NativeId, 0, 77)))
        {
            int biome = Sdk.Api.Generate(generator, 68148, 80990, 1, 1, 1, 77)[0];
            Assert.Equal("dappled_forest", BiomeKey(v263, SeedMapDimension.Overworld, biome));
        }

        // MC-262252: climate distance change in 26.4.
        using (Sdk.Generator generator = Sdk.Api.Create(new Sdk.World(0, v263.NativeId, 0, 64)))
        {
            int biome = Sdk.Api.Generate(generator, -448 * 4, -308 * 4, 1, 1, 4, 64)[0];
            Assert.Equal("dark_forest", BiomeKey(v263, SeedMapDimension.Overworld, biome));
        }
        using (Sdk.Generator generator = Sdk.Api.Create(new Sdk.World(0, v264.NativeId, 0, 64)))
        {
            int biome = Sdk.Api.Generate(generator, -448 * 4, -308 * 4, 1, 1, 4, 64)[0];
            Assert.Equal("lush_caves", BiomeKey(v264, SeedMapDimension.Overworld, biome));
        }

        // MC-159283: End outer rings changed in 26.3.
        const long endSeed = 856461443495910397;
        using (Sdk.Generator generator = Sdk.Api.Create(new Sdk.World(endSeed, v262.NativeId, 1, 0)))
        {
            int biome = Sdk.Api.Generate(generator, -371136, -64, 1, 1, 16, 0)[0];
            Assert.Equal("end_barrens", BiomeKey(v262, SeedMapDimension.End, biome));
        }
        using (Sdk.Generator generator = Sdk.Api.Create(new Sdk.World(endSeed, v263.NativeId, 1, 0)))
        {
            int biome = Sdk.Api.Generate(generator, -371136, -64, 1, 1, 16, 0)[0];
            Assert.Equal("end_highlands", BiomeKey(v263, SeedMapDimension.End, biome));
        }

        Assert.Equal("Java 26.4.1", SeedMapVersions.Default.Label);
    }

    [Trait("Category", "UI")]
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

    [Trait("Category", "Native")]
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

    [Trait("Category", "Native")]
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

    [Trait("Category", "UI")]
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
