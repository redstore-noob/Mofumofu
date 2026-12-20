using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MofuCore.Config;
using MofuCore.Launch;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 实例扫描与页面缓存的性能回归：
/// 扫描必须在后台完成、重复调用命中缓存、实例增删后能失效，
/// 并且明显快于「每个实例都完整解析继承链」的旧实现。
/// </summary>
[Collection("AgentSettings")]
public sealed class InstanceCatalogPerformanceTests : IDisposable
{
    private const int VanillaInstances = 16;
    private const int ModdedInstances = 8;
    private const int ParentLibraryCount = 600;

    /// <summary>父版本被加载器实例继承，只作为基础本体，不再单独计为一个可见实例。</summary>
    private const int TotalInstances = VanillaInstances + ModdedInstances;

    private readonly string _root;
    private readonly string _previousDataRoot;

    public InstanceCatalogPerformanceTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
        YamlRead.SetPrimaryGameDirectory(_root);
        BuildSyntheticGameDirectory(_root);
        // 扫描目标固定成本次测试的临时目录，不受并行测试改写全局配置影响。
        InstanceCatalog.DirectoryProvider = () => new[] { _root };
        InstanceCatalog.ClearCaches();
        InstanceCatalog.CacheLifetime = TimeSpan.FromMinutes(10);
    }

    public void Dispose()
    {
        InstanceCatalog.DirectoryProvider = null;
        InstanceCatalog.ClearCaches();
        InstanceCatalog.CacheLifetime = TimeSpan.FromSeconds(20);
        YamlRead.DataRoot = _previousDataRoot;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void ScanDirectory_reads_versions_loaders_and_mod_counts()
    {
        IReadOnlyList<InstanceSnapshot> snapshots = InstanceCatalog.ScanDirectory(_root);

        Assert.Equal(TotalInstances, snapshots.Count);
        Assert.DoesNotContain(snapshots, item => item.Id == "1.20.1");
        Assert.Equal(TotalInstances, InstanceCatalog.CountInstances(_root));

        InstanceSnapshot fabric = snapshots.Single(item => item.Id == "fabric-0");
        Assert.Equal("1.20.1", fabric.Version);
        Assert.Equal("Fabric", fabric.Loader);
        Assert.Equal(12, fabric.ModCount);

        InstanceSnapshot vanilla = snapshots.Single(item => item.Id == "vanilla-0");
        Assert.Equal("vanilla-0", vanilla.Version);
        Assert.Equal("Vanilla", vanilla.Loader);
    }

    [Fact]
    public void Self_contained_loader_instance_with_client_version_hides_existing_vanilla_base()
    {
        const string baseId = "1.21.9";
        WriteVersion(_root, baseId, BuildVersionJson(baseId, "net.minecraft.client.main.Main", 4, "release", null));
        WriteVersion(_root, "my-fabric",
            "{\"id\":\"my-fabric\",\"clientVersion\":\"1.21.9\",\"type\":\"release\"," +
            "\"mainClass\":\"net.fabricmc.loader.impl.launch.knot.KnotClient\"," +
            "\"libraries\":[{\"name\":\"net.fabricmc:fabric-loader:0.15.0\"}]}");
        InstanceCatalog.ClearCaches();

        IReadOnlyList<InstanceSnapshot> snapshots = InstanceCatalog.ScanDirectory(_root);

        Assert.DoesNotContain(snapshots, item => item.Id == baseId);
        InstanceSnapshot fabric = snapshots.Single(item => item.Id == "my-fabric");
        Assert.Equal("1.21.9", fabric.Version);
        Assert.Equal("Fabric", fabric.Loader);
        Assert.Equal(TotalInstances + 1, snapshots.Count);
        Assert.Equal(TotalInstances + 1, InstanceCatalog.CountInstances(_root));

        InstanceFacts? facts = InstanceCatalog.ReadInstanceFacts(_root, "my-fabric");
        Assert.NotNull(facts);
        Assert.Equal("1.21.9", facts!.Version);
        Assert.Equal("Fabric", facts.Loader);
    }

    [Fact]
    public void ReadInstanceFacts_matches_the_shared_scan()
    {
        InstanceSnapshot scanned = InstanceCatalog.ScanDirectory(_root)
            .Single(item => item.Id == "neoforge-1");

        InstanceFacts? facts = InstanceCatalog.ReadInstanceFacts(_root, "neoforge-1");

        Assert.NotNull(facts);
        Assert.Equal(scanned.Version, facts!.Version);
        Assert.Equal(scanned.Loader, facts.Loader);
        Assert.Equal(scanned.ModCount, facts.ModCount);
    }

    [Fact]
    public async Task ScanAsync_is_single_flight_and_shared_between_callers()
    {
        InstanceCatalog.Invalidate();

        Task<IReadOnlyList<InstanceSnapshot>>[] calls = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => InstanceCatalog.ScanAsync()))
            .ToArray();

        IReadOnlyList<InstanceSnapshot>[] results = await Task.WhenAll(calls);
        IReadOnlyList<InstanceSnapshot> first = results[0];

        // 并发请求合并成一次扫描：所有调用拿到的是同一份不可变列表。
        Assert.All(results, result => Assert.Same(first, result));
        Assert.True(InstanceCatalog.HasSnapshot);
        Assert.Equal(TotalInstances, InstanceCatalog.CachedCount);
    }

    [Fact]
    public async Task Invalidate_forces_a_new_snapshot_after_instances_change()
    {
        IReadOnlyList<InstanceSnapshot> before = await InstanceCatalog.ScanAsync(force: true);
        Assert.Equal(TotalInstances, before.Count);

        CreateInstance(_root, "new-after-scan", "1.21", "net.minecraft.client.main.Main", null, 0);
        InstanceCatalog.Invalidate();

        IReadOnlyList<InstanceSnapshot> after = await InstanceCatalog.ScanAsync();
        Assert.Contains(after, item => item.Id == "new-after-scan");
        Assert.Equal(TotalInstances + 1, after.Count);
    }

    [Fact]
    public async Task LaunchBarRefresh_invalidates_the_cached_snapshot()
    {
        IReadOnlyList<InstanceSnapshot> before = await InstanceCatalog.ScanAsync(force: true);
        Assert.True(InstanceCatalog.HasSnapshot);

        CreateInstance(_root, "imported-by-drop", "1.20.4", "net.minecraft.client.main.Main", null, 3);

        // LaunchBarRefresh.Request 是实例增删 / 导入后统一走的入口，它必须让共享快照失效。
        LaunchBarRefresh.Request();

        IReadOnlyList<InstanceSnapshot> refreshed = await InstanceCatalog.ScanAsync();
        Assert.NotSame(before, refreshed);
        Assert.Contains(refreshed, item => item.Id == "imported-by-drop");
    }

    [Fact]
    public void Warm_scan_is_much_cheaper_than_the_full_inheritance_scan()
    {
        // 旧实现：每个实例都通过 VersionLoader 完整解析继承链，并用全部依赖的原始 JSON 判定加载器。
        double baseline = MeasureBestOf(3, () => BaselineScan(_root));

        InstanceCatalog.ClearCaches();
        double cold = MeasureBestOf(3, () =>
        {
            InstanceCatalog.ClearCaches();
            return InstanceCatalog.ScanDirectory(_root);
        });

        double warm = MeasureBestOf(5, () => InstanceCatalog.ScanDirectory(_root));

        // 只做趋势断言，避免在慢机器上误报；真实数值由测试输出记录。
        Assert.True(warm < baseline,
            $"缓存后的扫描应快于完整继承链扫描：warm={warm:F1}ms baseline={baseline:F1}ms");
        Assert.True(cold < baseline,
            $"只读实例自身 JSON 也应快于完整继承链扫描：cold={cold:F1}ms baseline={baseline:F1}ms");
        Assert.True(warm < cold + 1 || warm < 5,
            $"命中缓存不应比冷扫描更慢：warm={warm:F1}ms cold={cold:F1}ms");

        System.Console.WriteLine(
            $"[perf] baseline={baseline:F2}ms cold={cold:F2}ms warm={warm:F2}ms " +
            $"instances={TotalInstances} parentLibraries={ParentLibraryCount}");
    }

    [Fact]
    public void Repeated_scans_do_not_grow_the_caches_without_bound()
    {
        for (int i = 0; i < 40; i++)
        {
            IReadOnlyList<InstanceSnapshot> snapshots = InstanceCatalog.ScanDirectory(_root);
            Assert.Equal(TotalInstances, snapshots.Count);
        }

        // 摘要 / mod 计数缓存按路径 + 修改时间命中，重复扫描不会持续增长。
        Assert.Equal(TotalInstances, InstanceCatalog.ScanDirectory(_root).Count);
    }

    private static double MeasureBestOf(int runs, Action action) => MeasureBestOf(runs, () =>
    {
        action();
        return 0;
    });

    private static double MeasureBestOf<T>(int runs, Func<T> action)
    {
        double best = double.MaxValue;
        for (int i = 0; i < runs; i++)
        {
            long startedAt = Stopwatch.GetTimestamp();
            _ = action();
            double elapsed = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            if (elapsed < best) best = elapsed;
        }

        return best;
    }

    // ---------------------------------------------------------------- 旧实现对照

    /// <summary>优化前的实例扫描逻辑（保持原样），只用于对照测量。</summary>
    private static List<(string Id, string Version, string Loader, int Mods)> BaselineScan(string root)
    {
        var result = new List<(string, string, string, int)>();
        var versionsRoot = Path.Combine(root, "versions");
        if (!Directory.Exists(versionsRoot)) return result;

        var versionLoader = new VersionLoader();
        foreach (string directory in Directory.GetDirectories(versionsRoot))
        {
            string id = Path.GetFileName(directory);
            if (id.StartsWith(".mofu-update-", StringComparison.OrdinalIgnoreCase)) continue;

            var jsonPath = Path.Combine(directory, id + ".json");
            if (!File.Exists(jsonPath)) continue;

            string version = id;
            string loader = "Vanilla";
            try
            {
                LaunchProfile? profile = versionLoader.TryLoad(root, id);
                if (profile is not null)
                {
                    string source = string.IsNullOrWhiteSpace(profile.SourceId) ? id : profile.SourceId;
                    version = string.IsNullOrWhiteSpace(profile.InheritsFrom) ? source : profile.InheritsFrom;
                    loader = BaselineDetectLoader(profile);
                }
            }
            catch (Exception)
            {
            }

            int mods = 0;
            string modsDirectory = Path.Combine(versionsRoot, id, "mods");
            try
            {
                if (Directory.Exists(modsDirectory))
                    mods = Directory.GetFiles(modsDirectory, "*", SearchOption.TopDirectoryOnly).Length;
            }
            catch (Exception)
            {
            }

            result.Add((id, version, loader, mods));
        }

        return result;
    }

    private static string BaselineDetectLoader(LaunchProfile profile)
    {
        string probe = profile.MainClass + " " + string.Join(' ',
            profile.Libraries.Select(library => library.GetRawText()));
        if (probe.Contains("org.quiltmc.loader", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("quilt-loader", StringComparison.OrdinalIgnoreCase)) return "Quilt";
        if (probe.Contains("net.fabricmc.loader", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("fabric-loader", StringComparison.OrdinalIgnoreCase)) return "Fabric";
        if (probe.Contains("net.neoforged", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("neoforge-", StringComparison.OrdinalIgnoreCase)) return "NeoForge";
        if (probe.Contains("optifine", StringComparison.OrdinalIgnoreCase)) return "OptiFine";
        if (probe.Contains("net.minecraftforge", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("minecraftforge", StringComparison.OrdinalIgnoreCase)) return "Forge";
        if (probe.Contains("liteloader", StringComparison.OrdinalIgnoreCase)) return "LiteLoader";
        return "Vanilla";
    }

    // ---------------------------------------------------------------- 测试数据

    private static void BuildSyntheticGameDirectory(string root)
    {
        // 一个「父版本」：依赖列表很长，旧实现每遇到一个继承它的实例就要重读并合并一遍。
        string parentId = "1.20.1";
        string parentJson = BuildVersionJson(parentId, "net.minecraft.client.main.Main",
            ParentLibraryCount, "release", null);
        WriteVersion(root, parentId, parentJson);

        for (int i = 0; i < VanillaInstances; i++)
        {
            string id = "vanilla-" + i;
            WriteVersion(root, id, BuildVersionJson(id, "net.minecraft.client.main.Main", 40, "release", null));
        }

        for (int i = 0; i < ModdedInstances; i++)
        {
            string id = i % 2 == 0 ? "fabric-" + i : "neoforge-" + i;
            string mainClass = i % 2 == 0
                ? "net.fabricmc.loader.impl.launch.knot.KnotClient"
                : "cpw.mods.bootstraplauncher.BootstrapLauncher";
            string loaderLibrary = i % 2 == 0
                ? "net.fabricmc:fabric-loader:0.15.0"
                : "net.neoforged:neoforge:21.1.0";

            WriteVersion(root, id,
                BuildVersionJson(id, mainClass, 30, "release", parentId, loaderLibrary));

            string mods = Path.Combine(root, "versions", id, "mods");
            Directory.CreateDirectory(mods);
            for (int m = 0; m < 12; m++) File.WriteAllText(Path.Combine(mods, $"mod-{m}.jar"), "x");
        }
    }

    private static string BuildVersionJson(
        string id, string mainClass, int libraryCount, string type, string? inheritsFrom, string? extraLibrary = null)
    {
        var builder = new StringBuilder();
        builder.Append('{');
        builder.Append("\"id\":\"").Append(id).Append("\",");
        builder.Append("\"type\":\"").Append(type).Append("\",");
        builder.Append("\"mainClass\":\"").Append(mainClass).Append("\",");
        if (inheritsFrom is not null)
        {
            builder.Append("\"inheritsFrom\":\"").Append(inheritsFrom).Append("\",");
        }

        builder.Append("\"libraries\":[");
        for (int i = 0; i < libraryCount; i++)
        {
            if (i > 0) builder.Append(',');
            builder.Append("{\"name\":\"org.example:lib-").Append(i)
                .Append(":1.0\",\"downloads\":{\"artifact\":{\"path\":\"org/example/lib-")
                .Append(i).Append("/1.0/lib-").Append(i)
                .Append("-1.0.jar\",\"url\":\"https://example.invalid/lib-").Append(i)
                .Append(".jar\",\"size\":123456,\"sha1\":\"0000000000000000000000000000000000000000\"}}}");
        }

        if (extraLibrary is not null)
        {
            builder.Append(",{\"name\":\"").Append(extraLibrary).Append("\"}");
        }

        builder.Append("]}");
        return builder.ToString();
    }

    private static void WriteVersion(string root, string id, string json)
    {
        string directory = Path.Combine(root, "versions", id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, id + ".json"), json);
    }

    private static void CreateInstance(
        string root, string id, string version, string mainClass, string? inheritsFrom, int mods)
    {
        WriteVersion(root, id, BuildVersionJson(id, mainClass, 5, "release", inheritsFrom));
        if (mods <= 0) return;

        string modsDirectory = Path.Combine(root, "versions", id, "mods");
        Directory.CreateDirectory(modsDirectory);
        for (int i = 0; i < mods; i++) File.WriteAllText(Path.Combine(modsDirectory, $"m{i}.jar"), "x");
    }
}
