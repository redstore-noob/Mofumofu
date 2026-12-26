using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Config;
using MofuCore.Download;
using MofuCore.Download.Minecraft;
using MofuCore.Launch;
using MofuCore.Log;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 第三轮端到端启动集成：用临时 versions/&lt;id&gt;/&lt;id&gt;.json + libraries + 原生库 + 真实外部进程
/// （Windows 下通过包装命令调用 PowerShell 假 Java 脚本，非 Windows 用 sh 脚本）真实走完 <see cref="GameLaunch.LaunchAsync"/>，
/// 验证参数装配、classpath、natives 解压、环境变量过滤、日志回调、退出分类、停止进程与崩溃报告路径解析。
/// 不依赖真实 Minecraft 或本机 Java，测试期间禁止任何网络请求。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class Round3E2eLaunchTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "round3-launch-" + Guid.NewGuid().ToString("N"));
    private readonly DownloadSource _previousActive = DownloadSourceProvider.Active;
    private readonly DownloadSource? _previousFallback = DownloadSourceProvider.Fallback;
    private readonly HttpClient _forbiddenHttp;
    private readonly ForbiddenNetworkHandler _forbiddenHandler = new();

    public Round3E2eLaunchTests()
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

    // ── 正常退出：参数 / classpath / natives / 日志 / 环境变量 ──────────────────

    [Fact]
    public async Task Launch_runs_real_process_with_expected_arguments_classpath_natives_output_and_logs()
    {
        using var fixture = new LaunchFixture(Path.Combine(_root, "happy"));
        fixture.SetBehavior(
            "OUT:Hello from fake java",
            "OUT:你好，Minecraft",
            "ERR:fake stderr line",
            "EXIT:0");

        var logs = new ConcurrentQueue<string>();
        var outputs = new ConcurrentQueue<(string Line, bool IsError)>();
        string uuid = Guid.NewGuid().ToString("D");
        const string accessToken = "SUPER-SECRET-TOKEN-123";
        MinecraftLaunchOptions options = fixture.CreateOptions(logs, outputs, uuid, accessToken);
        DateTimeOffset launchStarted = DateTimeOffset.UtcNow;

        MinecraftLaunchResult result = await GameLaunch.Shared.LaunchAsync(options);
        Assert.Equal(0, await result.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(LaunchExitKind.Normal, result.ExitKind);
        Assert.False(result.StoppedManually);
        Assert.Equal(fixture.VersionId, result.VersionId);
        Assert.Equal("Steve", result.Username);
        Assert.Equal(0, _forbiddenHandler.Requests);

        CapturedInvocation invocation = fixture.ReadCapture();
        Assert.Equal(Path.GetFullPath(fixture.GameDirectory), Path.GetFullPath(invocation.WorkingDirectory));

        // 进程收到的参数：Windows 下通过包装命令启动，args[0] 是被包装的 Java 路径；
        // 类 Unix 下 JavaExecutable 脚本带 shebang 直接执行，第一个参数就是 JVM 参数。
        bool throughWrapper = OperatingSystem.IsWindows();
        Assert.True(invocation.Arguments.Count > 10, "参数过少：\n" + string.Join("\n", invocation.Arguments));
        if (throughWrapper)
        {
            Assert.Equal(Path.GetFullPath(fixture.FakeJavaPath), Path.GetFullPath(invocation.Arguments[0]));
        }
        List<string> args = invocation.Arguments.Skip(throughWrapper ? 1 : 0).ToList();

        Assert.Contains("-Xms512M", args);
        Assert.Contains("-Xmx2048M", args);
        Assert.Contains("-Djava.library.path=" + Path.GetFullPath(result.NativeDirectory), args);
        Assert.Contains("-Dlog4j.configurationFile=" + Path.Combine(Path.GetFullPath(fixture.GameDirectory), "log4j2.xml"), args);
        Assert.Contains("-Dminecraft.launcher.brand=Mofumofu", args);
        Assert.Contains("-Dminecraft.launcher.version=E2E-1.0", args);
        Assert.Contains("-DlibraryDirectory=" + Path.Combine(Path.GetFullPath(fixture.MinecraftDirectory), "libraries"), args);
        Assert.Contains("-Dminecraft.client.jar=" + fixture.ClientJarPath, args);

        // classpath：只出现一次 -cp，内容为依赖库 jar + 客户端 jar（路径分隔符拼接）。
        Assert.Equal(1, args.Count(argument => argument == "-cp"));
        int cpIndex = args.IndexOf("-cp");
        string expectedClasspath = string.Join(Path.PathSeparator, new[]
        {
            fixture.DemoJarPath,
            fixture.ClientJarPath,
        });
        Assert.Equal(expectedClasspath, args[cpIndex + 1]);

        // 主类与游戏参数（占位符全部替换）。
        int mainIndex = args.IndexOf("net.minecraft.client.main.Main");
        Assert.True(mainIndex > cpIndex + 1, "未找到主类参数");
        List<string> gameArgs = args.Skip(mainIndex + 1).ToList();
        Assert.Equal("Steve", ValueAfter(gameArgs, "--username"));
        Assert.Equal(fixture.VersionId, ValueAfter(gameArgs, "--version"));
        Assert.Equal(Path.GetFullPath(fixture.GameDirectory), Path.GetFullPath(ValueAfter(gameArgs, "--gameDir")));
        Assert.Equal(Path.Combine(Path.GetFullPath(fixture.MinecraftDirectory), "assets"),
            Path.GetFullPath(ValueAfter(gameArgs, "--assetsDir")));
        Assert.Equal("17", ValueAfter(gameArgs, "--assetIndex"));
        Assert.Equal(GameLaunch.CompactUuid(uuid), ValueAfter(gameArgs, "--uuid"));
        Assert.Equal(accessToken, ValueAfter(gameArgs, "--accessToken"));
        Assert.Equal("msa", ValueAfter(gameArgs, "--userType"));
        Assert.Equal("release", ValueAfter(gameArgs, "--versionType"));
        Assert.Equal("client-id-1", ValueAfter(gameArgs, "--clientId"));
        Assert.Equal("xuid-1", ValueAfter(gameArgs, "--xuid"));
        Assert.Equal("{}", ValueAfter(gameArgs, "--userProperties"));

        // natives 已解压到按指纹命名的独立目录，且过滤了 META-INF / extract.exclude。
        string nativeDirectory = result.NativeDirectory;
        Assert.StartsWith(Path.Combine(fixture.MinecraftDirectory, ".mofu-natives"), Path.GetFullPath(nativeDirectory));
        Assert.Equal(Encoding.UTF8.GetBytes("native-lwjgl-binary"),
            await File.ReadAllBytesAsync(Path.Combine(nativeDirectory, "lwjgl.dll")));
        Assert.Equal(Encoding.UTF8.GetBytes("native-helper-binary"),
            await File.ReadAllBytesAsync(Path.Combine(nativeDirectory, "sub", "helper.dll")));
        Assert.False(File.Exists(Path.Combine(nativeDirectory, "META-INF", "MANIFEST.MF")));
        Assert.True(File.Exists(Path.Combine(nativeDirectory, LibraryResolver.NativeCacheMarker)));

        // 内嵌 log4j2 配置写到实例目录。
        string log4jPath = Path.Combine(fixture.GameDirectory, "log4j2.xml");
        Assert.True(File.Exists(log4jPath));
        Assert.Contains("<Configuration", await File.ReadAllTextAsync(log4jPath));

        // 进程输出实时回调：stdout / stderr 分流，中文 UTF-8 不乱码。
        (string Line, bool IsError)[] lines = outputs.ToArray();
        Assert.Contains(lines, item => item.Line == "Hello from fake java" && !item.IsError);
        Assert.Contains(lines, item => item.Line == "你好，Minecraft" && !item.IsError);
        Assert.Contains(lines, item => item.Line == "fake stderr line" && item.IsError);
        Assert.Contains("Hello from fake java", result.CapturedOutput);
        Assert.Contains("你好，Minecraft", result.CapturedOutput);

        // 安全：JAVA_TOOL_OPTIONS 被剔除并记日志，自定义环境变量传入子进程。
        Assert.Equal("<unset>", invocation.Environment["JAVA_TOOL_OPTIONS"]);
        Assert.Equal("custom-value", invocation.Environment["MOFU_FAKE_CUSTOM"]);
        string[] logLines = logs.ToArray();
        Assert.Contains(logLines, line => line.Contains("已忽略危险环境变量", StringComparison.Ordinal) &&
                                          line.Contains("JAVA_TOOL_OPTIONS", StringComparison.Ordinal));
        Assert.Contains(logLines, line => line.Contains("Java 进程已启动", StringComparison.Ordinal));

        // 启动命令日志已脱敏：access token 不能出现在日志/命令摘要中。
        string commandLine = Assert.Single(logLines, line => line.StartsWith("启动命令：", StringComparison.Ordinal));
        Assert.DoesNotContain(accessToken, commandLine);
        Assert.Contains("[REDACTED]", commandLine);

        Assert.False(GameLaunch.Shared.IsGameRunning);
        Assert.True(DateTimeOffset.UtcNow - launchStarted < TimeSpan.FromSeconds(60));
    }

    // ── 非零退出 + 崩溃标记：真实进程退出分类与崩溃报告诊断 ───────────────────

    [Fact]
    public async Task Launch_classifies_real_exit_with_crash_marker_and_diagnoses_report_from_captured_output()
    {
        using var fixture = new LaunchFixture(Path.Combine(_root, "crash"));
        string crashDirectory = Path.Combine(fixture.GameDirectory, "crash-reports");
        Directory.CreateDirectory(crashDirectory);
        string reportPath = Path.Combine(crashDirectory, "crash-2026-12-26_12.00.00-client.txt");
        string reportBody = """
            ---- Minecraft Crash Report ----
            // Who set us up the TNT?

            Time: 2026-12-26 12:00:00
            Description: Rendering overlay

            java.lang.NullPointerException: Cannot invoke "Foo.bar()" because "foo" is null
            	at net.minecraft.client.Minecraft.tick(Minecraft.java:123)

            -- System Details --
            Details:
            	Minecraft Version: 1.21.4
            	Java Version: 21.0.1, Oracle Corporation
            	Memory: 123456 bytes (10 MiB) / 2097152 bytes (100 MiB) up to 2147483648 bytes (2048 MiB)
            	Is Modded: Definitely; Client brand changed to 'fabric'
            """;
        await File.WriteAllTextAsync(reportPath, reportBody);

        fixture.SetBehavior(
            "OUT:This crash report has been saved to: " + reportPath,
            "OUT:---- Minecraft Crash Report ----",
            "OUT:java.lang.NullPointerException: boom",
            "EXIT:1");

        MinecraftLaunchResult result = await GameLaunch.Shared.LaunchAsync(
            fixture.CreateOptions(new ConcurrentQueue<string>(), new ConcurrentQueue<(string, bool)>(), Guid.NewGuid().ToString("D"), "token"));
        Assert.Equal(1, await result.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Equal(LaunchExitKind.ApplicationError, result.ExitKind);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("This crash report has been saved to", result.CapturedOutput);

        CrashDiagnosis diagnosis = CrashDiagnosis.Diagnose(new CrashDiagnosisInput
        {
            LogText = result.CapturedOutput,
            CrashReportsDirectory = crashDirectory,
            MinecraftVersion = "1.21.4",
            JavaVersion = "21.0.1",
            MemoryMb = 2048,
        });

        Assert.Equal(Path.GetFullPath(reportPath), Path.GetFullPath(diagnosis.ReportPath));
        Assert.Equal("Rendering overlay", diagnosis.Description);
        Assert.Contains("NullPointerException", diagnosis.Exception);
        Assert.NotEmpty(diagnosis.Summary);
    }

    [Fact]
    public async Task Launch_classifies_jvm_error_exit_from_real_stderr_output()
    {
        using var fixture = new LaunchFixture(Path.Combine(_root, "jvm-error"));
        fixture.SetBehavior(
            "ERR:Error occurred during initialization of VM",
            "ERR:Could not create the Java Virtual Machine.",
            "EXIT:1");

        MinecraftLaunchResult result = await GameLaunch.Shared.LaunchAsync(
            fixture.CreateOptions(new ConcurrentQueue<string>(), new ConcurrentQueue<(string, bool)>(), Guid.NewGuid().ToString("D"), "token"));
        Assert.Equal(1, await result.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Equal(LaunchExitKind.JvmError, result.ExitKind);
        Assert.Equal(1, result.ExitCode);
    }

    // ── 运行中互斥与停止 ───────────────────────────────────────────────────────

    [Fact]
    public async Task Launch_rejects_concurrent_start_stops_running_process_and_allows_relaunch()
    {
        using var fixture = new LaunchFixture(Path.Combine(_root, "stop"));
        fixture.SetBehavior(
            "OUT:game is running",
            "SLEEP:30000",
            "EXIT:0");

        MinecraftLaunchResult first = await GameLaunch.Shared.LaunchAsync(
            fixture.CreateOptions(new ConcurrentQueue<string>(), new ConcurrentQueue<(string, bool)>(), Guid.NewGuid().ToString("D"), "token"));
        Assert.True(GameLaunch.Shared.IsGameRunning);
        Assert.False(first.HasExited);

        // 第二个启动必须被原子闸门拒绝，且不会再拉起第二个进程覆盖正在运行的实例。
        MinecraftLaunchException busy = await Assert.ThrowsAsync<MinecraftLaunchException>(() =>
            GameLaunch.Shared.LaunchAsync(
                fixture.CreateOptions(new ConcurrentQueue<string>(), new ConcurrentQueue<(string, bool)>(), Guid.NewGuid().ToString("D"), "token")));
        Assert.Contains("已经在运行", busy.Message);

        Assert.True(GameLaunch.Shared.TryStopGame());
        int exitCode = await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(first.StoppedManually);
        Assert.True(first.HasExited);
        Assert.NotEqual(int.MinValue, exitCode);
        // 手动停止不是应用崩溃：即使强杀产生非零退出码，也不能归类为 ApplicationError。
        Assert.Equal(LaunchExitKind.Normal, first.ExitKind);
        Assert.False(LaunchExitClassifier.IsAbnormal(first.ExitKind));
        Assert.False(GameLaunch.Shared.IsGameRunning);

        // 退出监视器释放实例锁后，同一个实例必须能再次启动。
        fixture.SetBehavior("OUT:second run", "EXIT:0");
        MinecraftLaunchResult second = await GameLaunch.Shared.LaunchAsync(
            fixture.CreateOptions(new ConcurrentQueue<string>(), new ConcurrentQueue<(string, bool)>(), Guid.NewGuid().ToString("D"), "token"));
        Assert.Equal(0, await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Equal(LaunchExitKind.Normal, second.ExitKind);
        Assert.False(GameLaunch.Shared.IsGameRunning);
    }

    // ── 包装进程下的真实游戏进程识别（javapath / 包装命令场景）───────────────────

    [Fact]
    public async Task Launch_exposes_java_descendant_spawned_by_wrapper_as_game_process_and_manual_stop_is_normal()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new LaunchFixture(Path.Combine(_root, "process-identity"));
        // 根进程是 cmd.exe（模拟 javapath/包装命令这一层转发进程）；批处理再拉起真正的 java.exe
        // 子进程（这里用复制为 java.exe 的 ping 作为长时间运行的真实后代）。
        string javaClonePath = Path.Combine(fixture.GameDirectory, "java.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), javaClonePath, overwrite: true);
        string wrapperScript = Path.Combine(fixture.GameDirectory, "spawn-java.cmd");
        await File.WriteAllTextAsync(wrapperScript,
            "@echo off\r\n\"" + javaClonePath + "\" -n 30 127.0.0.1 >nul\r\nexit /b 0\r\n",
            new UTF8Encoding(false));
        string cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        string wrapperCommand = "\"" + cmdPath + "\" /d /c spawn-java.cmd %command%";

        var logs = new ConcurrentQueue<string>();
        MinecraftLaunchOptions options = fixture.CreateOptions(
            logs, new ConcurrentQueue<(string, bool)>(), Guid.NewGuid().ToString("D"), "token");
        options.WrapperCommand = wrapperCommand;

        MinecraftLaunchResult result = await GameLaunch.Shared.LaunchAsync(options);
        try
        {
            Assert.True(result.IsRunning);
            Assert.False(result.HasExited);
            // Process/Pid 必须指向真正承载游戏的 java 后代，而不是 MainWindowHandle 恒为 0 的转发进程。
            Assert.NotEqual(result.RootProcess.Id, result.Process.Id);
            Assert.Equal(result.Process.Id, result.Pid);
            Assert.Equal("cmd", result.RootProcess.ProcessName, ignoreCase: true);
            Assert.Equal("java", result.Process.ProcessName, ignoreCase: true);
            Assert.False(result.Process.HasExited);
            Assert.False(result.RootProcess.HasExited);
            string expectedLog = $"Java 进程已启动，包装进程 ID：{result.RootProcess.Id}；实际游戏进程 ID：{result.Process.Id}。";
            Assert.Contains(logs, line => line == expectedLog);

            // 手动停止仍须终止整棵进程树，并按用户主动停止分类（不能是 ApplicationError）。
            Assert.True(GameLaunch.Shared.TryStopGame());
            int exitCode = await result.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            await result.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(int.MinValue, exitCode);
            Assert.True(result.StoppedManually);
            Assert.True(result.HasExited);
            Assert.Equal(LaunchExitKind.Normal, result.ExitKind);
            Assert.False(LaunchExitClassifier.IsAbnormal(result.ExitKind));
            Assert.False(result.IsRunning);
            Assert.False(GameLaunch.Shared.IsGameRunning);
        }
        finally
        {
            if (GameLaunch.Shared.IsGameRunning)
            {
                GameLaunch.Shared.TryStopGame();
            }
        }
    }

    // ── 日志文件：真实追加写入、脱敏与换行转义 ─────────────────────────────────

    [Fact]
    public void Launcher_log_file_appends_sanitized_lines_and_escapes_newlines()
    {
        string previousDataRoot = LogWrite.DataRoot;
        string logDataRoot = Path.Combine(_root, "appdata-log");
        LogWrite.DataRoot = logDataRoot;
        try
        {
            Assert.True(LogWrite.Write("INFO", "启动命令：--accessToken secret-token-123 --username Steve"));
            Assert.True(LogWrite.Write("WARN", "第一行\n第二行\r\n伪造日志"));

            string logPath = LogWrite.LogFilePath;
            Assert.StartsWith(Path.Combine(logDataRoot, "Mofumofu", "log"), logPath);
            Assert.True(File.Exists(logPath));
            string content = File.ReadAllText(logPath, Encoding.UTF8);
            string[] lines = content.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

            Assert.Equal(2, lines.Length);
            Assert.Contains("[INFO]", lines[0]);
            Assert.Contains("--accessToken ***", lines[0]);
            Assert.DoesNotContain("secret-token-123", content);
            Assert.Contains("第一行\\n第二行\\r\\n伪造日志", lines[1]);
            // 注入的换行被转义，不能额外产生伪造日志行。
            Assert.DoesNotContain("\n伪造日志", content);
        }
        finally
        {
            LogWrite.DataRoot = previousDataRoot;
        }
    }

    // ── 崩溃报告路径解析（生产诊断入口的两种目录语义） ─────────────────────────

    [Fact]
    public void Crash_report_path_in_log_is_confined_to_game_directory_and_crash_reports_directory()
    {
        string root = Path.Combine(_root, "diagnosis");
        string gameDirectory = Path.Combine(root, "game");
        string crashDirectory = Path.Combine(gameDirectory, "crash-reports");
        string outsideDirectory = Path.Combine(root, "outside");
        Directory.CreateDirectory(crashDirectory);
        Directory.CreateDirectory(outsideDirectory);

        string reportPath = Path.Combine(crashDirectory, "crash-real.txt");
        File.WriteAllText(reportPath,
            "Description: Rendering overlay\njava.lang.NullPointerException: real\n");
        string outsidePath = Path.Combine(outsideDirectory, "secret.txt");
        File.WriteAllText(outsidePath,
            "Description: SECRET-OUTSIDE\njava.lang.IllegalStateException: outside\n");

        // 日志里是相对 gameDirectory 的常规崩溃报告路径（真实 Minecraft 输出形态）。
        LogAnalysisResult relative = LogAnalysis.Analyze(new LogAnalysisInput
        {
            LogText = "This crash report has been saved to: " +
                      Path.Combine("crash-reports", "crash-real.txt") + "\n",
            GameDirectory = gameDirectory,
            CrashReportsDirectory = crashDirectory,
            ExitCode = 1,
        });
        Assert.Equal(Path.GetFullPath(reportPath), Path.GetFullPath(relative.CrashReportPath));
        Assert.Equal("Rendering overlay", relative.CrashDescription);
        Assert.Contains("NullPointerException", relative.CrashException);

        // 越界相对路径：必须被拒绝，且回退到崩溃目录内真实报告，不能读入目录外文件。
        LogAnalysisResult traversal = LogAnalysis.Analyze(new LogAnalysisInput
        {
            LogText = "This crash report has been saved to: " +
                      Path.Combine("..", "outside", "secret.txt") + "\n",
            GameDirectory = gameDirectory,
            CrashReportsDirectory = crashDirectory,
            ExitCode = 1,
        });
        Assert.Equal(Path.GetFullPath(reportPath), Path.GetFullPath(traversal.CrashReportPath));
        Assert.DoesNotContain("SECRET-OUTSIDE", traversal.CrashDescription);
        Assert.DoesNotContain("SECRET-OUTSIDE", traversal.CrashException);

        // 没有任何合法报告可回退时，越界路径（相对或绝对）都不能成为诊断报告。
        string emptyGame = Path.Combine(root, "empty-game");
        string emptyCrash = Path.Combine(emptyGame, "crash-reports");
        Directory.CreateDirectory(emptyCrash);
        foreach (string escapedPath in new[] { Path.Combine("..", "..", "outside", "secret.txt"), outsidePath })
        {
            LogAnalysisResult escaped = LogAnalysis.Analyze(new LogAnalysisInput
            {
                LogText = "This crash report has been saved to: " + escapedPath + "\n",
                GameDirectory = emptyGame,
                CrashReportsDirectory = emptyCrash,
                ExitCode = 1,
            });
            Assert.Equal(string.Empty, escaped.CrashReportPath);
            Assert.DoesNotContain("SECRET-OUTSIDE", escaped.CrashDescription + escaped.CrashException);
        }
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────────

    private static string ValueAfter(IReadOnlyList<string> args, string flag)
    {
        int index = -1;
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }
        Assert.True(index >= 0, "缺少参数 " + flag + "：\n" + string.Join("\n", args));
        Assert.True(index + 1 < args.Count, "参数缺少取值 " + flag);
        return args[index + 1];
    }

    private sealed record CapturedInvocation(
        string WorkingDirectory,
        IReadOnlyList<string> Arguments,
        IReadOnlyDictionary<string, string> Environment);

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

    /// <summary>最小可启动实例夹具：版本 JSON + 依赖库 jar + 原生库 jar + 客户端 jar + 假 Java 脚本。</summary>
    private sealed class LaunchFixture : IDisposable
    {
        private readonly string _root;
        private readonly string _behaviorPath;
        private readonly string _capturePath;
        private static readonly string CaptureEnv = "MOFU_FAKE_ARGS_OUT";

        public string MinecraftDirectory { get; }
        public string GameDirectory { get; }
        public string VersionId => "e2e-launch";
        public string FakeJavaPath { get; }
        public string WrapperCommand { get; }
        public string DemoJarPath { get; }
        public string ClientJarPath { get; }
        public string NativeJarPath { get; }

        public LaunchFixture(string root)
        {
            _root = root;
            MinecraftDirectory = Path.Combine(root, "minecraft");
            GameDirectory = Path.Combine(root, "instances", "e2e-instance");
            _behaviorPath = Path.Combine(root, "fake-behavior.txt");
            _capturePath = Path.Combine(root, "fake-invocation.txt");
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
            string nativeRelative = "org/lwjgl/lwjgl-platform/3.3.3/lwjgl-platform-3.3.3-" + classifier + ".jar";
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
                        name = "org.lwjgl:lwjgl-platform:3.3.3",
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
                        url = "https://piston-data.mojang.com/v1/objects/aa/e2e-launch.jar",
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

            SetBehavior("EXIT:0");
        }

        public MinecraftLaunchOptions CreateOptions(
            ConcurrentQueue<string> logs,
            ConcurrentQueue<(string Line, bool IsError)> outputs,
            string uuid,
            string accessToken)
        {
            return new MinecraftLaunchOptions
            {
                MinecraftDirectory = MinecraftDirectory,
                GameDirectory = GameDirectory,
                VersionId = VersionId,
                Account = new MicrosoftLaunchAccount
                {
                    Username = "Steve",
                    Uuid = uuid,
                    AccessToken = accessToken,
                    XboxUserId = "xuid-1",
                    ClientId = "client-id-1",
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(2),
                },
                JavaExecutable = FakeJavaPath,
                MinimumMemoryMb = 512,
                MaximumMemoryMb = 2048,
                LauncherName = "Mofumofu",
                LauncherVersion = "E2E-1.0",
                WrapperCommand = WrapperCommand,
                EnvironmentVariables = new Dictionary<string, string>
                {
                    [CaptureEnv] = _capturePath,
                    ["MOFU_FAKE_BEHAVIOR"] = _behaviorPath,
                    ["MOFU_FAKE_CUSTOM"] = "custom-value",
                    ["JAVA_TOOL_OPTIONS"] = "-javaagent:evil.jar",
                },
                LogCallback = line => logs.Enqueue(line),
                GameOutputCallback = (line, isError) => outputs.Enqueue((line, isError)),
            };
        }

        public void SetBehavior(params string[] lines)
        {
            File.WriteAllLines(_behaviorPath, lines, new UTF8Encoding(false));
        }

        public CapturedInvocation ReadCapture()
        {
            Assert.True(File.Exists(_capturePath), "假 Java 脚本没有写出调用记录：" + _capturePath);
            string[] lines = File.ReadAllLines(_capturePath, Encoding.UTF8);
            string cwd = string.Empty;
            List<string> arguments = [];
            var environment = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in lines)
            {
                if (line.StartsWith("CWD=", StringComparison.Ordinal))
                {
                    cwd = line[4..];
                }
                else if (line.StartsWith("ARG=", StringComparison.Ordinal))
                {
                    arguments.Add(line[4..]);
                }
                else if (line.StartsWith("ENV:", StringComparison.Ordinal))
                {
                    int equals = line.IndexOf('=', 4);
                    if (equals > 4)
                    {
                        environment[line[4..equals]] = line[(equals + 1)..];
                    }
                }
            }
            return new CapturedInvocation(cwd, arguments, environment);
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
    }

    private const string PowerShellFakeJavaScript = """
        $ErrorActionPreference = 'Stop'
        $all = @($args)
        $capturePath = $env:MOFU_FAKE_ARGS_OUT
        if ($capturePath) {
            $lines = [System.Collections.Generic.List[string]]::new()
            $lines.Add('CWD=' + (Get-Location).Path)
            $lines.Add('COUNT=' + $all.Count)
            for ($i = 0; $i -lt $all.Count; $i++) { $lines.Add('ARG=' + [string]$all[$i]) }
            foreach ($name in @('JAVA_TOOL_OPTIONS', '_JAVA_OPTIONS', 'JDK_JAVA_OPTIONS', 'JAVA_OPTIONS', 'MOFU_FAKE_CUSTOM')) {
                $value = [Environment]::GetEnvironmentVariable($name)
                if ($null -eq $value) { $lines.Add('ENV:' + $name + '=<unset>') } else { $lines.Add('ENV:' + $name + '=' + $value) }
            }
            [System.IO.File]::WriteAllLines($capturePath, $lines, (New-Object System.Text.UTF8Encoding($false)))
        }
        $exitCode = 0
        $sleepMs = 0
        $outWriter = $null
        $errWriter = $null
        $behaviorPath = $env:MOFU_FAKE_BEHAVIOR
        if ($behaviorPath -and (Test-Path -LiteralPath $behaviorPath)) {
            foreach ($raw in [System.IO.File]::ReadAllLines($behaviorPath, [System.Text.Encoding]::UTF8)) {
                if ($raw.StartsWith('OUT:')) {
                    if ($null -eq $outWriter) {
                        $outWriter = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), (New-Object System.Text.UTF8Encoding($false)))
                        $outWriter.AutoFlush = $true
                    }
                    $outWriter.WriteLine($raw.Substring(4))
                } elseif ($raw.StartsWith('ERR:')) {
                    if ($null -eq $errWriter) {
                        $errWriter = New-Object System.IO.StreamWriter([Console]::OpenStandardError(), (New-Object System.Text.UTF8Encoding($false)))
                        $errWriter.AutoFlush = $true
                    }
                    $errWriter.WriteLine($raw.Substring(4))
                } elseif ($raw.StartsWith('EXIT:')) {
                    $exitCode = [int]$raw.Substring(5)
                } elseif ($raw.StartsWith('SLEEP:')) {
                    $sleepMs = [int]$raw.Substring(6)
                }
            }
        }
        if ($sleepMs -gt 0) { Start-Sleep -Milliseconds $sleepMs }
        if ($null -ne $outWriter) { $outWriter.Flush() }
        if ($null -ne $errWriter) { $errWriter.Flush() }
        exit $exitCode
        """;

    private const string ShellFakeJavaScript = """
        #!/bin/sh
        if [ -n "$MOFU_FAKE_ARGS_OUT" ]; then
          {
            printf 'CWD=%s\n' "$PWD"
            printf 'COUNT=%s\n' "$#"
            for a in "$@"; do printf 'ARG=%s\n' "$a"; done
            for n in JAVA_TOOL_OPTIONS _JAVA_OPTIONS JDK_JAVA_OPTIONS JAVA_OPTIONS MOFU_FAKE_CUSTOM; do
              if printenv "$n" >/dev/null 2>&1; then printf 'ENV:%s=%s\n' "$n" "$(printenv "$n")"; else printf 'ENV:%s=<unset>\n' "$n"; fi
            done
          } > "$MOFU_FAKE_ARGS_OUT"
        fi
        exitCode=0
        sleepMs=0
        if [ -n "$MOFU_FAKE_BEHAVIOR" ] && [ -f "$MOFU_FAKE_BEHAVIOR" ]; then
          while IFS= read -r line; do
            case "$line" in
              OUT:*) printf '%s\n' "${line#OUT:}" ;;
              ERR:*) printf '%s\n' "${line#ERR:}" >&2 ;;
              EXIT:*) exitCode="${line#EXIT:}" ;;
              SLEEP:*) sleepMs="${line#SLEEP:}" ;;
            esac
          done < "$MOFU_FAKE_BEHAVIOR"
        fi
        if [ "$sleepMs" -gt 0 ] 2>/dev/null; then sleep "$((sleepMs / 1000))"; fi
        exit "$exitCode"
        """;
}
