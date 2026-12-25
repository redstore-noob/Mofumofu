using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Config;
using MofuCore.Download.ModpackFormats;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 拖拽导入的 MCBBS / Prism·MultiMC 端到端接线：真实 zip 走 <see cref="DragImportService.Classify"/> 识别，
/// 再走 <see cref="DragImportService.ImportOneAsync"/> 安装到隔离的临时游戏目录。加载器安装用内部测试钩子替换，
/// 不产生任何真实下载；成功路径验证实例落盘、java_config.yaml 与任务/事件向外传递，失败路径验证错误归一化与清理。
/// </summary>
[Collection("AgentSettings")]
public sealed class DragImportFormatTests : IDisposable
{
    private readonly string _previousDataRoot;
    private readonly string _root;

    public DragImportFormatTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "drag-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
    }

    public void Dispose()
    {
        DragImportService.LoaderInstallerOverride = null;
        YamlRead.DataRoot = _previousDataRoot;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    private string ZipPath(string name) => Path.Combine(_root, "zips", name);

    private string WriteZip(string name, params (string Name, string Content)[] entries)
    {
        string path = ZipPath(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string entryName, string content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
        return path;
    }

    private static string Sha1Hex(string text)
        => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text)));

    private static DropImportPlan SinglePlan(string path)
    {
        DropImportPlan plan = Assert.Single(DragImportService.Classify([path]));
        Assert.Equal(path, plan.SourcePath);
        Assert.False(plan.IsDirectory);
        return plan;
    }

    private sealed class LoaderRecorder
    {
        public List<ModpackLoaderInstallRequest> Requests { get; } = [];

        public Exception? Failure { get; set; }

        public Task<string> InstallAsync(ModpackLoaderInstallRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;

            string instanceDirectory = Path.Combine(request.GameRoot, "versions", request.InstanceName);
            Directory.CreateDirectory(instanceDirectory);
            File.WriteAllText(Path.Combine(instanceDirectory, request.InstanceName + ".json"),
                "{\"id\":\"" + request.InstanceName + "\",\"type\":\"release\",\"mainClass\":\"net.minecraft.client.main.Main\"}");
            return Task.FromResult(request.InstanceName);
        }
    }

    // ───────────────────────────── 分类 ─────────────────────────────

    [Fact]
    public void Classify_detects_mcbbs_and_prism_archives_while_keeping_existing_formats()
    {
        string packmeta = WriteZip("packmeta.zip",
            ("mcbbs.packmeta", "{\"manifestType\":\"minecraftModpack\",\"manifestVersion\":2,\"name\":\"P\",\"addons\":[{\"id\":\"game\",\"version\":\"1.20.1\"}]}"),
            ("overrides/options.txt", "opt"));
        string legacyMcbbs = WriteZip("legacy-mcbbs.zip",
            ("manifest.json", "{\"manifestType\":\"minecraftModpack\",\"manifestVersion\":2,\"name\":\"Legacy\",\"addons\":[{\"id\":\"game\",\"version\":\"1.20.1\"}],\"files\":[]}"),
            ("overrides/options.txt", "opt"));
        string curse = WriteZip("curse.zip",
            ("manifest.json", "{\"manifestType\":\"minecraftModpack\",\"manifestVersion\":1,\"name\":\"Curse\",\"files\":[]}"),
            ("overrides/options.txt", "opt"));
        string prism = WriteZip("prism.zip",
            ("instance.cfg", "InstanceType=OneSix"),
            ("mmc-pack.json", "{\"formatVersion\":1,\"components\":[{\"uid\":\"net.minecraft\",\"version\":\"1.20.1\"}]}"));
        string multimcCfgOnly = WriteZip("multimc-cfg.zip",
            ("instance.cfg", "InstanceType=OneSix"));
        string nestedPrism = WriteZip("nested-prism.zip",
            ("My Pack/instance.cfg", "InstanceType=OneSix"),
            ("My Pack/mmc-pack.json", "{\"formatVersion\":1,\"components\":[]}"));
        string modrinth = WriteZip("modrinth.zip",
            ("modrinth.index.json", "{\"formatVersion\":1,\"game\":\"minecraft\",\"name\":\"M\",\"files\":[]}"));
        string modrinthWithPrismFiles = WriteZip("modrinth-prism.zip",
            ("modrinth.index.json", "{\"formatVersion\":1,\"game\":\"minecraft\",\"name\":\"M\",\"files\":[]}"),
            ("mmc-pack.json", "{\"formatVersion\":1,\"components\":[]}"));

        Assert.Equal(DropImportKind.McbbsModpack, SinglePlan(packmeta).Kind);
        Assert.Equal(DropImportScope.NewInstance, SinglePlan(packmeta).Scope);
        Assert.Equal(string.Empty, SinglePlan(packmeta).Folder);

        // 只有 manifest.json + addons 数组的旧版 MCBBS 包：不能被当成 CurseForge 清单。
        Assert.Equal(DropImportKind.McbbsModpack, SinglePlan(legacyMcbbs).Kind);
        Assert.Equal(DropImportKind.CurseForgeModpack, SinglePlan(curse).Kind);
        Assert.Equal(DropImportKind.ModrinthModpack, SinglePlan(modrinth).Kind);

        foreach (string prismZip in new[] { prism, multimcCfgOnly, nestedPrism })
        {
            DropImportPlan plan = SinglePlan(prismZip);
            Assert.Equal(DropImportKind.PrismModpack, plan.Kind);
            Assert.Equal(DropImportScope.NewInstance, plan.Scope);
            Assert.Equal(string.Empty, plan.Folder);
        }

        // 既有优先级不变：modrinth.index.json 仍然先于 mmc-pack.json 判定。
        Assert.Equal(DropImportKind.ModrinthModpack, SinglePlan(modrinthWithPrismFiles).Kind);
    }

    // ───────────────────────────── MCBBS 导入执行 ─────────────────────────────

    [Fact]
    public async Task ImportOneAsync_installs_mcbbs_pack_through_drag_import_service()
    {
        string manifest =
            "{\"manifestType\":\"minecraftModpack\",\"manifestVersion\":2,\"name\":\"Drag MCBBS\",\"version\":\"1.0\",\"author\":\"Tester\"," +
            "\"addons\":[{\"id\":\"game\",\"version\":\"1.20.1\"},{\"id\":\"fabric\",\"version\":\"0.15.11\"}]," +
            "\"files\":[{\"type\":\"addon\",\"force\":true,\"path\":\"mods/b.jar\",\"hash\":\"" + Sha1Hex("jar-b").ToLowerInvariant() + "\"}]," +
            "\"launchInfo\":{\"minMemory\":2048,\"launchArgument\":[\"--demo\"],\"javaArgument\":[\"-Dfoo=bar\"]}}";
        string zip = WriteZip("drag-mcbbs.zip",
            ("mcbbs.packmeta", manifest),
            ("overrides/mods/a.jar", "jar-a"),
            ("overrides/mods/b.jar", "jar-b"),
            ("overrides/options.txt", "opt"));
        var recorder = new LoaderRecorder();
        DragImportService.LoaderInstallerOverride = recorder.InstallAsync;

        DropImportPlan plan = SinglePlan(zip);
        Assert.Equal(DropImportKind.McbbsModpack, plan.Kind);
        string? error = await DragImportService.ImportOneAsync(plan, null, null);

        Assert.Null(error);
        ModpackLoaderInstallRequest request = Assert.Single(recorder.Requests);
        string game = Path.Combine(_root, ".minecraft");
        Assert.Equal(Path.GetFullPath(game), Path.GetFullPath(request.GameRoot));
        Assert.Equal("Drag MCBBS", request.InstanceName);
        Assert.Equal("1.20.1", request.MinecraftVersion);
        Assert.Equal("Fabric", request.LoaderName);
        Assert.Equal("0.15.11", request.LoaderVersion);

        string instance = Path.Combine(game, "versions", "Drag MCBBS");
        Assert.Equal("jar-a", File.ReadAllText(Path.Combine(instance, "mods", "a.jar")));
        Assert.Equal("jar-b", File.ReadAllText(Path.Combine(instance, "mods", "b.jar")));
        Assert.Equal("opt", File.ReadAllText(Path.Combine(instance, "options.txt")));
        Assert.True(File.Exists(Path.Combine(instance, "Drag MCBBS.json")));
        Assert.False(File.Exists(Path.Combine(instance, "mcbbs.packmeta")));
        Assert.False(Directory.Exists(Path.Combine(instance, "overrides")));

        InstanceJavaConfig saved = YamlRead.LoadInstanceJavaConfig(instance);
        Assert.False(saved.AutomaticMemory);
        Assert.Equal(2048, saved.MinMemoryMB);
        Assert.True(saved.MaxMemoryMB >= 2048);
        Assert.Equal(new[] { "--demo" }, saved.AdditionalGameArguments);
        Assert.Equal(new[] { "-Dfoo=bar" }, saved.AdditionalJvmArguments);

        // 暂存目录已清理、只剩真实实例；下载任务以完成状态收尾。
        Assert.Equal(new[] { "Drag MCBBS" }, Directory.GetDirectories(Path.Combine(game, "versions")).Select(path => Path.GetFileName(path)!).ToArray());
        // 下载任务按压缩包文件名命名，而实例名取清单里的 name（Drag MCBBS）。
        Assert.Contains(DownloadTaskService.Snapshots, snapshot =>
            snapshot.Title == "drag-mcbbs" && snapshot.State == DownloadTaskState.Done);
    }

    [Fact]
    public async Task ImportOneAsync_returns_failure_and_leaves_nothing_when_mcbbs_loader_is_unsupported()
    {
        string zip = WriteZip("drag-bad.zip",
            ("mcbbs.packmeta", "{\"manifestType\":\"minecraftModpack\",\"manifestVersion\":2,\"name\":\"Drag Bad\",\"addons\":[{\"id\":\"game\",\"version\":\"1.20.1\"},{\"id\":\"optifine\",\"version\":\"HD_U_I6\"}],\"files\":[]}"),
            ("overrides/options.txt", "opt"));
        var recorder = new LoaderRecorder();
        DragImportService.LoaderInstallerOverride = recorder.InstallAsync;

        DropImportPlan plan = SinglePlan(zip);
        Assert.Equal(DropImportKind.McbbsModpack, plan.Kind);
        string? error = await DragImportService.ImportOneAsync(plan, null, null);

        Assert.NotNull(error);
        Assert.Contains("drag-bad", error);
        Assert.Contains("暂不支持整合包声明的加载器", error);
        Assert.Contains("optifine", error);
        Assert.Empty(recorder.Requests);
        AssertNoVersions();
        Assert.Contains(DownloadTaskService.Snapshots, snapshot =>
            snapshot.Title == "drag-bad" && snapshot.State == DownloadTaskState.Failed);
    }

    // ───────────────────────────── Prism / MultiMC 导入执行 ─────────────────────────────

    [Fact]
    public async Task ImportOneAsync_installs_prism_pack_through_drag_import_service()
    {
        const string cfg = "InstanceType=OneSix\nname=ignored-name\nOverrideMemory=true\nMinMemAlloc=2048\nMaxMemAlloc=3072\n" +
                           "OverrideJavaArgs=true\nJvmArgs=-Xss1M -Dfoo=bar\nOverrideJavaLocation=true\nJavaPath=C:/Java/jdk17/bin/javaw.exe\n";
        const string pack = "{\"formatVersion\":1,\"components\":[{\"uid\":\"net.minecraft\",\"version\":\"1.20.1\"},{\"uid\":\"net.fabricmc.fabric-loader\",\"version\":\"0.15.11\"}]}";
        string zip = WriteZip("drag-prism.zip",
            ("instance.cfg", cfg),
            ("mmc-pack.json", pack),
            (".minecraft/mods/a.jar", "jar-a"),
            (".minecraft/options.txt", "opt"));
        var recorder = new LoaderRecorder();
        DragImportService.LoaderInstallerOverride = recorder.InstallAsync;

        DropImportPlan plan = SinglePlan(zip);
        Assert.Equal(DropImportKind.PrismModpack, plan.Kind);
        string? error = await DragImportService.ImportOneAsync(plan, null, null);

        Assert.Null(error);
        ModpackLoaderInstallRequest request = Assert.Single(recorder.Requests);
        string game = Path.Combine(_root, ".minecraft");
        Assert.Equal(Path.GetFullPath(game), Path.GetFullPath(request.GameRoot));
        // HMCL 规则：根级 instance.cfg 的包用 zip 文件名，不读 instance.cfg 里的 name。
        Assert.Equal("drag-prism", request.InstanceName);
        Assert.Equal("1.20.1", request.MinecraftVersion);
        Assert.Equal("Fabric", request.LoaderName);
        Assert.Equal("0.15.11", request.LoaderVersion);

        string instance = Path.Combine(game, "versions", "drag-prism");
        Assert.Equal("jar-a", File.ReadAllText(Path.Combine(instance, "mods", "a.jar")));
        Assert.Equal("opt", File.ReadAllText(Path.Combine(instance, "options.txt")));
        Assert.True(File.Exists(Path.Combine(instance, "drag-prism.json")));
        Assert.False(File.Exists(Path.Combine(instance, "instance.cfg")));
        Assert.False(File.Exists(Path.Combine(instance, "mmc-pack.json")));
        Assert.False(Directory.Exists(Path.Combine(instance, ".minecraft")));

        InstanceJavaConfig saved = YamlRead.LoadInstanceJavaConfig(instance);
        Assert.Equal("C:/Java/jdk17/bin/javaw.exe", saved.JavaExecutable);
        Assert.Equal(2048, saved.MinMemoryMB);
        Assert.Equal(3072, saved.MaxMemoryMB);
        Assert.Equal(new[] { "-Xss1M", "-Dfoo=bar" }, saved.AdditionalJvmArguments);

        Assert.Equal(new[] { "drag-prism" }, Directory.GetDirectories(Path.Combine(game, "versions")).Select(path => Path.GetFileName(path)!).ToArray());
        Assert.Contains(DownloadTaskService.Snapshots, snapshot =>
            snapshot.Title == "drag-prism" && snapshot.State == DownloadTaskState.Done);
    }

    [Fact]
    public async Task ImportOneAsync_returns_failure_and_leaves_nothing_when_prism_pack_has_no_game_version()
    {
        string zip = WriteZip("drag-broken-prism.zip",
            ("instance.cfg", "InstanceType=OneSix\n"),
            (".minecraft/options.txt", "opt"));
        var recorder = new LoaderRecorder();
        DragImportService.LoaderInstallerOverride = recorder.InstallAsync;

        DropImportPlan plan = SinglePlan(zip);
        Assert.Equal(DropImportKind.PrismModpack, plan.Kind);
        string? error = await DragImportService.ImportOneAsync(plan, null, null);

        Assert.NotNull(error);
        Assert.Contains("drag-broken-prism", error);
        Assert.Contains("无法确定 Minecraft 版本", error);
        Assert.Empty(recorder.Requests);
        AssertNoVersions();
    }

    private void AssertNoVersions()
    {
        string versionsRoot = Path.Combine(_root, ".minecraft", "versions");
        Assert.True(!Directory.Exists(versionsRoot) || Directory.GetFileSystemEntries(versionsRoot).Length == 0);
    }
}
