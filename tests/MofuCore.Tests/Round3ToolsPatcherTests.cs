using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using MofuCore.Tools;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Round3 回归：模组版本修改工具对真实 quilt.mod.json（quilt_loader.depends 数组）的支持，
/// 以及 mods.toml 里表头 / modId / versionRange 行尾注释下的读取与原地替换（保留注释与 CRLF）。
/// </summary>
public sealed class Round3ToolsPatcherTests : IDisposable
{
    private readonly string _root;

    public Round3ToolsPatcherTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-patcher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private const string QuiltJson =
        "{\"schema_version\":1,\"quilt_loader\":{\"group\":\"com.example\",\"id\":\"example\",\"version\":\"1.0.0\"," +
        "\"depends\":[{\"id\":\"quilt_loader\",\"versions\":\">=0.19.1\"}," +
        "{\"id\":\"minecraft\",\"versions\":\">=1.20.1 <1.20.5\"}," +
        "{\"id\":\"quilted_fabric_api\",\"versions\":\">=7.0.0\",\"optional\":true}]}}";

    [Fact]
    public void InspectJson_reads_quilt_loader_depends_array()
    {
        ModVersionInfo info = ModVersionPatcher.InspectJson(ModMetadataKind.Quilt, "quilt.mod.json", QuiltJson);

        Assert.Equal(">=1.20.1 <1.20.5", info.MinecraftVersion);
        Assert.Contains("quilt_loader = >=0.19.1", info.OtherDependencies);
        Assert.Contains("quilted_fabric_api = >=7.0.0", info.OtherDependencies);
    }

    [Fact]
    public void PatchJsonText_updates_quilt_loader_minecraft_versions_and_keeps_other_deps()
    {
        string patched = ModVersionPatcher.PatchJsonText(QuiltJson, ">=1.21", out string? oldVersion);

        Assert.Equal(">=1.20.1 <1.20.5", oldVersion);
        ModVersionInfo info = ModVersionPatcher.InspectJson(ModMetadataKind.Quilt, "quilt.mod.json", patched);
        Assert.Equal(">=1.21", info.MinecraftVersion);
        Assert.Contains("quilt_loader = >=0.19.1", info.OtherDependencies);
        Assert.Contains("quilted_fabric_api = >=7.0.0", info.OtherDependencies);
        Assert.Contains("\"optional\": true", patched);
        Assert.Contains("\"schema_version\": 1", patched);
    }

    [Fact]
    public void Patch_rewrites_real_quilt_mod_jar_end_to_end()
    {
        string source = Path.Combine(_root, "quilt-mod.jar");
        using (FileStream stream = File.Create(source))
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("quilt.mod.json");
            using StreamWriter writer = new(entry.Open(), new UTF8Encoding(false));
            writer.Write(QuiltJson);
        }

        string output = Path.Combine(_root, "quilt-mod-out.jar");
        ModVersionPatchResult result = ModVersionPatcher.Patch(source, output, "[1.21,1.22)");

        Assert.True(result.Success, result.Message);
        Assert.Equal(">=1.20.1 <1.20.5", result.OldVersion);
        ModVersionInfo info = ModVersionPatcher.Inspect(output)!;
        Assert.Equal(ModMetadataKind.Quilt, info.Kind);
        Assert.Equal("[1.21,1.22)", info.MinecraftVersion);
        Assert.Contains("quilt_loader = >=0.19.1", info.OtherDependencies);
    }

    [Fact]
    public void InspectToml_handles_inline_comments_after_mod_id_and_version_range()
    {
        const string toml =
            "[[dependencies.x]] # 依赖段\n" +
            "  modId = \"minecraft\" # 游戏本体\n" +
            "  mandatory = true\n" +
            "  versionRange = \"[1.20,1.21)\" # 版本范围\n";

        ModVersionInfo info = ModVersionPatcher.InspectToml(ModMetadataKind.Forge, "META-INF/mods.toml", toml);

        Assert.Equal("[1.20,1.21)", info.MinecraftVersion);
    }

    [Fact]
    public void PatchTomlText_handles_inline_comments_and_preserves_comments_and_crlf()
    {
        const string toml =
            "[[dependencies.x]] # 依赖段\r\n" +
            "  modId = \"minecraft\" # 游戏本体\r\n" +
            "  mandatory = true\r\n" +
            "  versionRange = \"[1.20,1.21)\" # 版本范围\r\n";

        string patched = ModVersionPatcher.PatchTomlText(toml, "[1.21,1.22)", out string? oldVersion);

        Assert.Equal("[1.20,1.21)", oldVersion);
        Assert.Contains("[[dependencies.x]] # 依赖段\r\n", patched);
        Assert.Contains("  modId = \"minecraft\" # 游戏本体\r\n", patched);
        Assert.Contains("  versionRange = \"[1.21,1.22)\" # 版本范围\r\n", patched);
        ModVersionInfo info = ModVersionPatcher.InspectToml(ModMetadataKind.Forge, "META-INF/mods.toml", patched);
        Assert.Equal("[1.21,1.22)", info.MinecraftVersion);
    }
}
