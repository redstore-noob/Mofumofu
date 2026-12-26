using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Download.ModpackFormats;
using MofuCore.Launch;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 整合包 / NekoSolo 全线路回归：自包含实例（目录名是整合包名）从 libraries 读加载器元数据并进入实例目录；
/// 拖拽导入 Modrinth / CurseForge 后实例可见且 mods 落在有效内容目录；创作中心导出带真实加载器依赖；
/// 创作中心优先选中当前实例；NekoSolo 清单与实际打包计划同源、无幽灵行。
/// </summary>
[Collection("AgentSettings")]
public sealed class ModpackRouteIntegrationTests : IDisposable
{
    private readonly string _previousDataRoot;
    private readonly string _root;

    public ModpackRouteIntegrationTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "route-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
    }

    public void Dispose()
    {
        DragImportService.LoaderInstallerOverride = null;
        YamlRead.DataRoot = _previousDataRoot;
        InstanceCatalog.ClearCaches();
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

    private static string InstanceJson(string id, string? clientVersion, string mainClass, params string[] libraries)
    {
        var root = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["type"] = "release",
            ["mainClass"] = mainClass,
        };
        if (clientVersion is not null) root["clientVersion"] = clientVersion;
        if (libraries.Length > 0)
        {
            root["libraries"] = libraries
                .Select(name => new Dictionary<string, string> { ["name"] = name })
                .ToArray();
        }
        return JsonSerializer.Serialize(root);
    }

    private static void WriteFile(string root, string relative, string content)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    private static void WriteInstance(string game, string id, string json, params (string Relative, string Content)[] files)
    {
        string instance = Path.Combine(game, "versions", id);
        Directory.CreateDirectory(instance);
        File.WriteAllText(Path.Combine(instance, id + ".json"), json, new UTF8Encoding(false));
        foreach ((string relative, string content) in files)
        {
            WriteFile(instance, relative, content);
        }
    }

    private static string WriteZip(string path, params (string Name, string Content)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        foreach ((string name, string content) in entries)
        {
            using StreamWriter writer = new(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
        return path;
    }

    private static JsonDocument ReadZipJson(ZipArchive archive, string entryName)
    {
        ZipArchiveEntry entry = Assert.Single(archive.Entries, item => item.FullName == entryName);
        using Stream stream = entry.Open();
        return JsonDocument.Parse(stream);
    }

    private static void Click(Control control) => control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void AwaitExport(Task<bool> task)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }

        Assert.True(task.IsCompleted, "导出任务超时");
        Assert.True(task.GetAwaiter().GetResult(), "导出返回失败");
    }

    private static T Named<T>(Control root, string name) where T : Control =>
        Assert.Single(root.GetVisualDescendants().OfType<T>(), control => control.Name == name);

    private sealed class LoaderRecorder
    {
        public List<ModpackLoaderInstallRequest> Requests { get; } = [];

        public string MinecraftVersion { get; set; } = "1.21.4";

        public string MainClass { get; set; } = "net.fabricmc.loader.impl.launch.knot.KnotClient";

        public string LoaderLibrary { get; set; } = "net.fabricmc:fabric-loader:0.16.10";

        public Task<string> InstallAsync(ModpackLoaderInstallRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            cancellationToken.ThrowIfCancellationRequested();
            string directory = System.IO.Path.Combine(request.GameRoot, "versions", request.InstanceName);
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                System.IO.Path.Combine(directory, request.InstanceName + ".json"),
                InstanceJson(request.InstanceName, MinecraftVersion, MainClass, LoaderLibrary),
                new UTF8Encoding(false));
            File.WriteAllBytes(
                System.IO.Path.Combine(directory, request.InstanceName + ".jar"),
                Encoding.UTF8.GetBytes("jar-" + request.InstanceName));
            return Task.FromResult(request.InstanceName);
        }
    }

    [Fact]
    public void Self_contained_instances_report_loader_and_version_from_libraries_and_are_catalogued()
    {
        string game = YamlRead.EnsureGameDirectory();
        WriteInstance(game, "My Forge Pack", InstanceJson("My Forge Pack", "1.20.1", "cpw.mods.bootstraplauncher.BootstrapLauncher", "net.minecraftforge:forge:1.20.1-47.2.0"), ("mods/one.jar", "one"));
        WriteInstance(game, "My Neo Pack", InstanceJson("My Neo Pack", "1.21.1", "cpw.mods.bootstraplauncher.BootstrapLauncher", "net.neoforged:neoforge:21.1.72"), ("mods/two.jar", "two"));
        WriteInstance(game, "My Fabric Pack", InstanceJson("My Fabric Pack", "1.21.4", "net.fabricmc.loader.impl.launch.knot.KnotClient", "net.fabricmc:fabric-loader:0.16.10"), ("mods/three.jar", "three"));
        WriteInstance(game, "My Quilt Pack", InstanceJson("My Quilt Pack", "1.21.4", "org.quiltmc.loader.impl.launch.knot.KnotClient", "org.quiltmc:quilt-loader:0.26.4"));
        WriteInstance(game, "My Vanilla Pack", InstanceJson("My Vanilla Pack", "1.21.4", "net.minecraft.client.main.Main"));
        // 目录名里带 Forge，但实际加载器库是 Fabric：必须以 libraries 为准，不能被整合包名误导。
        WriteInstance(game, "Forge Story Pack", InstanceJson("Forge Story Pack", "1.21.4", "net.fabricmc.loader.impl.launch.knot.KnotClient", "net.fabricmc:fabric-loader:0.16.10"));

        var expected = new Dictionary<string, (string Version, string Loader, string LoaderVersion)>
        {
            ["My Forge Pack"] = ("1.20.1", "Forge", "47.2.0"),
            ["My Neo Pack"] = ("1.21.1", "NeoForge", "21.1.72"),
            ["My Fabric Pack"] = ("1.21.4", "Fabric", "0.16.10"),
            ["My Quilt Pack"] = ("1.21.4", "Quilt", "0.26.4"),
            ["My Vanilla Pack"] = ("1.21.4", "Vanilla", ""),
            ["Forge Story Pack"] = ("1.21.4", "Fabric", "0.16.10"),
        };

        Dictionary<string, InstanceInfo> infos = ToolPages.RealInstances().ToDictionary(info => info.Name);
        IReadOnlyList<InstanceSnapshot> snapshots = InstanceCatalog.ScanDirectory(game);
        foreach ((string name, (string version, string loader, string loaderVersion)) in expected)
        {
            InstanceInfo info = infos[name];
            Assert.Equal(version, info.Version);
            Assert.Equal(loader, info.Loader);
            Assert.Equal(loaderVersion, ToolPages.ResolveLoaderVersion(info));

            InstanceSnapshot snapshot = Assert.Single(snapshots, item => item.Id == name);
            Assert.Equal(version, snapshot.Version);
            Assert.Equal(loader, snapshot.Loader);
        }
    }

    [Fact]
    public async Task Modrinth_drag_import_creates_self_contained_instance_visible_to_catalog()
    {
        string zip = WriteZip(Path.Combine(_root, "imports", "drag-modrinth.zip"),
            ("modrinth.index.json", JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["formatVersion"] = 1,
                ["game"] = "minecraft",
                ["name"] = "Drag MR",
                ["version"] = "1.0.0",
                ["files"] = Array.Empty<object>(),
                ["dependencies"] = new Dictionary<string, string> { ["minecraft"] = "1.21.4", ["fabric-loader"] = "0.16.10" },
            })),
            ("overrides/mods/a.jar", "mod-a"),
            ("overrides/config/a.cfg", "cfg-a"),
            ("overrides/options.txt", "opt"));
        var recorder = new LoaderRecorder();
        DragImportService.LoaderInstallerOverride = recorder.InstallAsync;

        DropImportPlan plan = Assert.Single(DragImportService.Classify([zip]));
        Assert.Equal(DropImportKind.ModrinthModpack, plan.Kind);
        string? error = await DragImportService.ImportOneAsync(plan, null, null);

        Assert.Null(error);
        string game = YamlRead.EnsureGameDirectory();
        ModpackLoaderInstallRequest request = Assert.Single(recorder.Requests);
        Assert.Equal("drag-modrinth", request.InstanceName);
        Assert.NotEqual(Path.GetFullPath(game), Path.GetFullPath(request.GameRoot));
        Assert.Equal("1.21.4", request.MinecraftVersion);
        Assert.Equal("Fabric", request.LoaderName);
        Assert.Equal("0.16.10", request.LoaderVersion);
        // 加载器安装阶段拿到的是暂存根；提交成功后暂存目录已清理，不会留下嵌套 versions/。
        Assert.False(Directory.Exists(request.GameRoot));

        string instance = Path.Combine(game, "versions", "drag-modrinth");
        Assert.True(File.Exists(Path.Combine(instance, "drag-modrinth.json")));
        Assert.True(File.Exists(Path.Combine(instance, "drag-modrinth.jar")));
        Assert.Equal("mod-a", await File.ReadAllTextAsync(Path.Combine(instance, "mods", "a.jar")));
        Assert.Equal("cfg-a", await File.ReadAllTextAsync(Path.Combine(instance, "config", "a.cfg")));
        Assert.Equal("opt", await File.ReadAllTextAsync(Path.Combine(instance, "options.txt")));
        Assert.False(Directory.Exists(Path.Combine(instance, "versions")));
        Assert.False(Directory.Exists(Path.Combine(game, "mods")));
        Assert.False(Directory.Exists(Path.Combine(game, "config")));
        Assert.False(File.Exists(Path.Combine(game, "options.txt")));

        string effectiveMods = VersionIsolation.ResolveContentDirectory(game, "drag-modrinth", "mods", true);
        Assert.Equal(Path.Combine(instance, "mods"), effectiveMods);
        Assert.True(File.Exists(Path.Combine(effectiveMods, "a.jar")));

        InstanceCatalog.ClearCaches();
        InstanceSnapshot snapshot = Assert.Single(InstanceCatalog.ScanDirectory(game), item => item.Id == "drag-modrinth");
        Assert.Equal("1.21.4", snapshot.Version);
        Assert.Equal("Fabric", snapshot.Loader);
        InstanceInfo info = Assert.Single(ToolPages.RealInstances(), item => item.Name == "drag-modrinth");
        Assert.Equal("Fabric", info.Loader);
        Assert.Equal("0.16.10", ToolPages.ResolveLoaderVersion(info));
    }

    [Fact]
    public async Task CurseForge_drag_import_creates_self_contained_instance_visible_to_catalog()
    {
        string oldKey = LocalSettings.Current.CurseForgeApiKey;
        LocalSettings.Current.CurseForgeApiKey = "test-key";
        try
        {
            string zip = WriteZip(Path.Combine(_root, "imports", "drag-curseforge.zip"),
                ("manifest.json", JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["manifestType"] = "minecraftModpack",
                    ["manifestVersion"] = 1,
                    ["name"] = "Drag CF",
                    ["version"] = "1.0.0",
                    ["author"] = "tester",
                    ["files"] = Array.Empty<object>(),
                    ["overrides"] = "overrides",
                    ["minecraft"] = new Dictionary<string, object?>
                    {
                        ["version"] = "1.20.1",
                        ["modLoaders"] = new object[]
                        {
                            new Dictionary<string, object?> { ["id"] = "forge-47.2.0", ["primary"] = true },
                        },
                    },
                })),
                ("overrides/mods/b.jar", "mod-b"),
                ("overrides/config/b.cfg", "cfg-b"));
            var recorder = new LoaderRecorder
            {
                MinecraftVersion = "1.20.1",
                MainClass = "cpw.mods.bootstraplauncher.BootstrapLauncher",
                LoaderLibrary = "net.minecraftforge:forge:1.20.1-47.2.0",
            };
            DragImportService.LoaderInstallerOverride = recorder.InstallAsync;

            DropImportPlan plan = Assert.Single(DragImportService.Classify([zip]));
            Assert.Equal(DropImportKind.CurseForgeModpack, plan.Kind);
            string? error = await DragImportService.ImportOneAsync(plan, null, null);

            Assert.Null(error);
            string game = YamlRead.EnsureGameDirectory();
            ModpackLoaderInstallRequest request = Assert.Single(recorder.Requests);
            Assert.Equal("drag-curseforge", request.InstanceName);
            Assert.NotEqual(Path.GetFullPath(game), Path.GetFullPath(request.GameRoot));
            Assert.Equal("1.20.1", request.MinecraftVersion);
            Assert.Equal("Forge", request.LoaderName);
            Assert.Equal("47.2.0", request.LoaderVersion);
            Assert.False(Directory.Exists(request.GameRoot));

            string instance = Path.Combine(game, "versions", "drag-curseforge");
            Assert.True(File.Exists(Path.Combine(instance, "drag-curseforge.json")));
            Assert.True(File.Exists(Path.Combine(instance, "drag-curseforge.jar")));
            Assert.Equal("mod-b", await File.ReadAllTextAsync(Path.Combine(instance, "mods", "b.jar")));
            Assert.Equal("cfg-b", await File.ReadAllTextAsync(Path.Combine(instance, "config", "b.cfg")));
            Assert.False(Directory.Exists(Path.Combine(instance, "versions")));
            Assert.False(Directory.Exists(Path.Combine(game, "mods")));
            Assert.False(Directory.Exists(Path.Combine(game, "config")));

            string effectiveMods = VersionIsolation.ResolveContentDirectory(game, "drag-curseforge", "mods", true);
            Assert.Equal(Path.Combine(instance, "mods"), effectiveMods);
            Assert.True(File.Exists(Path.Combine(effectiveMods, "b.jar")));

            InstanceCatalog.ClearCaches();
            InstanceSnapshot snapshot = Assert.Single(InstanceCatalog.ScanDirectory(game), item => item.Id == "drag-curseforge");
            Assert.Equal("1.20.1", snapshot.Version);
            Assert.Equal("Forge", snapshot.Loader);
            InstanceInfo info = Assert.Single(ToolPages.RealInstances(), item => item.Name == "drag-curseforge");
            Assert.Equal("Forge", info.Loader);
            Assert.Equal("47.2.0", ToolPages.ResolveLoaderVersion(info));
        }
        finally
        {
            LocalSettings.Current.CurseForgeApiKey = oldKey;
        }
    }

    [Trait("Category", "UI")]
    [Fact]
    public void Studio_preselects_persisted_current_instance()
    {
        string oldSelected = LocalSettings.Current.SelectedInstanceId;
        HeadlessUi.Run(() =>
        {
            string previousRoot = YamlRead.DataRoot;
            Window? window = null;
            try
            {
                L.Initialize();
                L.SetLanguage("zh-CN");
                string game = YamlRead.EnsureGameDirectory();
                WriteInstance(game, "First Pack", InstanceJson("First Pack", "1.21.4", "net.minecraft.client.main.Main"));
                WriteInstance(game, "Second Pack", InstanceJson("Second Pack", "1.20.1", "cpw.mods.bootstraplauncher.BootstrapLauncher", "net.minecraftforge:forge:1.20.1-47.2.0"));
                InstanceCatalog.ClearCaches();
                LocalSettings.Current.SelectedInstanceId = "Second Pack";

                var page = new ModpackStudioPage();
                window = ViewSmokeTests.Host(page);
                ViewSmokeTests.Relayout(window);

                ComboBox instanceCombo = page.GetVisualDescendants().OfType<ComboBox>().First();
                var names = ((IEnumerable<string>)instanceCombo.ItemsSource!).ToList();
                Assert.Contains("Second Pack", names);
                Assert.Equal(names.IndexOf("Second Pack"), instanceCombo.SelectedIndex);
                Assert.Equal("Second Pack", instanceCombo.SelectedItem as string);
                // 名称框随选中实例更新，证明实际加载的是当前实例而不是固定 index 0。
                Assert.Contains(page.GetVisualDescendants().OfType<TextBox>(), box => box.Text == "Second Pack");
            }
            finally
            {
                window?.Close();
                YamlRead.DataRoot = previousRoot;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
                InstanceCatalog.ClearCaches();
            }
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void NekoSolo_checklist_for_self_contained_instance_omits_phantom_parent_and_shared_rows()
    {
        HeadlessUi.Run(() =>
        {
            string previousRoot = YamlRead.DataRoot;
            Window? window = null;
            Window? dialogWindow = null;
            Action<string, object, Control?>? handler = null;
            try
            {
                L.Initialize();
                L.SetLanguage("zh-CN");
                string game = YamlRead.EnsureGameDirectory();
                WriteInstance(game, "Solo Pack", InstanceJson("Solo Pack", "1.21.4", "net.fabricmc.loader.impl.launch.knot.KnotClient", "net.fabricmc:fabric-loader:0.16.10", "net.minecraft:client:1.21.4"),
                    ("mods/a.jar", "mod-a"), ("config/a.toml", "cfg"), ("options.txt", "opt"));
                // 已安装的原版基础版本仍在磁盘上，但自包含实例没有 inheritsFrom：不能把它当继承版本打包或列进清单。
                WriteInstance(game, "1.21.4", InstanceJson("1.21.4", null, "net.minecraft.client.main.Main"), ("1.21.4.jar", "vanilla-jar"));
                InstanceCatalog.ClearCaches();

                Control page = ToolPages.Create("solo") ?? throw new InvalidOperationException("NekoSolo 页未创建");
                window = ViewSmokeTests.Host(page);
                ViewSmokeTests.Relayout(window);

                Button checklistButton = Named<Button>(page, "SoloChecklistButton");
                Assert.Equal("查看打包内容清单（5 项）", checklistButton.Content as string);

                string? capturedTitle = null;
                object? capturedContent = null;
                handler = (title, content, _) =>
                {
                    capturedTitle = title;
                    capturedContent = content;
                };
                Shell.DialogRequested += handler;
                checklistButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Equal("打包内容清单", capturedTitle);
                StackPanel dialog = Assert.IsType<StackPanel>(capturedContent);
                dialogWindow = ViewSmokeTests.Host(dialog);
                ViewSmokeTests.Relayout(dialogWindow);
                string text = UiText.Of(dialog);
                Assert.Contains("当前实例「Solo Pack」将写入以下 5 项内容：", text);
                Assert.Contains("manifest.json", text);
                Assert.Contains("icon.png", text);
                Assert.Contains("files/", text);
                Assert.Contains("minecraft/versions/Solo Pack/", text);
                Assert.Contains("jre/", text);
                Assert.DoesNotContain("minecraft/versions/1.21.4/", text);
                Assert.DoesNotContain("继承版本", text);
                Assert.DoesNotContain("minecraft/libraries/", text);
                Assert.DoesNotContain("minecraft/assets/", text);
                Assert.DoesNotContain("minecraft/mods/", text);
                Assert.DoesNotContain("minecraft/config/", text);
                Assert.Equal(5, Named<StackPanel>(dialog, "SoloChecklistRows").Children.Count);
            }
            finally
            {
                if (handler is not null) Shell.DialogRequested -= handler;
                dialogWindow?.Close();
                window?.Close();
                YamlRead.DataRoot = previousRoot;
                InstanceCatalog.ClearCaches();
            }
        });
    }

    [Fact]
    public void Solo_plan_entries_exactly_match_built_archive()
    {
        string app = Path.Combine(_root, "app");
        WriteFile(app, "Mofumofu.Launcher.exe", "exe");
        WriteFile(app, "Fake.dll", "dll");
        WriteFile(app, "runtimes/win-x64/native/a.dll", "native");

        string game = YamlRead.EnsureGameDirectory();
        WriteInstance(game, "Solo Pack", InstanceJson("Solo Pack", "1.21.4", "net.fabricmc.loader.impl.launch.knot.KnotClient", "net.fabricmc:fabric-loader:0.16.10"),
            ("mods/a.jar", "mod-a"), ("config/a.toml", "cfg"), ("options.txt", "opt"), ("saves/World/level.dat", "lvl"));
        WriteInstance(game, "1.21.4", InstanceJson("1.21.4", null, "net.minecraft.client.main.Main"), ("1.21.4.jar", "vanilla-jar"));
        WriteFile(game, "libraries/lwjgl.jar", "lib");
        WriteFile(game, "assets/indexes/1.21.4.json", "{}");
        WriteFile(game, "mods/shared.jar", "shared");
        WriteFile(game, "config/shared.toml", "shared-cfg");
        WriteFile(game, "options.txt", "root-opt");
        WriteFile(game, "servers.dat", "servers");

        string launcher = Path.Combine(app, "Mofumofu.Launcher.exe");
        SoloPackageBuilder.SoloPayloadPlan plan = SoloPackageBuilder.DescribePlan(launcher, game, "Solo Pack", javaHome: null);
        Assert.Empty(plan.ParentVersionIds);
        Assert.True(plan.HasLauncherFiles);
        Assert.True(plan.HasLibraries);
        Assert.True(plan.HasAssets);
        Assert.False(plan.HasJava);
        Assert.Equal(new[] { "mods", "config" }, plan.SharedFolders);
        Assert.Equal(new[] { "options.txt", "servers.dat" }, plan.SharedRootFiles);
        // 磁盘上的 1.21.4 原版基础版本不在继承链里，不得进入计划或压缩包。
        Assert.DoesNotContain(plan.Entries, entry => entry.StartsWith("minecraft/versions/1.21.4/", StringComparison.Ordinal));
        Assert.Contains("minecraft/versions/Solo Pack/mods/a.jar", plan.Entries);
        Assert.Contains("minecraft/mods/shared.jar", plan.Entries);
        Assert.Contains("minecraft/libraries/lwjgl.jar", plan.Entries);
        Assert.Contains("minecraft/assets/indexes/1.21.4.json", plan.Entries);
        Assert.Contains("files/Mofumofu.Launcher.exe", plan.Entries);
        Assert.Contains("files/Fake.dll", plan.Entries);

        string zip = Path.Combine(_root, "out", "solo.zip");
        var built = SoloPackageBuilder.Build(zip, launcher, game, "Solo Pack", "{\"packId\":\"test\"}", [1, 2, 3], javaHome: null);
        Assert.Equal(plan.Entries.Count + 2, built.Files);
        using (ZipArchive archive = ZipFile.OpenRead(zip))
        {
            string[] actual = archive.Entries.Select(entry => entry.FullName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            string[] expected = plan.Entries.Concat(["manifest.json", "icon.png"]).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            Assert.Equal(expected, actual);
        }

        // 内嵌 Java 计划同样来自 CollectFiles：只有 jre 目录真的可用时才会出现 jre/ 条目。
        string javaHome = Path.Combine(_root, "jre");
        WriteFile(javaHome, "bin/java.exe", "java");
        SoloPackageBuilder.SoloPayloadPlan javaPlan = SoloPackageBuilder.DescribePlan(launcher, game, "Solo Pack", javaHome);
        Assert.True(javaPlan.HasJava);
        Assert.Contains("jre/bin/java.exe", javaPlan.Entries);
        string zipWithJava = Path.Combine(_root, "out", "solo-java.zip");
        var builtWithJava = SoloPackageBuilder.Build(zipWithJava, launcher, game, "Solo Pack", "{}", [1, 2, 3], javaHome);
        Assert.Equal(javaPlan.Entries.Count + 2, builtWithJava.Files);
        using (ZipArchive archive = ZipFile.OpenRead(zipWithJava))
        {
            string[] actual = archive.Entries.Select(entry => entry.FullName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            string[] expected = javaPlan.Entries.Concat(["manifest.json", "icon.png"]).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            Assert.Equal(expected, actual);
        }
    }

    [Trait("Category", "UI")]
    [Fact]
    public void Studio_export_of_self_contained_forge_and_neoforge_instances_keeps_loader_dependencies()
    {
        string oldSelected = LocalSettings.Current.SelectedInstanceId;
        HeadlessUi.Run(() =>
        {
            string previousRoot = YamlRead.DataRoot;
            Window? window = null;
            try
            {
                L.Initialize();
                L.SetLanguage("zh-CN");
                string game = YamlRead.EnsureGameDirectory();
                WriteInstance(game, "Forge Story", InstanceJson("Forge Story", "1.20.1", "cpw.mods.bootstraplauncher.BootstrapLauncher", "net.minecraftforge:forge:1.20.1-47.2.0"), ("config/a.toml", "a=1"));
                WriteInstance(game, "Neo Story", InstanceJson("Neo Story", "1.21.1", "cpw.mods.bootstraplauncher.BootstrapLauncher", "net.neoforged:neoforge:21.1.72"), ("config/b.toml", "b=1"));
                InstanceCatalog.ClearCaches();
                LocalSettings.Current.SelectedInstanceId = "Forge Story";

                var page = new ModpackStudioPage();
                window = ViewSmokeTests.Host(page);
                ViewSmokeTests.Relayout(window);

                ComboBox combo = page.GetVisualDescendants().OfType<ComboBox>().First();
                var names = ((IEnumerable<string>)combo.ItemsSource!).ToList();
                Assert.Equal(names.IndexOf("Forge Story"), combo.SelectedIndex);
                CheckBox? prefer = page.GetVisualDescendants().OfType<CheckBox>().FirstOrDefault(check => check.Content is string content && content.Contains("Modrinth"));
                if (prefer is not null)
                {
                    prefer.IsChecked = false;
                    Click(prefer);
                }

                string outDir = Path.Combine(_root, "out");
                Directory.CreateDirectory(outDir);

                // Forge -> Modrinth：写 forge 依赖与真实版本号，而不是静默省略。
                string forgeMr = Path.Combine(outDir, "forge.mrpack");
                AwaitExport(page.ExportToPathAsync(forgeMr));
                using (ZipArchive archive = ZipFile.OpenRead(forgeMr))
                using (JsonDocument index = ReadZipJson(archive, "modrinth.index.json"))
                {
                    JsonElement dependencies = index.RootElement.GetProperty("dependencies");
                    Assert.Equal("1.20.1", dependencies.GetProperty("minecraft").GetString());
                    Assert.Equal("47.2.0", dependencies.GetProperty("forge").GetString());
                }

                // Forge -> Prism：mmc-pack 里 net.minecraftforge 组件版本正确。
                Click(page.GetVisualDescendants().OfType<RadioButton>().First(radio => (radio.Content as string) == "MultiMC（.zip）"));
                ViewSmokeTests.Relayout(window);
                string forgePrism = Path.Combine(outDir, "forge-prism.zip");
                AwaitExport(page.ExportToPathAsync(forgePrism));
                using (ZipArchive archive = ZipFile.OpenRead(forgePrism))
                using (JsonDocument pack = ReadZipJson(archive, "mmc-pack.json"))
                {
                    JsonElement component = pack.RootElement.GetProperty("components").EnumerateArray()
                        .Single(item => item.GetProperty("uid").GetString() == "net.minecraftforge");
                    Assert.Equal("47.2.0", component.GetProperty("version").GetString());
                }

                // 切到自包含 NeoForge 实例：Modrinth 依赖 + CurseForge manifest modLoaders 都带真实版本。
                combo.SelectedIndex = names.IndexOf("Neo Story");
                ViewSmokeTests.Relayout(window);
                Click(page.GetVisualDescendants().OfType<RadioButton>().First(radio => (radio.Content as string) == "Modrinth（.mrpack）"));
                ViewSmokeTests.Relayout(window);
                string neoMr = Path.Combine(outDir, "neo.mrpack");
                AwaitExport(page.ExportToPathAsync(neoMr));
                using (ZipArchive archive = ZipFile.OpenRead(neoMr))
                using (JsonDocument index = ReadZipJson(archive, "modrinth.index.json"))
                {
                    JsonElement dependencies = index.RootElement.GetProperty("dependencies");
                    Assert.Equal("1.21.1", dependencies.GetProperty("minecraft").GetString());
                    Assert.Equal("21.1.72", dependencies.GetProperty("neoforge").GetString());
                }

                Click(page.GetVisualDescendants().OfType<RadioButton>().First(radio => (radio.Content as string) == "CurseForge（.zip）"));
                ViewSmokeTests.Relayout(window);
                string neoCf = Path.Combine(outDir, "neo-curseforge.zip");
                AwaitExport(page.ExportToPathAsync(neoCf));
                using (ZipArchive archive = ZipFile.OpenRead(neoCf))
                using (JsonDocument manifest = ReadZipJson(archive, "manifest.json"))
                {
                    JsonElement loader = manifest.RootElement.GetProperty("minecraft").GetProperty("modLoaders").EnumerateArray().Single();
                    Assert.Equal("neoforge-21.1.72", loader.GetProperty("id").GetString());
                }

                // Forge -> MCBBS：addons 带 forge 组件版本。
                combo.SelectedIndex = names.IndexOf("Forge Story");
                ViewSmokeTests.Relayout(window);
                Click(page.GetVisualDescendants().OfType<RadioButton>().First(radio => (radio.Content as string) == "MCBBS（.zip）"));
                ViewSmokeTests.Relayout(window);
                string forgeMcbbs = Path.Combine(outDir, "forge-mcbbs.zip");
                AwaitExport(page.ExportToPathAsync(forgeMcbbs));
                using (ZipArchive archive = ZipFile.OpenRead(forgeMcbbs))
                using (JsonDocument meta = ReadZipJson(archive, "mcbbs.packmeta"))
                {
                    List<JsonElement> addons = meta.RootElement.GetProperty("addons").EnumerateArray().ToList();
                    Assert.Contains(addons, addon => addon.GetProperty("id").GetString() == "game" && addon.GetProperty("version").GetString() == "1.20.1");
                    Assert.Contains(addons, addon => addon.GetProperty("id").GetString() == "forge" && addon.GetProperty("version").GetString() == "47.2.0");
                }
            }
            finally
            {
                window?.Close();
                YamlRead.DataRoot = previousRoot;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
                InstanceCatalog.ClearCaches();
            }
        });
    }
}
