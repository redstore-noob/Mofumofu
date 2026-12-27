using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Download.Cache;
using MofuCore.Download.Minecraft;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Forge / NeoForge / Cleanroom 安装器加固回归：
/// 官方侧车哈希校验 + ZIP/install_profile 结构校验 + 暂存安装（安装器只写暂存区，校验通过才并入真实目录，失败回滚）。
/// 安装器进程与 Java 定位通过 internal 测试钩子替换，HTTP 走可注入的 HttpMessageHandler，不联网、不启动真实 Java。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class LoaderInstallTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "loader-install-" + Guid.NewGuid().ToString("N"));
    private readonly DownloadSource _previousActive = DownloadSourceProvider.Active;
    private readonly DownloadSource? _previousFallback = DownloadSourceProvider.Fallback;
    private readonly string _previousMetadataDir = DownloadSettings.MetadataCacheDirectory;
    private readonly bool _previousCasEnabled = DownloadSettings.ContentAddressedCacheEnabled;
    private readonly HttpClient _client;
    private Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public LoaderInstallTests()
    {
        Directory.CreateDirectory(_root);
        _responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        _client = new HttpClient(new DelegateHandler(request => _responder(request)));
        DownloadSettings.MetadataCacheDirectory = string.Empty;
        DownloadSettings.ContentAddressedCacheEnabled = false;
        DownloadSourceProvider.SetHttpForTests(_client);
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(null);
    }

    public void Dispose()
    {
        ModLoaderInstaller.JavaResolverForTests = null;
        ModLoaderInstaller.ProcessRunnerForTests = null;
        DownloadSourceProvider.SetHttpForTests(null);
        DownloadSourceProvider.SetActive(_previousActive);
        DownloadSourceProvider.SetFallback(_previousFallback);
        DownloadSettings.MetadataCacheDirectory = _previousMetadataDir;
        DownloadSettings.ContentAddressedCacheEnabled = _previousCasEnabled;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Installer_package_validation_accepts_genuine_profiles_and_rejects_bad_packages()
    {
        ModLoaderVersionInfo forge = ModLoaderInstaller.CreateVersion(ModLoaderKind.Forge, "1.20.1", "47.2.0");
        byte[] modern = BuildZip(
            ("install_profile.json", """{"spec":1,"minecraft":"1.20.1","version":"47.2.0","json":"/version.json"}"""),
            ("version.json", """{"id":"1.20.1-forge-47.2.0","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[{"name":"net.minecraftforge:forge:1.20.1-47.2.0"}]}"""));
        InstallerPackageValidator.ValidateInstallerPackage(modern, forge);

        // 旧版 Forge 1.12.2：install + versionInfo + filePath，没有 json 引用。
        ModLoaderVersionInfo oldForge = ModLoaderInstaller.CreateVersion(ModLoaderKind.Forge, "1.12.2", "14.23.5.2860");
        byte[] legacy = BuildZip(
            ("install_profile.json", """{"install":{"minecraft":"1.12.2","version":"14.23.5.2860","filePath":"forge-1.12.2-14.23.5.2860-universal.jar"},"versionInfo":{"id":"1.12.2-forge-14.23.5.2860","mainClass":"net.minecraft.launchwrapper.Launch","libraries":[]}}"""),
            ("forge-1.12.2-14.23.5.2860-universal.jar", "not-a-real-jar"));
        InstallerPackageValidator.ValidateInstallerPackage(legacy, oldForge);

        // CRC 篡改：改动 version.json 数据区的一个字节，必须被 ZIP 条目 CRC 校验发现。
        byte[] tampered = [.. modern];
        int index = IndexOf(tampered, Encoding.UTF8.GetBytes("BootstrapLauncher"));
        Assert.True(index > 0);
        tampered[index] ^= 0x01;
        InvalidOperationException crc = Assert.Throws<InvalidOperationException>(
            () => InstallerPackageValidator.ValidateInstallerPackage(tampered, forge));
        Assert.Contains("Forge 安装器 JAR 校验失败", crc.Message, StringComparison.Ordinal);
        Assert.Contains("CRC32 不匹配", crc.Message, StringComparison.Ordinal);

        // 安装器声明的加载器版本与目标不一致。
        InvalidOperationException mismatch = Assert.Throws<InvalidOperationException>(
            () => InstallerPackageValidator.ValidateInstallerPackage(modern, ModLoaderInstaller.CreateVersion(ModLoaderKind.Forge, "1.20.1", "47.3.0")));
        Assert.Contains("安装器与目标版本不匹配", mismatch.Message, StringComparison.Ordinal);
        Assert.Contains("47.2.0", mismatch.Message, StringComparison.Ordinal);

        // 缺少 install_profile.json。
        byte[] noProfile = BuildZip(("version.json", """{"id":"x","mainClass":"a","libraries":[]}"""));
        InvalidOperationException missing = Assert.Throws<InvalidOperationException>(
            () => InstallerPackageValidator.ValidateInstallerPackage(noProfile, forge));
        Assert.Contains("缺少 install_profile.json", missing.Message, StringComparison.Ordinal);

        // install_profile.json 既不是旧版也不是新版结构。
        byte[] unknownFormat = BuildZip(("install_profile.json", """{"hello":1}"""));
        InvalidOperationException unknown = Assert.Throws<InvalidOperationException>(
            () => InstallerPackageValidator.ValidateInstallerPackage(unknownFormat, forge));
        Assert.Contains("既不是旧版", unknown.Message, StringComparison.Ordinal);

        // install_profile.json 引用的 version.json 不在安装器里。
        byte[] missingJson = BuildZip(("install_profile.json", """{"spec":1,"minecraft":"1.20.1","version":"47.2.0","json":"/version.json"}"""));
        InvalidOperationException missingJsonError = Assert.Throws<InvalidOperationException>(
            () => InstallerPackageValidator.ValidateInstallerPackage(missingJson, forge));
        Assert.Contains("version.json", missingJsonError.Message, StringComparison.Ordinal);
        Assert.Contains("不存在于安装器中", missingJsonError.Message, StringComparison.Ordinal);

        // 非 ZIP 字节。
        InvalidOperationException notZip = Assert.Throws<InvalidOperationException>(
            () => InstallerPackageValidator.ValidateInstallerPackage(Encoding.UTF8.GetBytes("PK-not-a-zip"), forge));
        Assert.Contains("不是有效的 JAR/ZIP", notZip.Message, StringComparison.Ordinal);

        // Cleanroom 旧安装器是 Forge 分支：install 里可能没有 json/versionInfo，版本号也可能是 Forge 版本号；只硬校验 Minecraft 版本。
        ModLoaderVersionInfo cleanroom = ModLoaderInstaller.CreateVersion(ModLoaderKind.Cleanroom, "1.12.2", "0.6.13-alpha");
        byte[] cleanroomZip = BuildZip(("install_profile.json", """{"install":{"minecraft":"1.12.2","version":"14.23.5.2860"}}"""));
        InstallerPackageValidator.ValidateInstallerPackage(cleanroomZip, cleanroom);

        ModLoaderVersionInfo wrongMc = new(
            ModLoaderKind.Cleanroom, "1.20.1", "0.6.13-alpha", "Cleanroom 0.6.13-alpha", false,
            CleanroomDownload.InstallerUrl("0.6.13-alpha"));
        InvalidOperationException cleanroomMc = Assert.Throws<InvalidOperationException>(
            () => InstallerPackageValidator.ValidateInstallerPackage(cleanroomZip, wrongMc));
        Assert.Contains("安装器与目标版本不匹配", cleanroomMc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Metadata_body_timeout_resets_while_bytes_keep_arriving()
    {
        byte[] expected = Enumerable.Range(0, 90).Select(i => (byte)(i % 251)).ToArray();
        _responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new DelayedChunkStream(expected, chunkSize: 30, delayMs: 120))
        };

        byte[] actual = await DownloadSourceProvider.GetBytesDirectAsync(
            "https://example.test/slow-metadata.json", TimeSpan.FromMilliseconds(200));

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Metadata_fetch_retries_transient_network_failure()
    {
        int requests = 0;
        _responder = _ =>
        {
            if (Interlocked.Increment(ref requests) == 1) throw new HttpRequestException("connection reset");
            return Bytes(Encoding.UTF8.GetBytes("ok"));
        };

        byte[] result = await DownloadSourceProvider.GetBytesAsync(
            "https://example.test/flaky-metadata.json", TimeSpan.FromSeconds(2));

        Assert.Equal("ok", Encoding.UTF8.GetString(result));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task Metadata_body_timeout_cancels_stalled_reads()
    {
        _responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new DelayedChunkStream(new byte[64], chunkSize: 64, delayMs: 2000))
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DownloadSourceProvider.GetBytesDirectAsync(
            "https://example.test/stalled-metadata.json", TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public void Installer_package_validation_accepts_forge_full_version_prefix()
    {
        ModLoaderVersionInfo forge = ModLoaderInstaller.CreateVersion(ModLoaderKind.Forge, "1.12.2", "1.12.2-14.23.5.2860");
        byte[] installer = BuildZip(
            ("install_profile.json", """{"spec":1,"minecraft":"1.12.2","version":"1.12.2-forge-14.23.5.2860","json":"/version.json","processors":[]}"""),
            ("version.json", """{"id":"1.12.2-forge-14.23.5.2860","mainClass":"net.minecraft.launchwrapper.Launch","libraries":[]}"""));

        InstallerPackageValidator.ValidateInstallerPackage(installer, forge);
    }

    [Fact]
    public void Installer_package_validation_accepts_maven_processor_dependencies()
    {
        ModLoaderVersionInfo neoForge = ModLoaderInstaller.CreateVersion(ModLoaderKind.NeoForge, "1.21.1", "21.1.168");
        byte[] installer = BuildZip(
            ("install_profile.json", """{"spec":1,"minecraft":"1.21.1","version":"21.1.168","json":"/version.json","processors":[{"jar":"net.neoforged.installertools:installertools:2.1.2","classpath":[],"args":[]},{"jar":"net.neoforged:AutoRenamingTool:2.0.3:all","classpath":[],"args":[]}]}"""),
            ("version.json", """{"id":"1.21.1-neoforge-21.1.168","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[]}"""));

        InstallerPackageValidator.ValidateInstallerPackage(installer, neoForge);

        byte[] missingEmbeddedProcessor = BuildZip(
            ("install_profile.json", """{"spec":1,"minecraft":"1.21.1","version":"21.1.168","json":"/version.json","processors":[{"jar":"processors/installertools.jar"}]}"""),
            ("version.json", """{"id":"1.21.1-neoforge-21.1.168","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[]}"""));
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => InstallerPackageValidator.ValidateInstallerPackage(missingEmbeddedProcessor, neoForge));
        Assert.Contains("processors/installertools.jar", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Installer_library_preparation_prefers_maven_central_for_third_party_forge_mirror_artifacts()
    {
        string payload = "scala-from-central";
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        string sha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes)).ToLowerInvariant();
        string profile = JsonSerializer.Serialize(new
        {
            spec = 1, minecraft = "1.12.2", version = "1.12.2-forge-test", json = "/version.json",
            libraries = new object[]
            {
                new { name = "org.scala-lang:scala-compiler:2.11.1", downloads = new { artifact = new { path = "org/scala-lang/scala-compiler/2.11.1/scala-compiler-2.11.1.jar", url = "https://maven.minecraftforge.net/org/scala-lang/scala-compiler/2.11.1/scala-compiler-2.11.1.jar", sha1, size = bytes.Length } } }
            },
            processors = Array.Empty<object>()
        });
        string installerPath = Path.Combine(_root, "scala-central-installer.jar");
        await File.WriteAllBytesAsync(installerPath, BuildZip(("install_profile.json", profile), ("version.json", "{}")));
        DownloadSourceProvider.SetFallback(DownloadSources.Official);
        string? firstRequest = null;
        _responder = request =>
        {
            firstRequest ??= request.RequestUri!.AbsoluteUri;
            return request.RequestUri!.Host == "repo.maven.apache.org" ? Bytes(bytes) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };

        await InstallerLibraryPreparer.PrepareAsync(installerPath, _root, null, null, CancellationToken.None);

        Assert.StartsWith("https://repo.maven.apache.org/", firstRequest, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Installer_library_preparation_reuses_verified_shared_libraries_without_network()
    {
        string content = "already-downloaded-library";
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        string sha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes)).ToLowerInvariant();
        string profile = JsonSerializer.Serialize(new
        {
            spec = 1, minecraft = "1.20.1", version = "test", json = "/version.json",
            libraries = new object[] { new { name = "org.example:shared:1.0", downloads = new { artifact = new { path = "org/example/shared/1.0/shared-1.0.jar", url = "https://maven.creeperhost.net/org/example/shared/1.0/shared-1.0.jar", sha1, size = bytes.Length } } } },
            processors = Array.Empty<object>()
        });
        string installerPath = Path.Combine(_root, "reuse-installer.jar");
        await File.WriteAllBytesAsync(installerPath, BuildZip(("install_profile.json", profile), ("version.json", "{}")));

        string sharedRoot = Path.Combine(_root, "shared-root");
        string sharedLibrary = Path.Combine(sharedRoot, "libraries", "org", "example", "shared", "1.0", "shared-1.0.jar");
        Directory.CreateDirectory(Path.GetDirectoryName(sharedLibrary)!);
        await File.WriteAllBytesAsync(sharedLibrary, bytes);
        string stagedRoot = Path.Combine(_root, "staged-root");
        int requests = 0;
        _responder = _ => { requests++; return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); };

        await InstallerLibraryPreparer.PrepareAsync(installerPath, stagedRoot, null, null, CancellationToken.None, sharedRoot);

        Assert.Equal(0, requests);
        Assert.Equal(content, await File.ReadAllTextAsync(Path.Combine(stagedRoot, "libraries", "org", "example", "shared", "1.0", "shared-1.0.jar")));
    }

    [Fact]
    public async Task Installer_library_preparation_prefetches_runtime_and_processor_dependencies_via_mirrors()
    {
        string embedded = "embedded-installer-library";
        string library = "external-library-payload";
        string mixin = "mixin-library-payload";
        string tool = "processor-tool-payload";
        string cp = "processor-classpath-payload";
        static string Sha(string text) => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

        string profile = JsonSerializer.Serialize(new
        {
            spec = 1, minecraft = "1.20.1", version = "1.20.1-forge-test", json = "/version.json",
            libraries = new object[]
            {
                new { name = "org.example:embedded:1.0", downloads = new { artifact = new { path = "org/example/embedded/1.0/embedded-1.0.jar", url = "", sha1 = Sha(embedded), size = Encoding.UTF8.GetByteCount(embedded) } } },
                new { name = "org.example:library:1.0", downloads = new { artifact = new { path = "org/example/library/1.0/library-1.0.jar", url = "https://maven.creeperhost.net/org/example/library/1.0/library-1.0.jar", sha1 = Sha(library), size = Encoding.UTF8.GetByteCount(library) } } }
            },
            processors = new object[] { new { jar = "org.example:tool:2.0", classpath = new[] { "org.example:cp:3.0" } } }
        });
        string classifierText = "linux-native-classifier-payload";
        string versionJson = JsonSerializer.Serialize(new
        {
            id = "test", libraries = new object[]
            {
                new { name = "org.spongepowered:mixin:0.8.5", downloads = new { artifact = new { path = "org/spongepowered/mixin/0.8.5/mixin-0.8.5.jar", url = "https://maven.minecraftforge.net/org/spongepowered/mixin/0.8.5/mixin-0.8.5.jar", sha1 = Sha(mixin), size = Encoding.UTF8.GetByteCount(mixin) } } },
                new { name = "org.lwjgl:lwjgl-openal:3.4.1", downloads = new { artifact = new { path = "org/lwjgl/lwjgl-openal/3.4.1/lwjgl-openal-3.4.1.jar", url = "https://libraries.minecraft.net/org/lwjgl/lwjgl-openal/3.4.1/lwjgl-openal-3.4.1.jar", sha1 = Sha(classifierText), size = Encoding.UTF8.GetByteCount(classifierText) }, classifiers = new Dictionary<string, object> { ["natives-linux"] = new { path = "org/lwjgl/lwjgl-openal/3.4.1/lwjgl-openal-3.4.1-natives-linux.jar", url = "https://libraries.minecraft.net/org/lwjgl/lwjgl-openal/3.4.1/lwjgl-openal-3.4.1-natives-linux.jar", sha1 = Sha(classifierText), size = Encoding.UTF8.GetByteCount(classifierText) } } } }
            }
        });
        byte[] installerBytes = BuildZip(
            ("install_profile.json", profile), ("version.json", versionJson),
            ("maven/org/example/embedded/1.0/embedded-1.0.jar", embedded));
        string installerPath = Path.Combine(_root, "installer.jar");
        await File.WriteAllBytesAsync(installerPath, installerBytes);

        var payloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["org/example/library/1.0/library-1.0.jar"] = Encoding.UTF8.GetBytes(library),
            ["org/spongepowered/mixin/0.8.5/mixin-0.8.5.jar"] = Encoding.UTF8.GetBytes(mixin),
            ["org/example/tool/2.0/tool-2.0.jar"] = Encoding.UTF8.GetBytes(tool),
            ["org/example/cp/3.0/cp-3.0.jar"] = Encoding.UTF8.GetBytes(cp),
            ["org/lwjgl/lwjgl-openal/3.4.1/lwjgl-openal-3.4.1-natives-linux.jar"] = Encoding.UTF8.GetBytes(classifierText),
            ["org/lwjgl/lwjgl-openal/3.4.1/lwjgl-openal-3.4.1.jar"] = Encoding.UTF8.GetBytes(classifierText)
        };
        DownloadSourceProvider.SetFallback(DownloadSources.Official);
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            const string prefix = "https://bmclapi2.bangbang93.com/maven/";
            if (url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                payloads.TryGetValue(Uri.UnescapeDataString(url[prefix.Length..]), out byte[]? data))
            {
                return Bytes(data);
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };

        await InstallerLibraryPreparer.PrepareAsync(installerPath, _root, null, null, CancellationToken.None);

        foreach ((string relative, string expected) in new[]
        {
            ("org/example/embedded/1.0/embedded-1.0.jar", embedded),
            ("org/example/library/1.0/library-1.0.jar", library),
            ("org/spongepowered/mixin/0.8.5/mixin-0.8.5.jar", mixin),
            ("org/example/tool/2.0/tool-2.0.jar", tool),
            ("org/example/cp/3.0/cp-3.0.jar", cp),
            ("org/lwjgl/lwjgl-openal/3.4.1/lwjgl-openal-3.4.1-natives-linux.jar", classifierText),
            ("org/lwjgl/lwjgl-openal/3.4.1/lwjgl-openal-3.4.1.jar", classifierText)
        })
        {
            string path = Path.Combine(_root, "libraries", relative.Replace('/', Path.DirectorySeparatorChar));
            Assert.Equal(expected, await File.ReadAllTextAsync(path));
        }
    }

    [Fact]
    public async Task Forge_1_12_2_verifies_universal_library_instead_of_modern_srg_client()
    {
        PrepareVanilla("1.12.2");
        byte[] installerBytes = BuildZip(("install_profile.json", """{"spec":1,"minecraft":"1.12.2","version":"1.12.2-14.23.5.2860","json":"/version.json","libraries":[],"processors":[]}"""));
        string installerPath = Path.Combine(_root, "forge-legacy.jar");
        await File.WriteAllBytesAsync(installerPath, installerBytes);
        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.Forge, "1.12.2", "1.12.2-14.23.5.2860");
        ModLoaderInstaller.JavaResolverForTests = (_, _, _, _, _, _) => Task.FromResult("java");
        ModLoaderInstaller.ProcessRunnerForTests = (_, _, workingDirectory, _) =>
        {
            string dir = Path.Combine(workingDirectory, "versions", "1.12.2-forge-14.23.5.2860");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "1.12.2-forge-14.23.5.2860.json"),
                """{"id":"1.12.2-forge-14.23.5.2860","mainClass":"net.minecraft.launchwrapper.Launch","libraries":[{"name":"net.minecraftforge:forge:1.12.2-14.23.5.2860:universal"}]}""");
            string universal = Path.Combine(workingDirectory, "libraries", "net", "minecraftforge", "forge", "1.12.2-14.23.5.2860", "forge-1.12.2-14.23.5.2860.jar");
            Directory.CreateDirectory(Path.GetDirectoryName(universal)!);
            File.WriteAllBytes(universal, [1, 2, 3]);
            return Task.FromResult((0, "installed"));
        };

        string id = await ModLoaderInstaller.RunStagedInstallerAndAlignAsync(
            _root, version, "forge-legacy-output", installerPath, null, CancellationToken.None);

        Assert.Equal("forge-legacy-output", id);
        Assert.True(File.Exists(Path.Combine(_root, "versions", id, id + ".json")));
    }

    [Fact]
    public async Task NeoForge_1_20_1_installer_output_accepts_non_neoforge_directory_name()
    {
        PrepareVanilla("1.20.1");
        byte[] installerBytes = BuildZip(("install_profile.json", """{"spec":1,"minecraft":"1.20.1","version":"1.20.1-47.1.106","json":"/version.json","libraries":[],"processors":[]}"""));
        string installerPath = Path.Combine(_root, "neoforge-old.jar");
        await File.WriteAllBytesAsync(installerPath, installerBytes);
        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.NeoForge, "1.20.1", "47.1.106");
        ModLoaderInstaller.JavaResolverForTests = (_, _, _, _, _, _) => Task.FromResult("java");
        ModLoaderInstaller.ProcessRunnerForTests = (_, _, workingDirectory, _) =>
        {
            string dir = Path.Combine(workingDirectory, "versions", "1.20.1-47.1.106");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "1.20.1-47.1.106.json"),
                """{"id":"1.20.1-47.1.106","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[{"name":"net.neoforged:forge:47.1.106"}]}""");
            string patched = Path.Combine(workingDirectory, "libraries", "net", "neoforged", "forge", "47.1.106", "forge-47.1.106-client.jar");
            Directory.CreateDirectory(Path.GetDirectoryName(patched)!);
            File.WriteAllBytes(patched, [1, 2, 3]);
            return Task.FromResult((0, "installed"));
        };

        string id = await ModLoaderInstaller.RunStagedInstallerAndAlignAsync(
            _root, version, "neoforge-old-test", installerPath, null, CancellationToken.None);

        Assert.Equal("neoforge-old-test", id);
        Assert.True(File.Exists(Path.Combine(_root, "versions", id, id + ".json")));
    }

    [Fact]
    public async Task OptiFine_install_uses_patcher_instead_of_gui_installer()
    {
        PrepareVanilla("1.20.1");
        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.OptiFine, "1.20.1", "1.20.1_HD_U_I6");
        byte[] installerBytes = BuildZip(
            ("install_profile.json", """{"spec":1,"minecraft":"1.20.1","version":"1.20.1_HD_U_I6","json":"/version.json"}"""),
            ("version.json", """{"id":"optifine-test","mainClass":"net.minecraft.launchwrapper.Launch","libraries":[]}"""),
            ("optifine/Patcher.class", "stub-patcher"),
            ("launchwrapper-of.txt", "2.3"),
            ("launchwrapper-of-2.3.jar", "wrapper-bytes"));
        string installerPath = Path.Combine(_root, "optifine-installer.jar");
        await File.WriteAllBytesAsync(installerPath, installerBytes);

        bool sawPatcher = false;
        ModLoaderInstaller.JavaResolverForTests = (_, _, _, _, _, _) => Task.FromResult("java");
        ModLoaderInstaller.ProcessRunnerForTests = (_, arguments, workingDirectory, _) =>
        {
            Assert.NotEqual(_root, workingDirectory);
            Assert.Contains("optifine.Patcher", arguments);
            Assert.DoesNotContain("optifine.Installer", arguments);
            sawPatcher = true;
            string outputPath = arguments[^1];
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            using var archive = ZipFile.Open(outputPath, ZipArchiveMode.Create);
            archive.CreateEntry("OptiFine.class");
            return Task.FromResult((0, "patched"));
        };

        string id = await ModLoaderInstaller.RunInstallerAndAlignAsync(
            _root, version, "optifine-patcher-test", installerPath, null, CancellationToken.None);

        Assert.True(sawPatcher);
        Assert.Equal("optifine-patcher-test", id);
        string versionJson = await File.ReadAllTextAsync(Path.Combine(_root, "versions", id, id + ".json"));
        using JsonDocument document = JsonDocument.Parse(versionJson);
        Assert.Equal("net.minecraft.launchwrapper.Launch", document.RootElement.GetProperty("mainClass").GetString());
        Assert.Contains("optifine.OptiFineTweaker", versionJson, StringComparison.Ordinal);
        Assert.Contains("optifine:OptiFine:1.20.1_HD_U_I6", versionJson, StringComparison.Ordinal);
        Assert.Contains("optifine:launchwrapper-of:2.3", versionJson, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_root, "libraries", "optifine", "OptiFine", "1.20.1_HD_U_I6", "OptiFine-1.20.1_HD_U_I6.jar")));
        Assert.True(File.Exists(Path.Combine(_root, "libraries", "optifine", "launchwrapper-of", "2.3", "launchwrapper-of-2.3.jar")));
    }

    [Fact]
    public async Task Installer_payload_abandons_stalled_primary_candidate_for_mirror()
    {
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(DownloadSources.Official);
        ModLoaderInstaller.InstallerCandidateTimeoutForTests = TimeSpan.FromMilliseconds(150);
        try
        {
            string official = ForgeDownload.InstallerUrl("47.2.0", "1.20.1");
            byte[] slowBytes = Encoding.UTF8.GetBytes("PK-slow-primary");
            byte[] mirrorBytes = Encoding.UTF8.GetBytes("PK-fast-mirror");
            bool mirrorRequested = false;
            _responder = request =>
            {
                string url = request.RequestUri!.AbsoluteUri;
                if (url.StartsWith("https://bmclapi2.bangbang93.com/maven/", StringComparison.OrdinalIgnoreCase))
                {
                    mirrorRequested = true;
                    return Bytes(mirrorBytes);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new DelayedChunkStream(slowBytes, slowBytes.Length, 2000))
                };
            };

            byte[] result = await ModLoaderInstaller.DownloadInstallerPayloadAsync(official, true, CancellationToken.None);

            Assert.True(mirrorRequested);
            Assert.Equal(mirrorBytes, result);
        }
        finally
        {
            ModLoaderInstaller.InstallerCandidateTimeoutForTests = null;
        }
    }

    [Fact]
    public async Task Installer_digest_sidecars_are_parsed_and_preferred()
    {
        string sha256 = new('a', 64);
        string sha1 = new('b', 40);
        Assert.Equal(sha256, InstallerIntegrity.ParseSidecarHex($"  {sha256}  forge.jar\r\n", 64));
        Assert.Equal(sha256, InstallerIntegrity.ParseSidecarHex($"SHA256 (forge.jar) = {sha256}\n", 64));
        Assert.Equal(sha1, InstallerIntegrity.ParseSidecarHex(sha1.ToUpperInvariant() + " *forge.jar", 40));
        Assert.Null(InstallerIntegrity.ParseSidecarHex("not-a-hash", 64));
        Assert.Null(InstallerIntegrity.ParseSidecarHex(new string('z', 64), 64));
        Assert.Null(InstallerIntegrity.ParseSidecarHex("", 64));
        Assert.Null(InstallerIntegrity.ParseSidecarHex(new string('a', 65), 64));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", InstallerIntegrity.ComputeHex("SHA-256", Encoding.UTF8.GetBytes("abc")));
        Assert.Equal("a9993e364706816aba3e25717850c26c9cd0d89d", InstallerIntegrity.ComputeHex("SHA-1", Encoding.UTF8.GetBytes("abc")));

        ModLoaderVersionInfo forge = ModLoaderInstaller.CreateVersion(ModLoaderKind.Forge, "1.20.1", "47.2.0");
        Assert.Equal(
            ["https://maven.minecraftforge.net/net/minecraftforge/forge/1.20.1-47.2.0/forge-1.20.1-47.2.0-installer.jar"],
            InstallerIntegrity.GetSidecarBaseUrls(forge));
        ModLoaderVersionInfo neo = ModLoaderInstaller.CreateVersion(ModLoaderKind.NeoForge, "1.21.1", "21.1.0");
        Assert.Contains(
            "https://maven.neoforged.net/releases/net/neoforged/neoforge/21.1.0/neoforge-21.1.0-installer.jar",
            InstallerIntegrity.GetSidecarBaseUrls(neo));
        Assert.Contains(
            "https://neoforged.forgecdn.net/releases/net/neoforged/neoforge/21.1.0/neoforge-21.1.0-installer.jar",
            InstallerIntegrity.GetSidecarBaseUrls(neo));
        Assert.All(InstallerIntegrity.GetSidecarBaseUrls(neo), url => Assert.DoesNotContain("/forge/", url, StringComparison.Ordinal));
        ModLoaderVersionInfo cleanroom = ModLoaderInstaller.CreateVersion(ModLoaderKind.Cleanroom, "1.12.2", "0.6.13-alpha");
        Assert.Equal(
            ["https://hmcl.glavo.site/metadata/cleanroom/files/cleanroom-0.6.13-alpha-installer.jar"],
            InstallerIntegrity.GetSidecarBaseUrls(cleanroom));
        Assert.Empty(InstallerIntegrity.GetSidecarBaseUrls(ModLoaderInstaller.CreateVersion(ModLoaderKind.Fabric, "1.20.1", "0.16.0")));

        // .sha256 优先；同前缀的 .sha1 即使存在也不使用。
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == forge.InstallSource + ".sha256") return Text(sha256 + "  forge.jar");
            if (url == forge.InstallSource + ".sha1") return Text(sha1 + "  forge.jar");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        InstallerDigest? preferred = await InstallerIntegrity.TryFetchExpectedDigestAsync(forge, CancellationToken.None);
        Assert.NotNull(preferred);
        Assert.Equal("SHA-256", preferred!.Algorithm);
        Assert.Equal(sha256, preferred.Hex);

        // 没有 .sha256（404）时回退 .sha1。
        _responder = request =>
            request.RequestUri!.AbsoluteUri == forge.InstallSource + ".sha1"
                ? Text(sha1 + " *forge.jar")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        InstallerDigest? fallback = await InstallerIntegrity.TryFetchExpectedDigestAsync(forge, CancellationToken.None);
        Assert.NotNull(fallback);
        Assert.Equal("SHA-1", fallback!.Algorithm);
        Assert.Equal(sha1, fallback.Hex);

        // 官方没有侧车（404/500）→ null，由调用方显式提示并退化为结构校验。
        _responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        Assert.Null(await InstallerIntegrity.TryFetchExpectedDigestAsync(forge, CancellationToken.None));
        _responder = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        Assert.Null(await InstallerIntegrity.TryFetchExpectedDigestAsync(forge, CancellationToken.None));
    }

    [Fact]
    public async Task Staged_commit_moves_verified_products_and_preserves_existing_files()
    {
        const string mc = "1.12.2";
        const string id = "cleanroom-0.6.13-alpha";
        PrepareVanilla(mc);
        await File.WriteAllTextAsync(
            Path.Combine(_root, "launcher_profiles.json"),
            """{"profiles":{"keep":{"name":"keep"}},"selectedProfile":"keep"}""",
            new UTF8Encoding(false));

        string stagedDirectory;
        using (StagedGameRoot staged = StagedGameRoot.Create(_root, mc))
        {
            stagedDirectory = staged.StagingDirectory;
            Assert.True(File.Exists(Path.Combine(staged.Root, "launcher_profiles.json")));
            Assert.True(File.Exists(Path.Combine(staged.VersionsDirectory, mc, mc + ".json")));
            Assert.False(staged.IsCommitted);

            // 安装器生成的目录名与目标实例 id 不同：Commit 只负责搬运，改名由 AlignInstanceDirectory 完成。
            string produced = Path.Combine(staged.VersionsDirectory, "1.12.2-forge-14.23.5.2860");
            Directory.CreateDirectory(produced);
            await File.WriteAllTextAsync(
                Path.Combine(produced, "1.12.2-forge-14.23.5.2860.json"),
                """{"id":"1.12.2-forge-14.23.5.2860","mainClass":"net.minecraft.launchwrapper.Launch","libraries":[{"name":"net.minecraftforge:forge:1.12.2-14.23.5.2860"}]}""",
                new UTF8Encoding(false));
            await File.WriteAllBytesAsync(Path.Combine(produced, "1.12.2-forge-14.23.5.2860.jar"), [7, 8]);
            string libDir = Path.Combine(staged.Root, "libraries", "net", "minecraftforge", "forge", "1.12.2-14.23.5.2860");
            Directory.CreateDirectory(libDir);
            await File.WriteAllBytesAsync(Path.Combine(libDir, "forge-1.12.2-14.23.5.2860-universal.jar"), [4, 5, 6]);

            staged.Commit(produced, id);

            Assert.True(staged.IsCommitted);
            Assert.True(staged.CommittedPlacementCount > 0);
        }

        Assert.False(Directory.Exists(stagedDirectory));
        Assert.False(Directory.Exists(Path.Combine(_root, StagedGameRoot.StagingDirectoryName)));
        string realDir = Path.Combine(_root, "versions", id);
        Assert.True(File.Exists(Path.Combine(realDir, "1.12.2-forge-14.23.5.2860.json")));
        Assert.True(File.Exists(Path.Combine(realDir, "1.12.2-forge-14.23.5.2860.jar")));
        Assert.False(Directory.Exists(Path.Combine(_root, "versions", "1.12.2-forge-14.23.5.2860")));
        Assert.Equal(
            new byte[] { 4, 5, 6 },
            await File.ReadAllBytesAsync(Path.Combine(_root, "libraries", "net", "minecraftforge", "forge", "1.12.2-14.23.5.2860", "forge-1.12.2-14.23.5.2860-universal.jar")));
        // 暂存区里复制出来的基础文件不能覆盖真实目录原有的 launcher_profiles.json / 原版版本。
        Assert.Contains("\"keep\"", await File.ReadAllTextAsync(Path.Combine(_root, "launcher_profiles.json")), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_root, "versions", mc, mc + ".json")));
        Assert.True(File.Exists(Path.Combine(_root, "versions", mc, mc + ".jar")));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(_root, "versions", mc, mc + ".jar")));
    }

    [Fact]
    public async Task Staged_commit_rolls_back_all_placements_on_failure()
    {
        const string mc = "1.12.2";
        const string id = "cleanroom-rollback";
        PrepareVanilla(mc);

        // 真实目录里已有同名目标版本目录、已被覆盖的库文件、以及稍后才写入的新库文件。
        string oldVersionDir = Path.Combine(_root, "versions", id);
        Directory.CreateDirectory(oldVersionDir);
        await File.WriteAllTextAsync(Path.Combine(oldVersionDir, "old.json"), "old-version");
        string libraryRoot = Path.Combine(_root, "libraries");
        Directory.CreateDirectory(Path.Combine(libraryRoot, "aa"));
        Directory.CreateDirectory(Path.Combine(libraryRoot, "foo"));
        await File.WriteAllTextAsync(Path.Combine(libraryRoot, "foo", "a.jar"), "old-A");

        using (StagedGameRoot staged = StagedGameRoot.Create(_root, mc))
        {
            string produced = Path.Combine(staged.VersionsDirectory, "cleanroom-rollback-new");
            Directory.CreateDirectory(produced);
            await File.WriteAllTextAsync(
                Path.Combine(produced, "cleanroom-rollback-new.json"),
                """{"id":"cleanroom-rollback-new","mainClass":"net.minecraft.launchwrapper.Launch","libraries":[{"name":"net.minecraftforge:forge:1.12.2-14.23.5.2860"}]}""",
                new UTF8Encoding(false));
            Directory.CreateDirectory(Path.Combine(staged.Root, "libraries", "aa"));
            Directory.CreateDirectory(Path.Combine(staged.Root, "libraries", "foo"));
            await File.WriteAllTextAsync(Path.Combine(staged.Root, "libraries", "aa", "x.jar"), "new-X");
            await File.WriteAllTextAsync(Path.Combine(staged.Root, "libraries", "foo", "a.jar"), "new-A");
            await File.WriteAllTextAsync(Path.Combine(staged.Root, "libraries", "foo", "b.jar"), "new-B");

            staged.BeforePlaceForTests = target =>
            {
                if (target.EndsWith(Path.Combine("foo", "b.jar"), StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("模拟写入失败：磁盘已满");
                }
            };

            InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() => staged.Commit(produced, id));
            Assert.Contains("已回滚到安装前状态", failure.Message, StringComparison.Ordinal);
            Assert.Contains("模拟写入失败", failure.Message, StringComparison.Ordinal);
            Assert.False(staged.IsCommitted);

            // Commit 内部回滚后，真实目录在 Dispose 之前就已恢复。
            Assert.True(File.Exists(Path.Combine(oldVersionDir, "old.json")));
            Assert.False(File.Exists(Path.Combine(oldVersionDir, "cleanroom-rollback-new.json")));
            Assert.Equal("old-A", await File.ReadAllTextAsync(Path.Combine(libraryRoot, "foo", "a.jar")));
            Assert.False(File.Exists(Path.Combine(libraryRoot, "foo", "b.jar")));
            Assert.False(File.Exists(Path.Combine(libraryRoot, "aa", "x.jar")));
        }

        Assert.Equal("old-version", await File.ReadAllTextAsync(Path.Combine(oldVersionDir, "old.json")));
        Assert.Equal("old-A", await File.ReadAllTextAsync(Path.Combine(libraryRoot, "foo", "a.jar")));
        Assert.False(File.Exists(Path.Combine(libraryRoot, "foo", "b.jar")));
        Assert.False(File.Exists(Path.Combine(libraryRoot, "aa", "x.jar")));
        Assert.False(Directory.Exists(Path.Combine(_root, StagedGameRoot.StagingDirectoryName)));
        Assert.True(File.Exists(Path.Combine(_root, "versions", mc, mc + ".json")));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(_root, "versions", mc, mc + ".jar")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Forge_install_end_to_end_with_or_without_official_sidecar(bool sidecarAvailable)
    {
        const string mc = "1.20.1";
        PrepareVanilla(mc);
        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.Forge, mc, "47.2.0");
        const string installerUrl = "https://maven.minecraftforge.net/net/minecraftforge/forge/1.20.1-47.2.0/forge-1.20.1-47.2.0-installer.jar";
        Assert.Equal(installerUrl, version.InstallSource);
        byte[] installer = BuildZip(
            ("install_profile.json", """{"spec":1,"minecraft":"1.20.1","version":"47.2.0","json":"/version.json"}"""),
            ("version.json", """{"id":"1.20.1-forge-47.2.0","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[{"name":"net.minecraftforge:forge:1.20.1-47.2.0"}]}"""));
        string installerSha256 = Convert.ToHexStringLower(SHA256.HashData(installer));
        bool sidecarServed = false;
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == installerUrl + ".sha256")
            {
                if (!sidecarAvailable) return new HttpResponseMessage(HttpStatusCode.NotFound);
                sidecarServed = true;
                return Text(installerSha256 + "  forge-1.20.1-47.2.0-installer.jar");
            }
            if (url.EndsWith(".sha1", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url == installerUrl) return Bytes(installer);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        List<string[]> invocations = [];
        ModLoaderInstaller.JavaResolverForTests = (_, _, _, _, _, _) => Task.FromResult("java");
        ModLoaderInstaller.ProcessRunnerForTests = async (_, arguments, workingDirectory, _) =>
        {
            invocations.Add([.. arguments]);
            // 模拟真实安装器：只往暂存根目录里写版本 JSON 与库文件。
            string forgeDir = Path.Combine(workingDirectory, "versions", "1.20.1-forge-47.2.0");
            Directory.CreateDirectory(forgeDir);
            await File.WriteAllTextAsync(
                Path.Combine(forgeDir, "1.20.1-forge-47.2.0.json"),
                """{"id":"1.20.1-forge-47.2.0","inheritsFrom":"1.20.1","type":"release","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[{"name":"net.minecraftforge:forge:1.20.1-47.2.0"}]}""",
                new UTF8Encoding(false));
            string srgDir = Path.Combine(workingDirectory, "libraries", "net", "minecraft", "client", "1.20.1-20230612.114412");
            Directory.CreateDirectory(srgDir);
            await File.WriteAllBytesAsync(Path.Combine(srgDir, "client-1.20.1-20230612.114412-srg.jar"), [9, 9, 9]);
            string forgeLib = Path.Combine(workingDirectory, "libraries", "net", "minecraftforge", "forge", "1.20.1-47.2.0");
            Directory.CreateDirectory(forgeLib);
            await File.WriteAllBytesAsync(Path.Combine(forgeLib, "forge-1.20.1-47.2.0-universal.jar"), [8, 8]);
            return (0, "Successfully installed client profile");
        };

        string id = await ModLoaderInstaller.InstallAsync(version, _root, "forge-test");

        Assert.Equal("forge-test", id);
        Assert.Equal(sidecarAvailable, sidecarServed);
        Assert.Single(invocations);
        string stagesRoot = Path.Combine(_root, StagedGameRoot.StagingDirectoryName);
        Assert.False(Directory.Exists(stagesRoot));
        string[] args = invocations[0];
        Assert.Contains("--installClient", args);
        string stagedRoot = args[^1];
        Assert.NotEqual(_root, stagedRoot);
        Assert.StartsWith(stagesRoot, stagedRoot, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(stagedRoot));

        string instanceDir = Path.Combine(_root, "versions", id);
        Assert.True(File.Exists(Path.Combine(instanceDir, id + ".json")));
        Assert.True(File.Exists(Path.Combine(instanceDir, id + ".jar")));
        Assert.False(Directory.Exists(Path.Combine(_root, "versions", "1.20.1-forge-47.2.0")));
        Assert.True(File.Exists(Path.Combine(_root, "libraries", "net", "minecraft", "client", "1.20.1-20230612.114412", "client-1.20.1-20230612.114412-srg.jar")));
        Assert.Equal(
            new byte[] { 8, 8 },
            await File.ReadAllBytesAsync(Path.Combine(_root, "libraries", "net", "minecraftforge", "forge", "1.20.1-47.2.0", "forge-1.20.1-47.2.0-universal.jar")));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(instanceDir, id + ".jar")));
        Assert.True(File.Exists(Path.Combine(_root, "versions", mc, mc + ".json")));

        using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(instanceDir, id + ".json")));
        JsonElement root = document.RootElement.Clone();
        Assert.Equal(id, root.GetProperty("id").GetString());
        Assert.False(root.TryGetProperty("inheritsFrom", out _));
        Assert.Equal("cpw.mods.bootstraplauncher.BootstrapLauncher", root.GetProperty("mainClass").GetString());
        Assert.Equal("1.20.1", root.GetProperty("clientVersion").GetString());
        Assert.Contains("net.minecraftforge:forge:1.20.1-47.2.0", root.GetProperty("libraries").GetRawText(), StringComparison.Ordinal);
        Assert.Equal(ModLoaderKind.Forge, InstanceUpdate.DetectCurrentLoader(root));
    }

    [Fact]
    public async Task Forge_reinstall_into_existing_instance_preserves_user_content()
    {
        const string mc = "1.20.1";
        const string id = "forge-existing";
        PrepareVanilla(mc);

        // 默认版本隔离下 versions/<id> 就是该实例的完整游戏目录：已有存档、模组、配置与选项都在这里。
        string instanceDir = Path.Combine(_root, "versions", id);
        Directory.CreateDirectory(Path.Combine(instanceDir, "mods"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "saves", "world"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config"));
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "mods", "keep-mod.jar"), "user-mod");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "saves", "world", "level.dat"), "user-world");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "keep.cfg"), "user-config");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "options.txt"), "user-options");
        await File.WriteAllTextAsync(
            Path.Combine(instanceDir, id + ".json"),
            "{\"id\":\"" + id + "\",\"mainClass\":\"old.OldLauncher\"}",
            new UTF8Encoding(false));

        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.Forge, mc, "47.2.0");
        string installerUrl = version.InstallSource;
        byte[] installer = BuildZip(
            ("install_profile.json", """{"spec":1,"minecraft":"1.20.1","version":"47.2.0","json":"/version.json"}"""),
            ("version.json", """{"id":"1.20.1-forge-47.2.0","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[{"name":"net.minecraftforge:forge:1.20.1-47.2.0"}]}"""));
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == installerUrl) return Bytes(installer);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        ModLoaderInstaller.JavaResolverForTests = (_, _, _, _, _, _) => Task.FromResult("java");
        ModLoaderInstaller.ProcessRunnerForTests = async (_, arguments, workingDirectory, _) =>
        {
            string forgeDir = Path.Combine(workingDirectory, "versions", "1.20.1-forge-47.2.0");
            Directory.CreateDirectory(forgeDir);
            await File.WriteAllTextAsync(
                Path.Combine(forgeDir, "1.20.1-forge-47.2.0.json"),
                """{"id":"1.20.1-forge-47.2.0","inheritsFrom":"1.20.1","type":"release","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[{"name":"net.minecraftforge:forge:1.20.1-47.2.0"}]}""",
                new UTF8Encoding(false));
            string srgDir = Path.Combine(workingDirectory, "libraries", "net", "minecraft", "client", "1.20.1-20230612.114412");
            Directory.CreateDirectory(srgDir);
            await File.WriteAllBytesAsync(Path.Combine(srgDir, "client-1.20.1-20230612.114412-srg.jar"), [9, 9, 9]);
            return (0, "Successfully installed client profile");
        };

        string installedId = await ModLoaderInstaller.InstallAsync(version, _root, id);

        Assert.Equal(id, installedId);
        // 玩家内容必须原样保留：旧实现会把整个 versions/<id> 换成暂存目录，提交后连同备份一起删除。
        Assert.Equal("user-mod", await File.ReadAllTextAsync(Path.Combine(instanceDir, "mods", "keep-mod.jar")));
        Assert.Equal("user-world", await File.ReadAllTextAsync(Path.Combine(instanceDir, "saves", "world", "level.dat")));
        Assert.Equal("user-config", await File.ReadAllTextAsync(Path.Combine(instanceDir, "config", "keep.cfg")));
        Assert.Equal("user-options", await File.ReadAllTextAsync(Path.Combine(instanceDir, "options.txt")));
        // 版本描述与客户端 JAR 必须刷新为本次安装的加载器配置。
        string json = await File.ReadAllTextAsync(Path.Combine(instanceDir, id + ".json"));
        Assert.Contains("net.minecraftforge:forge:1.20.1-47.2.0", json, StringComparison.Ordinal);
        Assert.DoesNotContain("old.OldLauncher", json, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(instanceDir, id + ".jar")));
        Assert.False(Directory.Exists(Path.Combine(_root, StagedGameRoot.StagingDirectoryName)));
    }

    [Fact]
    public async Task Forge_install_aborts_on_installer_hash_mismatch_before_running_installer()
    {
        PrepareVanilla("1.20.1");
        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.Forge, "1.20.1", "47.2.0");
        string installerUrl = version.InstallSource;
        byte[] installer = BuildZip(
            ("install_profile.json", """{"spec":1,"minecraft":"1.20.1","version":"47.2.0","json":"/version.json"}"""),
            ("version.json", """{"id":"1.20.1-forge-47.2.0","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[{"name":"net.minecraftforge:forge:1.20.1-47.2.0"}]}"""));
        int downloadRequests = 0;
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == installerUrl + ".sha256") return Text(new string('0', 64) + "  forge-1.20.1-47.2.0-installer.jar");
            if (url.EndsWith(".sha1", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url == installerUrl)
            {
                downloadRequests++;
                return Bytes(installer);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        bool installerRan = false;
        ModLoaderInstaller.JavaResolverForTests = (_, _, _, _, _, _) =>
        {
            installerRan = true;
            return Task.FromResult("java");
        };
        ModLoaderInstaller.ProcessRunnerForTests = (_, _, _, _) =>
        {
            installerRan = true;
            return Task.FromResult((0, "should not run"));
        };

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ModLoaderInstaller.InstallAsync(version, _root, "forge-bad"));

        Assert.Contains("加载器安装器下载失败", error.Message, StringComparison.Ordinal);
        Assert.Contains("SHA-256 校验失败", error.Message, StringComparison.Ordinal);
        Assert.True(downloadRequests >= 1);
        Assert.False(installerRan);
        Assert.False(Directory.Exists(Path.Combine(_root, "versions", "forge-bad")));
        Assert.False(Directory.Exists(Path.Combine(_root, "libraries")));
        Assert.False(Directory.Exists(Path.Combine(_root, StagedGameRoot.StagingDirectoryName)));
        Assert.True(File.Exists(Path.Combine(_root, "versions", "1.20.1", "1.20.1.json")));
    }

    [Fact]
    public async Task Cleanroom_install_uses_index_installer_and_stages_forge_named_output()
    {
        PrepareVanilla("1.12.2");
        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.Cleanroom, "1.12.2", "0.6.13-alpha");
        byte[] installer = BuildZip(
            ("install_profile.json", """{"install":{"minecraft":"1.12.2","version":"14.23.5.2860"},"versionInfo":{"id":"1.12.2-forge-14.23.5.2860"}}"""));
        const string index = """[{"name":"0.6.13-alpha","created_at":"2026-01-03T00:00:00Z"},{"name":"0.7.0-alpha","created_at":"2026-01-04T00:00:00Z"}]""";
        string installerUrl = CleanroomDownload.InstallerUrl("0.6.13-alpha");
        List<string> requests = [];
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url == CleanroomDownload.IndexUrl) return Json(index);
            if (url.EndsWith(".sha256", StringComparison.Ordinal) || url.EndsWith(".sha1", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (url == installerUrl) return Bytes(installer);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        ModLoaderInstaller.JavaResolverForTests = (_, _, _, _, _, _) => Task.FromResult("java");
        ModLoaderInstaller.ProcessRunnerForTests = async (_, arguments, workingDirectory, _) =>
        {
            // Cleanroom 0.6.x 安装器是 Forge 分支，接受 --installClient，并生成 forge 命名的版本目录。
            Assert.Contains("--installClient", arguments);
            Assert.NotEqual(_root, workingDirectory);
            string forgeDir = Path.Combine(workingDirectory, "versions", "1.12.2-forge-14.23.5.2860");
            Directory.CreateDirectory(forgeDir);
            await File.WriteAllTextAsync(
                Path.Combine(forgeDir, "1.12.2-forge-14.23.5.2860.json"),
                """{"id":"1.12.2-forge-14.23.5.2860","inheritsFrom":"1.12.2","type":"release","mainClass":"net.minecraft.launchwrapper.Launch","minecraftArguments":"--username ${auth_player_name}","libraries":[{"name":"net.minecraftforge:forge:1.12.2-14.23.5.2860"},{"name":"net.minecraft:launchwrapper:1.12"}]}""",
                new UTF8Encoding(false));
            string libraryDir = Path.Combine(workingDirectory, "libraries", "net", "minecraftforge", "forge", "1.12.2-14.23.5.2860");
            Directory.CreateDirectory(libraryDir);
            await File.WriteAllBytesAsync(Path.Combine(libraryDir, "forge-1.12.2-14.23.5.2860-universal.jar"), [7, 7, 7]);
            return (0, "installed");
        };

        string id = await ModLoaderInstaller.InstallAsync(version, _root, instanceName: null);

        Assert.Equal("cleanroom-0.6.13-alpha", id);
        Assert.Contains(installerUrl, requests);
        Assert.False(Directory.Exists(Path.Combine(_root, StagedGameRoot.StagingDirectoryName)));
        Assert.False(Directory.Exists(Path.Combine(_root, "versions", "1.12.2-forge-14.23.5.2860")));
        Assert.True(File.Exists(Path.Combine(_root, "libraries", "net", "minecraftforge", "forge", "1.12.2-14.23.5.2860", "forge-1.12.2-14.23.5.2860-universal.jar")));
        string jsonPath = Path.Combine(_root, "versions", id, id + ".json");
        Assert.True(File.Exists(jsonPath));
        Assert.True(File.Exists(Path.Combine(_root, "versions", id, id + ".jar")));
        using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
        JsonElement root = document.RootElement.Clone();
        Assert.Equal(id, root.GetProperty("id").GetString());
        Assert.Equal("net.minecraft.launchwrapper.Launch", root.GetProperty("mainClass").GetString());
        Assert.Equal("1.12.2", root.GetProperty("clientVersion").GetString());
        Assert.Contains("net.minecraftforge:forge:1.12.2-14.23.5.2860", root.GetProperty("libraries").GetRawText(), StringComparison.Ordinal);
        Assert.Equal(ModLoaderKind.Cleanroom, InstanceUpdate.DetectCurrentLoader(root));
    }

    [Fact]
    public async Task Cleanroom_installer_falls_back_to_new_client_cli_after_unknown_option()
    {
        PrepareVanilla("1.12.2");
        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.Cleanroom, "1.12.2", "0.6.13-alpha");
        List<string[]> calls = [];
        ModLoaderInstaller.JavaResolverForTests = (_, _, _, _, _, _) => Task.FromResult("java");
        ModLoaderInstaller.ProcessRunnerForTests = async (_, arguments, workingDirectory, _) =>
        {
            calls.Add([.. arguments]);
            string joined = string.Join(' ', arguments);
            if (joined.Contains("--installClient", StringComparison.Ordinal) || joined.Contains("--install-client", StringComparison.Ordinal))
            {
                return (1, "Unrecognized option: --installClient");
            }
            int dirIndex = -1;
            for (int i = 0; i < arguments.Count; i++)
            {
                if (arguments[i] == "--dir")
                {
                    dirIndex = i;
                    break;
                }
            }
            Assert.Contains("client", arguments);
            Assert.True(dirIndex >= 0);
            Assert.Equal(workingDirectory, arguments[dirIndex + 1]);
            Assert.Contains("--no-profile", arguments);
            Assert.Contains("--full", arguments);
            string produced = Path.Combine(workingDirectory, "versions", "1.12.2-cleanroom-0.6.13-alpha");
            Directory.CreateDirectory(produced);
            await File.WriteAllTextAsync(
                Path.Combine(produced, "1.12.2-cleanroom-0.6.13-alpha.json"),
                """{"id":"1.12.2-cleanroom-0.6.13-alpha","inheritsFrom":"1.12.2","type":"release","mainClass":"net.minecraft.launchwrapper.Launch","libraries":[{"name":"com.cleanroommc:cleanroom:0.6.13-alpha"}]}""",
                new UTF8Encoding(false));
            string libraryDir = Path.Combine(workingDirectory, "libraries", "com", "cleanroommc", "cleanroom", "0.6.13-alpha");
            Directory.CreateDirectory(libraryDir);
            await File.WriteAllBytesAsync(Path.Combine(libraryDir, "cleanroom-0.6.13-alpha.jar"), [6, 6]);
            return (0, "installed via client mode");
        };

        string id = await ModLoaderInstaller.RunStagedInstallerAndAlignAsync(
            _root, version, "cleanroom-cli", "/tmp/fake-installer.jar", null, CancellationToken.None);

        Assert.Equal("cleanroom-cli", id);
        Assert.Equal(3, calls.Count);
        Assert.Contains("--installClient", calls[0]);
        Assert.Contains("--install-client", calls[1]);
        Assert.Contains("client", calls[2]);
        Assert.Contains("--full", calls[2]);
        Assert.Contains("--no-profile", calls[2]);
        string instanceDir = Path.Combine(_root, "versions", id);
        Assert.True(File.Exists(Path.Combine(instanceDir, id + ".json")));
        Assert.False(File.Exists(Path.Combine(instanceDir, "1.12.2-cleanroom-0.6.13-alpha.json")));
        using (JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(instanceDir, id + ".json"))))
        {
            Assert.Equal(id, document.RootElement.GetProperty("id").GetString());
        }
        Assert.True(File.Exists(Path.Combine(_root, "libraries", "com", "cleanroommc", "cleanroom", "0.6.13-alpha", "cleanroom-0.6.13-alpha.jar")));
        Assert.False(Directory.Exists(Path.Combine(_root, "versions", "1.12.2-cleanroom-0.6.13-alpha")));
        Assert.False(Directory.Exists(Path.Combine(_root, StagedGameRoot.StagingDirectoryName)));
    }

    [Fact]
    public async Task Staged_install_rolls_back_when_installer_output_has_no_valid_profile()
    {
        PrepareVanilla("1.12.2");
        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.Cleanroom, "1.12.2", "0.6.13-alpha");
        ModLoaderInstaller.JavaResolverForTests = (_, _, _, _, _, _) => Task.FromResult("java");
        ModLoaderInstaller.ProcessRunnerForTests = async (_, _, workingDirectory, _) =>
        {
            string produced = Path.Combine(workingDirectory, "versions", "1.12.2-cleanroom-0.6.13-alpha");
            Directory.CreateDirectory(produced);
            await File.WriteAllTextAsync(
                Path.Combine(produced, "1.12.2-cleanroom-0.6.13-alpha.json"),
                """{"id":"1.12.2-cleanroom-0.6.13-alpha","mainClass":"","libraries":[]}""",
                new UTF8Encoding(false));
            string junk = Path.Combine(workingDirectory, "libraries", "junk");
            Directory.CreateDirectory(junk);
            await File.WriteAllBytesAsync(Path.Combine(junk, "junk.jar"), [1, 1]);
            return (0, "exit 0 but broken output");
        };

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ModLoaderInstaller.RunStagedInstallerAndAlignAsync(
                _root, version, "cleanroom-broken", "/tmp/fake-installer.jar", null, CancellationToken.None));

        Assert.Contains("Cleanroom", error.Message, StringComparison.Ordinal);
        Assert.Contains("版本配置", error.Message, StringComparison.Ordinal);
        Assert.Contains("mainClass", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, "versions", "cleanroom-broken")));
        Assert.False(Directory.Exists(Path.Combine(_root, "versions", "1.12.2-cleanroom-0.6.13-alpha")));
        Assert.False(Directory.Exists(Path.Combine(_root, "libraries")));
        Assert.False(Directory.Exists(Path.Combine(_root, StagedGameRoot.StagingDirectoryName)));
        Assert.True(File.Exists(Path.Combine(_root, "versions", "1.12.2", "1.12.2.json")));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(_root, "versions", "1.12.2", "1.12.2.jar")));
    }

    [Fact]
    public async Task Installer_payload_falls_back_from_unavailable_official_maven_to_bmcl()
    {
        DownloadSourceProvider.SetFallback(DownloadSources.Official);
        byte[] installer = BuildZip(("install_profile.json", """{"spec":1,"minecraft":"1.20.1","version":"47.2.0"}"""));
        string official = ForgeDownload.InstallerUrl("47.2.0", "1.20.1");
        string mirror = "https://bmclapi2.bangbang93.com/maven/net/minecraftforge/forge/1.20.1-47.2.0/forge-1.20.1-47.2.0-installer.jar";
        List<string> requests = [];
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            return url == mirror ? Bytes(installer) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };

        byte[] downloaded = await ModLoaderInstaller.DownloadInstallerPayloadAsync(official, resolveSource: true, CancellationToken.None);

        Assert.Equal(installer, downloaded);
        Assert.Contains(official, requests);
        Assert.Contains(mirror, requests);
    }

    [Fact]
    public async Task Loader_metadata_falls_back_to_mirrored_maven_when_official_is_unavailable()
    {
        DownloadSourceProvider.SetFallback(DownloadSources.Official);
        string forgeMetadata = "https://bmclapi2.bangbang93.com/maven/net/minecraftforge/forge/maven-metadata.xml";
        string neoMetadata = "https://bmclapi2.bangbang93.com/maven/net/neoforged/neoforge/maven-metadata.xml";
        List<string> requests = [];
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url == forgeMetadata) return Text("<metadata><versioning><versions><version>1.20.1-47.2.0</version></versions></versioning></metadata>");
            if (url == neoMetadata) return Text("<metadata><versioning><versions><version>21.1.1</version></versions></versioning></metadata>");
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };

        IReadOnlyList<ModLoaderVersionInfo> forge = await ForgeDownload.GetVersionsAsync("1.20.1");
        IReadOnlyList<ModLoaderVersionInfo> neo = await NeoforgeLoaderDownload.GetVersionsAsync("1.21.1");

        ModLoaderVersionInfo forgeVersion = Assert.Single(forge);
        Assert.Equal("1.20.1-47.2.0", forgeVersion.LoaderVersion);
        ModLoaderVersionInfo neoVersion = Assert.Single(neo);
        Assert.Equal("21.1.1", neoVersion.LoaderVersion);
        Assert.Contains("https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml", requests);
        Assert.Contains(forgeMetadata, requests);
        Assert.Contains("https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml", requests);
        Assert.Contains(neoMetadata, requests);
    }

    [Fact]
    public async Task NeoForge_versions_fall_back_to_forgecdn_json_api()
    {
        List<string> requests = [];
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url.StartsWith("https://neoforged.forgecdn.net/api/maven/versions/releases/net/neoforged/neoforge", StringComparison.Ordinal))
            {
                return Json("""{"isSnapshot":false,"versions":["21.1.268","21.1.100","21.4.1"]}""");
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };

        IReadOnlyList<ModLoaderVersionInfo> versions = await NeoforgeLoaderDownload.GetVersionsAsync("1.21.1");

        Assert.Equal(["21.1.268", "21.1.100"], versions.Select(v => v.LoaderVersion).ToArray());
        Assert.Contains(requests, u => u.Contains("neoforged.forgecdn.net/api/maven/versions/releases/net/neoforged/neoforge", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NeoForge_1_20_1_uses_legacy_forge_repository_layout()
    {
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://neoforged.forgecdn.net/api/maven/versions/releases/net/neoforged/forge", StringComparison.Ordinal))
            {
                return Json("""{"isSnapshot":false,"versions":["1.20.1-47.1.105","47.1.82","21.1.268"]}""");
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };

        IReadOnlyList<ModLoaderVersionInfo> versions = await NeoforgeLoaderDownload.GetVersionsAsync("1.20.1");

        Assert.Equal(2, versions.Count);
        Assert.Contains(versions, v => v.LoaderVersion == "47.1.105");
        Assert.Contains(versions, v => v.LoaderVersion == "47.1.82");
        Assert.All(versions, v => Assert.Contains("/forge/", v.InstallSource, StringComparison.Ordinal));
    }

    private void PrepareVanilla(string minecraftVersion)
    {
        string directory = Path.Combine(_root, "versions", minecraftVersion);
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, minecraftVersion + ".json"),
            """{"id":"__MC__","type":"release","mainClass":"net.minecraft.client.main.Main","downloads":{"client":{"url":"https://example.invalid/client.jar","sha1":"0000000000000000000000000000000000000000","size":3}},"libraries":[]}"""
                .Replace("__MC__", minecraftVersion, StringComparison.Ordinal),
            new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(directory, minecraftVersion + ".jar"), [1, 2, 3]);
    }

    private static byte[] BuildZip(params (string Name, string Content)[] entries)
    {
        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
                using StreamWriter writer = new(entry.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }
        return stream.ToArray();
    }

    private static int IndexOf(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle);

    private static HttpResponseMessage Text(string text)
        => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/plain") };

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Bytes(byte[] payload)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };

    private sealed class DelayedChunkStream(byte[] data, int chunkSize, int delayMs) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset >= data.Length) return 0;
            await Task.Delay(delayMs, cancellationToken);
            int count = Math.Min(Math.Min(chunkSize, buffer.Length), data.Length - _offset);
            data.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
