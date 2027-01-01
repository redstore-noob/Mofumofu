using System;
using System.IO;
using System.Threading.Tasks;
using MofuCore.Download.Minecraft;
using MofuCore.Mods;
using Xunit;

namespace MofuCore.Tests;

/// <summary>目标实例上下文解析：版本 JSON 的 inheritsFrom 链、加载器线索、实例 ID / 名称提示回退、mods 目录推断与显式覆盖。</summary>
public sealed class ModConflictTargetContextTests : IDisposable
{
    private readonly ModConflictTestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    [Fact]
    public void Resolve_prefers_version_json_and_recognizes_new_release_numbers()
    {
        string mc = Path.Combine(_ws.Root, "mc-new-releases");
        WriteVersion(_ws, mc, "fabric-loader-0.20.1-26.2", "{\"id\":\"fabric-loader-0.20.1-26.2\",\"inheritsFrom\":\"26.2\"}");
        Assert.Equal("26.2", ModTargetContextResolver.Resolve(mc, "fabric-loader-0.20.1-26.2").GameVersion);

        WriteVersion(_ws, mc, "custom-instance", "{\"id\":\"custom-instance\",\"clientVersion\":\"26.1.2\"}");
        Assert.Equal("26.1.2", ModTargetContextResolver.Resolve(mc, "custom-instance", "1.20.1 old name").GameVersion);
        Assert.Equal("26.2", ModTargetContextResolver.Resolve(mc, "quilt-loader-0.20.1-26.2").GameVersion);
        Assert.Equal("", ModTargetContextResolver.Resolve(mc, "forge-47.2.0").GameVersion);
    }

    private static string WriteVersion(ModConflictTestWorkspace ws, string minecraftRoot, string id, string json)
    {
        string dir = Path.Combine(minecraftRoot, "versions", id);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, id + ".json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void Resolve_reads_fabric_inherits_chain_and_prefers_isolated_mods_directory()
    {
        string mc = Path.Combine(_ws.Root, "mc-fabric");
        WriteVersion(_ws, mc, "1.21.4-fabric", "{\"id\":\"1.21.4-fabric\",\"inheritsFrom\":\"fabric-loader-0.16.0-1.21.4\"}");
        WriteVersion(_ws, mc, "fabric-loader-0.16.0-1.21.4", "{\"id\":\"fabric-loader-0.16.0-1.21.4\",\"inheritsFrom\":\"1.21.4\",\"libraries\":[{\"name\":\"net.fabricmc:fabric-loader:0.16.0\"}]}");
        WriteVersion(_ws, mc, "1.21.4", "{\"id\":\"1.21.4\",\"type\":\"release\"}");
        string isolatedMods = Path.Combine(mc, "versions", "1.21.4-fabric", "mods");
        Directory.CreateDirectory(isolatedMods);
        Directory.CreateDirectory(Path.Combine(mc, "mods"));

        ModTargetContext context = ModTargetContextResolver.Resolve(mc, "1.21.4-fabric", "My Fabric Instance");

        Assert.Equal(mc, context.MinecraftDirectory);
        Assert.Equal("1.21.4-fabric", context.InstanceId);
        Assert.Equal("My Fabric Instance", context.InstanceName);
        Assert.Equal("1.21.4", context.GameVersion);
        Assert.Equal(ModLoaderKind.Fabric, context.Loader);
        Assert.Equal("Fabric", context.LoaderDisplayName);
        Assert.Equal(isolatedMods, context.ModsDirectory);

        // 没有隔离 mods 目录的实例回退到共享 mods 目录；原版实例没有加载器。
        ModTargetContext vanilla = ModTargetContextResolver.Resolve(mc, "1.21.4");
        Assert.Equal("1.21.4", vanilla.GameVersion);
        Assert.Equal(ModLoaderKind.Vanilla, vanilla.Loader);
        Assert.Equal(Path.Combine(mc, "mods"), vanilla.ModsDirectory);
    }

    [Fact]
    public void Resolve_defaults_to_shared_mods_directory_when_shared_exists_and_no_isolated_directory()
    {
        string mc = Path.Combine(_ws.Root, "mc-shared");
        WriteVersion(_ws, mc, "1.20.1-forge-47.2.0", "{\"id\":\"1.20.1-forge-47.2.0\",\"inheritsFrom\":\"1.20.1\",\"libraries\":[{\"name\":\"net.minecraftforge:fmlloader:1.20.1-47.2.0\"}]}");
        WriteVersion(_ws, mc, "1.20.1", "{\"id\":\"1.20.1\",\"clientVersion\":\"1.20.1\"}");
        string sharedMods = Path.Combine(mc, "mods");
        Directory.CreateDirectory(sharedMods);

        ModTargetContext shared = ModTargetContextResolver.Resolve(mc, "1.20.1-forge-47.2.0");
        Assert.Equal(ModLoaderKind.Forge, shared.Loader);
        Assert.Equal("1.20.1", shared.GameVersion);
        Assert.Equal(sharedMods, shared.ModsDirectory);

        // 隔离 mods 目录不存在但版本目录存在：按隔离路径推断（启动器开启版本隔离时的实际位置）。
        string isolatedMods = Path.Combine(mc, "versions", "1.20.1-forge-47.2.0", "mods");
        Assert.False(Directory.Exists(isolatedMods));

        // 显式传入 mods 目录始终优先。
        ModTargetContext explicitMods = ModTargetContextResolver.Resolve(mc, "1.20.1-forge-47.2.0", modsDirectory: isolatedMods);
        Assert.Equal(isolatedMods, explicitMods.ModsDirectory);

        Directory.Delete(sharedMods, recursive: true);
        ModTargetContext inferred = ModTargetContextResolver.Resolve(mc, "1.20.1-forge-47.2.0");
        Assert.Equal(isolatedMods, inferred.ModsDirectory);
    }

    [Fact]
    public void Resolve_detects_neoforge_quilt_and_forge_from_version_json()
    {
        string mcNeo = Path.Combine(_ws.Root, "mc-neoforge");
        WriteVersion(_ws, mcNeo, "neoforge-21.1.0", "{\"id\":\"neoforge-21.1.0\",\"inheritsFrom\":\"1.21.1\",\"libraries\":[{\"name\":\"net.neoforged:neoforge:21.1.0\"}]}");
        WriteVersion(_ws, mcNeo, "1.21.1", "{\"id\":\"1.21.1\",\"type\":\"release\"}");
        ModTargetContext neoforge = ModTargetContextResolver.Resolve(mcNeo, "neoforge-21.1.0");
        Assert.Equal(ModLoaderKind.NeoForge, neoforge.Loader);
        Assert.Equal("1.21.1", neoforge.GameVersion);

        string mcQuilt = Path.Combine(_ws.Root, "mc-quilt");
        WriteVersion(_ws, mcQuilt, "quilt-loader-0.26.0-1.21.4", "{\"id\":\"quilt-loader-0.26.0-1.21.4\",\"inheritsFrom\":\"1.21.4\",\"libraries\":[{\"name\":\"org.quiltmc:quilt-loader:0.26.0\"}]}");
        WriteVersion(_ws, mcQuilt, "1.21.4", "{\"id\":\"1.21.4\",\"clientVersion\":\"1.21.4\"}");
        ModTargetContext quilt = ModTargetContextResolver.Resolve(mcQuilt, "quilt-loader-0.26.0-1.21.4");
        Assert.Equal(ModLoaderKind.Quilt, quilt.Loader);
        Assert.Equal("1.21.4", quilt.GameVersion);

        string mcForge = Path.Combine(_ws.Root, "mc-forge");
        WriteVersion(_ws, mcForge, "forge-47.2.0", "{\"id\":\"forge-47.2.0\",\"inheritsFrom\":\"1.20.1\",\"mainClass\":\"cpw.mods.bootstraplauncher.BootstrapLauncher\",\"libraries\":[{\"name\":\"net.minecraftforge:fmlloader:1.20.1-47.2.0\"}]}");
        WriteVersion(_ws, mcForge, "1.20.1", "{\"id\":\"1.20.1\",\"type\":\"release\"}");
        ModTargetContext forge = ModTargetContextResolver.Resolve(mcForge, "forge-47.2.0");
        Assert.Equal(ModLoaderKind.Forge, forge.Loader);
        Assert.Equal("1.20.1", forge.GameVersion);
    }

    [Fact]
    public void Resolve_falls_back_to_instance_id_and_name_hints_without_version_json()
    {
        string mc = Path.Combine(_ws.Root, "mc-hints");
        Directory.CreateDirectory(mc);

        ModTargetContext fabric = ModTargetContextResolver.Resolve(mc, "1.21.4-fabric");
        Assert.Equal(ModLoaderKind.Fabric, fabric.Loader);
        Assert.Equal("1.21.4", fabric.GameVersion);

        ModTargetContext forge = ModTargetContextResolver.Resolve(mc, "1.20.1-forge");
        Assert.Equal(ModLoaderKind.Forge, forge.Loader);
        Assert.Equal("1.20.1", forge.GameVersion);

        ModTargetContext neoFromName = ModTargetContextResolver.Resolve(mc, "my-custom-instance", "1.21.1-neoforge pack");
        Assert.Equal(ModLoaderKind.NeoForge, neoFromName.Loader);
        Assert.Equal("1.21.1", neoFromName.GameVersion);

        ModTargetContext loaderVersionInId = ModTargetContextResolver.Resolve(mc, "fabric-loader-0.16.0-1.20.1");
        Assert.Equal(ModLoaderKind.Fabric, loaderVersionInId.Loader);
        Assert.Equal("1.20.1", loaderVersionInId.GameVersion);

        ModTargetContext quilt = ModTargetContextResolver.Resolve(mc, "my-quilt-pack");
        Assert.Equal(ModLoaderKind.Quilt, quilt.Loader);
        Assert.Equal("", quilt.GameVersion);

        ModTargetContext vanilla = ModTargetContextResolver.Resolve(mc, "1.21.4-vanilla");
        Assert.Equal(ModLoaderKind.Vanilla, vanilla.Loader);
        Assert.Equal("1.21.4", vanilla.GameVersion);

        ModTargetContext unknown = ModTargetContextResolver.Resolve(mc, "unknown-instance");
        Assert.Equal(ModLoaderKind.Vanilla, unknown.Loader);
        Assert.Equal("", unknown.GameVersion);
    }

    [Fact]
    public void Resolve_uses_hints_when_version_json_has_no_loader_tokens()
    {
        string mc = Path.Combine(_ws.Root, "mc-json-no-loader");
        WriteVersion(_ws, mc, "1.21.4-fabric", "{\"id\":\"1.21.4-fabric\",\"clientVersion\":\"1.21.4\"}");

        ModTargetContext context = ModTargetContextResolver.Resolve(mc, "1.21.4-fabric");

        Assert.Equal("1.21.4", context.GameVersion);
        Assert.Equal(ModLoaderKind.Fabric, context.Loader);
    }

    [Fact]
    public void Resolve_applies_explicit_overrides_and_tolerates_malformed_or_cyclic_version_json()
    {
        string mc = Path.Combine(_ws.Root, "mc-overrides");
        WriteVersion(_ws, mc, "1.21.4", "{\"id\":\"1.21.4\",\"clientVersion\":\"1.21.4\"}");
        string customMods = Path.Combine(_ws.Root, "custom-mods");
        Directory.CreateDirectory(customMods);

        ModTargetContext overridden = ModTargetContextResolver.Resolve(mc, "1.21.4", gameVersion: "1.21.5", loader: ModLoaderKind.NeoForge, modsDirectory: customMods);
        Assert.Equal("1.21.5", overridden.GameVersion);
        Assert.Equal(ModLoaderKind.NeoForge, overridden.Loader);
        Assert.Equal(customMods, overridden.ModsDirectory);

        // 损坏的版本 JSON：不抛异常；原始文本里的加载器线索仍可用，游戏版本回退到 ID / 名称提示。
        string mcBroken = Path.Combine(_ws.Root, "mc-broken");
        WriteVersion(_ws, mcBroken, "1.20.1-broken-fabric", "{\"id\":\"1.20.1-broken-fabric\",\"libraries\":[{\"name\":\"net.fabricmc:fabric-loader:0.16.0\"}");
        ModTargetContext broken = ModTargetContextResolver.Resolve(mcBroken, "1.20.1-broken-fabric");
        Assert.Equal(ModLoaderKind.Fabric, broken.Loader);
        Assert.Equal("1.20.1", broken.GameVersion);

        // inheritsFrom 成环：到访问过的 ID 即停止，不无限递归。
        string mcCycle = Path.Combine(_ws.Root, "mc-cycle");
        WriteVersion(_ws, mcCycle, "a", "{\"id\":\"a\",\"inheritsFrom\":\"b\",\"clientVersion\":\"1.20.1\"}");
        WriteVersion(_ws, mcCycle, "b", "{\"id\":\"b\",\"inheritsFrom\":\"a\"}");
        ModTargetContext cycle = ModTargetContextResolver.Resolve(mcCycle, "a");
        Assert.Equal("1.20.1", cycle.GameVersion);
        Assert.Equal(ModLoaderKind.Vanilla, cycle.Loader);

        // 父版本不存在：不抛异常，版本无法解析时返回空串。
        string mcMissingParent = Path.Combine(_ws.Root, "mc-missing-parent");
        WriteVersion(_ws, mcMissingParent, "orphan", "{\"id\":\"orphan\",\"inheritsFrom\":\"not-installed\"}");
        ModTargetContext orphan = ModTargetContextResolver.Resolve(mcMissingParent, "orphan");
        Assert.Equal("", orphan.GameVersion);
        Assert.Equal(ModLoaderKind.Vanilla, orphan.Loader);
    }

    [Fact]
    public void ResolveFromInstanceDirectory_infers_minecraft_root_instance_id_and_mods_directory()
    {
        string mc = Path.Combine(_ws.Root, "mc-instance-dir");
        string versionDir = Path.Combine(mc, "versions", "1.21.4-fabric");
        WriteVersion(_ws, mc, "1.21.4-fabric", "{\"id\":\"1.21.4-fabric\",\"clientVersion\":\"1.21.4\",\"libraries\":[{\"name\":\"net.fabricmc:fabric-loader:0.16.0\"}]}");
        string isolatedMods = Path.Combine(versionDir, "mods");
        Directory.CreateDirectory(isolatedMods);

        ModTargetContext fromVersionDir = ModTargetContextResolver.ResolveFromInstanceDirectory(versionDir, instanceName: "Fabric Pack");
        Assert.Equal(mc, fromVersionDir.MinecraftDirectory);
        Assert.Equal("1.21.4-fabric", fromVersionDir.InstanceId);
        Assert.Equal("Fabric Pack", fromVersionDir.InstanceName);
        Assert.Equal("1.21.4", fromVersionDir.GameVersion);
        Assert.Equal(ModLoaderKind.Fabric, fromVersionDir.Loader);
        Assert.Equal(isolatedMods, fromVersionDir.ModsDirectory);

        // 独立实例目录（不在 versions/ 下、无版本 JSON）：从目录名提示解析，mods 目录就是该目录下的 mods。
        string customDir = Path.Combine(_ws.Root, "standalone", "1.20.1-forge");
        string customMods = Path.Combine(customDir, "mods");
        Directory.CreateDirectory(customMods);
        ModTargetContext standalone = ModTargetContextResolver.ResolveFromInstanceDirectory(customDir);
        Assert.Equal("1.20.1-forge", standalone.InstanceId);
        Assert.Equal(ModLoaderKind.Forge, standalone.Loader);
        Assert.Equal("1.20.1", standalone.GameVersion);
        Assert.Equal(customMods, standalone.ModsDirectory);
    }

    [Fact]
    public void Resolve_explicit_vanilla_override_does_not_hide_json_loader_but_overrides_hints()
    {
        // 启动器适配层用 Vanilla 表示「按实例 ID 没识别出加载器」。实例 ID 是自命名、但版本 JSON 明确带 Fabric 线索时，
        // 不应被这个 Vanilla 覆盖误判为原版。
        string mc = Path.Combine(_ws.Root, "mc-vanilla-override");
        WriteVersion(_ws, mc, "My Custom Pack", "{\"id\":\"My Custom Pack\",\"clientVersion\":\"1.21.4\",\"libraries\":[{\"name\":\"net.fabricmc:fabric-loader:0.16.0\"}]}");
        ModTargetContext fromJson = ModTargetContextResolver.Resolve(mc, "My Custom Pack", loader: ModLoaderKind.Vanilla);
        Assert.Equal(ModLoaderKind.Fabric, fromJson.Loader);
        Assert.Equal("1.21.4", fromJson.GameVersion);

        // 没有版本 JSON 线索时，显式 Vanilla 仍然压过 ID / 名称提示。
        string mcHints = Path.Combine(_ws.Root, "mc-vanilla-hints");
        Directory.CreateDirectory(mcHints);
        ModTargetContext hinted = ModTargetContextResolver.Resolve(mcHints, "1.21.4-fabric", loader: ModLoaderKind.Vanilla);
        Assert.Equal(ModLoaderKind.Vanilla, hinted.Loader);

        // 版本 JSON 是原版，但实例名带 "fabric"：显式 Vanilla 不被名称提示推翻。
        string mcVanillaNamed = Path.Combine(_ws.Root, "mc-vanilla-named");
        WriteVersion(_ws, mcVanillaNamed, "1.21.4", "{\"id\":\"1.21.4\",\"clientVersion\":\"1.21.4\"}");
        ModTargetContext vanillaNamed = ModTargetContextResolver.Resolve(mcVanillaNamed, "1.21.4", "Fabric 整合包", loader: ModLoaderKind.Vanilla);
        Assert.Equal(ModLoaderKind.Vanilla, vanillaNamed.Loader);

        // 非 Vanilla 的显式覆盖仍然优先于版本 JSON。
        ModTargetContext forced = ModTargetContextResolver.Resolve(mc, "My Custom Pack", loader: ModLoaderKind.NeoForge);
        Assert.Equal(ModLoaderKind.NeoForge, forced.Loader);
    }

    [Fact]
    public async Task Resolved_context_can_be_passed_directly_to_checker()
    {
        string mc = Path.Combine(_ws.Root, "mc-integration");
        WriteVersion(_ws, mc, "1.21.4-fabric", "{\"id\":\"1.21.4-fabric\",\"clientVersion\":\"1.21.4\",\"libraries\":[{\"name\":\"net.fabricmc:fabric-loader:0.16.0\"}]}");
        string isolatedMods = Path.Combine(mc, "versions", "1.21.4-fabric", "mods");
        Directory.CreateDirectory(isolatedMods);
        _ws.WriteJar(isolatedMods, "sodium-0.5.8.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.5.8", "Sodium")));

        ModTargetContext target = ModTargetContextResolver.Resolve(mc, "1.21.4-fabric", "Fabric Instance");
        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = target,
            Candidate = ModConflictTestKit.Fabric(projectId: "AANobbMI", slug: "sodium", title: "Sodium", versionName: "0.5.8"),
        });

        Assert.Equal(ModLoaderKind.Fabric, target.Loader);
        Assert.Equal("1.21.4", target.GameVersion);
        ModConflictIssue warning = Assert.Single(report.Warnings);
        Assert.Equal(ModConflictCode.DuplicateMod, warning.Code);
        Assert.Empty(report.Errors);
        Assert.Equal(isolatedMods, report.Target.ModsDirectory);
    }
}
