using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Download.Mcbbs;
using MofuCore.Download.ModpackFormats;
using MofuCore.Download.Modrinth;
using MofuCore.Download.Prism;
using MofuCore.Download.CurseForge;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 第三轮整合包导出回归：MCBBS 导出必须按实际写入压缩包的字节计算哈希、只声明成功写入的文件，
/// 三种导出器的加载器映射必须接受与导入端一致的别名（fabric-loader / net.fabricmc.fabric-loader 等）。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class Round3DownloadExportTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "round3-download-export-" + Guid.NewGuid().ToString("N"));

    public Round3DownloadExportTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        McbbsBundleMake.BeforeCopyFileForTests = null;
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
    public async Task Mcbbs_export_hash_matches_archived_bytes_when_source_changes_before_copy()
    {
        string content = CreateContent(("mods/a.jar", "original-bytes"), ("options.txt", "lang:zh_cn"));
        string zipPath = Path.Combine(_root, "out", "changed-source.zip");
        ModpackExportOptions options = ExportOptions("Changed Source", "Fabric", "0.15.11", "mods/a.jar", "options.txt");

        // 模拟哈希完成后、复制前源文件被外部改写：清单哈希必须对应最终进入压缩包的内容。
        McbbsBundleMake.BeforeCopyFileForTests = sourcePath =>
        {
            if (sourcePath.EndsWith("a.jar", StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllText(sourcePath, "rewritten-before-copy");
            }
        };

        McbbsExportResult exported = await McbbsBundleMake.ExportAsync(options, content, zipPath);
        McbbsBundleMake.BeforeCopyFileForTests = null;

        Assert.Equal(2, exported.OverrideFiles);
        Assert.Empty(exported.Warnings);
        Assert.Equal("rewritten-before-copy", ReadEntryText(zipPath, "overrides/mods/a.jar"));

        using (JsonDocument pack = JsonDocument.Parse(ReadEntryText(zipPath, "mcbbs.packmeta")))
        {
            JsonElement entry = pack.RootElement.GetProperty("files").EnumerateArray()
                .Single(file => file.GetProperty("path").GetString() == "mods/a.jar");
            Assert.Equal(Sha1Hex("rewritten-before-copy"), entry.GetProperty("hash").GetString());
        }

        // 重新导入必须校验通过（旧实现会把 original-bytes 的哈希写进清单，导入时报 AddonFile 校验失败）。
        ModpackFormatInstallResult imported = await McbbsModpackInstall.InstallAsync(
            zipPath, Path.Combine(_root, "reimport-changed"), new McbbsInstallOptions { InstallLoader = false });
        Assert.True(imported.Success, string.Join("; ", imported.Errors));
        Assert.Empty(imported.Errors);
        Assert.Equal(
            "rewritten-before-copy",
            File.ReadAllText(Path.Combine(_root, "reimport-changed", "versions", "Changed Source", "mods", "a.jar")));
    }

    [Fact]
    public async Task Mcbbs_export_does_not_declare_payload_that_failed_to_copy()
    {
        string content = CreateContent(("mods/a.jar", "jar-a"), ("mods/b.jar", "jar-b"));
        string zipPath = Path.Combine(_root, "out", "failed-copy.zip");
        ModpackExportOptions options = ExportOptions("Failed Copy", "Fabric", "0.15.11", "mods/a.jar", "mods/b.jar");

        McbbsBundleMake.BeforeCopyFileForTests = sourcePath =>
        {
            if (sourcePath.EndsWith("b.jar", StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("simulated copy failure");
            }
        };

        McbbsExportResult exported = await McbbsBundleMake.ExportAsync(options, content, zipPath);
        McbbsBundleMake.BeforeCopyFileForTests = null;

        Assert.Equal(1, exported.OverrideFiles);
        Assert.Contains(exported.Warnings, warning => warning.Contains("mods/b.jar"));

        string[] entryNames = ReadEntryNames(zipPath);
        Assert.Contains("overrides/mods/a.jar", entryNames);
        Assert.DoesNotContain("overrides/mods/b.jar", entryNames);

        using JsonDocument pack = JsonDocument.Parse(ReadEntryText(zipPath, "mcbbs.packmeta"));
        string[] declared = pack.RootElement.GetProperty("files").EnumerateArray()
            .Select(file => file.GetProperty("path").GetString()!)
            .ToArray();
        Assert.Equal(["mods/a.jar"], declared);
    }

    [Theory]
    [InlineData("net.fabricmc.fabric-loader", "fabric-loader")]
    [InlineData("fabric-loader", "fabric-loader")]
    [InlineData("org.quiltmc.quilt-loader", "quilt-loader")]
    [InlineData("net.minecraftforge.forge", "forge")]
    [InlineData("net.neoforged.neoforge", "neoforge")]
    [InlineData("Vanilla", null)]
    public async Task Modrinth_export_maps_loader_aliases_to_dependency_keys(string loaderName, string? expectedKey)
    {
        string content = CreateContent(("options.txt", "lang:zh_cn"));
        string zipPath = Path.Combine(_root, "out", "modrinth-alias-" + Guid.NewGuid().ToString("N") + ".mrpack");
        ModpackExportOptions options = ExportOptions("Alias Pack", loaderName, "0.15.11", "options.txt");
        options.ResolveModrinthLinks = false;

        await ModrinthBundleMake.ExportAsync(options, content, zipPath);

        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        using Stream stream = archive.GetEntry("modrinth.index.json")!.Open();
        using JsonDocument index = JsonDocument.Parse(stream);
        Dictionary<string, string> dependencies = index.RootElement.GetProperty("dependencies").EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.GetString()!);
        if (expectedKey is null)
        {
            Assert.Equal(["minecraft"], dependencies.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray());
        }
        else
        {
            Assert.Equal("0.15.11", dependencies[expectedKey]);
            Assert.Equal("1.20.1", dependencies["minecraft"]);
        }
    }

    [Theory]
    [InlineData("net.fabricmc.fabric-loader", "net.fabricmc.fabric-loader")]
    [InlineData("org.quiltmc.quilt-loader", "org.quiltmc.quilt-loader")]
    [InlineData("net.minecraftforge.forge", "net.minecraftforge")]
    [InlineData("net.neoforged.neoforge", "net.neoforged")]
    [InlineData("minecraft", null)]
    public async Task Prism_export_maps_loader_aliases_to_component_uids(string loaderName, string? expectedUid)
    {
        string content = CreateContent(("options.txt", "lang:zh_cn"));
        string zipPath = Path.Combine(_root, "out", "prism-alias-" + Guid.NewGuid().ToString("N") + ".zip");
        ModpackExportOptions options = ExportOptions("Alias Pack", loaderName, "0.15.11", "options.txt");

        await PrismBundleMake.ExportAsync(options, content, zipPath);

        using JsonDocument pack = JsonDocument.Parse(ReadEntryText(zipPath, "mmc-pack.json"));
        Dictionary<string, string> components = pack.RootElement.GetProperty("components").EnumerateArray()
            .ToDictionary(component => component.GetProperty("uid").GetString()!, component => component.GetProperty("version").GetString()!);
        if (expectedUid is null)
        {
            Assert.Equal(["net.minecraft"], components.Keys.ToArray());
        }
        else
        {
            Assert.Equal("0.15.11", components[expectedUid]);
            Assert.Equal("1.20.1", components["net.minecraft"]);
        }
    }

    [Theory]
    [InlineData("fabric-loader", "fabric")]
    [InlineData("net.fabricmc.fabric-loader", "fabric")]
    [InlineData("org.quiltmc.quilt-loader", "quilt")]
    [InlineData("net.minecraftforge", "forge")]
    [InlineData("net.neoforged.neoforge", "neoforge")]
    [InlineData("minecraft", null)]
    public void CurseForge_export_maps_loader_aliases_to_modloader_ids(string loaderName, string? expectedPrefix)
    {
        ModpackExportOptions options = ExportOptions("Alias Pack", loaderName, "0.15.11", "options.txt");

        using JsonDocument manifest = JsonDocument.Parse(CurseForgeBundleMake.BuildManifestJson(options));
        JsonElement[] modLoaders = manifest.RootElement.GetProperty("minecraft").GetProperty("modLoaders")
            .EnumerateArray().ToArray();
        if (expectedPrefix is null)
        {
            Assert.Empty(modLoaders);
        }
        else
        {
            JsonElement loader = Assert.Single(modLoaders);
            Assert.Equal(expectedPrefix + "-0.15.11", loader.GetProperty("id").GetString());
            Assert.True(loader.GetProperty("primary").GetBoolean());
        }
    }

    private string CreateContent(params (string Path, string Content)[] files)
    {
        string root = Path.Combine(_root, "content-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        foreach ((string relative, string content) in files)
        {
            string target = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            string? directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(target, content);
        }
        return root;
    }

    private static ModpackExportOptions ExportOptions(
        string packName, string loaderName, string loaderVersion, params string[] included) => new()
    {
        PackName = packName,
        PackVersion = "1.2.3",
        Author = "Tester",
        Description = "demo pack",
        MinecraftVersion = "1.20.1",
        LoaderName = loaderName,
        LoaderVersion = loaderVersion,
        IncludedPaths = included.ToList(),
        ResolveModrinthLinks = false,
    };

    private static string Sha1Hex(string content) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(content)));

    private static string[] ReadEntryNames(string zipPath)
    {
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        return archive.Entries.Select(entry => entry.FullName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
    }

    private static string ReadEntryText(string zipPath, string entryName)
    {
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        ZipArchiveEntry entry = archive.GetEntry(entryName)
            ?? throw new InvalidOperationException("压缩包里缺少条目：" + entryName);
        using StreamReader reader = new(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
