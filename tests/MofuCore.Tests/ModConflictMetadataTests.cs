using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download.Minecraft;
using MofuCore.Mods;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 冲突检测的元数据与健壮性场景：加载器 / 游戏版本不匹配、依赖版本范围、Forge / NeoForge / Quilt / mcmod.info 元数据、
/// 文件名 / MANIFEST 退化、内嵌 jar、损坏 jar 容忍、*.disabled 忽略、确定性与取消。
/// </summary>
public sealed class ModConflictMetadataTests : IDisposable
{
    private readonly ModConflictTestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    // ---------------- 加载器 ----------------

    [Fact]
    public async Task Fabric_candidate_on_forge_instance_is_loader_mismatch_error()
    {
        string mods = _ws.NewMods("loader-fabric-on-forge");
        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Forge, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-sodium", slug: "sodium", title: "Sodium", versionName: "0.6.1"),
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.LoaderMismatch, issue.Code);
        Assert.Equal(ModConflictSeverity.Error, issue.Severity);
        Assert.Contains("不支持当前实例的加载器", issue.Message);
        Assert.Contains("Fabric", issue.Message);
        Assert.Contains("Forge", issue.Message);
        Assert.Equal("P-sodium", issue.CandidateProjectId);
        Assert.False(report.CanInstall);
        Assert.True(report.RequiresConfirmation);
        Assert.Empty(report.MissingRequiredDependencies);
    }

    [Fact]
    public async Task Forge_and_quilt_candidates_on_fabric_instance_are_loader_mismatch_errors()
    {
        string mods = _ws.NewMods("loader-on-fabric");
        ModConflictReport forgeReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-forge", slug: "forge-mod", title: "Forge Mod", loaders: ["forge"]),
        });
        ModConflictIssue forgeIssue = Assert.Single(forgeReport.Errors);
        Assert.Equal(ModConflictCode.LoaderMismatch, forgeIssue.Code);
        Assert.Contains("Forge", forgeIssue.Message);
        Assert.Contains("Fabric", forgeIssue.Message);

        ModConflictReport quiltReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-quilt", slug: "quilt-mod", title: "Quilt Mod", loaders: ["quilt"]),
        });
        ModConflictIssue quiltIssue = Assert.Single(quiltReport.Errors);
        Assert.Equal(ModConflictCode.LoaderMismatch, quiltIssue.Code);
        Assert.Contains("Quilt", quiltIssue.Message);
    }

    [Fact]
    public async Task Vanilla_instance_rejects_mod_candidates_with_loader_mismatch_error()
    {
        string mods = _ws.NewMods("loader-vanilla");
        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Vanilla, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-sodium", slug: "sodium", title: "Sodium"),
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.LoaderMismatch, issue.Code);
        Assert.Contains("原版", issue.Message);
        Assert.Contains("Vanilla", issue.Message);
        Assert.False(report.CanInstall);
    }

    [Fact]
    public async Task Candidate_without_loader_information_is_not_rejected()
    {
        string mods = _ws.NewMods("loader-unknown");
        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Forge, "1.21.4"),
            // 调用方既没给 Loaders，也没有本地 jar 可读：无法判断加载器，跳过而不是误报。
            Candidate = ModConflictTestKit.Fabric(projectId: "P-x", slug: "mystery", title: "Mystery", loaders: [], gameVersions: []),
        });

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings);
        Assert.True(report.CanInstall);
        Assert.False(report.RequiresConfirmation);
    }

    [Fact]
    public async Task Local_jar_metadata_loader_mismatch_is_error_even_when_candidate_loaders_are_empty()
    {
        string mods = _ws.NewMods("loader-local-jar");
        string staging = _ws.NewDirectory("loader-local-jar-staging");
        string localJar = _ws.WriteJar(staging, "fabric-only-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("fabric-only", "1.0.0", "Fabric Only")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Forge, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-fo", slug: "fabric-only", title: "Fabric Only", localJarPath: localJar, loaders: [], gameVersions: []),
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.LoaderMismatch, issue.Code);
        Assert.Contains("本地文件元数据", issue.Message);
        Assert.Contains("Fabric", issue.Message);
        Assert.Contains("Forge", issue.Message);
        Assert.False(report.CanInstall);
    }

    [Fact]
    public async Task Quilt_instance_accepts_fabric_and_quilt_candidates_but_not_forge()
    {
        string mods = _ws.NewMods("loader-quilt");
        var target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Quilt, "1.21.4");

        ModConflictReport fabricReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = target,
            Candidate = ModConflictTestKit.Fabric(projectId: "P-f", slug: "fabric-mod", title: "Fabric Mod"),
        });
        Assert.Empty(fabricReport.Errors);

        ModConflictReport quiltReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = target,
            Candidate = ModConflictTestKit.Fabric(projectId: "P-q", slug: "quilt-mod", title: "Quilt Mod", loaders: ["quilt"]),
        });
        Assert.Empty(quiltReport.Errors);

        ModConflictReport forgeReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = target,
            Candidate = ModConflictTestKit.Fabric(projectId: "P-fo", slug: "forge-mod", title: "Forge Mod", loaders: ["forge"]),
        });
        ModConflictIssue issue = Assert.Single(forgeReport.Errors);
        Assert.Equal(ModConflictCode.LoaderMismatch, issue.Code);
        Assert.Contains("Quilt", issue.Message);
    }

    // ---------------- 游戏版本 ----------------

    [Fact]
    public async Task Candidate_not_listing_target_game_version_is_error()
    {
        string mods = _ws.NewMods("game-mismatch");
        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-old", slug: "old-mod", title: "Old Mod", versionName: "1.0.0",
                gameVersions: ["1.20.1", "1.20.2"]),
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.GameVersionMismatch, issue.Code);
        Assert.Equal(ModConflictSeverity.Error, issue.Severity);
        Assert.Contains("1.21.4", issue.Message);
        Assert.Contains("1.20.1", issue.Message);
        Assert.Contains("1.20.2", issue.Message);
        Assert.False(report.CanInstall);
        Assert.True(report.RequiresConfirmation);
    }

    [Theory]
    [InlineData("1.21.4", true)]
    [InlineData("1.21.x", true)]
    [InlineData("1.21.*", true)]
    [InlineData("*", true)]
    [InlineData("1.20.x", false)]
    [InlineData("1.21", false)]
    public async Task Game_version_list_matching_supports_exact_and_wildcards(string listed, bool expectedCompatible)
    {
        string mods = _ws.NewMods("game-match-" + Guid.NewGuid().ToString("N"));
        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-v", slug: "version-mod", title: "Version Mod", gameVersions: [listed]),
        });

        if (expectedCompatible)
        {
            Assert.Empty(report.Errors);
            Assert.True(report.CanInstall);
        }
        else
        {
            ModConflictIssue issue = Assert.Single(report.Errors);
            Assert.Equal(ModConflictCode.GameVersionMismatch, issue.Code);
            Assert.Contains("1.21.4", issue.Message);
        }
    }

    [Fact]
    public async Task Local_metadata_minecraft_range_is_checked_when_game_version_list_is_absent()
    {
        string staging = _ws.NewDirectory("game-metadata-staging");
        string localJar = _ws.WriteJar(staging, "addon-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "addon", "1.0.0", "Addon", depends: "{\"minecraft\":\">=1.21\",\"fabricloader\":\">=0.15.0\"}")));
        var candidate = ModConflictTestKit.Fabric(
            projectId: "P-addon", slug: "addon", title: "Addon", versionName: "1.0.0", localJarPath: localJar, gameVersions: []);

        string modsOld = _ws.NewMods("game-metadata-old");
        ModConflictReport oldReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsOld, ModLoaderKind.Fabric, "1.20.1"),
            Candidate = candidate,
        });
        ModConflictIssue issue = Assert.Single(oldReport.Errors);
        Assert.Equal(ModConflictCode.GameVersionMismatch, issue.Code);
        Assert.Contains(">=1.21", issue.Message);
        Assert.Contains("1.20.1", issue.Message);
        Assert.False(oldReport.CanInstall);

        string modsNew = _ws.NewMods("game-metadata-new");
        ModConflictReport newReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsNew, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = candidate,
        });
        Assert.Empty(newReport.Errors);
        Assert.Empty(newReport.Warnings);
        Assert.True(newReport.CanInstall);
    }

    // ---------------- 依赖版本范围 ----------------

    [Fact]
    public async Task Installed_dependency_version_outside_required_range_is_error()
    {
        string staging = _ws.NewDirectory("dep-version-staging");
        string localJar = _ws.WriteJar(staging, "sodium-extra-0.5.1.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "sodium-extra", "0.5.1", "Sodium Extra", depends: "{\"fabric-api\":\">=0.90.0\"}")));
        var candidate = ModConflictTestKit.Fabric(
            projectId: "P-sx", slug: "sodium-extra", title: "Sodium Extra", versionName: "0.5.1", localJarPath: localJar);

        string modsOld = _ws.NewMods("dep-version-old");
        _ws.WriteJar(modsOld, "fabric-api-0.80.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("fabric-api", "0.80.0", "Fabric API")));
        ModConflictReport oldReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsOld, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = candidate,
        });

        ModConflictIssue issue = Assert.Single(oldReport.Errors);
        Assert.Equal(ModConflictCode.DependencyVersionMismatch, issue.Code);
        Assert.Equal(ModConflictSeverity.Error, issue.Severity);
        Assert.Contains("Fabric API", issue.Message);
        Assert.Contains(">=0.90.0", issue.Message);
        Assert.Contains("0.80.0", issue.Message);
        Assert.Equal("fabric-api", issue.InstalledModId);
        Assert.Equal("fabric-api-0.80.0.jar", issue.InstalledFileName);
        Assert.Empty(oldReport.MissingRequiredDependencies);
        Assert.False(oldReport.CanInstall);

        string modsNew = _ws.NewMods("dep-version-new");
        _ws.WriteJar(modsNew, "fabric-api-0.92.2.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("fabric-api", "0.92.2", "Fabric API")));
        ModConflictReport newReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsNew, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = candidate,
        });
        Assert.Empty(newReport.Errors);
        Assert.Empty(newReport.Warnings);
        Assert.True(newReport.CanInstall);
    }

    [Fact]
    public async Task Batch_dependency_version_outside_required_range_is_error()
    {
        string mods = _ws.NewMods("dep-version-batch");
        string staging = _ws.NewDirectory("dep-version-batch-staging");
        string localJar = _ws.WriteJar(staging, "sodium-extra-0.5.1.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "sodium-extra", "0.5.1", "Sodium Extra", depends: "{\"fabric-api\":\">=0.90.0\"}")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-sx", slug: "sodium-extra", title: "Sodium Extra", versionName: "0.5.1", localJarPath: localJar),
            AdditionalCandidates = [ModConflictTestKit.Fabric(projectId: "P-fapi", slug: "fabric-api", title: "Fabric API", versionId: "v-old", versionName: "0.88.0")],
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.DependencyVersionMismatch, issue.Code);
        Assert.Contains("Fabric API", issue.Message);
        Assert.Contains(">=0.90.0", issue.Message);
        Assert.Contains("0.88.0", issue.Message);
        Assert.Empty(report.MissingRequiredDependencies);
        Assert.False(report.CanInstall);
    }

    [Fact]
    public async Task Dependency_version_mismatch_is_also_tested_through_modrinth_dependency_range()
    {
        string mods = _ws.NewMods("dep-version-modrinth");
        _ws.WriteJar(mods, "fabric-api-0.80.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("fabric-api", "0.80.0", "Fabric API")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-sx", slug: "sodium-extra", title: "Sodium Extra", versionName: "0.5.1",
                dependencies: [ModConflictTestKit.Required("P7dR8mSH", slug: "fabric-api", title: "Fabric API", versionId: "v-fapi", versionRange: ">=0.90.0")]),
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.DependencyVersionMismatch, issue.Code);
        Assert.Contains("0.80.0", issue.Message);
        Assert.Contains(">=0.90.0", issue.Message);
        Assert.Empty(report.MissingRequiredDependencies);
        Assert.True(report.CanInstall == false);
    }

    // ---------------- 元数据格式 ----------------

    [Fact]
    public async Task Forge_mods_toml_metadata_drives_incompatible_missing_and_optional_detection()
    {
        // 已安装 Forge 模组通过 mods.toml 的 incompatible 依赖声明与候选不兼容。
        string mods = _ws.NewMods("forge-installed-incompatible");
        string oldForgeToml = """
[[mods]]
modId="oldforge"
displayName="Old Forge Mod"
version="1.0.0"

[[dependencies.oldforge]]
modId="lithium"
mandatory=true
versionRange="[1.0,2.0)"
ordering="NONE"
side="BOTH"
type="incompatible"
""";
        _ws.WriteJar(mods, "oldforge-1.0.0.jar", ("META-INF/mods.toml", oldForgeToml));

        ModConflictReport incompatibleReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Forge, "1.20.1"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-lithium", slug: "lithium", title: "Lithium", versionName: "1.5.0", loaders: ["forge"], gameVersions: ["1.20.1"]),
        });

        ModConflictIssue incompatibleIssue = Assert.Single(incompatibleReport.Errors);
        Assert.Equal(ModConflictCode.IncompatibleMod, incompatibleIssue.Code);
        Assert.Contains("Old Forge Mod", incompatibleIssue.Message);
        Assert.Contains("Lithium", incompatibleIssue.Message);
        Assert.Contains("[1.0,2.0)", incompatibleIssue.Message);
        Assert.Equal("forge", Assert.Single(incompatibleReport.InstalledMods).Loader);
        Assert.Equal("mods.toml", Assert.Single(incompatibleReport.InstalledMods).MetadataSource);

        // 候选自己的 mods.toml：required / optional / incompatible / side=SERVER 的语义。
        string staging = _ws.NewDirectory("forge-candidate-staging");
        string candidateToml = """
[[mods]]
modId="forgemod"
displayName="Forge Mod"
version="2.0.0"

[[dependencies.forgemod]]
modId="forge"
mandatory=true
versionRange="[47,)"
ordering="NONE"
side="BOTH"
type="required"

[[dependencies.forgemod]]
modId="minecraft"
mandatory=true
versionRange="[1.20.1,1.21)"
ordering="NONE"
side="BOTH"
type="required"

[[dependencies.forgemod]]
modId="cloth-config"
mandatory=true
versionRange="[11.0,)"
ordering="NONE"
side="BOTH"
type="required"

[[dependencies.forgemod]]
modId="modmenu"
mandatory=false
versionRange="[7.0,)"
ordering="NONE"
side="CLIENT"
type="optional"

[[dependencies.forgemod]]
modId="server-only-lib"
mandatory=true
versionRange="*"
ordering="NONE"
side="SERVER"
type="required"
""";
        string localJar = _ws.WriteJar(staging, "forgemod-2.0.0.jar", ("META-INF/mods.toml", candidateToml));
        string emptyMods = _ws.NewMods("forge-candidate-mods");

        ModConflictReport candidateReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(emptyMods, ModLoaderKind.Forge, "1.20.1"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-forgemod", slug: "forgemod", title: "Forge Mod", versionName: "2.0.0",
                localJarPath: localJar, loaders: ["forge"], gameVersions: ["1.20.1"]),
        });

        ModConflictIssue missingIssue = Assert.Single(candidateReport.Errors);
        Assert.Equal(ModConflictCode.MissingRequiredDependency, missingIssue.Code);
        Assert.Contains("cloth-config", missingIssue.Message);
        Assert.Contains("[11.0,)", missingIssue.Message);

        MissingRequiredDependency missing = Assert.Single(candidateReport.MissingRequiredDependencies);
        Assert.Equal("cloth-config", missing.Title);
        Assert.Equal("cloth-config", missing.ModId);
        Assert.Equal("[11.0,)", missing.VersionRange);
        Assert.False(missing.AutoInstallable);

        ModConflictIssue optionalInfo = Assert.Single(candidateReport.Infos);
        Assert.Equal(ModConflictCode.OptionalDependencyMissing, optionalInfo.Code);
        Assert.Contains("modmenu", optionalInfo.Message);

        // forge / minecraft 由加载器与游戏版本处理，side=SERVER 的依赖不在客户端报缺失。
        Assert.DoesNotContain(candidateReport.Errors, issue => issue.Message.Contains("server-only-lib"));
        Assert.DoesNotContain(candidateReport.Errors, issue => issue.Message.Contains("「forge」") || issue.Message.Contains("「minecraft」"));
        Assert.False(candidateReport.CanInstall);
        Assert.True(candidateReport.RequiresConfirmation);
    }

    [Fact]
    public async Task NeoForge_mods_toml_is_parsed_and_matched_only_on_neoforge_instances()
    {
        string mods = _ws.NewMods("neoforge-installed");
        string neoToml = """
[[mods]]
modId="neomod"
displayName="Neo Mod"
version="1.2.0"
""";
        _ws.WriteJar(mods, "neomod-1.2.0.jar", ("META-INF/neoforge.mods.toml", neoToml));

        string staging = _ws.NewDirectory("neoforge-candidate-staging");
        string addonToml = """
[[mods]]
modId="neoaddon"
displayName="Neo Addon"
version="1.0.0"

[[dependencies.neoaddon]]
modId="neomod"
mandatory=true
versionRange="[1.0,2.0)"
ordering="NONE"
side="BOTH"
type="required"
""";
        string localJar = _ws.WriteJar(staging, "neoaddon-1.0.0.jar", ("META-INF/neoforge.mods.toml", addonToml));
        var candidate = ModConflictTestKit.Fabric(
            projectId: "P-neo", slug: "neoaddon", title: "Neo Addon", versionName: "1.0.0",
            localJarPath: localJar, loaders: ["neoforge"], gameVersions: ["1.21.1"]);

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.NeoForge, "1.21.1"),
            Candidate = candidate,
        });

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings);
        Assert.Empty(report.Infos);
        Assert.True(report.CanInstall);
        Assert.False(report.RequiresConfirmation);

        InstalledMod installed = Assert.Single(report.InstalledMods);
        Assert.Equal("neomod", installed.ModId);
        Assert.Equal("Neo Mod", installed.Name);
        Assert.Equal("neoforge", installed.Loader);
        Assert.Equal("neoforge.mods.toml", installed.MetadataSource);

        // 同一 NeoForge 候选放到 Forge 实例：加载器不匹配（不带本地依赖，单独验证加载器判定）。
        string forgeMods = _ws.NewMods("neoforge-on-forge");
        ModConflictReport forgeReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(forgeMods, ModLoaderKind.Forge, "1.21.1"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-neo", slug: "neoaddon", title: "Neo Addon", versionName: "1.0.0", loaders: ["neoforge"], gameVersions: ["1.21.1"]),
        });
        ModConflictIssue issue = Assert.Single(forgeReport.Errors);
        Assert.Equal(ModConflictCode.LoaderMismatch, issue.Code);
        Assert.Contains("NeoForge", issue.Message);
        Assert.Contains("Forge", issue.Message);
    }

    [Fact]
    public async Task Quilt_metadata_is_parsed_and_quilt_instance_runs_fabric_mods()
    {
        string mods = _ws.NewMods("quilt-installed");
        string quiltMod = ModConflictTestKit.QuiltJson(
            "quiltmod", "1.0.0", "Quilt Mod",
            depends: "[{\"id\":\"quilt_loader\",\"versions\":\">=0.20.0\"},{\"id\":\"minecraft\",\"versions\":\">=1.21\"}]");
        _ws.WriteJar(mods, "quiltmod-1.0.0.jar", ("quilt.mod.json", quiltMod));

        string staging = _ws.NewDirectory("quilt-candidate-staging");
        string quiltAddon = ModConflictTestKit.QuiltJson(
            "quiltaddon", "1.0.0", "Quilt Addon",
            depends: "[{\"id\":\"quiltmod\",\"versions\":\">=1.0.0\"}]",
            provides: "[\"quiltaddon-alias\"]");
        string localJar = _ws.WriteJar(staging, "quiltaddon-1.0.0.jar", ("quilt.mod.json", quiltAddon));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Quilt, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-qa", slug: "quiltaddon", title: "Quilt Addon", versionName: "1.0.0",
                localJarPath: localJar, loaders: ["quilt"], gameVersions: ["1.21.4"]),
        });

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings);
        Assert.Empty(report.Infos);
        Assert.True(report.CanInstall);
        Assert.False(report.RequiresConfirmation);

        InstalledMod installed = Assert.Single(report.InstalledMods);
        Assert.Equal("quiltmod", installed.ModId);
        Assert.Equal("Quilt Mod", installed.Name);
        Assert.Equal("quilt", installed.Loader);
        Assert.Equal("quilt.mod.json", installed.MetadataSource);

        // Quilt 实例运行 Fabric 模组：不报加载器不匹配。
        string fabricMods = _ws.NewMods("quilt-fabric-candidate");
        ModConflictReport fabricReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(fabricMods, ModLoaderKind.Quilt, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-fm", slug: "fabric-mod", title: "Fabric Mod"),
        });
        Assert.Empty(fabricReport.Errors);
    }

    [Fact]
    public async Task Legacy_mcmod_info_and_filename_or_manifest_fallbacks_are_supported()
    {
        string mods = _ws.NewMods("legacy-mcmod");
        string mcmodInfo = "[{\"modid\":\"oldmod\",\"name\":\"Old Mod\",\"version\":\"1.0.0\",\"dependencies\":[\"some-lib\"]}]";
        _ws.WriteJar(mods, "oldmod-1.0.0.jar", ("mcmod.info", mcmodInfo));

        InstalledModScanResult scan = InstalledModScanner.Scan(mods);
        InstalledMod oldMod = Assert.Single(scan.Mods);
        Assert.Equal("oldmod", oldMod.ModId);
        Assert.Equal("Old Mod", oldMod.Name);
        Assert.Equal("1.0.0", oldMod.Version);
        Assert.Equal("forge", oldMod.Loader);
        Assert.Equal("mcmod.info", oldMod.MetadataSource);
        Assert.False(oldMod.IsFallback);
        Assert.Equal("some-lib", Assert.Single(oldMod.Depends).ModId);

        ModConflictReport legacyReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Forge, "1.12.2"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-old", slug: "oldmod", title: "Old Mod", loaders: ["forge"], gameVersions: ["1.12.2"]),
        });
        ModConflictIssue legacyIssue = Assert.Single(legacyReport.Warnings);
        Assert.Equal(ModConflictCode.DuplicateMod, legacyIssue.Code);
        Assert.Contains("oldmod-1.0.0.jar", legacyIssue.Message);
        Assert.Empty(legacyReport.Errors);

        // 无元数据、无 manifest：安全退化为文件名推断（不崩溃、不产生警告），仍可参与重复 / 冲突匹配。
        string fallbackMods = _ws.NewMods("fallback-filename");
        _ws.WriteJar(fallbackMods, "mystery-2.3.4.jar", ("readme.txt", "no metadata here"));
        InstalledModScanResult fallbackScan = InstalledModScanner.Scan(fallbackMods);
        Assert.Empty(fallbackScan.Warnings);
        InstalledMod fallback = Assert.Single(fallbackScan.Mods);
        Assert.True(fallback.IsFallback);
        Assert.Equal("fallback", fallback.MetadataSource);
        Assert.Equal("mystery", fallback.ModId);
        Assert.Equal("mystery", fallback.Name);
        Assert.Equal("2.3.4", fallback.Version);
        Assert.Equal("", fallback.Loader);

        ModConflictReport fallbackReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(fallbackMods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-mystery", slug: "mystery", title: "Mystery", versionName: "2.3.4"),
        });
        ModConflictIssue fallbackIssue = Assert.Single(fallbackReport.Warnings);
        Assert.Equal(ModConflictCode.DuplicateMod, fallbackIssue.Code);
        Assert.Contains("mystery-2.3.4.jar", fallbackIssue.Message);
        Assert.Empty(fallbackReport.Errors);

        // MANIFEST 提供名称与版本，文件名提供 id。
        string manifestMods = _ws.NewMods("fallback-manifest");
        _ws.WriteJar(manifestMods, "manifest-mod-1.0.0.jar", ("META-INF/MANIFEST.MF",
            "Manifest-Version: 1.0\r\nImplementation-Title: Manifest Mod\r\nImplementation-Version: 9.9.9\r\n\r\n"));
        InstalledMod manifestMod = Assert.Single(InstalledModScanner.Scan(manifestMods).Mods);
        Assert.True(manifestMod.IsFallback);
        Assert.Equal("manifest-mod", manifestMod.ModId);
        Assert.Equal("Manifest Mod", manifestMod.Name);
        Assert.Equal("9.9.9", manifestMod.Version);
    }

    [Fact]
    public async Task Nested_embedded_mods_are_scanned_and_satisfy_dependencies()
    {
        // 候选 fabric-api 自带内嵌模块 fabric-api-base：不应对自己内嵌的模块报缺失。
        string staging = _ws.NewDirectory("nested-staging");
        byte[] nested = ModConflictTestWorkspace.BuildJar(("fabric.mod.json", ModConflictTestKit.FabricJson("fabric-api-base", "0.4.42", "Fabric API Base")));
        string localJar = _ws.WriteJarBytes(staging, "fabric-api-0.92.2+1.21.4.jar",
            ("fabric.mod.json", Encoding.UTF8.GetBytes(ModConflictTestKit.FabricJson("fabric-api", "0.92.2+1.21.4", "Fabric API",
                depends: "{\"fabric-api-base\":\">=0.4.0\",\"fabricloader\":\">=0.15.0\",\"minecraft\":\">=1.21\"}"))),
            ("META-INF/jars/fabric-api-base-0.4.42.jar", nested));

        InstalledModScanResult staged = InstalledModScanner.Scan(staging);
        Assert.Equal(2, staged.Mods.Count);
        InstalledMod top = Assert.Single(staged.Mods, mod => !mod.IsEmbedded);
        InstalledMod embedded = Assert.Single(staged.Mods, mod => mod.IsEmbedded);
        Assert.Equal("fabric-api", top.ModId);
        Assert.Equal("fabric-api-base", embedded.ModId);
        Assert.Equal("fabric-api-base-0.4.42.jar", embedded.EntryPath.Split('/')[^1]);
        Assert.Equal("fabric-api-0.92.2+1.21.4.jar", embedded.FileName);
        Assert.Equal("fabric", embedded.Loader);

        string modsA = _ws.NewMods("nested-candidate");
        ModConflictReport candidateReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsA, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P7dR8mSH", slug: "fabric-api", title: "Fabric API", versionName: "0.92.2+1.21.4", localJarPath: localJar),
        });
        Assert.Empty(candidateReport.Errors);
        Assert.Empty(candidateReport.Warnings);
        Assert.True(candidateReport.CanInstall);

        // 已安装 jar 内嵌的 innerlib 可以满足候选的必需依赖。
        string modsB = _ws.NewMods("nested-installed");
        byte[] inner = ModConflictTestWorkspace.BuildJar(("fabric.mod.json", ModConflictTestKit.FabricJson("innerlib", "1.2.3", "Inner Lib")));
        _ws.WriteJarBytes(modsB, "bundled-1.0.0.jar",
            ("fabric.mod.json", Encoding.UTF8.GetBytes(ModConflictTestKit.FabricJson("bundled", "1.0.0", "Bundled"))),
            ("META-INF/jarjar/innerlib-1.2.3.jar", inner));
        string stagingB = _ws.NewDirectory("nested-installed-staging");
        string addonJar = _ws.WriteJar(stagingB, "addon-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "addon", "1.0.0", "Addon", depends: "{\"innerlib\":\">=1.0.0\"}")));

        ModConflictReport installedReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsB, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-addon", slug: "addon", title: "Addon", versionName: "1.0.0", localJarPath: addonJar),
        });
        Assert.Empty(installedReport.Errors);
        Assert.Empty(installedReport.MissingRequiredDependencies);
        Assert.Contains(installedReport.InstalledMods, mod => mod.ModId == "innerlib" && mod.IsEmbedded);
    }

    // ---------------- 启动器 UI 适配层只传 ProjectId / VersionId / Kind / FileName 的用法 ----------------

    [Fact]
    public async Task Ui_style_dependencies_with_only_project_version_kind_and_file_name_still_match_installed_mods()
    {
        ModInstallDependency FabricApiDependency() => new()
        {
            ProjectId = "P7dR8mSH",
            VersionId = "v-fapi",
            Kind = ModDependencyKind.Required,
            FileName = "fabric-api-0.92.2+1.21.4.jar",
        };
        ModInstallCandidate SodiumExtra() => ModConflictTestKit.Fabric(
            projectId: "P-sx", slug: "sodium-extra", title: "Sodium Extra", versionName: "0.5.1",
            dependencies: [FabricApiDependency()]);

        // 1) 已安装同文件名：满足。
        string modsExact = _ws.NewMods("ui-style-exact");
        _ws.WriteJar(modsExact, "fabric-api-0.92.2+1.21.4.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("fabric-api", "0.92.2+1.21.4", "Fabric API")));
        ModConflictReport exactReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsExact, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = SodiumExtra(),
        });
        Assert.Empty(exactReport.Errors);
        Assert.Empty(exactReport.MissingRequiredDependencies);

        // 2) 已安装旧版本（文件名不同）：从依赖文件名推断模组 ID fabric-api 仍能匹配已安装 mod id，不误报缺失。
        string modsOlder = _ws.NewMods("ui-style-older");
        _ws.WriteJar(modsOlder, "fabric-api-0.80.0+1.21.4.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("fabric-api", "0.80.0+1.21.4", "Fabric API")));
        ModConflictReport olderReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsOlder, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = SodiumExtra(),
        });
        Assert.Empty(olderReport.Errors);
        Assert.Empty(olderReport.MissingRequiredDependencies);

        // 3) 未安装：进入 MissingRequiredDependencies；Title 从文件名退化出可读的 fabric-api（优于不透明的项目 ID）。
        string modsNone = _ws.NewMods("ui-style-missing");
        ModConflictReport missingReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsNone, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = SodiumExtra(),
        });
        ModConflictIssue missingIssue = Assert.Single(missingReport.Errors);
        Assert.Equal(ModConflictCode.MissingRequiredDependency, missingIssue.Code);
        Assert.Contains("fabric-api", missingIssue.Message);
        Assert.Contains("P7dR8mSH", missingIssue.Message);
        MissingRequiredDependency missing = Assert.Single(missingReport.MissingRequiredDependencies);
        Assert.Equal("P7dR8mSH", missing.ProjectId);
        Assert.Equal("v-fapi", missing.VersionId);
        Assert.Equal("fabric-api", missing.Title);
        Assert.Equal(["Sodium Extra"], missing.RequiredBy);
        Assert.True(missing.AutoInstallable);
        Assert.True(missingReport.CanAutoInstallMissingDependencies);
        Assert.False(missingReport.CanInstall);

        // 4) 候选只带目标文件名（slug 与已安装 mod id 不同）：文件名推断出 sodium，仍判定为已安装的同一模组。
        string modsCandidateFile = _ws.NewMods("ui-style-candidate-file");
        _ws.WriteJar(modsCandidateFile, "sodium-fabric-0.5.8+mc1.21.4.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.5.8", "Sodium")));
        ModConflictReport duplicateReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsCandidateFile, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "AANobbMI", slug: "sodium-modrinth", title: "Sodium", versionName: "0.6.1", fileName: "sodium-fabric-0.6.1+mc1.21.4.jar"),
        });
        ModConflictIssue duplicateIssue = Assert.Single(duplicateReport.Warnings);
        Assert.Equal(ModConflictCode.DuplicateMod, duplicateIssue.Code);
        Assert.Empty(duplicateReport.Errors);
        Assert.Contains("sodium-fabric-0.5.8+mc1.21.4.jar", duplicateIssue.Message);

        // 5) incompat 声明只带依赖文件名：从文件名推断 sodium 并命中已安装的 Sodium。
        string modsIncompatible = _ws.NewMods("ui-style-incompatible");
        _ws.WriteJar(modsIncompatible, "sodium-fabric-0.5.8+mc1.21.4.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.5.8", "Sodium")));
        ModConflictReport incompatibleReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsIncompatible, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-sx", slug: "sodium-extra", title: "Sodium Extra", versionName: "0.5.1",
                dependencies: [new ModInstallDependency { ProjectId = "AANobbMI", Kind = ModDependencyKind.Incompatible, FileName = "sodium-fabric-0.5.8+mc1.21.4.jar" }]),
        });
        ModConflictIssue incompatibleIssue = Assert.Single(incompatibleReport.Errors);
        Assert.Equal(ModConflictCode.IncompatibleMod, incompatibleIssue.Code);
        Assert.Contains("Sodium Extra", incompatibleIssue.Message);
        Assert.Contains("Sodium", incompatibleIssue.Message);
        Assert.Contains("sodium-fabric-0.5.8+mc1.21.4.jar", incompatibleIssue.Message);
    }

    // ---------------- 容错 / 禁用 / 确定性 ----------------

    [Fact]
    public async Task Malformed_installed_jars_are_tolerated_with_warnings_and_do_not_block_install()
    {
        string mods = _ws.NewMods("malformed-installed");
        _ws.WriteRawFile(mods, "broken.jar", Encoding.UTF8.GetBytes("this is definitely not a zip archive"));
        _ws.WriteJar(mods, "badmeta-1.0.0.jar", ("fabric.mod.json", "{ this is not valid json"));
        _ws.WriteJar(mods, "garbage-1.0.0.jar", ("data/readme.txt", "no metadata here"));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-sodium", slug: "sodium", title: "Sodium", versionName: "0.6.1"),
        });

        Assert.Empty(report.Errors);
        Assert.True(report.CanInstall);
        Assert.True(report.RequiresConfirmation);
        Assert.True(report.Warnings.Count >= 2);
        Assert.Contains(report.Warnings, warning => warning.Code == ModConflictCode.MalformedModFile && warning.Message.Contains("broken.jar"));
        Assert.Contains(report.Warnings, warning => warning.Code == ModConflictCode.MalformedModFile && warning.Message.Contains("badmeta-1.0.0.jar") && warning.Message.Contains("fabric.mod.json"));

        // broken.jar 无法读取被忽略；badmeta 退化按文件名识别；garbage 无元数据但仍是合法 jar，按文件名 / manifest 退化。
        Assert.DoesNotContain(report.InstalledMods, mod => mod.FileName == "broken.jar");
        InstalledMod badmeta = Assert.Single(report.InstalledMods, mod => mod.FileName == "badmeta-1.0.0.jar");
        Assert.True(badmeta.IsFallback);
        Assert.Equal("badmeta", badmeta.ModId);
        Assert.Equal("1.0.0", badmeta.Version);
        InstalledMod garbage = Assert.Single(report.InstalledMods, mod => mod.FileName == "garbage-1.0.0.jar");
        Assert.True(garbage.IsFallback);
        Assert.Equal("garbage", garbage.ModId);
        Assert.Equal("1.0.0", garbage.Version);
    }

    [Fact]
    public async Task Malformed_or_missing_candidate_jar_is_warning_not_crash()
    {
        string mods = _ws.NewMods("malformed-candidate");
        string staging = _ws.NewDirectory("malformed-candidate-staging");
        string broken = _ws.WriteRawFile(staging, "broken-candidate.jar", Encoding.UTF8.GetBytes("not a zip"));
        string badMeta = _ws.WriteJar(staging, "bad-candidate-1.0.0.jar", ("fabric.mod.json", "{\"id\": 42, broken"));

        ModConflictReport brokenReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-x", slug: "candidate-x", title: "Candidate X", localJarPath: broken),
        });
        ModConflictIssue brokenIssue = Assert.Single(brokenReport.Warnings);
        Assert.Equal(ModConflictCode.CandidateJarUnreadable, brokenIssue.Code);
        Assert.Equal(ModConflictSeverity.Warning, brokenIssue.Severity);
        Assert.Contains("broken-candidate.jar", brokenIssue.Message);
        Assert.Empty(brokenReport.Errors);
        Assert.True(brokenReport.CanInstall);
        Assert.True(brokenReport.RequiresConfirmation);

        ModConflictReport badMetaReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-y", slug: "candidate-y", title: "Candidate Y", localJarPath: badMeta),
        });
        ModConflictIssue badMetaIssue = Assert.Single(badMetaReport.Warnings);
        Assert.Equal(ModConflictCode.CandidateJarUnreadable, badMetaIssue.Code);
        Assert.Contains("bad-candidate-1.0.0.jar", badMetaIssue.Message);
        Assert.Contains("fabric.mod.json", badMetaIssue.Message);
        Assert.Empty(badMetaReport.Errors);
        Assert.True(badMetaReport.CanInstall);
        Assert.True(badMetaReport.RequiresConfirmation);

        string missing = Path.Combine(staging, "does-not-exist.jar");
        ModConflictReport missingReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-z", slug: "candidate-z", title: "Candidate Z", localJarPath: missing),
        });
        ModConflictIssue missingIssue = Assert.Single(missingReport.Warnings);
        Assert.Equal(ModConflictCode.CandidateJarUnreadable, missingIssue.Code);
        Assert.Contains("本地文件不存在", missingIssue.Message);
        Assert.Contains("does-not-exist.jar", missingIssue.Message);
        Assert.Empty(missingReport.Errors);
        Assert.True(missingReport.CanInstall);
        Assert.True(missingReport.RequiresConfirmation);
    }

    [Fact]
    public async Task Disabled_jars_are_ignored_by_scanner_and_checker()
    {
        string mods = _ws.NewMods("disabled");
        // 如果生效：会与候选 lithium 冲突（breaks）、与候选 sodium 重复；但都以 .disabled 结尾，必须被忽略。
        _ws.WriteJar(mods, "sodium-0.5.8.jar.disabled", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "sodium", "0.5.8", "Sodium", breaks: "{\"lithium\":\"*\"}")));
        _ws.WriteJar(mods, "evil-1.0.0.jar.disabled", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "evil", "1.0.0", "Evil", breaks: "{\"lithium\":\"*\"}")));

        InstalledModScanResult scan = InstalledModScanner.Scan(mods);
        Assert.Empty(scan.Mods);
        Assert.Empty(scan.Warnings);
        Assert.Equal(["evil-1.0.0.jar.disabled", "sodium-0.5.8.jar.disabled"], scan.DisabledFiles);

        var target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4");
        ModConflictReport lithiumReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = target,
            Candidate = ModConflictTestKit.Fabric(projectId: "P-lithium", slug: "lithium", title: "Lithium", versionName: "0.6.1"),
        });
        Assert.Empty(lithiumReport.Errors);
        Assert.Empty(lithiumReport.Warnings);
        Assert.Empty(lithiumReport.InstalledMods);
        Assert.True(lithiumReport.CanInstall);
        Assert.False(lithiumReport.RequiresConfirmation);

        ModConflictReport sodiumReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = target,
            Candidate = ModConflictTestKit.Fabric(projectId: "AANobbMI", slug: "sodium", title: "Sodium", versionName: "0.5.8"),
        });
        Assert.Empty(sodiumReport.Errors);
        Assert.Empty(sodiumReport.Warnings);
        Assert.True(sodiumReport.CanInstall);
        Assert.False(sodiumReport.RequiresConfirmation);
    }

    [Fact]
    public async Task CheckAsync_is_deterministic_and_honours_cancellation()
    {
        string mods = _ws.NewMods("deterministic");
        _ws.WriteJar(mods, "bad.jar", ("fabric.mod.json", "{ bad json"));
        _ws.WriteJar(mods, "sodium-0.5.8.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.5.8", "Sodium", breaks: "{\"lithium\":\"*\"}")));
        var request = new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-lithium", slug: "lithium", title: "Lithium", versionName: "0.6.1",
                dependencies:
                [
                    ModConflictTestKit.Required("P-fapi", slug: "fabric-api", title: "Fabric API", versionId: "v-fapi"),
                    ModConflictTestKit.Optional("P-jade", slug: "jade", title: "Jade"),
                ]),
        };

        ModConflictReport first = await ModConflictChecker.CheckAsync(request);
        ModConflictReport second = await ModConflictChecker.CheckAsync(request);

        Assert.Equal(first.Errors.Select(issue => (issue.Code, issue.Severity, issue.Message)), second.Errors.Select(issue => (issue.Code, issue.Severity, issue.Message)));
        Assert.Equal(first.Warnings.Select(issue => (issue.Code, issue.Message)), second.Warnings.Select(issue => (issue.Code, issue.Message)));
        Assert.Equal(first.Infos.Select(issue => (issue.Code, issue.Message)), second.Infos.Select(issue => (issue.Code, issue.Message)));
        Assert.Equal(first.MissingRequiredDependencies.Select(item => (item.ProjectId, item.VersionId, item.Title)), second.MissingRequiredDependencies.Select(item => (item.ProjectId, item.VersionId, item.Title)));
        Assert.Equal(first.InstalledMods.Select(mod => (mod.FileName, mod.ModId, mod.Version)), second.InstalledMods.Select(mod => (mod.FileName, mod.ModId, mod.Version)));

        Assert.Contains(first.Warnings, warning => warning.Code == ModConflictCode.MalformedModFile);
        Assert.Contains(first.Errors, error => error.Code == ModConflictCode.IncompatibleMod);
        Assert.Contains(first.Errors, error => error.Code == ModConflictCode.MissingRequiredDependency);
        Assert.Contains(first.Infos, info => info.Code == ModConflictCode.OptionalDependencyMissing);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ModConflictChecker.CheckAsync(request, cts.Token));
        await Assert.ThrowsAsync<ArgumentNullException>(() => ModConflictChecker.CheckAsync(null!));
        Assert.Throws<ArgumentNullException>(() => ModConflictChecker.Check(null!));
    }
}
