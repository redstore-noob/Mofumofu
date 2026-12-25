using System.Net;
using System.Net.Http;
using MofuCore.Download.Modrinth;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// C：依赖星图构建（分组映射、version_id-only、传递展开、环、节点上限、部分失败降级）、
/// 反向索引（内存/持久化/去重/裁剪）、已安装项作为被依赖来源。
/// 全部使用假的 Modrinth 服务端（FakeModrinthServer），不访问真实网络。
/// </summary>
[Collection("ResourceApi")]
public sealed class DependencyGraphTests : IDisposable
{
    private const string OfficialRoot = "https://official.test/v2";

    private readonly StubHttpHandler _handler = new();
    private readonly HttpClient _client;

    public DependencyGraphTests()
    {
        _client = new HttpClient(_handler);
        ModrinthApiClient.SetEndpoints(OfficialRoot, null);
        ModrinthApiClient.SetHttpForTests(_client);
        ModrinthResourceDetails.ClearCache();
        ModrinthDependencyIndex.Shared.Clear();
    }

    public void Dispose()
    {
        ModrinthApiClient.SetHttpForTests(null);
        ModrinthApiClient.ResetEndpoints();
        ModrinthResourceDetails.ClearCache();
        ModrinthDependencyIndex.Shared.Clear();
        _client.Dispose();
    }

    private FakeModrinthServer UseServer(FakeModrinthServer server)
    {
        _handler.Responder = server.Respond;
        return server;
    }

    private static FakeProject P(string id, string title, string slug = "", string icon = "") =>
        new(id, slug.Length > 0 ? slug : id.ToLowerInvariant(), title, IconUrl: icon.Length > 0 ? icon : $"https://cdn.test/{id}.png");

    private static FakeVersion V(string id, string projectId, string number, string date, params FakeDependency[] deps) =>
        new(id, projectId, number, date, "release", Name: $"{projectId} {number}", Changelog: $"- {id} changelog", Dependencies: deps);

    private static FakeDependency Req(string? projectId = null, string? versionId = null) => new(projectId, versionId, "required");
    private static FakeDependency Opt(string? projectId = null, string? versionId = null) => new(projectId, versionId, "optional");
    private static FakeDependency Inc(string? projectId = null, string? versionId = null) => new(projectId, versionId, "incompatible");
    private static FakeDependency Emb(string? projectId = null, string? versionId = null) => new(projectId, versionId, "embedded");

    private static string EdgeText(ModrinthGraphEdge edge) => $"{edge.SourceKey}->{edge.TargetKey}:{edge.Kind}";

    private static ModrinthDependencyGraphOptions FabricOptions(ModrinthDependencyIndex? index = null) => new()
    {
        GameVersion = "1.21.1",
        Loader = "fabric",
        ReverseIndex = index ?? new ModrinthDependencyIndex(),
    };

    // ---------- 分组映射与传递展开 ----------

    [Fact]
    public void DependencyKinds_map_modrinth_types_and_chinese_labels()
    {
        Assert.Equal(ModrinthDependencyKind.Required, ModrinthDependencyKinds.MapDependencyType("required"));
        Assert.Equal(ModrinthDependencyKind.Required, ModrinthDependencyKinds.MapDependencyType(""));
        Assert.Equal(ModrinthDependencyKind.Required, ModrinthDependencyKinds.MapDependencyType(null));
        Assert.Equal(ModrinthDependencyKind.Required, ModrinthDependencyKinds.MapDependencyType("REQUIRED"));
        Assert.Equal(ModrinthDependencyKind.Optional, ModrinthDependencyKinds.MapDependencyType("optional"));
        Assert.Equal(ModrinthDependencyKind.Incompatible, ModrinthDependencyKinds.MapDependencyType("incompatible"));
        Assert.Equal(ModrinthDependencyKind.Embedded, ModrinthDependencyKinds.MapDependencyType("embedded"));
        Assert.Equal(ModrinthDependencyKind.Required, ModrinthDependencyKinds.MapDependencyType("something-new"));

        Assert.False(ModrinthDependencyKinds.IsKnownDependencyType("something-new"));
        Assert.True(ModrinthDependencyKinds.IsKnownDependencyType("embedded"));
        Assert.True(ModrinthDependencyKinds.IsKnownDependencyType(""));

        Assert.Equal(["前置", "可选", "不兼容", "内嵌", "被依赖"], ModrinthDependencyKinds.GraphOrder.Select(ModrinthDependencyKinds.ToDisplayName));
        Assert.Equal(["required", "optional", "incompatible", "embedded", "required"], ModrinthDependencyKinds.GraphOrder.Select(ModrinthDependencyKinds.ToModrinthType));
    }

    [Fact]
    public async Task BuildAsync_groups_all_dependency_types_and_expands_required_transitively()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("ROOT0001", "Root Mod", "root-mod", "https://cdn.test/root.png"))
            .WithProject(P("REQ00001", "Requirement One"))
            .WithProject(P("REQ00002", "Requirement Two"))
            .WithProject(P("OPT00001", "Optional One"))
            .WithProject(P("INC00001", "Incompatible One"))
            .WithProject(P("EMB00001", "Embedded One"))
            .WithProject(P("TRN00001", "Transitive One"))
            .WithProject(P("DEP00001", "Deep One"))
            .WithProject(P("FAR00001", "Too Far"))
            .WithProject(P("HID00001", "Hidden One"))
            .WithVersion(V("V_ROOT", "ROOT0001", "1.0.0", "2026-02-01T00:00:00Z",
                Req(versionId: "V_REQ1"),   // 仅有 version_id → 取版本再得 project_id
                Req("REQ00002"),            // 仅有 project_id → 取最新兼容版本
                Opt(versionId: "V_OPT1"),   // 可选 + 仅有 version_id
                Inc("INC00001"),
                Emb("EMB00001")))
            .WithVersion(V("V_REQ1", "REQ00001", "1.0.0", "2026-01-01T00:00:00Z", Req("TRN00001")))
            .WithVersion(V("V_REQ2_OLD", "REQ00002", "1.0.0", "2026-01-01T00:00:00Z"))
            .WithVersion(new FakeVersion("V_REQ2_BETA", "REQ00002", "2.0.0-beta", "2026-02-01T00:00:00Z", "beta", Name: "Requirement Two 2.0.0-beta", Dependencies: []))
            .WithVersion(new FakeVersion("V_REQ2_FORGE", "REQ00002", "9.0.0", "2026-03-01T00:00:00Z", Loaders: ["forge"], Dependencies: []))
            .WithVersion(new FakeVersion("V_REQ2_NEWMC", "REQ00002", "9.0.0-mc", "2026-04-01T00:00:00Z", GameVersions: ["1.21.4"], Dependencies: []))
            .WithVersion(V("V_TRANS1", "TRN00001", "1.0.0", "2026-01-01T00:00:00Z", Req("DEP00001")))
            .WithVersion(V("V_DEEP1", "DEP00001", "1.0.0", "2026-01-01T00:00:00Z", Req("FAR00001")))
            .WithVersion(V("V_OPT1", "OPT00001", "1.0.0", "2026-01-01T00:00:00Z", Req("HID00001")))
            .WithVersion(V("V_FAR1", "FAR00001", "1.0.0", "2026-01-01T00:00:00Z"))
            .WithVersion(V("V_HID1", "HID00001", "1.0.0", "2026-01-01T00:00:00Z"));
        UseServer(server);
        ModrinthDependencyIndex index = new();

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("root-mod", FabricOptions(index));

        // 根节点（按 slug 查询后规范化为项目 ID）
        Assert.Equal("ROOT0001", graph.RootKey);
        Assert.Equal("ROOT0001", graph.RootProjectId);
        Assert.Equal("root-mod", graph.RootSlug);
        Assert.Equal("Root Mod", graph.RootTitle);
        Assert.Equal("V_ROOT", graph.RootVersionId);
        Assert.Equal("ROOT0001 1.0.0", graph.RootVersionName);
        Assert.Same(graph.Root, graph.Nodes[0]);
        Assert.Equal("ROOT0001", graph.Root.Key);
        Assert.Equal("https://cdn.test/root.png", graph.Root.IconUrl);
        Assert.Equal("mod", graph.Root.ProjectType);
        Assert.Equal(0, graph.Root.Depth);
        Assert.True(graph.Root.IsRoot);
        Assert.False(graph.Root.IsInstalled);
        Assert.True(graph.Root.IsResolved);
        Assert.Null(graph.Root.Error);
        Assert.Equal("正式版", graph.Root.VersionTypeDisplay);

        // 节点：根 + 5 个直接依赖 + 2 个传递前置；被截断/未展开的项目不出现
        Assert.Equal(
            ["ROOT0001", "REQ00001", "REQ00002", "OPT00001", "INC00001", "EMB00001", "TRN00001", "DEP00001"],
            graph.Nodes.Select(node => node.Key));
        Assert.Equal(8, graph.Nodes.Count);

        ModrinthGraphNode req1 = graph.FindNode("REQ00001")!;
        Assert.Equal("Requirement One", req1.Title);
        Assert.Equal("V_REQ1", req1.VersionId);
        Assert.Equal("REQ00001 1.0.0", req1.VersionName);
        Assert.Equal(1, req1.Depth);
        Assert.False(req1.IsRoot);
        Assert.False(req1.IsInstalled);

        // project_id-only 前置依赖：按 gameVersion + loader 选最新兼容版本（排除 forge 与 1.21.4 的更新版本）
        ModrinthGraphNode req2 = graph.FindNode("REQ00002")!;
        Assert.Equal("V_REQ2_BETA", req2.VersionId);
        Assert.Equal("Requirement Two 2.0.0-beta", req2.VersionName);
        Assert.Equal("2.0.0-beta", req2.VersionNumber);
        Assert.Equal("beta", req2.VersionType);
        Assert.Equal("测试版", req2.VersionTypeDisplay);
        Assert.Equal(1, req2.Depth);

        // 可选 + 仅 version_id：解析出版本所属项目，但不会继续展开其依赖（HID00001 不出现）
        ModrinthGraphNode opt1 = graph.FindNode("OPT00001")!;
        Assert.Equal("Optional One", opt1.Title);
        Assert.Equal("V_OPT1", opt1.VersionId);
        Assert.Equal(1, opt1.Depth);
        Assert.Null(graph.FindNode("HID00001"));
        Assert.Null(graph.FindNode("FAR00001"));

        // 不兼容 / 内嵌：仅有 project_id，不解析版本、不展开
        ModrinthGraphNode inc1 = graph.FindNode("INC00001")!;
        Assert.Equal("Incompatible One", inc1.Title);
        Assert.Equal("", inc1.VersionId);
        Assert.True(inc1.IsResolved);
        Assert.Equal(1, inc1.Depth);
        ModrinthGraphNode emb1 = graph.FindNode("EMB00001")!;
        Assert.Equal("Embedded One", emb1.Title);
        Assert.Equal("", emb1.VersionId);
        Assert.Equal(1, emb1.Depth);

        // 传递前置：REQ1 -> TRANS1(depth 2) -> DEEP1(depth 3)；DEEP1 在 MaxDepth=3 时不展开
        ModrinthGraphNode trans1 = graph.FindNode("TRN00001")!;
        Assert.Equal("V_TRANS1", trans1.VersionId);
        Assert.Equal(2, trans1.Depth);
        ModrinthGraphNode deep1 = graph.FindNode("DEP00001")!;
        Assert.Equal("V_DEEP1", deep1.VersionId);
        Assert.Equal(3, deep1.Depth);

        // 五种分组固定顺序
        Assert.Equal(
            [ModrinthDependencyKind.Required, ModrinthDependencyKind.Optional, ModrinthDependencyKind.Incompatible, ModrinthDependencyKind.Embedded, ModrinthDependencyKind.Dependent],
            graph.Groups.Select(group => group.Kind));
        Assert.Equal(["前置", "可选", "不兼容", "内嵌", "被依赖"], graph.Groups.Select(group => group.KindDisplay));
        Assert.Equal(["REQ00001", "REQ00002", "TRN00001", "DEP00001"], graph.Required.Nodes.Select(node => node.Key));
        Assert.Equal([1, 1, 2, 3], graph.Required.Nodes.Select(node => node.Depth));
        Assert.Equal(["OPT00001"], graph.Optional.Nodes.Select(node => node.Key));
        Assert.Equal(["INC00001"], graph.Incompatible.Nodes.Select(node => node.Key));
        Assert.Equal(["EMB00001"], graph.Embedded.Nodes.Select(node => node.Key));
        Assert.Empty(graph.Dependents.Nodes);
        Assert.Same(graph.Required, graph.Group(ModrinthDependencyKind.Required));
        Assert.Equal(graph.Required.Nodes, graph.NodesByKind[ModrinthDependencyKind.Required]);

        // 边：方向为 依赖方 -> 被依赖方，根节点不进入任何依赖分组
        Assert.Equal(
            [
                "ROOT0001->REQ00001:Required",
                "ROOT0001->REQ00002:Required",
                "ROOT0001->OPT00001:Optional",
                "ROOT0001->INC00001:Incompatible",
                "ROOT0001->EMB00001:Embedded",
                "REQ00001->TRN00001:Required",
                "TRN00001->DEP00001:Required",
            ],
            graph.Edges.Select(EdgeText));
        Assert.Equal(4, graph.Required.Edges.Count);
        Assert.Single(graph.Optional.Edges);
        Assert.Single(graph.Incompatible.Edges);
        Assert.Single(graph.Embedded.Edges);
        Assert.Empty(graph.Dependents.Edges);
        ModrinthGraphEdge firstEdge = graph.Edges[0];
        Assert.Equal("ROOT0001", firstEdge.SourceProjectId);
        Assert.Equal("REQ00001", firstEdge.TargetProjectId);
        Assert.Equal("V_ROOT", firstEdge.SourceVersionId);
        Assert.Equal("前置", firstEdge.KindDisplay);
        Assert.Equal("Root Mod", firstEdge.SourceTitle);
        Assert.Equal("Requirement One", firstEdge.TargetTitle);

        Assert.Empty(graph.Warnings);
        Assert.False(graph.Truncated);
        Assert.Equal(3, graph.MaxDepth);
        Assert.Equal(80, graph.MaxNodes);
        Assert.Equal("1.21.1", graph.GameVersion);
        Assert.Equal("fabric", graph.Loader);

        // 请求：批量获取展示信息（每层/每节点一次），未展开的项目不应被请求
        Assert.Equal(3, server.CountRequests("/projects?"));
        Assert.Equal(0, server.CountRequests("FAR00001"));
        Assert.Equal(0, server.CountRequests("HID00001"));
        Assert.Equal(1, server.CountRequests("/project/ROOT0001/version"));
        Assert.Equal(1, server.CountRequests("/version/V_REQ1"));
        Assert.Equal(0, server.CountRequests("/project/REQ00001/version")); // 版本已由 version_id 指定
        Assert.Equal(1, server.CountRequests("/project/REQ00002/version"));
        Assert.Equal(1, server.CountRequests("/version/V_OPT1"));

        // 反向索引：记录 required/optional/embedded，不记录 incompatible；自依赖不记录
        Assert.Equal(["ROOT0001:required"], index.GetDependents("REQ00001").Select(entry => entry.SourceProjectId + ":" + entry.DependencyType));
        Assert.Equal(["ROOT0001:required"], index.GetDependents("REQ00002").Select(entry => entry.SourceProjectId + ":" + entry.DependencyType));
        Assert.Equal(["ROOT0001:optional"], index.GetDependents("OPT00001").Select(entry => entry.SourceProjectId + ":" + entry.DependencyType));
        Assert.Equal(["ROOT0001:embedded"], index.GetDependents("EMB00001").Select(entry => entry.SourceProjectId + ":" + entry.DependencyType));
        Assert.Empty(index.GetDependents("INC00001"));
        Assert.Equal(["REQ00001:required"], index.GetDependents("TRN00001").Select(entry => entry.SourceProjectId + ":" + entry.DependencyType));
        Assert.Equal(["TRN00001:required"], index.GetDependents("DEP00001").Select(entry => entry.SourceProjectId + ":" + entry.DependencyType));
        Assert.Empty(index.GetDependents("ROOT0001"));
        ModrinthReverseDependency reverse = Assert.Single(index.GetDependents("REQ00001"));
        Assert.Equal("Root Mod", reverse.SourceTitle);
        Assert.Equal("root-mod", reverse.SourceSlug);
        Assert.Equal("https://cdn.test/root.png", reverse.SourceIconUrl);
        Assert.Equal("V_ROOT", reverse.SourceVersionId);
        Assert.Equal("ROOT0001 1.0.0", reverse.SourceVersionName);
        Assert.Equal("Requirement One", reverse.TargetTitle);
        Assert.Equal(ModrinthDependencyKind.Required, reverse.Kind);
    }

    [Fact]
    public async Task BuildAsync_MaxDepth_controls_transitive_expansion()
    {
        string[] ids = ["CHAIN001", "CHAIN002", "CHAIN003", "CHAIN004", "CHAIN005", "CHAIN006"];
        FakeModrinthServer server = new();
        for (int position = 0; position < ids.Length; position++)
        {
            server.WithProject(P(ids[position], "Chain " + ids[position]));
            FakeVersion version = position + 1 < ids.Length
                ? V("V_" + ids[position], ids[position], "1.0.0", $"2026-01-0{position + 1}T00:00:00Z", Req(ids[position + 1]))
                : V("V_" + ids[position], ids[position], "1.0.0", $"2026-01-0{position + 1}T00:00:00Z");
            server.WithVersion(version);
        }
        UseServer(server);

        // 默认 MaxDepth=3：根(0) -> A(1) -> B(2) -> C(3)；C 深度已到上限，不再展开出 D
        ModrinthDependencyGraph defaultGraph = await ModrinthDependencyGraphBuilder.BuildAsync("CHAIN001", FabricOptions());
        Assert.Equal(3, defaultGraph.MaxDepth);
        Assert.Equal(["CHAIN001", "CHAIN002", "CHAIN003", "CHAIN004"], defaultGraph.Nodes.Select(node => node.Key));
        Assert.Equal([0, 1, 2, 3], defaultGraph.Nodes.Select(node => node.Depth));
        Assert.Equal(3, defaultGraph.Edges.Count);
        Assert.Null(defaultGraph.FindNode("CHAIN005"));
        Assert.Equal(0, server.CountRequests("CHAIN005"));

        // MaxDepth=4：展开到 D(4)，E 仍不出现
        ModrinthDependencyGraph deepGraph = await ModrinthDependencyGraphBuilder.BuildAsync("CHAIN001", new ModrinthDependencyGraphOptions
        {
            GameVersion = "1.21.1",
            Loader = "fabric",
            MaxDepth = 4,
            ReverseIndex = new ModrinthDependencyIndex(),
        });
        Assert.Equal(4, deepGraph.MaxDepth);
        Assert.Equal(["CHAIN001", "CHAIN002", "CHAIN003", "CHAIN004", "CHAIN005"], deepGraph.Nodes.Select(node => node.Key));
        Assert.Equal([0, 1, 2, 3, 4], deepGraph.Nodes.Select(node => node.Depth));
        Assert.Equal(4, deepGraph.Edges.Count);
        Assert.Equal(["CHAIN002", "CHAIN003", "CHAIN004", "CHAIN005"], deepGraph.Required.Nodes.Select(node => node.Key));
        Assert.Null(deepGraph.FindNode("CHAIN006"));
        Assert.Equal(0, server.CountRequests("CHAIN006"));
        Assert.Empty(deepGraph.Warnings);
        Assert.False(deepGraph.Truncated);
    }

    // ---------- 环 / 去重 / 升级 ----------

    [Fact]
    public async Task BuildAsync_guards_cycles_and_self_dependencies_without_infinite_expansion()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("ROOT0001", "Root"))
            .WithProject(P("AAAA0001", "A"))
            .WithProject(P("BBBB0001", "B"))
            .WithVersion(V("V_ROOT", "ROOT0001", "1.0.0", "2026-01-01T00:00:00Z", Req("AAAA0001"), Req("ROOT0001")))
            .WithVersion(V("V_A", "AAAA0001", "1.0.0", "2026-01-01T00:00:00Z", Req("BBBB0001")))
            .WithVersion(V("V_B", "BBBB0001", "1.0.0", "2026-01-01T00:00:00Z", Req("AAAA0001"), Req("ROOT0001")));
        UseServer(server);
        ModrinthDependencyIndex index = new();

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", new ModrinthDependencyGraphOptions
        {
            MaxDepth = 6,
            ReverseIndex = index,
        });

        Assert.Equal(["ROOT0001", "AAAA0001", "BBBB0001"], graph.Nodes.Select(node => node.Key));
        Assert.Equal(1, graph.FindNode("AAAA0001")!.Depth);
        Assert.Equal(2, graph.FindNode("BBBB0001")!.Depth);
        Assert.Equal(
            [
                "ROOT0001->AAAA0001:Required",
                "ROOT0001->ROOT0001:Required",
                "AAAA0001->BBBB0001:Required",
                "BBBB0001->AAAA0001:Required",
                "BBBB0001->ROOT0001:Required",
            ],
            graph.Edges.Select(EdgeText));
        // 根节点不进入任何分组（自依赖边与回指根的边仍保留在 Edges/Required.Edges 中）
        Assert.Equal(["AAAA0001", "BBBB0001"], graph.Required.Nodes.Select(node => node.Key));
        Assert.Equal(5, graph.Required.Edges.Count);
        Assert.DoesNotContain(graph.Nodes, node => !node.IsRoot && node.Key == "ROOT0001");
        Assert.Empty(graph.Warnings);
        // 每个项目只展开一次
        Assert.Equal(1, server.CountRequests("/project/AAAA0001/version"));
        Assert.Equal(1, server.CountRequests("/project/BBBB0001/version"));
        Assert.Equal(1, server.CountRequests("/project/ROOT0001/version"));
        // 反向索引：A 依赖 B、B 依赖 A、B 依赖 ROOT、ROOT 依赖 A；自依赖 ROOT->ROOT 被忽略
        Assert.Equal(["AAAA0001"], index.GetDependents("BBBB0001").Select(entry => entry.SourceProjectId));
        Assert.Equal(["BBBB0001", "ROOT0001"], index.GetDependents("AAAA0001").Select(entry => entry.SourceProjectId).OrderBy(value => value));
        Assert.Equal(["BBBB0001"], index.GetDependents("ROOT0001").Select(entry => entry.SourceProjectId));
    }

    [Fact]
    public async Task BuildAsync_shares_diamond_dependency_node_and_expands_once()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("ROOT0001", "Root"))
            .WithProject(P("LEFT0001", "Left"))
            .WithProject(P("RGHT0001", "Right"))
            .WithProject(P("SHRD0001", "Shared"))
            .WithProject(P("LEAF0001", "Leaf"))
            .WithVersion(V("V_ROOT", "ROOT0001", "1.0.0", "2026-01-01T00:00:00Z", Req("LEFT0001"), Req("RGHT0001")))
            .WithVersion(V("V_LEFT", "LEFT0001", "1.0.0", "2026-01-01T00:00:00Z", Req("SHRD0001")))
            .WithVersion(V("V_RGHT", "RGHT0001", "1.0.0", "2026-01-01T00:00:00Z", Req("SHRD0001")))
            .WithVersion(V("V_SHRD", "SHRD0001", "1.0.0", "2026-01-01T00:00:00Z", Req("LEAF0001")))
            .WithVersion(V("V_LEAF", "LEAF0001", "1.0.0", "2026-01-01T00:00:00Z"));
        UseServer(server);

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", FabricOptions());

        Assert.Equal(["ROOT0001", "LEFT0001", "RGHT0001", "SHRD0001", "LEAF0001"], graph.Nodes.Select(node => node.Key));
        Assert.Single(graph.Nodes, node => node.Key == "SHRD0001");
        Assert.Equal(2, graph.FindNode("SHRD0001")!.Depth);
        Assert.Equal(3, graph.FindNode("LEAF0001")!.Depth);
        Assert.Equal(["LEFT0001", "RGHT0001", "SHRD0001", "LEAF0001"], graph.Required.Nodes.Select(node => node.Key));
        Assert.Equal(
            [
                "ROOT0001->LEFT0001:Required",
                "ROOT0001->RGHT0001:Required",
                "LEFT0001->SHRD0001:Required",
                "RGHT0001->SHRD0001:Required",
                "SHRD0001->LEAF0001:Required",
            ],
            graph.Edges.Select(EdgeText));
        // 共享节点只解析/展开一次（后续命中缓存与已入队集合）
        Assert.Equal(1, server.CountRequests("/project/SHRD0001/version"));
        Assert.Equal(1, server.CountRequests("/project/LEAF0001/version"));
        Assert.Empty(graph.Warnings);
    }

    [Fact]
    public async Task BuildAsync_upgrades_project_only_optional_node_when_later_required_and_expands_it()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("ROOT0001", "Root"))
            .WithProject(P("AAAA0001", "A"))
            .WithProject(P("CCCC0001", "C"))
            .WithProject(P("DDDD0001", "D"))
            .WithVersion(V("V_ROOT", "ROOT0001", "1.0.0", "2026-02-01T00:00:00Z", Opt("CCCC0001"), Req("AAAA0001")))
            .WithVersion(V("V_A", "AAAA0001", "1.0.0", "2026-01-01T00:00:00Z", Req("CCCC0001")))
            .WithVersion(V("V_C", "CCCC0001", "1.0.0", "2026-01-01T00:00:00Z", Req("DDDD0001")))
            .WithVersion(V("V_D", "DDDD0001", "1.0.0", "2026-01-01T00:00:00Z"));
        UseServer(server);

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", FabricOptions());

        // 发现顺序：根 -> 可选 C（无版本） -> 前置 A -> A 的前置 C 升级补版本 -> C 展开出 D
        Assert.Equal(["ROOT0001", "CCCC0001", "AAAA0001", "DDDD0001"], graph.Nodes.Select(node => node.Key));
        ModrinthGraphNode c = graph.FindNode("CCCC0001")!;
        Assert.Equal("C", c.Title);
        Assert.Equal("V_C", c.VersionId);
        Assert.Equal("CCCC0001 1.0.0", c.VersionName);
        Assert.True(c.IsResolved);
        Assert.Null(c.Error);
        Assert.Equal(1, c.Depth); // 取最短深度（可选直达 1 跳 < 经 A 的 2 跳）
        Assert.Single(graph.Nodes, node => node.Key == "CCCC0001");
        // 同一节点同时出现在「可选」与「前置」两个分组
        Assert.Equal(["CCCC0001"], graph.Optional.Nodes.Select(node => node.Key));
        Assert.Equal(["AAAA0001", "CCCC0001", "DDDD0001"], graph.Required.Nodes.Select(node => node.Key));
        Assert.Equal(["CCCC0001"], graph.Optional.Edges.Select(edge => edge.TargetKey));
        Assert.Equal(
            [
                "ROOT0001->CCCC0001:Optional",
                "ROOT0001->AAAA0001:Required",
                "AAAA0001->CCCC0001:Required",
                "CCCC0001->DDDD0001:Required",
            ],
            graph.Edges.Select(EdgeText));
        Assert.Equal(2, graph.FindNode("DDDD0001")!.Depth);
        Assert.Empty(graph.Warnings);
        // C 的版本只解析一次（第二次 required 命中版本缓存）
        Assert.Equal(1, server.CountRequests("/project/CCCC0001/version"));
    }

    // ---------- 节点上限 ----------

    [Fact]
    public async Task BuildAsync_caps_nodes_at_MaxNodes_and_marks_truncated()
    {
        FakeModrinthServer server = new FakeModrinthServer().WithProject(P("ROOT0001", "Root"));
        List<FakeDependency> deps = [];
        for (int position = 1; position <= 10; position++)
        {
            string id = $"DEP{position:00000}";
            deps.Add(Req(id));
            server.WithProject(P(id, "Dep " + position));
            server.WithVersion(V("V_" + id, id, "1.0.0", "2026-01-01T00:00:00Z"));
        }
        server.WithVersion(V("V_ROOT", "ROOT0001", "1.0.0", "2026-01-01T00:00:00Z", [.. deps]));
        UseServer(server);
        ModrinthDependencyIndex index = new();

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", new ModrinthDependencyGraphOptions
        {
            GameVersion = "1.21.1",
            Loader = "fabric",
            MaxNodes = 4,
            ReverseIndex = index,
        });

        Assert.True(graph.Truncated);
        Assert.Equal(4, graph.MaxNodes);
        Assert.Equal(4, graph.Nodes.Count);
        Assert.Equal(["ROOT0001", "DEP00001", "DEP00002", "DEP00003"], graph.Nodes.Select(node => node.Key));
        Assert.Equal(["DEP00001", "DEP00002", "DEP00003"], graph.Required.Nodes.Select(node => node.Key));
        Assert.Equal(3, graph.Edges.Count);
        Assert.Contains(graph.Warnings, warning => warning.Contains("上限 4"));
        Assert.Equal(3, index.Count);

        // 不截断时同样数据会包含全部 10 个依赖
        ModrinthDependencyGraph full = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", new ModrinthDependencyGraphOptions
        {
            GameVersion = "1.21.1",
            Loader = "fabric",
            ReverseIndex = new ModrinthDependencyIndex(),
        });
        Assert.False(full.Truncated);
        Assert.Equal(11, full.Nodes.Count);
        Assert.Equal(10, full.Required.Nodes.Count);
    }

    // ---------- 根版本选择 ----------

    [Fact]
    public async Task BuildAsync_selects_root_version_from_filters_preferRelease_and_explicit_version()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("ROOTD001", "Demo Root", "demo"))
            .WithProject(P("BETA0001", "Beta Dep"))
            .WithProject(P("STAB0001", "Stable Dep"))
            .WithProject(P("NEWM0001", "NewMc Dep"))
            .WithProject(P("FORG0001", "Forge Dep"))
            .WithProject(P("OTHR0001", "Other Project"))
            .WithVersion(new FakeVersion("V_OLD", "ROOTD001", "0.9.0", "2025-01-01T00:00:00Z", Name: "Old build", GameVersions: ["1.21.1"], Loaders: ["fabric"]))
            .WithVersion(new FakeVersion("V_STABLE", "ROOTD001", "1.1.0", "2026-02-01T00:00:00Z", Name: "Stable build", GameVersions: ["1.21.1"], Loaders: ["fabric"], Dependencies: [Req("STAB0001")]))
            .WithVersion(new FakeVersion("V_BETA", "ROOTD001", "2.0.0-beta", "2026-04-01T00:00:00Z", "beta", Name: "Beta build", GameVersions: ["1.21.1"], Loaders: ["fabric"], Dependencies: [Req("BETA0001")]))
            .WithVersion(new FakeVersion("V_NEWMC", "ROOTD001", "3.0.0", "2026-05-01T00:00:00Z", Name: "New MC build", GameVersions: ["1.21.4"], Loaders: ["fabric"], Dependencies: [Req("NEWM0001")]))
            .WithVersion(new FakeVersion("V_FORGE", "ROOTD001", "4.0.0", "2026-06-01T00:00:00Z", Name: "Forge build", GameVersions: ["1.21.1"], Loaders: ["forge"], Dependencies: [Req("FORG0001")]))
            .WithVersion(new FakeVersion("V_FOREIGN", "OTHR0001", "9.9.9", "2026-07-01T00:00:00Z", Name: "Foreign build", GameVersions: ["1.21.1"], Loaders: ["fabric"]))
            .WithVersion(V("V_BETA0001", "BETA0001", "1.0.0", "2026-01-01T00:00:00Z"))
            .WithVersion(V("V_STAB0001", "STAB0001", "1.0.0", "2026-01-01T00:00:00Z"))
            .WithVersion(V("V_NEWM0001", "NEWM0001", "1.0.0", "2026-01-01T00:00:00Z"))
            .WithVersion(V("V_FORG0001", "FORG0001", "1.0.0", "2026-01-01T00:00:00Z"));
        UseServer(server);

        // 默认：1.21.1 + fabric 里发布日期最新 → V_BETA；不展开不匹配的 NEWMC/FORGE
        ModrinthDependencyGraph latest = await ModrinthDependencyGraphBuilder.BuildAsync("demo", FabricOptions());
        Assert.Equal("V_BETA", latest.RootVersionId);
        Assert.Equal("Beta build", latest.RootVersionName);
        Assert.Equal(["BETA0001"], latest.Required.Nodes.Select(node => node.Key));
        Assert.Empty(latest.Warnings);

        // PreferReleaseVersions：只在 release 中选 → V_STABLE
        ModrinthDependencyGraph preferRelease = await ModrinthDependencyGraphBuilder.BuildAsync("demo", new ModrinthDependencyGraphOptions
        {
            GameVersion = "1.21.1",
            Loader = "fabric",
            PreferReleaseVersions = true,
            ReverseIndex = new ModrinthDependencyIndex(),
        });
        Assert.Equal("V_STABLE", preferRelease.RootVersionId);
        Assert.Equal("Stable build", preferRelease.RootVersionName);
        Assert.Equal(["STAB0001"], preferRelease.Required.Nodes.Select(node => node.Key));

        // 显式指定版本：即使旧于 release 也尊重指定
        ModrinthDependencyGraph explicitOld = await ModrinthDependencyGraphBuilder.BuildAsync("demo", new ModrinthDependencyGraphOptions
        {
            VersionId = "V_OLD",
            GameVersion = "1.21.1",
            Loader = "fabric",
            ReverseIndex = new ModrinthDependencyIndex(),
        });
        Assert.Equal("V_OLD", explicitOld.RootVersionId);
        Assert.Equal("Old build", explicitOld.RootVersionName);
        Assert.Empty(explicitOld.Required.Nodes);
        Assert.Empty(explicitOld.Warnings);

        // 指定版本不存在 → 警告并回退最新匹配
        ModrinthDependencyGraph missing = await ModrinthDependencyGraphBuilder.BuildAsync("demo", new ModrinthDependencyGraphOptions
        {
            VersionId = "NOPE",
            GameVersion = "1.21.1",
            Loader = "fabric",
            ReverseIndex = new ModrinthDependencyIndex(),
        });
        Assert.Equal("V_BETA", missing.RootVersionId);
        Assert.Contains(missing.Warnings, warning => warning.Contains("NOPE") && warning.Contains("已回退"));

        // 指定版本属于别的项目 → 警告并回退，不把别人的版本当根版本
        ModrinthDependencyGraph foreign = await ModrinthDependencyGraphBuilder.BuildAsync("demo", new ModrinthDependencyGraphOptions
        {
            VersionId = "V_FOREIGN",
            GameVersion = "1.21.1",
            Loader = "fabric",
            ReverseIndex = new ModrinthDependencyIndex(),
        });
        Assert.Equal("V_BETA", foreign.RootVersionId);
        Assert.Contains(foreign.Warnings, warning => warning.Contains("V_FOREIGN") && warning.Contains("不属于"));

        // 无任何匹配过滤条件时：回退链也无可用版本（1.21.1 + neon 加载器不存在）
        ModrinthDependencyGraph none = await ModrinthDependencyGraphBuilder.BuildAsync("demo", new ModrinthDependencyGraphOptions
        {
            GameVersion = "1.12.2",
            Loader = "fabric",
            ReverseIndex = new ModrinthDependencyIndex(),
        });
        Assert.Single(none.Nodes);
        Assert.Equal("", none.RootVersionId);
        Assert.Contains(none.Warnings, warning => warning.Contains("没有匹配的版本"));
        Assert.All(none.Groups, group => Assert.Empty(group.Nodes));
    }

    // ---------- 部分失败降级 ----------

    [Fact]
    public async Task BuildAsync_degrades_gracefully_on_partial_failures_with_warnings()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("ROOT0001", "Root Mod"))
            .WithProject(P("GOOD0001", "Good Dep"))
            .WithProject(P("NOMTCH01", "No Match Dep"))
            .WithProject(P("FAILFETC", "Batch Failure Dep"))
            .WithVersion(V("V_ROOT", "ROOT0001", "1.0.0", "2026-02-01T00:00:00Z",
                Req("GOOD0001"),        // 正常
                Req("GHOST001"),        // 项目不存在
                Req(versionId: "NOVER001"), // 版本不存在且无 project_id
                Req("NOMTCH01")))       // 项目存在但只有 forge 版本
            .WithVersion(V("V_GOOD", "GOOD0001", "1.0.0", "2026-01-01T00:00:00Z", Req("FAILFETC"), Opt("OPTMISS")))
            .WithVersion(new FakeVersion("V_NOMATCH", "NOMTCH01", "1.0.0", "2026-01-01T00:00:00Z", Name: "Forge only", Loaders: ["forge"], Dependencies: []))
            .WithVersion(V("V_FAIL", "FAILFETC", "1.0.0", "2026-01-01T00:00:00Z"));
        server.Override = request =>
        {
            // 只让包含 FAILFETC 的批量项目请求失败（GOOD 的依赖批次），根批次不受影响
            if (request.RequestUri!.AbsolutePath == "/v2/projects" && Uri.UnescapeDataString(request.RequestUri.Query).Contains("FAILFETC", StringComparison.Ordinal))
            {
                return ResourceApiTestSupport.Empty(HttpStatusCode.InternalServerError);
            }
            return null;
        };
        UseServer(server);

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", FabricOptions());

        // 不抛异常；节点/边仍然建立
        Assert.Equal(
            ["ROOT0001", "GOOD0001", "GHOST001", "version:nover001", "NOMTCH01", "FAILFETC", "OPTMISS"],
            graph.Nodes.Select(node => node.Key));
        Assert.Equal(
            [
                "ROOT0001->GOOD0001:Required",
                "ROOT0001->GHOST001:Required",
                "ROOT0001->version:nover001:Required",
                "ROOT0001->NOMTCH01:Required",
                "GOOD0001->FAILFETC:Required",
                "GOOD0001->OPTMISS:Optional",
            ],
            graph.Edges.Select(EdgeText));
        Assert.Equal(["GOOD0001", "GHOST001", "version:nover001", "NOMTCH01", "FAILFETC"], graph.Required.Nodes.Select(node => node.Key));
        Assert.Equal(["OPTMISS"], graph.Optional.Nodes.Select(node => node.Key));

        // 正常依赖
        ModrinthGraphNode good = graph.FindNode("GOOD0001")!;
        Assert.True(good.IsResolved);
        Assert.Equal("V_GOOD", good.VersionId);
        Assert.Null(good.Error);

        // 项目不存在 + 无可用版本
        ModrinthGraphNode ghost = graph.FindNode("GHOST001")!;
        Assert.False(ghost.IsResolved);
        Assert.Equal("GHOST001", ghost.ProjectId);
        Assert.Equal("", ghost.VersionId);
        Assert.NotNull(ghost.Error);
        Assert.Contains("没有可用或匹配的版本", ghost.Error);

        // 项目存在但没有匹配过滤条件的版本：项目信息已解析，版本缺失
        ModrinthGraphNode noMatch = graph.FindNode("NOMTCH01")!;
        Assert.True(noMatch.IsResolved);
        Assert.Equal("No Match Dep", noMatch.Title);
        Assert.Equal("", noMatch.VersionId);
        Assert.NotNull(noMatch.Error);
        Assert.Contains("没有可用或匹配的版本", noMatch.Error);

        // 仅有 version_id 且版本不存在：占位节点保留声明的版本 ID 与原因
        ModrinthGraphNode placeholder = graph.FindNode("version:nover001")!;
        Assert.False(placeholder.IsResolved);
        Assert.Equal("", placeholder.ProjectId);
        Assert.Equal("NOVER001", placeholder.VersionId);
        Assert.Equal("版本 NOVER001", placeholder.DisplayTitle);
        Assert.NotNull(placeholder.Error);
        Assert.Contains("不存在或已删除", placeholder.Error);

        // 批量展示信息失败：版本已解析但项目信息缺失；仍按前置继续展开（V_FAIL 无依赖）
        ModrinthGraphNode failFetch = graph.FindNode("FAILFETC")!;
        Assert.False(failFetch.IsResolved);
        Assert.Equal("FAILFETC", failFetch.ProjectId);
        Assert.Equal("V_FAIL", failFetch.VersionId);
        Assert.NotNull(failFetch.Error);
        Assert.Contains("未找到项目信息", failFetch.Error);
        Assert.Equal(2, failFetch.Depth);

        // 可选依赖的项目信息同样缺失，但不影响其它节点
        ModrinthGraphNode optMiss = graph.FindNode("OPTMISS")!;
        Assert.False(optMiss.IsResolved);
        Assert.Equal("", optMiss.VersionId);
        Assert.Equal(2, optMiss.Depth);
        Assert.NotNull(optMiss.Error);
        Assert.Contains("未找到项目信息", optMiss.Error);

        Assert.False(graph.Truncated);
        Assert.NotEmpty(graph.Warnings);
        Assert.Contains(graph.Warnings, warning => warning.Contains("批量读取依赖项目信息失败"));
        Assert.Contains(graph.Warnings, warning => warning.Contains("NOVER001") && warning.Contains("不存在或已删除"));
        Assert.Contains(graph.Warnings, warning => warning.Contains("GHOST001") && warning.Contains("无法解析版本"));
        Assert.Contains(graph.Warnings, warning => warning.Contains("NOMTCH01") && warning.Contains("无法解析版本"));
        Assert.Contains(graph.Warnings, warning => warning.Contains("FAILFETC") && warning.Contains("项目信息未能加载"));
        Assert.Contains(graph.Warnings, warning => warning.Contains("OPTMISS") && warning.Contains("项目信息未能加载"));
    }

    [Fact]
    public async Task BuildAsync_returns_root_only_when_project_has_no_versions()
    {
        FakeModrinthServer server = UseServer(new FakeModrinthServer().WithProject(P("ROOT0001", "Root Mod")));

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", FabricOptions());

        ModrinthGraphNode root = Assert.Single(graph.Nodes);
        Assert.True(root.IsRoot);
        Assert.Equal("ROOT0001", root.Key);
        Assert.Equal("", root.VersionId);
        Assert.Equal("没有可用版本", root.Error);
        Assert.Equal("", graph.RootVersionId);
        Assert.Empty(graph.Edges);
        Assert.All(graph.Groups, group => Assert.Empty(group.Nodes));
        Assert.Contains(graph.Warnings, warning => warning.Contains("没有匹配的版本"));
        Assert.False(graph.Truncated);
        // 不应尝试解析依赖
        Assert.Equal(0, server.CountRequests("/projects?"));
        Assert.Equal(0, server.CountRequests("/version/"));
    }

    [Fact]
    public async Task BuildAsync_returns_root_only_when_version_list_fails()
    {
        FakeModrinthServer server = new FakeModrinthServer().WithProject(P("ROOT0001", "Root Mod"));
        server.Override = request => request.RequestUri!.AbsolutePath.EndsWith("/version", StringComparison.Ordinal)
            ? ResourceApiTestSupport.Empty(HttpStatusCode.InternalServerError)
            : null;
        UseServer(server);

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", FabricOptions());

        ModrinthGraphNode root = Assert.Single(graph.Nodes);
        Assert.True(root.IsRoot);
        Assert.Equal("", root.VersionId);
        Assert.Contains(graph.Warnings, warning => warning.Contains("读取项目版本列表失败"));
        Assert.Empty(graph.Edges);
    }

    [Fact]
    public async Task BuildAsync_throws_when_root_project_missing_network_fails_or_id_blank()
    {
        UseServer(new FakeModrinthServer());
        InvalidOperationException missing = await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthDependencyGraphBuilder.BuildAsync("ghost-project"));
        Assert.Contains("未找到 Modrinth 项目", missing.Message);

        ModrinthResourceDetails.ClearCache();
        _handler.Responder = _ => throw new HttpRequestException("offline");
        await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthDependencyGraphBuilder.BuildAsync("ghost-project"));

        await Assert.ThrowsAsync<ArgumentException>(() => ModrinthDependencyGraphBuilder.BuildAsync("   "));
    }

    [Fact]
    public async Task BuildAsync_warns_on_unknown_dependency_type_and_treats_it_as_required()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("ROOT0001", "Root"))
            .WithProject(P("AAAA0001", "A"))
            .WithVersion(V("V_ROOT", "ROOT0001", "1.0.0", "2026-01-01T00:00:00Z", new FakeDependency("AAAA0001", null, "mystery-type")))
            .WithVersion(V("V_A", "AAAA0001", "1.0.0", "2026-01-01T00:00:00Z"));
        UseServer(server);

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", FabricOptions());

        Assert.Equal(["AAAA0001"], graph.Required.Nodes.Select(node => node.Key));
        Assert.Equal("ROOT0001->AAAA0001:Required", EdgeText(Assert.Single(graph.Edges)));
        Assert.Contains(graph.Warnings, warning => warning.Contains("mystery-type") && warning.Contains("未知类型"));
    }

    // ---------- 已安装项 → 被依赖 ----------

    [Fact]
    public async Task BuildAsync_marks_installed_nodes_and_adds_installed_dependents()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("ROOT0001", "Root Mod", "root-mod"))
            .WithProject(P("DEP00001", "Dependency Mod"))
            .WithProject(P("INST0001", "Installed One", "installed-one"))
            .WithProject(P("INST0002", "Installed Two", "installed-two"))
            .WithProject(P("INST0003", "Installed Three", "installed-three"))
            .WithVersion(V("V_ROOT", "ROOT0001", "1.0.0", "2026-02-01T00:00:00Z", Req("DEP00001")))
            .WithVersion(V("V_DEP", "DEP00001", "1.0.0", "2026-01-01T00:00:00Z"))
            .WithVersion(V("V_INST1", "INST0001", "1.0.0", "2026-01-01T00:00:00Z", Req("ROOT0001")))
            .WithVersion(V("V_INST2", "INST0002", "1.0.0", "2026-01-01T00:00:00Z", Req("SOME0001")))
            .WithVersion(V("V_INST3", "INST0003", "1.0.0", "2026-01-01T00:00:00Z", Req(versionId: "V_ROOT")));
        UseServer(server);
        ModrinthDependencyIndex index = new();

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", new ModrinthDependencyGraphOptions
        {
            GameVersion = "1.21.1",
            Loader = "fabric",
            InstalledProjectIds = ["DEP00001", "INST0001", "installed-two", "INST0003"],
            ReverseIndex = index,
        });

        // 依赖节点命中已安装集合（按项目 ID）
        ModrinthGraphNode dep = graph.FindNode("DEP00001")!;
        Assert.True(dep.IsInstalled);
        Assert.False(graph.Root.IsInstalled);

        // 被依赖：INST0001 直接依赖根项目；INST0003 仅用 version_id 指向根版本；INST0002 不依赖根项目
        Assert.Equal(["INST0001", "INST0003"], graph.Dependents.Nodes.Select(node => node.Key));
        Assert.All(graph.Dependents.Nodes, node =>
        {
            Assert.True(node.IsInstalled);
            Assert.True(node.IsResolved);
            Assert.Equal(1, node.Depth);
            Assert.False(node.IsRoot);
        });
        ModrinthGraphNode inst1 = graph.FindNode("INST0001")!;
        Assert.Equal("Installed One", inst1.Title);
        Assert.Equal("V_INST1", inst1.VersionId);
        Assert.Equal("INST0001 1.0.0", inst1.VersionName);
        Assert.Equal("https://cdn.test/INST0001.png", inst1.IconUrl);
        ModrinthGraphNode inst3 = graph.FindNode("INST0003")!;
        Assert.Equal("V_INST3", inst3.VersionId);
        Assert.Null(graph.FindNode("INST0002"));
        Assert.Equal(["ROOT0001", "DEP00001", "INST0001", "INST0003"], graph.Nodes.Select(node => node.Key));
        Assert.Equal(["DEP00001"], graph.Required.Nodes.Select(node => node.Key));

        // 被依赖边方向：依赖根项目的已安装项目 -> 根
        Assert.Equal(
            [
                "ROOT0001->DEP00001:Required",
                "INST0001->ROOT0001:Dependent",
                "INST0003->ROOT0001:Dependent",
            ],
            graph.Edges.Select(EdgeText));
        Assert.Equal(2, graph.Dependents.Edges.Count);
        ModrinthGraphEdge edge = graph.Dependents.Edges[0];
        Assert.Equal("INST0001", edge.SourceProjectId);
        Assert.Equal("ROOT0001", edge.TargetProjectId);
        Assert.Equal("V_INST1", edge.SourceVersionId);
        Assert.Equal("Dependent", edge.Kind.ToString());
        Assert.Equal("被依赖", edge.KindDisplay);
        Assert.Equal("INST0001", edge.SourceKey);
        Assert.Equal("ROOT0001", edge.TargetKey);

        // 已安装项被实际检查：按 slug 的 installed-two 也被解析过，只是不依赖根项目
        Assert.Equal(1, server.CountRequests("/project/installed-two"));
        Assert.Equal(1, server.Requests.Count(url => url.EndsWith("/project/INST0001", StringComparison.Ordinal))); // 按 ID 查项目一次
        Assert.Equal(1, server.CountRequests("/project/INST0001/version"));
        Assert.Equal(0, server.CountRequests("/project/installed-one")); // 节点用项目 ID 查，不再用 slug

        // 反向索引新增：INST0001 -> ROOT、INST0003 -> ROOT
        IReadOnlyList<ModrinthReverseDependency> rootDependents = index.GetDependents("ROOT0001");
        Assert.Equal(["INST0001", "INST0003"], rootDependents.Select(entry => entry.SourceProjectId).OrderBy(value => value));
        Assert.All(rootDependents, entry => Assert.Equal("required", entry.DependencyType));
        Assert.Equal(["ROOT0001"], index.GetDependents("DEP00001").Select(entry => entry.SourceProjectId));
        Assert.Empty(graph.Warnings);
        Assert.False(graph.Truncated);
    }

    [Fact]
    public async Task BuildAsync_recognizes_installed_entry_given_as_version_id()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("ROOT0001", "Root Mod"))
            .WithProject(P("INST0001", "Installed One", "installed-one"))
            .WithVersion(V("V_ROOT", "ROOT0001", "1.0.0", "2026-02-01T00:00:00Z"))
            .WithVersion(V("V_INST1", "INST0001", "1.0.0", "2026-01-01T00:00:00Z", Req("ROOT0001")));
        UseServer(server);
        ModrinthDependencyIndex index = new();

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", new ModrinthDependencyGraphOptions
        {
            InstalledProjectIds = ["V_INST1"],
            ReverseIndex = index,
        });

        ModrinthGraphNode dependent = Assert.Single(graph.Dependents.Nodes);
        Assert.Equal("INST0001", dependent.Key);
        Assert.Equal("Installed One", dependent.Title);
        Assert.Equal("V_INST1", dependent.VersionId);
        Assert.True(dependent.IsInstalled);
        Assert.Equal("INST0001->ROOT0001:Dependent", EdgeText(Assert.Single(graph.Dependents.Edges)));
        Assert.Equal(["INST0001"], index.GetDependents("ROOT0001").Select(entry => entry.SourceProjectId));
    }

    [Fact]
    public async Task BuildAsync_warns_and_skips_unknown_installed_entries()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("ROOT0001", "Root Mod"))
            .WithVersion(V("V_ROOT", "ROOT0001", "1.0.0", "2026-02-01T00:00:00Z"));
        UseServer(server);

        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("ROOT0001", new ModrinthDependencyGraphOptions
        {
            InstalledProjectIds = ["NOT_A_REAL_THING"],
            ReverseIndex = new ModrinthDependencyIndex(),
        });

        Assert.Single(graph.Nodes);
        Assert.Empty(graph.Dependents.Nodes);
        Assert.Contains(graph.Warnings, warning => warning.Contains("NOT_A_REAL_THING") && warning.Contains("已跳过被依赖分析"));
        Assert.False(graph.Truncated);
    }

    // ---------- 反向索引供给被依赖 ----------

    [Fact]
    public async Task BuildAsync_supplies_dependents_from_previous_graphs_via_reverse_index()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("AAAA0001", "Mod A", "a", "https://cdn.test/a.png"))
            .WithProject(P("BBBB0002", "Mod B", "b"))
            .WithProject(P("CCCC0003", "Mod C", "c"))
            .WithProject(P("DDDD0004", "Mod Bad", "bad"))
            .WithVersion(new FakeVersion("V_A", "AAAA0001", "1.2.3", "2026-02-01T00:00:00Z", Name: "Mod A 1.2.3", Dependencies: [Req("BBBB0002"), Opt("CCCC0003"), Inc("DDDD0004")]))
            .WithVersion(V("V_B", "BBBB0002", "1.0.0", "2026-01-01T00:00:00Z"))
            .WithVersion(V("V_C", "CCCC0003", "1.0.0", "2026-01-01T00:00:00Z"))
            .WithVersion(V("V_BAD", "DDDD0004", "1.0.0", "2026-01-01T00:00:00Z"));
        UseServer(server);
        ModrinthDependencyIndex index = new();

        // 第一次构建 A 的星图：把 A -> B(required)、A -> C(optional) 记入反向索引；A -> D(incompatible) 不记
        ModrinthDependencyGraph graphA = await ModrinthDependencyGraphBuilder.BuildAsync("AAAA0001", FabricOptions(index));
        Assert.Equal(["BBBB0002", "CCCC0003", "DDDD0004"], graphA.Required.Nodes.Concat(graphA.Optional.Nodes).Concat(graphA.Incompatible.Nodes).Select(node => node.Key).OrderBy(value => value));
        Assert.Equal(["AAAA0001:required"], index.GetDependents("BBBB0002").Select(entry => entry.SourceProjectId + ":" + entry.DependencyType));
        Assert.Equal(["AAAA0001:optional"], index.GetDependents("CCCC0003").Select(entry => entry.SourceProjectId + ":" + entry.DependencyType));
        Assert.Empty(index.GetDependents("DDDD0004"));
        Assert.Empty(index.GetDependents("AAAA0001"));

        // 之后构建 B 的星图：A 来自反向索引，进入 B 的「被依赖」分组（快照信息，无需重新请求 A 的项目）
        ModrinthDependencyGraph graphB = await ModrinthDependencyGraphBuilder.BuildAsync("BBBB0002", FabricOptions(index));
        ModrinthGraphNode dependent = Assert.Single(graphB.Dependents.Nodes);
        Assert.Equal("AAAA0001", dependent.Key);
        Assert.Equal("Mod A", dependent.Title);
        Assert.Equal("a", dependent.Slug);
        Assert.Equal("https://cdn.test/a.png", dependent.IconUrl);
        Assert.Equal("V_A", dependent.VersionId);
        Assert.Equal("Mod A 1.2.3", dependent.VersionName);
        Assert.Equal("1.2.3", dependent.VersionNumber);
        Assert.Equal(1, dependent.Depth);
        Assert.True(dependent.IsResolved);
        Assert.False(dependent.IsInstalled);
        Assert.False(dependent.IsRoot);
        Assert.Equal(["BBBB0002", "AAAA0001"], graphB.Nodes.Select(node => node.Key));
        ModrinthGraphEdge edge = Assert.Single(graphB.Edges);
        Assert.Equal("AAAA0001->BBBB0002:Dependent", EdgeText(edge));
        Assert.Equal("V_A", edge.SourceVersionId);
        Assert.Equal("Mod A", edge.SourceTitle);
        Assert.Equal("Mod B", edge.TargetTitle);
        Assert.Same(dependent, graphB.Nodes[1]);
        Assert.Empty(graphB.Required.Nodes);
        Assert.Empty(graphB.Optional.Nodes);
        Assert.Empty(graphB.Warnings);

        // 也可以关闭索引依赖来源
        ModrinthDependencyGraph noIndex = await ModrinthDependencyGraphBuilder.BuildAsync("BBBB0002", new ModrinthDependencyGraphOptions
        {
            IncludeIndexDependents = false,
            ReverseIndex = index,
        });
        Assert.Empty(noIndex.Dependents.Nodes);
        Assert.Single(noIndex.Nodes);
    }

    [Fact]
    public async Task BuildAsync_uses_shared_reverse_index_by_default()
    {
        FakeModrinthServer server = new FakeModrinthServer()
            .WithProject(P("AAAA0001", "Mod A", "a"))
            .WithProject(P("BBBB0002", "Mod B", "b"))
            .WithVersion(V("V_A", "AAAA0001", "1.0.0", "2026-02-01T00:00:00Z", Req("BBBB0002")))
            .WithVersion(V("V_B", "BBBB0002", "1.0.0", "2026-01-01T00:00:00Z"));
        UseServer(server);

        ModrinthDependencyGraph graphA = await ModrinthDependencyGraphBuilder.BuildAsync("AAAA0001", new ModrinthDependencyGraphOptions { GameVersion = "1.21.1", Loader = "fabric" });
        Assert.Equal(["BBBB0002"], graphA.Required.Nodes.Select(node => node.Key));
        Assert.Equal(["AAAA0001"], ModrinthDependencyIndex.Shared.GetDependents("BBBB0002").Select(entry => entry.SourceProjectId));

        ModrinthDependencyGraph graphB = await ModrinthDependencyGraphBuilder.BuildAsync("BBBB0002", new ModrinthDependencyGraphOptions { GameVersion = "1.21.1", Loader = "fabric" });
        ModrinthGraphNode dependent = Assert.Single(graphB.Dependents.Nodes);
        Assert.Equal("AAAA0001", dependent.Key);
        Assert.Equal("Mod A", dependent.Title);
    }

    [Fact]
    public async Task BuildAsync_persists_reverse_edges_when_index_has_file_and_reloads_them()
    {
        // 测试进程的临时目录 ACL 可能受限：放在测试输出目录下的独立子目录
        string directory = Path.Combine(AppContext.BaseDirectory, "mofu-test-index-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "modrinth-reverse-index.json");
        try
        {
            FakeModrinthServer server = new FakeModrinthServer()
                .WithProject(P("AAAA0001", "Mod A", "a", "https://cdn.test/a.png"))
                .WithProject(P("BBBB0002", "Mod B", "b"))
                .WithVersion(new FakeVersion("V_A", "AAAA0001", "2.0.0", "2026-02-01T00:00:00Z", Name: "Mod A 2.0.0", Dependencies: [Req("BBBB0002")]))
                .WithVersion(V("V_B", "BBBB0002", "1.0.0", "2026-01-01T00:00:00Z"));
            UseServer(server);

            ModrinthDependencyIndex persisted = new(path);
            Assert.False(File.Exists(path));
            await ModrinthDependencyGraphBuilder.BuildAsync("AAAA0001", FabricOptions(persisted));
            Assert.True(File.Exists(path), persisted.LastError);
            Assert.Equal(1, persisted.Count);

            // 新进程/新实例从磁盘加载
            ModrinthDependencyIndex reloaded = new(path);
            Assert.Equal(1, reloaded.Count);
            ModrinthReverseDependency stored = Assert.Single(reloaded.GetDependents("BBBB0002"));
            Assert.Equal("AAAA0001", stored.SourceProjectId);
            Assert.Equal("Mod A", stored.SourceTitle);
            Assert.Equal("https://cdn.test/a.png", stored.SourceIconUrl);
            Assert.Equal("V_A", stored.SourceVersionId);
            Assert.Equal("Mod A 2.0.0", stored.SourceVersionName);
            Assert.Equal("required", stored.DependencyType);
            Assert.NotEqual(default, stored.RecordedAtUtc);

            // 用重新加载的索引构建 B：A 出现在被依赖分组
            ModrinthDependencyGraph graphB = await ModrinthDependencyGraphBuilder.BuildAsync("BBBB0002", FabricOptions(reloaded));
            ModrinthGraphNode dependent = Assert.Single(graphB.Dependents.Nodes);
            Assert.Equal("AAAA0001", dependent.Key);
            Assert.Equal("Mod A", dependent.Title);
            Assert.Equal("V_A", dependent.VersionId);
        }
        finally
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void DependencyIndex_records_dedupes_trims_and_persists()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "mofu-test-index-unit-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "index.json");
        try
        {
            ModrinthDependencyIndex pureMemory = new();
            Assert.False(pureMemory.Save()); // 纯内存索引不落盘
            Assert.Equal(0, pureMemory.Count);
            ModrinthDependencyIndex memory = new(path); // 带文件路径：Save 落盘
            Assert.False(File.Exists(path));

            DateTimeOffset recorded = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
            memory.RecordRange([
                new ModrinthReverseDependency { TargetProjectId = "TARGET01", TargetTitle = "Target", SourceProjectId = "SRC00001", SourceTitle = "Source A", SourceSlug = "source-a", SourceIconUrl = "https://cdn.test/a.png", SourceVersionId = "VS1", SourceVersionName = "v1", DependencyType = "required", RecordedAtUtc = recorded },
                new ModrinthReverseDependency { TargetProjectId = "TARGET01", SourceProjectId = "SRC00001", SourceTitle = "Source A", SourceSlug = "source-a", SourceVersionId = "VS1", DependencyType = "optional" },
                new ModrinthReverseDependency { TargetProjectId = "TARGET02", SourceProjectId = "SRC00001", SourceVersionId = "VS1", DependencyType = "incompatible" }, // 不记录
                new ModrinthReverseDependency { TargetProjectId = "SRC00001", SourceProjectId = "SRC00001", SourceVersionId = "VS1", DependencyType = "required" }, // 自依赖忽略
                new ModrinthReverseDependency { TargetProjectId = "", SourceProjectId = "SRC00002", DependencyType = "required" }, // 空目标忽略
            ]);
            Assert.Equal(2, memory.Count);
            Assert.Equal(["SRC00001:optional", "SRC00001:required"], memory.GetDependents("TARGET01").Select(entry => entry.SourceProjectId + ":" + entry.DependencyType).OrderBy(value => value));
            Assert.Equal(["TARGET01"], memory.Snapshot().Select(entry => entry.TargetProjectId).Distinct().ToArray());
            Assert.Equal(recorded, memory.GetDependents("TARGET01").Single(entry => entry.DependencyType == "required").RecordedAtUtc);
            Assert.Empty(memory.GetDependents("SRC00001"));
            Assert.Empty(memory.GetDependents(""));
            Assert.Empty(memory.GetDependents("UNKNOWN1"));

            // 同 (target, source, type, sourceVersionId) 更新而非重复；不改动其它边
            memory.Record(new ModrinthReverseDependency { TargetProjectId = "TARGET01", TargetTitle = "Target", SourceProjectId = "SRC00001", SourceTitle = "Source A Renamed", SourceVersionId = "VS1", DependencyType = "required", RecordedAtUtc = recorded });
            Assert.Equal(2, memory.Count);
            Assert.Equal("Source A Renamed", memory.GetDependents("TARGET01").Single(entry => entry.DependencyType == "required").SourceTitle);

            // 不同源版本视为不同边
            memory.Record(new ModrinthReverseDependency { TargetProjectId = "TARGET01", SourceProjectId = "SRC00001", SourceTitle = "Source A", SourceVersionId = "VS2", DependencyType = "required" });
            Assert.Equal(3, memory.Count);

            // 持久化往返
            Assert.True(memory.Save(), memory.LastError);
            Assert.True(File.Exists(path));
            ModrinthDependencyIndex reloaded = new(path);
            Assert.Equal(3, reloaded.Count);
            ModrinthReverseDependency restored = reloaded.GetDependents("TARGET01").Single(entry => entry.SourceVersionId == "VS1" && entry.DependencyType == "required");
            Assert.Equal("SRC00001", restored.SourceProjectId);
            Assert.Equal("Source A Renamed", restored.SourceTitle);
            Assert.Equal("source-a", restored.SourceSlug);
            Assert.Equal("https://cdn.test/a.png", restored.SourceIconUrl);
            Assert.Equal(recorded, restored.RecordedAtUtc);
            Assert.Equal(ModrinthDependencyKind.Optional, reloaded.GetDependents("TARGET01").Single(entry => entry.DependencyType == "optional").Kind);

            // 裁剪：MaxEdges 限制保留数量（丢弃最旧）
            ModrinthDependencyIndex bounded = new() { MaxEdges = 2 };
            bounded.RecordRange([
                new ModrinthReverseDependency { TargetProjectId = "T1", SourceProjectId = "S1", SourceVersionId = "V1", DependencyType = "required", RecordedAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) },
                new ModrinthReverseDependency { TargetProjectId = "T2", SourceProjectId = "S2", SourceVersionId = "V2", DependencyType = "required", RecordedAtUtc = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero) },
                new ModrinthReverseDependency { TargetProjectId = "T3", SourceProjectId = "S3", SourceVersionId = "V3", DependencyType = "required", RecordedAtUtc = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero) },
            ]);
            Assert.Equal(2, bounded.Count);
            Assert.Empty(bounded.GetDependents("T1"));
            Assert.Single(bounded.GetDependents("T2"));
            Assert.Single(bounded.GetDependents("T3"));

            // 损坏文件不抛异常
            string corrupt = Path.Combine(directory, "corrupt.json");
            Directory.CreateDirectory(directory);
            File.WriteAllText(corrupt, "{ not valid json");
            ModrinthDependencyIndex broken = new(corrupt);
            Assert.Equal(0, broken.Count);
            Assert.Empty(broken.GetDependents("TARGET01"));

            // Clear 只清内存
            memory.Clear();
            Assert.Equal(0, memory.Count);
            Assert.True(File.Exists(path));
        }
        finally
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
            catch (IOException)
            {
            }
        }
    }
}

