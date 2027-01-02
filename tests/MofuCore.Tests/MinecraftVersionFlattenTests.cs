using System.Text;
using System.Text.Json;
using MofuCore.Download.Minecraft;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>加载器实例单文件夹自包含：合并 inheritsFrom 链、写 clientVersion、复制客户端 JAR，并只清理无引用的自动补装原版。</summary>
public sealed class MinecraftVersionFlattenTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "flatten-" + Guid.NewGuid().ToString("N"));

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
    public async Task Version_loader_and_flattener_preserve_os_specific_library_variants()
    {
        WriteVersion("1.10.2", """
        {
          "id":"1.10.2","type":"release","mainClass":"net.minecraft.client.main.Main",
          "downloads":{"client":{"url":"https://example.invalid/client.jar","sha1":"0000000000000000000000000000000000000000","size":3}},
          "libraries":[
            {"name":"org.lwjgl.lwjgl:lwjgl:2.9.4","rules":[{"action":"allow"},{"action":"disallow","os":{"name":"osx"}}]},
            {"name":"org.lwjgl.lwjgl:lwjgl:2.9.2-osx","rules":[{"action":"allow","os":{"name":"osx"}}]}
          ]
        }
        """);
        WriteVersion("liteloader-os-test", """
        {"id":"liteloader-os-test","inheritsFrom":"1.10.2","mainClass":"net.minecraft.launchwrapper.Launch","libraries":[]}
        """);
        WriteFile(Path.Combine(_root, "versions", "1.10.2", "1.10.2.jar"), [1, 2, 3]);

        LaunchProfile loaded = await new VersionLoader().LoadAsync(_root, "liteloader-os-test");
        Assert.Equal(2, loaded.Libraries.Count);

        await new MinecraftVersionJsonFlattener().FlattenAsync(_root, "liteloader-os-test");
        using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(_root, "versions", "liteloader-os-test", "liteloader-os-test.json")));
        var features = MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(false);
        List<string> activeNames = document.RootElement.GetProperty("libraries").EnumerateArray()
            .Where(item => MofuCore.Launch.MinecraftRuleEvaluator.IsAllowed(item, features))
            .Select(item => item.GetProperty("name").GetString()!)
            .ToList();

        Assert.Contains("org.lwjgl.lwjgl:lwjgl:2.9.4", activeNames);
        Assert.DoesNotContain("org.lwjgl.lwjgl:lwjgl:2.9.2-osx", activeNames);
    }

    [Fact]
    public async Task Flatten_uses_explicit_jar_providers_download_metadata()
    {
        WriteVersion("parent", """
            {"id":"parent","mainClass":"net.minecraft.client.main.Main",
             "downloads":{"client":{"url":"https://example.invalid/parent.jar"}}}
            """);
        WriteVersion("provider", """
            {"id":"provider","downloads":{"client":{"url":"https://example.invalid/provider.jar"}}}
            """);
        string childJson = WriteVersion("child", """
            {"id":"child","inheritsFrom":"parent","jar":"provider"}
            """);
        WriteFile(Path.Combine(_root, "versions", "provider", "provider.jar"), [1, 2, 3]);

        await new MinecraftVersionJsonFlattener().FlattenAsync(_root, "child");

        using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(childJson));
        Assert.Equal("https://example.invalid/provider.jar", document.RootElement
            .GetProperty("downloads").GetProperty("client").GetProperty("url").GetString());
        var profile = await new VersionLoader().LoadAsync(_root, "child");
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(profile.ClientJarPath));
    }

    [Fact]
    public async Task Flatten_merges_inherited_chain_into_self_contained_instance()
    {
        WriteVersion("1.20.1", """
        {
          "id":"1.20.1",
          "type":"release",
          "time":"2023-06-12T13:25:51+00:00",
          "releaseTime":"2023-06-12T13:25:51+00:00",
          "mainClass":"net.minecraft.client.main.Main",
          "assets":"5",
          "assetIndex":{"id":"5","url":"https://example.invalid/index.json","sha1":"0000000000000000000000000000000000000000","size":1},
          "downloads":{"client":{"url":"https://example.invalid/client.jar","sha1":"0000000000000000000000000000000000000000","size":3}},
          "javaVersion":{"component":"java-runtime-gamma","majorVersion":17},
          "logging":{"client":{"argument":"-Dlog4j.configurationFile=${path}","file":{"id":"client-1.12.xml","url":"https://example.invalid/log.xml","sha1":"0000000000000000000000000000000000000000","size":1},"type":"log4j2-xml"}},
          "arguments":{"jvm":["-Djava.library.path=${natives_directory}"],"game":["--username","${auth_player_name}"]},
          "libraries":[{"name":"com.mojang:brigadier:1.0.18"},{"name":"org.ow2.asm:asm:9.5"}]
        }
        """);
        WriteVersion("fabric-1.20.1", """
        {
          "id":"fabric-1.20.1",
          "inheritsFrom":"1.20.1",
          "type":"release",
          "mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient",
          "arguments":{"jvm":["-DFabricMcEmu= net.minecraft.client.main.Main "],"game":[]},
          "libraries":[{"name":"org.ow2.asm:asm:9.6"},{"name":"net.fabricmc:fabric-loader:0.15.0"}]
        }
        """);
        byte[] clientJar = [1, 2, 3];
        WriteFile(Path.Combine(_root, "versions", "1.20.1", "1.20.1.jar"), clientJar);

        VersionFlattenResult result = await new MinecraftVersionJsonFlattener()
            .FlattenAsync(_root, "fabric-1.20.1");

        Assert.True(result.Flattened);
        Assert.Equal(new[] { "1.20.1" }, result.ConsumedParentIds);
        Assert.Equal("1.20.1", result.ClientJarProviderId);

        string jsonPath = Path.Combine(_root, "versions", "fabric-1.20.1", "fabric-1.20.1.json");
        using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
        JsonElement root = document.RootElement;
        Assert.Equal("fabric-1.20.1", root.GetProperty("id").GetString());
        Assert.Equal("1.20.1", root.GetProperty("clientVersion").GetString());
        Assert.False(root.TryGetProperty("inheritsFrom", out _));
        Assert.Equal("net.fabricmc.loader.impl.launch.knot.KnotClient", root.GetProperty("mainClass").GetString());
        Assert.Equal(17, root.GetProperty("javaVersion").GetProperty("majorVersion").GetInt32());
        Assert.Equal("5", root.GetProperty("assetIndex").GetProperty("id").GetString());
        Assert.True(root.GetProperty("logging").TryGetProperty("client", out _));
        Assert.True(root.TryGetProperty("downloads", out JsonElement downloads) &&
                    downloads.TryGetProperty("client", out _));
        Assert.Equal(2, root.GetProperty("arguments").GetProperty("jvm").GetArrayLength());
        Assert.Equal(2, root.GetProperty("arguments").GetProperty("game").GetArrayLength());

        List<string> libraryNames = root.GetProperty("libraries").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString())
            .Where(name => name is not null)
            .Select(name => name!)
            .ToList();
        Assert.Equal(3, libraryNames.Count);
        Assert.Contains("org.ow2.asm:asm:9.6", libraryNames);
        Assert.DoesNotContain("org.ow2.asm:asm:9.5", libraryNames);
        Assert.Contains("net.fabricmc:fabric-loader:0.15.0", libraryNames);

        string targetJar = Path.Combine(_root, "versions", "fabric-1.20.1", "fabric-1.20.1.jar");
        Assert.True(File.Exists(targetJar));
        Assert.Equal(clientJar, await File.ReadAllBytesAsync(targetJar));

        LaunchProfile profile = await new VersionLoader().LoadAsync(_root, "fabric-1.20.1");
        Assert.Equal(string.Empty, profile.InheritsFrom);
        Assert.Equal("1.20.1", profile.ClientVersion);
        Assert.Equal("fabric-1.20.1", profile.ClientJarVersionId);
        Assert.True(File.Exists(profile.ClientJarPath));
        Assert.False(new MinecraftVersionJsonFlattener().IsVersionReferenced(_root, "1.20.1"));
    }

    [Fact]
    public void IsVersionReferenced_checks_inheritsFrom_and_jar_but_not_clientVersion()
    {
        WriteVersion("1.20.1", """
        {"id":"1.20.1","mainClass":"net.minecraft.client.main.Main","libraries":[]}
        """);
        WriteVersion("legacy-by-inherits", """
        {"id":"legacy-by-inherits","inheritsFrom":"1.20.1","mainClass":"net.minecraft.client.main.Main","libraries":[]}
        """);
        MinecraftVersionJsonFlattener flattener = new();
        Assert.True(flattener.IsVersionReferenced(_root, "1.20.1"));

        Directory.Delete(Path.Combine(_root, "versions", "legacy-by-inherits"), true);
        WriteVersion("legacy-by-jar", """
        {"id":"legacy-by-jar","jar":"1.20.1","mainClass":"net.minecraft.client.main.Main","libraries":[]}
        """);
        Assert.True(flattener.IsVersionReferenced(_root, "1.20.1"));

        Directory.Delete(Path.Combine(_root, "versions", "legacy-by-jar"), true);
        WriteVersion("self-contained", """
        {"id":"self-contained","clientVersion":"1.20.1","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"net.fabricmc:fabric-loader:0.15.0"}]}
        """);
        Assert.False(flattener.IsVersionReferenced(_root, "1.20.1"));
    }

    [Fact]
    public void Auto_installed_vanilla_is_removed_only_when_no_other_version_references_it()
    {
        WriteVersion("1.20.1", """
        {"id":"1.20.1","mainClass":"net.minecraft.client.main.Main","libraries":[]}
        """);
        WriteVersion("fabric-1.20.1", """
        {"id":"fabric-1.20.1","clientVersion":"1.20.1","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"net.fabricmc:fabric-loader:0.15.0"}]}
        """);

        string vanillaDirectory = Path.Combine(_root, "versions", "1.20.1");
        Assert.True(ModLoaderInstaller.TryRemoveAutoInstalledVanilla(_root, "1.20.1"));
        Assert.False(Directory.Exists(vanillaDirectory));

        WriteVersion("1.20.1", """
        {"id":"1.20.1","mainClass":"net.minecraft.client.main.Main","libraries":[]}
        """);
        WriteVersion("legacy-loader", """
        {"id":"legacy-loader","inheritsFrom":"1.20.1","mainClass":"net.minecraft.client.main.Main","libraries":[]}
        """);
        Assert.False(ModLoaderInstaller.TryRemoveAutoInstalledVanilla(_root, "1.20.1"));
        Assert.True(Directory.Exists(vanillaDirectory));

        Directory.Delete(Path.Combine(_root, "versions", "legacy-loader"), true);
        WriteVersion("legacy-jar", """
        {"id":"legacy-jar","jar":"1.20.1","mainClass":"net.minecraft.client.main.Main","libraries":[]}
        """);
        Assert.False(ModLoaderInstaller.TryRemoveAutoInstalledVanilla(_root, "1.20.1"));
        Assert.True(Directory.Exists(vanillaDirectory));

        Directory.Delete(Path.Combine(_root, "versions", "legacy-jar"), true);
        Assert.True(ModLoaderInstaller.TryRemoveAutoInstalledVanilla(_root, "1.20.1"));
        Assert.False(Directory.Exists(vanillaDirectory));
    }

    [Fact]
    public void InstanceUpdate_reads_base_version_and_loader_from_self_contained_json()
    {
        using JsonDocument fabric = JsonDocument.Parse("""
        {"id":"fabric-1.20.1","clientVersion":"1.20.1","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"net.fabricmc:fabric-loader:0.15.0"}]}
        """);
        Assert.Equal("1.20.1", InstanceUpdate.ResolveBaseMinecraftVersion(fabric.RootElement, "fabric-1.20.1"));
        Assert.Equal(ModLoaderKind.Fabric, InstanceUpdate.DetectCurrentLoader(fabric.RootElement));

        using JsonDocument legacy = JsonDocument.Parse("""
        {"id":"legacy-forge","inheritsFrom":"1.20.1","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[{"name":"net.minecraftforge:forge:47.2.0"}]}
        """);
        Assert.Equal("1.20.1", InstanceUpdate.ResolveBaseMinecraftVersion(legacy.RootElement, "legacy-forge"));
        Assert.Equal(ModLoaderKind.Forge, InstanceUpdate.DetectCurrentLoader(legacy.RootElement));

        using JsonDocument vanilla = JsonDocument.Parse("""
        {"id":"1.20.1","mainClass":"net.minecraft.client.main.Main","libraries":[]}
        """);
        Assert.Equal("1.20.1", InstanceUpdate.ResolveBaseMinecraftVersion(vanilla.RootElement, "1.20.1"));
        Assert.Equal(ModLoaderKind.Vanilla, InstanceUpdate.DetectCurrentLoader(vanilla.RootElement));

        using JsonDocument unknown = JsonDocument.Parse("""
        {"id":"custom","clientVersion":"1.20.1","mainClass":"custom.Launcher","libraries":[]}
        """);
        Assert.Throws<InvalidOperationException>(() => InstanceUpdate.DetectCurrentLoader(unknown.RootElement));
    }

    [Fact]
    public async Task Loader_instance_name_cannot_equal_minecraft_version()
    {
        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(
            ModLoaderKind.Fabric, "1.20.1", "0.15.0");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ModLoaderInstaller.InstallAsync(version, _root, "1.20.1"));

        Assert.Contains("实例名称不能与原版版本号相同", error.Message);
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
