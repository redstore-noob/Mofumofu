using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Download;
using MofuCore.Download.Minecraft;
using MofuCore.Java;
using MofuCore.Launch;
using Xunit;
using DownloadRuleEvaluator = MofuCore.Download.Minecraft.MinecraftRuleEvaluator;
using LaunchRuleEvaluator = MofuCore.Launch.MinecraftRuleEvaluator;

namespace MofuCore.Tests;

/// <summary>
/// Linux / 跨平台启动与 Java 管线回归：
/// 下载与启动库规则统一、amd64/正则/features=false 语义一致、JDK zip 可执行位与根目录定位、
/// 厂商 JDK 单版本查询与回退、Java 目录与 $VAR 路径解析。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class LinuxPipelineCompatibilityTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "linux-pipe-" + Guid.NewGuid().ToString("N"));

    private readonly DownloadSource _originalActive;
    private readonly DownloadSource? _originalFallback;
    private readonly string? _originalSharedCacheRoot;
    private readonly string? _originalTestHome;

    public LinuxPipelineCompatibilityTests()
    {
        Directory.CreateDirectory(_root);
        _originalActive = DownloadSourceProvider.Active;
        _originalFallback = DownloadSourceProvider.Fallback;
        _originalSharedCacheRoot = JavaDownloadCache.SharedRootOverrideForTests;
        JavaDownloadCache.SharedRootOverrideForTests = Path.Combine(_root, "jcache");
        JavaDownloadCache.MaxAge = TimeSpan.Zero;
        JavaDownload.ClearMemoryCacheForTests();
        _originalTestHome = Environment.GetEnvironmentVariable("MOFU_TEST_JDK_HOME");
    }

    public void Dispose()
    {
        DownloadSourceProvider.SetHttpForTests(null);
        DownloadSourceProvider.SetActive(_originalActive);
        DownloadSourceProvider.SetFallback(_originalFallback);
        JavaDownloadCache.SharedRootOverrideForTests = _originalSharedCacheRoot;
        Environment.SetEnvironmentVariable("MOFU_TEST_JDK_HOME", _originalTestHome);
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
    public void Download_and_launch_rule_evaluators_agree_on_arch_regex_version_and_false_features()
    {
        string osName = LaunchRuleEvaluator.OperatingSystemName;
        string currentArchAlias = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "aarch64",
            Architecture.X86 => "i386",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        };

        // amd64 别名 + 正则 alternation + os.version 数字前缀正则 + features=false（调用方字典缺该键）
        string rulesJson = """
            [
              {"action":"disallow"},
              {"action":"allow","os":{"name":"__OS__","arch":"__ARCH__"},"features":{"is_demo_user":false}},
              {"action":"allow","os":{"name":"__OS__","arch":"__ARCH__|^x86_64$","version":"^\\d+"},"features":{"is_demo_user":false}}
            ]
            """.Replace("__OS__", osName).Replace("__ARCH__", currentArchAlias);
        List<MinecraftRule> typedRules = JsonSerializer.Deserialize<List<MinecraftRule>>(rulesJson)!;

        using JsonDocument doc = JsonDocument.Parse("{\"rules\":" + rulesJson + "}");
        // 刻意传只含 has_custom_resolution 的最小字典，不含 is_demo_user
        var sparseFeatures = new Dictionary<string, bool> { ["has_custom_resolution"] = true };

        bool downloadAllowed = DownloadRuleEvaluator.IsAllowed(typedRules, sparseFeatures);
        bool launchAllowed = LaunchRuleEvaluator.IsAllowed(doc.RootElement, sparseFeatures);

        Assert.True(downloadAllowed, "amd64 别名 + features=false 在缺键字典下应放行（下载侧必须与启动侧一致）");
        Assert.Equal(launchAllowed, downloadAllowed);

        // 错误架构不应被误放行（非 x64 机器不写 amd64，确保只匹配当前架构）
        string wrongArch = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? "i386" : "amd64";
        var wrongTyped = new List<MinecraftRule>
        {
            new()
            {
                Action = "allow",
                Os = new MinecraftRuleOs { Name = osName, Arch = wrongArch, Version = string.Empty },
            },
        };
        Assert.False(DownloadRuleEvaluator.IsAllowed(wrongTyped, LaunchRuleEvaluator.CreateDefaultFeatures(true)));
        Assert.Equal(LaunchRuleEvaluator.OperatingSystemName, DownloadRuleEvaluator.OsName);

        var defaults = DownloadRuleEvaluator.DefaultFeatures();
        Assert.True(defaults.TryGetValue("is_demo_user", out bool demo) && !demo);
        Assert.True(defaults.ContainsKey("has_quick_plays_support"));
        Assert.True(defaults["has_custom_resolution"]);
    }

    [Fact]
    public async Task LibraryResolver_plan_and_runtime_classpath_agree_on_amd64_rule()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return;

        string osName = LaunchRuleEvaluator.OperatingSystemName;
        string libraryRelative = Path.Combine("org", "example", "nativegate", "1.0", "nativegate-1.0.jar");
        string libraryFull = Path.Combine(_root, "libraries", libraryRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(libraryFull)!);
        await File.WriteAllTextAsync(libraryFull, "fake-jar");
        string clientDir = Path.Combine(_root, "versions", "1.0");
        Directory.CreateDirectory(clientDir);
        await File.WriteAllTextAsync(Path.Combine(clientDir, "1.0.jar"), "client-jar");

        JsonElement libraryJson = JsonDocument.Parse("""
            {
              "name": "org.example:nativegate:1.0",
              "rules": [
                {"action":"allow","os":{"name":"__OS__","arch":"amd64"}}
              ],
              "downloads": {
                "artifact": {
                  "path": "__REL__",
                  "url": "https://libraries.minecraft.net/org/example/nativegate/1.0/nativegate-1.0.jar",
                  "sha1": "0000000000000000000000000000000000000000",
                  "size": 8
                }
              }
            }
            """.Replace("__OS__", osName).Replace("__REL__", libraryRelative.Replace('\\', '/'))).RootElement.Clone();

        var features = LaunchRuleEvaluator.CreateDefaultFeatures(true);
        IReadOnlyList<LibraryDownloadPlan> plans = new LibraryResolver().ResolveDownloads([DeserializeLib(libraryJson)], features);
        Assert.Contains(plans, plan => plan.RelativePath.Replace('\\', '/') == libraryRelative.Replace('\\', '/'));

        var profile = new LaunchProfile
        {
            Id = "1.0",
            ClientJarVersionId = "1.0",
            MinecraftDirectory = _root,
            Libraries = [libraryJson],
        };
        ResolvedLibraries resolved = await new LibraryResolver().ResolveAsync(profile, _root, features, default);
        Assert.Contains(resolved.Classpath, p => string.Equals(p, libraryFull, StringComparison.Ordinal));
    }

    private static MinecraftLibrary DeserializeLib(JsonElement element) =>
        JsonSerializer.Deserialize<MinecraftLibrary>(element.GetRawText())!;

    [Fact]
    public void Vendor_find_java_prefers_root_bin_over_jre_bin()
    {
        string dir = Path.Combine(_root, "jdk8");
        string exe = JavaPathSearch.JavaExecutableName;
        string rootJava = Path.Combine(dir, "bin", exe);
        string jreJava = Path.Combine(dir, "jre", "bin", exe);
        Directory.CreateDirectory(Path.GetDirectoryName(rootJava)!);
        Directory.CreateDirectory(Path.GetDirectoryName(jreJava)!);
        File.WriteAllText(jreJava, "jre java");
        // 刻意让 jre/bin/java 先落盘（模拟目录枚举顺序偏向子目录），再落根 bin/java
        File.WriteAllText(rootJava, "root java");
        MakeExecutable(rootJava);
        MakeExecutable(jreJava);

        Assert.Equal(Path.GetFullPath(rootJava), VendorJavaInstaller.FindJavaExecutable(dir));
    }

    [Fact]
    public async Task Vendor_zip_extraction_restores_executable_bits_for_java_tools_on_unix()
    {
        string zipPath = Path.Combine(_root, "jdk.zip");
        using (var zipStream = File.Create(zipPath))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            AddZipEntryWithMode(archive, "jdk-25/bin/java", "#!/bin/sh\necho ok\n", 0);
            AddZipEntryWithMode(archive, "jdk-25/bin/jar", "#!/bin/sh\necho jar\n", 0);
            AddZipEntryWithMode(archive, "jdk-25/lib/jspawnhelper", "helper", 0);
            AddZipEntryWithMode(archive, "jdk-25/bin/customexec", "#!/bin/sh\n", 493);
            AddZipEntryWithMode(archive, "jdk-25/conf/security/java.security", "prop=1", 0);
        }

        string dest = Path.Combine(_root, "extracted");
        await VendorJavaInstaller.ExtractArchiveAsync(zipPath, dest, default);

        Assert.True(File.Exists(Path.Combine(dest, "jdk-25", "bin", "java")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True((File.GetUnixFileMode(Path.Combine(dest, "jdk-25", "bin", "java")) & UnixFileMode.UserExecute) != 0);
            Assert.True((File.GetUnixFileMode(Path.Combine(dest, "jdk-25", "bin", "jar")) & UnixFileMode.UserExecute) != 0);
            Assert.True((File.GetUnixFileMode(Path.Combine(dest, "jdk-25", "lib", "jspawnhelper")) & UnixFileMode.UserExecute) != 0);
            Assert.True((File.GetUnixFileMode(Path.Combine(dest, "jdk-25", "bin", "customexec")) & UnixFileMode.UserExecute) != 0);
            Assert.False((File.GetUnixFileMode(Path.Combine(dest, "jdk-25", "conf", "security", "java.security")) & UnixFileMode.UserExecute) != 0);
        }
    }

    [Fact]
    public async Task Vendor_single_version_query_and_fallback_install_zip_runtime()
    {
        const int major = 25;
        byte[] zip = BuildJdkZip("zulu25-ca-jdk25.0.1-linux_x64");
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(zip));
        const string packageUrl = "https://cdn.azul.com/zulu/bin/zulu25-test-linux_x64.zip";

        var handler = new StubHttpHandler(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://api.azul.com/metadata/v1/zulu/packages/", StringComparison.Ordinal))
            {
                if (!url.Contains($"java_version={major}", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };

                string meta = JsonSerializer.Serialize(new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["download_url"] = packageUrl,
                        ["name"] = "zulu25.0.1-ca-jdk25.0.1-linux_x64.zip",
                        ["sha256_hash"] = sha256,
                        ["size"] = zip.Length,
                    },
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(meta, Encoding.UTF8, "application/json") };
            }

            if (url == packageUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        DownloadSourceProvider.SetHttpForTests(new HttpClient(handler, disposeHandler: false));
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(DownloadSources.Official);

        VendorJavaCandidate? candidate = await VendorJavaInstaller.QueryCandidateAsync(VendorJavaKind.Zulu, major);
        Assert.NotNull(candidate);
        Assert.Equal(major, candidate!.MajorVersion);
        // 单版本查询只应请求目标主版本一次元数据，而不是全量 5 个主版本
        int metadataCount = handler.Requests.Count(u => u.Contains("api.azul.com/metadata", StringComparison.Ordinal));
        Assert.Equal(1, metadataCount);

        string gameDir = Path.Combine(_root, "game");
        Directory.CreateDirectory(gameDir);
        VendorJavaRuntime installed = await new VendorJavaInstaller(gameDir).InstallCandidateAsync(candidate);
        Assert.True(File.Exists(installed.JavaExecutablePath));
        Assert.Equal("java-zulu-25", Path.GetFileName(installed.DirectoryPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True((File.GetUnixFileMode(installed.JavaExecutablePath) & UnixFileMode.UserExecute) != 0);
        }
    }

    [Fact]
    public async Task JavaLocator_accepts_jdk_directory_and_env_var_expansion()
    {
        string jdkDir = Path.Combine(_root, "custom-jdk");
        string exeName = JavaPathSearch.JavaExecutableName;
        string javaBin = Path.Combine(jdkDir, "bin", exeName);
        Directory.CreateDirectory(Path.GetDirectoryName(javaBin)!);
        File.WriteAllText(javaBin, "dummy");
        MakeExecutable(javaBin);

        var locator = new JavaRuntimeLocator();
        string resolvedFromDir = await locator.FindJavaExecutableAsync(jdkDir, null, string.Empty, null, default);
        Assert.Equal(Path.GetFullPath(javaBin), resolvedFromDir);

        Environment.SetEnvironmentVariable("MOFU_TEST_JDK_HOME", jdkDir);
        string expression = OperatingSystem.IsWindows()
            ? "%MOFU_TEST_JDK_HOME%\\bin\\" + exeName
            : "$MOFU_TEST_JDK_HOME/bin/" + exeName;
        string resolvedFromEnv = await locator.FindJavaExecutableAsync(expression, null, string.Empty, null, default);
        Assert.Equal(Path.GetFullPath(javaBin), resolvedFromEnv);
    }

    [Fact]
    public async Task JavaPathSearch_skips_non_executable_file_when_no_version_constraint_on_unix()
    {
        if (OperatingSystem.IsWindows()) return;

        string nonExec = Path.Combine(_root, "noexec", "bin", "java");
        Directory.CreateDirectory(Path.GetDirectoryName(nonExec)!);
        File.WriteAllText(nonExec, "#!/bin/sh\n");
        File.SetUnixFileMode(nonExec, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        string? resolved = await JavaPathSearch.FindJavaExecutableAsync(
            configuredPath: nonExec, requiredMajorVersion: null, runtimeDirectory: null, cancellationToken: default);
        Assert.NotEqual(Path.GetFullPath(nonExec), resolved);

        // 目录路径形式也不能把非可执行 java 放进候选
        Assert.Null(JavaPathSearch.FindJavaExecutableInDirectory(Path.Combine(_root, "noexec")));
    }

    private static void MakeExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                       UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                       UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static void AddZipEntryWithMode(ZipArchive archive, string name, string content, int unixModeAndType)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        // 0 模式模拟非 Unix 打包器（ExternalAttributes 高 16 位为 0）
        entry.ExternalAttributes = unixModeAndType == 0 ? 0 : unchecked((int)((uint)unixModeAndType << 16));
        using Stream stream = entry.Open();
        stream.Write(Encoding.UTF8.GetBytes(content));
    }

    private static byte[] BuildJdkZip(string rootName)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddZipEntryWithMode(archive, rootName + "/bin/java.exe", "fake-java-exe", 0);
            AddZipEntryWithMode(archive, rootName + "/bin/java", "#!/bin/sh\necho 'openjdk version \"25.0.1\"'\n", 0);
            AddZipEntryWithMode(archive, rootName + "/release", "JAVA_VERSION=\"25.0.1\"\n", 0);
        }
        return ms.ToArray();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private readonly List<string> _requests = [];
        public IReadOnlyList<string> Requests
        {
            get { lock (_requests) return _requests.ToArray(); }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_requests) _requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(responder(request));
        }
    }
}
