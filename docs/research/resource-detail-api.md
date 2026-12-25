# 资源详情与依赖星图数据层契约（MofuCore）

> 范围：Modrinth 项目详情 / 画廊 / 版本与更新日志 / 依赖星图（A–C）以及 CurseForge 目录客户端（D）。
> 命名空间：`MofuCore.Download.Modrinth`、`MofuCore.Download.CurseForge`。
> 实现位置：`MofuCore/Download/Modrinth/` 新增文件 + `MofuCore/Download/Curseforge/CurseForgeCatalog.cs`。
> 本文档是 UI 对接的唯一契约；签名以源码为准。

## 0. 通用约定

- 所有网络请求走现有 `ModrinthApiClient`（官方 `https://api.modrinth.com/v2`，失败自动回退国内镜像 `https://mod.mcimirror.top/modrinth/v2`；`ModrinthResourceSearch.SetEndpoints` 对详情/版本/星图同样生效）。
- **错误语义**：
  - 项目 404 → `GetProjectAsync` 返回 `null`（不抛异常）；`GetProjectPageAsync` 返回 `Project == null` 的页面（`IsNotFound == true`）。
  - 版本不存在（404）或版本 ID 格式非法（Modrinth 对非法 Base62 返回 400）→ `GetVersionAsync` 返回 `null`。
  - 版本列表的 404 → 返回空列表。
  - 网络失败 / 5xx / 429 / 响应解析失败 → 抛 `InvalidOperationException`（消息为中文说明；HTTP 状态在 `InnerException` 链里的 `ModrinthStatusException.StatusCode`，测试程序集可见；镜像场景下若镜像返回 404 也保留状态异常以便判定不存在）。
  - 星图构建：根项目 404/网络失败 → 抛 `InvalidOperationException`；根项目存在但依赖解析部分失败 → **不抛**，写入 `graph.Warnings`，星图照常返回。
- **缓存**：进程内 TTL 缓存（默认 5 分钟），覆盖单项目详情（含 404 负缓存）、批量项目、单个版本（含不存在负缓存）、版本列表（按项目 + 过滤条件）。`ModrinthResourceDetails.CacheDuration` 可调，`ModrinthResourceDetails.ClearCache()` 清空。星图与详情页共享同一缓存。
- **测试钩子**（`internal`，仅 `MofuCore.Tests` / `Mofumofu.Launcher.Tests` 可见）：
  - `ModrinthApiClient.SetHttpForTests(HttpClient? client)`：注入假 HTTP；`null` 恢复真实网络。
  - `ModrinthApiClient.SetEndpoints(official, mirror)` / `ResetEndpoints()`：测试时建议 `SetEndpoints("https://official.test/v2", null)` 避免镜像重试。
  - `ModrinthResourceDetails.SetClockForTests(TimeProvider? clock)`：注入假时钟验证 TTL。
  - 测试结束建议恢复：`SetHttpForTests(null); ResetEndpoints(); ClearCache(); SetClockForTests(null);`。
- **线程/并行**：`ModrinthApiClient` 的测试钩子与缓存是静态的；使用假 HTTP 的测试类请放进同一个禁止并行的 xUnit collection（`[Collection("ResourceApi")]`）。

## A. 项目详情（`ModrinthProjectDetails.cs` / `ModrinthResourceDetails.cs`）

### A.1 模型 `MofuCore.Download.Modrinth.ModrinthProjectDetails`（public sealed class）

对应 `GET /v2/project/{id|slug}` 与批量 `GET /v2/projects?ids=[...]` 的返回项。实例由下方获取方法创建并已 `Normalize()`；也可 `new ModrinthProjectDetails { ... }.Normalize()` 自建。

| 属性 | 类型 | 说明 |
|---|---|---|
| `ProjectId` | `string` | JSON `id`，如 `P7dR8mSH` |
| `Slug` | `string` | 如 `fabric-api` |
| `Title` | `string` | 项目名 |
| `Description` | `string` | 一句话简介（纯文本） |
| `Body` | `string` | 正文 Markdown |
| `ProjectType` | `string` | `mod / modpack / resourcepack / shader / datapack / plugin` |
| `IconUrl` | `string` | 图标 URL；无则空串 |
| `Downloads` | `long` | 下载数 |
| `Followers` | `long` | JSON `followers`（详情接口字段名） |
| `Follows` | `long` | `Followers` 的别名（只读） |
| `Categories` | `List<string>` | 全部非加载器分类标签（API `categories` + `additional_categories` 合并去重） |
| `AdditionalCategories` | `List<string>` | API `additional_categories` 原样 |
| `DisplayCategories` | `List<string>` | 展示用标签：加载器 + 分类的并集，按字母序（与搜索接口 `display_categories` 口径一致）；若响应自带则优先用自带值 |
| `GameVersions` | `List<string>` | 支持的游戏版本（全量） |
| `Loaders` | `List<string>` | 支持的加载器（全量） |
| `DatePublished` | `string` | ISO 时间，来自 JSON `published` |
| `DateUpdated` | `string` | ISO 时间，来自 JSON `updated` |
| `License` | `ModrinthLicenseInfo?` | `{ Id, Name, Url }` |
| `LicenseName` | `string`（只读） | 优先 `License.Name`，为空回退 `License.Id`（真实 API 中 sodium 的 name 为空） |
| `LicenseUrl` | `string`（只读） | `License.Url ?? ""` |
| `SourceUrl` / `IssuesUrl` / `WikiUrl` / `DiscordUrl` | `string` | 原始链接；缺失为空串（不会为 null） |
| `DonationUrls` | `List<ModrinthDonationLink>` | 每项 `{ Id, Platform, Url }` |
| `ClientSide` / `ServerSide` | `string` | `required / optional / unsupported / unknown`（缺省归一为 `unknown`） |
| `Gallery` | `List<ModrinthGalleryImage>` | 画廊，**已按 `Ordering` 升序稳定排序**，过滤掉无地址项 |
| `Status` | `string` | API `status`（approved/archived/…），额外提供 |

`ModrinthGalleryImage`：`Url`（缩略图）、`RawUrl`（原图）、`Featured`（bool）、`Title`、`Description`、`Created`、`Ordering`（int）；只读辅助 `BestUrl`（优先 RawUrl）、`DisplayTitle`（空标题回退「预览图」）、`DisplayDescription`。

`ModrinthDonationLink`：`Id`、`Platform`、`Url`。`ModrinthLicenseInfo`：`Id`、`Name`、`Url?`。

只读展示辅助（[JsonIgnore]，不参与反序列化）：
- `WebUrl`：`https://modrinth.com/{ProjectType}/{Slug}`
- `FeaturedGalleryImage`：第一张 `Featured` 的图，否则第一张，否则 `null`
- `CoverImageUrl`：`FeaturedGalleryImage.BestUrl`，没有画廊回退 `IconUrl`，都没有为空串
- `HasGallery`、`IsClientSupported`、`IsServerSupported`
- `ClientSideDisplay` / `ServerSideDisplay`：必需 / 可选 / 不支持 / 未知
- `DownloadsDisplay`（`1.2M 下载` 风格）、`FollowsDisplay`、`TypeDisplay`（模组/整合包/资源包/光影/数据包/插件）——与现有 `ModrinthProject`（搜索命中模型）同名同义，便于列表统一绑定。

### A.2 获取方法（`public static class ModrinthResourceDetails`）

```csharp
public static Task<ModrinthProjectDetails?> GetProjectAsync(string idOrSlug, CancellationToken cancellationToken = default);
public static Task<IReadOnlyDictionary<string, ModrinthProjectDetails>> GetProjectsAsync(IEnumerable<string> idsOrSlugs, CancellationToken cancellationToken = default);
```

- `GetProjectAsync`：`GET /project/{idOrSlug}`。`idOrSlug` 可为项目 ID 或 slug；空串抛 `ArgumentException`。404 → `null`；网络/解析 → `InvalidOperationException`。结果同时缓存到请求标识、`ProjectId`、`Slug` 键下。
- `GetProjectsAsync`：批量 `GET /projects?ids=[...]`（每批 50；已验证 Modrinth 支持 ID 与 slug 混用，缺失项目被 API 静默省略）。返回字典的键包含：请求时使用的标识符、结果的规范 `ProjectId`、`Slug`（均忽略大小写）；不存在的项目不在字典中（并做负缓存）。批量请求网络错误会抛出；星图内部会捕获并降级为警告。
- 常量：`ModrinthResourceDetails.SiteUrl`、`OfficialApiRoot`、`ProjectBatchSize = 50`；`UsedMirror`（最近一次请求是否走镜像）；`CacheDuration`（可读写 `TimeSpan`，默认 5 分钟）；`ClearCache()`。

**示例：**
```csharp
using MofuCore.Download.Modrinth;

ModrinthProjectDetails? project = await ModrinthResourceDetails.GetProjectAsync("fabric-api", ct);
if (project is null) { /* 项目不存在 */ }
else
{
    string title = project.Title;              // "Fabric API"
    string body = project.Body;                // Markdown 正文
    string icon = project.IconUrl;
    string cover = project.CoverImageUrl;      // 精选原图/画廊首图/图标
    foreach (ModrinthGalleryImage image in project.Gallery) { /* image.Url / image.RawUrl / image.Title */ }
    string license = project.LicenseName;      // "Apache License 2.0" 或 license.id 回退
    bool clientOk = project.IsClientSupported;
}
```

## B. 版本与更新日志（`ModrinthResourceDetails.cs`，复用 `ModrinthVersion`）

复用现有 `MofuCore.Download.Modrinth.ModrinthVersion`（`Id / ProjectId / Name / VersionNumber / Changelog? / GameVersions / Loaders / DatePublished / VersionType / Files / Dependencies` 及其 `DisplayName`、`VersionTypeDisplay`、`DateDisplay`、`Summary`）。获取后的版本对象已补空（列表不会为 null、`DependencyType` 归一为小写非空、`ProjectId/VersionId` 去掉空白）。

```csharp
// 版本列表：gameVersion / loader 可单独或同时给；过滤交给 Modrinth API。404 → 空列表；网络错误抛出。
public static Task<IReadOnlyList<ModrinthVersion>> GetVersionsAsync(string projectIdOrSlug, string? gameVersion = null, string? loader = null, CancellationToken cancellationToken = default);

// 多值过滤（同组内 OR，API 语义）
public static Task<IReadOnlyList<ModrinthVersion>> GetVersionsForLoadersAsync(string projectIdOrSlug, IEnumerable<string>? gameVersions, IEnumerable<string>? loaders, CancellationToken cancellationToken = default);

// 单个版本：404 或非法 ID(400) → null；网络错误抛出。
public static Task<ModrinthVersion?> GetVersionAsync(string versionId, CancellationToken cancellationToken = default);

// 纯本地选择：按 date_published 取最新（无法解析的时间视为最旧；并列时取列表中靠前者）。
// preferRelease=true：存在 release 版本时只在 release 中选，否则退回全部版本。
public static ModrinthVersion? SelectLatestVersion(IEnumerable<ModrinthVersion>? versions, bool preferRelease = false);

// 取版本列表 + 选最新匹配；没有匹配版本 → null。
public static Task<ModrinthVersion?> GetLatestVersionAsync(string projectIdOrSlug, string? gameVersion = null, string? loader = null, bool preferRelease = false, CancellationToken cancellationToken = default);

// 更新日志：versionId 非空 → 取该版本；否则取最新匹配版本。版本/项目不存在 → null；网络错误抛出。
public static Task<ModrinthVersionChangelog?> GetChangelogAsync(string projectIdOrSlug, string? versionId = null, string? gameVersion = null, string? loader = null, bool preferRelease = false, CancellationToken cancellationToken = default);
public static Task<ModrinthVersionChangelog?> GetChangelogForVersionAsync(string versionId, CancellationToken cancellationToken = default);

// 一站式详情页数据。
public static Task<ModrinthProjectPage> GetProjectPageAsync(string projectIdOrSlug, string? selectedVersionId = null, string? gameVersion = null, string? loader = null, bool preferRelease = false, CancellationToken cancellationToken = default);
```

`ModrinthVersionChangelog`（public sealed class，全部只读 init 属性）：
`VersionId`、`ProjectId`、`VersionName`（`Name` 为空回退 `VersionNumber`）、`VersionNumber`、`VersionType`（release/beta/alpha）、`VersionTypeDisplay`（正式版/测试版/内测版/空串）、`DatePublished`、`DateDisplay`（yyyy-MM-dd）、`Changelog`（Markdown；无则空串）、`HasChangelog`（bool）、`GameVersions`、`Loaders`；静态 `ModrinthVersionChangelog.FromVersion(ModrinthVersion)`。

`ModrinthProjectPage`：`Project`（`ModrinthProjectDetails?`）、`Versions`、`SelectedVersion`（`ModrinthVersion?`）、`Changelog`（`ModrinthVersionChangelog?`）、`Warnings`（`IReadOnlyList<string>`）、`IsNotFound`、`HasVersions`、`ProjectTitle`。

`GetProjectPageAsync` 行为：
1. `GetProjectAsync`：404 → 返回 `Project == null`；网络/解析错误**抛出**（不会与 404 混淆）。
2. `GetVersionsAsync(project.ProjectId, gameVersion, loader)`：失败（非取消）记入 `Warnings`，`Versions` 为空。
3. `selectedVersionId` 非空：取该版本；不存在 → 警告「指定版本 … 不存在或已删除，已回退到最新匹配版本」；不属于当前项目 → 警告并回退；网络失败 → 警告并回退。否则按 `SelectLatestVersion(versions, preferRelease)`。
4. `Changelog = SelectedVersion is null ? null : FromVersion(SelectedVersion)`。

**示例（版本切换 + 更新日志）：**
```csharp
ModrinthProjectPage page = await ModrinthResourceDetails.GetProjectPageAsync(
    "fabric-api", selectedVersionId: null, gameVersion: "1.21.1", loader: "fabric", cancellationToken: ct);
if (page.IsNotFound) { /* 项目不存在 */ }
else
{
    var project = page.Project!;                 // 详情 + 画廊
    var versions = page.Versions;                // 已按 1.21.1 + fabric 过滤
    var selected = page.SelectedVersion;         // 最新匹配（或指定版本）
    var changelog = page.Changelog;              // 选中版本的 changelog / 名称 / 日期 / 类型
    string md = changelog?.Changelog ?? "";      // Markdown 文本
    // 用户切换版本时：
    var other = await ModrinthResourceDetails.GetChangelogAsync("fabric-api", versionId: "xAFIszFy", cancellationToken: ct);
    if (other is not null) { string name = other.VersionName; string date = other.DateDisplay; string type = other.VersionTypeDisplay; }
}
```

## C. 依赖星图（`ModrinthDependencyGraph.cs` / `ModrinthDependencyGraphBuilder.cs` / `ModrinthDependencyIndex.cs`）

### C.1 入口

```csharp
namespace MofuCore.Download.Modrinth;

public static class ModrinthDependencyGraphBuilder
{
    public const int DefaultMaxDepth = 3;
    public const int DefaultMaxNodes = 80;
    public static Task<ModrinthDependencyGraph> BuildAsync(string projectId, ModrinthDependencyGraphOptions? options = null, CancellationToken cancellationToken = default);
}

public sealed class ModrinthDependencyGraphOptions
{
    public string? VersionId { get; set; }              // 指定根版本；为空/不存在/不属于根项目 → 回退最新匹配
    public string? GameVersion { get; set; }            // 目标游戏版本，如 "1.21.1"
    public string? Loader { get; set; }                 // 目标加载器，如 "fabric"（大小写不敏感）
    public IEnumerable<string>? InstalledProjectIds { get; set; } // 已安装项：项目 ID / slug / 版本 ID 均可
    public int MaxDepth { get; set; } = 3;              // 前置依赖展开边深度：0 根，1 直接前置，2、3 传递前置；深度==MaxDepth 的节点只展示不展开
    public int MaxNodes { get; set; } = 80;             // 节点上限（含根节点）；默认 80，有效范围 1..500
    public bool PreferReleaseVersions { get; set; }     // true 时选版本优先 release
    public bool IncludeIndexDependents { get; set; } = true;    // 反向索引里的依赖方进入「被依赖」
    public bool IncludeInstalledDependents { get; set; } = true; // 已安装项中依赖根项目者进入「被依赖」
    public bool RecordReverseEdges { get; set; } = true;        // 本次发现的依赖边写入反向索引
    public ModrinthDependencyIndex? ReverseIndex { get; set; }  // null → ModrinthDependencyIndex.Shared
}
```

`projectId` 接受项目 ID 或 slug（内部先 `GetProjectAsync` 规范化）。空串抛 `ArgumentException`；根项目 404/网络失败抛 `InvalidOperationException`。

**示例：**
```csharp
using MofuCore.Download.Modrinth;

// 可在应用启动时创建带持久化的反向索引（文件路径由 Launcher 决定）；也可以直接用默认内存索引。
var index = new ModrinthDependencyIndex(Path.Combine(appDataDir, "modrinth-reverse-index.json"));

ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync("fabric-api", new ModrinthDependencyGraphOptions
{
    GameVersion = "1.21.1",
    Loader = "fabric",
    InstalledProjectIds = installedProjectIds, // 目标实例已安装的 Modrinth 项目 ID / slug / 版本 ID
    MaxDepth = 3,
    MaxNodes = 80,
    ReverseIndex = index,
}, ct);

// 根节点
ModrinthGraphNode root = graph.Root; // graph.Nodes[0] 也是根

// 五种分组（固定顺序：前置 / 可选 / 不兼容 / 内嵌 / 被依赖）
foreach (ModrinthDependencyGroup group in graph.Groups)
{
    // group.Kind: Required / Optional / Incompatible / Embedded / Dependent
    // group.KindDisplay: "前置" / "可选" / "不兼容" / "内嵌" / "被依赖"
    foreach (ModrinthGraphNode node in group.Nodes) { /* node.Key, Title, IconUrl, VersionName, Depth, IsInstalled, IsResolved */ }
    foreach (ModrinthGraphEdge edge in group.Edges) { /* edge.SourceKey -> edge.TargetKey, Kind */ }
}
// 或直接：graph.Required / graph.Optional / graph.Incompatible / graph.Embedded / graph.Dependents
// 或按 Kind 查字典：graph.NodesByKind[ModrinthDependencyKind.Required]、graph.EdgesByKind[...]
```

### C.2 模型

`ModrinthDependencyKind`：`Required=0, Optional=1, Incompatible=2, Embedded=3, Dependent=4`。
`ModrinthDependencyKinds`：`GraphOrder`（固定 5 项顺序）、`ToDisplayName(kind)`、`MapDependencyType(dependencyType)`（`required`/空 → Required；`optional` → Optional；`incompatible` → Incompatible；`embedded` → Embedded；未知按 Required）、`IsKnownDependencyType`、`ToModrinthType(kind)`。

`ModrinthGraphNode`（public sealed class，全部只读 init）：
`Key`（节点唯一键：已解析项目 = `ProjectId`；仅有 version_id 且版本解析失败 = `"version:{versionId小写}"`）、`ProjectId`、`Slug`、`Title`、`Description`、`IconUrl`、`ProjectType`、`VersionId`、`VersionName`（`version.name` 优先，回退 `version_number`）、`VersionNumber`、`VersionType`、`VersionTypeDisplay`、`DatePublished`、`Depth`、`IsRoot`、`IsInstalled`、`IsResolved`（false = 占位节点，仅用于提示解析失败；仅有 version_id 且版本解析失败时 `VersionId` 保留声明的版本 ID、`ProjectId` 为空）、`Error`（失败原因或 null）、`GameVersions`、`Loaders`；`Depth` 为到根节点的最短发现跳数（按依赖边计算：根 0，直接依赖 1；前置传递链即前置深度；可选/被依赖等直接依赖也计 1；节点被多路径命中时取最小值）；只读 `DisplayTitle`（Title → ProjectId → "版本 {VersionId}" → "未知项目"）、`DisplaySubtitle`（VersionName → VersionNumber）。

`ModrinthGraphEdge`（init）：
`SourceKey`、`TargetKey`、`SourceProjectId`、`TargetProjectId`、`SourceVersionId`（声明该依赖的源版本； Dependent 边为依赖方版本）、`SourceTitle`、`TargetTitle`、`Kind`、`KindDisplay`。
方向：**依赖边** `Source(依赖方) → Target(被依赖方)`；**被依赖边(Dependent)** `Source(依赖根项目的已安装/索引项目) → Target(根节点)`。

`ModrinthDependencyGroup`：`Kind`、`KindDisplay`、`Nodes`（不含根节点）、`Edges`、`Count`。

`ModrinthDependencyGraph`：
`RootProjectId`、`RootSlug`、`RootTitle`、`RootVersionId`、`RootVersionName`、`RootKey`、`Root`（`ModrinthGraphNode`）、`Nodes`（根在首位，其后按发现顺序；被依赖节点在最后）、`Edges`、`Groups`（固定 5 组）、`NodesByKind`、`EdgesByKind`、`Warnings`（`IReadOnlyList<string>`）、`Truncated`、`MaxDepth`、`MaxNodes`、`GameVersion`、`Loader`；便捷属性 `Required / Optional / Incompatible / Embedded / Dependents`（各返回 `ModrinthDependencyGroup`）；`Group(kind)`；`FindNode(key)`。

### C.3 构建语义（与实现一一对应）

1. **根项目**：`GET /project/{projectId}`（缓存）。404 → 抛 `InvalidOperationException("未找到 Modrinth 项目：…")`。
2. **根版本**：
   - `VersionId` 非空 → `GET /version/{id}`；不存在 → 警告并回退；版本 `project_id` 与根项目不一致 → 警告并回退。
   - 否则 `GetVersionsAsync(root.ProjectId, GameVersion, Loader)` → `SelectLatestVersion(..., PreferReleaseVersions)`。版本列表读取失败或没有匹配版本 → 写入 `Warnings`，返回**只含根节点**的星图（不抛）。
3. **展开（BFS，仅沿 Required 边）**：对每个待展开节点（`Depth < MaxDepth` 且持有版本）遍历其 `version.dependencies`（保持声明顺序）：
   - 类型映射：`required`/空 → Required；`optional` → Optional；`incompatible` → Incompatible；`embedded` → Embedded；未知类型 → 警告并按 Required。
   - **仅有 version_id 的依赖**：`GET /version/{version_id}` 取回 `project_id`（并得到版本信息）。版本不存在 → 警告；若有 `project_id` 仍可继续；否则生成 `Key = "version:{id}"` 的未解析占位节点。
   - **仅有 project_id 的依赖**：非前置类型只取项目展示信息、不解析版本；**前置依赖**额外 `GetVersionsAsync(projectId, GameVersion, Loader)` 选最新兼容版本（用于继续展开与版本标签）。没有匹配版本 → 警告，节点仍会展示（`Error` 说明原因）但不展开。
   - 依赖同时带 project_id 与 version_id：以给定版本为准（不检查版本是否匹配 gameVersion/loader 过滤，尊重上游锁定版本）。
   - **批量展示信息**：对当前节点解析出的所有依赖项目 ID 调 `GET /projects?ids=[...]`（每批 50）一次取回；批量失败 → 警告，节点以 `IsResolved=false` 占位但边仍建立。
   - 创建/合并节点（按 `ProjectId` 去重）：若某项目先以 optional 等无版本节点出现、后被 required 边引用，则升级节点补上版本并照常入队展开；`Depth` 取最短值。所有类型都建边并进入对应分组；**只有 Required 且 `targetDepth < MaxDepth` 的节点会继续入队**（`targetDepth = source.Depth + 1`；`MaxDepth=3` 时展开深度 0、1、2 的节点，深度 3 的节点展示但不展开其依赖）。
   - **环保护**：节点按项目 ID 唯一，已存在节点不重复入队（`_queuedForExpansion`）；A→B→A 或依赖回根项目时只补一条指向已有节点的边，不会无限展开；自依赖边不会被记录进反向索引。
   - **节点上限**：新节点会使总数超过 `MaxNodes`（含根）时，置 `Truncated=true`，追加一次警告「节点数量达到上限 N，其后发现的依赖已截断。」，停止继续添加/展开。
   - 非前置边从一个被展开节点出发时，也参与分组：例如某个深度 1 的前置依赖的可选依赖会出现在「可选」组，`Depth = 2`。不展开的叶子节点（深度 == MaxDepth）不会贡献其子依赖边。
4. **被依赖（Dependent）**：在 Required 展开完成后追加：
   - **反向索引**：`index.GetDependents(rootProjectId)` 中的每条记录生成/合并一个依赖方节点（用记录里的项目/版本快照，不再发请求；若该依赖方已是图中节点则复用并补充），加一条 `source → root` 的 Dependent 边并进入「被依赖」组。
   - **已安装项**：对 `InstalledProjectIds` 中每个标识符（按传入顺序）：
     - 识别为项目 ID / slug / 版本 ID（先按项目查，404 再按版本查；也匹配图中已有节点的 ProjectId/Slug/VersionId）；
     - 决定检查版本：标识符本身是版本 ID → 该版本；节点已有版本 → 该版本；否则 `GetVersionsAsync(projectId, GameVersion, Loader)` 选最新兼容版本（近似：调用方只传项目 ID 时无法知道实例里装的确切版本，文档如实说明）；
     - 遍历该版本依赖：忽略 `incompatible`；`project_id` 直接比较根项目；仅有 `version_id` 时取版本再比较 `project_id`。命中 → 该已安装项目进入「被依赖」组（`IsInstalled=true`），加 Dependent 边，并把它对根项目的这条依赖记录进反向索引。
     - 无法识别 / 版本列表失败等 → 警告并跳过，不中断。
   - 所有节点（含依赖节点）命中已安装集合（ProjectId / Slug / VersionId 任一相等，忽略大小写）都会标记 `IsInstalled=true`。
   - 依赖方节点也计入 `MaxNodes`；达到上限时截断并警告。被依赖边的 `SourceKey` / `TargetKey` 均存在于 `Nodes`。
5. **反向索引写入**：本次从已解析版本观察到的 **required / optional / embedded** 边（不含 incompatible、不含自依赖、目标项目 ID 未知的占位边）在构建结束时一次性 `RecordRange`；若索引带 `FilePath` 则自动 `Save()`（失败 → 警告，不影响星图）。

### C.4 反向索引 `ModrinthDependencyIndex`（`ModrinthDependencyIndex.cs`）

**限制（如实告知）**：Modrinth 公开 API **不提供**「哪些项目依赖了我」的反向查询。因此「被依赖」分组只可能包含：
1. 本进程/持久化索引里**曾经构建过星图**时观察到的依赖边（例如先构建过 A 的星图，A 的版本声明依赖 B，则之后构建 B 的星图时 A 会出现在 B 的「被依赖」）；
2. 调用方传入的已安装项中，经上述检查确认依赖根项目者。
它**不是**全量反向索引；从未构建过星图、也未被已安装集合覆盖的项目不会出现。

```csharp
public sealed class ModrinthReverseDependency
{
    public string TargetProjectId, TargetTitle;
    public string SourceProjectId, SourceSlug, SourceTitle, SourceDescription, SourceIconUrl, SourceProjectType;
    public string SourceVersionId, SourceVersionName, SourceVersionNumber;
    public string DependencyType;   // "required" / "optional" / "embedded"
    public DateTimeOffset RecordedAtUtc;
    public ModrinthDependencyKind Kind { get; }  // 只读
}

public sealed class ModrinthDependencyIndex
{
    public static ModrinthDependencyIndex Shared { get; }       // 进程内共享、纯内存
    public ModrinthDependencyIndex(string? filePath = null);    // 传路径：构造时自动 Load；构建器随后自动 Save
    public string? FilePath { get; }
    public int MaxEdges { get; set; }                           // 默认 4000，超出丢弃最旧
    public int Count { get; }
    public IReadOnlyList<ModrinthReverseDependency> GetDependents(string projectIdOrSlug); // 按记录时间倒序、标题升序；返回副本
    public IReadOnlyList<ModrinthReverseDependency> Snapshot();
    public void Record(ModrinthReverseDependency edge);         // 仅内存
    public void RecordRange(IEnumerable<ModrinthReverseDependency> edges); // 仅内存；同 (target, source, dependencyType, sourceVersionId) 更新
    public int Load();                                          // 从 FilePath 合并加载；文件不存在/损坏返回 0，不抛
    public bool Save();                                         // 原子写（临时文件 + 替换）；纯内存/失败返回 false；不抛
    public string? LastError { get; }                           // 最近一次 Save 失败原因（成功或未调用时为 null），用于日志排查
    public void Clear();                                        // 仅清内存
}
```

- 持久化文件为 JSON 数组（`ModrinthReverseDependency[]`，`WriteIndented`）；路径由 Launcher 决定（建议放在设置/缓存目录，如 `modrinth-reverse-index.json`）。构造 `new ModrinthDependencyIndex(path)` 会读入已有边并与之后记录合并。
- 星图构建时通过 `options.ReverseIndex` 传入；不传则用 `Shared`（不落盘）。测试请传独立实例（或 `Shared.Clear()`）避免相互影响。
- 线程安全（所有读写加锁）。`Clear()` 不删除磁盘文件；需要清空持久化则 `Clear(); Save();`（或删除文件）。

### C.5 星图错误/降级清单（都会进 `Warnings`，除非注明抛出）

| 场景 | 行为 |
|---|---|
| 根项目 404 / 网络失败 / 空 projectId | 抛 `InvalidOperationException` / `ArgumentException` |
| 根版本列表读取失败或没有匹配版本 | 警告；只含根节点的星图返回 |
| 指定 `VersionId` 不存在、不属于根项目 | 警告；回退最新匹配版本 |
| 依赖同时缺 project_id 与 version_id | 警告；忽略该项 |
| 依赖未知 dependency_type | 警告；按 Required 处理 |
| 仅有 version_id 的依赖版本 404/失败 | 警告；若有 project_id 仍建节点，否则建 `version:{id}` 占位节点 |
| 依赖无法解析版本（project_id-only 前置依赖没有可用/匹配版本，或项目可能不存在） | 警告；节点照常展示（带 Error），不展开 |
| 批量项目信息请求失败 / 个别项目 404 | 警告；相关节点 `IsResolved=false`、`Error` 标注，边保留；若版本已知仍可继续展开前置依赖 |
| 节点数超过 `MaxNodes` | `Truncated=true`；警告一次；停止继续展开/添加 |
| 已安装项无法识别 / 无匹配版本 / 分析异常 | 警告；跳过该项 |
| 反向索引保存失败 | 警告；星图正常返回 |

## D. CurseForge 目录客户端（`CurseForgeCatalog.cs`）

命名空间 `MofuCore.Download.CurseForge`，`public sealed class CurseForgeCatalog`。**API Key 由调用方传入**（Launcher 侧 `LocalSettings.Current.CurseForgeApiKey`），MofuCore 不读配置、不内置 Key。请求发往 `https://api.curseforge.com/v1`（测试可注入 `httpClient` 与 `apiRoot`），请求头带 `x-api-key` 与 `Accept: application/json`。

### D.1 常量与枚举（数值已对照 CurseForge 官方 REST 文档）

`CurseForgeClassIds`：`MinecraftGameId = 432`、`Mods = 6`、`Modpacks = 4471`、`ResourcePacks = 12`、`Shaders = 6552`、`Worlds = 17`、`Customization = 4546`；
`FromProjectType("mod" | "modpack" | "resourcepack" | "shader" | "world" | "customization")`、`TryFromProjectType`、`ToProjectType(classId)`（返回与 Modrinth 一致的词汇；未知为 `"unknown"`）、`ToTypeDisplay(classId)`（模组/整合包/资源包/光影/世界/自定义/资源）。
> 说明：classId 按 CurseForge 公开分类约定集中定义（mods=6、modpacks=4471、resource packs=12、shaders=6552）。无 API Key 时 `GET /v1/mods/search` 直接返回 403，本次环境无法在线复核 Categories 列表；测试已锁定这四个常量。拿到 Key 后可用 `GET /v1/categories?gameId=432` 交叉核对。

| 枚举 | 值（与 API 数值一致） |
|---|---|
| `CurseForgeSortField` | Featured=1, Popularity=2, LastUpdated=3, Name=4, Author=5, TotalDownloads=6, Category=7, GameVersion=8, EarlyAccess=9, FeaturedReleased=10, ReleasedDate=11, Rating=12 |
| `CurseForgeModLoaderType` | Any=0, Forge=1, Cauldron=2, LiteLoader=3, Fabric=4, Quilt=5, NeoForge=6。注意：已有清单模型类 `CurseForgeModLoader`，故本枚举命名为 `CurseForgeModLoaderType` |
| `CurseForgeReleaseType` | Release=1, Beta=2, Alpha=3 |
| `CurseForgeRelationType` | EmbeddedLibrary=1, OptionalDependency=2, RequiredDependency=3, Tool=4, Incompatible=5, Include=6 |

`CurseForgeLoaders`：`TryFromName(loader, out CurseForgeModLoaderType)`、`FromName(loader)`（未知抛 `ArgumentException`）、`ToName(int)`。名称：fabric / forge / neoforge / quilt / liteloader / cauldron / any（不区分大小写）。

`CurseForgeApiException : InvalidOperationException`：`int? StatusCode`（网络/解析失败为 null）、`string? ResponseBody`（原始响应体）、`bool IsUnauthorized => StatusCode is 401 or 403`。Message 为可直接展示的中文说明。

### D.2 模型（全部 public；JSON 字段名与 CurseForge 响应一致）

`CurseForgeProject`（搜索项 / `GET /mods/{id}` 的 `data`）：
- 原始字段：`Id`(int)、`GameId`、`Name`、`Slug`、`Links`(`CurseForgeLinks{WebsiteUrl,WikiUrl,IssuesUrl,SourceUrl}`)、`Summary`、`Status`、`DownloadCount`(long)、`IsFeatured`、`PrimaryCategoryId`、`Categories`(`CurseForgeCategory{Id,GameId,Name,Slug,Url,IconUrl,ClassId?,ParentCategoryId?,DisplayIndex?}`)、`ClassId`、`Authors`(`CurseForgeAuthor{Id,Name,Url}`)、`Logo`(`CurseForgeLogo{Id,ModId,Title,Description,ThumbnailUrl,Url,Slug,BestUrl}`)、`Screenshots`（**已按 DisplayOrder 升序稳定排序**；项 `CurseForgeScreenshot{Id,ModId,Title,Description,ThumbnailUrl,Url,Slug,Created,DisplayOrder,BestUrl,DisplayTitle}`）、`MainFileId`、`LatestFiles`、`LatestFilesIndexes`、`DateCreated`、`DateModified`、`DateReleased`、`AllowModDistribution`(bool?)、`GamePopularityRank`、`IsAvailable`、`ThumbsUpCount`、`Rating`(double?)。
- **与 Modrinth 对齐的公共形状（只读别名）**：`ProjectId`（string，如 "101"）、`Title`（=Name）、`Description`（=Summary）、`IconUrl`（Logo.BestUrl，优先原图）、`Downloads`（=DownloadCount）、`ProjectType`（mod/modpack/resourcepack/shader/world/customization/unknown）、`TypeDisplay`、`WebUrl`（优先 `Links.WebsiteUrl`，否则按 classId 段拼 `https://www.curseforge.com/minecraft/{mc-mods|modpacks|texture-packs|shaders|worlds|customization}/{Slug}`）、`SourceUrl`/`IssuesUrl`/`WikiUrl`、`Gallery`（=Screenshots 有序）、`HasGallery`、`CoverImageUrl`（首张画廊 `BestUrl`，回退 `IconUrl`）、`AuthorsDisplay`（"A, B"）、`CategoriesDisplay`（"A · B"）、`DownloadsDisplay`、`DatePublished`（`DateReleased` 为空回退 `DateCreated`）、`DateUpdated`（=`DateModified`）、`GameVersions`（由 `LatestFilesIndexes[].GameVersion` 汇总；无索引时回退 `LatestFiles[].GameVersions` 并剔除 Fabric/Forge/NeoForge/Quilt 等加载器标签）、`Loaders`（`LatestFilesIndexes[].ModLoader` → fabric/forge/neoforge/quilt…，Any 不计）、`DistributionRestricted`（`AllowModDistribution == false`）、`PrimaryFile`（`MainFileId` 对应项，回退 `LatestFiles` 首项）。

`CurseForgeFile`：`Id`、`GameId`、`ModId`、`IsAvailable`、`DisplayName`、`FileName`、`ReleaseType`(int)、`FileStatus`、`Hashes`(`CurseForgeFileHash{Value,Algo}`，algo 1=SHA-1、2=MD5、3=SHA-256、4=SHA-512)、`FileDate`、`FileLength`(long)、`DownloadCount`、`FileSizeOnDisk?`、`DownloadUrl?`、`GameVersions`、`Dependencies`(`CurseForgeFileRelation{ModId,RelationType,RelationTypeName,RelationTypeDisplay}`)、`IsServerPack?`、`ServerPackFileId?`、`FileFingerprint`(long)。只读辅助：`ReleaseTypeName`（release/beta/alpha/unknown）、`ReleaseTypeDisplay`（正式版/测试版/内测版/未知）、`DateDisplay`（yyyy-MM-dd）、`SizeDisplay`、`Sha1`/`Md5`/`Sha256`/`Sha512`（小写；缺失为空串）、`DisplayTitle`（DisplayName 回退 FileName）。
`CurseForgeFileRelation.RelationTypeName`：1 embedded、2 optional、3 required、4 tool、5 incompatible、6 include、其他 unknown；`RelationTypeDisplay`：内嵌库/可选依赖/必需依赖/工具/不兼容/包含/未知。
`CurseForgeFileIndex`：`GameVersion`、`FileId`、`Filename`、`ReleaseType`、`GameVersionTypeId?`、`ModLoader`、`LoaderName`。

`CurseForgeProjectDetails`（`GetProjectDetailsAsync` 返回）：`Project`、`DescriptionHtml`（原始 HTML）、`Gallery`（=Project.Gallery 有序截图）、`Files`（第一页 50 个文件，通常最新在前）、`Warnings`；辅助 `ProjectId`、`Title`、`HasDescription`、`HasGallery`、`PrimaryFile`（Files 中匹配 MainFileId 者，回退首项）。

`CurseForgeFileChangelog`：`ModId`、`FileId`、`Html`、`HasChangelog`。
`CurseForgeDownloadResult`：`IsAvailable`、`Url?`、`File?`、`StatusCode?`、`Reason?`。
`CurseForgeSearchQuery`：`ResourceType`（默认 "mod"）、`ClassId?`（覆盖 ResourceType）、`SearchFilter?`、`GameVersion?`、`Loader?`、`ModLoaderType?`（覆盖 Loader）、`CategoryId?`、`Slug?`、`SortField`（默认 Popularity）、`Descending`（默认 true）、`Index`、`PageSize`（默认 20，clamp 1..50）。
`CurseForgeSearchResult`：`Items`(`IReadOnlyList<CurseForgeProject>`)、`Index`、`PageSize`、`ResultCount`、`TotalCount`(long)、`HasMore => (long)Index + ResultCount < TotalCount`。
`CurseForgePagination`：`Index`、`PageSize`、`ResultCount`、`TotalCount`。

### D.3 `CurseForgeCatalog` 方法

```csharp
namespace MofuCore.Download.CurseForge;

public sealed class CurseForgeCatalog
{
    public const string OfficialApiRoot = "https://api.curseforge.com/v1";
    public const int MinecraftGameId = 432;
    public const int MaxPageSize = 50;

    // apiKey 为空/空白 → ArgumentException("CurseForge API Key 未配置…")；测试可传 httpClient + apiRoot
    public CurseForgeCatalog(string apiKey, HttpClient? httpClient = null, string? apiRoot = null);
    public string ApiRoot { get; }
    public static bool IsConfigured(string? apiKey);

    // 搜索（GET /mods/search）：gameId=432 + classId + index/pageSize + sortField/sortOrder + searchFilter/gameVersion/modLoaderType/categoryId/slug
    public Task<CurseForgeSearchResult> SearchAsync(CurseForgeSearchQuery query, CancellationToken cancellationToken = default);
    public Task<CurseForgeSearchResult> SearchAsync(string searchFilter, string resourceType = "mod", string? gameVersion = null, string? loader = null,
        int pageSize = 20, int index = 0, CurseForgeSortField sortField = CurseForgeSortField.Popularity, bool descending = true, CancellationToken cancellationToken = default);

    // 项目（GET /mods/{modId}）；404 → null
    public Task<CurseForgeProject?> GetProjectAsync(int modId, CancellationToken cancellationToken = default);

    // 详情页一站式：GET /mods/{id} + GET /mods/{id}/description + GET /mods/{id}/files?pageSize=50
    // 项目 404 → null；描述或文件读取失败 → 记入 Warnings，项目照常返回
    public Task<CurseForgeProjectDetails?> GetProjectDetailsAsync(int modId, CancellationToken cancellationToken = default);

    // 文件列表（GET /mods/{modId}/files）；404 → 空列表。loader 非空时必须同时给 gameVersion
    public Task<IReadOnlyList<CurseForgeFile>> GetFilesAsync(int modId, string? gameVersion = null, string? loader = null, int pageSize = 50, int index = 0, CancellationToken cancellationToken = default);

    // 单文件（GET /mods/{modId}/files/{fileId}）；404 → null
    public Task<CurseForgeFile?> GetFileAsync(int modId, int fileId, CancellationToken cancellationToken = default);

    // 更新日志 HTML（GET /mods/{modId}/files/{fileId}/changelog）；404 → null；无日志 → Html=""
    public Task<CurseForgeFileChangelog?> GetFileChangelogAsync(int modId, int fileId, CancellationToken cancellationToken = default);

    // 下载地址（GET /mods/{modId}/files/{fileId}/download-url）：校验为允许的 HTTPS 公网地址；404/空/不安全 → null；403 → 抛 CurseForgeApiException(403)
    public Task<string?> GetDownloadUrlAsync(int modId, int fileId, CancellationToken cancellationToken = default);

    // 尽力解析下载地址：先 GET 文件元数据（自带允许的 downloadUrl 则直接用，不再请求 download-url），否则调用 download-url。
    // 403/404 不抛异常，返回 { IsAvailable=false, StatusCode, Reason, File? }；网络/5xx 仍抛 CurseForgeApiException
    public Task<CurseForgeDownloadResult> ResolveDownloadAsync(int modId, int fileId, CancellationToken cancellationToken = default);
}
```

查询参数要点：
- `ResourceType` 映射：mod→6、modpack→4471、resourcepack(s)→12、shader(s)→6552、world→17、customization→4546；未知抛 `ArgumentException`（不发请求）；`ClassId` 非空时覆盖。
- `Loader` 映射见 D.1；**CurseForge 要求 modLoaderType 与 gameVersion 搭配**：只给 `Loader` 不给 `GameVersion` 会抛 `ArgumentException`（不发请求）；`ModLoaderType` 显式提供时不再强制，`Any(0)` 不发送该参数。
- `pageSize` clamp 到 1..50；`index` 负数归零；排序默认 `Popularity` + 降序。
- 搜索请求示例查询串：`/mods/search?gameId=432&classId=6&index=0&pageSize=20&sortField=6&sortOrder=desc&searchFilter=jei&gameVersion=1.21.1&modLoaderType=4`。

**错误语义总表：**

| 场景 | 行为 |
|---|---|
| 构造时 apiKey 为空/空白 | `ArgumentException`（"CurseForge API Key 未配置…"），不发请求 |
| HTTP 401 | `CurseForgeApiException`，StatusCode=401，Message 提示 API Key 无效/过期，去「设置 → 下载」重填 |
| HTTP 403（普通接口） | `CurseForgeApiException`，StatusCode=403，IsUnauthorized=true，Message 说明 API Key 无效/缺失/无权限并提示「设置 → 下载」 |
| HTTP 403（download-url） | `CurseForgeApiException`，StatusCode=403，Message 说明「可能是 API Key 无效/无权限，或作者未允许第三方分发（allowModDistribution=false）」；用 `ResolveDownloadAsync` 则返回 IsAvailable=false + Reason |
| HTTP 429 | StatusCode=429，Message 提示请求过于频繁、稍后重试 |
| 其他非 2xx（如 500） | StatusCode=原状态码，Message 含截断（≤240 字符）响应片段，`ResponseBody` 保留原文 |
| 网络失败/超时 | `CurseForgeApiException`，StatusCode=null，Message "CurseForge API 请求失败（{用途}）：…请检查网络连接或代理后重试" |
| 响应非 JSON | `CurseForgeApiException`，InnerException 为 `JsonException`，Message 含 "响应解析失败" |
| 404 | `GetProjectAsync`/`GetFileAsync`/`GetFileChangelogAsync`/`GetDownloadUrlAsync` 返回 null；`GetProjectDetailsAsync` 返回 null；`GetFilesAsync` 返回空列表 |
| `GetProjectDetailsAsync` 描述或文件失败 | 项目仍返回；对应 `DescriptionHtml=""` / `Files=[]`，并追加 `Warnings`（"读取项目描述失败：…" / "读取文件列表失败：…"） |
| modId/fileId ≤ 0 | `ArgumentOutOfRangeException`，不发请求 |

**示例：**
```csharp
using MofuCore.Download.CurseForge;

string apiKey = LocalSettings.Current.CurseForgeApiKey;
if (!CurseForgeCatalog.IsConfigured(apiKey)) { /* 提示去设置填写 Key */ }

var cf = new CurseForgeCatalog(apiKey);
try
{
    // 搜索：模组 / 整合包 / 资源包 / 光影
    CurseForgeSearchResult mods = await cf.SearchAsync("jei", resourceType: "mod", gameVersion: "1.21.1", loader: "fabric",
        pageSize: 20, index: 0, sortField: CurseForgeSortField.TotalDownloads);
    foreach (CurseForgeProject item in mods.Items) { string title = item.Title; string icon = item.IconUrl; string url = item.WebUrl; }

    CurseForgeSearchResult packs = await cf.SearchAsync(new CurseForgeSearchQuery
    {
        ResourceType = "modpack", SearchFilter = "sky", SortField = CurseForgeSortField.Popularity, Index = 0, PageSize = 20,
    });
    CurseForgeSearchResult shaders = await cf.SearchAsync(new CurseForgeSearchQuery { ResourceType = "shader", SearchFilter = "complementary" });
    CurseForgeSearchResult resourcePacks = await cf.SearchAsync(new CurseForgeSearchQuery { ResourceType = "resourcepack", SearchFilter = "faithful" });

    // 详情页：项目 + 描述 HTML + 画廊 + 文件列表
    CurseForgeProjectDetails? details = await cf.GetProjectDetailsAsync(238222);
    if (details is not null)
    {
        string html = details.DescriptionHtml;                 // 直接绑定/渲染（注意按 HTML 处理）
        var gallery = details.Gallery;                         // 按 displayOrder 升序；每项 ThumbnailUrl / Url / Title / Description
        var files = details.Files;                             // 第一页 50 个
        CurseForgeFile? latest = details.PrimaryFile;          // 匹配 mainFileId
        // 切换版本查看更新日志
        CurseForgeFileChangelog? changelog = await cf.GetFileChangelogAsync(details.Project.Id, latest!.Id);
        string changelogHtml = changelog?.Html ?? "";
    }

    // 按游戏版本 + 加载器筛选文件；取更新日志
    IReadOnlyList<CurseForgeFile> filesFor121 = await cf.GetFilesAsync(238222, gameVersion: "1.21.1", loader: "fabric", pageSize: 20);
    CurseForgeFile? file = filesFor121.FirstOrDefault();

    // 下载地址：优雅降级写法
    CurseForgeDownloadResult download = await cf.ResolveDownloadAsync(238222, file!.Id);
    if (download.IsAvailable) { string url = download.Url!; /* 交给 FastDownloader / 下载器 */ }
    else { string reason = download.Reason ?? "无法获取下载地址"; /* 展示原因，例如作者禁止第三方分发 */ }
}
catch (CurseForgeApiException e) when (e.StatusCode == 403)
{
    // API Key 无效/无权限（或下载地址被拒绝）：提示去「设置 → 下载」检查 Key
}
catch (CurseForgeApiException e)
{
    // 网络/限流/5xx：e.Message 可直接展示
}
```

**Modrinth ↔ CurseForge 公共形状对照（UI 可用同一套卡片/详情字段）：**

| 通用概念 | `ModrinthProjectDetails` | `CurseForgeProject` |
|---|---|---|
| 项目 ID | `ProjectId`（规范 ID，如 `P7dR8mSH`；请求可用 slug） | `Id`(int) + `ProjectId`（字符串化） |
| 标题/简介 | `Title` / `Description` | `Title`(=`Name`) / `Description`(=`Summary`) |
| 图标/头图 | `IconUrl` / `CoverImageUrl` | `IconUrl` / `CoverImageUrl` |
| 画廊 | `Gallery`（`Url` 缩略图 / `RawUrl` 原图 / `BestUrl` / `Ordering`） | `Gallery`（`ThumbnailUrl` / `Url` / `BestUrl` / `DisplayOrder`） |
| 类型 | `ProjectType` + `TypeDisplay` | `ProjectType` + `TypeDisplay` |
| 下载量 | `Downloads` + `DownloadsDisplay` | `Downloads`(=`DownloadCount`) + `DownloadsDisplay` |
| 外链 | `SourceUrl`/`IssuesUrl`/`WikiUrl`/`DiscordUrl` | `SourceUrl`/`IssuesUrl`/`WikiUrl`（无 Discord） |
| 游戏版本/加载器 | `GameVersions` / `Loaders`（项目级） | `GameVersions` / `Loaders`（由 latestFilesIndexes 派生） |
| 时间 | `DatePublished` / `DateUpdated` | `DatePublished`(=`DateReleased`/`DateCreated`) / `DateUpdated`(=`DateModified`) |
| 页面地址 | `WebUrl` | `WebUrl` |
| 正文 | `Body`（Markdown） | `DescriptionHtml`（HTML，来自单独接口） |
| 标签 | `Categories` / `DisplayCategories` | `CategoriesDisplay` / `Categories` |

### D.4 已知限制（如实告知）

- **无法在线实测**：本次环境没有 CurseForge API Key（无 Key 请求返回 403 "Forbidden: API Key missing or invalid"）；D 的全部行为由假 HTTP 契约测试覆盖（18 个），未对真实 CurseForge 响应做联调。模型字段/枚举按官方 REST 文档（docs.curseforge.com/rest-api）与任务给定 classId 编写；错误文案与 403 分支按文档语义设计，真实错误响应体格式可能略有差异，但 `StatusCode` 判定不受影响。
- 未内置缓存（A–C 有 TTL 缓存）；同一页面重复调用会重复请求，调用方可自行缓存。未实现批量 `POST /v1/mods` 与 Featured/分类接口。
- `GetFilesAsync` 单页最多 50 条，翻页由调用方传 `index`；`GetProjectDetailsAsync` 只取第一页 50 个文件。
- 描述与更新日志为 CurseForge 返回的原始 HTML，MofuCore 不做清洗/消毒；UI 渲染时请按不可信 HTML 处理（或只显示文本）。
- 下载地址：作者关闭第三方分发（`allowModDistribution=false`）时 CurseForge 拒绝返回地址；`ResolveDownloadAsync` 返回 `IsAvailable=false` + 原因，不抛异常；直接调用 `GetDownloadUrlAsync` 则抛 `CurseForgeApiException(403)`。
- CurseForge 的 `GetFilesAsync` / 搜索在传 loader 时要求同时传 gameVersion（API 文档要求 modLoaderType 与 gameVersion 搭配），否则本地抛 `ArgumentException`。

## E. 测试与验证

- 测试文件（均在 `tests/MofuCore.Tests/`，`[Collection("ResourceApi")]` 禁止并行以共享静态测试钩子；全部假 HTTP，不访问真实网络）：
  - `ResourceApiTestSupport.cs`：`StubHttpHandler`、`FakeTimeProvider`、`FakeModrinthServer`（内存项目/版本，支持 /project/{id|slug}、/project/{id}/version 过滤、/version/{id}、/projects?ids=[...]）、`FakeProject`/`FakeVersion`/`FakeDependency` 记录。
  - `ResourceDetailsTests.cs`（28 个）：详情字段/画廊排序/许可证回退/公共形状、404→null 与负缓存、网络/5xx/非法 JSON 异常与状态码、镜像回退（官方不可达→镜像；镜像 404→null）、TTL 缓存与过期、批量项目（缺失省略、50 个分块）、版本列表过滤与缓存、版本 404/400→null、SelectLatestVersion（日期/preferRelease/并列/不可解析）、Git 更新日志与缺失日志、GetProjectPageAsync 正常/指定版本/缺失回退/外来版本回退/404 不发版本请求/版本列表失败降级/项目网络失败抛出。
  - `DependencyGraphTests.cs`（20 个）：类型映射与中文标签、五种分组与传递前置（深度 1/2/3，MaxDepth=3 不展开深度 3）、version_id-only（required 与 optional）、project_id-only 最新兼容版本（排除不匹配 loader/游戏版本）、可选/内嵌/不兼容不展开、边方向与 SourceVersionId、批量 /projects 请求计数与未展开项目不被请求、反向索引记录/不记录 incompatible/自依赖忽略、MaxDepth=4、环与自依赖、菱形共享节点、可选节点后被 required 升级并展开、MaxNodes 截断与完整图对比、根版本过滤/preferRelease/显式版本/缺失回退/外来回退/无匹配版本、部分失败降级（缺项目、缺版本、无匹配版本、批量失败、占位节点 key 与展示名、Warnings 内容）、根无版本/版本列表失败仅返回根、根 404/网络失败/空 ID 抛出、未知依赖类型、已安装项标记与三来源被依赖（直接 project、version_id-only、version 解析）、按版本 ID 传入已安装项、未知已安装项跳过、反向索引供给被依赖（A 构图→B 图被依赖含 A，incompatible 不记）、默认 Shared 索引、带文件索引自动保存/跨实例重载、索引去重/更新/裁剪/损坏文件容忍/LastError。
  - `CurseForgeCatalogTests.cs`（18 个）：构造缺 Key、classId/枚举/加载器映射、搜索查询串与 x-api-key、响应→公共形状（标题/图标/画廊排序/外链/作者/分类/版本/加载器/主文件）、resourceType→classId 与 ClassId 覆盖、loader 映射与缺 gameVersion 抛错、分页 HasMore/pageSize clamp、403/401/429/500/网络/非法 JSON 错误、项目解析/404/403/非法 ID、非 mod 类型 WebUrl 回退、详情组合（项目+描述 HTML+画廊+文件，主文件优先 mainFileId）、详情 404 不额外请求、描述/文件失败降级 Warnings、文件列表过滤与 release/hash/依赖映射、更新日志有/空/404、下载地址合法/403/404/不安全 URL、ResolveDownloadAsync 直链优先/download-url 回退/403 降级/404/无地址/文件 403。
- 已执行并通过（本机 .NET SDK 11.0.100，Debug，`--no-restore`）：
  - `dotnet build MofuCore/MofuCore.csproj -c Debug --no-restore` → 0 警告 0 错误。
  - 聚焦测试：`ResourceDetailsTests` 28/28 通过；`DependencyGraphTests` 20/20 通过；`CurseForgeCatalogTests` 18/18 通过（合计 66 个新增测试）。
  - 全量 MofuCore 套件：`dotnet test tests/MofuCore.Tests/MofuCore.Tests.csproj --no-restore -c Debug` → **745/745 通过**（含本次新增 66 个，另 679 个既有测试无回归），0 失败，0 跳过。
- Launcher 构建（验证传递依赖与整套解决方案可编译）：`dotnet build Mofumofu.Launcher/Mofumofu.Launcher.csproj -c Debug --no-restore` → 0 警告 0 错误。
- 真实网络冒烟（仅 Modrinth，2026-12-26，临时探针程序运行后已删除；不进入自动测试）：`GetProjectAsync("fabric-api")` 得到 P7dR8mSH / Fabric API / 307.9M 下载 / 38956 followers / Apache License 2.0 / display=[fabric,library]；不存在项目返回 null；`GetProjectAsync("sodium")` 画廊 6 张按 ordering 排序 [0,1,10,30,999,1000]、featured "Underwater Lighting Improvements"、license 回退 id；`GetVersionsAsync("fabric-api","1.21.1","fabric")` 38 个版本，最新 xAFIszFy（正式版 2026-12-04），changelog 有内容；`GetProjectPageAsync` selected=xAFIszFy、warnings=0；`BuildAsync("sodium-extra", 1.21.1, fabric)`：根 Sodium Extra、5 节点 4 边、前置=AANobbMI Sodium（latest compatible 0.8.15-fabric）、可选=Greenlight / Reese's Sodium Options / Iris Shaders、无不兼容/内嵌/被依赖、0 警告；随后用同一索引构建 Sodium 星图得到被依赖=Sodium Extra；`BuildAsync("fabric-api", InstalledProjectIds=["sodium-extra","modmenu","lithium"])` 得到被依赖=Mod Menu(installed=true)。
- 测试钩子/静态状态提醒：`ModrinthApiClient.SetHttpForTests`、`SetEndpoints`、`ModrinthResourceDetails.ClearCache/SetClockForTests/CacheDuration`、`ModrinthDependencyIndex.Shared` 都是进程级静态；新增测试统一放 `[Collection("ResourceApi")]` 串行执行。其它测试类若也要注入假 HTTP，请复用同一 collection。
