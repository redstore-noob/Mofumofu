using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MofuCore.Download;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Mcbbs;
using MofuCore.Download.ModpackFormats;
using MofuCore.Download.Modrinth;
using MofuCore.Download.MultiMc;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 第二轮下载/整合包深审回归测试：
/// 1) overrides/ 中的同名文件必须覆盖清单声明的下载文件（CurseForge 与 Modrinth）；
/// 2) MCBBS / MultiMC 导入合并进已有实例必须是事务性的，中途失败不得留下半覆盖状态；
/// 3) MCBBS 清单声明了自定义 libraries 时必须显式告警（不再静默丢弃）。
/// 全部离线：本地 zip + 桩 HttpClient。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class Round2ModpackTests : IDisposable
{
    private const string ApiRoot = "https://api.curseforge.test/v1";
    private const string ApiKey = "test-api-key";
    private const string FileHost = "https://93.184.216.34/files/";

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "round2-modpack-" + Guid.NewGuid().ToString("N"));

    private readonly StubHandler _handler = new();
    private readonly HttpClient _http;

    public Round2ModpackTests()
    {
        Directory.CreateDirectory(_root);
        _http = new HttpClient(_handler);
        FastDownloader.SetHttpForTests(_http);
    }

    public void Dispose()
    {
        FastDownloader.SetHttpForTests(null);
        _http.Dispose();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    // ---- 1a. CurseForge：overrides 里的同名模组必须胜过清单下载 ----

    [Fact]
    public async Task CurseForge_install_keeps_same_name_override_instead_of_downloading_over_it()
    {
        byte[] remote = Encoding.UTF8.GetBytes("remote mod payload 1234");
        byte[] overrideContent = Encoding.UTF8.GetBytes("pack override payload 0000");
        Assert.NotEqual(remote, overrideContent);

        string gameDirectory = Path.Combine(_root, "cf-game");
        WriteFile(gameDirectory, "options.txt", Encoding.UTF8.GetBytes("keep"));

        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", remote) };
        ConfigureCurseForgeApi(files);
        string package = CreateCurseForgePackage(files, new Dictionary<string, byte[]>
        {
            ["mods/example-mod.jar"] = overrideContent,
        });

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            package, gameDirectory, ApiKey, _http, ApiRoot, new ModpackInstallOptions { InstallLoader = false });

        Assert.Empty(result.Errors);
        Assert.Equal(0, result.DownloadedFiles);
        // 整合包自带同名 overrides 文件时不应再向文件主机发起下载：否则会把作者提供的覆盖内容换回远端版本。
        Assert.DoesNotContain(_handler.Requests, request => request.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal));
        Assert.Equal(overrideContent, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "mods", "example-mod.jar")));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(gameDirectory, "options.txt")));
        Assert.Contains(result.Warnings, warning => warning.Contains("overrides", StringComparison.OrdinalIgnoreCase) && warning.Contains("example-mod.jar", StringComparison.Ordinal));
    }

    // ---- 1b. Modrinth：清单路径非规范写法（./）时，overrides 同名文件同样必须胜出 ----

    [Fact]
    public async Task Modrinth_install_keeps_same_name_override_when_declared_path_is_not_canonical()
    {
        byte[] remote = Encoding.UTF8.GetBytes("remote dependency payload");
        byte[] overrideContent = Encoding.UTF8.GetBytes("pack override dependency payload");

        string gameDirectory = Path.Combine(_root, "mr-game");
        Directory.CreateDirectory(gameDirectory);

        ConfigureFileHost(new Dictionary<string, byte[]> { ["dep-mod.jar"] = remote });
        string package = CreateModrinthPackage(
            [new ModrinthStubFile("mods/./dep-mod.jar", "dep-mod.jar", remote)],
            new Dictionary<string, byte[]> { ["mods/dep-mod.jar"] = overrideContent });

        ModpackInstallResult result = await ModrinthBundleInstall.InstallAsync(
            package, gameDirectory, new ModpackInstallOptions { InstallLoader = false, MaximumRetries = 0 });

        Assert.Empty(result.Errors);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.DoesNotContain(_handler.Requests, request => request.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal));
        Assert.Equal(overrideContent, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "mods", "dep-mod.jar")));
    }

    // ---- 2a. MCBBS：合并到已有实例中途失败时，已覆盖的旧文件必须恢复、新文件不得残留 ----

    [Fact]
    public async Task Mcbbs_import_into_existing_instance_rolls_back_partial_merge_on_conflict()
    {
        string existing = Path.Combine(_root, "mcbbs-game", "versions", "Existing");
        WriteFile(existing, "options.txt", Encoding.UTF8.GetBytes("old-options"));
        WriteFile(existing, "mods/zzz-blocked.jar/keep.txt", Encoding.UTF8.GetBytes("keep"));
        string keepMarker = File.ReadAllText(Path.Combine(existing, "mods", "zzz-blocked.jar", "keep.txt"));

        string zip = WriteZip(Path.Combine(_root, "in"), "mcbbs-atomic.zip",
            ("mcbbs.packmeta", """
            {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Atomic Pack","version":"1.0","author":"T",
             "addons":[{"id":"game","version":"1.20.1"}],"files":[]}
            """),
            ("overrides/options.txt", "new-options"),
            ("overrides/mods/aaa-ok.jar", "new-mod"),
            ("overrides/mods/zzz-blocked.jar", "file-cannot-replace-directory"));

        Exception? error = await Record.ExceptionAsync(() => McbbsModpackInstall.InstallAsync(zip, Path.Combine(_root, "mcbbs-game"), new McbbsInstallOptions
        {
            InstanceName = "Existing",
            InstallLoader = false,
        }));

        Assert.NotNull(error);
        Assert.Equal("old-options", File.ReadAllText(Path.Combine(existing, "options.txt")));
        Assert.False(File.Exists(Path.Combine(existing, "mods", "aaa-ok.jar")));
        Assert.True(Directory.Exists(Path.Combine(existing, "mods", "zzz-blocked.jar")));
        Assert.Equal(keepMarker, File.ReadAllText(Path.Combine(existing, "mods", "zzz-blocked.jar", "keep.txt")));
        string[] versionEntries = Directory.GetFileSystemEntries(Path.Combine(_root, "mcbbs-game", "versions"))
            .Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal).ToArray()!;
        Assert.Equal(new[] { "Existing" }, versionEntries);
    }

    // ---- 2b. MultiMC/Prism：同一事务语义 ----

    [Fact]
    public async Task Multimc_import_into_existing_instance_rolls_back_partial_merge_on_conflict()
    {
        string existing = Path.Combine(_root, "mm-game", "versions", "Existing");
        WriteFile(existing, "options.txt", Encoding.UTF8.GetBytes("old-options"));
        WriteFile(existing, "mods/zzz-blocked.jar/keep.txt", Encoding.UTF8.GetBytes("keep"));

        string zip = WriteZip(Path.Combine(_root, "in"), "mmc-atomic.zip",
            ("instance.cfg", "InstanceType=OneSix\nIntendedVersion=1.20.1\n"),
            (".minecraft/options.txt", "new-options"),
            (".minecraft/mods/aaa-ok.jar", "new-mod"),
            (".minecraft/mods/zzz-blocked.jar", "file-cannot-replace-directory"));

        Exception? error = await Record.ExceptionAsync(() => MultiMcModpackInstall.InstallAsync(zip, Path.Combine(_root, "mm-game"), new MultiMcInstallOptions
        {
            InstanceName = "Existing",
            InstallLoader = false,
        }));

        Assert.NotNull(error);
        Assert.Equal("old-options", File.ReadAllText(Path.Combine(existing, "options.txt")));
        Assert.False(File.Exists(Path.Combine(existing, "mods", "aaa-ok.jar")));
        Assert.True(Directory.Exists(Path.Combine(existing, "mods", "zzz-blocked.jar")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(existing, "mods", "zzz-blocked.jar", "keep.txt")));
        string[] versionEntries = Directory.GetFileSystemEntries(Path.Combine(_root, "mm-game", "versions"))
            .Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal).ToArray()!;
        Assert.Equal(new[] { "Existing" }, versionEntries);
    }

    // ---- 3. MCBBS：清单声明的自定义 libraries 不能静默丢弃 ----

    [Fact]
    public async Task Mcbbs_import_warns_about_custom_libraries_that_are_not_installed()
    {
        string zip = WriteZip(Path.Combine(_root, "in"), "mcbbs-libraries.zip",
            ("mcbbs.packmeta", """
            {"manifestType":"minecraftModpack","manifestVersion":2,"name":"Lib Pack","version":"1.0","author":"T",
             "addons":[{"id":"game","version":"1.20.1"}],
             "libraries":["com.example:custom-lib:1.0","com.example:another:2.0"],
             "files":[]}
            """),
            ("overrides/options.txt", "opt"));

        ModpackFormatInstallResult result = await McbbsModpackInstall.InstallAsync(
            zip, Path.Combine(_root, "lib-game"), new McbbsInstallOptions { InstallLoader = false });

        Assert.Empty(result.Errors);
        Assert.Contains(result.Warnings, warning =>
            warning.Contains("libraries", StringComparison.OrdinalIgnoreCase)
            && warning.Contains("com.example:custom-lib:1.0", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Contains("com.example:another:2.0", StringComparison.Ordinal));
    }

    // ---- helpers ----

    private sealed record ModrinthStubFile(string Path, string FileName, byte[] Content)
    {
        public string DownloadUrl => FileHost + FileName;
    }

    private sealed record CurseForgeStubFile(int ModId, int FileId, int? ClassId, string FileName, byte[] Content)
    {
        public string DownloadUrl => FileHost + FileName;
    }

    private void ConfigureFileHost(Dictionary<string, byte[]> served)
    {
        _handler.Responder = request =>
        {
            Uri uri = request.RequestUri!;
            if (!uri.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            string name = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
            if (name.StartsWith("files/", StringComparison.Ordinal))
            {
                name = name["files/".Length..];
            }

            return served.TryGetValue(name, out byte[]? content)
                ? Bytes(content)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        };
    }

    private void ConfigureCurseForgeApi(IReadOnlyList<CurseForgeStubFile> files)
    {
        Dictionary<int, CurseForgeStubFile> byMod = files.ToDictionary(file => file.ModId);
        Dictionary<(int ModId, int FileId), CurseForgeStubFile> byFile = files.ToDictionary(file => (file.ModId, file.FileId));

        _handler.Responder = request =>
        {
            Uri uri = request.RequestUri!;
            if (uri.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal))
            {
                string name = uri.AbsolutePath.TrimStart('/');
                CurseForgeStubFile? served = files.FirstOrDefault(file =>
                    string.Equals("files/" + file.FileName, name, StringComparison.Ordinal));
                if (served is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                return Bytes(served.Content);
            }

            string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 5 && segments[1] == "mods" && segments[3] == "files" &&
                int.TryParse(segments[2], out int modId) && int.TryParse(segments[4], out int fileId) &&
                byFile.TryGetValue((modId, fileId), out CurseForgeStubFile? file))
            {
                return Json(HttpStatusCode.OK, new
                {
                    data = new
                    {
                        id = file.FileId,
                        modId = file.ModId,
                        fileName = file.FileName,
                        fileLength = file.Content.Length,
                        downloadUrl = file.DownloadUrl,
                        hashes = new[]
                        {
                            new { value = Sha1(file.Content), algo = 1 },
                            new { value = Sha512(file.Content), algo = 2 },
                        },
                    },
                });
            }

            if (segments.Length == 3 && segments[1] == "mods" && int.TryParse(segments[2], out int modId2) &&
                byMod.TryGetValue(modId2, out CurseForgeStubFile? mod))
            {
                if (mod.ClassId is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                return Json(HttpStatusCode.OK, new { data = new { id = mod.ModId, classId = mod.ClassId.Value } });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
    }

    private string CreateModrinthPackage(
        IReadOnlyList<ModrinthStubFile> files,
        IReadOnlyDictionary<string, byte[]> overrides)
    {
        string packagesDirectory = Path.Combine(_root, "packages");
        Directory.CreateDirectory(packagesDirectory);
        string packagePath = Path.Combine(packagesDirectory, Guid.NewGuid().ToString("N") + ".mrpack");

        var index = new
        {
            formatVersion = 1,
            game = "minecraft",
            name = "Round2 Test Pack",
            version = "1.0.0",
            files = files.Select(file => new
            {
                path = file.Path,
                hashes = new Dictionary<string, string>
                {
                    ["sha1"] = Sha1(file.Content),
                    ["sha512"] = Sha512(file.Content),
                },
                downloads = new[] { file.DownloadUrl },
                fileSize = file.Content.Length,
            }).ToArray(),
            dependencies = new Dictionary<string, string> { ["minecraft"] = "1.21.1" },
        };

        using FileStream stream = new(packagePath, FileMode.Create, FileAccess.Write);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        WriteEntry(archive, "modrinth.index.json", JsonSerializer.SerializeToUtf8Bytes(index));
        foreach ((string path, byte[] content) in overrides)
        {
            WriteEntry(archive, "overrides/" + path, content);
        }

        return packagePath;
    }

    private string CreateCurseForgePackage(
        IReadOnlyList<CurseForgeStubFile> files,
        IReadOnlyDictionary<string, byte[]>? overrides = null)
    {
        string packagesDirectory = Path.Combine(_root, "packages");
        Directory.CreateDirectory(packagesDirectory);
        string packagePath = Path.Combine(packagesDirectory, Guid.NewGuid().ToString("N") + ".zip");

        var manifest = new
        {
            manifestType = "minecraftModpack",
            manifestVersion = 1,
            name = "Round2 Test Pack",
            version = "1.0.0",
            author = "tests",
            files = files.Select(file => new { projectID = file.ModId, fileID = file.FileId, required = true }).ToArray(),
            overrides = "overrides",
        };

        using FileStream stream = new(packagePath, FileMode.Create, FileAccess.Write);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        WriteEntry(archive, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest));
        if (overrides is not null)
        {
            foreach ((string path, byte[] content) in overrides)
            {
                WriteEntry(archive, "overrides/" + path, content);
            }
        }

        return packagePath;
    }

    private static void WriteFile(string root, string relative, byte[] content)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        File.WriteAllBytes(path, content);
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        using Stream entryStream = entry.Open();
        entryStream.Write(content);
    }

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

    private static string Sha1(byte[] content) => Convert.ToHexStringLower(SHA1.HashData(content));

    private static string Sha512(byte[] content) => Convert.ToHexStringLower(SHA512.HashData(content));

    private static HttpResponseMessage Json(HttpStatusCode status, object payload) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Bytes(byte[] payload) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(payload),
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly object _gate = new();

        public Func<HttpRequestMessage, HttpResponseMessage>? Responder { get; set; }

        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Requests.Add(request.RequestUri!);
            }

            return Task.FromResult(Responder?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
