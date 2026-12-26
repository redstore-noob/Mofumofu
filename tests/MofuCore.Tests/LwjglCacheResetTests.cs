using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download;
using MofuCore.Download.Minecraft;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// LWJGL 3.4 运行时解压缓存清理的端到端回归（真实走 <see cref="GameLaunch.LaunchAsync"/> + 真实子进程假 Java）。
/// 假 Java 在进程刚启动时探测三处缓存目录是否已不存在，随后按需重新创建缓存，模拟 LWJGL 运行期重新解压：
/// 1) 启动前预置的 &lt;nativeDirectory&gt;/lwjgl/3.4.3+4/x64/lwjgl.dll、&lt;gameDir&gt;/.lwjgl、&lt;minecraft&gt;/versions/&lt;id&gt;/.lwjgl
///    必须在 Java 进程启动前被清掉；
/// 2) 连续两次启动（第一次假 Java 重新生成缓存，第二次启动时再次断言已清掉），且不误删 native 根目录 / options.txt / 其它版本目录；
/// 3) Windows 下锁定缓存文件使清理失败时只记日志，不阻断启动，并继续清理其它候选目录。
/// 不依赖真实 Minecraft / 真实 Java / 网络。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class LwjglCacheResetTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "lwjgl-cache-reset-" + Guid.NewGuid().ToString("N"));
    private readonly DownloadSource _previousActive = DownloadSourceProvider.Active;
    private readonly DownloadSource? _previousFallback = DownloadSourceProvider.Fallback;
    private readonly HttpClient _forbiddenHttp;
    private readonly ForbiddenNetworkHandler _forbiddenHandler = new();

    public LwjglCacheResetTests()
    {
        Directory.CreateDirectory(_root);
        _forbiddenHttp = new HttpClient(_forbiddenHandler);
        DownloadSourceProvider.SetHttpForTests(_forbiddenHttp);
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(DownloadSources.Official);
    }

    public void Dispose()
    {
        try
        {
            if (GameLaunch.Shared.IsGameRunning)
            {
                GameLaunch.Shared.TryStopGame();
                Thread.Sleep(300);
            }
        }
        catch (Exception)
        {
        }

        DownloadSourceProvider.SetHttpForTests(null);
        DownloadSourceProvider.SetActive(_previousActive);
        DownloadSourceProvider.SetFallback(_previousFallback);
        _forbiddenHttp.Dispose();
        TryDeleteDirectory(_root);
    }

    // ── 1) 预置三处缓存，Java 启动前必须已被清掉 ─────────────────────────────

    [Fact]
    public async Task Launch_clears_preexisting_lwjgl_caches_before_java_process_starts()
    {
        using var fixture = new LwjglFixture(Path.Combine(_root, "preexisting"));
        // 用与 LaunchAsync 相同的公共解析步骤先拿到真实 nativeDirectory（版本 ID + 依赖指纹），
        // 这样可以把 lwjgl.dll 预置到 launch 实际会使用的那一个 natives 目录里，而不是测试自己猜路径。
        string nativeDirectory = await fixture.PrepareNativeDirectoryAsync();

        string nativeLwjglDll = Path.Combine(nativeDirectory, "lwjgl", "3.4.3+4", "x64", "lwjgl.dll");
        string nativeKeepDll = Path.Combine(nativeDirectory, "keep-native.dll");
        string gameCacheDll = Path.Combine(fixture.GameDirectory, ".lwjgl", "stale.dll");
        string gameOptions = Path.Combine(fixture.GameDirectory, "options.txt");
        string gameKeep = Path.Combine(fixture.GameDirectory, "keep-user.txt");
        string versionDirectory = Path.Combine(fixture.MinecraftDirectory, "versions", fixture.VersionId);
        string versionCacheDll = Path.Combine(versionDirectory, ".lwjgl", "stale.dll");
        string versionKeep = Path.Combine(versionDirectory, "keep-version.txt");
        string siblingVersionDll = Path.Combine(fixture.MinecraftDirectory, "versions", "other-version", ".lwjgl", "keep.dll");
        string rootKeep = Path.Combine(fixture.MinecraftDirectory, "keep-root.txt");

        WriteFile(nativeLwjglDll, "stale-native-lwjgl");
        WriteFile(nativeKeepDll, "user-native-keep");
        WriteFile(gameCacheDll, "stale-game");
        WriteFile(gameOptions, "lang:zh_cn\n");
        WriteFile(gameKeep, "user-game-keep");
        WriteFile(versionCacheDll, "stale-version");
        WriteFile(versionKeep, "user-version-keep");
        WriteFile(siblingVersionDll, "sibling-version-keep");
        WriteFile(rootKeep, "user-root-keep");

        // 前置确认预置成功，避免后面断言“不存在”只是因为根本没写进去。
        Assert.True(File.Exists(nativeLwjglDll));
        Assert.True(File.Exists(gameCacheDll));
        Assert.True(File.Exists(versionCacheDll));

        string probePath = Path.Combine(_root, "probe-preexisting.txt");
        var logs = new ConcurrentQueue<string>();
        MinecraftLaunchOptions options = fixture.CreateOptions(probePath, logs, createCache: false, nativeDirectoryHint: nativeDirectory);
        MinecraftLaunchResult result = await GameLaunch.Shared.LaunchAsync(options);
        Assert.Equal(0, await result.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Equal(Path.GetFullPath(nativeDirectory), Path.GetFullPath(result.NativeDirectory));

        // 假 Java 在进程一开始（任何游戏逻辑之前）写下的探测结果：三处缓存目录在 Java 启动时已不存在。
        Dictionary<string, string> probe = ReadProbe(probePath);
        AssertAllLwjglCachesAbsent(probe);
        Assert.Equal(Path.GetFullPath(nativeDirectory), Path.GetFullPath(ProbeValue(probe, "NATIVE_DIR")));
        Assert.Equal(Path.GetFullPath(fixture.GameDirectory), Path.GetFullPath(ProbeValue(probe, "CWD")));

        // 启动结束后缓存目录也不存在（测试脚本未重建）。
        Assert.False(Directory.Exists(Path.Combine(nativeDirectory, "lwjgl")));
        Assert.False(Directory.Exists(Path.Combine(fixture.GameDirectory, ".lwjgl")));
        Assert.False(Directory.Exists(Path.Combine(versionDirectory, ".lwjgl")));

        // 不误删用户文件 / 其它版本 / native 目录根下的其它 dll。
        Assert.Equal("user-native-keep", File.ReadAllText(nativeKeepDll));
        Assert.Equal("user-game-keep", File.ReadAllText(gameKeep));
        Assert.Equal("lang:zh_cn\n", File.ReadAllText(gameOptions));
        Assert.Equal("user-version-keep", File.ReadAllText(versionKeep));
        Assert.Equal("sibling-version-keep", File.ReadAllText(siblingVersionDll));
        Assert.Equal("user-root-keep", File.ReadAllText(rootKeep));
        // 解压缓存目录之外，launcher 仍保留自己解压的原生库本体与缓存标记。
        Assert.True(File.Exists(Path.Combine(nativeDirectory, "lwjgl.dll")));
        Assert.True(File.Exists(Path.Combine(nativeDirectory, LibraryResolver.NativeCacheMarker)));

        Assert.DoesNotContain(logs, line => line.Contains("清理 LWJGL 解压缓存失败", StringComparison.Ordinal));
        Assert.Equal(0, _forbiddenHandler.Requests);
        Assert.False(GameLaunch.Shared.IsGameRunning);
    }

    // ── 2) 每次启动都清理：第一次由假 Java 重建缓存，第二次启动时再次清掉 ──────

    [Fact]
    public async Task Every_launch_clears_lwjgl_caches_recreated_at_runtime_and_keeps_user_files()
    {
        using var fixture = new LwjglFixture(Path.Combine(_root, "every-launch"));
        string versionDirectory = Path.Combine(fixture.MinecraftDirectory, "versions", fixture.VersionId);
        string versionCache = Path.Combine(versionDirectory, ".lwjgl", "stale.dll");
        string gameOptions = Path.Combine(fixture.GameDirectory, "options.txt");
        string versionKeep = Path.Combine(versionDirectory, "keep-version.txt");
        string rootKeep = Path.Combine(fixture.MinecraftDirectory, "keep-root.txt");

        // 首次启动前：native 指纹目录尚未生成（走全新解压），但 gameDir / versions 下先放好旧版本遗留的缓存。
        WriteFile(Path.Combine(fixture.GameDirectory, ".lwjgl", "stale.dll"), "stale-game-before-first-launch");
        WriteFile(versionCache, "stale-version-before-first-launch");
        WriteFile(gameOptions, "lang:zh_cn\n");
        WriteFile(versionKeep, "user-version-keep");
        WriteFile(rootKeep, "user-root-keep");

        // ── 第一次启动 ──
        string probe1Path = Path.Combine(_root, "probe-launch-1.txt");
        var logs1 = new ConcurrentQueue<string>();
        MinecraftLaunchOptions options1 = fixture.CreateOptions(probe1Path, logs1, createCache: true);
        MinecraftLaunchResult first = await GameLaunch.Shared.LaunchAsync(options1);
        Assert.Equal(0, await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)));
        string nativeDirectory = Path.GetFullPath(first.NativeDirectory);
        Assert.StartsWith(Path.Combine(Path.GetFullPath(fixture.MinecraftDirectory), ".mofu-natives"), nativeDirectory);

        Dictionary<string, string> probe1 = ReadProbe(probe1Path);
        AssertAllLwjglCachesAbsent(probe1);
        Assert.Equal(nativeDirectory, Path.GetFullPath(ProbeValue(probe1, "NATIVE_DIR")));

        // 假 Java 模拟 LWJGL 运行期重新解压：缓存重新落盘（native 深层目录 + gameDir + versions）。
        string nativeRuntimeDll = Path.Combine(nativeDirectory, "lwjgl", "3.4.3+4", "x64", "lwjgl.dll");
        string gameRuntimeDll = Path.Combine(fixture.GameDirectory, ".lwjgl", "runtime-game.dll");
        string versionRuntimeDll = Path.Combine(versionDirectory, ".lwjgl", "runtime-version.dll");
        Assert.Equal("runtime-native-lwjgl", File.ReadAllText(nativeRuntimeDll));
        Assert.Equal("runtime-game", File.ReadAllText(gameRuntimeDll));
        Assert.Equal("runtime-version", File.ReadAllText(versionRuntimeDll));

        // ── 第二次启动前：第一次运行留下的缓存明确存在，再补一个旧式 stale 文件与用户文件 ──
        string staleExtra = Path.Combine(nativeDirectory, "lwjgl", "3.4.3+4", "x64", "stale-extra.dll");
        WriteFile(staleExtra, "stale-extra");
        string nativeRootDll = Path.Combine(nativeDirectory, "user-native-root.dll");
        WriteFile(nativeRootDll, "user-native-root-dll");
        string gameKeep2 = Path.Combine(fixture.GameDirectory, "keep-me.txt");
        WriteFile(gameKeep2, "user-game-keep-2");
        Assert.True(File.Exists(nativeRuntimeDll));
        Assert.True(File.Exists(gameRuntimeDll));
        Assert.True(File.Exists(versionRuntimeDll));

        // ── 第二次启动 ──
        string probe2Path = Path.Combine(_root, "probe-launch-2.txt");
        var logs2 = new ConcurrentQueue<string>();
        MinecraftLaunchOptions options2 = fixture.CreateOptions(probe2Path, logs2, createCache: true, nativeDirectoryHint: nativeDirectory);
        MinecraftLaunchResult second = await GameLaunch.Shared.LaunchAsync(options2);
        Assert.Equal(0, await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Equal(nativeDirectory, Path.GetFullPath(second.NativeDirectory));

        Dictionary<string, string> probe2 = ReadProbe(probe2Path);
        // 第二次启动的 Java 进程启动时，第一次运行留下的三处缓存都已被清掉。
        AssertAllLwjglCachesAbsent(probe2);
        Assert.Equal(nativeDirectory, Path.GetFullPath(ProbeValue(probe2, "NATIVE_DIR")));
        Assert.Equal(Path.GetFullPath(fixture.GameDirectory), Path.GetFullPath(ProbeValue(probe2, "CWD")));
        Assert.False(File.Exists(staleExtra));

        // 第二次运行期间假 Java 又一次重建缓存：说明探测到的“不存在”是启动前清理的结果，而非缓存从未被创建。
        Assert.Equal("runtime-native-lwjgl", File.ReadAllText(nativeRuntimeDll));
        Assert.Equal("runtime-game", File.ReadAllText(gameRuntimeDll));
        Assert.Equal("runtime-version", File.ReadAllText(versionRuntimeDll));

        // 用户文件与 native 根目录下的其它 dll 始终保留。
        Assert.Equal("user-native-root-dll", File.ReadAllText(nativeRootDll));
        Assert.Equal("user-game-keep-2", File.ReadAllText(gameKeep2));
        Assert.Equal("lang:zh_cn\n", File.ReadAllText(gameOptions));
        Assert.Equal("user-version-keep", File.ReadAllText(versionKeep));
        Assert.Equal("user-root-keep", File.ReadAllText(rootKeep));
        Assert.True(File.Exists(Path.Combine(nativeDirectory, "lwjgl.dll")));
        Assert.True(File.Exists(Path.Combine(nativeDirectory, LibraryResolver.NativeCacheMarker)));

        Assert.DoesNotContain(logs1, line => line.Contains("清理 LWJGL 解压缓存失败", StringComparison.Ordinal));
        Assert.DoesNotContain(logs2, line => line.Contains("清理 LWJGL 解压缓存失败", StringComparison.Ordinal));
        Assert.Equal(0, _forbiddenHandler.Requests);
        Assert.False(GameLaunch.Shared.IsGameRunning);
    }

    // ── 3) 清理失败只记日志，不阻断启动，且继续尝试其它候选目录（仅 Windows 可稳定模拟） ──

    [Fact]
    public async Task Cleanup_failure_is_logged_and_does_not_block_launch_or_remaining_candidates()
    {
        if (!OperatingSystem.IsWindows())
        {
            // Unix 上仍可删除被本进程打开的文件，无法用文件句柄稳定模拟 Directory.Delete 失败；该场景仅在 Windows 验证。
            return;
        }

        using var fixture = new LwjglFixture(Path.Combine(_root, "cleanup-failure"));
        string nativeDirectory = await fixture.PrepareNativeDirectoryAsync();
        string versionDirectory = Path.Combine(fixture.MinecraftDirectory, "versions", fixture.VersionId);

        // 三处都放缓存：native 与 versions 应被正常清掉；gameDir/.lwjgl 里锁住一个文件让删除抛出 IOException。
        WriteFile(Path.Combine(nativeDirectory, "lwjgl", "3.4.3+4", "x64", "lwjgl.dll"), "stale-native");
        WriteFile(Path.Combine(versionDirectory, ".lwjgl", "stale.dll"), "stale-version");
        string lockedFile = Path.Combine(fixture.GameDirectory, ".lwjgl", "locked.dll");
        WriteFile(lockedFile, "locked-by-test");
        WriteFile(Path.Combine(fixture.GameDirectory, "options.txt"), "lang:zh_cn\n");

        string probePath = Path.Combine(_root, "probe-cleanup-failure.txt");
        var logs = new ConcurrentQueue<string>();
        using (var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            MinecraftLaunchOptions options = fixture.CreateOptions(probePath, logs, createCache: false, nativeDirectoryHint: nativeDirectory);
            MinecraftLaunchResult result = await GameLaunch.Shared.LaunchAsync(options);
            Assert.Equal(0, await result.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)));
            Assert.Equal(Path.GetFullPath(nativeDirectory), Path.GetFullPath(result.NativeDirectory));

            // 清理失败被记录，同时其它候选目录仍被继续清理。
            Assert.Contains(logs, line => line.Contains("清理 LWJGL 解压缓存失败", StringComparison.Ordinal));
            Assert.Contains(logs, line => line.Contains("将继续尝试其它候选目录", StringComparison.Ordinal));

            Dictionary<string, string> probe = ReadProbe(probePath);
            Assert.Equal("1", ProbeValue(probe, "PROBE_COMPLETED"));
            Assert.Equal("0", ProbeValue(probe, "NATIVE_CACHE_EXISTS"));
            Assert.Equal("0", ProbeValue(probe, "VERSION_CACHE_EXISTS"));
            // 被锁住的目录删不掉，但 Java 进程照常启动并完成。
            Assert.Equal("1", ProbeValue(probe, "GAME_CACHE_EXISTS"));
            Assert.Equal(Path.GetFullPath(nativeDirectory), Path.GetFullPath(ProbeValue(probe, "NATIVE_DIR")));
            Assert.False(Directory.Exists(Path.Combine(nativeDirectory, "lwjgl")));
            Assert.False(Directory.Exists(Path.Combine(versionDirectory, ".lwjgl")));
            Assert.Equal("lang:zh_cn\n", File.ReadAllText(Path.Combine(fixture.GameDirectory, "options.txt")));
            Assert.Equal(0, _forbiddenHandler.Requests);
            Assert.False(GameLaunch.Shared.IsGameRunning);
        }
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────────

    private static void AssertAllLwjglCachesAbsent(IReadOnlyDictionary<string, string> probe)
    {
        Assert.Equal("1", ProbeValue(probe, "PROBE_COMPLETED"));
        Assert.Equal("0", ProbeValue(probe, "NATIVE_CACHE_EXISTS"));
        Assert.Equal("0", ProbeValue(probe, "NATIVE_SENTINEL_EXISTS"));
        Assert.Equal("0", ProbeValue(probe, "GAME_CACHE_EXISTS"));
        Assert.Equal("0", ProbeValue(probe, "GAME_SENTINEL_EXISTS"));
        Assert.Equal("0", ProbeValue(probe, "VERSION_CACHE_EXISTS"));
        Assert.Equal("0", ProbeValue(probe, "VERSION_SENTINEL_EXISTS"));
    }

    private static string ProbeValue(IReadOnlyDictionary<string, string> probe, string key)
    {
        Assert.True(probe.TryGetValue(key, out string? value), "探测文件缺少字段：" + key);
        return value!;
    }

    private static Dictionary<string, string> ReadProbe(string path)
    {
        Assert.True(File.Exists(path), "假 Java 没有写出启动时探测结果：" + path);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
        {
            int equals = line.IndexOf('=');
            if (equals > 0)
            {
                values[line[..equals]] = line[(equals + 1)..];
            }
        }

        return values;
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class ForbiddenNetworkHandler : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            throw new InvalidOperationException("端到端启动测试禁止网络访问：" + request.RequestUri);
        }
    }

    /// <summary>最小可启动实例夹具：版本 JSON + 依赖库 jar + 原生库 jar + 客户端 jar + 假 Java 脚本（探测/重建 LWJGL 缓存）。</summary>
    private sealed class LwjglFixture : IDisposable
    {
        private readonly string _root;

        public string MinecraftDirectory { get; }
        public string GameDirectory { get; }
        public string VersionId => "lwjgl-cache-e2e";
        public string FakeJavaPath { get; }
        public string WrapperCommand { get; }
        public string DemoJarPath { get; }
        public string ClientJarPath { get; }
        public string NativeJarPath { get; }

        public LwjglFixture(string root)
        {
            _root = root;
            MinecraftDirectory = Path.GetFullPath(Path.Combine(root, "minecraft"));
            GameDirectory = Path.GetFullPath(Path.Combine(root, "instances", "e2e-instance"));
            Directory.CreateDirectory(MinecraftDirectory);
            Directory.CreateDirectory(GameDirectory);

            string osName = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            string classifier = "natives-" + osName;

            byte[] demoBytes = BuildZip(("demo.txt", Encoding.UTF8.GetBytes("demo library")));
            byte[] clientBytes = BuildZip(("client.txt", Encoding.UTF8.GetBytes("client jar")));
            byte[] nativeBytes = BuildZip(
                ("lwjgl.dll", Encoding.UTF8.GetBytes("native-lwjgl-binary")),
                ("sub/helper.dll", Encoding.UTF8.GetBytes("native-helper-binary")),
                ("META-INF/MANIFEST.MF", Encoding.UTF8.GetBytes("Manifest-Version: 1.0")));

            string libraryRoot = Path.Combine(MinecraftDirectory, "libraries");
            string demoRelative = "com/example/demo/1.0/demo-1.0.jar";
            string nativeRelative = "org/lwjgl/lwjgl-platform/3.4.3/lwjgl-platform-3.4.3-" + classifier + ".jar";
            DemoJarPath = WriteBinary(Path.Combine(libraryRoot, demoRelative.Replace('/', Path.DirectorySeparatorChar)), demoBytes);
            NativeJarPath = WriteBinary(Path.Combine(libraryRoot, nativeRelative.Replace('/', Path.DirectorySeparatorChar)), nativeBytes);
            string versionDirectory = Path.Combine(MinecraftDirectory, "versions", VersionId);
            ClientJarPath = WriteBinary(Path.Combine(versionDirectory, VersionId + ".jar"), clientBytes);

            string versionJson = JsonSerializer.Serialize(new
            {
                id = VersionId,
                type = "release",
                mainClass = "net.minecraft.client.main.Main",
                assets = "17",
                libraries = new object[]
                {
                    new
                    {
                        name = "com.example:demo:1.0",
                        downloads = new
                        {
                            artifact = new
                            {
                                path = demoRelative,
                                url = "https://libraries.minecraft.net/" + demoRelative,
                                sha1 = Sha1(demoBytes),
                                size = demoBytes.Length,
                            },
                        },
                    },
                    new
                    {
                        name = "org.lwjgl:lwjgl-platform:3.4.3",
                        natives = new Dictionary<string, string> { [osName] = classifier },
                        extract = new { exclude = new[] { "META-INF/" } },
                        downloads = new
                        {
                            classifiers = new Dictionary<string, object>
                            {
                                [classifier] = new
                                {
                                    path = nativeRelative,
                                    url = "https://libraries.minecraft.net/" + nativeRelative,
                                    sha1 = Sha1(nativeBytes),
                                    size = nativeBytes.Length,
                                },
                            },
                        },
                    },
                },
                downloads = new
                {
                    client = new
                    {
                        url = "https://piston-data.mojang.com/v1/objects/aa/lwjgl-cache-e2e.jar",
                        sha1 = Sha1(clientBytes),
                        size = clientBytes.Length,
                    },
                },
                arguments = new
                {
                    jvm = new[]
                    {
                        "-Djava.library.path=${natives_directory}",
                        "-Dminecraft.launcher.brand=${launcher_name}",
                        "-Dminecraft.launcher.version=${launcher_version}",
                        "-cp",
                        "${classpath}",
                    },
                    game = new[]
                    {
                        "--username", "${auth_player_name}",
                        "--version", "${version_name}",
                        "--gameDir", "${game_directory}",
                        "--assetsDir", "${assets_root}",
                        "--assetIndex", "${assets_index_name}",
                        "--uuid", "${auth_uuid}",
                        "--accessToken", "${auth_access_token}",
                        "--userType", "${user_type}",
                        "--versionType", "${version_type}",
                        "--clientId", "${clientid}",
                        "--xuid", "${auth_xuid}",
                        "--userProperties", "${user_properties}",
                    },
                },
            });
            Directory.CreateDirectory(versionDirectory);
            File.WriteAllText(Path.Combine(versionDirectory, VersionId + ".json"), versionJson, new UTF8Encoding(false));

            if (OperatingSystem.IsWindows())
            {
                FakeJavaPath = Path.Combine(root, "fake-java.cmd");
                File.WriteAllText(FakeJavaPath, "@echo off\r\nexit /b 0\r\n");
                string scriptPath = Path.Combine(root, "fake-java.ps1");
                File.WriteAllText(scriptPath, PowerShellFakeJavaScript, new UTF8Encoding(false));
                string powershell = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "WindowsPowerShell", "v1.0", "powershell.exe");
                if (!File.Exists(powershell)) powershell = "powershell.exe";
                WrapperCommand = "\"" + powershell + "\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" +
                                 scriptPath + "\" %command%";
            }
            else
            {
                FakeJavaPath = Path.Combine(root, "fake-java.sh");
                File.WriteAllText(FakeJavaPath, ShellFakeJavaScript, new UTF8Encoding(false));
                File.SetUnixFileMode(FakeJavaPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                WrapperCommand = string.Empty;
            }
        }

        /// <summary>用与 GameLaunch.LaunchAsync 相同的公共步骤预先解压原生库，返回 launch 实际使用的 nativeDirectory。</summary>
        public async Task<string> PrepareNativeDirectoryAsync()
        {
            var loader = new VersionLoader();
            LaunchProfile profile = await loader.LoadAsync(MinecraftDirectory, VersionId);
            Dictionary<string, bool> features = MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(false);
            profile = LaunchManifestNormalizer.RepairForLaunch(profile, features);
            var resolver = new LibraryResolver();
            ResolvedLibraries resolved = await resolver.ResolveAsync(profile, MinecraftDirectory, features);
            return await resolver.ExtractNativesAsync(profile.Id, resolved.Natives, MinecraftDirectory);
        }

        public MinecraftLaunchOptions CreateOptions(
            string probePath,
            ConcurrentQueue<string> logs,
            bool createCache,
            string? nativeDirectoryHint = null)
        {
            var environment = new Dictionary<string, string>
            {
                ["MOFU_LWJGL_PROBE_OUT"] = probePath,
                ["MOFU_LWJGL_GAME_DIR"] = GameDirectory,
                ["MOFU_LWJGL_VERSION_DIR"] = Path.Combine(MinecraftDirectory, "versions", VersionId, ".lwjgl"),
                ["MOFU_LWJGL_CREATE_CACHE"] = createCache ? "1" : "0",
            };
            if (nativeDirectoryHint is not null)
            {
                environment["MOFU_LWJGL_NATIVE_DIR"] = nativeDirectoryHint;
            }

            return new MinecraftLaunchOptions
            {
                MinecraftDirectory = MinecraftDirectory,
                GameDirectory = GameDirectory,
                VersionId = VersionId,
                Account = new MicrosoftLaunchAccount
                {
                    Username = "Steve",
                    Uuid = Guid.NewGuid().ToString("D"),
                    AccessToken = "lwjgl-test-access-token",
                    XboxUserId = "xuid-1",
                    ClientId = "client-id-1",
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(2),
                },
                JavaExecutable = FakeJavaPath,
                MinimumMemoryMb = 512,
                MaximumMemoryMb = 2048,
                LauncherName = "Mofumofu",
                LauncherVersion = "LWJGL-CACHE-E2E-1.0",
                WrapperCommand = WrapperCommand,
                EnvironmentVariables = environment,
                LogCallback = line => logs.Enqueue(line),
            };
        }

        private static string WriteBinary(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return Path.GetFullPath(path);
        }

        private static string Sha1(byte[] data) => Convert.ToHexStringLower(SHA1.HashData(data));

        private static byte[] BuildZip(params (string Name, byte[] Content)[] entries)
        {
            using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach ((string name, byte[] content) in entries)
                {
                    ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
                    using Stream entryStream = entry.Open();
                    entryStream.Write(content, 0, content.Length);
                }
            }

            return stream.ToArray();
        }

        public void Dispose()
        {
            TryDeleteDirectory(_root);
        }
    }

    // 注意：PowerShell 变量名 $args 与 $nativeDir 等均只在脚本内；脚本从真实入参 -Djava.library.path=... 解析 native 目录，
    // 与真实 LWJGL 获取解压目标的方式一致。
    private const string PowerShellFakeJavaScript = """
        $ErrorActionPreference = 'Stop'
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        $nativeDir = $env:MOFU_LWJGL_NATIVE_DIR
        foreach ($candidate in $args) {
            $text = [string]$candidate
            if ($text.StartsWith('-Djava.library.path=', [System.StringComparison]::Ordinal)) {
                $nativeDir = $text.Substring('-Djava.library.path='.Length)
            }
        }
        $gameDir = $env:MOFU_LWJGL_GAME_DIR
        $versionDir = $env:MOFU_LWJGL_VERSION_DIR
        $nativeCache = if ($nativeDir) { Join-Path $nativeDir 'lwjgl' } else { '' }
        $nativeSentinel = if ($nativeDir) { Join-Path (Join-Path (Join-Path (Join-Path $nativeDir 'lwjgl') '3.4.3+4') 'x64') 'lwjgl.dll' } else { '' }
        $gameCache = Join-Path $gameDir '.lwjgl'
        $gameSentinel = Join-Path (Join-Path $gameDir '.lwjgl') 'stale.dll'
        $versionSentinel = Join-Path $versionDir 'stale.dll'
        function Test-ProbePath([string]$path, [string]$kind) {
            if ([string]::IsNullOrEmpty($path)) { return '0' }
            if (Test-Path -LiteralPath $path -PathType $kind) { return '1' }
            return '0'
        }
        $probeOut = $env:MOFU_LWJGL_PROBE_OUT
        if ($probeOut) {
            $lines = [System.Collections.Generic.List[string]]::new()
            $lines.Add('PROBE_COMPLETED=1')
            $lines.Add('CWD=' + (Get-Location).Path)
            $lines.Add('NATIVE_DIR=' + $nativeDir)
            $lines.Add('NATIVE_CACHE_EXISTS=' + (Test-ProbePath $nativeCache 'Container'))
            $lines.Add('NATIVE_SENTINEL_EXISTS=' + (Test-ProbePath $nativeSentinel 'Leaf'))
            $lines.Add('GAME_CACHE_EXISTS=' + (Test-ProbePath $gameCache 'Container'))
            $lines.Add('GAME_SENTINEL_EXISTS=' + (Test-ProbePath $gameSentinel 'Leaf'))
            $lines.Add('VERSION_CACHE_EXISTS=' + (Test-ProbePath $versionDir 'Container'))
            $lines.Add('VERSION_SENTINEL_EXISTS=' + (Test-ProbePath $versionSentinel 'Leaf'))
            [System.IO.File]::WriteAllLines($probeOut, $lines, $utf8)
        }
        if ($env:MOFU_LWJGL_CREATE_CACHE -eq '1') {
            $nativeTarget = Join-Path (Join-Path (Join-Path $nativeDir 'lwjgl') '3.4.3+4') 'x64'
            [System.IO.Directory]::CreateDirectory($nativeTarget) | Out-Null
            [System.IO.File]::WriteAllText((Join-Path $nativeTarget 'lwjgl.dll'), 'runtime-native-lwjgl', $utf8)
            $gameTarget = Join-Path $gameDir '.lwjgl'
            [System.IO.Directory]::CreateDirectory($gameTarget) | Out-Null
            [System.IO.File]::WriteAllText((Join-Path $gameTarget 'runtime-game.dll'), 'runtime-game', $utf8)
            [System.IO.Directory]::CreateDirectory($versionDir) | Out-Null
            [System.IO.File]::WriteAllText((Join-Path $versionDir 'runtime-version.dll'), 'runtime-version', $utf8)
        }
        exit 0
        """;

    private const string ShellFakeJavaScript = """
        #!/bin/sh
        probeOut="${MOFU_LWJGL_PROBE_OUT:-}"
        nativeDir="${MOFU_LWJGL_NATIVE_DIR:-}"
        for a in "$@"; do
          case "$a" in
            -Djava.library.path=*) nativeDir="${a#-Djava.library.path=}" ;;
          esac
        done
        gameDir="${MOFU_LWJGL_GAME_DIR:-}"
        versionDir="${MOFU_LWJGL_VERSION_DIR:-}"
        dirExists() { if [ -n "$1" ] && [ -d "$1" ]; then printf '1'; else printf '0'; fi; }
        fileExists() { if [ -n "$1" ] && [ -e "$1" ]; then printf '1'; else printf '0'; fi; }
        if [ -n "$probeOut" ]; then
          {
            printf 'PROBE_COMPLETED=1\n'
            printf 'CWD=%s\n' "$PWD"
            printf 'NATIVE_DIR=%s\n' "$nativeDir"
            printf 'NATIVE_CACHE_EXISTS=%s\n' "$(dirExists "$nativeDir/lwjgl")"
            printf 'NATIVE_SENTINEL_EXISTS=%s\n' "$(fileExists "$nativeDir/lwjgl/3.4.3+4/x64/lwjgl.dll")"
            printf 'GAME_CACHE_EXISTS=%s\n' "$(dirExists "$gameDir/.lwjgl")"
            printf 'GAME_SENTINEL_EXISTS=%s\n' "$(fileExists "$gameDir/.lwjgl/stale.dll")"
            printf 'VERSION_CACHE_EXISTS=%s\n' "$(dirExists "$versionDir")"
            printf 'VERSION_SENTINEL_EXISTS=%s\n' "$(fileExists "$versionDir/stale.dll")"
          } > "$probeOut"
        fi
        if [ "${MOFU_LWJGL_CREATE_CACHE:-}" = "1" ]; then
          mkdir -p "$nativeDir/lwjgl/3.4.3+4/x64"
          printf '%s' 'runtime-native-lwjgl' > "$nativeDir/lwjgl/3.4.3+4/x64/lwjgl.dll"
          mkdir -p "$gameDir/.lwjgl"
          printf '%s' 'runtime-game' > "$gameDir/.lwjgl/runtime-game.dll"
          mkdir -p "$versionDir"
          printf '%s' 'runtime-version' > "$versionDir/runtime-version.dll"
        fi
        exit 0
        """;
}
