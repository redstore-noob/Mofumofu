using System.Text.Json;
using MofuCore.Download.Minecraft;
using Xunit;

namespace MofuCore.Tests;

/// <summary>InstanceUpdate 的加载器识别需覆盖新增家族，且仍拒绝复合/未知加载器。</summary>
public sealed class LoaderDetectionTests
{
    private static ModLoaderKind Detect(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return InstanceUpdate.DetectCurrentLoader(document.RootElement);
    }

    [Fact]
    public void Detects_liteloader_from_tweak_library()
    {
        ModLoaderKind kind = Detect("""
        {"id":"liteloader-1.12.2","clientVersion":"1.12.2","mainClass":"net.minecraft.launchwrapper.Launch","libraries":[{"name":"com.mumfrey:liteloader:1.12.2-SNAPSHOT"}]}
        """);
        Assert.Equal(ModLoaderKind.LiteLoader, kind);
    }

    [Fact]
    public void Detects_cleanroom_from_library_and_not_forge()
    {
        ModLoaderKind kind = Detect("""
        {"id":"cleanroom-0.6.13-alpha","clientVersion":"1.12.2","mainClass":"net.minecraft.launchwrapper.Launch","libraries":[{"name":"com.github.cleanroommc:cleanroom:0.6.13-alpha"}]}
        """);
        Assert.Equal(ModLoaderKind.Cleanroom, kind);
    }

    [Fact]
    public void Detects_legacyfabric_from_intermediary_and_id_prefix()
    {
        ModLoaderKind fromLibrary = Detect("""
        {"id":"legacy-fabric-0.20.1-1.12.2","clientVersion":"1.12.2","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"net.fabricmc:fabric-loader:0.16.0"},{"name":"net.legacyfabric:intermediary:1.12.2"}]}
        """);
        Assert.Equal(ModLoaderKind.LegacyFabric, fromLibrary);

        ModLoaderKind fromId = Detect("""
        {"id":"legacy-fabric-0.20.1-1.12.2","mainClass":"net.minecraft.client.main.Main","libraries":[]}
        """);
        Assert.Equal(ModLoaderKind.LegacyFabric, fromId);
    }

    [Fact]
    public void Detects_fabric_and_quilt_without_being_shadowed_by_new_families()
    {
        Assert.Equal(ModLoaderKind.Fabric, Detect("""
        {"id":"fabric-loader-0.16.0-1.20.1","clientVersion":"1.20.1","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"net.fabricmc:fabric-loader:0.16.0"}]}
        """));
        Assert.Equal(ModLoaderKind.Quilt, Detect("""
        {"id":"quilt-loader-0.26.0-1.20.1","clientVersion":"1.20.1","mainClass":"org.quiltmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"org.quiltmc:quilt-loader:0.26.0"}]}
        """));
    }

    [Theory]
    [InlineData("""{"id":"combo","clientVersion":"1.12.2","libraries":[{"name":"net.minecraftforge:forge:1.12.2"},{"name":"com.mumfrey:liteloader:1.12.2"}]}""")]
    [InlineData("""{"id":"combo2","clientVersion":"1.20.1","libraries":[{"name":"net.minecraftforge:forge:47.2.0"},{"name":"optifine:optifine:1.20.1"}]}""")]
    public void Rejects_composite_loaders(string json)
    {
        Assert.Throws<InvalidOperationException>(() => Detect(json));
    }

    [Fact]
    public void Still_rejects_unknown_launchwrapper_instances()
    {
        Assert.Throws<InvalidOperationException>(() => Detect("""
        {"id":"custom","clientVersion":"1.7.10","mainClass":"net.minecraft.launchwrapper.Launch","libraries":[]}
        """));
    }
}
