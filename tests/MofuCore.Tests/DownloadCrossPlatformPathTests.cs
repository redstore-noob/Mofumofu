using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MofuCore.Download.ModpackFormats;
using MofuCore.Download.Minecraft;
using MofuCore.Launch;
using Xunit;
using LibraryResolver = MofuCore.Download.Minecraft.LibraryResolver;

namespace MofuCore.Tests;

/// <summary>
/// 下载与解压的跨平台路径回归：反斜杠 artifact 路径在 Linux 也落到目录层级而不是字面含 '\' 文件名、
/// 路径越界拦截、整合包 overrides 内 Linux 脚本可执行位保留、路径大小写语义。
/// </summary>
public sealed class DownloadCrossPlatformPathTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "dl-path-" + Guid.NewGuid().ToString("N"));

    public DownloadCrossPlatformPathTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public async Task Artifact_path_with_backslashes_resolves_to_nested_path_and_escape_is_rejected()
    {
        string nestedJar = Path.Combine(_root, "libraries", "org", "example", "winstyle", "1.0", "winstyle-1.0.jar");
        Directory.CreateDirectory(Path.GetDirectoryName(nestedJar)!);
        await File.WriteAllTextAsync(nestedJar, "jar-bytes");
        string clientDir = Path.Combine(_root, "versions", "1.0");
        Directory.CreateDirectory(clientDir);
        await File.WriteAllTextAsync(Path.Combine(clientDir, "1.0.jar"), "client");

        JsonElement lib = JsonDocument.Parse("""
            {
              "name": "org.example:winstyle:1.0",
              "downloads": {
                "artifact": {
                  "path": "org\\example\\winstyle\\1.0\\winstyle-1.0.jar",
                  "url": "https://libraries.minecraft.net/org/example/winstyle/1.0/winstyle-1.0.jar",
                  "sha1": "0000000000000000000000000000000000000000",
                  "size": 9
                }
              }
            }
            """).RootElement.Clone();

        MinecraftLibrary typedLib = JsonSerializer.Deserialize<MinecraftLibrary>(lib.GetRawText())!;
        IReadOnlyList<LibraryDownloadPlan> plans = new LibraryResolver().ResolveDownloads(
            [typedLib], MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(true));
        LibraryDownloadPlan plan = Assert.Single(plans);
        if (!OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain('\\', plan.RelativePath);
            Assert.Contains('/', plan.RelativePath);
        }

        var profile = new LaunchProfile
        {
            Id = "1.0", ClientJarVersionId = "1.0", MinecraftDirectory = _root, Libraries = [lib],
        };
        ResolvedLibraries resolved = await new LibraryResolver().ResolveAsync(
            profile, _root, MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(true), default);
        Assert.Contains(resolved.Classpath, p => string.Equals(p, nestedJar, StringComparison.Ordinal));

        // ../../ 路径穿越必须直接报错而不是写出 libraries 目录
        JsonElement evil = JsonDocument.Parse("""
            {
              "name": "org.example:evil:1.0",
              "downloads": { "artifact": { "path": "../../evil.jar", "url": "https://libraries.minecraft.net/evil.jar" } }
            }
            """).RootElement.Clone();
        var evilProfile = new LaunchProfile
        {
            Id = "1.0", ClientJarVersionId = "1.0", MinecraftDirectory = _root, Libraries = [evil],
        };
        await Assert.ThrowsAsync<MinecraftLaunchException>(() =>
            new LibraryResolver().ResolveAsync(evilProfile, _root,
                MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(true), default));
    }

    [Fact]
    public async Task ExtractZipSafelyAsync_preserves_unix_exec_bits_for_modpack_scripts()
    {
        string zipPath = Path.Combine(_root, "pack.zip");
        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var sh = zip.CreateEntry("overrides/scripts/start.sh");
            sh.ExternalAttributes = unchecked((int)(493u << 16)); // 0755
            using (var s = sh.Open()) s.Write(Encoding.UTF8.GetBytes("#!/bin/sh\necho hi\n"));

            var cfg = zip.CreateEntry("overrides/config/a.txt");
            cfg.ExternalAttributes = unchecked((int)(420u << 16)); // 0644
            using (var s = cfg.Open()) s.Write(Encoding.UTF8.GetBytes("a=1"));
        }

        string dest = Path.Combine(_root, "out");
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            await ArchivePathSafety.ExtractZipSafelyAsync(archive, dest, n => n.StartsWith("overrides/"), default);
        }

        string shPath = Path.Combine(dest, "overrides", "scripts", "start.sh");
        string cfgPath = Path.Combine(dest, "overrides", "config", "a.txt");
        Assert.True(File.Exists(shPath));
        Assert.True(File.Exists(cfgPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True((File.GetUnixFileMode(shPath) & UnixFileMode.UserExecute) != 0);
            Assert.False((File.GetUnixFileMode(cfgPath) & UnixFileMode.UserExecute) != 0);
        }
    }
}
