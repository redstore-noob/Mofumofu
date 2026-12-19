using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Modrinth;
using Xunit;

namespace MofuCore.Tests;

public sealed class CurseForgeBundleMakeTests : IDisposable
{
    private readonly string _root;
    private readonly string _contentDirectory;

    public CurseForgeBundleMakeTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        _contentDirectory = Path.Combine(_root, "instance");
        Directory.CreateDirectory(Path.Combine(_contentDirectory, "mods"));
        Directory.CreateDirectory(Path.Combine(_contentDirectory, "config"));
        Directory.CreateDirectory(Path.Combine(_contentDirectory, "resourcepacks"));
        Directory.CreateDirectory(Path.Combine(_contentDirectory, "saves", "World"));
        File.WriteAllText(Path.Combine(_contentDirectory, "mods", "a.jar"), "mod-a");
        File.WriteAllText(Path.Combine(_contentDirectory, "mods", "b.jar.disabled"), "mod-b");
        File.WriteAllText(Path.Combine(_contentDirectory, "config", "server.toml"), "cfg");
        File.WriteAllText(Path.Combine(_contentDirectory, "options.txt"), "lang:zh_cn");
        File.WriteAllText(Path.Combine(_contentDirectory, "saves", "World", "level.dat"), "world");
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

    private sealed class InlineProgress<T> : IProgress<T>
    {
        public List<T> Reports { get; } = [];
        public void Report(T value) => Reports.Add(value);
    }

    [Fact]
    public async Task Export_writes_curseforge_manifest_and_overrides()
    {
        string iconPath = Path.Combine(_root, "icon.png");
        File.WriteAllBytes(iconPath, [0x89, 0x50, 0x4E, 0x47]);
        string outputPath = Path.Combine(_root, "out", "create-1.2.0.zip");

        ModpackExportOptions options = new()
        {
            PackName = "Create Mechanical",
            PackVersion = "1.2.0",
            Author = "Tester",
            MinecraftVersion = "1.20.1",
            LoaderName = "Forge",
            LoaderVersion = "47.3.0",
            IconPngPath = iconPath,
            IncludedPaths = ["mods/a.jar", "config", "options.txt"],
        };

        InlineProgress<ModpackExportProgress> progress = new();
        CurseForgeExportResult result = await CurseForgeBundleMake.ExportAsync(options, _contentDirectory, outputPath, progress);

        Assert.Equal(outputPath, result.OutputPath);
        Assert.Equal(3, result.OverrideFiles);
        Assert.Empty(result.Warnings);
        Assert.True(File.Exists(outputPath));
        Assert.NotEmpty(progress.Reports);
        Assert.Equal("完成", progress.Reports[^1].Phase);

        using ZipArchive archive = ZipFile.OpenRead(outputPath);
        string[] names = [.. archive.Entries.Select(entry => entry.FullName)];
        Assert.Contains("manifest.json", names);
        Assert.Contains("overrides/mods/a.jar", names);
        Assert.Contains("overrides/config/server.toml", names);
        Assert.Contains("overrides/options.txt", names);
        Assert.Contains("overrides/icon.png", names);
        Assert.DoesNotContain("overrides/mods/b.jar.disabled", names);
        Assert.DoesNotContain("overrides/saves/World/level.dat", names);

        using Stream manifestStream = archive.GetEntry("manifest.json")!.Open();
        using JsonDocument manifest = JsonDocument.Parse(manifestStream);
        JsonElement root = manifest.RootElement;
        Assert.Equal("minecraftModpack", root.GetProperty("manifestType").GetString());
        Assert.Equal(1, root.GetProperty("manifestVersion").GetInt32());
        Assert.Equal("Create Mechanical", root.GetProperty("name").GetString());
        Assert.Equal("1.2.0", root.GetProperty("version").GetString());
        Assert.Equal("Tester", root.GetProperty("author").GetString());
        Assert.Equal("overrides", root.GetProperty("overrides").GetString());
        Assert.Equal(0, root.GetProperty("files").GetArrayLength());
        JsonElement minecraft = root.GetProperty("minecraft");
        Assert.Equal("1.20.1", minecraft.GetProperty("version").GetString());
        JsonElement loader = Assert.Single(minecraft.GetProperty("modLoaders").EnumerateArray());
        Assert.Equal("forge-47.3.0", loader.GetProperty("id").GetString());
        Assert.True(loader.GetProperty("primary").GetBoolean());
    }

    [Fact]
    public void BuildManifestJson_omits_loaders_for_vanilla()
    {
        ModpackExportOptions options = new()
        {
            PackName = "Vanilla Pack",
            PackVersion = "",
            MinecraftVersion = "1.21.4",
            LoaderName = "Vanilla",
            LoaderVersion = "",
        };

        using JsonDocument manifest = JsonDocument.Parse(CurseForgeBundleMake.BuildManifestJson(options));
        Assert.Equal("1.0.0", manifest.RootElement.GetProperty("version").GetString());
        Assert.Equal(0, manifest.RootElement.GetProperty("minecraft").GetProperty("modLoaders").GetArrayLength());
    }

    [Fact]
    public async Task Export_rejects_empty_selection()
    {
        ModpackExportOptions options = new()
        {
            PackName = "Empty",
            MinecraftVersion = "1.20.1",
            IncludedPaths = ["mods/not-there.jar"],
        };

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CurseForgeBundleMake.ExportAsync(options, _contentDirectory, Path.Combine(_root, "empty.zip")));
        Assert.Contains("没有勾选", error.Message);
    }
}
