using System;
using System.Collections.Generic;
using System.Linq;
using MofuCore.Download.Modrinth;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>资源详情里的「更新日志」与「星图」是项目级的：不依赖当前选中的下载版本、加载器或目标实例。
/// 这里直接测默认 Modrinth Provider 的汇总逻辑，不访问网络。</summary>
[Collection("AgentSettings")]
public sealed class DownloadProjectLevelAggregationTests
{
    private static void InitLocalization()
    {
        Mofumofu.Launcher.Localization.Localization.Initialize();
        Mofumofu.Launcher.Localization.Localization.SetLanguage("zh-CN");
    }

    private static ResourceDetailRequest Request(string id = "root-id", string slug = "root-slug", string title = "Root Mod") =>
        new(ResourceDetailRequest.ModrinthSource, id, slug, title, "mod", "request description", string.Empty);

    private static ModrinthDependency Dep(string? projectId, string type = "required", string? versionId = null) => new()
    {
        ProjectId = projectId,
        VersionId = versionId,
        DependencyType = type,
    };

    private static ModrinthVersion Version(string id, string projectId, params ModrinthDependency[] dependencies) => new()
    {
        Id = id,
        ProjectId = projectId,
        Name = "Version " + id,
        VersionNumber = id,
        DatePublished = "2026-01-01T00:00:00Z",
        VersionType = "release",
        Dependencies = [.. dependencies],
    };

    private static ModrinthProjectDetails Project(string id, string title, string slug, string type = "mod") => new()
    {
        ProjectId = id,
        Title = title,
        Slug = slug,
        Description = title + " description",
        ProjectType = type,
        IconUrl = "https://example.invalid/" + slug + ".png",
    };

    private static ModrinthReverseDependency Dependent(string sourceId, string title, string versionId, string type = "required") => new()
    {
        TargetProjectId = "root-id",
        SourceProjectId = sourceId,
        SourceSlug = "slug-" + sourceId.ToLowerInvariant(),
        SourceTitle = title,
        SourceDescription = title + " description",
        SourceIconUrl = "https://example.invalid/" + sourceId.ToLowerInvariant() + ".png",
        SourceProjectType = "mod",
        SourceVersionId = versionId,
        SourceVersionName = "Source " + versionId,
        SourceVersionNumber = versionId,
        DependencyType = type,
        RecordedAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
    };

    // ── ① 项目级更新日志 ────────────────────────────────────────────────────

    [Fact]
    public void ToSnapshot_aggregates_all_version_changelogs_newest_first_and_skips_empty()
    {
        InitLocalization();
        ModrinthProjectDetails project = Project("P1", "Demo Mod", "demo");
        project.Body = "Body";
        project.DatePublished = "2025-01-01T00:00:00Z";
        project.DateUpdated = "2026-01-05T00:00:00Z";
        ModrinthVersion newest = new() { Id = "newest", ProjectId = "P1", Name = "Demo 1.2.0", VersionNumber = "1.2.0", DatePublished = "2026-01-05T08:00:00Z", VersionType = "release", Changelog = "## 1.2.0\n- newest note" };
        ModrinthVersion middle = new() { Id = "middle", ProjectId = "P1", Name = "Demo 1.1.0", VersionNumber = "1.1.0", DatePublished = "2026-01-03T10:00:00Z", VersionType = "beta", Changelog = "## 1.1.0\n- beta note" };
        ModrinthVersion nullLog = new() { Id = "empty-null", ProjectId = "P1", Name = "Demo 1.0.1", VersionNumber = "1.0.1", DatePublished = "2025-12-20T00:00:00Z", VersionType = "release", Changelog = null };
        ModrinthVersion whitespaceLog = new() { Id = "empty-ws", ProjectId = "P1", Name = "Demo 1.0.0", VersionNumber = "1.0.0", DatePublished = "2025-12-10T00:00:00Z", VersionType = "release", Changelog = "  \n\t " };
        ModrinthVersion oldest = new() { Id = "oldest", ProjectId = "P1", Name = "Demo 0.9.0", VersionNumber = "0.9.0", DatePublished = "2025-11-01T08:00:00Z", VersionType = "alpha", Changelog = "## 0.9.0\n- first note" };
        // 故意乱序传入：真实 API 按发布时间倒序，但汇总不应依赖调用方顺序。
        ModrinthVersion[] versions = [middle, nullLog, oldest, newest, whitespaceLog];

        ModrinthProjectPage page = new()
        {
            Project = project,
            Versions = versions,
            SelectedVersion = newest,
            Changelog = ModrinthVersionChangelog.FromVersion(newest),
        };
        ResourceInfoSnapshot snapshot = ModrinthResourceDetailProvider.ToSnapshot(Request("P1", "demo", "Demo Mod"), page);

        Assert.Equal(["newest", "middle", "oldest"], snapshot.ChangelogEntries.Select(entry => entry.VersionId).ToArray());
        Assert.Equal(["Demo 1.2.0 · 2026-01-05", "Demo 1.1.0 · 2026-01-03", "Demo 0.9.0 · 2025-11-01"], snapshot.ChangelogEntries.Select(entry => entry.Title).ToArray());
        Assert.Equal(["正式版", "测试版", "内测版"], snapshot.ChangelogEntries.Select(entry => entry.VersionType ?? string.Empty).ToArray());
        Assert.Equal(["2026-01-05", "2026-01-03", "2025-11-01"], snapshot.ChangelogEntries.Select(entry => entry.Date ?? string.Empty).ToArray());
        Assert.Equal("## 1.2.0\n- newest note", snapshot.ChangelogEntries[0].Changelog);
        Assert.Equal("## 1.1.0\n- beta note", snapshot.ChangelogEntries[1].Changelog);
        Assert.Equal("## 0.9.0\n- first note", snapshot.ChangelogEntries[2].Changelog);
        Assert.True(snapshot.HasChangelog);
        // 旧字段仍由最新版本填充，兼容只读 Changelog / ChangelogVersion 的旧调用方。
        Assert.Equal("## 1.2.0\n- newest note", snapshot.Changelog);
        Assert.Contains("Demo 1.2.0", snapshot.ChangelogVersion);
        Assert.Contains("2026-01-05", snapshot.ChangelogVersion);
        Assert.Equal("Demo Mod", snapshot.Title);
        Assert.Equal("Body", snapshot.Body);

        // 即使调用方没传页面级 Changelog，所有版本的日志仍然被汇总；旧字段则回退到 SelectedVersion。
        ModrinthProjectPage noChangelogPage = new() { Project = project, Versions = versions, SelectedVersion = middle, Changelog = null };
        ResourceInfoSnapshot fallback = ModrinthResourceDetailProvider.ToSnapshot(Request("P1", "demo", "Demo Mod"), noChangelogPage);
        Assert.Equal(3, fallback.ChangelogEntries.Count);
        Assert.Equal("## 1.1.0\n- beta note", fallback.Changelog);
        Assert.Null(fallback.ChangelogVersion);
    }

    [Fact]
    public void ToSnapshot_has_no_changelog_entries_when_no_version_provides_one()
    {
        InitLocalization();
        ModrinthProjectDetails project = Project("P1", "Demo Mod", "demo");
        ModrinthVersion bare = new() { Id = "v1", ProjectId = "P1", Name = "Demo 1.0", DatePublished = "2026-01-01T00:00:00Z", Changelog = "   " };
        ModrinthProjectPage page = new() { Project = project, Versions = [bare], SelectedVersion = bare, Changelog = null };
        ResourceInfoSnapshot snapshot = ModrinthResourceDetailProvider.ToSnapshot(Request("P1", "demo", "Demo Mod"), page);
        Assert.Empty(snapshot.ChangelogEntries);
        Assert.False(snapshot.HasChangelog);
    }

    // ── ② 项目级星图：汇总全部版本直接声明的依赖 ──────────────────────────────

    private static (ModrinthProjectDetails Root, List<ModrinthVersion> Versions, Dictionary<string, ModrinthProjectDetails> DependencyProjects, Dictionary<string, string> VersionProjects, List<ModrinthReverseDependency> Dependents) AggregationFixture()
    {
        ModrinthProjectDetails root = Project("root-id", "Root Mod", "root-slug");
        Dictionary<string, ModrinthProjectDetails> dependencies = new(StringComparer.OrdinalIgnoreCase)
        {
            ["A"] = Project("A", "Alpha Mod", "alpha"),
            ["B"] = Project("B", "Bravo Mod", "bravo"),
            ["C"] = Project("C", "Charlie Mod", "charlie"),
            ["D"] = Project("D", "Delta Mod", "delta"),
            ["E"] = Project("E", "Echo Mod", "echo"),
        };
        List<ModrinthVersion> versions =
        [
            // v1：A 必需、B 可选、C 内嵌；另有一条指向自己的自依赖应被忽略。
            Version("v1", "root-id", Dep("A", "required"), Dep("B", "optional"), Dep("C", "embedded"), Dep("root-id", "required")),
            // v2：A 变成可选、B 变成必需、D 不兼容。
            Version("v2", "root-id", Dep("A", "optional"), Dep("B", "required"), Dep("D", "incompatible")),
            // v3：A 必需（同一版本重复声明只算一次）；另有一条只写 version_id 的依赖通过反查归到 E。
            Version("v3", "root-id", Dep("A", "required"), Dep("A", "required"), Dep(null, "required", "pinned-version")),
        ];
        Dictionary<string, string> versionProjects = new(StringComparer.OrdinalIgnoreCase) { ["pinned-version"] = "E" };
        List<ModrinthReverseDependency> dependents =
        [
            // F 被两个不同版本依赖 → 2 个版本依赖。
            Dependent("F", "Foxtrot Dependent", "f-1"),
            Dependent("F", "Foxtrot Dependent", "f-2"),
            // G 一个版本；H 同一版本被重复记录（不同类型）只算一个版本依赖。
            Dependent("G", "Golf Dependent", "g-1"),
            Dependent("H", "Hotel Dependent", "h-1", "required"),
            Dependent("H", "Hotel Dependent", "h-1", "optional"),
            // A 已经在声明依赖里出现，不再重复进「被依赖」泳道；自身也忽略。
            Dependent("A", "Alpha Mod As Dependent", "a-1"),
            Dependent("root-id", "Root As Dependent", "root-1"),
        ];
        return (root, versions, dependencies, versionProjects, dependents);
    }

    [Fact]
    public void BuildProjectGraph_aggregates_declared_dependencies_across_versions_and_uses_strongest_relation()
    {
        InitLocalization();
        var fixture = AggregationFixture();
        StarMapGraph graph = ModrinthResourceDetailProvider.BuildProjectGraph(
            Request(), fixture.Root, fixture.Versions, fixture.DependencyProjects, fixture.VersionProjects, fixture.Dependents);

        Assert.False(graph.IsEmpty);
        Assert.False(graph.Truncated);
        Assert.NotNull(graph.Root);
        Assert.Equal("root-id", graph.Root!.Key);
        Assert.Equal("root-id", graph.Root.ProjectId);
        Assert.Equal("Root Mod", graph.Root.Title);
        Assert.Equal("全部 3 个版本", graph.Root.Version);
        Assert.Equal("root-slug", graph.Root.Slug);
        Assert.Equal("root-slug", graph.Root.Subtitle);
        Assert.Equal("https://example.invalid/root-slug.png", graph.Root.IconUrl);
        Assert.True(graph.Root.IsRoot);
        Assert.False(graph.Root.CanOpen);

        // 声明依赖按 必需 > 不兼容 > 可选 > 内嵌 排序（同级按版本数降序、标题升序），随后是被依赖项目。
        // 注意同一个项目在不同版本里关系不同只出现一个节点，泳道取最强关系：
        // A 在 v1 必需/v2 可选/v3 必需 → 必需，3 个版本；B 可选+必需 → 必需，2 个版本；E 仅 v3 → 必需，1 个；D 不兼容；C 内嵌。
        Assert.Equal(["A", "B", "E", "D", "C", "F", "G", "H"], graph.Nodes.Select(node => node.Key).ToArray());

        Dictionary<string, StarMapNode> byKey = graph.Nodes.ToDictionary(node => node.Key);
        Assert.Equal(StarMapLaneKind.Required, byKey["A"].Lane);
        Assert.Equal("3 个版本声明", byKey["A"].Version);
        Assert.Equal("Alpha Mod", byKey["A"].Title);
        Assert.Equal("https://example.invalid/alpha.png", byKey["A"].IconUrl);
        Assert.Equal("alpha", byKey["A"].Slug);
        Assert.Equal("mod", byKey["A"].Type);
        Assert.Equal("Alpha Mod description", byKey["A"].Description);
        Assert.True(byKey["A"].CanOpen);
        Assert.False(byKey["A"].IsRoot);

        Assert.Equal(StarMapLaneKind.Required, byKey["B"].Lane);
        Assert.Equal("2 个版本声明", byKey["B"].Version);
        Assert.Equal("Bravo Mod", byKey["B"].Title);

        Assert.Equal(StarMapLaneKind.Required, byKey["E"].Lane);
        Assert.Equal("1 个版本声明", byKey["E"].Version);
        Assert.Equal("Echo Mod", byKey["E"].Title);
        Assert.Equal("https://example.invalid/echo.png", byKey["E"].IconUrl);

        Assert.Equal(StarMapLaneKind.Incompatible, byKey["D"].Lane);
        Assert.Equal("1 个版本声明", byKey["D"].Version);
        Assert.Equal("Delta Mod", byKey["D"].Title);

        Assert.Equal(StarMapLaneKind.Embedded, byKey["C"].Lane);
        Assert.Equal("1 个版本声明", byKey["C"].Version);
        Assert.Equal("Charlie Mod", byKey["C"].Title);

        // 「被依赖」项目：Dependent 泳道，版本数是去重后的来源版本数；已在声明依赖里出现的 A 不再重复。
        Assert.Equal(StarMapLaneKind.Dependent, byKey["F"].Lane);
        Assert.Equal("2 个版本依赖", byKey["F"].Version);
        Assert.Equal("Foxtrot Dependent", byKey["F"].Title);
        Assert.Equal("slug-f", byKey["F"].Slug);
        Assert.Equal("https://example.invalid/f.png", byKey["F"].IconUrl);
        Assert.Equal("Foxtrot Dependent description", byKey["F"].Description);
        Assert.True(byKey["F"].CanOpen);

        Assert.Equal(StarMapLaneKind.Dependent, byKey["G"].Lane);
        Assert.Equal("1 个版本依赖", byKey["G"].Version);
        Assert.Equal("Golf Dependent", byKey["G"].Title);

        Assert.Equal(StarMapLaneKind.Dependent, byKey["H"].Lane);
        Assert.Equal("1 个版本依赖", byKey["H"].Version);
        Assert.Equal("Hotel Dependent", byKey["H"].Title);

        Assert.DoesNotContain(graph.Nodes, node => node.Key == "root-id" && !node.IsRoot);

        // 每条边都从项目根节点连向一个汇总出的依赖/被依赖节点，类型与节点所在泳道一致。
        Assert.Equal(graph.Nodes.Count, graph.Edges.Count);
        Assert.All(graph.Edges, edge => Assert.Equal("root-id", edge.FromKey));
        Assert.Equal(graph.Nodes.Select(node => node.Key), graph.Edges.Select(edge => edge.ToKey));
        Assert.All(graph.Edges, edge => Assert.Equal(byKey[edge.ToKey].Lane, edge.Kind));
    }

    [Fact]
    public void BuildProjectGraph_root_without_any_dependency_is_an_explicit_root_only_graph()
    {
        InitLocalization();
        ModrinthProjectDetails root = Project("root-id", "Root Mod", "root-slug");
        List<ModrinthVersion> versions = [Version("v1", "root-id"), Version("v2", "root-id")];
        StarMapGraph graph = ModrinthResourceDetailProvider.BuildProjectGraph(
            Request(), root, versions, new Dictionary<string, ModrinthProjectDetails>(), new Dictionary<string, string>(), []);

        Assert.False(graph.IsEmpty);
        Assert.NotNull(graph.Root);
        Assert.Equal("全部 2 个版本", graph.Root!.Version);
        Assert.Empty(graph.Nodes);
        Assert.Empty(graph.Edges);
        Assert.False(graph.Truncated);
    }

    [Fact]
    public void BuildProjectGraph_caps_nodes_and_marks_truncated_when_declared_and_dependents_exceed_limit()
    {
        InitLocalization();
        ModrinthProjectDetails root = Project("root-id", "Root Mod", "root-slug");

        ModrinthDependency[] ManyDeps(int count) => Enumerable.Range(0, count).Select(i => Dep($"dep-{i:000}", "required")).ToArray();
        Dictionary<string, ModrinthProjectDetails> ManyProjects(int count) =>
            Enumerable.Range(0, count).ToDictionary(i => $"dep-{i:000}", i => Project($"dep-{i:000}", $"Dependency {i:000}", $"dependency-{i:000}"));

        // 85 个声明依赖 → 只展示前 80 个，并标记截断。
        List<ModrinthVersion> manyVersions = [Version("v1", "root-id", ManyDeps(85))];
        StarMapGraph truncated = ModrinthResourceDetailProvider.BuildProjectGraph(
            Request(), root, manyVersions, ManyProjects(85), new Dictionary<string, string>(), []);
        Assert.True(truncated.Truncated);
        Assert.Equal(80, truncated.Nodes.Count);
        Assert.Equal(80, truncated.Edges.Count);
        Assert.Equal(80, truncated.Nodes.Select(node => node.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("全部 1 个版本", truncated.Root!.Version);
        Assert.All(truncated.Nodes, node => Assert.Equal(StarMapLaneKind.Required, node.Lane));
        Assert.Equal("Dependency 000", truncated.Nodes[0].Title);
        Assert.Equal("Dependency 079", truncated.Nodes[79].Title);
        Assert.All(truncated.Nodes, node => Assert.Equal("1 个版本声明", node.Version));

        // 刚好 80 个声明依赖不算截断。
        List<ModrinthVersion> exactVersions = [Version("v1", "root-id", ManyDeps(80))];
        StarMapGraph exact = ModrinthResourceDetailProvider.BuildProjectGraph(
            Request(), root, exactVersions, ManyProjects(80), new Dictionary<string, string>(), []);
        Assert.False(exact.Truncated);
        Assert.Equal(80, exact.Nodes.Count);
        Assert.Equal(80, exact.Edges.Count);

        // 79 个声明依赖 + 3 个被依赖项目 = 82 个候选：总节点数仍封顶 80，被依赖项目按版本数/标题排序后只补进 1 个。
        List<ModrinthVersion> mixedVersions = [Version("v1", "root-id", ManyDeps(79))];
        List<ModrinthReverseDependency> dependents =
        [
            Dependent("Z-1", "Zeta One", "z-1"),
            Dependent("Z-2", "Zeta Two", "z-2"),
            Dependent("Z-2", "Zeta Two", "z-3"),
            Dependent("Z-3", "Zeta Three", "z-4"),
        ];
        StarMapGraph mixed = ModrinthResourceDetailProvider.BuildProjectGraph(
            Request(), root, mixedVersions, ManyProjects(79), new Dictionary<string, string>(), dependents);
        Assert.True(mixed.Truncated);
        Assert.Equal(80, mixed.Nodes.Count);
        Assert.Equal(80, mixed.Edges.Count);
        StarMapNode extra = Assert.Single(mixed.Nodes, node => node.Lane == StarMapLaneKind.Dependent);
        Assert.Equal("Z-2", extra.Key);
        Assert.Equal("2 个版本依赖", extra.Version);
    }

    // ── ③ 反向依赖索引：查看项目星图时记录声明关系，供其它项目显示「被依赖」 ──────────

    [Fact]
    public void BuildReverseEdges_records_all_declared_relations_except_incompatible_and_self()
    {
        InitLocalization();
        var fixture = AggregationFixture();
        List<ModrinthReverseDependency> edges = ModrinthResourceDetailProvider.BuildReverseEdges(
            "root-id", fixture.Root, fixture.Versions, fixture.DependencyProjects, fixture.VersionProjects);

        // v1: A required, B optional, C embedded（自依赖忽略）
        // v2: A optional, B required（D 不兼容不记录）
        // v3: A required（重复声明只记一次）, E required（经 version_id 反查）
        Assert.Equal(7, edges.Count);
        Assert.DoesNotContain(edges, edge => edge.TargetProjectId is "D" or "root-id");
        Assert.All(edges, edge =>
        {
            Assert.Equal("root-id", edge.SourceProjectId);
            Assert.Equal("Root Mod", edge.SourceTitle);
            Assert.Equal("root-slug", edge.SourceSlug);
            Assert.Equal("Root Mod description", edge.SourceDescription);
            Assert.Equal("https://example.invalid/root-slug.png", edge.SourceIconUrl);
            Assert.Equal("mod", edge.SourceProjectType);
            Assert.NotEqual(default, edge.RecordedAtUtc);
        });

        Assert.Equal(
            ["A|optional|v2", "A|required|v1", "A|required|v3", "B|optional|v1", "B|required|v2", "C|embedded|v1", "E|required|v3"],
            edges.Select(edge => edge.TargetProjectId + "|" + edge.DependencyType + "|" + edge.SourceVersionId).OrderBy(value => value, StringComparer.Ordinal).ToArray());
        Assert.Equal("Alpha Mod", edges.First(edge => edge.TargetProjectId == "A" && edge.SourceVersionId == "v1").TargetTitle);
        Assert.Equal("Echo Mod", edges.Single(edge => edge.TargetProjectId == "E").TargetTitle);
        Assert.Equal("Version v2", edges.First(edge => edge.SourceVersionId == "v2").SourceVersionName);
        Assert.Equal("v2", edges.First(edge => edge.SourceVersionId == "v2").SourceVersionNumber);

        // 写进内存反向索引后，被依赖项目能反查到声明方。
        ModrinthDependencyIndex index = new();
        index.RecordRange(edges);
        Assert.Equal(3, index.GetDependents("A").Count);
        Assert.Empty(index.GetDependents("D"));
        ModrinthReverseDependency reverseE = Assert.Single(index.GetDependents("E"));
        Assert.Equal("Root Mod", reverseE.SourceTitle);
        Assert.Equal("required", reverseE.DependencyType);
    }
}
