using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using MofuCore.Download.Minecraft;
using MofuCore.Mods;
using MofuCore.Tools;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Round3 回归：mods.toml 解析（ModJarReader 与 InstanceHealth 使用的 ModMetadataReader 两处）必须像 TOML 一样接受
/// 表头 / 键后的行尾注释、单层 [dependencies.模块] 依赖表，以及多行字符串（含起始行上的内容）。
/// </summary>
public sealed class Round3ModsTests : IDisposable
{
    private readonly string _root;

    public Round3ModsTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-mods-" + Guid.NewGuid().ToString("N"));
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

    private string WriteJar(string fileName, params (string Name, string Text)[] entries)
    {
        string path = Path.Combine(_root, fileName);
        using (FileStream stream = File.Create(path))
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create))
        {
            foreach ((string name, string text) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name);
                using StreamWriter writer = new(entry.Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
        }

        return path;
    }

    [Fact]
    public void Toml_mods_header_with_comment_and_multiline_display_name_is_recognized()
    {
        const string toml = """"
            modLoader="javafml"
            loaderVersion="[47,)"
            license="MIT"

            [[mods]] # 模组列表
            modId="alpha" # 唯一 id
            version="1.2.3"
            displayName="""Alpha
            Mod"""
            description='''
            multi
            line
            '''
            """";

        string path = WriteJar("alpha.jar", ("META-INF/mods.toml", toml));

        JarReadResult result = ModJarReader.ReadFile(path, "alpha.jar");

        Assert.Empty(result.Warnings);
        InstalledMod mod = Assert.Single(result.Mods);
        Assert.False(mod.IsFallback);
        Assert.Equal("alpha", mod.ModId);
        Assert.Equal("1.2.3", mod.Version);
        Assert.Equal("Alpha\nMod", mod.Name);
        Assert.Equal("forge", mod.Loader);
        Assert.Equal("mods.toml", mod.MetadataSource);

        ModJarContent content = ModMetadataReader.Read(path);
        Assert.Single(content.Mods);
        Assert.Equal("alpha", content.Mods[0].ModId);
        Assert.Equal("Alpha\nMod", content.Mods[0].Name);
    }

    [Fact]
    public void Toml_single_bracket_dependency_tables_are_recognized()
    {
        const string toml = """"
            modLoader="javafml"
            license="MIT"

            [[mods]]
            modId="alpha"
            version="1.0.0"
            displayName="Alpha"

            [[mods]]
            modId="beta"
            version="2.0.0"
            displayName="Beta"

            [dependencies.alpha] # 单表形式的前置声明
            modId="minecraft"
            mandatory=true
            versionRange="[1.20.1,1.21)"
            side="BOTH"

            [dependencies.beta]
            modId="alpha"
            mandatory=true
            versionRange="[1.0,2.0)"
            """";

        string path = WriteJar("single-table.jar", ("META-INF/mods.toml", toml));

        JarReadResult result = ModJarReader.ReadFile(path, "single-table.jar");

        Assert.Empty(result.Warnings);
        Assert.Equal(2, result.Mods.Count);
        InstalledMod alpha = result.Mods.Single(mod => mod.ModId == "alpha");
        InstalledMod beta = result.Mods.Single(mod => mod.ModId == "beta");
        Assert.Contains(alpha.Depends, dependency => dependency.ModId == "minecraft" && dependency.VersionRange == "[1.20.1,1.21)");
        Assert.Contains(beta.Depends, dependency => dependency.ModId == "alpha" && dependency.VersionRange == "[1.0,2.0)");

        ModJarContent content = ModMetadataReader.Read(path);
        Assert.Equal(2, content.Mods.Count);
        ModMetadata alphaMeta = content.Mods.Single(mod => mod.ModId == "alpha");
        Assert.Contains(alphaMeta.Depends, dependency => dependency.ModId == "minecraft" && dependency.VersionRange == "[1.20.1,1.21)");
    }

    [Fact]
    public void Toml_array_dependency_headers_with_trailing_comments_keep_dependencies()
    {
        const string toml = """"
            modLoader="javafml"
            license="MIT"

            [[mods]] # 模组
            modId="alpha"
            version="1.0.0"
            displayName="Alpha"

            [[dependencies.alpha]] # Minecraft 版本
            modId="minecraft" # 游戏本体
            mandatory=true
            versionRange="[1.20.1,1.21)" # 版本范围
            side="BOTH"

            [[dependencies.alpha]] # 可选前置
            modId="beta"
            mandatory=false
            versionRange="[2.0,)"
            type="optional"
            """";

        string path = WriteJar("commented-array.jar", ("META-INF/mods.toml", toml));

        JarReadResult result = ModJarReader.ReadFile(path, "commented-array.jar");

        Assert.Empty(result.Warnings);
        InstalledMod mod = Assert.Single(result.Mods);
        Assert.Equal("alpha", mod.ModId);
        Assert.Contains(mod.Depends, dependency => dependency.ModId == "minecraft" && dependency.VersionRange == "[1.20.1,1.21)");
        Assert.Contains(mod.Recommends, dependency => dependency.ModId == "beta" && dependency.VersionRange == "[2.0,)");

        ModJarContent content = ModMetadataReader.Read(path);
        ModMetadata meta = Assert.Single(content.Mods);
        Assert.Contains(meta.Depends, dependency => dependency.ModId == "minecraft" && dependency.VersionRange == "[1.20.1,1.21)");
        Assert.Contains(meta.Depends, dependency => dependency.ModId == "beta" && dependency.Optional && dependency.VersionRange == "[2.0,)");
    }

    [Fact]
    public void Target_context_does_not_read_version_json_outside_versions_directory()
    {
        string minecraft = Path.Combine(_root, "mc");
        Directory.CreateDirectory(Path.Combine(minecraft, "versions"));
        File.WriteAllText(
            Path.Combine(minecraft, "evil.json"),
            "{\"id\":\"evil\",\"clientVersion\":\"1.19.4\",\"libraries\":[{\"name\":\"net.fabricmc:fabric-loader:0.16.0\"}]}");

        string instanceDirectory = Path.Combine(minecraft, "versions", "instance");
        Directory.CreateDirectory(instanceDirectory);
        File.WriteAllText(
            Path.Combine(instanceDirectory, "instance.json"),
            "{\"id\":\"instance\",\"inheritsFrom\":\"../evil\"}");

        // instanceId 直接带 ..：不能读到 versions 目录之外的 evil.json。
        ModTargetContext escaped = ModTargetContextResolver.Resolve(minecraft, "../evil");
        Assert.Equal(ModLoaderKind.Vanilla, escaped.Loader);
        Assert.Equal(string.Empty, escaped.GameVersion);

        // 清单里的 inheritsFrom 带 ..：同样不能沿继承链读到 versions 目录之外。
        ModTargetContext inherited = ModTargetContextResolver.Resolve(minecraft, "instance");
        Assert.Equal(ModLoaderKind.Vanilla, inherited.Loader);
        Assert.Equal(string.Empty, inherited.GameVersion);
    }
}
