using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Config;
using MofuCore.Download.Mcbbs;
using MofuCore.Download.ModpackFormats;
using MofuCore.Download.Modrinth;
using MofuCore.Download.MultiMc;
using MofuCore.Download.Prism;
using Xunit;

namespace MofuCore.Tests;

[CollectionDefinition("ModpackFormatState", DisableParallelization = true)]
public sealed class ModpackFormatStateCollection
{
}

/// <summary>
/// MCBBS 整合包导入/导出与 MultiMC/Prism 导入的离线测试：不访问真实网络、不改用户配置（<see cref="YamlRead.DataRoot"/> 使用临时目录）。
/// </summary>
[Collection("ModpackFormatState")]
public sealed class ModpackFormatTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;
    private readonly string _game;

    public ModpackFormatTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "modpack-formats-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _previousDataRoot = YamlRead.DataRoot;
        string dataRoot = Path.Combine(_root, "data");
        Directory.CreateDirectory(dataRoot);
        YamlRead.DataRoot = dataRoot;
        _game = Path.Combine(_root, "game");
        Directory.CreateDirectory(_game);
    }

    public void Dispose()
    {
        YamlRead.DataRoot = _previousDataRoot;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结论。
        }
    }

    // ───────────────────────────── MCBBS 导入 ─────────────────────────────

    [Fact]
    public async Task Mcbbs_import_extracts_overrides_installs_loader_and_applies_launch_info()
    {
        string hashA = Sha1Hex("jar-a");
        string hashB = Sha1Hex("jar-b");
        string manifest = $$"""
        {
          "manifestType": "minecraftModpack",
          "manifestVersion": 2,
          "name": "Test Pack",
          "version": "1.2.0",
          "author": "Tester",
          "description": "demo",
          "fileApi": "https://file.example/api/v1/",
          "url": "https://example.invalid/pack",
          "forceUpdate": false,
          "origin": [{"type": "curseforge", "id": 123}],
          "addons": [{"id": "game", "version": "1.20.1"}, {"id": "fabric", "version": "0.15.7"}],
          "libraries": [],
          "files": [
            {"type": "addon", "force": true, "path": "mods/a.jar", "hash": "{{hashA}}"},
            {"type": "addon", "force": true, "path": "mods/b.jar", "hash": "{{hashB}}"}
          ],
          "settings": {"install_mods": true, "install_resourcepack": true},
          "launchInfo": {"minMemory": 2048, "supportJava": [17], "launchArgument": ["--demo"], "javaArgument": ["-Dfoo=bar"]}
        }
        """;
        string zip = WriteZip(Path.Combine(_root, "in"), "Test Pack.zip",
            ("mcbbs.packmeta", manifest),
            ("overrides/options.txt", "lang:zh_cn"),
            ("overrides/config/x.toml", "a=1"),
            ("overrides/mods/a.jar", "jar-a"));

        var recorder = new LoaderRecorder();
        var addonDownloads = new List<(string Path, string Url, string Destination)>();
        var options = new McbbsInstallOptions
        {
            JavaExecutable = "C:/java/bin/javaw.exe",
            LoaderInstaller = recorder.InstallAsync,
            AddonFileDownloader = (entry, url, destination, _) =>
            {
                addonDownloads.Add((entry.Path, url, destination));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.WriteAllText(destination, "jar-b");
                return Task.CompletedTask;
            },
        };

        ModpackFormatInstallResult result = await McbbsModpackInstall.InstallAsync(zip, _game, options);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("mcbbs", result.DetectedFormat);
        Assert.Equal("Test Pack", result.InstanceName);
        Assert.Equal("1.20.1", result.MinecraftVersion);
        Assert.Equal("Fabric", result.LoaderName);
        Assert.Equal("0.15.7", result.LoaderVersion);
        Assert.Equal(4, result.InstalledFiles);
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal(0, result.ReusedFiles);
        Assert.Equal(0, result.SkippedFiles);
        Assert.Empty(result.Errors);
        Assert.Empty(result.Warnings);

        Assert.Single(recorder.Requests);
        ModpackLoaderInstallRequest request = recorder.Requests[0];
        Assert.Equal(Path.GetFullPath(_game), request.GameRoot);
        Assert.Equal("Test Pack", request.InstanceName);
        Assert.Equal("1.20.1", request.MinecraftVersion);
        Assert.Equal("Fabric", request.LoaderName);
        Assert.Equal("0.15.7", request.LoaderVersion);
        Assert.Equal("C:/java/bin/javaw.exe", request.JavaExecutable);

        Assert.Single(addonDownloads);
        Assert.Equal("mods/b.jar", addonDownloads[0].Path);
        Assert.Equal("https://file.example/api/v1/overrides/mods/b.jar", addonDownloads[0].Url);
        Assert.EndsWith("mods/b.jar", addonDownloads[0].Destination.Replace('\\', '/'));
        Assert.Contains(".mofu-mcbbs-", addonDownloads[0].Destination.Replace('\\', '/'));

        string versionsRoot = Path.Combine(_game, "versions");
        Assert.Equal(new[] { "Test Pack" }, Directory.GetDirectories(versionsRoot).Select(path => Path.GetFileName(path)!).ToArray());

        string instance = Path.Combine(versionsRoot, "Test Pack");
        Assert.Equal("lang:zh_cn", File.ReadAllText(Path.Combine(instance, "options.txt")));
        Assert.Equal("a=1", File.ReadAllText(Path.Combine(instance, "config", "x.toml")));
        Assert.Equal("jar-a", File.ReadAllText(Path.Combine(instance, "mods", "a.jar")));
        Assert.Equal("jar-b", File.ReadAllText(Path.Combine(instance, "mods", "b.jar")));
        Assert.False(File.Exists(Path.Combine(instance, "mcbbs.packmeta")));
        Assert.False(File.Exists(Path.Combine(instance, "overrides", "options.txt")));

        InstanceJavaConfig saved = YamlRead.LoadInstanceJavaConfig(instance);
        Assert.False(saved.AutomaticMemory);
        Assert.Equal(2048, saved.MinMemoryMB);
        Assert.Equal(4096, saved.MaxMemoryMB);
        Assert.Equal(new[] { "--demo" }, saved.AdditionalGameArguments);
        Assert.Equal(new[] { "-Dfoo=bar" }, saved.AdditionalJvmArguments);
        Assert.Equal(string.Empty, saved.JavaExecutable);
    }

    [Fact]
    public async Task Mcbbs_import_supports_single_top_level_directory_layout()
    {
        string manifest = """
        {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Nested Name","version":"1.0","author":"Tester",
         "addons":[{"id":"game","version":"1.20.1"}],"files":[]}
        """;
        string zip = WriteZip(Path.Combine(_root, "in"), "outer.zip",
            ("Nested Pack/mcbbs.packmeta", manifest),
            ("Nested Pack/overrides/options.txt", "nested"));

        var options = new McbbsInstallOptions { InstallLoader = false };
        ModpackFormatInstallResult result = await McbbsModpackInstall.InstallAsync(zip, _game, options);

        Assert.Equal("Nested Name", result.InstanceName);
        Assert.Equal("Vanilla", result.LoaderName);
        Assert.Equal(1, result.InstalledFiles);
        Assert.Equal("nested", File.ReadAllText(Path.Combine(_game, "versions", "Nested Name", "options.txt")));
        Assert.False(Directory.Exists(Path.Combine(_game, "versions", "Nested Name", "Nested Pack")));
        Assert.Contains(result.Warnings, warning => warning.Contains("已按选项跳过加载器安装"));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("overrides/../../evil.txt")]
    [InlineData("overrides/sub/../../../evil.txt")]
    [InlineData("/absolute.txt")]
    public async Task Mcbbs_import_rejects_unsafe_archive_paths(string unsafeEntry)
    {
        string manifest = """
        {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Unsafe Pack","version":"1.0","author":"Tester",
         "addons":[{"id":"game","version":"1.20.1"}],"files":[]}
        """;
        string zip = WriteZip(Path.Combine(_root, "in"), "unsafe.zip",
            ("mcbbs.packmeta", manifest),
            ("overrides/options.txt", "safe"),
            (unsafeEntry, "boom"));

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(
            () => McbbsModpackInstall.InstallAsync(zip, _game, new McbbsInstallOptions { InstallLoader = false }));

        Assert.Contains("不安全的路径", error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_game, "versions")));
        Assert.Empty(Directory.GetFiles(_root, "evil.txt", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_root, "absolute.txt", SearchOption.AllDirectories));
    }

    public static IEnumerable<object[]> InvalidMcbbsManifestCases()
    {
        yield return new object[]
        {
            """{"manifestType":"minecraftModpack","manifestVersion":2,"name":"Pack","version":"1.0","author":"Tester","addons":[{"id":"game","version":"1.20.1"}],"files":[{"type":"addon","force":true,"path":"../evil.jar","hash":"AABB"}]}""",
            "files[0].path 不安全",
        };
        yield return new object[]
        {
            """{"manifestType":"minecraftModpack","manifestVersion":2,"name":"Pack","version":"1.0","author":"Tester","addons":[{"id":"game","version":"1.20.1"}],"files":[{"type":"curse","force":true,"projectID":1,"fileID":2,"fileName":"../evil.jar","url":"https://example.invalid/a.jar"}]}""",
            "files[0].fileName 不安全",
        };
        yield return new object[]
        {
            """{"manifestType":"minecraftModpack","manifestVersion":2,"name":"Pack","version":"1.0","author":"Tester","addons":[{"id":"game","version":"1.20.1"}],"files":[{"type":"curse","force":true,"projectID":1,"fileID":2,"fileName":"a.jar","url":"file:///c:/a.jar"}]}""",
            "只支持 http/https",
        };
        yield return new object[]
        {
            """{"manifestType":"minecraftModpack","manifestVersion":2,"name":"Pack","version":"1.0","author":"Tester","addons":[{"id":"fabric","version":"0.15.7"}],"files":[]}""",
            "找不到 game 版本",
        };
        yield return new object[]
        {
            """{"manifestType":"minecraftModpack","manifestVersion":2,"name":"Pack","version":"1.0","author":"Tester"}""",
            "缺少 addons 列表",
        };
        yield return new object[]
        {
            """{"manifestType":"minecraftPack","manifestVersion":2,"name":"Pack","version":"1.0","author":"Tester","addons":[{"id":"game","version":"1.20.1"}]}""",
            "不支持的 manifestType",
        };
        yield return new object[]
        {
            """{"manifestType":"minecraftModpack","manifestVersion":2,"name":"Pack","version":"1.0","author":"Tester","files":[]}""",
            "缺少 addons 列表",
        };
    }

    [Theory]
    [MemberData(nameof(InvalidMcbbsManifestCases))]
    public async Task Mcbbs_import_rejects_invalid_manifest_entries(string manifestJson, string expectedFragment)
    {
        string zip = WriteZip(Path.Combine(_root, "in"), "invalid.zip",
            ("mcbbs.packmeta", manifestJson),
            ("overrides/options.txt", "safe"));

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(
            () => McbbsModpackInstall.InstallAsync(zip, _game, new McbbsInstallOptions { InstallLoader = false }));

        Assert.Contains(expectedFragment, error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_game, "versions")));
    }

    [Fact]
    public async Task Mcbbs_import_legacy_manifest_reports_missing_addon_and_hash_mismatch_without_throwing()
    {
        string manifest = $$"""
        {
          "manifestType": "minecraftModpack",
          "manifestVersion": 1,
          "name": "Legacy Pack",
          "version": "1.0",
          "author": "Tester",
          "addons": [{"id": "game", "version": "1.19.2"}],
          "files": [
            {"type": "addon", "force": true, "path": "mods/bad.jar", "hash": "{{Sha1Hex("original")}}"},
            {"type": "addon", "force": true, "path": "mods/missing.jar", "hash": "{{Sha1Hex("missing")}}"},
            {"type": "addon", "force": true, "path": "mods/good.jar", "hash": "{{Sha1Hex("good")}}"}
          ],
          "launchInfo": {}
        }
        """;
        string zip = WriteZip(Path.Combine(_root, "in"), "legacy.zip",
            ("manifest.json", manifest),
            ("overrides/options.txt", "opt"),
            ("overrides/mods/bad.jar", "tampered"),
            ("overrides/mods/good.jar", "good"));

        ModpackFormatInstallResult result = await McbbsModpackInstall.InstallAsync(
            zip, _game, new McbbsInstallOptions { InstallLoader = false });

        Assert.False(result.Success);
        Assert.Equal("mcbbs", result.DetectedFormat);
        Assert.Equal("Legacy Pack", result.InstanceName);
        Assert.Equal("1.19.2", result.MinecraftVersion);
        Assert.Equal("Vanilla", result.LoaderName);
        Assert.Equal(string.Empty, result.LoaderVersion);
        Assert.Single(result.Errors);
        Assert.Contains("AddonFile 校验失败：mods/bad.jar", result.Errors[0]);
        Assert.Contains("期望 SHA-1 " + Sha1Hex("original"), result.Errors[0]);
        Assert.Equal(1, result.SkippedFiles);
        Assert.Contains(result.Warnings, warning => warning.Contains("无法补齐：mods/missing.jar"));
        Assert.Contains(result.Warnings, warning => warning.Contains("已按选项跳过加载器安装"));
        Assert.Equal(3, result.InstalledFiles);
        Assert.Equal(0, result.DownloadedFiles);

        string instance = Path.Combine(_game, "versions", "Legacy Pack");
        Assert.Equal("tampered", File.ReadAllText(Path.Combine(instance, "mods", "bad.jar")));
        Assert.Equal("good", File.ReadAllText(Path.Combine(instance, "mods", "good.jar")));
        Assert.False(File.Exists(Path.Combine(instance, "mods", "missing.jar")));
        Assert.False(File.Exists(Path.Combine(instance, "java_config.yaml")));
    }

    [Fact]
    public async Task Mcbbs_import_handles_mixed_addons_and_uses_first_supported_loader()
    {
        string manifest = """
        {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Mixed Pack","version":"1.0","author":"Tester",
         "addons":[{"id":"game","version":"1.20.1"},{"id":"optifine","version":"HD_U_I6"},{"id":"forge","version":"47.2.0"}],
         "files":[]}
        """;
        string zip = WriteZip(Path.Combine(_root, "in"), "mixed.zip",
            ("mcbbs.packmeta", manifest),
            ("overrides/options.txt", "opt"));
        var recorder = new LoaderRecorder();
        ModpackFormatInstallResult result = await McbbsModpackInstall.InstallAsync(zip, _game, new McbbsInstallOptions
        {
            LoaderInstaller = recorder.InstallAsync,
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("Forge", result.LoaderName);
        Assert.Equal("47.2.0", result.LoaderVersion);
        Assert.Single(recorder.Requests);
        Assert.Equal("Forge", recorder.Requests[0].LoaderName);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Mcbbs_import_handles_curse_files_with_injected_downloader()
    {
        string manifest = """
        {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Curse Pack","version":"1.0","author":"Tester",
         "addons":[{"id":"game","version":"1.20.1"}],
         "files":[
           {"type":"curse","force":true,"projectID":238222,"fileID":123456,"fileName":"jei.jar","url":"https://example.invalid/jei.jar"},
           {"type":"curse","force":false,"projectID":1,"fileID":2,"fileName":"keep.jar","url":"https://example.invalid/keep.jar"},
           {"type":"curse","force":false,"projectID":3,"fileID":4,"fileName":"fallback.jar","url":"https://example.invalid/fallback.jar"}
         ]}
        """;
        string zip = WriteZip(Path.Combine(_root, "in"), "curse.zip",
            ("mcbbs.packmeta", manifest),
            ("overrides/options.txt", "opt"),
            ("overrides/mods/keep.jar", "local-keep"));
        string? modsDirectorySeen = null;
        var requested = new List<string>();
        var options = new McbbsInstallOptions
        {
            InstallLoader = false,
            CurseFileDownloader = (entry, modsDirectory, _) =>
            {
                modsDirectorySeen = modsDirectory;
                requested.Add(entry.FileName ?? string.Empty);
                Directory.CreateDirectory(modsDirectory);
                if (entry.FileName == "jei.jar")
                {
                    File.WriteAllText(Path.Combine(modsDirectory, "jei.jar"), "jei-bytes");
                    return Task.FromResult(new McbbsCurseDownloadResult(true, "jei.jar", null));
                }
                if (entry.FileName == "fallback.jar")
                {
                    File.WriteAllText(Path.Combine(modsDirectory, "resolved-fallback.jar"), "fb-bytes");
                    return Task.FromResult(new McbbsCurseDownloadResult(true, "resolved-fallback.jar", null));
                }
                return Task.FromResult(new McbbsCurseDownloadResult(false, null, "unexpected"));
            },
        };

        ModpackFormatInstallResult result = await McbbsModpackInstall.InstallAsync(zip, _game, options);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(new[] { "jei.jar", "fallback.jar" }, requested);
        Assert.NotNull(modsDirectorySeen);
        Assert.Contains(".mofu-mcbbs-", modsDirectorySeen!.Replace('\\', '/'));
        Assert.Equal(1, result.ReusedFiles);
        Assert.Equal(2, result.DownloadedFiles);
        Assert.Equal(0, result.SkippedFiles);
        Assert.Equal(4, result.InstalledFiles);

        string instance = Path.Combine(_game, "versions", "Curse Pack");
        Assert.Equal("opt", File.ReadAllText(Path.Combine(instance, "options.txt")));
        Assert.Equal("local-keep", File.ReadAllText(Path.Combine(instance, "mods", "keep.jar")));
        Assert.Equal("jei-bytes", File.ReadAllText(Path.Combine(instance, "mods", "jei.jar")));
        Assert.Equal("fb-bytes", File.ReadAllText(Path.Combine(instance, "mods", "resolved-fallback.jar")));
        Assert.False(File.Exists(Path.Combine(instance, "mods", "fallback.jar")));
    }

    [Fact]
    public async Task Mcbbs_import_reports_curse_download_failures()
    {
        string manifest = """
        {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Curse Fail Pack","version":"1.0","author":"Tester",
         "addons":[{"id":"game","version":"1.20.1"}],
         "files":[
           {"type":"curse","force":false,"projectID":1,"fileID":2,"fileName":"fail.jar","url":"https://example.invalid/fail.jar"},
           {"type":"curse","force":false,"projectID":3,"fileID":4,"fileName":"escape.jar","url":"https://example.invalid/escape.jar"},
           {"type":"curse","force":false,"projectID":5,"fileID":6,"fileName":"missing.jar","url":"https://example.invalid/missing.jar"}
         ]}
        """;
        string zip = WriteZip(Path.Combine(_root, "in"), "curse-fail.zip",
            ("mcbbs.packmeta", manifest),
            ("overrides/options.txt", "opt"));
        var options = new McbbsInstallOptions
        {
            InstallLoader = false,
            CurseFileDownloader = (entry, modsDirectory, _) =>
            {
                Directory.CreateDirectory(modsDirectory);
                if (entry.FileName == "fail.jar") return Task.FromResult(new McbbsCurseDownloadResult(false, null, "HTTP 404"));
                if (entry.FileName == "escape.jar")
                {
                    return Task.FromResult(new McbbsCurseDownloadResult(true, "../escape.jar", null));
                }
                return Task.FromResult(new McbbsCurseDownloadResult(true, "missing.jar", null));
            },
        };

        ModpackFormatInstallResult result = await McbbsModpackInstall.InstallAsync(zip, _game, options);

        Assert.False(result.Success);
        Assert.Equal(3, result.Errors.Count);
        Assert.Contains(result.Errors, error => error.Contains("CurseForge 文件下载失败") && error.Contains("fail.jar") && error.Contains("HTTP 404"));
        Assert.Contains(result.Errors, error => error.Contains("无法确定安全的文件名") && error.Contains("escape.jar"));
        Assert.Contains(result.Errors, error => error.Contains("未写出预期的文件") && error.Contains("missing.jar"));
        Assert.Equal(3, result.SkippedFiles);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.Equal(1, result.InstalledFiles);

        string instance = Path.Combine(_game, "versions", "Curse Fail Pack");
        Assert.False(File.Exists(Path.Combine(instance, "mods", "fail.jar")));
        Assert.False(File.Exists(Path.Combine(instance, "mods", "escape.jar")));
        Assert.False(File.Exists(Path.Combine(instance, "escape.jar")));
        Assert.False(File.Exists(Path.Combine(_root, "escape.jar")));
        Assert.False(File.Exists(Path.Combine(instance, "mods", "missing.jar")));
    }

    [Fact]
    public async Task Mcbbs_import_can_disable_curse_downloads()
    {
        string manifest = """
        {"manifestType":"minecraftModpack","manifestVersion":2,"name":"No Curse Pack","version":"1.0","author":"Tester",
         "addons":[{"id":"game","version":"1.20.1"}],
         "files":[
           {"type":"curse","force":false,"projectID":1,"fileID":2,"fileName":"a.jar","url":"https://example.invalid/a.jar"},
           {"type":"curse","force":true,"projectID":3,"fileID":4,"fileName":"b.jar","url":"https://example.invalid/b.jar"}
         ]}
        """;
        string zip = WriteZip(Path.Combine(_root, "in"), "no-curse.zip",
            ("mcbbs.packmeta", manifest),
            ("overrides/options.txt", "opt"));
        bool downloaderCalled = false;
        var options = new McbbsInstallOptions
        {
            InstallLoader = false,
            AllowCurseDownloads = false,
            CurseFileDownloader = (_, _, _) =>
            {
                downloaderCalled = true;
                return Task.FromResult(new McbbsCurseDownloadResult(true, "a.jar", null));
            },
        };

        ModpackFormatInstallResult result = await McbbsModpackInstall.InstallAsync(zip, _game, options);

        Assert.False(downloaderCalled);
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(2, result.SkippedFiles);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.Equal(2, result.Warnings.Count(warning => warning.Contains("当前未启用第三方下载")));
        Assert.Equal(1, result.InstalledFiles);
    }

    [Fact]
    public async Task Mcbbs_import_rejects_unsupported_or_versionless_loader_and_cleans_up()
    {
        string unsupportedZip = WriteZip(Path.Combine(_root, "in"), "optifine.zip",
            ("mcbbs.packmeta", """
            {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Opti Pack","version":"1.0","author":"Tester",
             "addons":[{"id":"game","version":"1.20.1"},{"id":"optifine","version":"HD_U_I6"}],"files":[]}
            """),
            ("overrides/options.txt", "opt"));
        InvalidOperationException unsupported = await Assert.ThrowsAsync<InvalidOperationException>(
            () => McbbsModpackInstall.InstallAsync(unsupportedZip, _game, new McbbsInstallOptions { LoaderInstaller = new LoaderRecorder().InstallAsync }));
        Assert.Contains("暂不支持整合包声明的加载器：optifine", unsupported.Message);
        Assert.Contains("Minecraft 1.20.1", unsupported.Message);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_game, "versions")));

        string versionlessZip = WriteZip(Path.Combine(_root, "in"), "forge-no-version.zip",
            ("mcbbs.packmeta", """
            {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Forge Pack","version":"1.0","author":"Tester",
             "addons":[{"id":"game","version":"1.20.1"},{"id":"forge","version":""}],"files":[]}
            """),
            ("overrides/options.txt", "opt"));
        var recorder = new LoaderRecorder();
        InvalidOperationException versionless = await Assert.ThrowsAsync<InvalidOperationException>(
            () => McbbsModpackInstall.InstallAsync(versionlessZip, _game, new McbbsInstallOptions { LoaderInstaller = recorder.InstallAsync }));
        Assert.Contains("未提供 Forge 加载器版本", versionless.Message);
        Assert.Empty(recorder.Requests);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_game, "versions")));
    }

    [Fact]
    public async Task Mcbbs_import_rolls_back_new_instance_when_loader_install_fails()
    {
        string zip = WriteZip(Path.Combine(_root, "in"), "rollback.zip",
            ("mcbbs.packmeta", """
            {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Rollback Pack","version":"1.0","author":"Tester",
             "addons":[{"id":"game","version":"1.20.1"},{"id":"fabric","version":"0.15.11"}],"files":[]}
            """),
            ("overrides/options.txt", "opt"),
            ("overrides/config/x.toml", "a=1"));
        var recorder = new LoaderRecorder { Failure = new InvalidOperationException("加载器下载失败：fabric") };

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => McbbsModpackInstall.InstallAsync(zip, _game, new McbbsInstallOptions { LoaderInstaller = recorder.InstallAsync }));

        Assert.Contains("加载器下载失败：fabric", error.Message);
        Assert.Single(recorder.Requests);
        Assert.Equal("Rollback Pack", recorder.Requests[0].InstanceName);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_game, "versions")));
    }

    [Fact]
    public async Task Mcbbs_import_keeps_existing_instance_when_loader_install_fails()
    {
        string existing = Path.Combine(_game, "versions", "Existing Pack");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "keep.txt"), "keep");

        string zip = WriteZip(Path.Combine(_root, "in"), "existing.zip",
            ("mcbbs.packmeta", """
            {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Ignored Name","version":"1.0","author":"Tester",
             "addons":[{"id":"game","version":"1.20.1"},{"id":"fabric","version":"0.15.11"}],"files":[]}
            """),
            ("overrides/options.txt", "new"));
        var recorder = new LoaderRecorder { Failure = new InvalidOperationException("boom") };

        await Assert.ThrowsAsync<InvalidOperationException>(() => McbbsModpackInstall.InstallAsync(zip, _game, new McbbsInstallOptions
        {
            InstanceName = "Existing Pack",
            LoaderInstaller = recorder.InstallAsync,
        }));

        Assert.Equal("keep", File.ReadAllText(Path.Combine(existing, "keep.txt")));
        Assert.False(File.Exists(Path.Combine(existing, "options.txt")));
        Assert.Equal(new[] { "Existing Pack" }, Directory.GetDirectories(Path.Combine(_game, "versions")).Select(path => Path.GetFileName(path)!).ToArray());
    }

    [Fact]
    public async Task Mcbbs_import_honors_cancellation_without_leaving_staging_directory()
    {
        string zip = WriteZip(Path.Combine(_root, "in"), "cancel.zip",
            ("mcbbs.packmeta", """
            {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Cancel Pack","version":"1.0","author":"Tester",
             "addons":[{"id":"game","version":"1.20.1"}],"files":[]}
            """),
            ("overrides/options.txt", "opt"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => McbbsModpackInstall.InstallAsync(
            zip, _game, new McbbsInstallOptions { InstallLoader = false }, null, cancellation.Token));

        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_game, "versions")));
    }

    [Fact]
    public async Task Mcbbs_import_deduplicates_instance_names()
    {
        string manifest = """
        {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Same Pack","version":"1.0","author":"Tester",
         "addons":[{"id":"game","version":"1.20.1"}],"files":[]}
        """;
        string firstZip = WriteZip(Path.Combine(_root, "in"), "first.zip",
            ("mcbbs.packmeta", manifest),
            ("overrides/options.txt", "first"));
        string secondZip = WriteZip(Path.Combine(_root, "in"), "second.zip",
            ("mcbbs.packmeta", manifest),
            ("overrides/options.txt", "second"));

        ModpackFormatInstallResult first = await McbbsModpackInstall.InstallAsync(firstZip, _game, new McbbsInstallOptions { InstallLoader = false });
        ModpackFormatInstallResult second = await McbbsModpackInstall.InstallAsync(secondZip, _game, new McbbsInstallOptions { InstallLoader = false });
        ModpackFormatInstallResult explicitName = await McbbsModpackInstall.InstallAsync(secondZip, _game, new McbbsInstallOptions
        {
            InstanceName = "My Choice",
            InstallLoader = false,
        });

        Assert.Equal("Same Pack", first.InstanceName);
        Assert.Equal("Same Pack (2)", second.InstanceName);
        Assert.Equal("My Choice", explicitName.InstanceName);
        Assert.Equal("first", File.ReadAllText(Path.Combine(_game, "versions", "Same Pack", "options.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(_game, "versions", "Same Pack (2)", "options.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(_game, "versions", "My Choice", "options.txt")));
    }

    // ───────────────────────────── MultiMC / Prism 导入 ─────────────────────────────

    [Fact]
    public async Task Multimc_import_maps_payload_components_and_java_configuration()
    {
        string instanceCfg = """
        InstanceType=OneSix
        name=Ignored Display Name
        IntendedVersion=1.20.1
        iconKey=myicon
        OverrideMemory=true
        MaxMemAlloc=3072
        MinMemAlloc=1024
        OverrideJavaLocation=true
        JavaPath=C:/Java/jdk17/bin/javaw.exe
        OverrideJavaArgs=true
        JvmArgs=-Xss1M -Dfoo="bar baz" -XX:+UseG1GC
        """;
        string packJson = """
        {"formatVersion":1,"components":[{"uid":"net.minecraft","version":"1.20.1"},{"uid":"net.fabricmc.fabric-loader","version":"0.15.11"}]}
        """;
        string zip = WriteZip(Path.Combine(_root, "in"), "pack-root.zip",
            ("instance.cfg", instanceCfg),
            ("mmc-pack.json", packJson),
            (".minecraft/options.txt", "lang:zh_cn"),
            (".minecraft/config/x.toml", "a=1"),
            (".minecraft/mods/a.jar", "jar-a"),
            ("libraries/net/fabricmc/fabric-loader/0.15.11/fabric-loader-0.15.11.jar", "lib-bytes"),
            ("myicon.png", "png-bytes"),
            ("patches/net.fabricmc.fabric-loader.json", "{}"),
            ("README.md", "ignored root file"));

        var recorder = new LoaderRecorder();
        ModpackFormatInstallResult result = await MultiMcModpackInstall.InstallAsync(zip, _game, new MultiMcInstallOptions
        {
            JavaExecutable = "C:/java/bin/javaw.exe",
            LoaderInstaller = recorder.InstallAsync,
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("multimc", result.DetectedFormat);
        Assert.Equal("pack-root", result.InstanceName);
        Assert.Equal("1.20.1", result.MinecraftVersion);
        Assert.Equal("Fabric", result.LoaderName);
        Assert.Equal("0.15.11", result.LoaderVersion);
        Assert.Equal(5, result.InstalledFiles);
        Assert.Empty(result.Errors);
        Assert.Single(result.Warnings);
        Assert.Contains("patches/", result.Warnings[0]);

        Assert.Single(recorder.Requests);
        ModpackLoaderInstallRequest request = recorder.Requests[0];
        Assert.Equal(Path.GetFullPath(_game), request.GameRoot);
        Assert.Equal("pack-root", request.InstanceName);
        Assert.Equal("1.20.1", request.MinecraftVersion);
        Assert.Equal("Fabric", request.LoaderName);
        Assert.Equal("0.15.11", request.LoaderVersion);
        Assert.Equal("C:/java/bin/javaw.exe", request.JavaExecutable);

        string versionsRoot = Path.Combine(_game, "versions");
        Assert.Equal(new[] { "pack-root" }, Directory.GetDirectories(versionsRoot).Select(path => Path.GetFileName(path)!).ToArray());

        string instance = Path.Combine(versionsRoot, "pack-root");
        Assert.Equal("lang:zh_cn", File.ReadAllText(Path.Combine(instance, "options.txt")));
        Assert.Equal("a=1", File.ReadAllText(Path.Combine(instance, "config", "x.toml")));
        Assert.Equal("jar-a", File.ReadAllText(Path.Combine(instance, "mods", "a.jar")));
        Assert.Equal("lib-bytes", File.ReadAllText(Path.Combine(instance, "libraries", "net", "fabricmc", "fabric-loader", "0.15.11", "fabric-loader-0.15.11.jar")));
        Assert.Equal("png-bytes", File.ReadAllText(Path.Combine(instance, "icon.png")));
        Assert.False(File.Exists(Path.Combine(instance, "instance.cfg")));
        Assert.False(File.Exists(Path.Combine(instance, "mmc-pack.json")));
        Assert.False(File.Exists(Path.Combine(instance, "myicon.png")));
        Assert.False(File.Exists(Path.Combine(instance, "README.md")));
        Assert.False(Directory.Exists(Path.Combine(instance, ".minecraft")));
        Assert.False(Directory.Exists(Path.Combine(instance, "patches")));

        InstanceJavaConfig saved = YamlRead.LoadInstanceJavaConfig(instance);
        Assert.False(saved.AutomaticMemory);
        Assert.Equal(1024, saved.MinMemoryMB);
        Assert.Equal(3072, saved.MaxMemoryMB);
        Assert.Equal("C:/Java/jdk17/bin/javaw.exe", saved.JavaExecutable);
        Assert.Equal(new[] { "-Xss1M", "-Dfoo=bar baz", "-XX:+UseG1GC" }, saved.AdditionalJvmArguments);
        Assert.Empty(saved.AdditionalGameArguments);
    }

    [Fact]
    public async Task Multimc_import_top_level_directory_uses_folder_name_and_intended_version()
    {
        string zip = WriteZip(Path.Combine(_root, "in"), "Nested-Instance.zip",
            ("My Nested Instance/instance.cfg", "InstanceType=OneSix\nname=Display Name\nIntendedVersion=1.12.2\niconKey=default\n"),
            ("My Nested Instance/.minecraft/options.txt", "opt"),
            ("My Nested Instance/.minecraft/mods/a.jar", "jar-a"),
            ("My Nested Instance/libraries/foo/bar.jar", "lib-bytes"),
            ("My Nested Instance/default.png", "icon-bytes"));

        ModpackFormatInstallResult result = await MultiMcModpackInstall.InstallAsync(
            zip, _game, new MultiMcInstallOptions { InstallLoader = false });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("My Nested Instance", result.InstanceName);
        Assert.Equal("1.12.2", result.MinecraftVersion);
        Assert.Equal("Vanilla", result.LoaderName);
        Assert.Equal(string.Empty, result.LoaderVersion);
        Assert.Equal(4, result.InstalledFiles);
        Assert.Single(result.Warnings);
        Assert.Contains("已按选项跳过加载器安装", result.Warnings[0]);

        string instance = Path.Combine(_game, "versions", "My Nested Instance");
        Assert.Equal("opt", File.ReadAllText(Path.Combine(instance, "options.txt")));
        Assert.Equal("jar-a", File.ReadAllText(Path.Combine(instance, "mods", "a.jar")));
        Assert.Equal("lib-bytes", File.ReadAllText(Path.Combine(instance, "libraries", "foo", "bar.jar")));
        Assert.Equal("icon-bytes", File.ReadAllText(Path.Combine(instance, "icon.png")));
        Assert.False(File.Exists(Path.Combine(instance, "instance.cfg")));
        Assert.False(File.Exists(Path.Combine(instance, "Display Name")));
        Assert.False(File.Exists(Path.Combine(instance, "java_config.yaml")));
        Assert.Equal(new[] { "My Nested Instance" }, Directory.GetDirectories(Path.Combine(_game, "versions")).Select(path => Path.GetFileName(path)!).ToArray());
    }

    [Fact]
    public async Task Multimc_import_skips_unknown_components_and_installs_only_first_loader()
    {
        string packJson = """
        {"formatVersion":1,"components":[
          {"uid":"net.minecraft","version":"1.20.1"},
          {"uid":"optifine","version":"HD_U_I6"},
          {"uid":"net.minecraftforge","version":"47.2.0"},
          {"uid":"net.fabricmc.fabric-loader","version":"0.15.11"}
        ]}
        """;
        string zip = WriteZip(Path.Combine(_root, "in"), "multi-loader.zip",
            ("instance.cfg", "InstanceType=OneSix\nIntendedVersion=1.20.1\n"),
            ("mmc-pack.json", packJson),
            (".minecraft/options.txt", "opt"));
        var recorder = new LoaderRecorder();
        ModpackFormatInstallResult result = await MultiMcModpackInstall.InstallAsync(zip, _game, new MultiMcInstallOptions
        {
            LoaderInstaller = recorder.InstallAsync,
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("Forge", result.LoaderName);
        Assert.Equal("47.2.0", result.LoaderVersion);
        Assert.Single(recorder.Requests);
        Assert.Equal("Forge", recorder.Requests[0].LoaderName);
        Assert.Equal(2, result.Warnings.Count);
        Assert.Contains(result.Warnings, warning => warning.Contains("OptiFine") && warning.Contains("已跳过 Mofu 不安装的组件"));
        Assert.Contains(result.Warnings, warning => warning.Contains("仅安装第一个（Forge）") && warning.Contains("net.fabricmc.fabric-loader"));
        Assert.True(File.Exists(Path.Combine(_game, "versions", "multi-loader", "options.txt")));
    }

    [Fact]
    public async Task Multimc_import_deduplicates_instance_names_and_reserves_game_version_name()
    {
        Directory.CreateDirectory(Path.Combine(_game, "versions", "pack"));
        Directory.CreateDirectory(Path.Combine(_game, "versions", "pack (2)"));
        string zip = WriteZip(Path.Combine(_root, "in"), "pack.zip",
            ("instance.cfg", "InstanceType=OneSix\nIntendedVersion=1.20.1\n"),
            (".minecraft/options.txt", "opt"));

        ModpackFormatInstallResult deduped = await MultiMcModpackInstall.InstallAsync(
            zip, _game, new MultiMcInstallOptions { InstallLoader = false });
        ModpackFormatInstallResult explicitName = await MultiMcModpackInstall.InstallAsync(
            zip, _game, new MultiMcInstallOptions { InstanceName = "Custom Name", InstallLoader = false });

        string reservedZip = WriteZip(Path.Combine(_root, "in"), "1.20.1.zip",
            ("instance.cfg", "InstanceType=OneSix\nIntendedVersion=1.20.1\n"),
            (".minecraft/options.txt", "opt"));
        ModpackFormatInstallResult reserved = await MultiMcModpackInstall.InstallAsync(
            reservedZip, _game, new MultiMcInstallOptions { InstallLoader = false });

        Assert.Equal("pack (3)", deduped.InstanceName);
        Assert.Equal("Custom Name", explicitName.InstanceName);
        Assert.Equal("1.20.1 实例", reserved.InstanceName);
        Assert.True(File.Exists(Path.Combine(_game, "versions", "pack (3)", "options.txt")));
        Assert.True(File.Exists(Path.Combine(_game, "versions", "Custom Name", "options.txt")));
        Assert.True(File.Exists(Path.Combine(_game, "versions", "1.20.1 实例", "options.txt")));
        Assert.False(Directory.Exists(Path.Combine(_game, "versions", "1.20.1")));
    }

    [Theory]
    [InlineData("unsafe-entry", "不安全的路径")]
    [InlineData("absolute-entry", "不安全的路径")]
    [InlineData("missing-cfg", "找不到 MultiMC/Prism 实例配置")]
    [InlineData("missing-game-component", "components 缺少 net.minecraft 组件")]
    [InlineData("missing-components-array", "缺少 components 数组")]
    [InlineData("missing-intended-version", "无法确定 Minecraft 版本")]
    public async Task Multimc_import_rejects_invalid_or_unsafe_packages(string scenario, string expectedFragment)
    {
        var entries = new List<(string Path, string Content)>();
        switch (scenario)
        {
            case "unsafe-entry":
                entries.Add(("instance.cfg", "InstanceType=OneSix\nIntendedVersion=1.20.1\n"));
                entries.Add(("../evil.txt", "boom"));
                break;
            case "absolute-entry":
                entries.Add(("instance.cfg", "InstanceType=OneSix\nIntendedVersion=1.20.1\n"));
                entries.Add(("/evil.txt", "boom"));
                break;
            case "missing-cfg":
                entries.Add(("mmc-pack.json", """{"formatVersion":1,"components":[{"uid":"net.minecraft","version":"1.20.1"}]}"""));
                entries.Add((".minecraft/options.txt", "x"));
                break;
            case "missing-game-component":
                entries.Add(("instance.cfg", "InstanceType=OneSix\n"));
                entries.Add(("mmc-pack.json", """{"formatVersion":1,"components":[{"uid":"net.fabricmc.fabric-loader","version":"0.15.11"}]}"""));
                break;
            case "missing-components-array":
                entries.Add(("instance.cfg", "InstanceType=OneSix\n"));
                entries.Add(("mmc-pack.json", """{"formatVersion":1}"""));
                break;
            case "missing-intended-version":
                entries.Add(("instance.cfg", "InstanceType=OneSix\n"));
                entries.Add((".minecraft/options.txt", "x"));
                break;
            default:
                throw new InvalidOperationException("未知场景：" + scenario);
        }

        string zip = WriteZip(Path.Combine(_root, "in"), scenario + ".zip", entries.ToArray());
        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(
            () => MultiMcModpackInstall.InstallAsync(zip, _game, new MultiMcInstallOptions { InstallLoader = false }));

        Assert.Contains(expectedFragment, error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_game, "versions")));
        Assert.Empty(Directory.GetFiles(_root, "evil.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Multimc_import_rolls_back_new_instance_when_loader_install_fails()
    {
        string zip = WriteZip(Path.Combine(_root, "in"), "rollback.zip",
            ("instance.cfg", "InstanceType=OneSix\nIntendedVersion=1.20.1\n"),
            ("mmc-pack.json", """{"formatVersion":1,"components":[{"uid":"net.minecraft","version":"1.20.1"},{"uid":"org.quiltmc.quilt-loader","version":"0.27.1"}]}"""),
            (".minecraft/options.txt", "opt"));
        var recorder = new LoaderRecorder { Failure = new InvalidOperationException("加载器下载失败：quilt") };

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MultiMcModpackInstall.InstallAsync(zip, _game, new MultiMcInstallOptions { LoaderInstaller = recorder.InstallAsync }));

        Assert.Contains("加载器下载失败：quilt", error.Message);
        Assert.Single(recorder.Requests);
        Assert.Equal("Quilt", recorder.Requests[0].LoaderName);
        Assert.Equal("rollback", recorder.Requests[0].InstanceName);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_game, "versions")));
    }

    [Fact]
    public async Task Multimc_import_keeps_existing_instance_when_loader_install_fails()
    {
        string existing = Path.Combine(_game, "versions", "Keep Me");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "keep.txt"), "keep");

        string zip = WriteZip(Path.Combine(_root, "in"), "existing.zip",
            ("instance.cfg", "InstanceType=OneSix\nIntendedVersion=1.20.1\n"),
            ("mmc-pack.json", """{"formatVersion":1,"components":[{"uid":"net.minecraft","version":"1.20.1"},{"uid":"net.minecraftforge","version":"47.2.0"}]}"""),
            (".minecraft/options.txt", "new"));
        var recorder = new LoaderRecorder { Failure = new InvalidOperationException("boom") };

        await Assert.ThrowsAsync<InvalidOperationException>(() => MultiMcModpackInstall.InstallAsync(zip, _game, new MultiMcInstallOptions
        {
            InstanceName = "Keep Me",
            LoaderInstaller = recorder.InstallAsync,
        }));

        Assert.Equal("keep", File.ReadAllText(Path.Combine(existing, "keep.txt")));
        Assert.False(File.Exists(Path.Combine(existing, "options.txt")));
        Assert.Equal(new[] { "Keep Me" }, Directory.GetDirectories(Path.Combine(_game, "versions")).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // ───────────────────────────── 导出与往返 ─────────────────────────────

    [Fact]
    public async Task Mcbbs_export_writes_packmeta_curse_manifest_and_round_trips()
    {
        string content = CreateContent(
            ("mods/a.jar", "jar-a"),
            ("mods/b.jar", "jar-b"),
            ("config/x.toml", "a=1"),
            ("options.txt", "lang:zh_cn"));
        string zipPath = Path.Combine(_root, "out", "export-pack.zip");
        ModpackExportOptions options = ExportOptions("Export Pack", "Fabric", "0.15.11",
            "mods/a.jar", "mods/b.jar", "config", "options.txt");

        McbbsExportResult exported = await McbbsBundleMake.ExportAsync(options, content, zipPath);

        Assert.Equal(zipPath, exported.OutputPath);
        Assert.Equal(4, exported.OverrideFiles);
        Assert.Empty(exported.Warnings);
        Assert.True(File.Exists(zipPath));
        Assert.Equal(
            new[]
            {
                "manifest.json",
                "mcbbs.packmeta",
                "overrides/config/x.toml",
                "overrides/mods/a.jar",
                "overrides/mods/b.jar",
                "overrides/options.txt",
            },
            ReadEntryNames(zipPath));

        using (JsonDocument pack = JsonDocument.Parse(ReadEntryText(zipPath, "mcbbs.packmeta")))
        {
            JsonElement root = pack.RootElement;
            Assert.Equal("minecraftModpack", root.GetProperty("manifestType").GetString());
            Assert.Equal(2, root.GetProperty("manifestVersion").GetInt32());
            Assert.Equal("Export Pack", root.GetProperty("name").GetString());
            Assert.Equal("1.2.3", root.GetProperty("version").GetString());
            Assert.Equal("Tester", root.GetProperty("author").GetString());
            Assert.Equal("demo pack", root.GetProperty("description").GetString());
            Assert.Equal("https://example.invalid/update", root.GetProperty("url").GetString());
            Assert.False(root.GetProperty("forceUpdate").GetBoolean());
            Assert.True(!root.TryGetProperty("fileApi", out JsonElement fileApi) || fileApi.ValueKind == JsonValueKind.Null);
            Assert.Equal(0, root.GetProperty("origin").GetArrayLength());
            Assert.Equal(0, root.GetProperty("libraries").GetArrayLength());
            Assert.True(root.GetProperty("settings").GetProperty("install_mods").GetBoolean());
            Assert.True(root.GetProperty("settings").GetProperty("install_resourcepack").GetBoolean());

            var addons = root.GetProperty("addons").EnumerateArray()
                .ToDictionary(addon => addon.GetProperty("id").GetString()!, addon => addon.GetProperty("version").GetString());
            Assert.Equal(2, addons.Count);
            Assert.Equal("1.20.1", addons["game"]);
            Assert.Equal("0.15.11", addons["fabric"]);

            var files = root.GetProperty("files").EnumerateArray().ToDictionary(
                file => file.GetProperty("path").GetString()!,
                file => file);
            Assert.Equal(4, files.Count);
            foreach ((string path, string hash) in new[]
            {
                ("mods/a.jar", Sha1Hex("jar-a")),
                ("mods/b.jar", Sha1Hex("jar-b")),
                ("config/x.toml", Sha1Hex("a=1")),
                ("options.txt", Sha1Hex("lang:zh_cn")),
            })
            {
                Assert.True(files.ContainsKey(path), "mcbbs.packmeta 缺少文件声明：" + path);
                Assert.Equal("addon", files[path].GetProperty("type").GetString());
                Assert.True(files[path].GetProperty("force").GetBoolean());
                Assert.Equal(hash, files[path].GetProperty("hash").GetString());
            }
            Assert.True(!root.TryGetProperty("launchInfo", out JsonElement launchInfo) ||
                        launchInfo.GetProperty("minMemory").GetInt32() == 0);
        }

        using (JsonDocument curse = JsonDocument.Parse(ReadEntryText(zipPath, "manifest.json")))
        {
            JsonElement root = curse.RootElement;
            Assert.Equal("minecraftModpack", root.GetProperty("manifestType").GetString());
            Assert.Equal(1, root.GetProperty("manifestVersion").GetInt32());
            Assert.Equal("Export Pack", root.GetProperty("name").GetString());
            Assert.Equal("1.2.3", root.GetProperty("version").GetString());
            Assert.Equal("Tester", root.GetProperty("author").GetString());
            Assert.Equal("overrides", root.GetProperty("overrides").GetString());
            Assert.Equal("1.20.1", root.GetProperty("minecraft").GetProperty("version").GetString());
            JsonElement loader = Assert.Single(root.GetProperty("minecraft").GetProperty("modLoaders").EnumerateArray());
            Assert.Equal("fabric-0.15.11", loader.GetProperty("id").GetString());
            Assert.True(loader.GetProperty("primary").GetBoolean());
            Assert.Equal(0, root.GetProperty("files").GetArrayLength());
        }

        // 往返：导出的包能被 Mofu 的 MCBBS 导入器重新读入，覆盖文件与 SHA-1 声明一致。
        string reimportGame = Path.Combine(_root, "reimport");
        ModpackFormatInstallResult imported = await McbbsModpackInstall.InstallAsync(
            zipPath, reimportGame, new McbbsInstallOptions { InstallLoader = false });

        Assert.True(imported.Success, string.Join("; ", imported.Errors));
        Assert.Equal("Export Pack", imported.InstanceName);
        Assert.Equal("1.20.1", imported.MinecraftVersion);
        Assert.Equal("Fabric", imported.LoaderName);
        Assert.Equal("0.15.11", imported.LoaderVersion);
        Assert.Equal(4, imported.InstalledFiles);
        Assert.Equal(0, imported.DownloadedFiles);
        Assert.Equal(0, imported.SkippedFiles);
        Assert.Empty(imported.Errors);
        Assert.Single(imported.Warnings);
        Assert.Contains("已按选项跳过加载器安装", imported.Warnings[0]);

        string instance = Path.Combine(reimportGame, "versions", "Export Pack");
        Assert.Equal("jar-a", File.ReadAllText(Path.Combine(instance, "mods", "a.jar")));
        Assert.Equal("jar-b", File.ReadAllText(Path.Combine(instance, "mods", "b.jar")));
        Assert.Equal("a=1", File.ReadAllText(Path.Combine(instance, "config", "x.toml")));
        Assert.Equal("lang:zh_cn", File.ReadAllText(Path.Combine(instance, "options.txt")));
        Assert.False(File.Exists(Path.Combine(instance, "mcbbs.packmeta")));
        Assert.False(File.Exists(Path.Combine(instance, "manifest.json")));
        Assert.False(File.Exists(Path.Combine(instance, "java_config.yaml")));
    }

    [Theory]
    [InlineData("Fabric", "0.15.11", "fabric-0.15.11", "fabric", "0.15.11")]
    [InlineData("Forge", "47.2.0", "forge-47.2.0", "forge", "47.2.0")]
    [InlineData("NeoForge", "21.1.0", "neoforge-21.1.0", "neoforge", "21.1.0")]
    [InlineData("neoforge", "21.1.0", "neoforge-21.1.0", "neoforge", "21.1.0")]
    [InlineData("Quilt", "0.26.0", null, "quilt", "0.26.0")]
    [InlineData("Vanilla", "", null, null, null)]
    public async Task Mcbbs_export_maps_loader_to_addons_and_curse_manifest(
        string loaderName, string loaderVersion, string? expectedCurseLoaderId, string? expectedPatchId, string? expectedAddonVersion)
    {
        string content = CreateContent(("mods/a.jar", "jar-a"), ("options.txt", "opt"));
        string zipPath = Path.Combine(_root, "out", "loader-" + loaderName + "-" + loaderVersion + ".zip");
        ModpackExportOptions options = ExportOptions("Loader Pack", loaderName, loaderVersion, "mods/a.jar", "options.txt");

        McbbsExportResult exported = await McbbsBundleMake.ExportAsync(options, content, zipPath);

        Assert.Equal(2, exported.OverrideFiles);
        Assert.Empty(exported.Warnings);

        using JsonDocument pack = JsonDocument.Parse(ReadEntryText(zipPath, "mcbbs.packmeta"));
        var addons = pack.RootElement.GetProperty("addons").EnumerateArray()
            .ToDictionary(addon => addon.GetProperty("id").GetString()!, addon => addon.GetProperty("version").GetString()!);
        Assert.Equal("1.20.1", addons["game"]);
        if (expectedPatchId is null)
        {
            Assert.Single(addons);
        }
        else
        {
            Assert.Equal(2, addons.Count);
            Assert.Equal(expectedAddonVersion, addons[expectedPatchId]);
        }

        using JsonDocument curse = JsonDocument.Parse(ReadEntryText(zipPath, "manifest.json"));
        var modLoaders = curse.RootElement.GetProperty("minecraft").GetProperty("modLoaders").EnumerateArray().ToList();
        if (expectedCurseLoaderId is null)
        {
            Assert.Empty(modLoaders);
        }
        else
        {
            JsonElement loader = Assert.Single(modLoaders);
            Assert.Equal(expectedCurseLoaderId, loader.GetProperty("id").GetString());
            Assert.True(loader.GetProperty("primary").GetBoolean());
        }
    }

    [Fact]
    public async Task Mcbbs_export_rejects_unsupported_loader_and_empty_selection()
    {
        string content = CreateContent(("mods/a.jar", "jar-a"));
        string zipPath = Path.Combine(_root, "out", "rejected.zip");
        ModpackExportOptions unsupported = ExportOptions("Bad Loader", "OptiFine", "HD_U_I6", "mods/a.jar");

        InvalidOperationException loaderError = await Assert.ThrowsAsync<InvalidOperationException>(
            () => McbbsBundleMake.ExportAsync(unsupported, content, zipPath));
        Assert.Contains("MCBBS 整合包暂不支持加载器：OptiFine", loaderError.Message);
        Assert.False(File.Exists(zipPath));

        ModpackExportOptions duplicate = ExportOptions("Nothing", "Fabric", "0.15.11", "mods/not-there.jar");
        InvalidOperationException emptyError = await Assert.ThrowsAsync<InvalidOperationException>(
            () => McbbsBundleMake.ExportAsync(duplicate, content, zipPath));
        Assert.Contains("没有勾选任何要打包的内容", emptyError.Message);
        Assert.False(File.Exists(zipPath));
        string outDir = Path.Combine(_root, "out");
        Assert.True(!Directory.Exists(outDir) || Directory.GetFiles(outDir).Length == 0);
    }

    [Theory]
    [InlineData("Fabric", "0.16.10", "net.fabricmc.fabric-loader")]
    [InlineData("Quilt", "0.27.1", "org.quiltmc.quilt-loader")]
    [InlineData("Forge", "47.3.0", "net.minecraftforge")]
    [InlineData("NeoForge", "21.1.9", "net.neoforged")]
    public async Task Prism_export_uses_multimc_compatible_loader_uids(string loaderName, string loaderVersion, string expectedUid)
    {
        string content = CreateContent(("mods/a.jar", "jar-a"), ("options.txt", "opt"));
        string zipPath = Path.Combine(_root, "out", "prism-" + loaderName + ".zip");
        ModpackExportOptions options = ExportOptions("Prism Pack", loaderName, loaderVersion, "mods/a.jar", "options.txt");

        PrismExportResult exported = await PrismBundleMake.ExportAsync(options, content, zipPath);

        Assert.Equal(2, exported.OverrideFiles);
        Assert.Empty(exported.Warnings);
        Assert.Equal(
            new[] { ".minecraft/mods/a.jar", ".minecraft/options.txt", "instance.cfg", "mmc-pack.json" },
            ReadEntryNames(zipPath));
        using JsonDocument pack = JsonDocument.Parse(ReadEntryText(zipPath, "mmc-pack.json"));
        var components = pack.RootElement.GetProperty("components").EnumerateArray()
            .ToDictionary(component => component.GetProperty("uid").GetString()!, component => component.GetProperty("version").GetString()!);
        Assert.Equal("1.20.1", components["net.minecraft"]);
        Assert.Equal(loaderVersion, components[expectedUid]);
        Assert.Equal(2, components.Count);
        Assert.Contains("name=Prism Pack", ReadEntryText(zipPath, "instance.cfg"));
    }

    [Fact]
    public async Task Prism_export_reimports_through_multimc_installer()
    {
        string content = CreateContent(
            ("mods/a.jar", "jar-a"),
            ("mods/b.jar.disabled", "disabled"),
            ("config/x.toml", "a=1"),
            ("options.txt", "opt"));
        string zipPath = Path.Combine(_root, "out", "prism-roundtrip.zip");
        ModpackExportOptions options = ExportOptions("Round Trip", "NeoForge", "21.1.9",
            "mods/a.jar", "mods/b.jar.disabled", "config", "options.txt");
        options.MinecraftVersion = "1.21.1";

        PrismExportResult exported = await PrismBundleMake.ExportAsync(options, content, zipPath);
        Assert.Equal(4, exported.OverrideFiles);
        Assert.Empty(exported.Warnings);

        string game = Path.Combine(_root, "reimport-multimc");
        ModpackFormatInstallResult imported = await MultiMcModpackInstall.InstallAsync(
            zipPath, game, new MultiMcInstallOptions { InstallLoader = false });

        Assert.True(imported.Success, string.Join("; ", imported.Errors));
        Assert.Equal("multimc", imported.DetectedFormat);
        Assert.Equal("prism-roundtrip", imported.InstanceName);
        Assert.Equal("1.21.1", imported.MinecraftVersion);
        Assert.Equal("NeoForge", imported.LoaderName);
        Assert.Equal("21.1.9", imported.LoaderVersion);
        Assert.Equal(4, imported.InstalledFiles);
        Assert.Empty(imported.Errors);
        Assert.Single(imported.Warnings);
        Assert.Contains("已按选项跳过加载器安装", imported.Warnings[0]);

        string instance = Path.Combine(game, "versions", "prism-roundtrip");
        Assert.Equal("jar-a", File.ReadAllText(Path.Combine(instance, "mods", "a.jar")));
        Assert.Equal("disabled", File.ReadAllText(Path.Combine(instance, "mods", "b.jar.disabled")));
        Assert.Equal("a=1", File.ReadAllText(Path.Combine(instance, "config", "x.toml")));
        Assert.Equal("opt", File.ReadAllText(Path.Combine(instance, "options.txt")));
        Assert.False(File.Exists(Path.Combine(instance, "instance.cfg")));
        Assert.False(File.Exists(Path.Combine(instance, "mmc-pack.json")));
        Assert.False(Directory.Exists(Path.Combine(instance, ".minecraft")));
        Assert.False(File.Exists(Path.Combine(instance, "java_config.yaml")));
        Assert.Equal(new[] { "prism-roundtrip" }, Directory.GetDirectories(Path.Combine(game, "versions")).Select(path => Path.GetFileName(path)!).ToArray());
    }

    // ───────────────────────────── 名称映射 ─────────────────────────────

    [Theory]
    [InlineData(null, "Vanilla")]
    [InlineData("", "Vanilla")]
    [InlineData("vanilla", "Vanilla")]
    [InlineData("minecraft", "Vanilla")]
    [InlineData("fabric", "Fabric")]
    [InlineData("Fabric", "Fabric")]
    [InlineData("fabric-loader", "Fabric")]
    [InlineData("net.fabricmc.fabric-loader", "Fabric")]
    [InlineData("quilt", "Quilt")]
    [InlineData("org.quiltmc.quilt-loader", "Quilt")]
    [InlineData("forge", "Forge")]
    [InlineData("net.minecraftforge", "Forge")]
    [InlineData("net.minecraftforge.forge", "Forge")]
    [InlineData("neoForge", "NeoForge")]
    [InlineData("neo-forge", "NeoForge")]
    [InlineData("net.neoforged", "NeoForge")]
    [InlineData("net.neoforged.neoforge", "NeoForge")]
    [InlineData("OptiFine", "OptiFine")]
    public void Loader_name_normalization_maps_known_identifiers(string? input, string expected)
    {
        Assert.Equal(expected, ModpackLoaderInstall.NormalizeName(input));
    }

    [Theory]
    [InlineData("net.minecraftforge", "Forge")]
    [InlineData("net.minecraftforge.forge", "Forge")]
    [InlineData("net.neoforged", "NeoForge")]
    [InlineData("net.neoforged.neoforge", "NeoForge")]
    [InlineData("net.fabricmc.fabric-loader", "Fabric")]
    [InlineData("org.quiltmc.quilt-loader", "Quilt")]
    [InlineData("net.minecraft", null)]
    [InlineData("optifine", null)]
    [InlineData("com.mumfrey.liteloader", null)]
    [InlineData("", null)]
    public void Multimc_loader_uid_maps_to_known_loader_or_null(string uid, string? expected)
    {
        Assert.Equal(expected, MultiMcModpackInstall.LoaderNameFromUid(uid));
    }

    // ───────────────────────────── 测试辅助 ─────────────────────────────

    private sealed class LoaderRecorder
    {
        public List<ModpackLoaderInstallRequest> Requests { get; } = [];

        public Exception? Failure { get; set; }

        public Task<string> InstallAsync(ModpackLoaderInstallRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Failure is not null) return Task.FromException<string>(Failure);
            return Task.FromResult(request.InstanceName);
        }
    }

    private string CreateContent(params (string Path, string Content)[] files)
    {
        string root = Path.Combine(_root, "content-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        foreach ((string relative, string content) in files)
        {
            string target = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            string? directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(target, content);
        }
        return root;
    }

    private static ModpackExportOptions ExportOptions(
        string packName, string loaderName = "Fabric", string loaderVersion = "0.15.11", params string[] included) => new()
    {
        PackName = packName,
        PackVersion = "1.2.3",
        Author = "Tester",
        UpdateLink = "https://example.invalid/update",
        Description = "demo pack",
        MinecraftVersion = "1.20.1",
        LoaderName = loaderName,
        LoaderVersion = loaderVersion,
        IncludedPaths = included.ToList(),
    };

    private static string Sha1Hex(string content) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(content)));

    private static string WriteZip(string directory, string fileName, params (string Path, string Content)[] entries)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, fileName);
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create, leaveOpen: false);
        foreach ((string entryPath, string content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(entryPath);
            using StreamWriter writer = new(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
        return path;
    }

    private static string[] ReadEntryNames(string zipPath)
    {
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        return archive.Entries.Select(entry => entry.FullName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
    }

    private static string ReadEntryText(string zipPath, string entryName)
    {
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        ZipArchiveEntry entry = archive.GetEntry(entryName)
            ?? throw new InvalidOperationException("压缩包里缺少条目：" + entryName);
        using StreamReader reader = new(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
