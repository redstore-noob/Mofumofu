using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Download;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Modrinth;
using MofuCore.Download.ModpackFormats;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 整合包安装的“自包含实例”契约：传入真正的游戏根目录 + InstanceId 时，overrides、依赖下载、
/// 加载器版本 JSON/JAR 都必须落在 versions/&lt;InstanceId&gt; 内，游戏根目录不出现散落的 mods/config，
/// 也不会再出现实例目录里嵌套 versions/ 的错误布局；提交失败时整体回滚。
/// 加载器安装通过 ModpackInstallOptions.LoaderInstaller 注入假实现，全流程不产生真实网络。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class ModpackInstanceRootTests : IDisposable
{
    private const string ApiRoot = "https://api.curseforge.test/v1";
    private const string ApiKey = "test-api-key";
    private const string FileHost = "https://93.184.216.34/files/";

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "modpack-instance-root-" + Guid.NewGuid().ToString("N"));

    private readonly StubHandler _handler = new();
    private readonly HttpClient _http;

    public ModpackInstanceRootTests()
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

    private sealed record LoaderCall(
        string GameRoot, string InstanceName, string LoaderName, string LoaderVersion, string MinecraftVersion);

    /// <summary>模拟真实 ModLoaderInstaller 的扁平化产物：在暂存根的 versions/&lt;InstanceName&gt; 写出版本 JSON 与 JAR。</summary>
    private static ModpackLoaderInstallHandler FakeLoader(List<LoaderCall> calls) => (request, _) =>
    {
        calls.Add(new LoaderCall(
            request.GameRoot, request.InstanceName, request.LoaderName, request.LoaderVersion, request.MinecraftVersion));
        string directory = Path.Combine(request.GameRoot, "versions", request.InstanceName);
        Directory.CreateDirectory(directory);
        string mainClass = request.LoaderName switch
        {
            "Fabric" => "net.fabricmc.loader.impl.launch.knot.KnotClient",
            "Quilt" => "org.quiltmc.loader.impl.launch.knot.KnotClient",
            "Forge" or "NeoForge" => "cpw.mods.bootstraplauncher.BootstrapLauncher",
            _ => "net.minecraft.client.main.Main",
        };
        var profile = new Dictionary<string, object?>
        {
            ["id"] = request.InstanceName,
            ["type"] = "release",
            ["mainClass"] = mainClass,
        };
        if (!string.Equals(request.LoaderName, "Vanilla", StringComparison.OrdinalIgnoreCase))
        {
            profile["clientVersion"] = request.MinecraftVersion;
            string? library = request.LoaderName switch
            {
                "Fabric" => "net.fabricmc:fabric-loader:" + request.LoaderVersion,
                "Quilt" => "org.quiltmc:quilt-loader:" + request.LoaderVersion,
                "Forge" => "net.minecraftforge:forge:" + request.MinecraftVersion + "-" + request.LoaderVersion,
                "NeoForge" => "net.neoforged:neoforge:" + request.LoaderVersion,
                _ => null,
            };
            if (library is not null)
            {
                profile["libraries"] = new[] { new { name = library } };
            }
        }
        File.WriteAllText(Path.Combine(directory, request.InstanceName + ".json"), JsonSerializer.Serialize(profile));
        File.WriteAllBytes(Path.Combine(directory, request.InstanceName + ".jar"), Encoding.UTF8.GetBytes("jar:" + request.InstanceName));
        return Task.FromResult(request.InstanceName);
    };

    [Fact]
    public async Task Modrinth_instance_id_places_overrides_downloads_and_loader_under_versions_instance()
    {
        byte[] dep = Encoding.UTF8.GetBytes("dependency-jar");
        string gameRoot = Path.Combine(_root, "mr-game");
        WriteFile(gameRoot, "keep.txt", Encoding.UTF8.GetBytes("keep"));
        ConfigureFileHost(new Dictionary<string, byte[]> { ["dep-mod.jar"] = dep });
        string package = CreateModrinthPackage(
            dependencies: new Dictionary<string, string> { ["minecraft"] = "1.21.4", ["fabric-loader"] = "0.16.10" },
            files: [new ModrinthStubFile("mods/dep.jar", "dep-mod.jar", dep)],
            overrides: new Dictionary<string, byte[]>
            {
                ["mods/override.jar"] = Encoding.UTF8.GetBytes("override-jar"),
                ["config/a.cfg"] = Encoding.UTF8.GetBytes("a=1"),
                ["options.txt"] = Encoding.UTF8.GetBytes("lang:zh_cn"),
            });
        var calls = new List<LoaderCall>();
        var options = new ModpackInstallOptions
        {
            InstallLoader = true,
            MaximumRetries = 0,
            InstanceId = "My Pack",
            LoaderInstaller = FakeLoader(calls),
        };

        ModpackInstallResult result = await ModrinthBundleInstall.InstallAsync(package, gameRoot, options);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("My Pack", result.InstalledLoaderVersionId);
        LoaderCall call = Assert.Single(calls);
        Assert.Equal("My Pack", call.InstanceName);
        Assert.Equal("Fabric", call.LoaderName);
        Assert.Equal("0.16.10", call.LoaderVersion);
        Assert.Equal("1.21.4", call.MinecraftVersion);
        Assert.NotEqual(Path.GetFullPath(gameRoot), Path.GetFullPath(call.GameRoot));
        Assert.False(Path.GetFullPath(call.GameRoot).StartsWith(Path.GetFullPath(gameRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.False(Directory.Exists(call.GameRoot));

        string instance = Path.Combine(gameRoot, "versions", "My Pack");
        Assert.True(File.Exists(Path.Combine(instance, "My Pack.json")));
        Assert.True(File.Exists(Path.Combine(instance, "My Pack.jar")));
        Assert.Equal(dep, await File.ReadAllBytesAsync(Path.Combine(instance, "mods", "dep.jar")));
        Assert.Equal("override-jar", await File.ReadAllTextAsync(Path.Combine(instance, "mods", "override.jar")));
        Assert.Equal("a=1", await File.ReadAllTextAsync(Path.Combine(instance, "config", "a.cfg")));
        Assert.Equal("lang:zh_cn", await File.ReadAllTextAsync(Path.Combine(instance, "options.txt")));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(gameRoot, "keep.txt")));

        // 旧错误布局：overrides 落在游戏根、加载器/版本 JSON 嵌套在实例目录的 versions/ 下。
        Assert.False(Directory.Exists(Path.Combine(gameRoot, "mods")));
        Assert.False(Directory.Exists(Path.Combine(gameRoot, "config")));
        Assert.False(File.Exists(Path.Combine(gameRoot, "options.txt")));
        Assert.False(Directory.Exists(Path.Combine(instance, "versions")));
        AssertNoTransactionResidue();
    }

    [Fact]
    public async Task Modrinth_instance_id_rolls_back_new_instance_and_preserves_existing_on_commit_failure()
    {
        string gameRoot = Path.Combine(_root, "mr-rollback-game");
        WriteFile(gameRoot, "versions/Existing/Existing.json", Encoding.UTF8.GetBytes("{\"id\":\"Existing\"}"));
        WriteFile(gameRoot, "versions/Existing/mods/keep.jar", Encoding.UTF8.GetBytes("keep-jar"));
        ConfigureFileHost(new Dictionary<string, byte[]>());
        string package = CreateModrinthPackage(
            dependencies: new Dictionary<string, string> { ["minecraft"] = "1.21.4", ["fabric-loader"] = "0.16.10" },
            files: [],
            overrides: new Dictionary<string, byte[]>
            {
                ["config/a.cfg"] = Encoding.UTF8.GetBytes("a=1"),
                ["config/b.cfg"] = Encoding.UTF8.GetBytes("b=2"),
            });
        var calls = new List<LoaderCall>();
        var options = new ModpackInstallOptions
        {
            InstallLoader = true,
            MaximumRetries = 0,
            InstanceId = "Broken Pack",
            LoaderInstaller = FakeLoader(calls),
        };
        options.BeforeCommitFileForTests = target =>
        {
            if (target.EndsWith(Path.Combine("config", "b.cfg"), StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("注入提交失败");
            }
        };

        IOException error = await Assert.ThrowsAsync<IOException>(() =>
            ModrinthBundleInstall.InstallAsync(package, gameRoot, options));

        Assert.Contains("注入提交失败", error.Message);
        Assert.Single(calls);
        // 新实例（含加载器产物）整个回滚，已有实例与无关文件保持原样。
        Assert.False(Directory.Exists(Path.Combine(gameRoot, "versions", "Broken Pack")));
        Assert.Equal("keep-jar", await File.ReadAllTextAsync(Path.Combine(gameRoot, "versions", "Existing", "mods", "keep.jar")));
        Assert.Equal("{\"id\":\"Existing\"}", await File.ReadAllTextAsync(Path.Combine(gameRoot, "versions", "Existing", "Existing.json")));
        AssertNoTransactionResidue();
    }

    [Fact]
    public async Task Modrinth_instance_id_vanilla_pack_still_installs_self_contained_version_profile()
    {
        string gameRoot = Path.Combine(_root, "mr-vanilla-game");
        ConfigureFileHost(new Dictionary<string, byte[]>());
        string package = CreateModrinthPackage(
            dependencies: new Dictionary<string, string> { ["minecraft"] = "1.21.4" },
            files: [],
            overrides: new Dictionary<string, byte[]> { ["config/a.cfg"] = Encoding.UTF8.GetBytes("a=1") });
        var calls = new List<LoaderCall>();
        var options = new ModpackInstallOptions
        {
            InstallLoader = true,
            MaximumRetries = 0,
            InstanceId = "Vanilla Pack",
            LoaderInstaller = FakeLoader(calls),
        };

        ModpackInstallResult result = await ModrinthBundleInstall.InstallAsync(package, gameRoot, options);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        LoaderCall call = Assert.Single(calls);
        Assert.Equal("Vanilla", call.LoaderName);
        Assert.Equal("Vanilla Pack", call.InstanceName);
        Assert.True(File.Exists(Path.Combine(gameRoot, "versions", "Vanilla Pack", "Vanilla Pack.json")));
        Assert.True(File.Exists(Path.Combine(gameRoot, "versions", "Vanilla Pack", "config", "a.cfg")));
        Assert.False(Directory.Exists(Path.Combine(gameRoot, "config")));
        Assert.False(Directory.Exists(Path.Combine(gameRoot, "versions", "Vanilla Pack", "versions")));
    }

    [Fact]
    public async Task Modrinth_instance_id_rejects_path_traversal_before_touching_disk()
    {
        string gameRoot = Path.Combine(_root, "mr-escape-game");
        ConfigureFileHost(new Dictionary<string, byte[]>());
        string package = CreateModrinthPackage(
            dependencies: new Dictionary<string, string> { ["minecraft"] = "1.21.4" },
            files: [],
            overrides: new Dictionary<string, byte[]> { ["config/a.cfg"] = Encoding.UTF8.GetBytes("a=1") });
        var options = new ModpackInstallOptions
        {
            InstallLoader = false,
            InstanceId = "../escape",
        };

        await Assert.ThrowsAnyAsync<Exception>(() => ModrinthBundleInstall.InstallAsync(package, gameRoot, options));
        Assert.False(Directory.Exists(gameRoot));
        Assert.False(Directory.Exists(Path.Combine(_root, "escape")));
    }

    [Fact]
    public async Task CurseForge_instance_id_places_overrides_downloads_manifest_and_loader_under_versions_instance()
    {
        byte[] mod = Encoding.UTF8.GetBytes("cf-mod-jar");
        string gameRoot = Path.Combine(_root, "cf-game");
        WriteFile(gameRoot, "keep.txt", Encoding.UTF8.GetBytes("keep"));
        ConfigureCurseForgeApi(
            files: [new CurseForgeStubFile(100, 1001, 6, "dep-mod.jar", mod)],
            served: new Dictionary<string, byte[]> { ["dep-mod.jar"] = mod });
        string package = CreateCurseForgePackage(
            mcVersion: "1.21.4",
            loaderId: "fabric-0.16.10",
            files: [(100, 1001)],
            overrides: new Dictionary<string, byte[]>
            {
                ["mods/override.jar"] = Encoding.UTF8.GetBytes("override-jar"),
                ["config/a.cfg"] = Encoding.UTF8.GetBytes("a=1"),
            });
        var calls = new List<LoaderCall>();
        var options = new ModpackInstallOptions
        {
            InstallLoader = true,
            InstanceId = "CF Pack",
            LoaderInstaller = FakeLoader(calls),
        };

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            package, gameRoot, ApiKey, _http, ApiRoot, options);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal("CF Pack", result.InstalledLoaderVersionId);
        LoaderCall call = Assert.Single(calls);
        Assert.Equal("CF Pack", call.InstanceName);
        Assert.Equal("Fabric", call.LoaderName);
        Assert.Equal("0.16.10", call.LoaderVersion);
        Assert.NotEqual(Path.GetFullPath(gameRoot), Path.GetFullPath(call.GameRoot));

        string instance = Path.Combine(gameRoot, "versions", "CF Pack");
        Assert.True(File.Exists(Path.Combine(instance, "CF Pack.json")));
        Assert.Equal(mod, await File.ReadAllBytesAsync(Path.Combine(instance, "mods", "dep-mod.jar")));
        Assert.Equal("override-jar", await File.ReadAllTextAsync(Path.Combine(instance, "mods", "override.jar")));
        Assert.Equal("a=1", await File.ReadAllTextAsync(Path.Combine(instance, "config", "a.cfg")));
        // 完成后的 manifest.json 随实例写回实例根目录（暂存后提交），游戏根目录不再出现散落文件。
        Assert.True(File.Exists(Path.Combine(instance, "manifest.json")));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(gameRoot, "keep.txt")));
        Assert.False(Directory.Exists(Path.Combine(gameRoot, "mods")));
        Assert.False(Directory.Exists(Path.Combine(gameRoot, "config")));
        Assert.False(File.Exists(Path.Combine(gameRoot, "manifest.json")));
        Assert.False(Directory.Exists(Path.Combine(instance, "versions")));
        AssertNoTransactionResidue();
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
            if (name.StartsWith("files/", StringComparison.Ordinal)) name = name["files/".Length..];
            return served.TryGetValue(name, out byte[]? content)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        };
    }

    private void ConfigureCurseForgeApi(IReadOnlyList<CurseForgeStubFile> files, Dictionary<string, byte[]> served)
    {
        Dictionary<int, CurseForgeStubFile> byMod = files.ToDictionary(file => file.ModId);
        Dictionary<(int ModId, int FileId), CurseForgeStubFile> byFile = files.ToDictionary(file => (file.ModId, file.FileId));
        _handler.Responder = request =>
        {
            Uri uri = request.RequestUri!;
            if (uri.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal))
            {
                string name = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
                if (name.StartsWith("files/", StringComparison.Ordinal)) name = name["files/".Length..];
                return served.TryGetValue(name, out byte[]? content)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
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
                byMod.TryGetValue(modId2, out CurseForgeStubFile? mod) && mod.ClassId is not null)
            {
                return Json(HttpStatusCode.OK, new { data = new { id = mod.ModId, classId = mod.ClassId!.Value } });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
    }

    private string CreateModrinthPackage(
        IReadOnlyDictionary<string, string> dependencies,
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
            name = "Instance Root Test Pack",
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
            dependencies,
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
        string mcVersion,
        string? loaderId,
        IReadOnlyList<(int ModId, int FileId)> files,
        Dictionary<string, byte[]> overrides)
    {
        string packagesDirectory = Path.Combine(_root, "packages");
        Directory.CreateDirectory(packagesDirectory);
        string packagePath = Path.Combine(packagesDirectory, Guid.NewGuid().ToString("N") + ".zip");
        var manifest = new Dictionary<string, object?>
        {
            ["manifestType"] = "minecraftModpack",
            ["manifestVersion"] = 1,
            ["name"] = "Instance Root Test Pack",
            ["version"] = "1.0.0",
            ["author"] = "tests",
            ["files"] = files.Select(file => new { projectID = file.ModId, fileID = file.FileId, required = true }).ToArray(),
            ["overrides"] = "overrides",
            ["minecraft"] = new Dictionary<string, object?>
            {
                ["version"] = mcVersion,
                ["modLoaders"] = loaderId is null
                    ? Array.Empty<object>()
                    : new object[] { new Dictionary<string, object?> { ["id"] = loaderId, ["primary"] = true } },
            },
        };
        using FileStream stream = new(packagePath, FileMode.Create, FileAccess.Write);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        WriteEntry(archive, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest));
        foreach ((string path, byte[] content) in overrides)
        {
            WriteEntry(archive, "overrides/" + path, content);
        }
        return packagePath;
    }

    private void AssertNoTransactionResidue()
    {
        string[] residue = Directory.EnumerateFileSystemEntries(_root)
            .Select(Path.GetFileName)
            .Where(name => name is not null && name.StartsWith(".mofu-install-", StringComparison.OrdinalIgnoreCase))
            .ToArray()!;
        Assert.Empty(residue);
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

    private static string Sha1(byte[] content) => Convert.ToHexStringLower(SHA1.HashData(content));
    private static string Sha512(byte[] content) => Convert.ToHexStringLower(SHA512.HashData(content));

    private static HttpResponseMessage Json(HttpStatusCode status, object payload) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? Responder { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = Responder?.Invoke(request)
                ?? new HttpResponseMessage(HttpStatusCode.NotFound);
            return Task.FromResult(response);
        }
    }
}
