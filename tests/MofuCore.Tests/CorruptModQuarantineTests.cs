using System.IO.Compression;
using System.Text;
using MofuCore.Mods;
using Xunit;

namespace MofuCore.Tests;

public sealed class CorruptModQuarantineTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", "quarantine-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Mods => Path.Combine(_root, "mods");

    private void WriteValidJar(string name)
    {
        Directory.CreateDirectory(Mods);
        using FileStream stream = File.Create(Path.Combine(Mods, name));
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry("fabric.mod.json");
        using StreamWriter writer = new(entry.Open(), new UTF8Encoding(false));
        writer.Write("{\"schemaVersion\":1,\"id\":\"demo\",\"version\":\"1.0.0\"}");
    }

    private void WriteBytes(string name, byte[] bytes)
    {
        Directory.CreateDirectory(Mods);
        File.WriteAllBytes(Path.Combine(Mods, name), bytes);
    }

    [Fact]
    public void Corrupt_placeholder_jars_are_renamed_disabled_and_valid_jars_are_untouched()
    {
        WriteValidJar("real-mod-1.0.jar");
        byte[] placeholder = Encoding.UTF8.GetBytes("demo mod placeholder");
        WriteBytes("sodium-fabric-0.6.0.jar", placeholder);
        WriteBytes("empty.jar", []);
        WriteBytes("notes.txt", placeholder);
        Directory.CreateDirectory(Path.Combine(Mods, "sub"));
        WriteBytes("sub/nested.jar", placeholder);
        List<string> logs = [];

        CorruptModQuarantineResult result = CorruptModQuarantine.Quarantine(_root, logs.Add);

        Assert.Equal(2, result.QuarantinedCount);
        Assert.Contains("sodium-fabric-0.6.0.jar", result.Files);
        Assert.Contains("empty.jar", result.Files);
        Assert.True(File.Exists(Path.Combine(Mods, "real-mod-1.0.jar")));
        Assert.False(File.Exists(Path.Combine(Mods, "sodium-fabric-0.6.0.jar")));
        Assert.True(File.Exists(Path.Combine(Mods, "sodium-fabric-0.6.0.jar.disabled")));
        Assert.Equal(placeholder, File.ReadAllBytes(Path.Combine(Mods, "sodium-fabric-0.6.0.jar.disabled")));
        Assert.False(File.Exists(Path.Combine(Mods, "empty.jar")));
        Assert.True(File.Exists(Path.Combine(Mods, "empty.jar.disabled")));
        // 非 jar、子目录内文件与有效模组完全不碰。
        Assert.True(File.Exists(Path.Combine(Mods, "notes.txt")));
        Assert.True(File.Exists(Path.Combine(Mods, "sub", "nested.jar")));
        Assert.Contains(logs, line => line.Contains("2 个损坏的模组文件", StringComparison.Ordinal) && line.Contains("sodium-fabric-0.6.0.jar", StringComparison.Ordinal));

        // 幂等：再次启动不会重复计数，也不会改动已隔离文件。
        CorruptModQuarantineResult second = CorruptModQuarantine.Quarantine(_root);
        Assert.Equal(0, second.QuarantinedCount);
        Assert.True(File.Exists(Path.Combine(Mods, "sodium-fabric-0.6.0.jar.disabled")));
    }

    [Fact]
    public void Existing_disabled_target_is_never_overwritten()
    {
        WriteValidJar("x.jar.disabled"); // 内容无关：不会被扫描
        WriteBytes("x.jar", Encoding.UTF8.GetBytes("demo mod placeholder"));
        File.WriteAllText(Path.Combine(Mods, "x.jar.disabled"), "keep-me");

        CorruptModQuarantineResult result = CorruptModQuarantine.Quarantine(_root);

        Assert.Equal(1, result.QuarantinedCount);
        Assert.False(File.Exists(Path.Combine(Mods, "x.jar")));
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(Mods, "x.jar.disabled")));
        string[] quarantined = Directory.GetFiles(Mods, "x.jar.*.disabled");
        Assert.Single(quarantined);
        Assert.Equal("demo mod placeholder", File.ReadAllText(quarantined[0]));
    }

    [Fact]
    public void Missing_mods_directory_is_a_noop()
    {
        Directory.CreateDirectory(_root);
        CorruptModQuarantineResult result = CorruptModQuarantine.Quarantine(_root);
        Assert.Equal(0, result.QuarantinedCount);
        Assert.Empty(result.Files);
        Assert.False(Directory.Exists(Mods));
    }

    [Fact]
    public void Empty_zip_without_entries_counts_as_corrupt()
    {
        Directory.CreateDirectory(Mods);
        string path = Path.Combine(Mods, "empty-archive.jar");
        using (FileStream stream = File.Create(path))
        using (new ZipArchive(stream, ZipArchiveMode.Create)) { }
        Assert.True(CorruptModQuarantine.IsCorruptArchive(path));
    }
}
