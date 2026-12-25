using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Download;
using MofuCore.Download.Atomic;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Modrinth;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 整合包事务化安装测试：验证 Modrinth / CurseForge 安装器只在全部成功后才把暂存内容提交到实例目录，
/// 下载失败或提交中途失败时恢复被覆盖的旧文件、删除本次新增内容与暂存/备份/锁文件，且不触碰无关文件。
/// 全部走本地 zip 与桩 HttpClient，不依赖真实网络。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class ModpackAtomicityTests : IDisposable
{
    private const string ApiRoot = "https://api.curseforge.test/v1";
    private const string ApiKey = "test-api-key";
    private const string FileHost = "https://93.184.216.34/files/";
    private const string TransactionPrefix = ".mofu-install-";

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "modpack-atomic-" + Guid.NewGuid().ToString("N"));

    private readonly StubHandler _handler = new();
    private readonly HttpClient _http;

    public ModpackAtomicityTests()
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

    // ---- Modrinth ----

    [Fact]
    public async Task Modrinth_install_commits_over_existing_instance_and_preserves_unrelated_files()
    {
        byte[] oldConfig = Encoding.UTF8.GetBytes("option=old");
        byte[] newConfig = Encoding.UTF8.GetBytes("option=new");
        byte[] nested = Encoding.UTF8.GetBytes("nested override");
        byte[] dependency = Encoding.UTF8.GetBytes("validated mod payload");
        byte[] world = Encoding.UTF8.GetBytes("existing world");
        byte[] options = Encoding.UTF8.GetBytes("lang:zh_cn");

        string gameDirectory = Path.Combine(_root, "game");
        WriteFile(gameDirectory, "config/a.cfg", oldConfig);
        WriteFile(gameDirectory, "saves/world.dat", world);
        WriteFile(gameDirectory, "options.txt", options);

        ConfigureFileHost(new Dictionary<string, byte[]> { ["dep-mod.jar"] = dependency });
        string package = CreateModrinthPackage(
            [new ModrinthStubFile("mods/dep-mod.jar", "dep-mod.jar", dependency)],
            new Dictionary<string, byte[]>
            {
                ["config/a.cfg"] = newConfig,
                ["config/sub/b.txt"] = nested,
            });

        ModpackInstallResult result = await ModrinthBundleInstall.InstallAsync(
            package, gameDirectory, new ModpackInstallOptions { InstallLoader = false, MaximumRetries = 0 });

        Assert.Empty(result.Errors);
        Assert.Equal(2, result.InstalledFiles);
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal(0, result.ReusedFiles);
        Assert.Equal(newConfig, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "config", "a.cfg")));
        Assert.Equal(nested, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "config", "sub", "b.txt")));
        Assert.Equal(dependency, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "mods", "dep-mod.jar")));
        Assert.Equal(world, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "saves", "world.dat")));
        Assert.Equal(options, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "options.txt")));
        AssertNoTransactionResidue();
        AssertNoTemporaryDownloadFiles(gameDirectory);
        Assert.False(Directory.Exists(Path.Combine(gameDirectory, ".mofu-locks")));
    }

    [Fact]
    public async Task Modrinth_reuses_valid_existing_dependency_without_touching_it()
    {
        byte[] dependency = Encoding.UTF8.GetBytes("already installed mod payload");
        byte[] newConfig = Encoding.UTF8.GetBytes("option=new");
        byte[] oldConfig = Encoding.UTF8.GetBytes("option=old");
        byte[] world = Encoding.UTF8.GetBytes("existing world");

        string gameDirectory = Path.Combine(_root, "game");
        WriteFile(gameDirectory, "mods/dep-mod.jar", dependency);
        WriteFile(gameDirectory, "config/a.cfg", oldConfig);
        WriteFile(gameDirectory, "saves/world.dat", world);

        ConfigureFileHost(new Dictionary<string, byte[]> { ["dep-mod.jar"] = dependency });
        string package = CreateModrinthPackage(
            [new ModrinthStubFile("mods/dep-mod.jar", "dep-mod.jar", dependency)],
            new Dictionary<string, byte[]> { ["config/a.cfg"] = newConfig });

        ModpackInstallResult result = await ModrinthBundleInstall.InstallAsync(
            package, gameDirectory, new ModpackInstallOptions { InstallLoader = false, MaximumRetries = 0 });

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.ReusedFiles);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.Equal(1, result.InstalledFiles);
        Assert.DoesNotContain(_handler.Requests, request => request.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal));
        Assert.Equal(dependency, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "mods", "dep-mod.jar")));
        Assert.Equal(newConfig, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "config", "a.cfg")));
        Assert.Equal(world, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "saves", "world.dat")));
        AssertNoTransactionResidue();
    }

    [Fact]
    public async Task Modrinth_download_failure_rolls_back_and_leaves_existing_instance_untouched()
    {
        byte[] expected = Encoding.UTF8.GetBytes("expected payload 1234");
        byte[] tampered = Encoding.UTF8.GetBytes("tampered payload 9999");
        Assert.Equal(expected.Length, tampered.Length);

        byte[] oldConfig = Encoding.UTF8.GetBytes("option=old");
        byte[] world = Encoding.UTF8.GetBytes("existing world");

        string gameDirectory = Path.Combine(_root, "game");
        WriteFile(gameDirectory, "config/a.cfg", oldConfig);
        WriteFile(gameDirectory, "saves/world.dat", world);

        ConfigureFileHost(new Dictionary<string, byte[]> { ["broken.jar"] = tampered });
        string package = CreateModrinthPackage(
            [new ModrinthStubFile("mods/broken.jar", "broken.jar", expected)],
            new Dictionary<string, byte[]>
            {
                ["config/a.cfg"] = Encoding.UTF8.GetBytes("option=new"),
                ["config/brand-new.cfg"] = Encoding.UTF8.GetBytes("brand new"),
            });

        ModpackInstallResult result = await ModrinthBundleInstall.InstallAsync(
            package, gameDirectory, new ModpackInstallOptions { InstallLoader = false, MaximumRetries = 0 });

        Assert.NotEmpty(result.Errors);
        Assert.Contains(result.Errors, error => error.Contains("broken.jar", StringComparison.Ordinal));
        Assert.Equal(0, result.DownloadedFiles);
        Assert.Equal(oldConfig, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "config", "a.cfg")));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "config", "brand-new.cfg")));
        Assert.Equal(world, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "saves", "world.dat")));
        Assert.False(Directory.Exists(Path.Combine(gameDirectory, "mods")));
        AssertNoTransactionResidue();
        AssertNoTemporaryDownloadFiles(gameDirectory);
    }

    [Fact]
    public async Task Modrinth_commit_failure_restores_overwritten_files_and_removes_new_ones()
    {
        byte[] oldA = Encoding.UTF8.GetBytes("a=old");
        byte[] oldWorld = Encoding.UTF8.GetBytes("existing world");
        string gameDirectory = Path.Combine(_root, "game");
        WriteFile(gameDirectory, "config/a.cfg", oldA);
        WriteFile(gameDirectory, "saves/world.dat", oldWorld);

        ConfigureFileHost(new Dictionary<string, byte[]>());
        string package = CreateModrinthPackage(
            [],
            new Dictionary<string, byte[]>
            {
                ["config/a.cfg"] = Encoding.UTF8.GetBytes("a=new"),
                ["config/b.cfg"] = Encoding.UTF8.GetBytes("b=new"),
                ["newdir/c.txt"] = Encoding.UTF8.GetBytes("c=new"),
            });

        var options = new ModpackInstallOptions { InstallLoader = false, MaximumRetries = 0 };
        options.BeforeCommitFileForTests = target =>
        {
            if (target.EndsWith(Path.Combine("config", "b.cfg"), StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("注入提交失败");
            }
        };

        IOException error = await Assert.ThrowsAsync<IOException>(() =>
            ModrinthBundleInstall.InstallAsync(package, gameDirectory, options));

        Assert.Contains("注入提交失败", error.Message);
        // 第一个被覆盖的旧文件已提交，回滚后必须恢复原内容；未提交的新文件/新目录不得残留。
        Assert.Equal(oldA, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "config", "a.cfg")));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "config", "b.cfg")));
        Assert.False(Directory.Exists(Path.Combine(gameDirectory, "newdir")));
        Assert.Equal(oldWorld, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "saves", "world.dat")));
        AssertNoTransactionResidue();
        AssertNoTemporaryDownloadFiles(gameDirectory);
    }

    [Fact]
    public async Task Modrinth_commit_failure_on_new_instance_leaves_no_game_directory_or_residue()
    {
        string gameDirectory = Path.Combine(_root, "fresh-game");
        ConfigureFileHost(new Dictionary<string, byte[]>());
        string package = CreateModrinthPackage(
            [],
            new Dictionary<string, byte[]> { ["config/first.cfg"] = Encoding.UTF8.GetBytes("first") });

        var options = new ModpackInstallOptions { InstallLoader = false, MaximumRetries = 0 };
        options.BeforeCommitFileForTests = _ => throw new IOException("注入首个文件提交失败");

        await Assert.ThrowsAsync<IOException>(() =>
            ModrinthBundleInstall.InstallAsync(package, gameDirectory, options));

        Assert.False(Directory.Exists(gameDirectory));
        AssertNoTransactionResidue();
    }

    [Fact]
    public async Task Modrinth_failure_removes_caller_precreated_empty_instance_directory()
    {
        byte[] expected = Encoding.UTF8.GetBytes("expected payload 1234");
        byte[] tampered = [.. expected];
        tampered[0] ^= 0x5A;

        // 真实调用方在安装前会先建好空的实例目录；失败的安装不应把它留成空壳。
        string gameDirectory = Path.Combine(_root, "precreated-game");
        Directory.CreateDirectory(gameDirectory);

        ConfigureFileHost(new Dictionary<string, byte[]> { ["empty-dir.jar"] = tampered });
        string package = CreateModrinthPackage(
            [new ModrinthStubFile("mods/empty-dir.jar", "empty-dir.jar", expected)],
            new Dictionary<string, byte[]> { ["config/new.cfg"] = Encoding.UTF8.GetBytes("new") });

        ModpackInstallResult result = await ModrinthBundleInstall.InstallAsync(
            package, gameDirectory, new ModpackInstallOptions { InstallLoader = false, MaximumRetries = 0 });

        Assert.NotEmpty(result.Errors);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.False(Directory.Exists(gameDirectory));
        AssertNoTransactionResidue();
    }

    // ---- CurseForge ----

    [Fact]
    public async Task CurseForge_install_commits_mods_and_overrides_over_existing_instance()
    {
        byte[] mod = Encoding.UTF8.GetBytes("curseforge mod payload");
        byte[] oldConfig = Encoding.UTF8.GetBytes("option=old");
        byte[] newConfig = Encoding.UTF8.GetBytes("option=new");
        byte[] nested = Encoding.UTF8.GetBytes("nested override");
        byte[] world = Encoding.UTF8.GetBytes("existing world");

        string gameDirectory = Path.Combine(_root, "game");
        WriteFile(gameDirectory, "config/a.cfg", oldConfig);
        WriteFile(gameDirectory, "saves/world.dat", world);

        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", mod) };
        ConfigureCurseForgeApi(files);
        string package = CreateCurseForgePackage(files, new Dictionary<string, byte[]>
        {
            ["config/a.cfg"] = newConfig,
            ["config/sub/b.txt"] = nested,
        });

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            package, gameDirectory, ApiKey, _http, ApiRoot, new ModpackInstallOptions { InstallLoader = false });

        Assert.Empty(result.Errors);
        Assert.Equal(2, result.InstalledFiles);
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal(0, result.ReusedFiles);
        Assert.Equal(newConfig, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "config", "a.cfg")));
        Assert.Equal(nested, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "config", "sub", "b.txt")));
        Assert.Equal(mod, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "mods", "example-mod.jar")));
        Assert.Equal(world, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "saves", "world.dat")));
        AssertNoTransactionResidue();
        AssertNoTemporaryDownloadFiles(gameDirectory);
    }

    [Fact]
    public async Task CurseForge_reuses_valid_existing_mod_while_committing_overrides()
    {
        byte[] mod = Encoding.UTF8.GetBytes("already installed mod payload");
        byte[] newConfig = Encoding.UTF8.GetBytes("option=new");
        byte[] world = Encoding.UTF8.GetBytes("existing world");

        string gameDirectory = Path.Combine(_root, "game");
        WriteFile(gameDirectory, "mods/example-mod.jar", mod);
        WriteFile(gameDirectory, "config/a.cfg", Encoding.UTF8.GetBytes("option=old"));
        WriteFile(gameDirectory, "saves/world.dat", world);

        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", mod) };
        ConfigureCurseForgeApi(files);
        string package = CreateCurseForgePackage(files, new Dictionary<string, byte[]> { ["config/a.cfg"] = newConfig });

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            package, gameDirectory, ApiKey, _http, ApiRoot, new ModpackInstallOptions { InstallLoader = false });

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.ReusedFiles);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.Equal(1, result.InstalledFiles);
        Assert.DoesNotContain(_handler.Requests, request => request.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal));
        Assert.Equal(mod, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "mods", "example-mod.jar")));
        Assert.Equal(newConfig, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "config", "a.cfg")));
        Assert.Equal(world, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "saves", "world.dat")));
        AssertNoTransactionResidue();
    }

    [Fact]
    public async Task CurseForge_download_failure_with_overrides_rolls_back_everything()
    {
        byte[] expected = Encoding.UTF8.GetBytes("expected mod payload");
        byte[] tampered = Encoding.UTF8.GetBytes("tampered mod payload");
        Assert.Equal(expected.Length, tampered.Length);

        byte[] oldConfig = Encoding.UTF8.GetBytes("option=old");
        byte[] world = Encoding.UTF8.GetBytes("existing world");

        string gameDirectory = Path.Combine(_root, "game");
        WriteFile(gameDirectory, "config/a.cfg", oldConfig);
        WriteFile(gameDirectory, "saves/world.dat", world);

        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", expected) };
        ConfigureCurseForgeApi(files, servedOverride: tampered);
        string package = CreateCurseForgePackage(files, new Dictionary<string, byte[]>
        {
            ["config/a.cfg"] = Encoding.UTF8.GetBytes("option=new"),
            ["config/brand-new.cfg"] = Encoding.UTF8.GetBytes("brand new"),
        });

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            package, gameDirectory, ApiKey, _http, ApiRoot, new ModpackInstallOptions { InstallLoader = false });

        string error = Assert.Single(result.Errors);
        Assert.Contains("100 / 文件 1001", error);
        Assert.Contains("下载失败", error);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.Equal(0, result.ReusedFiles);
        // overrides 已解压到暂存区，但下载失败后整次安装回滚：旧文件保持原内容，新文件不得出现。
        Assert.Equal(oldConfig, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "config", "a.cfg")));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "config", "brand-new.cfg")));
        Assert.Equal(world, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "saves", "world.dat")));
        Assert.False(Directory.Exists(Path.Combine(gameDirectory, "mods")));
        AssertNoTransactionResidue();
        AssertNoTemporaryDownloadFiles(gameDirectory);
    }

    [Fact]
    public async Task CurseForge_commit_failure_restores_overwritten_files_and_removes_new_ones()
    {
        byte[] mod = Encoding.UTF8.GetBytes("curseforge mod payload");
        byte[] oldA = Encoding.UTF8.GetBytes("a=old");
        byte[] oldWorld = Encoding.UTF8.GetBytes("existing world");

        string gameDirectory = Path.Combine(_root, "game");
        WriteFile(gameDirectory, "config/a.cfg", oldA);
        WriteFile(gameDirectory, "saves/world.dat", oldWorld);

        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", mod) };
        ConfigureCurseForgeApi(files);
        string package = CreateCurseForgePackage(files, new Dictionary<string, byte[]>
        {
            ["config/a.cfg"] = Encoding.UTF8.GetBytes("a=new"),
            ["config/b.cfg"] = Encoding.UTF8.GetBytes("b=new"),
            ["newdir/c.txt"] = Encoding.UTF8.GetBytes("c=new"),
        });

        var options = new ModpackInstallOptions { InstallLoader = false };
        options.BeforeCommitFileForTests = target =>
        {
            if (target.EndsWith(Path.Combine("config", "b.cfg"), StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("注入提交失败");
            }
        };

        IOException error = await Assert.ThrowsAsync<IOException>(() =>
            CurseForgeBundleInstall.InstallForTestsAsync(package, gameDirectory, ApiKey, _http, ApiRoot, options));

        Assert.Contains("注入提交失败", error.Message);
        Assert.Equal(oldA, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "config", "a.cfg")));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "config", "b.cfg")));
        Assert.False(Directory.Exists(Path.Combine(gameDirectory, "newdir")));
        Assert.False(Directory.Exists(Path.Combine(gameDirectory, "mods")));
        Assert.Equal(oldWorld, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "saves", "world.dat")));
        AssertNoTransactionResidue();
        AssertNoTemporaryDownloadFiles(gameDirectory);
    }

    [Fact]
    public async Task CurseForge_commit_failure_on_new_instance_leaves_no_game_directory_or_residue()
    {
        byte[] mod = Encoding.UTF8.GetBytes("curseforge mod payload");
        string gameDirectory = Path.Combine(_root, "fresh-game");
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", mod) };
        ConfigureCurseForgeApi(files);
        string package = CreateCurseForgePackage(files, new Dictionary<string, byte[]>
        {
            ["config/first.cfg"] = Encoding.UTF8.GetBytes("first"),
        });

        var options = new ModpackInstallOptions { InstallLoader = false };
        options.BeforeCommitFileForTests = _ => throw new IOException("注入首个文件提交失败");

        await Assert.ThrowsAsync<IOException>(() =>
            CurseForgeBundleInstall.InstallForTestsAsync(package, gameDirectory, ApiKey, _http, ApiRoot, options));

        Assert.False(Directory.Exists(gameDirectory));
        AssertNoTransactionResidue();
    }

    // ---- 原子事务辅助 ----

    [Fact]
    public void Transaction_resolves_staging_paths_within_staging_directory_only()
    {
        string gameDirectory = Path.Combine(_root, "path-game");
        AtomicInstallTransaction transaction = AtomicInstallTransaction.Begin(gameDirectory);
        try
        {
            Assert.Throws<InvalidOperationException>(() => transaction.ResolveStagingPath("../escape.txt"));
            Assert.Throws<InvalidOperationException>(() => transaction.ResolveStagingPath("nested/../../escape.txt"));
            Assert.Throws<InvalidOperationException>(() => transaction.ResolveStagingPath(Path.Combine(_root, "absolute.txt")));
            Assert.Throws<ArgumentException>(() => transaction.ResolveStagingPath("   "));

            string staged = transaction.ResolveStagingPath("nested/ok.txt");
            Assert.StartsWith(transaction.StagingDirectory, staged, StringComparison.OrdinalIgnoreCase);
            Assert.True(Directory.Exists(transaction.StagingDirectory));
            Assert.False(Directory.Exists(gameDirectory));
        }
        finally
        {
            transaction.Dispose();
        }

        AssertNoTransactionResidue();
    }

    [Fact]
    public async Task Transaction_serializes_concurrent_installs_to_same_target()
    {
        string gameDirectory = Path.Combine(_root, "locked-game");
        AtomicInstallTransaction first = await AtomicInstallTransaction.BeginAsync(gameDirectory);
        AtomicInstallTransaction acquired;
        try
        {
            Task<AtomicInstallTransaction> second = AtomicInstallTransaction.BeginAsync(gameDirectory);
            await Task.Delay(150);
            Assert.False(second.IsCompleted);

            first.Dispose();
            acquired = await second.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            first.Dispose();
        }

        try
        {
            Assert.Equal(gameDirectory, acquired.TargetDirectory);
            Assert.False(Directory.Exists(gameDirectory));
            // 第二个事务持锁期间，另一个尝试仍应被阻塞（证明信号量在第一个事务释放后才被获取）。
            Task<AtomicInstallTransaction> third = AtomicInstallTransaction.BeginAsync(gameDirectory);
            await Task.Delay(150);
            Assert.False(third.IsCompleted);
            acquired.Dispose();
            AtomicInstallTransaction thirdAcquired = await third.WaitAsync(TimeSpan.FromSeconds(10));
            thirdAcquired.Dispose();
        }
        finally
        {
            acquired.Dispose();
        }

        AssertNoTransactionResidue();
    }

    [Fact]
    public void Transaction_rollback_removes_preexisting_empty_target()
    {
        string gameDirectory = Path.Combine(_root, "empty-target");
        Directory.CreateDirectory(gameDirectory);
        AtomicInstallTransaction transaction = AtomicInstallTransaction.Begin(gameDirectory);
        try
        {
            string staged = transaction.ResolveStagingPath("config/new.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            File.WriteAllText(staged, "new");
            transaction.Rollback();
        }
        finally
        {
            transaction.Dispose();
        }

        Assert.False(Directory.Exists(gameDirectory));
        AssertNoTransactionResidue();
    }

    [Fact]
    public void Transaction_rollback_keeps_preexisting_nonempty_target()
    {
        byte[] keep = Encoding.UTF8.GetBytes("keep me");
        string gameDirectory = Path.Combine(_root, "nonempty-target");
        WriteFile(gameDirectory, "keep.txt", keep);
        AtomicInstallTransaction transaction = AtomicInstallTransaction.Begin(gameDirectory);
        try
        {
            File.WriteAllText(transaction.ResolveStagingPath("new.txt"), "new");
            transaction.Rollback();
        }
        finally
        {
            transaction.Dispose();
        }

        Assert.True(Directory.Exists(gameDirectory));
        Assert.Equal(keep, File.ReadAllBytes(Path.Combine(gameDirectory, "keep.txt")));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "new.txt")));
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
            if (name.StartsWith("files/", StringComparison.Ordinal))
            {
                name = name["files/".Length..];
            }

            return served.TryGetValue(name, out byte[]? content)
                ? Bytes(content)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        };
    }

    private void ConfigureCurseForgeApi(IReadOnlyList<CurseForgeStubFile> files, byte[]? servedOverride = null)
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
                return Bytes(servedOverride ?? served.Content);
            }

            string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            // /v1/mods/{modId}/files/{fileId}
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

            // /v1/mods/{modId}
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
            name = "Atomic Test Pack",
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
            name = "Atomic Test Pack",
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

    private void AssertNoTransactionResidue()
    {
        string[] residue = Directory.EnumerateFileSystemEntries(_root)
            .Select(Path.GetFileName)
            .Where(name => name is not null && name.StartsWith(TransactionPrefix, StringComparison.OrdinalIgnoreCase))
            .ToArray()!;
        Assert.Empty(residue);
    }

    private static void AssertNoTemporaryDownloadFiles(string gameDirectory)
    {
        string[] residue = Directory.EnumerateFiles(gameDirectory, "*", SearchOption.AllDirectories)
            .Where(path =>
            {
                string name = Path.GetFileName(path);
                return name.Contains(".mofu-download-", StringComparison.OrdinalIgnoreCase)
                    || name.Contains(".tmp-", StringComparison.OrdinalIgnoreCase)
                    || name.Contains(".part", StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();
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
