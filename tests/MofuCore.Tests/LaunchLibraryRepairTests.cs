using System.Security.Cryptography;
using System.Text;
using MofuCore.Download.Minecraft;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>启动前依赖库补全：Fabric 元数据解析、补全计划与已完整实例的零操作。</summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class LaunchLibraryRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "launch-repair-" + Guid.NewGuid().ToString("N"));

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

    [Fact]
    public async Task Fabric_metadata_with_non_colon_offset_parses_and_keeps_top_level_hashes()
    {
        WriteVersion("1.21.4", """
        {"id":"1.21.4","mainClass":"net.minecraft.client.Main","libraries":[],"downloads":{"client":{"url":"https://piston-data.mojang.com/v1/objects/a/b.jar","sha1":"0000000000000000000000000000000000000000","size":1}}}
        """);
        WriteVersion("fabric-test", """
        {"id":"fabric-test","inheritsFrom":"1.21.4","releaseTime":"2026-12-18T13:42:11+0000","time":"2026-12-18T13:42:11+0000","type":"release","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","arguments":{"jvm":[],"game":[]},"libraries":[{"name":"org.ow2.asm:asm:9.10.1","url":"https://maven.fabricmc.net/","sha1":"ada2141c0cc52ee8f5c48cd5fa4ce0e794f22236","size":126151}]}
        """);

        MinecraftVersionJson metadata = await new MinecraftDownload(_root)
            .LoadVersionJsonAsync("fabric-test");

        Assert.Equal("2026-12-18T13:42:11+0000", metadata.ReleaseTime);
        IReadOnlyList<LibraryDownloadPlan> plans = new LibraryResolver().ResolveDownloads(
            metadata.Libraries, MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(true));
        LibraryDownloadPlan plan = Assert.Single(plans);
        Assert.Equal("org/ow2/asm/asm/9.10.1/asm-9.10.1.jar".Replace('/', Path.DirectorySeparatorChar),
            plan.RelativePath);
        Assert.Equal("https://maven.fabricmc.net/org/ow2/asm/asm/9.10.1/asm-9.10.1.jar", plan.Url);
        Assert.Equal("ada2141c0cc52ee8f5c48cd5fa4ce0e794f22236", plan.Sha1);
        Assert.Equal(126151, plan.Size);
    }

    [Fact]
    public async Task Repair_is_noop_and_keeps_version_json_when_launch_files_exist()
    {
        byte[] libraryBytes = Encoding.UTF8.GetBytes("library");
        byte[] clientBytes = Encoding.UTF8.GetBytes("client");
        string librarySha1 = Convert.ToHexStringLower(SHA1.HashData(libraryBytes));
        string clientSha1 = Convert.ToHexStringLower(SHA1.HashData(clientBytes));

        WriteFile(Path.Combine(_root, "libraries", "org", "example", "lib", "1.0", "lib-1.0.jar"), libraryBytes);
        WriteFile(Path.Combine(_root, "versions", "instance", "instance.jar"), clientBytes);
        string jsonPath = WriteVersion("instance", """
        {"id":"instance","mainClass":"net.minecraft.client.Main","libraries":[{"name":"org.example:lib:1.0","downloads":{"artifact":{"path":"org/example/lib/1.0/lib-1.0.jar","url":"https://libraries.minecraft.net/org/example/lib/1.0/lib-1.0.jar","sha1":"__LIB_SHA1__","size":__LIB_SIZE__}}}],"downloads":{"client":{"url":"https://piston-data.mojang.com/v1/objects/a/a.jar","sha1":"__CLIENT_SHA1__","size":__CLIENT_SIZE__}}}
        """
            .Replace("__LIB_SHA1__", librarySha1)
            .Replace("__LIB_SIZE__", libraryBytes.Length.ToString())
            .Replace("__CLIENT_SHA1__", clientSha1)
            .Replace("__CLIENT_SIZE__", clientBytes.Length.ToString()));
        string before = await File.ReadAllTextAsync(jsonPath);

        int repaired = await new MinecraftDownload(_root).RepairMissingLaunchFilesAsync(
            "instance", "instance", MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(true));

        Assert.Equal(0, repaired);
        Assert.Equal(before, await File.ReadAllTextAsync(jsonPath));
    }

    [Fact]
    public async Task Repair_failure_reports_missing_download_and_leaves_file_absent()
    {
        WriteVersion("broken", """
        {"id":"broken","mainClass":"net.minecraft.client.Main","libraries":[{"name":"org.example:lib:1.0","downloads":{"artifact":{"path":"org/example/lib/1.0/lib-1.0.jar","url":"https://untrusted.example/lib.jar","sha1":"0000000000000000000000000000000000000000","size":3}}}]}
        """);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).RepairMissingLaunchFilesAsync(
                "broken", "broken", MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(true)));

        Assert.Contains("依赖文件补全失败（1/1）", error.Message);
        Assert.False(File.Exists(Path.Combine(_root, "libraries", "org", "example", "lib", "1.0", "lib-1.0.jar")));
    }

    private string WriteVersion(string versionId, string json)
    {
        string path = Path.Combine(_root, "versions", versionId, versionId + ".json");
        WriteFile(path, Encoding.UTF8.GetBytes(json));
        return path;
    }

    private static void WriteFile(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }
}
