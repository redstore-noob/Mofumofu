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
/// 安装前模组冲突检测（ModConflictChecker）核心场景：干净安装、重复 / 冲突、两个方向的不兼容声明、
/// 缺失必需前置、批次解析、批次内冲突、可选前置 Info 等。全部用真实 zip 构造已安装模组与候选本地 jar。
/// </summary>
public sealed class ModConflictCheckerTests : IDisposable
{
    private readonly ModConflictTestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    [Fact]
    public async Task Clean_install_has_no_issues_and_needs_no_confirmation()
    {
        string mods = _ws.NewMods("clean");
        _ws.WriteJar(mods, "sodium-0.5.8.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.5.8", "Sodium")));
        string staging = _ws.NewDirectory("clean-staging");
        string localJar = _ws.WriteJar(staging, "lithium-0.6.1.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "lithium", "0.6.1", "Lithium",
            depends: "{\"fabricloader\":\">=0.15.0\",\"minecraft\":\">=1.21\",\"java\":\">=21\"}")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "proj-lithium", slug: "lithium", title: "Lithium",
                versionName: "0.6.1+mc1.21.4", localJarPath: localJar),
        });

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings);
        Assert.Empty(report.Infos);
        Assert.Empty(report.MissingRequiredDependencies);
        Assert.True(report.CanInstall);
        Assert.False(report.RequiresConfirmation);
        Assert.True(report.IsClean);
        Assert.Equal("Fabric", report.Target.LoaderDisplayName);
        Assert.Equal("1.21.4", report.Target.GameVersion);
        Assert.Single(report.Batch);

        InstalledMod installed = Assert.Single(report.InstalledMods);
        Assert.Equal("sodium", installed.ModId);
        Assert.Equal("0.5.8", installed.Version);
        Assert.Equal("fabric", installed.Loader);
        Assert.Equal("fabric.mod.json", installed.MetadataSource);
        Assert.False(installed.IsFallback);
    }

    [Fact]
    public async Task Already_installed_same_mod_and_same_version_is_warning_requiring_confirmation()
    {
        string mods = _ws.NewMods("duplicate-same");
        _ws.WriteJar(mods, "sodium-0.5.8.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.5.8", "Sodium")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "AANobbMI", slug: "sodium", title: "Sodium", versionName: "0.5.8+mc1.21.4"),
        });

        ModConflictIssue issue = Assert.Single(report.Errors.Concat(report.Warnings));
        Assert.Equal(ModConflictCode.DuplicateMod, issue.Code);
        Assert.Equal(ModConflictSeverity.Warning, issue.Severity);
        Assert.Empty(report.Errors);
        Assert.Contains("已安装相同版本", issue.Message);
        Assert.Contains("Sodium", issue.Message);
        Assert.Contains("sodium-0.5.8.jar", issue.Message);
        Assert.Equal("sodium", issue.InstalledModId);
        Assert.Equal("sodium-0.5.8.jar", issue.InstalledFileName);
        Assert.Equal(["sodium-0.5.8.jar"], issue.Files);

        // 警告不阻断安装，但需要用户确认（弹窗：仍然安装 / 取消）。
        Assert.True(report.CanInstall);
        Assert.True(report.RequiresConfirmation);
        Assert.False(report.IsClean);
        Assert.Empty(report.MissingRequiredDependencies);
    }

    [Fact]
    public async Task Already_installed_same_mod_id_with_different_slug_or_version_is_warning()
    {
        string mods = _ws.NewMods("duplicate-version");
        _ws.WriteJar(mods, "sodium-0.5.8.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.5.8", "Sodium")));
        string staging = _ws.NewDirectory("duplicate-version-staging");
        string localJar = _ws.WriteJar(staging, "sodium-0.6.1.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.6.1", "Sodium")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            // slug 与已安装 mod id 不同，但本地 jar 声明的 mod id / 名称与已安装的一致：是同一个模组的新版本，不是 ID 冲突。
            Candidate = ModConflictTestKit.Fabric(projectId: "AANobbMI", slug: "sodium-fabric", title: "Sodium", versionName: "0.6.1", localJarPath: localJar),
        });

        ModConflictIssue issue = Assert.Single(report.Warnings);
        Assert.Equal(ModConflictCode.DuplicateMod, issue.Code);
        Assert.Equal(ModConflictSeverity.Warning, issue.Severity);
        Assert.Empty(report.Errors);
        Assert.Contains("0.5.8", issue.Message);
        Assert.Contains("0.6.1", issue.Message);
        Assert.Contains("两个版本", issue.Message);
        Assert.Contains("sodium-0.5.8.jar", issue.Message);
        Assert.True(report.CanInstall);
        Assert.True(report.RequiresConfirmation);
    }

    [Fact]
    public async Task Different_mod_declaring_the_same_mod_id_is_error()
    {
        string mods = _ws.NewMods("collision");
        _ws.WriteJar(mods, "real-foo-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sharedid", "1.0.0", "Real Foo")));
        string staging = _ws.NewDirectory("collision-staging");
        string localJar = _ws.WriteJar(staging, "bar-mod-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sharedid", "1.0.0", "Bar Mod")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "proj-bar", slug: "bar-mod", title: "Bar Mod", versionName: "1.0.0", localJarPath: localJar),
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.ModIdCollision, issue.Code);
        Assert.Equal(ModConflictSeverity.Error, issue.Severity);
        Assert.Contains("sharedid", issue.Message);
        Assert.Contains("Real Foo", issue.Message);
        Assert.Contains("Bar Mod", issue.Message);
        Assert.Contains("real-foo-1.0.0.jar", issue.Message);
        Assert.Equal("sharedid", issue.InstalledModId);
        Assert.Equal("real-foo-1.0.0.jar", issue.InstalledFileName);
        Assert.False(report.CanInstall);
        Assert.True(report.RequiresConfirmation);
    }

    [Fact]
    public async Task Candidate_declaring_installed_mod_incompatible_is_error()
    {
        string mods = _ws.NewMods("candidate-breaks");
        _ws.WriteJar(mods, "sodium-0.5.8.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.5.8", "Sodium")));
        string staging = _ws.NewDirectory("candidate-breaks-staging");
        string localJar = _ws.WriteJar(staging, "sodium-extra-0.5.1.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "sodium-extra", "0.5.1", "Sodium Extra", breaks: "{\"sodium\":\"<0.6.0\"}")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-sx", slug: "sodium-extra", title: "Sodium Extra", versionName: "0.5.1", localJarPath: localJar),
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.IncompatibleMod, issue.Code);
        Assert.Equal(ModConflictSeverity.Error, issue.Severity);
        Assert.Contains("Sodium Extra", issue.Message);
        Assert.Contains("Sodium", issue.Message);
        Assert.Contains("0.5.8", issue.Message);
        Assert.Contains("<0.6.0", issue.Message);
        Assert.Contains("sodium-0.5.8.jar", issue.Message);
        Assert.False(report.CanInstall);
        Assert.True(report.RequiresConfirmation);
        Assert.DoesNotContain(report.Warnings, warning => warning.Code == ModConflictCode.DuplicateMod);
    }

    [Fact]
    public async Task Candidate_break_declaration_outside_installed_version_range_is_not_a_conflict()
    {
        string mods = _ws.NewMods("candidate-breaks-range-ok");
        _ws.WriteJar(mods, "sodium-0.6.1.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.6.1", "Sodium")));
        string staging = _ws.NewDirectory("candidate-breaks-range-ok-staging");
        string localJar = _ws.WriteJar(staging, "sodium-extra-0.5.1.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "sodium-extra", "0.5.1", "Sodium Extra", breaks: "{\"sodium\":\"<0.6.0\"}")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-sx", slug: "sodium-extra", title: "Sodium Extra", versionName: "0.5.1", localJarPath: localJar),
        });

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings);
        Assert.True(report.CanInstall);
        Assert.False(report.RequiresConfirmation);
    }

    [Fact]
    public async Task Installed_mod_declaring_candidate_incompatible_is_error()
    {
        string mods = _ws.NewMods("installed-breaks");
        _ws.WriteJar(mods, "oldmod-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "oldmod", "1.0.0", "Old Mod", breaks: "{\"sodium\":\"*\",\"lithium\":\"<2.0.0\"}")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "AANobbMI", slug: "sodium", title: "Sodium", versionName: "0.6.1"),
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.IncompatibleMod, issue.Code);
        Assert.Equal(ModConflictSeverity.Error, issue.Severity);
        Assert.Contains("已安装的", issue.Message);
        Assert.Contains("Old Mod", issue.Message);
        Assert.Contains("1.0.0", issue.Message);
        Assert.Contains("oldmod-1.0.0.jar", issue.Message);
        Assert.Contains("Sodium", issue.Message);
        Assert.Contains("sodium", issue.Message.ToLowerInvariant());
        Assert.Equal("oldmod", issue.InstalledModId);
        Assert.Equal("oldmod-1.0.0.jar", issue.InstalledFileName);
        Assert.False(report.CanInstall);
        Assert.True(report.RequiresConfirmation);
    }

    [Fact]
    public async Task Installed_break_range_not_matching_candidate_version_is_not_a_conflict()
    {
        string mods = _ws.NewMods("installed-breaks-range-ok");
        _ws.WriteJar(mods, "oldmod-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "oldmod", "1.0.0", "Old Mod", breaks: "{\"sodium\":\"<0.5.0\"}")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "AANobbMI", slug: "sodium", title: "Sodium", versionName: "0.6.1"),
        });

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings);
        Assert.True(report.CanInstall);
        Assert.False(report.RequiresConfirmation);
    }

    [Fact]
    public async Task Candidate_modrinth_incompatible_dependency_targeting_installed_mod_is_error()
    {
        string mods = _ws.NewMods("explicit-incompatible");
        _ws.WriteJar(mods, "iris-1.7.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("iris", "1.7.0", "Iris")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-sodium", slug: "sodium", title: "Sodium", versionName: "0.6.1",
                dependencies: [ModConflictTestKit.Incompatible("YL57xq9U", slug: "iris", title: "Iris")]),
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.IncompatibleMod, issue.Code);
        Assert.Contains("Sodium", issue.Message);
        Assert.Contains("Iris", issue.Message);
        Assert.Contains("iris-1.7.0.jar", issue.Message);
        Assert.Equal("YL57xq9U", issue.RelatedProjectId);
        Assert.False(report.CanInstall);
        Assert.Empty(report.MissingRequiredDependencies);
    }

    [Fact]
    public async Task Missing_required_dependency_is_error_and_auto_installable_with_project_and_version_ids()
    {
        string mods = _ws.NewMods("missing-required");
        _ws.WriteJar(mods, "sodium-0.5.8.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.5.8", "Sodium")));
        string staging = _ws.NewDirectory("missing-required-staging");
        string localJar = _ws.WriteJar(staging, "sodium-extra-0.5.1.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "sodium-extra", "0.5.1", "Sodium Extra", depends: "{\"fabric-api\":\">=0.90.0\",\"sodium\":\">=0.5.0\"}")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-sx", slug: "sodium-extra", title: "Sodium Extra", versionName: "0.5.1", localJarPath: localJar,
                dependencies: [ModConflictTestKit.Required("P7dR8mSH", slug: "fabric-api", title: "Fabric API", versionId: "v-fapi")]),
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.MissingRequiredDependency, issue.Code);
        Assert.Equal(ModConflictSeverity.Error, issue.Severity);
        Assert.Contains("缺少必需的前置模组", issue.Message);
        Assert.Contains("Fabric API", issue.Message);
        Assert.Contains("P7dR8mSH", issue.Message);
        Assert.Contains("v-fapi", issue.Message);
        Assert.Contains(">=0.90.0", issue.Message);

        // 本地元数据里的 fabric-api 与 Modrinth 依赖（ProjectId P7dR8mSH / Slug fabric-api）合并成同一条缺失前置。
        MissingRequiredDependency missing = Assert.Single(report.MissingRequiredDependencies);
        Assert.Equal("P7dR8mSH", missing.ProjectId);
        Assert.Equal("v-fapi", missing.VersionId);
        Assert.Equal("Fabric API", missing.Title);
        Assert.Equal("fabric-api", missing.Slug);
        Assert.Equal("fabric-api", missing.ModId);
        Assert.Contains(">=0.90.0", missing.VersionRange);
        Assert.True(missing.AutoInstallable);
        Assert.Equal(["Sodium Extra"], missing.RequiredBy);
        Assert.Equal(["P-sx"], missing.RequiredByProjectIds);
        Assert.True(report.CanAutoInstallMissingDependencies);

        // sodium 已安装且版本满足 >=0.5.0，不应被报缺失（Errors 里只有 fabric-api 一条）。
        Assert.False(report.CanInstall);
        Assert.True(report.RequiresConfirmation);
    }

    [Fact]
    public async Task Missing_required_dependency_with_only_mod_id_is_not_auto_installable()
    {
        string mods = _ws.NewMods("missing-modid");
        string staging = _ws.NewDirectory("missing-modid-staging");
        string localJar = _ws.WriteJar(staging, "addon-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "addon", "1.0.0", "Addon", depends: "{\"cloth-config\":\">=11.0.0\"}")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-addon", slug: "addon", title: "Addon", versionName: "1.0.0", localJarPath: localJar),
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.MissingRequiredDependency, issue.Code);
        Assert.Contains("cloth-config", issue.Message);
        Assert.Contains(">=11.0.0", issue.Message);
        Assert.Contains("手动安装", issue.Message);

        MissingRequiredDependency missing = Assert.Single(report.MissingRequiredDependencies);
        Assert.Equal("", missing.ProjectId);
        Assert.Equal("", missing.VersionId);
        Assert.Equal("cloth-config", missing.Title);
        Assert.Equal("cloth-config", missing.ModId);
        Assert.Equal(">=11.0.0", missing.VersionRange);
        Assert.False(missing.AutoInstallable);
        Assert.False(report.CanAutoInstallMissingDependencies);
        Assert.False(report.CanInstall);
    }

    [Fact]
    public async Task Batch_dependency_resolves_missing_required_dependency()
    {
        string mods = _ws.NewMods("batch-resolves");
        _ws.WriteJar(mods, "sodium-0.5.8.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("sodium", "0.5.8", "Sodium")));
        string staging = _ws.NewDirectory("batch-resolves-staging");
        string localJar = _ws.WriteJar(staging, "sodium-extra-0.5.1.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "sodium-extra", "0.5.1", "Sodium Extra", depends: "{\"fabric-api\":\">=0.90.0\",\"sodium\":\">=0.5.0\"}")));

        var fabricApi = ModConflictTestKit.Fabric(
            projectId: "P7dR8mSH", slug: "fabric-api", title: "Fabric API", versionId: "v-fapi", versionName: "0.92.2+1.21.4");

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-sx", slug: "sodium-extra", title: "Sodium Extra", versionName: "0.5.1", localJarPath: localJar,
                dependencies: [ModConflictTestKit.Required("P7dR8mSH", slug: "fabric-api", title: "Fabric API", versionId: "v-fapi")]),
            AdditionalCandidates = [fabricApi],
        });

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings);
        Assert.Empty(report.MissingRequiredDependencies);
        Assert.True(report.CanInstall);
        Assert.False(report.RequiresConfirmation);
        Assert.Equal(2, report.Batch.Count);
        Assert.Same(fabricApi, report.Batch[1]);
    }

    [Fact]
    public async Task Required_dependencies_of_batch_dependencies_are_also_checked()
    {
        string mods = _ws.NewMods("batch-transitive");
        string staging = _ws.NewDirectory("batch-transitive-staging");
        string localJar = _ws.WriteJar(staging, "sodium-extra-0.5.1.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "sodium-extra", "0.5.1", "Sodium Extra", depends: "{\"fabric-api\":\">=0.90.0\"}")));

        var fabricApi = ModConflictTestKit.Fabric(
            projectId: "P7dR8mSH", slug: "fabric-api", title: "Fabric API", versionId: "v-fapi", versionName: "0.92.2+1.21.4",
            dependencies: [ModConflictTestKit.Required("P-arch", slug: "architectury-api", title: "Architectury API", versionId: "v-arch")]);

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-sx", slug: "sodium-extra", title: "Sodium Extra", versionName: "0.5.1", localJarPath: localJar,
                dependencies: [ModConflictTestKit.Required("P7dR8mSH", slug: "fabric-api", title: "Fabric API", versionId: "v-fapi")]),
            AdditionalCandidates = [fabricApi],
        });

        ModConflictIssue issue = Assert.Single(report.Errors);
        Assert.Equal(ModConflictCode.MissingRequiredDependency, issue.Code);
        Assert.Contains("Architectury API", issue.Message);
        Assert.Contains("Fabric API", issue.Message);
        Assert.Equal("P7dR8mSH", issue.CandidateProjectId);

        MissingRequiredDependency missing = Assert.Single(report.MissingRequiredDependencies);
        Assert.Equal("P-arch", missing.ProjectId);
        Assert.Equal("v-arch", missing.VersionId);
        Assert.Equal("Architectury API", missing.Title);
        Assert.Equal(["Fabric API"], missing.RequiredBy);
        Assert.Equal(["P7dR8mSH"], missing.RequiredByProjectIds);
        Assert.True(missing.AutoInstallable);
    }

    [Fact]
    public async Task Batch_conflict_between_primary_and_additional_candidate_is_error()
    {
        // 方向一：主候选的本地元数据 breaks 同批安装的依赖。
        string modsA = _ws.NewMods("batch-conflict-local");
        string stagingA = _ws.NewDirectory("batch-conflict-local-staging");
        string localJar = _ws.WriteJar(stagingA, "mod-a-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "mod-a", "1.0.0", "Mod A", breaks: "{\"mod-b\":\"*\"}")));
        var bCandidate = ModConflictTestKit.Fabric(projectId: "proj-b", slug: "mod-b", title: "Mod B", versionName: "2.0.0");

        ModConflictReport localReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsA, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "proj-a", slug: "mod-a", title: "Mod A", versionName: "1.0.0", localJarPath: localJar),
            AdditionalCandidates = [bCandidate],
        });

        ModConflictIssue localIssue = Assert.Single(localReport.Errors);
        Assert.Equal(ModConflictCode.IncompatibleMod, localIssue.Code);
        Assert.Contains("同批安装", localIssue.Message);
        Assert.Contains("Mod A", localIssue.Message);
        Assert.Contains("Mod B", localIssue.Message);
        Assert.Equal("proj-b", localIssue.RelatedProjectId);
        Assert.Empty(localIssue.Files);

        // 方向二：主候选通过 Modrinth 依赖声明 incompatible，指向同批安装的依赖。
        string modsB = _ws.NewMods("batch-conflict-dependency");
        ModConflictReport dependencyReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsB, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "proj-a", slug: "mod-a", title: "Mod A", versionName: "1.0.0",
                dependencies: [ModConflictTestKit.Incompatible("proj-b", slug: "mod-b", title: "Mod B")]),
            AdditionalCandidates = [bCandidate],
        });

        ModConflictIssue dependencyIssue = Assert.Single(dependencyReport.Errors);
        Assert.Equal(ModConflictCode.IncompatibleMod, dependencyIssue.Code);
        Assert.Contains("同批安装", dependencyIssue.Message);
        Assert.Contains("Mod B", dependencyIssue.Message);
        Assert.False(dependencyReport.CanInstall);
    }

    [Fact]
    public async Task Batch_duplicate_project_versions_and_cross_project_mod_id_collision_are_detected()
    {
        // 同一项目两个版本同批安装 → Warning DuplicateMod。
        string modsDup = _ws.NewMods("batch-duplicate");
        ModConflictReport duplicateReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsDup, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-same", slug: "mod-a", title: "Mod A", versionId: "v1", versionName: "1.0.0"),
            AdditionalCandidates = [ModConflictTestKit.Fabric(projectId: "P-same", slug: "mod-a", title: "Mod A", versionId: "v2", versionName: "2.0.0")],
        });

        ModConflictIssue duplicate = Assert.Single(duplicateReport.Warnings);
        Assert.Equal(ModConflictCode.DuplicateMod, duplicate.Code);
        Assert.Contains("多个版本", duplicate.Message);
        Assert.Contains("1.0.0", duplicate.Message);
        Assert.Contains("2.0.0", duplicate.Message);
        Assert.Empty(duplicateReport.Errors);
        Assert.True(duplicateReport.CanInstall);
        Assert.True(duplicateReport.RequiresConfirmation);

        // 两个不同项目在批次里声明同一个 mod id → Error ModIdCollision。
        string modsCollision = _ws.NewMods("batch-collision");
        string staging = _ws.NewDirectory("batch-collision-staging");
        string jarA = _ws.WriteJar(staging, "alpha-a-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("alpha", "1.0.0", "Alpha Mod")));
        string jarB = _ws.WriteJar(staging, "alpha-b-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("alpha", "1.0.0", "Beta Mod")));

        ModConflictReport collisionReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsCollision, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-alpha", slug: "mod-a", title: "Alpha Mod", versionName: "1.0.0", localJarPath: jarA),
            AdditionalCandidates = [ModConflictTestKit.Fabric(projectId: "P-beta", slug: "mod-b", title: "Beta Mod", versionName: "1.0.0", localJarPath: jarB)],
        });

        ModConflictIssue collision = Assert.Single(collisionReport.Errors);
        Assert.Equal(ModConflictCode.ModIdCollision, collision.Code);
        Assert.Contains("同一批次", collision.Message);
        Assert.Contains("alpha", collision.Message);
        Assert.Contains("Alpha Mod", collision.Message);
        Assert.Contains("Beta Mod", collision.Message);
        Assert.False(collisionReport.CanInstall);

        // 与主候选完全相同的附加候选被去重，不产生假的重复警告。
        string modsSame = _ws.NewMods("batch-identical");
        var primary = ModConflictTestKit.Fabric(projectId: "P-same", slug: "mod-a", title: "Mod A", versionId: "v1", versionName: "1.0.0");
        ModConflictReport sameReport = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(modsSame, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = primary,
            AdditionalCandidates = [ModConflictTestKit.Fabric(projectId: "P-same", slug: "mod-a", title: "Mod A", versionId: "v1", versionName: "1.0.0")],
        });
        Assert.Empty(sameReport.Errors);
        Assert.Empty(sameReport.Warnings);
        Assert.Single(sameReport.Batch);
        Assert.Same(primary, sameReport.Batch[0]);
    }

    [Fact]
    public async Task Optional_and_recommended_missing_dependencies_are_info_only()
    {
        string mods = _ws.NewMods("optional-info");
        string staging = _ws.NewDirectory("optional-info-staging");
        string localJar = _ws.WriteJar(staging, "addon-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson(
            "addon", "1.0.0", "Addon", recommends: "{\"modmenu\":\">=7.0.0\",\"cloth-config\":\">=11.0.0\"}")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-addon", slug: "addon", title: "Addon", versionName: "1.0.0", localJarPath: localJar,
                dependencies: [ModConflictTestKit.Optional("P-modmenu", slug: "modmenu", title: "Mod Menu", versionId: "v-mm")]),
        });

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings);
        Assert.Empty(report.MissingRequiredDependencies);
        Assert.Equal(2, report.Infos.Count);
        Assert.All(report.Infos, info => Assert.Equal(ModConflictCode.OptionalDependencyMissing, info.Code));
        Assert.All(report.Infos, info => Assert.Equal(ModConflictSeverity.Info, info.Severity));
        Assert.Contains(report.Infos, info => info.Message.Contains("Mod Menu") && info.Message.Contains("可选") && info.Message.Contains("不影响本次安装"));
        Assert.Contains(report.Infos, info => info.Message.Contains("cloth-config"));
        Assert.True(report.CanInstall);
        Assert.False(report.RequiresConfirmation);
        Assert.True(report.IsClean);
        Assert.False(report.CanAutoInstallMissingDependencies);
    }

    [Fact]
    public async Task Optional_dependency_present_in_batch_or_installed_is_not_reported()
    {
        string mods = _ws.NewMods("optional-present");
        _ws.WriteJar(mods, "modmenu-7.2.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("modmenu", "7.2.0", "Mod Menu")));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(
                projectId: "P-addon", slug: "addon", title: "Addon", versionName: "1.0.0",
                dependencies:
                [
                    ModConflictTestKit.Optional("P-modmenu", slug: "modmenu", title: "Mod Menu", versionId: "v-mm"),
                    ModConflictTestKit.Optional("P-jade", slug: "jade", title: "Jade", versionId: "v-jade"),
                ]),
            AdditionalCandidates = [ModConflictTestKit.Fabric(projectId: "P-jade", slug: "jade", title: "Jade", versionId: "v-jade", versionName: "15.0.0")],
        });

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings);
        Assert.Empty(report.Infos);
        Assert.True(report.CanInstall);
        Assert.False(report.RequiresConfirmation);
    }
}
