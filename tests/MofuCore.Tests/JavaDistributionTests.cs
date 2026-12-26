using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using MofuCore.Download.Minecraft;
using MofuCore.Java;

using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Java 运行时 / 供应商 JDK 分发：镜像候选与回退、条件缓存与离线回退、清单与文件完整性校验、
/// 安装原子性、供应商 SHA-256 强制校验。全部通过注入 HttpMessageHandler 与本地数据运行，不访问真实网络。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class JavaDistributionTests : IDisposable
{
    private const string Component = "java-runtime-gamma";

    private static readonly DownloadSource TestMirror = new()
    {
        Name = "TestMirror",
        Meta = "https://mirror.example",
        Data = "https://mirror.example-data",
    };

    private readonly string _root;
    private readonly string _cacheRoot;
    private readonly string _gameRoot;

    private readonly DownloadSource _originalActive;
    private readonly DownloadSource? _originalFallback;
    private readonly TimeSpan _originalMaxAge;
    private readonly string? _originalCacheRoot;

    public JavaDistributionTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "java-dist-" + Guid.NewGuid().ToString("N"));
        _cacheRoot = Path.Combine(_root, "cache");
        _gameRoot = Path.Combine(_root, "game");
        Directory.CreateDirectory(_cacheRoot);
        Directory.CreateDirectory(_gameRoot);

        _originalActive = DownloadSourceProvider.Active;
        _originalFallback = DownloadSourceProvider.Fallback;
        _originalMaxAge = JavaDownloadCache.MaxAge;
        _originalCacheRoot = JavaDownloadCache.SharedRootOverrideForTests;

        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(DownloadSources.Official);
        DownloadSourceProvider.SetHttpForTests(null);
        JavaDownloadCache.SharedRootOverrideForTests = _cacheRoot;
        JavaDownloadCache.MaxAge = TimeSpan.Zero;
        JavaDownload.ClearMemoryCacheForTests();
    }

    public void Dispose()
    {
        DownloadSourceProvider.SetHttpForTests(null);
        DownloadSourceProvider.SetActive(_originalActive);
        DownloadSourceProvider.SetFallback(_originalFallback);
        JavaDownloadCache.MaxAge = _originalMaxAge;
        JavaDownloadCache.SharedRootOverrideForTests = _originalCacheRoot;
        JavaDownload.ClearMemoryCacheForTests();
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响断言结果；测试数据位于输出目录的 test-data 下。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void UseHandler(RecordingHandler handler) =>
        DownloadSourceProvider.SetHttpForTests(new HttpClient(handler, disposeHandler: false));

    private static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();

    // ------------------------------------------------------------------
    // JavaMirrorResolver：镜像候选顺序与边界
    // ------------------------------------------------------------------

    [Fact]
    public void Mirror_candidates_stay_on_official_when_official_is_active()
    {
        IReadOnlyList<string> manifestCandidates = JavaMirrorResolver.BuildCandidates(
            JavaDownload.DefaultAllManifestUrl, DownloadSources.Official, DownloadSources.Official);
        Assert.Equal(new[] { JavaDownload.DefaultAllManifestUrl }, manifestCandidates);

        const string objectUrl = "https://piston-data.mojang.com/v1/objects/abc/hello.txt";
        IReadOnlyList<string> objectCandidates = JavaMirrorResolver.BuildCandidates(
            objectUrl, DownloadSources.Official, null);
        Assert.Equal(new[] { objectUrl }, objectCandidates);
    }

    [Fact]
    public void Mirror_candidates_put_active_then_fallback_then_official()
    {
        IReadOnlyList<string> objectCandidates = JavaMirrorResolver.BuildCandidates(
            "https://piston-data.mojang.com/v1/objects/abc/hello.txt", TestMirror, DownloadSources.Bmcl);
        Assert.Equal(new[]
        {
            "https://mirror.example-data/v1/objects/abc/hello.txt",
            "https://bmclapi2.bangbang93.com/v1/objects/abc/hello.txt",
            "https://piston-data.mojang.com/v1/objects/abc/hello.txt",
        }, objectCandidates);

        IReadOnlyList<string> manifestCandidates = JavaMirrorResolver.BuildCandidates(
            JavaDownload.DefaultAllManifestUrl, TestMirror, DownloadSources.Bmcl);
        Assert.Equal(new[]
        {
            "https://mirror.example/v1/products/java-runtime/2ec0cc96c44e5a76b9c8b7c39df7210883d12871/all.json",
            "https://bmclapi2.bangbang93.com/v1/products/java-runtime/2ec0cc96c44e5a76b9c8b7c39df7210883d12871/all.json",
            JavaDownload.DefaultAllManifestUrl,
        }, manifestCandidates);
    }

    [Fact]
    public void Mirror_candidates_keep_official_primary_and_mirror_fallback()
    {
        IReadOnlyList<string> candidates = JavaMirrorResolver.BuildCandidates(
            "https://piston-data.mojang.com/v1/objects/abc/hello.txt", DownloadSources.Official, TestMirror);
        Assert.Equal(new[]
        {
            "https://piston-data.mojang.com/v1/objects/abc/hello.txt",
            "https://mirror.example-data/v1/objects/abc/hello.txt",
        }, candidates);
    }

    [Theory]
    [InlineData("https://api.azul.com/metadata/v1/zulu/packages/?java_version=21")]
    [InlineData("https://cdn.azul.com/zulu/bin/zulu21.0.5-ca-jdk21.0.5-win_x64.zip")]
    [InlineData("https://api.adoptium.net/v3/assets/latest/21/hotspot?architecture=x64&image_type=jdk&os=windows&vendor=eclipse&page_size=1")]
    [InlineData("https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.5%2B11/OpenJDK21U-jdk_x64_windows_hotspot_21.0.5_11.zip")]
    [InlineData("https://download.oracle.com/java/21/latest/jdk-21_windows-x64_bin.zip")]
    [InlineData("https://evil-piston-meta.mojang.com/v1/products/java-runtime/x/all.json")]
    [InlineData("https://piston-data.mojang.com.evil.example/v1/objects/abc/hello.txt")]
    public void Mirror_candidates_do_not_rewrite_vendor_or_lookalike_hosts(string url)
    {
        IReadOnlyList<string> candidates = JavaMirrorResolver.BuildCandidates(url, TestMirror, DownloadSources.Bmcl);
        Assert.Equal(new[] { url }, candidates);
    }

    [Fact]
    public void Mirror_candidates_normalize_bmcl_urls_and_keep_official_primary_when_bmcl_is_fallback()
    {
        IReadOnlyList<string> fromBmcl = JavaMirrorResolver.BuildCandidates(
            "https://bmclapi2.bangbang93.com/v1/products/java-runtime/abc/all.json",
            DownloadSources.Bmcl,
            DownloadSources.Official);
        Assert.Equal(new[]
        {
            "https://bmclapi2.bangbang93.com/v1/products/java-runtime/abc/all.json",
            "https://launchermeta.mojang.com/v1/products/java-runtime/abc/all.json",
        }, fromBmcl);

        IReadOnlyList<string> objectCandidates = JavaMirrorResolver.BuildCandidates(
            "https://bmclapi2.bangbang93.com/v1/objects/abc/hello.txt",
            DownloadSources.Official,
            DownloadSources.Bmcl);
        Assert.Equal(new[]
        {
            "https://launcher.mojang.com/v1/objects/abc/hello.txt",
            "https://bmclapi2.bangbang93.com/v1/objects/abc/hello.txt",
        }, objectCandidates);
    }

    [Fact]
    public void Mirror_candidates_reject_empty_insecure_and_non_https_mirror_inputs()
    {
        Assert.Throws<ArgumentException>(() =>
            JavaMirrorResolver.BuildCandidates(" ", DownloadSources.Official, null));
        Assert.Throws<ArgumentException>(() =>
            JavaMirrorResolver.BuildCandidates(string.Empty, DownloadSources.Official, null));

        InvalidOperationException insecure = Assert.Throws<InvalidOperationException>(() =>
            JavaMirrorResolver.BuildCandidates(
                "http://piston-data.mojang.com/v1/objects/abc/hello.txt", DownloadSources.Official, null));
        Assert.Contains("HTTPS", insecure.Message);

        DownloadSource plainHttpMirror = new() { Name = "BadMirror", Meta = "http://mirror.example" };
        InvalidOperationException mirrorError = Assert.Throws<InvalidOperationException>(() =>
            JavaMirrorResolver.BuildCandidates(
                "https://piston-data.mojang.com/v1/objects/abc/hello.txt", DownloadSources.Official, plainHttpMirror));
        Assert.Contains("HTTPS", mirrorError.Message);
    }

    [Fact]
    public void Mirror_candidates_skip_sources_without_runtime_base_urls()
    {
        DownloadSource librariesOnly = new()
        {
            Name = "LibrariesOnly",
            Libraries = "https://libraries.example",
            Resources = "https://resources.example",
        };

        IReadOnlyList<string> objectCandidates = JavaMirrorResolver.BuildCandidates(
            "https://piston-data.mojang.com/v1/objects/abc/hello.txt", librariesOnly, DownloadSources.Official);
        Assert.Equal(new[] { "https://piston-data.mojang.com/v1/objects/abc/hello.txt" }, objectCandidates);

        IReadOnlyList<string> manifestCandidates = JavaMirrorResolver.BuildCandidates(
            JavaDownload.DefaultAllManifestUrl, DownloadSources.Official, librariesOnly);
        Assert.Equal(new[] { JavaDownload.DefaultAllManifestUrl }, manifestCandidates);
    }

    // ------------------------------------------------------------------
    // JavaDownload：清单与路径完整性校验（任何非法项都在下载对象前拒绝）
    // ------------------------------------------------------------------

    [Fact]
    public async Task All_manifest_entry_without_sha1_is_rejected_before_downloading_objects()
    {
        RuntimeFixture fixture = new();
        fixture.OmitAllManifestSha1 = true;
        fixture.Rebuild();
        using RecordingHandler handler = new(request => RouteFixture(fixture, request));
        UseHandler(handler);

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            JavaDownload.InstallAsync(Component, _gameRoot));

        Assert.Contains("SHA-1", error.Message);
        Assert.Equal(1, handler.Count(fixture.AllManifestUrl));
        Assert.Equal(0, handler.CountContaining("/v1/objects/"));
        Assert.False(Directory.Exists(Path.Combine(JavaDownload.GetRuntimeDirectory(_gameRoot), Component)));
    }

    [Fact]
    public async Task Component_manifest_with_mismatched_sha1_is_rejected_before_downloading_objects()
    {
        RuntimeFixture fixture = new();
        fixture.ManifestSha1Override = new string('0', 40);
        fixture.Rebuild();
        using RecordingHandler handler = new(request => RouteFixture(fixture, request));
        UseHandler(handler);

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            JavaDownload.InstallAsync(Component, _gameRoot));

        Assert.Contains("SHA-1", error.Message);
        Assert.Equal(0, handler.CountContaining("/v1/objects/"));
        Assert.False(Directory.Exists(Path.Combine(JavaDownload.GetRuntimeDirectory(_gameRoot), Component)));
    }

    [Fact]
    public async Task File_entry_without_valid_sha1_is_rejected_before_downloading_objects()
    {
        RuntimeFixture fixture = new();
        fixture.File("lib/hello.txt").DeclaredSha1 = string.Empty;
        fixture.Rebuild();
        using RecordingHandler handler = new(request => RouteFixture(fixture, request));
        UseHandler(handler);

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            JavaDownload.InstallAsync(Component, _gameRoot));

        Assert.Contains("SHA-1", error.Message);
        Assert.Contains("lib/hello.txt", error.Message);
        Assert.Equal(0, handler.CountContaining("/v1/objects/"));
        Assert.False(Directory.Exists(Path.Combine(JavaDownload.GetRuntimeDirectory(_gameRoot), Component)));
    }

    [Fact]
    public async Task File_entry_with_non_https_url_is_rejected_before_downloading_objects()
    {
        RuntimeFixture fixture = new();
        fixture.File("bin/java.exe").UrlOverride = "http://piston-data.mojang.com/v1/objects/abc/java.exe";
        fixture.Rebuild();
        using RecordingHandler handler = new(request => RouteFixture(fixture, request));
        UseHandler(handler);

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            JavaDownload.InstallAsync(Component, _gameRoot));

        Assert.Contains("HTTPS", error.Message);
        Assert.Equal(0, handler.CountContaining("/v1/objects/"));
        Assert.False(Directory.Exists(Path.Combine(JavaDownload.GetRuntimeDirectory(_gameRoot), Component)));
    }

    [Fact]
    public async Task Path_traversal_entry_is_rejected_before_downloading_objects()
    {
        RuntimeFixture fixture = new();
        fixture.Files.Add(new FixtureFile("../evil.txt", "evil", executable: false));
        fixture.Rebuild();
        using RecordingHandler handler = new(request => RouteFixture(fixture, request));
        UseHandler(handler);

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            JavaDownload.InstallAsync(Component, _gameRoot));

        Assert.Contains("路径", error.Message);
        Assert.Equal(0, handler.CountContaining("/v1/objects/"));
        Assert.Empty(Directory.EnumerateFiles(_gameRoot, "evil.txt", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(JavaDownload.GetRuntimeDirectory(_gameRoot), Component)));
    }

    [Fact]
    public async Task Duplicate_path_differing_only_by_case_is_rejected_before_downloading_objects()
    {
        RuntimeFixture fixture = new();
        fixture.Files.Add(new FixtureFile("BIN/JAVA", "another java", executable: true));
        fixture.Rebuild();
        using RecordingHandler handler = new(request => RouteFixture(fixture, request));
        UseHandler(handler);

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            JavaDownload.InstallAsync(Component, _gameRoot));

        Assert.Contains("重复", error.Message);
        Assert.Equal(0, handler.CountContaining("/v1/objects/"));
        Assert.False(Directory.Exists(Path.Combine(JavaDownload.GetRuntimeDirectory(_gameRoot), Component)));
    }

    // ------------------------------------------------------------------
    // JavaDownload：安装、ETag 缓存、离线与回退、原子替换
    // ------------------------------------------------------------------

    [Fact]
    public async Task Install_verifies_files_caches_them_and_reports_completion()
    {
        RuntimeFixture fixture = new();
        using RecordingHandler handler = new(request => RouteFixture(fixture, request));
        UseHandler(handler);
        List<JavaRuntimeInstallProgress> progress = [];
        InlineProgress<JavaRuntimeInstallProgress> reporter = new(item =>
        {
            lock (progress)
            {
                progress.Add(item);
            }
        });

        InstalledJavaRuntime installed = await JavaDownload.InstallAsync(Component, _gameRoot, reporter);

        string runtimeBase = JavaDownload.GetRuntimeDirectory(_gameRoot);
        string target = Path.Combine(runtimeBase, Component, JavaDownload.PlatformKey);
        Assert.Equal(target, installed.DirectoryPath);
        Assert.Equal(Component, installed.Component);
        Assert.Equal(JavaDownload.PlatformKey, installed.Platform);
        Assert.True(File.Exists(installed.JavaExecutablePath));

        foreach (FixtureFile file in fixture.Files)
        {
            Assert.Equal(Hex(file.Content), Hex(await File.ReadAllBytesAsync(Path.Combine(target, file.Path))));
            Assert.Equal(1, handler.Count(fixture.FileUrls[file.Path]));
            string cached = Path.Combine(runtimeBase, ".mofu-cache", "files", file.Sha1);
            Assert.True(File.Exists(cached), "校验通过的文件应写入内容寻址缓存：" + file.Path);
            Assert.Equal(Hex(file.Content), Hex(await File.ReadAllBytesAsync(cached)));
        }

        Assert.Equal(1, handler.Count(fixture.AllManifestUrl));
        Assert.Equal(1, handler.Count(fixture.ManifestUrl));

        string marker = await File.ReadAllTextAsync(Path.Combine(target, ".mofu-java-runtime.json"));
        Assert.Contains(fixture.ManifestSha1, marker);

        string componentDirectory = Path.Combine(runtimeBase, Component);
        Assert.Equal(
            JavaDownload.PlatformKey,
            Path.GetFileName(Assert.Single(Directory.EnumerateDirectories(componentDirectory))));

        IReadOnlyList<InstalledJavaRuntime> detected = await JavaDownload.GetInstalledRuntimesAsync(_gameRoot);
        InstalledJavaRuntime only = Assert.Single(detected);
        Assert.Equal(target, only.DirectoryPath);
        Assert.Equal(Component, only.Component);

        JavaRuntimeInstallProgress last;
        lock (progress)
        {
            Assert.NotEmpty(progress);
            last = progress[^1];
        }

        Assert.Equal("安装完成", last.Phase);
        Assert.Equal(3, last.FilesDone);
        Assert.Equal(3, last.FilesTotal);
    }

    [Fact]
    public async Task Install_prefers_mirror_and_falls_back_to_official_per_resource()
    {
        RuntimeFixture fixture = new();
        string mirrorAll = "https://mirror.example/v1/products/java-runtime/2ec0cc96c44e5a76b9c8b7c39df7210883d12871/all.json";
        string mirrorManifest = $"https://mirror.example/v1/packages/{fixture.ManifestSha1}/{Component}.json";
        string mirrorHello = MirrorDataUrl(fixture, "lib/hello.txt");
        string mirrorJava = MirrorDataUrl(fixture, "bin/java");
        string officialHello = fixture.FileUrls["lib/hello.txt"];
        string officialJava = fixture.FileUrls["bin/java"];

        using RecordingHandler handler = new(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == mirrorAll)
            {
                return Status(HttpStatusCode.ServiceUnavailable);
            }

            if (url == mirrorManifest)
            {
                return Status(HttpStatusCode.Forbidden);
            }

            if (url == mirrorHello)
            {
                return Bytes(fixture.File("lib/hello.txt").Content);
            }

            if (url == mirrorJava)
            {
                // 镜像缺少该对象：下载器重试后应自动切换到官方候选。
                return Status(HttpStatusCode.NotFound);
            }

            return RouteFixture(fixture, request);
        });
        UseHandler(handler);
        DownloadSourceProvider.SetActive(TestMirror);
        DownloadSourceProvider.SetFallback(DownloadSources.Official);

        InstalledJavaRuntime installed = await JavaDownload.InstallAsync(Component, _gameRoot);

        string target = Path.Combine(JavaDownload.GetRuntimeDirectory(_gameRoot), Component, JavaDownload.PlatformKey);
        Assert.Equal(target, installed.DirectoryPath);
        foreach (FixtureFile file in fixture.Files)
        {
            Assert.Equal(Hex(file.Content), Hex(await File.ReadAllBytesAsync(Path.Combine(target, file.Path))));
        }

        Assert.Equal(1, handler.Count(mirrorAll));
        Assert.Equal(1, handler.Count(JavaDownload.DefaultAllManifestUrl));
        Assert.Equal(1, handler.Count(mirrorManifest));
        Assert.Equal(1, handler.Count(fixture.ManifestUrl));
        Assert.Equal(1, handler.Count(mirrorHello));
        Assert.Equal(0, handler.Count(officialHello));
        Assert.True(handler.Count(mirrorJava) >= 1, "应先尝试镜像的对象地址");
        Assert.Equal(1, handler.Count(officialJava));
    }

    [Fact]
    public async Task Manifest_cache_revalidates_with_etag_and_falls_back_to_stale_cache_or_offline_copy()
    {
        RuntimeFixture fixture = new();
        using RecordingHandler handler = new(request =>
        {
            if (request.RequestUri!.AbsoluteUri == fixture.AllManifestUrl)
            {
                string? etag = request.Headers.IfNoneMatch.FirstOrDefault()?.ToString();
                return etag == "\"all-v1\""
                    ? new HttpResponseMessage(HttpStatusCode.NotModified)
                    : JsonBytes(fixture.AllManifestBytes, "\"all-v1\"");
            }

            return RouteFixture(fixture, request);
        });
        UseHandler(handler);

        IReadOnlyList<MojangJavaRuntime> first = await JavaDownload.GetAvailableAsync();
        MojangJavaRuntime runtime = Assert.Single(first);
        Assert.Equal(Component, runtime.Component);
        Assert.Equal(21, runtime.MajorVersion);
        Assert.Equal(fixture.ManifestSha1, runtime.ManifestSha1);
        Assert.Equal(1, handler.Count(fixture.AllManifestUrl));

        // 模拟重启（清内存缓存）：磁盘缓存仍新鲜期内应带 ETag 复核；304 后继续使用缓存正文。
        JavaDownload.ClearMemoryCacheForTests();
        IReadOnlyList<MojangJavaRuntime> second = await JavaDownload.GetAvailableAsync();
        Assert.Single(second);
        Assert.Equal(2, handler.Count(fixture.AllManifestUrl));
        Assert.Equal(
            "\"all-v1\"",
            handler.Requests.Last(request => request.Url == fixture.AllManifestUrl).IfNoneMatch);

        // 离线模式：只读缓存，不发起任何网络请求。
        JavaDownload.ClearMemoryCacheForTests();
        int requestedBeforeOffline = handler.Requests.Count;
        IReadOnlyList<MojangJavaRuntime> offline = await JavaDownload.GetAvailableAsync(offline: true);
        Assert.Single(offline);
        Assert.Equal(requestedBeforeOffline, handler.Requests.Count);

        // 在线但服务全部失败：允许回退到仍能通过校验的旧缓存。
        JavaDownload.ClearMemoryCacheForTests();
        using RecordingHandler down = new(_ => Status(HttpStatusCode.ServiceUnavailable));
        UseHandler(down);
        IReadOnlyList<MojangJavaRuntime> stale = await JavaDownload.GetAvailableAsync();
        Assert.Single(stale);
        Assert.Equal(1, down.Count(fixture.AllManifestUrl));

        // 缓存被清空后离线查询必须明确失败，且仍不得访问网络。
        JavaDownload.InvalidateCache();
        JavaDownload.ClearMemoryCacheForTests();
        int downRequestsBefore = down.Requests.Count;
        InvalidOperationException offlineError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            JavaDownload.GetAvailableAsync(offline: true));
        Assert.Contains("离线模式下没有可用的 Java 下载缓存", offlineError.Message);
        Assert.Equal(downRequestsBefore, down.Requests.Count);
    }

    [Fact]
    public async Task Offline_install_rehydrates_from_file_cache_and_does_not_touch_network()
    {
        RuntimeFixture fixture = new();
        using RecordingHandler handler = new(request => RouteFixture(fixture, request));
        UseHandler(handler);

        InstalledJavaRuntime first = await JavaDownload.InstallAsync(Component, _gameRoot);
        string target = first.DirectoryPath;
        Directory.Delete(target, recursive: true);

        JavaDownload.ClearMemoryCacheForTests();
        int requestsBeforeOffline = handler.Requests.Count;
        InstalledJavaRuntime restored = await JavaDownload.InstallAsync(Component, _gameRoot, offline: true);

        Assert.Equal(target, restored.DirectoryPath);
        Assert.Equal(requestsBeforeOffline, handler.Requests.Count);
        foreach (FixtureFile file in fixture.Files)
        {
            Assert.Equal(Hex(file.Content), Hex(await File.ReadAllBytesAsync(Path.Combine(target, file.Path))));
        }

        // 完全没有缓存时离线安装必须明确失败，且不发起网络请求。
        string otherGameRoot = Path.Combine(_root, "game-offline-empty");
        Directory.CreateDirectory(otherGameRoot);
        string otherCacheRoot = Path.Combine(_root, "cache-offline-empty");
        Directory.CreateDirectory(otherCacheRoot);
        JavaDownloadCache.SharedRootOverrideForTests = otherCacheRoot;
        JavaDownload.InvalidateCache();
        JavaDownloadCache.SharedRootOverrideForTests = otherCacheRoot;
        int requestsBeforeEmpty = handler.Requests.Count;

        InvalidOperationException offlineError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            JavaDownload.InstallAsync(Component, otherGameRoot, offline: true));

        Assert.Contains("离线模式下没有可用的 Java 下载缓存", offlineError.Message);
        Assert.Equal(requestsBeforeEmpty, handler.Requests.Count);
        Assert.False(Directory.Exists(Path.Combine(JavaDownload.GetRuntimeDirectory(otherGameRoot), Component, JavaDownload.PlatformKey)));
    }

    [Fact]
    public async Task Failed_overwrite_keeps_previous_runtime_intact_and_leaves_no_staging_or_backup()
    {
        RuntimeFixture fixture = new();
        using RecordingHandler handler = new(request => RouteFixture(fixture, request));
        UseHandler(handler);
        InstalledJavaRuntime first = await JavaDownload.InstallAsync(Component, _gameRoot);
        string target = first.DirectoryPath;
        string componentDirectory = Path.Combine(JavaDownload.GetRuntimeDirectory(_gameRoot), Component);
        string oldMarker = await File.ReadAllTextAsync(Path.Combine(target, ".mofu-java-runtime.json"));
        string oldManifestSha1 = fixture.ManifestSha1;

        // 新清单把 hello.txt 的 SHA-1 改成不匹配值：服务器仍返回旧正文，新安装必然校验失败。
        fixture.File("lib/hello.txt").DeclaredSha1 = new string('0', 40);
        fixture.Rebuild();
        Assert.NotEqual(oldManifestSha1, fixture.ManifestSha1);
        JavaDownload.ClearMemoryCacheForTests();

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            JavaDownload.InstallAsync(Component, _gameRoot));

        Assert.Contains("下载失败", error.Message);
        Assert.Equal(Hex(fixture.File("lib/hello.txt").Content), Hex(await File.ReadAllBytesAsync(Path.Combine(target, "lib/hello.txt"))));
        Assert.Equal(oldMarker, await File.ReadAllTextAsync(Path.Combine(target, ".mofu-java-runtime.json")));
        Assert.Contains(oldManifestSha1, oldMarker);
        Assert.Equal(
            JavaDownload.PlatformKey,
            Path.GetFileName(Assert.Single(Directory.EnumerateDirectories(componentDirectory))));
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(_gameRoot),
            directory => Path.GetFileName(directory).StartsWith(".mofu-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reinstall_repairs_corrupted_installed_file_and_corrupted_file_cache()
    {
        RuntimeFixture fixture = new();
        using RecordingHandler handler = new(request => RouteFixture(fixture, request));
        UseHandler(handler);
        InstalledJavaRuntime first = await JavaDownload.InstallAsync(Component, _gameRoot);
        string target = first.DirectoryPath;
        string runtimeBase = JavaDownload.GetRuntimeDirectory(_gameRoot);
        FixtureFile hello = fixture.File("lib/hello.txt");
        string targetHello = Path.Combine(target, "lib", "hello.txt");
        string cachedHello = Path.Combine(runtimeBase, ".mofu-cache", "files", hello.Sha1);
        Assert.True(File.Exists(cachedHello));

        byte[] corrupt = (byte[])hello.Content.Clone();
        corrupt[0] ^= 0xFF;
        await File.WriteAllBytesAsync(targetHello, corrupt);
        await File.WriteAllBytesAsync(cachedHello, corrupt);

        JavaDownload.ClearMemoryCacheForTests();
        InstalledJavaRuntime second = await JavaDownload.InstallAsync(Component, _gameRoot);

        Assert.Equal(target, second.DirectoryPath);
        Assert.Equal(Hex(hello.Content), Hex(await File.ReadAllBytesAsync(targetHello)));
        Assert.Equal(Hex(hello.Content), Hex(await File.ReadAllBytesAsync(cachedHello)));
        Assert.Equal(2, handler.Count(fixture.FileUrls["lib/hello.txt"]));
        Assert.Equal(1, handler.Count(fixture.FileUrls["bin/java.exe"]));
    }

    // ------------------------------------------------------------------
    // 供应商 JDK：元数据校验过滤、镜像直连、包缓存、离线与陈旧回退
    // ------------------------------------------------------------------

    [Fact]
    public async Task Vendor_zulu_query_filters_unverified_candidates_and_normalizes_sha256()
    {
        byte[] zip21 = CreateJdkZip("zulu21.0.5-ca-jdk21.0.5-win_x64");
        byte[] zip8 = CreateJdkZip("zulu8.0.442-ca-jdk8.0.442-win_x64");
        string sha21 = Hex(SHA256.HashData(zip21));
        string sha8 = Hex(SHA256.HashData(zip8));
        string zulu21Url = "https://cdn.azul.com/zulu/bin/zulu21.0.5-ca-jdk21.0.5-win_x64.zip";
        string zulu8Url = "https://cdn.azul.com/zulu/bin/zulu8.0.442-ca-jdk8.0.442-win_x64.zip";

        using RecordingHandler handler = new(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (!url.StartsWith("https://api.azul.com/metadata/v1/zulu/packages/", StringComparison.Ordinal))
            {
                return Status(HttpStatusCode.NotFound);
            }

            if (url.Contains("java_version=21&", StringComparison.Ordinal))
            {
                return JsonBytes(JsonSerializer.SerializeToUtf8Bytes(new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["download_url"] = zulu21Url,
                        ["name"] = "zulu21.0.5-ca-jdk21.0.5-win_x64.zip",
                        ["sha256_hash"] = sha21.ToUpperInvariant(),
                        ["size"] = zip21.Length,
                    },
                }));
            }

            if (url.Contains("java_version=8&", StringComparison.Ordinal))
            {
                return JsonBytes(JsonSerializer.SerializeToUtf8Bytes(new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["download_url"] = zulu8Url,
                        ["name"] = "zulu8.0.442-ca-jdk8.0.442-win_x64.zip",
                        ["sha256_hash"] = sha8,
                        ["size"] = zip8.Length,
                    },
                }));
            }

            if (url.Contains("java_version=17&", StringComparison.Ordinal))
            {
                // 元数据缺少 sha256_hash：不能作为候选。
                return JsonBytes(Encoding.UTF8.GetBytes(
                    "[{\"download_url\":\"https://cdn.azul.com/zulu/bin/zulu17.zip\",\"name\":\"zulu17-ca-jdk17.0.9-win_x64.zip\",\"size\":10}]"));
            }

            if (url.Contains("java_version=11&", StringComparison.Ordinal))
            {
                // 摘要格式非法（非十六进制）：同样过滤。
                return JsonBytes(JsonSerializer.SerializeToUtf8Bytes(new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["download_url"] = "https://cdn.azul.com/zulu/bin/zulu11.zip",
                        ["name"] = "zulu11-ca-jdk11.0.20-win_x64.zip",
                        ["sha256_hash"] = new string('z', 64),
                        ["size"] = 10,
                    },
                }));
            }

            return JsonBytes(Encoding.UTF8.GetBytes("[]"));
        });
        UseHandler(handler);

        IReadOnlyList<VendorJavaCandidate> candidates = await VendorJavaInstaller.QueryAvailableVersionsAsync(VendorJavaKind.Zulu);

        Assert.Equal(2, candidates.Count);
        VendorJavaCandidate candidate21 = Assert.Single(candidates, candidate => candidate.MajorVersion == 21);
        Assert.Equal(VendorJavaKind.Zulu, candidate21.Vendor);
        Assert.Equal("21.0.5", candidate21.BuildVersion);
        Assert.Equal(zulu21Url, candidate21.DownloadUrl);
        Assert.Equal(sha21, candidate21.Sha256);
        Assert.Equal(zip21.Length, candidate21.SizeBytes);

        VendorJavaCandidate candidate8 = Assert.Single(candidates, candidate => candidate.MajorVersion == 8);
        Assert.Equal("8.0.442", candidate8.BuildVersion);
        Assert.Equal(zulu8Url, candidate8.DownloadUrl);
        Assert.Equal(sha8, candidate8.Sha256);

        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal(0, handler.CountContaining("cdn.azul.com"));
    }

    [Fact]
    public async Task Vendor_zulu_install_verifies_extracts_caches_and_survives_offline_or_stale_metadata()
    {
        byte[] zip21 = CreateJdkZip("zulu21.0.5-ca-jdk21.0.5-win_x64");
        byte[] zip8 = CreateJdkZip("zulu8.0.442-ca-jdk8.0.442-win_x64");
        string sha21 = Hex(SHA256.HashData(zip21));
        string sha8 = Hex(SHA256.HashData(zip8));
        string zulu21Url = "https://cdn.azul.com/zulu/bin/zulu21.0.5-ca-jdk21.0.5-win_x64.zip";
        string zulu8Url = "https://cdn.azul.com/zulu/bin/zulu8.0.442-ca-jdk8.0.442-win_x64.zip";

        using RecordingHandler handler = new(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://api.azul.com/metadata/v1/zulu/packages/", StringComparison.Ordinal))
            {
                if (url.Contains("java_version=21&", StringComparison.Ordinal))
                {
                    return JsonBytes(JsonSerializer.SerializeToUtf8Bytes(new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["download_url"] = zulu21Url,
                            ["name"] = "zulu21.0.5-ca-jdk21.0.5-win_x64.zip",
                            ["sha256_hash"] = sha21,
                            ["size"] = zip21.Length,
                        },
                    }));
                }

                if (url.Contains("java_version=8&", StringComparison.Ordinal))
                {
                    return JsonBytes(JsonSerializer.SerializeToUtf8Bytes(new object[]
                    {
                        new Dictionary<string, object>
                        {
                            ["download_url"] = zulu8Url,
                            ["name"] = "zulu8.0.442-ca-jdk8.0.442-win_x64.zip",
                            ["sha256_hash"] = sha8,
                            ["size"] = zip8.Length,
                        },
                    }));
                }

                return JsonBytes(Encoding.UTF8.GetBytes("[]"));
            }

            if (url == zulu21Url)
            {
                return Bytes(zip21);
            }

            return Status(HttpStatusCode.NotFound);
        });
        UseHandler(handler);

        IReadOnlyList<VendorJavaCandidate> candidates = await VendorJavaInstaller.QueryAvailableVersionsAsync(VendorJavaKind.Zulu);
        VendorJavaCandidate candidate = Assert.Single(candidates, item => item.MajorVersion == 21);
        VendorJavaInstaller installer = new(_gameRoot);

        VendorJavaRuntime runtime = await installer.InstallCandidateAsync(candidate);

        string runtimeRoot = VendorJavaInstaller.GetRuntimeDirectory(_gameRoot);
        string target = Path.Combine(runtimeRoot, "java-zulu-21");
        Assert.Equal(target, runtime.DirectoryPath);
        Assert.Equal(VendorJavaKind.Zulu, runtime.Vendor);
        Assert.True(File.Exists(Path.Combine(target, "bin", "java.exe")));
        Assert.True(File.Exists(Path.Combine(target, "release")));
        Assert.Equal(1, handler.Count(zulu21Url));
        Assert.Equal(0, handler.CountContaining("mojang.com"));

        string cachedPackage = Path.Combine(runtimeRoot, VendorJavaInstaller.PackageCacheDirectoryName, "packages", sha21 + ".zip");
        Assert.True(File.Exists(cachedPackage), "安装包应进入 SHA-256 内容寻址缓存");
        Assert.Equal(Hex(zip21), Hex(await File.ReadAllBytesAsync(cachedPackage)));

        VendorJavaRuntime only = Assert.Single(VendorJavaInstaller.GetInstalledRuntimes(_gameRoot));
        Assert.Equal(target, only.DirectoryPath);
        Assert.Equal(VendorJavaKind.Zulu, only.Vendor);

        // 再次安装命中安装包缓存：不重复下载、不残留暂存 / 备份目录与下载临时包。
        VendorJavaRuntime reinstalled = await installer.InstallCandidateAsync(candidate);
        Assert.Equal(target, reinstalled.DirectoryPath);
        Assert.Equal(1, handler.Count(zulu21Url));
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(runtimeRoot),
            directory => Path.GetFileName(directory).StartsWith(".java-", StringComparison.Ordinal));
        Assert.DoesNotContain(
            Directory.EnumerateFiles(runtimeRoot),
            file => Path.GetFileName(file).StartsWith(".java-", StringComparison.Ordinal));
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(_gameRoot),
            directory => Path.GetFileName(directory).StartsWith(".java-backup-", StringComparison.Ordinal));
        Assert.Single(VendorJavaInstaller.GetInstalledRuntimes(_gameRoot));

        // 离线查询：只读磁盘缓存，绝不发起网络请求，仍能给出已验证摘要的候选。
        int requestsAfterInstall = handler.Requests.Count;
        IReadOnlyList<VendorJavaCandidate> offlineCandidates = await VendorJavaInstaller.QueryAvailableVersionsAsync(
            VendorJavaKind.Zulu, offline: true);
        Assert.Equal(2, offlineCandidates.Count);
        Assert.Equal(requestsAfterInstall, handler.Requests.Count);

        // 在线查询但元数据服务故障：回退到陈旧的、仍能解析出有效校验值的缓存。
        using RecordingHandler down = new(_ => Status(HttpStatusCode.ServiceUnavailable));
        UseHandler(down);
        IReadOnlyList<VendorJavaCandidate> staleCandidates = await VendorJavaInstaller.QueryAvailableVersionsAsync(VendorJavaKind.Zulu);
        Assert.Equal(2, staleCandidates.Count);
        Assert.Equal(5, down.Requests.Count);
    }

    [Theory]
    [InlineData("https://cdn.azul.com/zulu/bin/zulu21.0.5-ca-jdk21.0.5-win_x64.zip", "zip")]
    [InlineData("https://cdn.azul.com/zulu/bin/zulu21.0.5-ca-jdk21.0.5-linux_x64.tar.gz", "tar.gz")]
    [InlineData("https://cdn.azul.com/zulu/bin/zulu21.0.5-ca-jdk21.0.5-linux_x64.tgz", "tar.gz")]
    [InlineData("https://cdn.azul.com/zulu/bin/zulu21.0.5-ca-jdk21.0.5-win_x64.zip?token=abc", "zip")]
    public void Vendor_archive_extension_follows_download_url(string url, string expected)
    {
        Assert.Equal(expected, VendorJavaInstaller.ResolveArchiveExtension(url, VendorJavaKind.Zulu));
    }

    [Fact]
    public async Task Vendor_offline_query_without_cache_fails_explicitly_and_never_hits_network()
    {
        using RecordingHandler handler = new(_ => Status(HttpStatusCode.ServiceUnavailable));
        UseHandler(handler);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            VendorJavaInstaller.QueryAvailableVersionsAsync(VendorJavaKind.Zulu, offline: true));

        Assert.Contains("离线模式", error.Message);
        Assert.Contains("没有可用的", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Vendor_temurin_query_keeps_only_candidates_with_valid_checksum()
    {
        byte[] zip = CreateJdkZip("jdk-21.0.5+11");
        string sha = Hex(SHA256.HashData(zip));
        string packageUrl = "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.5%2B11/OpenJDK21U-jdk_x64_windows_hotspot_21.0.5_11.zip";

        using RecordingHandler handler = new(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (!url.StartsWith("https://api.adoptium.net/v3/assets/latest/", StringComparison.Ordinal))
            {
                return Status(HttpStatusCode.NotFound);
            }

            if (url.Contains("/assets/latest/21/hotspot?", StringComparison.Ordinal))
            {
                return JsonBytes(JsonSerializer.SerializeToUtf8Bytes(new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["binary"] = new Dictionary<string, object>
                        {
                            ["package"] = new Dictionary<string, object>
                            {
                                ["link"] = packageUrl,
                                ["checksum"] = sha.ToUpperInvariant(),
                                ["size"] = zip.Length,
                            },
                            ["version"] = new Dictionary<string, object>
                            {
                                ["semver"] = "21.0.5+11",
                            },
                        },
                    },
                }));
            }

            if (url.Contains("/assets/latest/17/hotspot?", StringComparison.Ordinal))
            {
                // 缺少 checksum：整个候选被丢弃。
                return JsonBytes(Encoding.UTF8.GetBytes(
                    "[{\"binary\":{\"package\":{\"link\":\"https://github.com/adoptium/temurin17.zip\",\"size\":10},\"version\":{\"semver\":\"17.0.9+9\"}}}]"));
            }

            return JsonBytes(Encoding.UTF8.GetBytes("[]"));
        });
        UseHandler(handler);

        IReadOnlyList<VendorJavaCandidate> candidates = await VendorJavaInstaller.QueryAvailableVersionsAsync(VendorJavaKind.Temurin);

        VendorJavaCandidate candidate = Assert.Single(candidates);
        Assert.Equal(VendorJavaKind.Temurin, candidate.Vendor);
        Assert.Equal(21, candidate.MajorVersion);
        Assert.Equal("21.0.5+11", candidate.BuildVersion);
        Assert.Equal(packageUrl, candidate.DownloadUrl);
        Assert.Equal(sha, candidate.Sha256);
        Assert.Equal(zip.Length, candidate.SizeBytes);
        Assert.Equal(0, handler.CountContaining("github.com"));
        Assert.Equal(5, handler.Requests.Count);
    }

    [Fact]
    public async Task Vendor_oracle_is_disabled_and_never_installed_without_checksum()
    {
        using RecordingHandler handler = new(_ => Status(HttpStatusCode.ServiceUnavailable));
        UseHandler(handler);

        InvalidOperationException queryError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            VendorJavaInstaller.QueryAvailableVersionsAsync(VendorJavaKind.Oracle));
        Assert.Equal(VendorJavaInstaller.OracleChecksumUnavailableMessage, queryError.Message);
        Assert.Empty(handler.Requests);

        VendorJavaInstaller installer = new(_gameRoot);
        VendorJavaCandidate oracleCandidate = new(
            VendorJavaKind.Oracle,
            21,
            "latest",
            "https://download.oracle.com/java/21/latest/jdk-21_windows-x64_bin.zip",
            Sha256: null,
            SizeBytes: 0);
        InvalidDataException installError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.InstallCandidateAsync(oracleCandidate));
        Assert.Equal(VendorJavaInstaller.OracleChecksumUnavailableMessage, installError.Message);
        Assert.Empty(handler.Requests);
        Assert.False(Directory.Exists(Path.Combine(VendorJavaInstaller.GetRuntimeDirectory(_gameRoot), "java-oracle-21")));
    }

    [Fact]
    public async Task Vendor_install_rejects_missing_invalid_or_insecure_candidate_before_network()
    {
        using RecordingHandler handler = new(_ => Status(HttpStatusCode.ServiceUnavailable));
        UseHandler(handler);
        VendorJavaInstaller installer = new(_gameRoot);

        VendorJavaCandidate valid = new(
            VendorJavaKind.Zulu,
            21,
            "21.0.5",
            "https://cdn.azul.com/zulu/bin/zulu21.0.5-ca-jdk21.0.5-win_x64.zip",
            new string('a', 64),
            16);

        foreach (string? badSha in new[] { null, string.Empty, "not-a-sha", new string('a', 63), new string('g', 64) })
        {
            VendorJavaCandidate candidate = valid with { Sha256 = badSha };
            InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                installer.InstallCandidateAsync(candidate));
            Assert.Contains("SHA-256", error.Message);
        }

        InvalidDataException insecureError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.InstallCandidateAsync(valid with { DownloadUrl = "http://cdn.azul.com/zulu/bin/zulu21.0.5.zip" }));
        Assert.Contains("HTTPS", insecureError.Message);

        Assert.Empty(handler.Requests);
        Assert.False(Directory.Exists(Path.Combine(VendorJavaInstaller.GetRuntimeDirectory(_gameRoot), "java-zulu-21")));
    }

    [Fact]
    public async Task Vendor_install_rejects_package_with_mismatched_sha256_and_stores_nothing()
    {
        byte[] zip = CreateJdkZip("zulu21.0.5-ca-jdk21.0.5-win_x64");
        string wrongSha = Hex(SHA256.HashData(Encoding.UTF8.GetBytes("a different package")));
        VendorJavaCandidate candidate = new(
            VendorJavaKind.Zulu,
            21,
            "21.0.5",
            "https://cdn.azul.com/zulu/bin/zulu21.0.5-ca-jdk21.0.5-win_x64.zip",
            wrongSha,
            zip.Length);

        using RecordingHandler handler = new(request =>
            request.RequestUri!.AbsoluteUri == candidate.DownloadUrl
                ? Bytes(zip)
                : Status(HttpStatusCode.NotFound));
        UseHandler(handler);
        VendorJavaInstaller installer = new(_gameRoot);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            installer.InstallCandidateAsync(candidate));

        Assert.Contains("下载失败", error.Message);
        Assert.Equal(3, handler.Count(candidate.DownloadUrl));

        string runtimeRoot = VendorJavaInstaller.GetRuntimeDirectory(_gameRoot);
        Assert.False(Directory.Exists(Path.Combine(runtimeRoot, "java-zulu-21")));
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(runtimeRoot),
            directory => Path.GetFileName(directory).StartsWith(".java-", StringComparison.Ordinal));
        string packages = Path.Combine(runtimeRoot, VendorJavaInstaller.PackageCacheDirectoryName, "packages");
        Assert.False(Directory.Exists(packages) && Directory.EnumerateFiles(packages).Any());
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(_gameRoot),
            directory => Path.GetFileName(directory).StartsWith(".java-backup-", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------
    // 测试夹具
    // ------------------------------------------------------------------

    private static HttpResponseMessage RouteFixture(RuntimeFixture fixture, HttpRequestMessage request)
    {
        string url = request.RequestUri!.AbsoluteUri;
        if (url == fixture.AllManifestUrl)
        {
            return JsonBytes(fixture.AllManifestBytes);
        }

        if (url == fixture.ManifestUrl)
        {
            return JsonBytes(fixture.ManifestBytes);
        }

        if (fixture.Objects.TryGetValue(url, out byte[]? content))
        {
            return Bytes(content);
        }

        return Status(HttpStatusCode.NotFound);
    }

    private static string MirrorDataUrl(RuntimeFixture fixture, string relativePath)
    {
        const string officialHost = "https://piston-data.mojang.com";
        string officialUrl = fixture.FileUrls[relativePath];
        Assert.StartsWith(officialHost, officialUrl);
        return "https://mirror.example-data" + officialUrl[officialHost.Length..];
    }

    private static HttpResponseMessage JsonBytes(byte[] data, string? etag = null)
    {
        ByteArrayContent content = new(data);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        HttpResponseMessage response = new(HttpStatusCode.OK) { Content = content };
        if (!string.IsNullOrEmpty(etag))
        {
            response.Headers.TryAddWithoutValidation("ETag", etag);
        }

        return response;
    }

    private static HttpResponseMessage Bytes(byte[] data) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };

    private static HttpResponseMessage Status(HttpStatusCode status) =>
        new(status) { Content = new ByteArrayContent([]) };

    private static byte[] CreateJdkZip(string rootName)
    {
        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddZipEntry(archive, rootName + "/bin/java.exe", Encoding.UTF8.GetBytes("fake-java-exe"));
            AddZipEntry(archive, rootName + "/bin/java", Encoding.UTF8.GetBytes("#!/bin/sh\necho 'openjdk version \"21.0.5\"'\n"));
            AddZipEntry(archive, rootName + "/release", Encoding.UTF8.GetBytes("JAVA_VERSION=\"21.0.5\"\n"));
        }

        return stream.ToArray();
    }

    private static void AddZipEntry(ZipArchive archive, string name, byte[] content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using Stream entryStream = entry.Open();
        entryStream.Write(content);
    }

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public InlineProgress(Action<T> handler) => _handler = handler;

        public void Report(T value) => _handler(value);
    }

    private sealed record RecordedRequest(string Url, string? IfNoneMatch, string? Range);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        private readonly object _gate = new();
        private readonly List<RecordedRequest> _requests = [];

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public IReadOnlyList<RecordedRequest> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToArray();
                }
            }
        }

        public int Count(string url) => Requests.Count(request => string.Equals(request.Url, url, StringComparison.Ordinal));

        public int CountContaining(string fragment) =>
            Requests.Count(request => request.Url.Contains(fragment, StringComparison.Ordinal));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _requests.Add(new RecordedRequest(
                    request.RequestUri!.AbsoluteUri,
                    request.Headers.IfNoneMatch.FirstOrDefault()?.ToString(),
                    request.Headers.Range?.ToString()));
            }

            return Task.FromResult(_responder(request));
        }
    }

    private sealed class FixtureFile
    {
        public FixtureFile(string path, string content, bool executable)
            : this(path, Encoding.UTF8.GetBytes(content), executable)
        {
        }

        public FixtureFile(string path, byte[] content, bool executable)
        {
            Path = path;
            Content = content;
            Executable = executable;
        }

        public string Path { get; }

        public byte[] Content { get; set; }

        public bool Executable { get; set; }

        public string? DeclaredSha1 { get; set; }

        public long? DeclaredSize { get; set; }

        public string? UrlOverride { get; set; }

        public string Sha1 => DeclaredSha1 ?? Hex(SHA1.HashData(Content));

        public long Size => DeclaredSize ?? Content.LongLength;
    }

    private sealed class RuntimeFixture
    {
        private const string OfficialMetaHost = "https://piston-meta.mojang.com";
        private const string OfficialObjectHost = "https://piston-data.mojang.com";

        public RuntimeFixture()
        {
            Files =
            [
                new FixtureFile("bin/java", "#!/bin/sh\necho 'openjdk version \"21.0.5\"'\n", executable: true),
                new FixtureFile("bin/java.exe", "fake-java-exe", executable: true),
                new FixtureFile("lib/hello.txt", "hello from java runtime\n", executable: false),
            ];
            Rebuild();
        }

        public List<FixtureFile> Files { get; }

        public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> FileUrls { get; } = new(StringComparer.Ordinal);

        public byte[] ManifestBytes { get; private set; } = [];

        public byte[] AllManifestBytes { get; private set; } = [];

        public string? ManifestSha1Override { get; set; }

        public bool OmitAllManifestSha1 { get; set; }

        public string ManifestUrl => $"{OfficialMetaHost}/v1/packages/{ManifestSha1}/{Component}.json";

        public string AllManifestUrl => JavaDownload.DefaultAllManifestUrl;

        public string ManifestSha1 =>
            string.IsNullOrEmpty(ManifestSha1Override) ? Hex(SHA1.HashData(ManifestBytes)) : ManifestSha1Override;

        public FixtureFile File(string path) => Files.Single(file => file.Path == path);

        public void Rebuild()
        {
            Objects.Clear();
            FileUrls.Clear();
            Dictionary<string, object> files = new(StringComparer.Ordinal);
            foreach (FixtureFile file in Files)
            {
                string url = file.UrlOverride ?? $"{OfficialObjectHost}/v1/objects/{file.Sha1}/{System.IO.Path.GetFileName(file.Path)}";
                FileUrls[file.Path] = url;
                Objects[url] = file.Content;
                files[file.Path] = new Dictionary<string, object>
                {
                    ["type"] = "file",
                    ["executable"] = file.Executable,
                    ["downloads"] = new Dictionary<string, object>
                    {
                        ["raw"] = new Dictionary<string, object>
                        {
                            ["url"] = url,
                            ["sha1"] = file.Sha1,
                            ["size"] = file.Size,
                        },
                    },
                };
            }

            ManifestBytes = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["files"] = files });
            Dictionary<string, object> manifest = new()
            {
                ["url"] = ManifestUrl,
                ["sha1"] = ManifestSha1,
                ["size"] = ManifestBytes.Length,
            };
            if (OmitAllManifestSha1)
            {
                manifest.Remove("sha1");
            }

            AllManifestBytes = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                [JavaDownload.PlatformKey] = new Dictionary<string, object>
                {
                    [Component] = new[]
                    {
                        new Dictionary<string, object>
                        {
                            ["manifest"] = manifest,
                            ["version"] = new Dictionary<string, object>
                            {
                                ["name"] = "21.0.5",
                                ["released"] = "2024-10-15T00:00:00Z",
                            },
                        },
                    },
                },
            });
        }
    }
}
