using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using MofuCore.Tools;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 模组版本字符串修改工具：JSON（fabric / quilt）与 TOML（forge / neoforge）两条路径，
/// 外加真实 jar 的端到端读写。
/// </summary>
public sealed class ModVersionPatcherTests : IDisposable
{
    private readonly string _root;

    public ModVersionPatcherTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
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

    [Fact]
    public void Disclaimer_is_exposed_verbatim()
    {
        Assert.Equal("本功能仅对mod对应的Minecraft版本作字符串修改，不保证可用", ModVersionPatcher.Disclaimer);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ValidateVersion_rejects_blank(string? value)
    {
        Assert.Equal("请填写目标版本范围。", ModVersionPatcher.ValidateVersion(value));
    }

    [Theory]
    [InlineData("\"1.20\"")]
    [InlineData("'1.20'")]
    [InlineData("1.20\n1.21")]
    [InlineData("1.20\r1.21")]
    public void ValidateVersion_rejects_quotes_and_line_breaks(string value)
    {
        Assert.NotNull(ModVersionPatcher.ValidateVersion(value));
    }

    [Theory]
    [InlineData(">=1.20.1 <1.21")]
    [InlineData("[1.21,1.22)")]
    [InlineData("1.21.1")]
    public void ValidateVersion_accepts_plain_ranges(string value)
    {
        Assert.Null(ModVersionPatcher.ValidateVersion(value));
    }

    [Fact]
    public void InspectJson_separates_minecraft_from_other_dependencies()
    {
        ModVersionInfo info = ModVersionPatcher.InspectJson(ModMetadataKind.Fabric, "fabric.mod.json",
            "{\"depends\":{\"minecraft\":\">=1.20.1\",\"fabricloader\":\">=0.15.0\"}}");

        Assert.Equal(ModMetadataKind.Fabric, info.Kind);
        Assert.Equal("fabric.mod.json", info.EntryName);
        Assert.Equal(">=1.20.1", info.MinecraftVersion);
        Assert.Contains("fabricloader = >=0.15.0", info.OtherDependencies);
    }

    [Fact]
    public void InspectJson_without_depends_reports_no_version()
    {
        ModVersionInfo info = ModVersionPatcher.InspectJson(ModMetadataKind.Quilt, "quilt.mod.json", "{\"schemaVersion\":1}");

        Assert.Null(info.MinecraftVersion);
        Assert.Empty(info.OtherDependencies);
    }

    [Fact]
    public void PatchJsonText_replaces_only_the_minecraft_entry()
    {
        string patched = ModVersionPatcher.PatchJsonText(
            "{\"depends\":{\"minecraft\":\">=1.20.1\",\"fabricloader\":\">=0.15.0\"}}",
            ">=1.21", out string? oldVersion);

        Assert.Equal(">=1.20.1", oldVersion);
        ModVersionInfo info = ModVersionPatcher.InspectJson(ModMetadataKind.Fabric, "fabric.mod.json", patched);
        Assert.Equal(">=1.21", info.MinecraftVersion);
        Assert.Contains("fabricloader = >=0.15.0", info.OtherDependencies);
    }

    [Fact]
    public void PatchJsonText_collapses_version_array()
    {
        string patched = ModVersionPatcher.PatchJsonText(
            "{\"depends\":{\"minecraft\":[\"1.20.1\",\"1.20.2\"]}}", "1.21", out string? oldVersion);

        Assert.Equal("1.20.1 或 1.20.2", oldVersion);
        ModVersionInfo info = ModVersionPatcher.InspectJson(ModMetadataKind.Fabric, "fabric.mod.json", patched);
        Assert.Equal("1.21", info.MinecraftVersion);
    }

    [Fact]
    public void PatchJsonText_keeps_original_key_casing()
    {
        string patched = ModVersionPatcher.PatchJsonText(
            "{\"depends\":{\"Minecraft\":\">=1.20\"}}", ">=1.21", out _);

        Assert.Contains("\"Minecraft\"", patched);
    }

    [Fact]
    public void PatchJsonText_without_minecraft_dependency_throws()
    {
        Assert.Throws<InvalidDataException>(() =>
            ModVersionPatcher.PatchJsonText("{\"depends\":{\"fabricloader\":\">=0.15.0\"}}", "1.21", out _));
    }

    [Fact]
    public void PatchJsonText_with_broken_json_throws()
    {
        Assert.Throws<InvalidDataException>(() => ModVersionPatcher.PatchJsonText("{ not json", "1.21", out _));
    }

    private const string ForgeToml =
        "modLoader=\"javafml\"\n" +
        "loaderVersion=\"[47,)\"\n" +
        "\n" +
        "[[dependencies.example]]\n" +
        "    modId=\"minecraft\"\n" +
        "    mandatory=true\n" +
        "    versionRange=\"[1.20.1,1.21)\"\n" +
        "\n" +
        "[[dependencies.example]]\n" +
        "    modId=\"forge\"\n" +
        "    mandatory=true\n" +
        "    versionRange=\"[47,)\"\n";

    [Fact]
    public void InspectToml_reads_minecraft_block_and_other_blocks()
    {
        ModVersionInfo info = ModVersionPatcher.InspectToml(ModMetadataKind.Forge, "META-INF/mods.toml", ForgeToml);

        Assert.Equal("[1.20.1,1.21)", info.MinecraftVersion);
        Assert.Contains("forge = [47,)", info.OtherDependencies);
    }

    [Fact]
    public void PatchTomlText_only_rewrites_the_minecraft_range()
    {
        string patched = ModVersionPatcher.PatchTomlText(ForgeToml, "[1.21,1.22)", out string? oldVersion);

        Assert.Equal("[1.20.1,1.21)", oldVersion);
        Assert.Contains("versionRange=\"[1.21,1.22)\"", patched);
        Assert.Contains("versionRange=\"[47,)\"", patched);
        Assert.Contains("loaderVersion=\"[47,)\"", patched);

        ModVersionInfo info = ModVersionPatcher.InspectToml(ModMetadataKind.Forge, "META-INF/mods.toml", patched);
        Assert.Equal("[1.21,1.22)", info.MinecraftVersion);
        Assert.Contains("forge = [47,)", info.OtherDependencies);
    }

    [Fact]
    public void PatchTomlText_supports_single_quotes()
    {
        const string toml = "[[dependencies.x]]\n  modId='minecraft'\n  versionRange='[1.20,1.21)'\n";
        string patched = ModVersionPatcher.PatchTomlText(toml, "[1.21,1.22)", out string? oldVersion);

        Assert.Equal("[1.20,1.21)", oldVersion);
        Assert.Contains("versionRange='[1.21,1.22)'", patched);
    }

    [Fact]
    public void PatchTomlText_without_minecraft_block_throws()
    {
        const string toml = "[[dependencies.x]]\n    modId=\"forge\"\n    versionRange=\"[47,)\"\n";

        Assert.Throws<InvalidDataException>(() => ModVersionPatcher.PatchTomlText(toml, "[1.21,)", out _));
    }

    [Fact]
    public void Patch_writes_a_new_jar_and_keeps_other_entries()
    {
        string source = CreateJar("fabric", new Dictionary<string, string>
        {
            ["fabric.mod.json"] = "{\"depends\":{\"minecraft\":\">=1.20.1\"}}",
            ["assets/marker.txt"] = "keep-me",
        });
        string output = Path.Combine(_root, "patched.jar");

        ModVersionPatchResult result = ModVersionPatcher.Patch(source, output, ">=1.21");

        Assert.True(result.Success);
        Assert.Equal(">=1.20.1", result.OldVersion);
        Assert.Equal(">=1.21", result.NewVersion);
        Assert.Equal(output, result.OutputPath);
        Assert.Contains(ModVersionPatcher.Disclaimer, result.Message);

        Assert.Equal(">=1.20.1", ModVersionPatcher.Inspect(source)!.MinecraftVersion);
        Assert.Equal(">=1.21", ModVersionPatcher.Inspect(output)!.MinecraftVersion);
        Assert.Equal("keep-me", ReadEntry(output, "assets/marker.txt"));
    }

    [Fact]
    public void Patch_rejects_output_path_equal_to_source()
    {
        string source = CreateJar("same", new Dictionary<string, string>
        {
            ["fabric.mod.json"] = "{\"depends\":{\"minecraft\":\">=1.20.1\"}}",
        });

        ModVersionPatchResult result = ModVersionPatcher.Patch(source, source, ">=1.21");

        Assert.False(result.Success);
        Assert.Contains("输出路径不能和原文件相同", result.Message);
    }

    [Fact]
    public void Patch_rejects_jar_without_known_metadata()
    {
        string source = CreateJar("plain", new Dictionary<string, string> { ["readme.txt"] = "nothing" });
        string output = Path.Combine(_root, "plain-out.jar");

        Assert.Null(ModVersionPatcher.Inspect(source));
        ModVersionPatchResult result = ModVersionPatcher.Patch(source, output, ">=1.21");

        Assert.False(result.Success);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Patch_rejects_invalid_version_before_touching_disk()
    {
        string source = CreateJar("invalid", new Dictionary<string, string>
        {
            ["fabric.mod.json"] = "{\"depends\":{\"minecraft\":\">=1.20.1\"}}",
        });
        string output = Path.Combine(_root, "invalid-out.jar");

        ModVersionPatchResult result = ModVersionPatcher.Patch(source, output, "\"1.21\"");

        Assert.False(result.Success);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Patch_supports_forge_toml_jars()
    {
        string source = CreateJar("forge", new Dictionary<string, string>
        {
            ["META-INF/mods.toml"] = ForgeToml,
            ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\n",
        });
        string output = Path.Combine(_root, "forge-out.jar");

        ModVersionPatchResult result = ModVersionPatcher.Patch(source, output, "[1.21,1.22)");

        Assert.True(result.Success);
        Assert.Equal(ModMetadataKind.Forge, ModVersionPatcher.Inspect(output)!.Kind);
        Assert.Equal("[1.21,1.22)", ModVersionPatcher.Inspect(output)!.MinecraftVersion);
        Assert.Contains("Manifest-Version: 1.0", ReadEntry(output, "META-INF/MANIFEST.MF"));
    }

    [Fact]
    public void Inspect_throws_for_missing_file()
    {
        Assert.Throws<FileNotFoundException>(() => ModVersionPatcher.Inspect(Path.Combine(_root, "nope.jar")));
    }

    private string CreateJar(string name, Dictionary<string, string> entries)
    {
        string path = Path.Combine(_root, name + ".jar");
        using (FileStream stream = File.Create(path))
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create))
        {
            foreach (KeyValuePair<string, string> pair in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(pair.Key);
                using StreamWriter writer = new(entry.Open());
                writer.Write(pair.Value);
            }
        }

        return path;
    }

    private static string ReadEntry(string jar, string entryName)
    {
        using ZipArchive archive = ZipFile.OpenRead(jar);
        ZipArchiveEntry entry = archive.GetEntry(entryName)!;
        using StreamReader reader = new(entry.Open());
        return reader.ReadToEnd();
    }
}
