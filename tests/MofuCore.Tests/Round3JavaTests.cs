using System.Diagnostics;
using System.Text;
using MofuCore.Java;
using Xunit;

namespace MofuCore.Tests;

/// <summary>第三轮审查：运行时目录必须带有效安装标记才算已安装；java -version 探测不能因管道写满而死锁。</summary>
public sealed class Round3JavaTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "java-round3-" + Guid.NewGuid().ToString("N"));

    public Round3JavaTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string JavaExeName => OperatingSystem.IsWindows() ? "java.exe" : "java";

    private string CreateRuntimeDirectory(string component, string platform, params string[] files)
    {
        string directory = Path.Combine(_root, "runtime", component, platform);
        foreach (string file in files)
        {
            string path = Path.Combine(directory, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "fake");
            // 真实安装产物的 java 带可执行位，而目录扫描会跳过没有执行权限的 java：
            // 夹具必须对齐真实产物，否则 Unix 上「有效标记」这条路径会被误判成未安装。
            if (!OperatingSystem.IsWindows() && Path.GetFileName(path) == JavaExeName)
            {
                File.SetUnixFileMode(path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }

        return directory;
    }

    private static string Marker(string component, string platform, params string[] files) =>
        "{\"component\":\"" + component + "\",\"platform\":\"" + platform +
        "\",\"versionName\":\"21.0.5\",\"manifestUrl\":\"https://example.invalid/m.json\",\"manifestSha1\":\"" +
        new string('a', 40) + "\",\"installedAtUtc\":\"2026-01-01T00:00:00+00:00\",\"files\":[" +
        string.Join(",", files.Select(file => "\"" + file + "\"")) + "]}";

    [Fact]
    public async Task Runtime_directory_without_install_marker_is_not_listed()
    {
        const string component = "java-runtime-gamma";
        string platform = JavaDownload.PlatformKey;
        CreateRuntimeDirectory(component, platform, Path.Combine("bin", JavaExeName));

        IReadOnlyList<InstalledJavaRuntime> installed = await JavaDownload.GetInstalledRuntimesAsync(_root);

        Assert.Empty(installed);
    }

    [Fact]
    public async Task Runtime_directory_with_corrupt_or_mismatched_marker_is_not_listed()
    {
        const string component = "java-runtime-gamma";
        string platform = JavaDownload.PlatformKey;
        string directory = CreateRuntimeDirectory(component, platform, Path.Combine("bin", JavaExeName));
        File.WriteAllText(Path.Combine(directory, ".mofu-java-runtime.json"), "{not-json");
        Assert.Empty(await JavaDownload.GetInstalledRuntimesAsync(_root));

        // 标记里的组件 / 平台必须和目录名一致（防止把别的组件目录改个名就冒充当已安装运行时）
        File.WriteAllText(Path.Combine(directory, ".mofu-java-runtime.json"),
            Marker("java-runtime-alpha", platform, Path.Combine("bin", JavaExeName).Replace('\\', '/')));
        Assert.Empty(await JavaDownload.GetInstalledRuntimesAsync(_root));

        File.WriteAllText(Path.Combine(directory, ".mofu-java-runtime.json"),
            Marker(component, "windows-x99", Path.Combine("bin", JavaExeName).Replace('\\', '/')));
        Assert.Empty(await JavaDownload.GetInstalledRuntimesAsync(_root));
    }

    [Fact]
    public async Task Runtime_directory_missing_a_file_listed_by_the_marker_is_not_listed()
    {
        const string component = "java-runtime-gamma";
        string platform = JavaDownload.PlatformKey;
        string directory = CreateRuntimeDirectory(component, platform, Path.Combine("bin", JavaExeName));
        string javaFile = Path.Combine("bin", JavaExeName).Replace('\\', '/');
        File.WriteAllText(Path.Combine(directory, ".mofu-java-runtime.json"),
            Marker(component, platform, javaFile, "bin/missing.dll"));

        Assert.Empty(await JavaDownload.GetInstalledRuntimesAsync(_root));
    }

    [Fact]
    public async Task Runtime_directory_with_valid_marker_is_listed()
    {
        const string component = "java-runtime-gamma";
        string platform = JavaDownload.PlatformKey;
        string directory = CreateRuntimeDirectory(component, platform, Path.Combine("bin", JavaExeName));
        string javaFile = Path.Combine("bin", JavaExeName).Replace('\\', '/');
        File.WriteAllText(Path.Combine(directory, ".mofu-java-runtime.json"), Marker(component, platform, javaFile));

        IReadOnlyList<InstalledJavaRuntime> installed = await JavaDownload.GetInstalledRuntimesAsync(_root);

        InstalledJavaRuntime only = Assert.Single(installed);
        Assert.Equal(directory, only.DirectoryPath);
        Assert.Equal(component, only.Component);
        Assert.Equal(platform, only.Platform);
    }

    [Fact]
    public async Task Version_probe_drains_pipes_concurrently_so_large_output_does_not_deadlock()
    {
        // 约 125 KB 输出（远超匿名管道 4 KB 缓冲区）：旧实现先 WaitForExit 再读流，子进程会阻塞在写管道上，
        // 直到探测超时被杀并返回 null。
        string payload = string.Concat(Enumerable.Repeat(new string('x', 99) + "\n", 1250));
        File.WriteAllText(Path.Combine(_root, "payload.txt"), payload, new UTF8Encoding(false));

        ProcessStartInfo startInfo = new()
        {
            WorkingDirectory = _root,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
        };
        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = "cmd.exe";
            startInfo.Arguments = "/d /c \"type payload.txt & echo DONE-MARKER-21\"";
        }
        else
        {
            startInfo.FileName = "/bin/sh";
            startInfo.Arguments = "-c \"cat payload.txt; echo DONE-MARKER-21\"";
        }

        string? output = await JavaPathSearch.RunProcessOutputAsync(startInfo, CancellationToken.None);

        Assert.NotNull(output);
        Assert.Contains("DONE-MARKER-21", output);
        Assert.Contains("xxxxxxxxxx", output);
    }
}
