# Axolotl Launcher 资源下载中心研究报告（对标 Mofumofu DownloadView）

> 研究时间：2026-12-26 · 研究对象：[Axolotl-Launcher/Axolotl](https://github.com/Axolotl-Launcher/Axolotl) 提交 `fe618c5da0f0dd1114adbe5ab8d7f4327fbe6093`（2026-12-19，`fix(release): correct rebuild checkout pin`）
> 研究方法：`git clone --depth 1 --filter=blob:none --sparse` 到工作区外临时目录 `C:/Users/22907/AppData/Local/Temp/axolotl-ref`，sparse-checkout 前端 browse/project/download 相关目录与 Rust `resources` / `curseforge` / `content-management` 模块后逐文件阅读；**临时克隆已按要求删除**，下文所有 Axolotl 路径均为仓库内相对路径，可在 GitHub 对应提交复核。
> 许可证提示：被阅读的 Axolotl 源文件头部 SPDX 为 `GPL-3.0-only`，其中 browse-tab / project 组件同时标注 `Rinth, Inc. and Modrinth contributors`（即 Axolotl 的浏览/详情 UI 源自 Modrinth 网页端设计并二次改造）。**本报告只提炼行为、数据流与布局思路，建议 Mofumofu 以 C#/Avalonia 净室重写，不直接搬运 GPL 代码**；若确需复用片段请先做许可证评估。
> 说明：标注「推断」的条目为根据命名/调用关系判断、未逐行验证；其余均有源码出处。Mofumofu 侧为本次只读调查（未改动任何 Mofumofu 代码，仅新增本文件）。

---

## 0. 结论速览（TL;DR）

Axolotl 的下载中心不是一个「搜索框 + 列表」，而是一套完整的 **Browse（列表）→ Project（详情）→ Install Plan（依赖解析/预览）→ Job（安装队列）→ Downloads（任务中心）** 闭环，并且把 Modrinth 与 CurseForge 统一成同一套资源模型（`provider` + `SourceId`）。对 Mofumofu 最有价值的不是视觉，而是以下 7 点：

1. **搜索/筛选状态机**：200ms 防抖 + `AbortController` + 版本号丢弃过期响应 + 任意筛选变化重置回第 1 页 + 保留上次总数 + URL 同步（`use-browse-search.ts`）。Mofumofu 目前只有「搜索框 + 游戏版本 + 加载器 + 排序」，没有分类/环境/许可证/已安装过滤等 facet。
2. **资源详情页是「页头 + 4 个 Tab + 右侧信息栏」**：Description / Versions / Changelog / Gallery；Changelog 是按版本的时间线（懒加载每个 release 的 changelog body，可 Load more）；Gallery 是 `aspect-video` 网格 + 灯箱（前后切换、缩放、标题/描述字幕、翻译）。Mofumofu 详情页目前**完全没有** gallery、changelog、项目正文、右侧元数据。
3. **版本页带独立筛选器**：频道（release/beta/alpha）、游戏版本、加载器/平台，标签本身可点击反选为筛选条件；每行有安装/切换/已安装状态；有响应式表格 + 卡片两种呈现。Mofumofu 详情页只有游戏版本列表和 4 个加载器复选框，版本条目没有 changelog、没有逐版本安装/已安装标记。
4. **安装前先「解析计划 + 预览」**：`install-logic.ts` 用「当前筛选 + 目标实例」推导版本约束；Rust `content-management` 做传递依赖解析（`MAX_DEPENDENCY_DEPTH=32`）、Quilt 替换 Fabric API、Iris→Sodium 缺失依赖修正、频道优先 release>beta>alpha；安装前 `ContentInstallPreviewModal` 分组展示 必需依赖 / 可选依赖 / 已安装 / 已包含 / 版本可能不匹配 / 跳过项，且可选依赖可勾选。Mofumofu 现在只在 `type=="mod"` 时静默 BFS 下载 required 依赖，无预览、无可选、无不兼容提示。
5. **冲突/跳过有结构化原因**：`SkippedReason`（AlreadyInstalled / DuplicateProject / ConflictingDependency / NoCompatibleVersion / MissingVersion / QuiltFabricApi / ExcludedByUser / DependencyCycle / DependencyDepthExceeded）；`ResourceConflictReason`（ConflictingReleases / DependencyVersion / VersionConstraints / IncompatibleInstalledDependent / InstalledDependent）；CurseForge 侧还收集 `optional_dependencies` / `incompatible_dependencies`。
6. **依赖图（星图）是现成的交互设计参考**：`DependencyGraphModal.vue` 支持「关系图 / 依赖树」两种视图、`requires`（依赖）/`requiredBy`（被依赖）双向切换、搜索、类型/来源/状态筛选、只显示相关项 / 显示孤立项、缩放 0.32–1.6 与适应视图、拖动画布、环/未解析/孤立/丢失节点标记、节点数/边数统计。Mofumofu 详情页没有依赖星图；Modrinth 版本数据里其实已有完整 `dependencies` 字段可直接用。
7. **CurseForge 是「带钥匙才可用」的一等公民**：Key 优先级 `用户设置覆盖 > AXOLOTL_CURSEFORGE_API_KEY 环境变量 > 编译期 CURSEFORGE_API_KEY`；能力状态 MissingKey/Unauthorized/Ready；没有钥匙时整个 browse 的 CurseForge 能力可被 `curseforgeCapability.configured` 门控；并有完整的「浏览器手动下载 → 监控文件夹 → 校验后自动导入」降级链路。Mofumofu 目前对 CurseForge **只做整合包安装/打包和设置里的 API Key，没有 CF 浏览/搜索**。

**优先级建议**：P0 = 详情页信息架构（下载 / 模组信息 / 依赖星图三 Tab + Gallery + Expander Changelog）与列表页筛选/排序/卡片升级；P1 = 安装前依赖预览、可选依赖、已安装识别、版本页筛选器；P2 = CurseForge 浏览（视 API Key 策略）、筛选表达式语言、安装购物车/多选队列、翻译。详见 §4。

---

## 1. 架构地图

### 1.1 仓库分层

| 层 | 路径 | 技术 | 职责 |
|---|---|---|---|
| 桌面端壳 | `apps/app/`（Rust/Tauri） | Rust + Tauri | `apps/app/src/api/*.rs` 暴露 `#[tauri::command]`：resources / curseforge / install / search_cancellation 等 |
| 前端 | `apps/app-frontend/` | Vue 3 + Tailwind + vue-router | `src/pages/Browse.vue`、`pages/project/*`、`pages/Downloads.vue`；`src/components/*`；`src/composables/browse/*`；`src/helpers/*` |
| 共享 UI | `packages/ui/src/` | Vue 3 | `layouts/shared/browse-tab/*`（列表页骨架）、`components/project/*`（卡片、页头、版本表、侧栏）、`components/search/*`（筛选控件） |
| 核心库 | `packages/app-lib/`（`theseus`） | Rust | `src/resources/*`（统一资源搜索/目录/计划/执行/缓存）、`src/api/curseforge/*`（CF 专用）、`src/api/pack/*`（整合包导入安装）、`src/install/*`（安装 job runner） |
| 内容管理 | `packages/content-management/` | Rust | 独立的「版本选择 + 依赖解析」库：`src/install.rs`、`src/model.rs`、`src/resources/*` |
| API 客户端 | `packages/api-client/` | TS | `src/modules/labrinth/*`（Modrinth v2/v3 类型与请求）、`circuit-breaker.ts`、`retry.ts` |
| 其它 app | `apps/installer-ui`、`apps/telemetry-dashboard`、`apps/telemetry-worker` | — | 与下载中心无关 |

### 1.2 列表页（Browse）路径地图

| 文件 | 行数 | 作用 |
|---|---|---|
| `apps/app-frontend/src/pages/Browse.vue` | 2660 | 路由页，组装 `BrowsePageLayout` 全部插槽、实例选择器、来源选择、翻译开关、右键菜单、侧栏 Teleport（script 5–2539，template 2541–2660） |
| `packages/ui/src/layouts/shared/browse-tab/layout.vue` | 480 | 列表页骨架：工具栏 → 结果卡片网格/列表 → 空态/离线/错误 → 分页 |
| `packages/ui/src/layouts/shared/browse-tab/toolbar.vue` | 70 | 吸顶工具条：项目类型 NavTabs、搜索输入、操作插槽、控件行、筛选行 |
| `packages/ui/src/layouts/shared/browse-tab/header.vue` | 164 | 「已选项目/目标实例」安装页头：返回、图标、名称、游戏版本/加载器、警告、离开确认 |
| `packages/ui/src/layouts/shared/browse-tab/sidebar.vue` | 265 | 筛选侧栏：`SearchSidebarFilter` 列表 + hideInstalled / hideSelected / serverOnly 开关 + 锁定筛选提示 |
| `packages/ui/src/layouts/shared/browse-tab/providers/browse-manager.ts` | 126 | `BrowseManagerContext`：页面与子组件之间的全部状态/回调契约（相当于 ViewModel 接口） |
| `packages/ui/src/layouts/shared/browse-tab/composables/use-browse-search.ts` | 603 | 搜索状态机：筛选/排序/分页/防抖/取消/URL 同步/游标分页 |
| `packages/ui/src/layouts/shared/browse-tab/composables/install-logic.ts` | 576 | 安装计划解析：筛选→偏好、目标实例回退、最新兼容版本、队列 |
| `packages/ui/src/layouts/shared/browse-tab/components/*.vue` | 39–273 | `BrowseResultControls`（排序/每页数量/显示模式/分页）、`BrowsePageSizeSelector`、`BrowseSourceSelector`、`SelectAllButton`、`SelectedProjectsFloatingBar`、`SelectedProjectsLeaveModal` |
| `apps/app-frontend/src/components/browse/BrowseInstanceSelector.vue` | 304 | 底部弹出式实例选择器（单选/多选/切换目标/清除） |
| `apps/app-frontend/src/components/browse/SundialCard.vue` | 95 | `#leading-result` 槽位的首条特色卡片 |
| `apps/app-frontend/src/composables/browse/use-app-server-browse.ts` | 339 | 应用内 Browse 的数据装配（搜索调用/标签/翻译/实例上下文；未逐行读） |
| `apps/app-frontend/src/composables/browse/install-job-notifications.ts` | 930 | 安装 job 通知/进度桥接（未逐行读） |
| `apps/app-frontend/src/helpers/browse-*.ts`、`resource-search-*.ts`、`project-*.ts`、`search-query.ts` | 18–213 | 筛选记忆、显示模式、返回状态、项目 Tab 可见性、安装筛选、筛选表达式解析、游标页缓存、项目 gallery 等纯函数 |

### 1.3 详情页路径地图

| 文件 | 行数 | 作用 |
|---|---|---|
| `apps/app-frontend/src/pages/project/Index.vue` | 1632 | 项目详情壳：加载、`ProjectHeader`、NavTabs、子路由出口、安装按钮/购物车、右侧栏 Teleport、版本拉取与依赖 enrich |
| `apps/app-frontend/src/pages/project/Description.vue` | 53 | 「描述」Tab：`ResourceDescription` + `TranslatedProjectDescription`（Markdown 正文，可翻译） |
| `apps/app-frontend/src/pages/project/Versions.vue` | 199 | 「版本」Tab：`ProjectPageVersions` + 每行安装/切换/已安装动作 |
| `apps/app-frontend/src/pages/project/Version.vue` | 259 | 单版本详情：`VersionPage`（来自 @modrinth/ui）+ changelog 插槽 + 依赖 enrich + 浏览器下载补充动作 |
| `apps/app-frontend/src/pages/project/Changelog.vue` | 138 | 「更新日志」Tab：release 时间线 + Load more + 懒加载正文 |
| `apps/app-frontend/src/pages/project/Gallery.vue` | 399 | 「画廊」Tab：截图网格 + 灯箱（缩放/翻页/字幕/翻译） |
| `apps/app-frontend/src/pages/project/ResourceRoute.vue` | 79 | 按来源路由到 Modrinth / CurseForge / McArchive / PlanetMinecraft 页面 |
| `apps/app-frontend/src/pages/project/CurseForge.vue` | 1302 | CurseForge 来源专用详情页（未读） |
| `packages/ui/src/components/project/ProjectHeader.vue` | 178 | 页头：图标、标题、状态徽章、简介、下载/关注数、可点击分类标签、操作插槽 |
| `packages/ui/src/components/project/card/ProjectCard.vue`（+ `ProjectCardTitle/Stats/Tags/Environment/Date.vue`） | 702 | 结果卡片，支持 `list / compact / grid / gallery` 四种布局 |
| `packages/ui/src/components/project/ProjectPageVersions.vue` | 880 | 版本表格/卡片、`VersionFilterControl`、频道徽章、游戏版本/加载器标签、环境列、分页 |
| `packages/ui/src/components/project/ProjectSidebarCompatibility.vue` / `ProjectSidebarLinks.vue` / `ProjectSidebarCreators.vue` / `ProjectSidebarDetails.vue` / `ProjectSidebarTags.vue` | 47–244 | 右侧信息栏各分区 |
| `apps/app-frontend/src/components/ui/ResourceReleaseChangelog.vue` | — | 单个 release 的 changelog 渲染（懒加载 + 翻译） |
| `apps/app-frontend/src/components/ui/ResourceDescription.vue`、`TranslatedProjectDescription.vue`、`ResourceHistoryModal.vue`、`ResourceBackupsModal.vue` | — | 描述渲染、翻译、资源历史/备份（已存在未逐行读） |

### 1.4 安装管线路径地图

| 文件 | 行数 | 作用 |
|---|---|---|
| `apps/app-frontend/src/components/ui/ContentInstallPreviewModal.vue` | — | 安装确认预览：已选内容可移除；依赖按必需/可选分组；`Required by {projects}`；已安装/已包含/版本可能不匹配徽章；已跳过项；Select all / Clear all；View details；Open project page |
| `apps/app-frontend/src/providers/content-install.ts`、`content-install-session.ts`、`content-install-registry.ts`、`content-install-types.ts`、`content-selection.ts`、`content-selection-logic.ts`、`setup/content-install-previews.ts` | — | 安装会话、预览装配、购物车选择逻辑（仅从仓库树确认存在，未逐行读） |
| `apps/app-frontend/src/components/ui/modal/ContentToggleDependenciesModal.vue` | — | 实例内启用/禁用内容时联动依赖的确认弹窗（The following content will be enabled/disabled） |
| `packages/content-management/src/install.rs` | 560 | 版本选择 + 依赖解析：`DependencyPolicy`、`resolve_content_with_policy`、`select_matching_version`、Quilt 覆盖表、Iris→Sodium 缺失依赖修正 |
| `packages/content-management/src/model.rs` | 159 | `DependencyType{Required,Optional,Incompatible,Embedded}`、`SkippedReason`、`ResolveContentPlan`、`Version`、`Dependency` |
| `packages/content-management/src/resources/{planning,operation,release_constraints,catalog,identity,export,ipc}.rs` | 185–761 | 资源计划/操作/发布约束等（未逐行读） |
| `packages/app-lib/src/resources/{search,catalog,service,execution,plans,installed,refresh,identity}.rs` 与 `plans/*`、`providers/{modrinth,curseforge}.rs`、`cache/mod.rs` | 数百–4159 | 统一搜索、目录、安装计划图（`plans.rs` 4159 行）、执行、已安装识别、刷新、缓存 |
| `packages/app-lib/src/api/curseforge/{constants,auth,transport,dto,catalog,preview,archive,...}.rs`、`install/{plan,dependencies,edges,entry,fallback}.rs`、`modpack/*`、`selection/*`、`manual/*` | 16–1336 | CurseForge 专用：鉴权、传输、预览、依赖计划、整合包、手动下载导入 |
| `apps/app/src/api/install.rs` | 459 | 安装 job 命令：`install_get_modpack_preview`、`install_create_instance`、`install_create_modpack_instance`、`install_pack_to_existing_instance`、`install_job_list/get/retry/resume/skip_missing_content/missing_files/...` |

### 1.5 数据流（读源码后还原）

```
Browse.vue
  └─ use-app-server-browse / use-browse-search（query, filters, sort, page, maxResults）
       └─ Tauri invoke: resource_search / curseforge_search_projects（带 request_id 可取消）
            └─ app-lib resources::search：按 source 聚合（Modrinth / CurseForge / …）
                 ├─ 各 provider 搜索（CF page_size 上限 50）
                 ├─ 合并池 → 去重（normalized title / wiki_pair MR↔CF）→ 应用排除表达式 → 元数据排序
                 └─ 返回 {projectHits[], total_hits, has_more, total_precision, per_page, resourceNotice, sourceFailures}
  └─ 点击卡片 → /project/:id（ResourceRoute → Modrinth Index.vue / CurseForge.vue）
       ├─ resource_get / resource_get_description / resource_get_changelog / resource_list_releases（详情与正文、changelog、版本）
       ├─ 版本列表 → ProjectPageVersions + VersionFilterControl
       └─ 安装按钮 → install-logic（解析版本计划）→ 立即安装 or 加入购物车 → installSelected
            → content-install provider → Tauri install_* / resource_* → InstallJob → 通知/Download Center
```

---

## 2. 功能清单（Axolotl 有什么、怎么做）

### 2.1 列表页 Browse

**顶部（`Browse.vue` template → `BrowsePageLayout`）**
- 项目类型导航 `NavTabs`（`browse-project-tabs.ts`）：顺序为 **整合包 modpacks → 模组 mods → 资源包 resourcepacks → 数据包 datapacks → 地图 maps → 光影 shaders → 原理图 schematics → 服务器 servers → 收藏 favorites**；每项是 `/browse/<type>` 路由链接。可见性与实例上下文联动：无实例上下文才显示 modpacks/servers；模组在 vanilla 实例下隐藏；datapacks 要求游戏版本 ≥ 1.13（`supportsDataPacks`）；原理图在服务器实例隐藏。
- `nav-tabs-actions`：翻译开关（翻译中 Spinner / Show original / Translate project）。
- `search-bar-actions`：**目标实例选择按钮**（显示当前实例图标+名称，未选则「choose instance」）与 **来源选择器 `BrowseSourceSelector`**（Modrinth / CurseForge / All，带各自图标；`projectType === "server"` 或世界地图时隐藏）。
- 搜索输入 `StyledInput`：`clearable`，占位符 `Search {projectType}...`；下方控件行：排序下拉、每页数量、显示模式（list/compact/grid/gallery）、分页；筛选行 `SearchFilterControl`（横向筛选摘要）。
- `above-results`：筛选元数据加载失败告警 + 重试；`resourceSearchNotice` 状态条（例如某来源不可用/降级提示）。

**左侧筛选栏（`sidebar.vue` + `SearchSidebarFilter.vue`）**
- 固定分组：仅服务器 / 隐藏已安装内容 / 隐藏已选内容 三个 Toggle（按上下文显示）。
- 每个 facet 一个可展开分组，分组头为 `filter.formatted_name`；默认展开规则（app 变体 `getFilterOpenByDefault`）：
  - `category*`、`environment`、`license` 默认展开；
  - `cf-extra*` 默认折叠；`advanced` 默认折叠并通过 `advancedFiltersCollapsed` 记忆；
  - 由 `providedFilters` 提供的维度（如实例上下文强制的游戏版本/加载器/环境）默认展开且显示为锁定值；`compatible_dependency_project_ids` 默认展开；
  - 光影 `shader` 的 `game_version` 分组带 `InfoIcon` 提示（`gameVersionShaderMessage`：说明光影的游戏版本约束与实例不同，`sidebar.vue` 的 `#prefix` 插槽）。
- 筛选值支持正向/负向（`FilterValue.negative` 仅用于浏览，不进入安装偏好，见 `getEffectiveInstallFilters`）。

**排序（`layout.vue` 的 `formatSortType`）**
- 通用：`relevance`、`downloads`、`follows`、`newest`（app 显示为 Project first published / web 为 Date published）、`created`、`updated`（app 为 Project modified / web 为 Date updated）、`firstPublished`、`latestPublished`。
- 服务器专用：`minecraft_java_server.verified_plays_2w`（Verified plays）、`minecraft_java_server.ping.data.players_online`（Players）。
- 排序选项来自 `effectiveSortTypes`（随项目类型/来源变化）；Rust 侧对不支持的排序返回 `Unsupported` 来源失败而不是整页报错（`resources/search.rs` 的 `supported_search_sorts` 检查）。

**结果卡片（`ProjectCard.vue` 四种布局）**
- `list`（默认横排）、`compact`（紧凑单行）、`grid`（2:1 横幅图 + 图标 + 标题 + 提供商徽章 + 简介 + 标签 + 统计）、`gallery`（大图）。`effectiveLayout` 把 gallery 也归入 grid 列数。
- 字段：`iconUrl`（含加载失败回退）、`banner`（`featured_gallery`）、`title`、`author`/`organization` + 作者链接、`summary`、`tags=display_categories`、`allTags`、`downloads`、`follows`、日期（由 `projectCardDates` 按当前排序维度切换显示）、`provider`/`providers` 徽章、`environment`（客户端/服务端支持情况，仅 mod/modpack）、`color`、服务器专属字段（在线人数、延迟、地区、近期游玩）。
- 标签渲染：`deprioritizedTags`（已选中的筛选标签 + 当前项目类型不支持的加载器标签）降权/靠后；`excludeLoaders`（资源包/数据包或已选加载器筛选时不再展示加载器标签）。
- 卡片操作区 `#actions`：由 `getCardActions` 注入（下载/安装、已安装、加入队列等图标或文字按钮，支持 circular、tooltip、颜色）。
- 右键菜单：Open in Modrinth / Copy link（应用内）；`@contextmenu` 由页面注入。
- 悬停回调 `onProjectHover` / `onProjectHoverEnd`（推断用于预取详情，未读实现）。
- 加载骨架 `ProjectCardSkeleton`：grid/gallery 6 个，list/compact 取 `min(maxResults, 8)`；`ContentCardReveal` 做逐条入场动画。

**状态与分页**
- 离线且无结果 → `EmptyState type=offline`（「No connection」+ 重试）；无结果 → `EmptyState type=no-results`（搜索词非空时给 Clear search 按钮）。
- 请求失败 → 顶部告警条（文案：The search could not be completed. Check your connection or filters and try again.）+ 重试按钮；旧结果保持可见直到新结果返回。
- 分页组件 `Pagination` 接收 `count` / `countKnown` / `cursorPaged`：游标来源（CurseForge）不能任意跳页时 `cursorPaged=true` 由控件处理；`has_more` 驱动；`total_precision` 为 `estimate` 时 `pageCountKnown=false`。

**搜索状态机（`use-browse-search.ts`，前端最重要的参考）**
- 依赖数组 `[query, maxResults, projectType, currentSortType, serverCurrentSortType, currentFilters, serverCurrentFilters, overriddenProvidedFilterTypes, providedFilters]` 变化（flush: sync）时：非还原阶段 `currentPage=1`、`retainedTotal=null`。
- `effectiveRequestParams` 变化：先 `invalidatePendingSearch()`（`searchVersion++`、abort、清定时器），`loading=true`，**200ms 防抖**后 `refreshSearch(true)`。
- `refreshSearch(reuseCache=false)`：`reuseCache=false` 时调用 `invalidateSearch()`（清缓存）；新建 `AbortController`；`version = ++searchVersion`；成功但 `version !== searchVersion` 直接丢弃；错误时若已 abort 忽略，否则写 `searchError`。
- 页码修正：`resolvedPage = response.page ?? context.page`；仅当 `info.known` 时 `page = Math.min(resolvedPage, info.count)`；`rememberTotal`：exact 覆盖，estimate 仅在无 exact 时填充。
- `pageInfoOf` 逻辑：
  - `has_more === undefined` → 经典页码 `ceil(total_hits / maxResults)`，known=true，cursor=false；
  - `has_more === false` → 当前页即末页，known=true，cursor=true；
  - `has_more === true` → 游标来源：有 exact 总数则 known=true，否则 known=false、count 用 estimate 或 `page+1`；cursor=true。
  - 源码注释原文：*"CurseForge reports `totalCount: 10000` for anything larger, so treating it as the end would hide every result past it."* → **收到 CF 的 10000 必须当作「下限/估算」而不是末页**。
- 项目类型切换：`resetSort()`、清空 `query`；`clearSearch()` 清空 query 并回第 1 页；`setPage` 后平滑滚回顶部；`onFilterChange` 下一 tick 滚回顶部。
- URL 同步：`updateUrlParams()` 保留 `persistentQueryParams` 与 `getExtraQueryParams()`，合并 `createPageParams()` 后 `router.replace`；`initializeFilters()` 从 URL 还原。
- 每次变更都会 `invalidatePendingSearch` 并在 `onScopeDispose` 清理（防泄漏）。

**安装购物车 / 多选（Browse 侧）**
- `Browse.vue` 注入 `contentSelection`（`content-selection.ts`）：记录目标实例、已选项目、进度、状态（`validating`/`reviewing`/`queueing`）；`SelectedProjectsFloatingBar` 悬浮条展示已选数量与「安装已选」；`SelectedProjectsLeaveModal` 在带已选项返回时询问 cancel/discard/install。
- `BrowseInstallHeader`（`header.vue`）：当存在 `installContext` 时在工具栏上方显示「返回 + 目标图标 + 名称 + heading + 游戏版本 + 加载器 + 警告」，并显示 `installProgress{completed,total}`、`queuedCount` 等。
- 「隐藏已选内容」Toggle 与 `SelectAllButton`（列表多选）。

**筛选表达式语言（高级搜索，`helpers/resource-search-filter.ts` + `resource-search-pages.ts`）**
- 表达式语法：字段 + 操作符（`=`、`!=`、`IN [...]`、`NOT IN [...]`）+ 逻辑 `AND`、`OR`、括号；值用反引号或双引号包裹；嵌套深度上限 16。
- 可用字段：`project_types`、`all_project_types`、`categories`、`game_versions`、`environment`、`license`、`open_source`、`project_id`、`compatible_dependency_project_ids`、`required_dependency_project_ids`、`optional_dependency_project_ids`、`incompatible_dependency_project_ids`、`embedded_dependency_project_ids`。
- `categories` 的值若全部是加载器名（`isLoader`）会被规约为 `loader` 维度。
- `ResourceSearchPages` 类：按查询键缓存各游标页；查询变化即清空；`generation` 防竞态；`cursorExpired` 自动从第 0 页重启一次；前一页 `hasMore=false` 直接复用。
- 依赖反查链接：详情页「View dependents / View modpacks」→ `/browse/${projectType}?dep=${encodeURIComponent(formatDependencyProjectFilterOption(data.value.id, ["required"]))}`（`Index.vue` 约 994–1001 行）。**这是「谁依赖了它」的现成入口，可直接对应依赖星图的「被依赖」方向。**

### 2.2 项目详情页（`pages/project/Index.vue`）

**页面骨架**
- 加载中：`ProjectPageSkeleton`（主区 + `variant="sidebar"` 侧栏骨架）；加载失败：`EmptyState type=error` + Retry + Back。
- `UpgradeProjectReturnBar`（从升级流程进入时显示返回条）。
- 主区顶部：`ProjectHeader`（图标、标题、状态徽章、简介、下载量、关注数、分类标签；分类标签点击跳 `/browse/...?...categories:<tag>`），右侧动作由页面传入。
- `NavTabs`：**Description（概述/描述） | Versions（版本） | Changelog（更新日志） | Gallery（画廊，仅 `data.gallery.length > 0` 时显示）**（`Index.vue` 约 358–381 行）。
- 子路由由 `ResourceRoute.vue` / `project/index.js` 分发：`/project/:id`（Description）、`/versions`、`/changelog`、`/gallery`、`/version/:versionId`（单版本页）。
- 右侧信息栏（`Teleport to="#sidebar-teleport-target"`）：`ProjectSidebarCompatibility`（兼容性：游戏版本/加载器）、`ProjectSidebarServerInfo`（服务器项目）、`ProjectSidebarLinks`（外部链接）、`ProjectSidebarTags`（标签）、`ProjectSidebarCreators`（作者/组织）、`ProjectSidebarDetails`（详细信息；具体字段由该组件渲染，未逐行读）。

**页头动作（非服务器项目）**
- 翻译按钮（Translate project / Show original / 翻译中）。
- 主安装按钮状态机：
  - 未安装：`Install`（DownloadIcon，brand 色，size xl）→ `install(null)`；
  - 已安装且当前不在版本页：`Switch version`（SwapIcon）→ `goToVersions()`；
  - 已安装且在版本页：禁用态 `Installed`（CheckIcon）；
  - 安装中/购物车已选：Spinner/CheckIcon；`installing`、`installButtonDisabled`、`installButtonInstalled`、`cartProjectSelected` 共同决定；
  - tooltip 可显示 `no-compatible-version`（No compatible version was found for this instance.）、`already-installed` 等。
- `OverflowMenu`：Follow（coming soon，禁用）、Save（收藏，`favoriteSupported` 仅部分类型）、Open in browser、Open in mcmod（若有）、Report；服务器项目还有 Play/Stop/Add to server 等（与下载中心关系较小）。
- 安装入口两种模式（`install(version)` 约 1488–1592 行）：
  - **购物车模式**（`cartEligible && cartTarget`）：无固定实例或浏览态下先选目标实例；按实例 `game_version`/`loader` + 路由 query 计算偏好 → `getLatestMatchingInstallVersion`（并过滤路由 `c` 指定的频道）→ `contentSelection.add({key, provider, projectId, providerProjectId, versionId, contentType, title, iconUrl, slug, preferences})`；再次点击同版本可移除；最后 `installSelected()` 批量安装。
  - **直接安装**（已有实例上下文）：`installVersion(projectId, version, instanceId, "ProjectPage", onComplete, onProfile)`；完成回调把项目标记 `installed=true`、`installedVersion=version`，若返回新 profile 则跳 `/instance/:id`。

**描述 Tab（`Description.vue`）**
- `ResourceDescription source="modrinth" :project-id` 负责拉取/缓存正文（推断为 `resource_get_description`）；`TranslatedProjectDescription` 渲染 Markdown，支持 `translationMode`（`bilingual` / `translation-only` 等）与 `translationStyle`（`weakened` 等）；翻译文本与原文可叠加显示。

**版本 Tab（`Versions.vue` + `ProjectPageVersions.vue`）**
- 顶部 `VersionFilterControl`：按**频道 channel**（release/beta/alpha）、**游戏版本 gameVersion**、**加载器/平台 platform** 筛选；版本行内的频道徽章、游戏版本标签、平台标签本身就是筛选开关（点击 `toggleFilter` / `toggleFilters`）。
- 表格/卡片响应式：宽屏表格列（版本名、频道、游戏版本、加载器/平台、可选环境列、发布时间、操作），窄屏卡片列表；游戏版本标签超过阈值折叠为 `+N` 浮层（`TagOverflowPopover` / `TagsOverflow`）。
- 分页（每页数量 + `Pagination`），显示 `Showing X to Y of Z`；`#actions` 插槽给每行放安装按钮：未安装（DownloadIcon，绿色，点击 `install(version.id)`）、已安装其他版本（SwapIcon → Switch to version）、当前版本（CheckIcon、禁用、tooltip Already installed）；另有「Open in browser」外链图标。
- 环境列由 feature flag `show_version_environment_column` 控制，展示客户端/服务端环境标签。

**单版本页（`Version.vue`）**
- 返回 `All versions` 面包屑；`VersionPage`（共享组件）接收 `version`、`enrichment`、`members`、`dependency-link-creator`。
- `#changelog` 插槽：`ResourceReleaseChangelog :release="{project:{source:"modrinth", projectId}, releaseId: version.id}"` 渲染该版本更新日志。
- `#headerActions`：安装/切换/已安装按钮 + OverflowMenu（Open in browser、Report）。
- `#supplementaryResourceActions="{ file }"`：每个文件旁提供「Download in browser」外链（`resolveDownloadUrl(file.url)`；URL 失效时 tooltip 提示已退役链接）。
- **依赖 enrich**：收集当前版本 `dependencies` 的 `project_id` 与 `version_id`，用 `get_version_many` 等批量查询后生成 `DependencyContext` 与可点击的 `createDependencyLink(context)`（约 164–224 行）；缺失/循环依赖有对应展示（`enrichment` / `enrichmentLoading`）。→ 这是详情页「依赖星图」的直接数据来源之一。

**更新日志 Tab（`Changelog.vue`）**
- 数据：`resourceReleases(sourceResource(source, projectId), undefined, cursor, undefined, signal)` 分页；`page.entries`、`page.cursor`、`page.hasMore`、`page.exhaustedSources`；按 `release.reference.releaseId` 去重追加。
- UI：`<h2>Changelog</h2>` + `Card` 内按 release 排列的 `<article>`，每条：左侧品牌色圆点（时间线）、版本号（`release.version`）、来源（Modrinth/CurseForge）+ 发布日期、正文（`ResourceReleaseChangelog`）、可展开详情。
- 底部「**Load more releases**」按钮；`exhausted` 时提示「This source’s release pagination limit has been reached.」；空态「No releases are available.」；失败态「Releases could not be loaded.」；`AbortController` 防竞态；watch `[source, project.id]` 重置加载。
- 每个 release 正文按需懒加载（`ResourceReleaseChangelog.vue` 的 `lazy` + `useElementVisibility` 进入视口才激活；失败「The changelog could not be loaded.」；空「No changelog was provided for this release.」；不支持来源「This source does not provide release changelogs.」；可翻译/显示原文，失败「Translation failed. The original changelog is still available.」）。
- **对 Mofumofu 的启示**：Modrinth 的 `changelog` 是**每个 version 自带**的字段（Mofumofu 的 `ModrinthVersion.Changelog` 已反序列化），无需额外接口即可做「按版本折叠的 Expander 更新日志」；若要多版本时间线，则用 `/project/{id}/version` 列表里每个版本的 `changelog` + `date_published` + `version_number`（Axolotl 的 `resource_release_documents` / `resource_list_changelogs` 是为统一多来源而做的抽象）。

**画廊 Tab（`Gallery.vue`）**
- 数据：`visibleProjectGallery(project.gallery)` 过滤掉 `MC_SERVER_BANNER_NAME = "__mc_server_banner__"` 这类内部条目，保留 `{image, index}`；图片字段含 `url`、`raw_url`（原始分辨率）、`title`、`description`（`GalleryImage` 接口约 34–41 行）；`ordering`/`featured` 为 Labrinth gallery 模型字段（推断，本文件未直接引用）。
- 网格：`aspect-video w-full`、圆角、`cursor-zoom-in`、hover 亮度变化；点击 `viewImage(entry)` 打开灯箱。
- 灯箱：显示大图（`raw_url ?? url`，可「View at full size」/「Fit to window」缩放）；左右切换（`changeImage(±1)` 循环）；键盘 ←/→ 切换、Esc 关闭；底部标题/描述字幕；`projectGalleryTranslationSegments` 为 `gallery-{index}-title` / `gallery-{index}-description` 生成翻译片段，`translationFor` 按双语/仅译文模式渲染；事件埋点 `GalleryImageExpand`、`GalleryImageNext`、`GalleryImagePrevious`。

**详情页数据来源（Tauri 命令，`apps/app/src/api/resources.rs` 895–1169 行）**
- `resource_sources`、`resource_search(query, cursor)`、`resource_get`、`resource_get_description`、`resource_list_releases`、`resource_get_release`、`resource_get_changelog`、`resource_list_changelogs`、`resource_cancel(request_id)`、`resource_preferred_source` / `resource_set_preferred_source`、`resource_cache_info` / `resource_cache_clear`；
- 以及同文件前段的 `resource_prepare_operation` / `resource_analysis_open|close|update` / `resource_revise_plan` / `resource_queue_plan` / `resource_list_history` / `resource_rollback` / `resource_scan_backups` / `resource_favorites(+groups)` / `resource_locate` / `resource_project_document(s)` / `resource_release_documents` / `resource_project_protocol` 等（资源计划、历史、备份、收藏）。

---

### 2.3 安装管线

**(A) 前端版本解析（`install-logic.ts`）**
- 内容类型：`BrowseInstallContentType = "modpack" | "mod" | "plugin" | "datapack" | "resourcepack" | "shader"`；加载器筛选维度映射 `getLoaderFilterTypes`：mod→`mod_loader`；plugin→`plugin_loader`+`plugin_platform`；modpack→`modpack_loader`；shader→`shader_loader`；datapack→`datapack_loader`；resourcepack 无加载器维度。
- `BrowseInstallPreferences{gameVersions?, loaders?}`；`getEffectiveInstallFilters`：用户筛选按维度覆盖 provided 筛选，丢弃 negative 筛选（仅浏览用）。
- `getInstallPreferencesFromFilters`：从 `game_version` 取游戏版本，从上面映射的加载器维度取加载器；`normalizeInstallPreferences` 归一化空值。
- `getTargetInstallPreferences(target, contentType)`：
  - 游戏版本：仅 `usesTargetGameVersion` 为真时采用目标实例的游戏版本；`usesTargetGameVersion = contentType !== "modpack" && contentType !== "resourcepack"`（**整合包、资源包不受目标实例游戏版本约束**）；
  - 加载器：`datapack → ["datapack"]`；`resourcepack → ["minecraft"]`；`shader → ["iris"]`；否则用目标实例 loader（`modpack` 不使用目标 loader）。
- `mergeInstallPreferences(selected, target)`：用户显式选了的轴保留，没选的轴用目标实例补。
- `getLatestMatchingInstallVersion(versions, prefs)`：过滤 `versionMatchesPreferences`，排序 = 频道优先级（release=0、beta=1、alpha=2）→ `date_published` 降序；取第一个。
- `resolveInstallPlan`：候选顺序 `getInstallCandidates(selected, target)`（推断：先用「筛选+目标补全」的合并偏好，再回退只用目标偏好）；`getProjectVersions(projectId)` 后逐个候选找最新匹配；找不到抛「无兼容版本」错误；返回 `BrowseInstallPlan{project, projectId, versionId, versionName, versionNumber, fileName, contentType, preferences, source: "filtered"|"target"}`。
- `requestInstall`：`mode: "queue"` 时写入 `Map<projectId, plan>`（**同项目再次点击会替换旧计划**，keyed by project id）；`mode: "immediate"` 直接 `install(plan)`。`flushInstallQueue`：按存储的计划逐条提交，不重新解析（避免筛选变化后版本漂移）；成功移出队列、失败保留供重试。
- 源码注释明示：`source: "filtered"` 表示由当前浏览筛选解析出版本；`"target"` 表示筛选解析失败或与目标一致时由实例/服务器目标胜出。

**(B) Rust 解析（`packages/content-management/src/install.rs` + `model.rs`）**
- 常量：`MAX_DEPENDENCY_DEPTH = 32`；`FABRIC_API_PROJECT_ID = "P7dR8mSH"`、`QUILTED_FABRIC_API_PROJECT_ID = "qvIfYCYJ"`（**目标为 Quilt 时 Fabric API 由 Quilted Fabric API 替换**，注释称参照 Prism Launcher 的 override table）；`IRIS_PROJECT_ID = "YL57xq9U"`、`SODIUM_PROJECT_ID = "AANobbMI"`。
- `MISSING_DEPENDENCY_CORRECTIONS`：若干 Iris 版本（1.6.14 / 1.7.1 / 1.7.1 for 1.20.5-1.20.6 / 1.8.0-beta.3 for Fabric 1.21 / 1.8.0-beta.2 for Fabric 1.21）的 Modrinth 元数据漏报必需依赖 Sodium，本地补上；注释说明这是临时修正、上游修复后可删。**（Mofumofu 可借鉴：对已知缺失依赖做小范围本地修正表，或至少对光影自动带上 Iris+Sodium 兼容提示。）**
- `DependencyPolicy{RequiredOnly, IncludeOptional}`：`allows()` = Required 恒允许，IncludeOptional 额外允许 Optional；`resolve_content` 默认 `IncludeOptional`（`resolve_content_with_policy` 可传 RequiredOnly）。
- `resolve_content_with_policy`：先 `resolve_primary_version`（精确身份按 id 解析；自动选版本时才应用目标过滤），把主内容作为 `ResolvedContent{required:true}`，再 `InstallResolver::resolve_dependencies_for_version(primary)` 传递解析依赖，输出 `{primary, dependencies, skipped}`。
- `select_matching_version`：先按 `(channel_order 位置, Reverse(date_published))` 排序；先用 `merged = selected.merge(target)` 匹配，失败再用 `target` 单独匹配（即**过滤优先、目标兜底**）；`select_newest_matching_version` 的频道顺序为 Release → Beta → Alpha；`version_matches` / `matches_game_versions` / `matches_loaders` / `loaders_match` 负责兼容性判断（含 Quilt 兼容 Fabric 等别名，推断）。
- `SkippedReason`（JSON snake_case）：`already_installed`、`duplicate_project`、`conflicting_dependency`、`no_compatible_version`、`missing_version`、`quilt_fabric_api`、`excluded_by_user`、`dependency_cycle`、`dependency_depth_exceeded`。
- `DependencyType{required, optional, incompatible, embedded}`。

**(C) CurseForge 侧依赖解析（`packages/app-lib/src/api/curseforge/`）**
- `constants.rs`：`API_BASE_URL = "https://api.curseforge.com"`、`MINECRAFT_GAME_ID = 432`、`MAX_PAGE_SIZE = 50`、`MAX_DEPENDENCY_DEPTH = 32`、`DEPENDENCY_PLAN_TTL = 10 分钟`、`FABRIC_API_CURSEFORGE_PROJECT_ID = 306612`、`QUILTED_FABRIC_API_CURSEFORGE_PROJECT_ID = 634179`、`CURSEFORGE_LOADER_QUILT = 5`。
- `install/dependencies.rs`：`DependencyRelation::Required → DependencyType::Required`；`Optional | Include → Optional`；`Embedded → Skip{reason:"embedded"}`；`Incompatible → DependencyAction::Incompatible` 并记录到 `incompatible_dependencies`（去重排序）；`optional_dependencies` 同样去重排序；依赖关系映射 `ContentDependencyKind`（`Required` 等）。
- `preview.rs`：`CurseForgeInstallPreview{items, optional_dependencies, incompatible_dependencies, ...}`；`CurseForgePreviewItem{..., required_by_project_ids, required}`；`preview_install_file` 遍历 required 依赖，把 optional/incompatible 收集为项目 id 列表，用于安装前预览。
- `install/plan.rs`：`load_dependency_resolution_plan`、`install_file_from_resolution_plan`、`install_resolution_plan_node`；安装时维护 `installed` 集合，跳过 `parent_not_installed`，检测 `dependency_cycle`（写入失败原因），按计划节点逐个安装。

**(D) 安装前的计划/冲突模型（`app-lib/src/resources/plans.rs`、`execution.rs`、`service.rs`）**
- `plans.rs`（4159 行，仅检索未精读）中出现：`ResourceIssueCode::VersionConflict`、`ResourceIssueCode::MissingDependency`；`ResourceConflictReason::ConflictingReleases`、`DependencyVersion`、`VersionConstraints`、`IncompatibleInstalledDependent`、`InstalledDependent`；`CompatibilityDimension::{GameVersion, Loader}` 与 `CompatibilityState::Incompatible`；`ResourceConflictDetails` 归一化。→ **Axolotl 的安装不是「点了就下」，而是先生成资源计划图、评估兼容性与冲突、可修订（`resource_revise_plan`）再入队执行（`resource_queue_plan`）。**
- 相关命令：`resource_prepare_operation`、`resource_analysis_open/update/close`、`resource_revise_plan`、`resource_queue_plan`、`resource_list_history`、`resource_rollback`（支持回滚/历史/备份，见 `resources/history_cleanup.rs`、`review_tests.rs` 等）。Mofumofu 的下载任务可先只做「计划 + 预览」，计划图/回滚属长期方向。

**(E) 安装确认弹窗（`ContentInstallPreviewModal.vue` 文案即规格）**
- 标题 `Confirm installation`；说明区分单项 / 批量（batch-description）；`Selected content` 区，每项可 `Remove {project} from this installation`。
- `Dependencies` 区：`Required dependencies`、`Optional dependencies` 分组，`Required by {projects}` 标注被谁需要；徽章：`Already installed`、`Already included`、`Version may not match this instance`。
- `Skipped` 区列出未纳入的项及原因；`Only checked dependencies will be installed.`；`Select all` / `Clear all` / `Cancel` / `View details` / `Open project page`。
- 对应 Mofumofu 可实现的「安装前确认」：必需依赖默认勾选且不可取消（或可取消但提示），可选依赖默认不勾选、可勾选；已安装/已包含置灰；不兼容红色提示；跳过项解释原因。

### 2.4 整合包（modpack）

- Browse 的 modpack 卡片与普通项目同构，但安装语义不同：`usesTargetGameVersion("modpack") === false`、`getTargetInstallPreferences` 对 modpack 不采用目标实例 loader/gameVersion → 整合包安装由整合包自身声明的 MC 版本/加载器决定（`ModpackInstallModal` 里选版本、填实例名，推断会创建新实例）。
- `ModpackInstallModal.vue` 文案：`Install modpack`、`Version`、`Instance name`（占位 `My modpack instance`）、`This version is already installed`、`Install`、`Select a version`、`Instance folder: {name}`、folder-name-conflict 提示。→ **安装整合包前先选版本、起实例名、检测同名/已安装冲突。**
- `ModpackAlreadyInstalledModal.vue`、`MissingModpackContentModal.vue`：安装后若部分文件下载失败/被拦截，进入「Complete missing files」流程：`Retry download`、`Retry all missing files`、`Browser download`、`Choose file`、`Expected size: {size}`、`{count} fallback links`、`Skip`；`install_job_skip_missing_content`、`install_job_missing_files`、`install_job_scan_missing_files`、`install_job_retry_missing_file`、`install_job_import_missing_file` 对应这些操作。
- 安装 job：`install_job_list`、`install_job_get`、`install_job_retry`、`install_job_repair_cache_and_retry`、`install_job_resume`；命令 `install_get_modpack_preview`、`install_create_modpack_instance`、`install_pack_to_existing_instance`、`curseforge_install_modpack`、`curseforge_update_managed_modpack`。Rust 侧模块 `api/pack/install_mrpack.rs`、`api/curseforge/modpack/{entry,local,members,expected}.rs`、`install/runner/{pack,upgrade}.rs`。
- 已安装内容的上游更新：`resource_check_updates`、`resource_prepare_operation`、`curseforge_update_managed_modpack`；实例内 `ContentToggleDependenciesModal` 在切换启用状态前展示联动依赖（will-enable / will-disable 列表、warning、`Toggle related content` / `Only toggle selected`）。

### 2.5 CurseForge API Key / 来源处理

- **Key 解析优先级**（`api/curseforge/transport.rs` 的 `api_key_with_source`）：
  1. 用户在启动器内设置的覆盖 Key（`curseforge_api_key_override`，由 `curseforge_set_api_key` 写入 state）；
  2. 环境变量 `AXOLOTL_CURSEFORGE_API_KEY`；
  3. 编译期注入 `option_env!("CURSEFORGE_API_KEY")`；
  4. 都没有 → `CurseForgeApiKeySource::Missing`。
  注释原文：*"A key set in the launcher wins over `AXOLOTL_CURSEFORGE_API_KEY`, which in turn wins over the one this build was given."* 没有编译期 Key 的构建仍合法，只是未提供 Key 前无法访问官方 API；`set_api_key_override(None)` 会移除覆盖、回落到启动/编译期的 Key。
- **能力状态**（`auth.rs`）：`CurseForgeCapability{status, configured, key_source}`；`status = MissingKey`（无 Key）/ `Unauthorized`（最近一次带当前 Key 的请求未授权，推断为 401/403）/ `Ready`。`curseforge_capability` 命令先 `State::get().await` 等设置加载完，避免误报。
- `API_KEY_GENERATION: AtomicU64`：每次替换 Key 自增；在途旧响应返回时 `generation != api_key_generation()` 直接忽略，避免旧 Key 的未授权状态污染新 Key；`set_api_key_override` 重置 `UNAUTHORIZED=false`。
- **凭据校验**（`validate_credentials`）：`GET /v1/mods/search?gameId=432&classId=6&pageSize=1`，`MirrorPolicy::OfficialOnly`。
- **命令**（`apps/app/src/api/curseforge.rs`）：`curseforge_capability`、`curseforge_api_key_override`、`curseforge_set_api_key(Option<String>)`、`curseforge_validate_credentials`、`curseforge_search_projects(request, request_id?)`（带 `SearchCancellation`，取消返回 `SearchCancelled`）、`curseforge_get_download_url(project_id, file_id)`、`curseforge_get_categories(class_id?)`、`curseforge_recognize_instance_files`、`curseforge_import_manual_downloads`、`curseforge_list_pending_manual_downloads`、`curseforge_import_pending_manual_download_file`、`curseforge_configure_manual_download_watcher`、`curseforge_install_modpack`、`curseforge_update_managed_modpack`。
- **镜像/来源路由**：`MirrorPolicy{MirrorFirst, OfficialOnly}`；`request_routes` 把 MirrorFirst 映射为 `DownloadSourceMode::MirrorPreferred`、OfficialOnly 映射为 `DownloadSourceMode::OfficialOnly`；路由带 `allow_sensitive_headers` 标志，**仅官方路由允许携带 Key 等敏感头**（`use_api_key: route.allow_sensitive_headers`）；可走系统代理（`request_client` 根据 `use_system_proxy` 选 client）。缓存 scope 摘要包含 `api_base_url`、`api_key_generation`、`api_key`、下载源模式与网络 scope，SHA-256 摘要后才作为缓存键/诊断串——**明文 Key 不进缓存键或日志**。
- **超时/准入**：`METADATA_REQUEST_TIMEOUT = 90s`（注释：覆盖准入、响应体与 Retry-After 等待的整请求预算）、`API_PERMIT_TIMEOUT = 20s`（信号量准入等待，超时报 `DownloadResourceWaitTimeout("CurseForge API request timed out waiting ...")`）；HTTP client `connect_timeout 15s`、`read_timeout 30s`、统一 `launcher_user_agent()`；`metadata_deadline` 保证超时后不再把迟到结果当成功。
- **搜索差异**：统一搜索里 CurseForge `page_size = min(page_size, 50)`（Modrinth 可到 100）；CF 只报告首页总数且上限 10000，因此前端按 estimate 处理（见 §2.1）。
- **手动下载降级**（`CurseForgeManualDownloadsModal.vue` + `api/curseforge/manual/*` + `MissingModpackContentModal`）：
  - 文案：`Complete CurseForge downloads`、`Installed {installed} files automatically. {manual} files require browser download.`、`{manual} files still require browser download. Downloaded files will be verified and imported automatically.`；
  - 每项：`Project {projectId} / File {fileId}`、`Download`、`Open missing`、`Choose local file`、`View instance`；
  - `Automatic import`：监控导入文件夹（`Watching {path}. Files are verified before import.`、`The monitored import folder is unavailable.`、`Checking the monitored import folder...`、`Automatic import is disabled in Resource Management settings.`）；状态 `Waiting for download`、`File verification failed. Choose the required file.`、`Imported into the instance`、`All files imported`、`Download state changed. Waiting for synchronization.`、`Automatic import check failed; retrying.`；
  - Rust：`manual/{recognize,import,reconcile,pending}.rs` + `verify/{fingerprint,download,record,worker}.rs`（文件指纹校验后入库，verify 目录仅由仓库树确认），`curseforge_configure_manual_download_watcher`；
  - **背景（推断，基于 CurseForge 第三方 API 条款与上述设计）**：CF 的 API 不直接给第三方启动器发放所有文件的下载 URL，因此需要「浏览器下载 → 文件校验 → 自动导入」。Mofumofu 若引入 CF 浏览需同步设计这条降级链路，否则大量项目点安装会失败。

### 2.6 下载任务中心（`pages/Downloads.vue`）

- 三大分区：`New download`（进行中）、`In progress`、`History`；顶部搜索 `Search downloads` + 来源筛选（`All sources` / Application / Local 等）+ 状态筛选 `All statuses`。
- 每条任务/记录：进度 `Progress`、状态；`Action needed`（如 `Complete missing files`、`Skip`）、`Retry`、`Cancel`、`Details`/`Hide details`、`Delete record`、`Copy diagnostics`、`Open instance`、`View upgrade result`；操作类型文案：`Upgrade`、`Content update`、`Update all content`、`Switch content version`。
- 详情面板（`File details`）：`Task ID`、`Instance ID`、`Project ID`、`Version ID`、`Request URL`；无文件详情时 `No file details were recorded for this download.`；错误详情 `Download failed`；清理未完成（原文 `Cleanup didnt finish`）；可 `Copy file details`。
- 提示条 `Slow downloads?` 可 `Do not show again`；空态 `No downloads yet` / `No download history` / `No matching downloads`；`Clear history` 有二次确认 `Clear download history?`。
- 相关 helper：`helpers/downloads-scanner.ts`、`download-diagnostics.ts`、`download-job-refresh.ts`、`downloads-empty-state.ts`、`download-focus.ts`、`pages/downloads/DownloadDiagnosticsPanel.vue`；`components/ui/DownloadCenterButton.vue` 为全局入口按钮（带进度/角标，推断）。
- **Mofumofu 已有等价物**（`DownloadTaskService`/`DownloadTaskStore`/`DownloadTasksPanel`、Tasks Tab），可在其基础上补充「来源/状态筛选、动作需要（缺文件/需手动下载）、详情字段、复制诊断」等，不必照搬页面结构。

### 2.7 缓存 / 限流 / 错误处理（汇总）

- **缓存**：`app-lib/src/resources/cache/mod.rs` 为 SQLite（文件名 `resources.db`，`busy_timeout 5s`），带 `expires_at = now + ttl` 的 TTL 条目；`resource_cache_info` / `resource_cache_clear` 供前端查看/清理；CurseForge 元数据缓存 scope 用 §2.5 的 SHA-256 摘要，Key 或下载源变化自动失效。前端另有 `ResourceSearchPages` 页缓存与 `invalidateSearch`。
- **限流/并发**：CurseForge 请求经信号量准入（等待上限 20s）+ 整请求预算 90s + 连接/读取超时 + Retry-After 等待；CF 搜索每页上限 50；`install-logic` 队列按项目去重，避免重复计划。
- **搜索容错**：多来源聚合时单个来源失败 → 记入 `sourceFailures` 并保留其他来源结果（`resources/search.rs` 的 `source_failure`），`resourceSearchNotice` 在 UI 顶部提示；不支持的排序同样按来源失败处理；前端对 CurseForge 元数据加载失败走 `filterMetadataFailed` 告警 + 重试；`loadResourceSearchCategories("all")` 时 CF 分类失败只降级为提示（`resource-search-filter.ts`）。
- **取消**：搜索请求带 `request_id`，`SearchCancellation::register` 用 `tokio::select!` 取消；`resource_cancel(request_id)`；前端 `AbortController` + 版本号；changelog/gallery/下载各有独立 controller。
- **安装容错**：失败计划保留在队列可重试；安装 job 支持 `retry`、`repair_cache_and_retry`、`resume`、`skip_missing_content`、`import_missing_file`；失败文件有 fallback 链接（`{count} fallback links`）与 `Expected size` 校验；手动下载文件先校验指纹再导入。

---

## 3. Mofumofu 现状与差距（只读调查）

### 3.1 现状基线

| 模块 | 位置 | 现状 |
|---|---|---|
| 下载主视图 | `Mofumofu.Launcher/Views/DownloadView.axaml`（756 行）+ `DownloadView.axaml.cs`（2716 行） | `NekoSideView` 侧栏：Minecraft / Mod / Modpack / Shader / ResourcePack / Java / Extension / Tasks 共 8 个 Tab；资源面板由 `ResourcePanelTemplate` 动态实例化 |
| 资源列表行 | `DownloadView.axaml` 约 54–116 行 `ResourceRowTemplate` | 40×40 图标（IconPark 占位 + `OnResourceIconLoaded` 异步加载）、名称、作者、徽章 chips、简介、下载数、关注数、`Details` 按钮 → `OnOpenResourceDetailClick`；面板顶部只有搜索框 + 计数、离线提示、`MofuPager` |
| 资源搜索 | `MofuCore/Download/Modrinth/ModrinthResourceSearch.cs`（568 行） | `SearchPageAsync(query, projectType="mod", gameVersion, loaders, limit=20, offset=0, index="relevance")`；`BrowseAsync(..., index="downloads")`；facets = `project_type` + `versions` + `categories:loader`（OR 组）；仅 Modrinth；`ModrinthProject` 仅含搜索返回字段（无 body/gallery/发布日期/许可证/环境） |
| 资源下载 | `MofuCore/Download/Modrinth/ModrinthResourceDownload.cs`（473 行） | `GetVersionsAsync(projectId, gameVersions?, loaders?)` → `GET /project/{id}/version`；`GetVersionAsync` → `/version/{id}`；`DownloadWithDependenciesAsync(versionId, targetDir, includeDependencies, gameVersion, loader, ...)`：BFS、`visitedProjects` 去重、`MaximumDependencyDepth`、**只处理 `IsRequired` 依赖**；有 `VersionId` 用指定版本，否则 `ResolveNewestVersionAsync(projectId, gameVersion, loader)`；失败仅记 `Warnings`；无冲突/可选/内嵌/不兼容处理 |
| 版本模型 | `ModrinthResourceSearch.cs` 约 79–140 行 | `ModrinthDependency{ProjectId, VersionId, FileName, DependencyType, IsRequired, DependencyTypeDisplay}`（已区分 required/optional/incompatible/embedded 并已有中文显示名）；`ModrinthVersion{Id, ProjectId, Name, VersionNumber, Changelog, GameVersions, Loaders, DatePublished, VersionType, Files, Dependencies, ...}` —— **`Changelog` 与 `Dependencies` 字段已存在，但详情 UI 未使用** |
| 详情页 | `DownloadView.axaml` 约 497–620 行 `DownloadDetailPage` + `ResourceDetailPanel` | 图标 46×46、标题 17px、meta、简介、目标实例 `ComboBox`、安装按钮；游戏版本搜索框 + 仅正式版复选 + `ListBox`；加载器复选框 Fabric/Forge/NeoForge/Quilt；版本数、版本列表、加载中、状态文本。**无 Tab、无 gallery、无 changelog、无项目正文、无依赖图、无侧栏元数据、无已安装标记** |
| 详情行为 | `DownloadView.axaml.cs` | `_detailProject`（144 行）直接复用列表的 `ModrinthProject`；`LoadDetailVersionsAsync`（2031–2044）只调 `GetVersionsAsync(projectId, null, null)` 再按日期排序；详情过滤约 2116–2156；安装：`type == "mod"` 走 `DownloadWithDependenciesAsync(includeDependencies: type == "mod")`（1736–1739），整合包走 `InstallModpackAsync` → `ModrinthBundleInstall.InstallAsync`（1761–1794）；无项目详情接口调用（全仓仅 `/project/{id}/version`、`/version/{id}`、`/project/{id}` 取名） |
| CurseForge | `MofuCore/Download/Curseforge/CurseForgeBundleInstall.cs`（1124 行）、`CurseForgeBundleMake.cs`（226 行）、`SettingsView` API Key、`DragImportService`、`ModpackStudioPage`、`LocalSettings` | **仅用于整合包安装/打包、设置、拖入导入；DownloadView 不搜索、不浏览 CurseForge**（`DownloadView.axaml.cs` 对 curseforge 的引用仅 using 命名空间） |
| 整合包安装 | `ModrinthBundleInstall.cs`（971 行）、`ModrinthBundleMake.cs`（718 行）、`CurseForgeBundleInstall.cs` | 有成熟的一键整合包安装/打包与更新检查（`ModrinthUpdateChecker.cs` 335 行）；本次不展开 |
| 下载任务 | `Services/DownloadTaskService.cs`（753 行）、`DownloadTaskStore.cs`、`Views/Controls/DownloadTasksPanel.cs`、`DownloadProgressRing.cs`、`DownloadSourceSettings.cs` | 已有任务面板、进度环、来源设置；Tasks Tab 由 `DownloadTaskList` 承载 |
| 其他已有优势（应保留） | `ChineseResourceName`、`LocalizedModCategory`（约 1592–1647 行，分类中文化映射）、`ResourceIconCache`、离线提示、中国大陆提示条、`MofuPager`、加载中遮罩 | 这些是 Mofumofu 本土化体验，改造时不能丢 |

### 3.2 Axolotl 有而 Mofumofu 目前没有的能力（明确缺口清单）

**A. 列表页**
1. 排序控件缺失：Mofumofu 资源列表只有固定 `index="downloads"` 浏览与 `relevance` 搜索，**无 UI 排序**（下载量/关注量/最新发布/最近更新/相关度等）。
2. 分类（category）facet 缺失：`LocalizedModCategory` 只把搜索返回的 categories 做中文展示，**不能按分类筛选**；`SearchPageAsync` 的 facets 无 `categories:<非加载器>`。
3. 环境 facet（client/server 支持）缺失；许可证/开源 facet 缺失。
4. 来源选择缺失：只能 Modrinth，无 CurseForge / 「全部来源」。
5. 已安装/已选过滤缺失：列表项不显示「已安装」徽章，也无法隐藏已安装项或隐藏已选项。
6. 多选/安装购物车缺失：浏览页只能逐项进详情再安装，没有全选、悬浮批量安装条、选择目标实例的 Browse 页头。
7. 卡片/行信息不足：无作者头像/组织、无发布日期/更新时间、无提供商徽章、无客户端/服务端环境标签、无 featured 横幅图；行布局只有一种，无紧凑/网格/画廊密度切换。
8. 筛选记忆/返回状态保持/URL 同步缺失（Avalonia 桌面端可用「记住上次筛选」替代 URL，但至少应有偏好持久化）。
9. 「谁依赖它」反查筛选缺失（`required_dependency_project_ids` 等依赖维度表达式）。
10. 多来源结果合并、按标题去重（Modrinth↔CurseForge 同项目）、单来源失败降级提示缺失。

**B. 详情页**
11. **无 Tab 结构**：现在是一个 `ResourceDetailPanel` 卡片，没有「下载 / 模组信息 / 依赖关系」分区。
12. **无 Gallery/截图**：未调用项目详情接口，项目 `gallery` 从未获取/展示。
13. **无更新日志（Changelog）**：`ModrinthVersion.Changelog` 已存在但 UI 未展示；无按版本时间线、无懒加载、无折叠（Expander）。
14. **无项目正文/长描述**：`ModrinthProject.Description` 是搜索用的一句话摘要，不是 `body`；无 Markdown 正文、无「展开全文」。
15. **无依赖星图/依赖树**：版本 `Dependencies` 仅被安装器消费（只取 required），未在详情页可视化；无「依赖 / 被依赖」方向、无环/缺失/可选/不兼容标记、无跳转到依赖项目。
16. 无项目元数据侧栏：发布时间、最近更新、许可证、客户端/服务端环境、分类、关注数、作者/组织、外部链接（Modrinth 页面、源码、Issue、Wiki 等）。
17. 无版本级能力：无版本筛选器（频道/游戏版本/加载器多选）、版本行点击不能看该版本 changelog、不能直接安装指定版本（只能从过滤后的列表选）、无「已安装/切换版本」状态、无正式版/测试版/内测版徽章与发布时间展示（仅有 `DateDisplay`）。
18. 无「已安装到哪些实例」指示与「切换版本/添加到其他实例」流程。
19. 无翻译（标题/简介/正文/changelog/gallery 字幕均无）。

**C. 安装/依赖**
20. 依赖只处理 required 且仅 mod：modpack/shader/resourcepack 不走 `DownloadWithDependenciesAsync`；无 optional / embedded / incompatible 处理。
21. 无安装前预览：不知道会装哪些依赖、哪些已安装、哪些不兼容。
22. 无冲突/不兼容检测：`ModrinthDependency.DependencyType == "incompatible"` 从未被消费；无「与已安装内容冲突」检查；无 `VersionConstraints` 解析。
23. 依赖版本解析较弱：`ResolveNewestVersionAsync` 只按 gameVersion+loader 取第一个有主文件的版本（按接口返回顺序，未必是 release 优先/按日期）；未按频道优先级排序；无 Quilt→Quilted Fabric API 替换；无 Iris→Sodium 修正。
24. 无安装队列/购物车/批量安装；无「安装计划」持久化/重试语义；依赖下载失败只记 `Warnings` 不阻断也不提示用户。
25. 无 CurseForge 浏览 → 自然也无 CF 依赖解析、CF 手动下载导入流程（Mofumofu 现有 CF 仅整合包级）。

**D. 任务与体验**
26. 任务面板无「来源/状态筛选」「需要处理（缺文件/手动下载）」「详情字段/复制诊断」等（可基于现有 `DownloadTaskService` 增强）。
27. 无列表搜索的 URL/持久化记忆、无「返回保留滚动位置」（桌面端可选）。

---

## 4. 实施建议（按优先级，面向 Mofumofu 现有架构）

> 约束提醒：Mofumofu 是 Avalonia 12.2 + code-behind 为主（`DownloadView.axaml` + `.axaml.cs`），新 UI 文案用 `L.T("Module.Key", "中文默认")` 从代码赋值，不改 `Localization/*.json`；尽量复用 `NekoCard`、`NekoInfoBar`、`NekoSideView`、`NekoTabControl`、`MofuPager` 的既有风格；不要为追 Axolotl 而删除现有 Minecraft/Java/Extension/Tasks 能力。

### 4.1 P0：资源列表页（Mod / Modpack / Shader / ResourcePack 共用）

**布局（保留 Mofumofu 侧栏 Tab，不改成网页三栏）**：
1. 面板顶部两行工具区（在现有 `Search` 行基础上扩展）：
   - 第一行：搜索框（占满）+ `来源` 下拉/胶囊（先只放 Modrinth；预留 CurseForge/全部）；
   - 第二行：`排序` ComboBox（相关度 / 下载量 / 关注量 / 最近更新 / 最新发布；各类型默认值：浏览=下载量，搜索=相关度）+ `筛选` 按钮（带已选数量角标）+ `每页` 选择（可选）+ 已选筛选 chips（点击 × 移除，带「清除全部」）；
   - 右侧/下方：`隐藏已安装`（ToggleSwitch/CheckBox）、`已选 N 项 · 安装` 悬浮/底部条（P1）。
2. 筛选面板：桌面端用可展开的右侧/弹出 `Flyout` 或工具条下 `Expander` 列表（对应 Axolotl `SearchSidebarFilter`）：
   - **分类**（按类型取 Modrinth 分类 tag：mod / shader / resourcepack / modpack 各自 categories；Mofumofu 已有 `LocalizedModCategory` 可直接作为选项中文名）；
   - **游戏版本**（可复用现有详情页 `DetailGameVersionSearch` 的多选交互）；
   - **加载器**（mod：fabric/forge/neoforge/quilt；modpack：fabric/forge/neoforge/quilt；shader：iris/optifine（可选）；resourcepack：不显示加载器筛选）；
   - **环境**（客户端/服务端，mod 与 modpack 可用；**注意**：Modrinth `/search` 的 facets 用 `categories` 只匹配 category 标签，环境维度是否能直接筛需实测确认——Axolotl 由自己的 `providers/modrinth.rs` 翻译筛选字段，本次未读到该文件；若 Modrinth 搜索不支持则先不做该 facet，或改为客户端本地过滤，但本地过滤会破坏总数/分页，不推荐）；
   - 高级：许可证/开源（可后置）。
3. 结果行升级（`ResourceRowTemplate`，保留 Ripple + 40×40 图标 + 下载/关注统计）：
   - 在名称后加**已安装徽章**（按项目 id/slug 对照实例内容；实例上下文存在时）；
   - 加**分类 chips**（最多 2–3 个，其余 +N）与**环境图标**（客户端/服务端）；
   - 简介保留 1–2 行；作者、下载、关注保留；增加「发布日期/最近更新」小字（`ModrinthProject` 目前只有 `date_created`，需要扩展模型接 `date_modified`/`published`/`updated` 字段——搜索响应本来就带，字段名以实测为准）；
   - 操作按钮保留「详情」；可加 quick install 图标按钮（P1）。
4. 分页保留 `MofuPager`；总数据 `TotalHits` 展示为「共 N 个」；错误/离线沿用 `OfflineHint` + Toast。

**逻辑（可直接用 C# 重写 `use-browse-search` 的骨架）**：
- 状态：`Query`、`SelectedFilters`（分类[]、游戏版本[]、加载器[]、环境[]）、`SortIndex`、`Page`、`PageSize`、`TotalHits`；任何筛选/排序/查询变化：`Page=1`、`SearchVersion++`、`CancellationTokenSource.Cancel()`；**200ms 防抖**后发请求；旧响应按版本号丢弃。
- `ModrinthResourceSearch` 扩展：`SearchPageAsync(query, projectType, gameVersions, loaders, categories, environment?, index, limit, offset)`；facets 组内 OR、组间 AND（保持现有实现）；`index` 允许 `relevance/downloads/follows/newest/updated`；**保留旧签名默认值**避免破坏现有调用与测试。
- 排序与浏览：搜索词为空时用 `index = 下载量`（与现 `BrowseAsync` 一致）；搜索非空且未手动改排序时 `relevance` 或保留当前选择（Axolotl：项目类型切换重置排序、清空 query）。
- 筛选记忆：把 `SelectedFilters/SortIndex/PageSize` 存 `LocalSettings`（按资源类型分键），下次进入恢复；「清除筛选」一键重置。

**验收**：搜索有结果/无结果/离线/超时四态正确；筛选变化回第 1 页；快速连续输入只发最后一次请求（200ms 防抖）；旧请求不覆盖新结果；分类中文化显示；分页总数与后端一致；现有四种资源类型与 Tasks/Java/Minecraft/Extension 不回归。

### 4.2 P0：DownloadView 详情页三 Tab 设计（核心交付）

**现状**：`DownloadDetailPage` → `ResourceDetailPanel`（单一卡片）。建议改成：顶部保留现有返回按钮 + `DetailPageTitle`；下方 `ResourceDetailPanel` 升级为「页头 + 子 Tab 条 + 内容区」：

```
┌──────────────────────────────────────────────────────────────────────┐
│ ← 返回   详情页标题                                                   │
│ ┌──────────────────────────────────────────────────────────────────┐ │
│ │ [图标 64]  项目标题（可选翻译开关）      [已安装✓ / 安装 / 切换版本] │ │
│ │           作者 · 下载 12.3M · 关注 4.5K · 分类 chips · 客户端/服务端 │ │
│ │           一句话简介                                              │ │
│ ├──────────────────────────────────────────────────────────────────┤ │
│ │  [ 下载 ]   [ 模组信息 ]   [ 依赖星图 ]        ← NekoTabControl/自绘 │ │
│ ├──────────────────────────────────────────────────────────────────┤ │
│ │  (当前 Tab 内容：左主区 + 右信息栏 或 单列)                        │ │
│ └──────────────────────────────────────────────────────────────────┘ │
└──────────────────────────────────────────────────────────────────────┘
```

**Tab 1「下载」（默认，保留并增强现有能力）**
- 左列（主）：
  - 目标实例 `DetailTargetCombo`（现有）；安装按钮 `DetailInstallButton` + 状态文本 `DetailStatusText`；
  - 版本筛选条：搜索框（现有 `DetailGameVersionSearch` + `DetailReleaseOnlyCheck`）可保留，另加**频道 chips**（正式版/测试版/内测版，多选，默认正式版；对应 `ModrinthVersion.VersionType`）与**加载器复选框**（现有 Fabric/Forge/NeoForge/Quilt；按项目类型精简：shader 可只留 Iris/OptiFine 或不显示，resourcepack 隐藏加载器组）；
  - 版本列表 `DetailVersionList`：每项从「名称 + meta + 类型 + 大小」升级为：版本名、`version_number`、频道徽章、发布时间、游戏版本标签（最多 3 个 + `+N`）、加载器标签、文件大小、**主文件文件名**；右侧操作：`安装`（未安装）/`切换到此版本`（已安装其他版本）/`已安装` 禁用态；点击条目展开该版本 `changelog` 摘要（或切到「模组信息」的日志区并定位版本——二选一，推荐行内展开小摘要 + 完整日志在 Tab 2）；
  - 依赖预览（P1）：版本列表下方/安装确认时展示 `必需依赖`、`可选依赖`、`不兼容` 计数与列表。
- 右列（信息栏，P1，可折叠）：`兼容性`（该版本支持的游戏版本范围、加载器）、`外部链接`（Modrinth 页面、源码、Issue、Wiki、Discord——来自项目详情 `source_url`/`issues_url`/`wiki_url`/`discord_url`）、`统计`（下载、关注、发布时间、最近更新）、`许可证`。
- **安装按钮行为**：选定版本（列表选中或默认最新兼容版本）→ 调现有安装路径；保持现有 mod 的 `DownloadWithDependenciesAsync` 行为并升级为「先解析依赖 → 展示确认（P1）→ 安装」。

**Tab 2「模组信息」（Gallery + Expander Changelog + 项目正文）**
- 数据获取：新增 `ModrinthResourceDownload.GetProjectAsync(projectId)`（或 `ModrinthResourceSearch.GetProjectAsync`）→ `GET /project/{projectId}`，反序列化扩展现有模型或新 DTO：`body`（Markdown）、`gallery`（`List<ModrinthGalleryImage>{url, raw_url, featured, title, description, ordering}`）、`published`、`updated`、`license{id,name,url}`、`client_side`、`server_side`、`source_url`、`issues_url`、`wiki_url`、`discord_url`、`donation_urls`（可选）、`categories`、`loaders`、`game_versions`、`follows`、`downloads`。加载中先复用列表的 `ModrinthProject` 摘要占位，详情到达后刷新。
- 子分区（用 `Expander`/`NekoCard` 或右列锚点，按 Mofumofu 组件适配）：
  1. **图库（Gallery）**：横向滚动缩略图条（16:9 圆角，`ScrollViewer Horizontal`）+ 点击看大图（可复用/新建图片查看弹层：上一张/下一张、Esc 关闭、显示 `title`/`description` 字幕）；若 gallery 为空则不显示该区块（Axolotl 无图时不显示 Gallery Tab）。建议实现为 Tab 2 内第一区块或独立子 Tab「截图」；**必须处理 `raw_url` 与 `url` 回退、图片加载失败占位**。
  2. **项目描述（正文）**：`body` Markdown 渲染（标题/列表/加粗/链接/代码/图片/表格；若 Mofumofu 已有 Markdown 控件则复用；长文默认折叠「展开全部/收起」）；同时把一句话简介保留在页头。
  3. **更新日志（Expander 列表）**：按版本倒序（`DatePublished` 降序）为每个版本生成一个 `Expander`：
     - Header：版本名 + `version_number` + 频道徽章 + 发布日期 +（若与当前选中/已安装版本一致，标「当前」/「已安装」）；
     - Content：`ModrinthVersion.Changelog` 的 Markdown 渲染（空则显示「该版本未提供更新日志」）；懒加载：仅当 Expander 展开且内容尚未渲染时构造（对应 `ResourceReleaseChangelog` 的 `lazy` + 可见性触发）；
     - 列表默认只渲染最近 N 个（如 10 个）版本，底部「加载更多版本」按钮 / 或直接复用已拉取的全部版本（Mofumofu 已一次拉全量 `/project/{id}/version`，无需分页；若版本很多可做「显示全部」）；
     - 可选「只看当前版本」「复制日志」；不启用翻译则不做翻译开关（P2）。
     - **数据零新增成本**：`Changelog` 字段已在 `ModrinthVersion` 上；只要 `GetVersionsAsync` 返回的 version 含 `changelog`（Modrinth 默认返回），即可直接展示；只有项目正文/gallery/日期/许可证需要新增 `/project/{id}` 请求。
  4. **（可选）标签与兼容信息**：客户端/服务端、支持的 MC 版本与加载器概览（可放右栏）。
- 空态：项目无 gallery 时隐藏图库；无 body 时显示「暂无简介」；所有版本 changelog 为空时显示「该项目未提供更新日志」；详情接口失败时保留摘要并给重试行，不阻塞「下载」Tab。

**Tab 3「依赖星图」（Dependency Star Map）**
- 目标：把 Modrinth 版本 `dependencies`（以及 P1 的已安装实例内容关系）以可视化星图/树展示，回答「装这个要装什么」「谁会被它需要」「哪些冲突」。
- **数据模型（一次解析，UI 多视图）**：
  - 根：当前选中版本（或最新匹配版本）。
  - 边：`dependency_type`：`required`（实线、必需，默认勾选安装）、`optional`（虚线、可选，默认不安装/可勾选）、`incompatible`（红色阻断/警告，不能同时装）、`embedded`（灰色「已内嵌」，不单独安装）；
  - 节点：项目（名称/图标/类型/来源/版本号/是否已安装/是否已在图中）；对 `project_id` 为空的依赖（只有 `version_id` 或 `file_name`）标为「未解析引用」；
  - 展开：根版本依赖若有 `version_id` 取该版本；否则用项目 + 目标实例 `gameVersion`/`loader` 解析最新兼容版本（复用升级后的版本解析：release>beta>alpha + 日期倒序）；递归深度上限 32（与 Axolotl 一致），`visitedProjects` 防环；记录 `cycle`、`depthExceeded`、`noCompatibleVersion`、`alreadyInstalled`、`duplicateProject`；
  - 反向：`requiredBy`（被依赖）在「安装前」阶段无法从 Modrinth 直接取得（Modrinth 无「反向依赖」接口）；Axolotl 用「浏览筛选 `required_dependency_project_ids=<id>`」查依赖它的项目。→ Mofumofu 可在星图里提供「查看依赖它的项目 →」按钮，跳到模组 Tab 并预置该筛选（或 P2 实现）；**不要伪造完整的反向依赖图**。已安装实例上下文下可用实例内容 `Dependency` 关系画 `requiredBy` 方向（与 Axolotl 实例依赖图一致）。
- **视图（对标 `DependencyGraphModal.vue`，Avalonia 可用 `Canvas` 自绘或 `ItemsControl` + `Canvas` 定位）**：
  - 两种模式切换：`关系图`（分层/力导向的节点-连线图）与 `依赖树`（缩进树，可展开/折叠；无需连线即可先上线）；
  - 方向切换：`依赖（requires）` / `被依赖（requiredBy）`（安装前默认「依赖」；实例内查看时默认「被依赖」——Axolotl 默认 `requiredBy`）；
  - 状态图例/筛选：必需、可选、不兼容、已内嵌、已安装、未解析、环、缺失/不兼容已安装项；
  - 交互：搜索高亮节点；节点点击 → 显示详情（名称、版本、类型、来源、安装状态、操作「安装此依赖」「打开项目」「在列表中查看」）；滚轮缩放（0.32–1.6）+ 拖动平移 + 「适应视图」；「只显示相关项 / 显示孤立项」；统计「N 项，M 条关系」；
  - 视觉风格（与 Mofumofu 融合）：深色 `NekoCard` 背景，节点用 228×76 圆角卡片（图标 28、名称、版本小字、状态色条），紧凑模式 48×48 仅图标（缩放 < 0.34 时切换，参考 `dependencyGraphNodeGeometry(zoom < 0.34)`）；边用贝塞尔/正交连线，必需=强调色实线、可选=虚线、不兼容=红色虚线、已内嵌=灰色点线；根节点居中/置顶高亮；环用回边或「环继续」标记；
  - 若首版时间紧：**先做依赖树 + 列表视图**（零布局成本、信息完整），关系图作为第二阶段增强；Tab 标题仍可叫「依赖星图」，但必须保证 `incompatible` 有明确红色警示、`optional` 可勾选、已安装项有标记。
- **与安装联动**：星图中勾选的依赖集合 → 安装确认（P1 的 `ContentInstallPreviewModal` 等价物）→ 一键安装根 + 选中依赖；`incompatible` 若已在实例中则禁用安装按钮并说明原因。
- **范围提示**：Axolotl 的 `DependencyGraphModal` 是「实例已装内容」的依赖关系分析（含 pack-managed / user-added / local discovered 所有权、disabled/missing/orphaned 状态、`requiredBy` 默认），而「项目详情页」的依赖展示主要是版本页的 `DependencyContext` enrich + 链接。Mofumofu 的「依赖星图」Tab 属于**两者融合**：安装前用 Modrinth 元数据可视化「要装什么」，安装后（可选）用实例内容关系可视化「谁依赖谁」；本报告建议先做安装前版本，API 与数据结构都已具备。

### 4.3 P0/P1：安装与依赖管线升级（与详情页配套）

**P0（小改动、高收益）**
1. `ModrinthResourceDownload` 增加 `GetProjectAsync` 与扩展 DTO（body/gallery/published/updated/license/client_side/server_side/链接）；新增 gallery 图片 DTO；保持现有 `ModrinthProject` 字段不变（向后兼容）。
2. `SearchPageAsync` 增加可选 `categories`（非加载器）参数并拼入 facets；增加 `index` 排序白名单映射；保持旧重载签名。
3. 详情页读取 `ModrinthVersion.Changelog`、`Dependencies` 展示；版本行显示频道/日期/游戏版本/加载器/大小；支持按版本安装（`_detailSelectedVersion` 已有，确认安装回调走版本 id）。
4. 依赖解析升级（C#）：新增 `ModrinthDependencyPlanner`（或扩展 `ModrinthResourceDownload`）：
   - 输入：根版本、目标实例 gameVersion/loader、已安装项目集合、是否包含可选；
   - 输出：`InstallPlan{root, required[], optional[], incompatible[], embedded[], skipped[]}`；
   - 频道优先级 release(0) < beta(1) < alpha(2)，再按日期降序；优先使用 `dependency.VersionId`（若指定）；否则按实例约束解析最新兼容版本；候选匹配：game_versions 包含实例版本、loaders 含实例加载器（Quilt 兼容 Fabric，参考 Axolotl `loaders_match`，具体别名表需自定）；
   - 环检测（递归栈）、深度上限 32、已安装检测（复用 `ModrinthUpdateChecker`/实例内容扫描的项目 id 或 hash 匹配——Mofumofu 已有 `GetVersionFilesByHashesAsync`）、跳过原因枚举；
   - `incompatible`：如果版本声明与已安装/计划内项目冲突 → 阻断并提示；至少把 `DependencyTypeDisplay == "不兼容"` 的依赖在预览中红色列出；
   - 修正表（可选）：Iris→Sodium 等已知缺失依赖（仅在确认 Modrinth 元数据仍缺失时加，注明可移除）。
5. 依赖下载：保留现有 BFS 下载，但改为消费 `InstallPlan`（安装 required + 用户勾选的 optional），失败写入结果并**反馈到 UI**（不再只藏在 Warnings）；下载进度用 `ModrinthDownloadProgress` 更新任务面板。

**P1**
6. 安装确认弹窗（Avalonia 自定义 Window 或页内浮层）：`已选内容`（可移除）、`必需依赖`（默认勾选）、`可选依赖`（默认不勾、可勾）、`已安装/已包含`（置灰）、`不兼容`（红）、`跳过`（附原因）；`全选/全不选`；确认后按计划安装。对应文案参考 §2.3(E)。
7. 版本解析统一：把 `ResolveNewestVersionAsync` 的「按接口顺序取第一个」改成「release>beta>alpha → 日期倒序」的 `GetLatestMatchingVersion`，与 Axolotl `getLatestMatchingInstallVersion` 对齐；并补单测。
8. 详情页「版本」区增加频道 chips + 加载器多选 + 游戏版本多选（现有复选框逻辑可扩展为三组筛选，并实时更新 `DetailVersionCountText`）；保留「正式版 only」作为频道 chips 的快捷方式或直接替换。
9. 版本页/详情页「已安装」识别：安装完成后即时刷新（现有安装回调可挂）；列表行/卡片显示已安装徽章。
10. 列表页多选 + 批量安装（可选）：复选框 + 底部操作条 → 解析各项目最新兼容版本 → 批量确认/安装；队列按项目去重、后选覆盖先选（Axolotl `Map<projectId, plan>` 语义）。

**P2（长期）**
11. CurseForge 浏览/搜索（见 4.4）；12. 筛选表达式语言（高级搜索）；13. 多来源合并与标题去重；14. 项目详情正文/日志翻译；15. 安装历史/回滚/备份管理（Mofumofu 已有部分备份工具可复用）；16. 实例内容依赖关系图（`requiredBy`/已装内容所有权/缺失/孤立）。

### 4.4 P2：CurseForge 支持（若要补齐来源）

- **先决条件**：Mofumofu 已有 CF API Key 设置（`SettingsView` + `LocalSettings`），但 API Key 的「能力状态」与「无 Key 降级」需要明确：`MissingKey` 时隐藏/禁用来源选择并显示引导文案，`Unauthorized` 时提示 Key 失效并可重新校验；不要把 Key 写日志。
- **Key 处理建议**（对齐 Axolotl）：优先级 = 用户设置 > 环境变量（如 `MOFUMOFU_CURSEFORGE_API_KEY`，命名自定）> 编译期注入；变更 Key 时递增 generation、重置未授权标志、清理/失效旧缓存；校验 Key 用最小请求（`/v1/mods/search?gameId=432&classId=6&pageSize=1`）；仅向官方 `api.curseforge.com` 发送 `x-api-key`，镜像/第三方路由不带敏感头。
- **搜索**：CF 搜索每页 ≤ 50；总数是估算（上限 10000），分页控件不能把 10000 当末页；CF 分类需 `curseforge_get_categories(class_id)`（classId 按内容类型映射）；CF 项目类型/加载器映射需要维护映射表（Axolotl `mapping.rs`/`selection/*`）。
- **下载降级**：CF 文件若无法直接取得 URL，需要「浏览器打开下载页 → 用户下载 → 选择本地文件/监控文件夹 → 校验（sha1/指纹）→ 导入实例」流程；至少提供 `Download in browser` + `Choose local file` 兜底，否则不建议开放 CF 安装。
- **取舍建议**：若目标只是让下载中心更完整，优先把 Modrinth 的列表/详情/依赖做深（P0/P1）；CF 浏览作为独立里程碑，避免在没有手动下载链路时上线。

### 4.5 任务中心（P1，低成本）

在现有 Tasks Tab / `DownloadTaskList` 上补：状态筛选（进行中/已完成/失败/需要处理）、来源显示、失败原因与重试、需要手动处理时的「打开下载页/选择本地文件」入口、任务详情（项目名/版本/文件名/大小/实例）、复制诊断（便于用户反馈）。这些都能从 `DownloadTaskService`/`DownloadTaskStore` 现有字段扩展，不需要新造体系。

---

## 5. 布局借鉴：如何把 Axolotl 的版式融进 Mofumofu（不丢现有能力）

| Axolotl 手法 | Mofumofu 落地方式 | 保留了 Mofumofu 什么 |
|---|---|---|
| 吸顶工具栏（项目类型 NavTabs + 搜索 + 实例/来源 + 排序/密度/分页 + 筛选行） | 保留 `NekoSideView` 左侧 8 个 Tab 作为一级导航；每个资源面板内部做「两行工具条」：搜索+来源 → 排序+筛选按钮+已选 chips；吸顶可用 Avalonia `ScrollViewer` 外固定工具条实现（现有面板已是「工具条 + 卡片列表 + 分页」三段式） | Minecraft/Java/Extension/Tasks 各 Tab 不动；Mod/Modpack/Shader/ResourcePack 四个面板共享同一套工具条组件/代码 |
| 左侧筛选 Sidebar（分类/环境/许可证/加载器/游戏版本，默认展开分类+环境+许可证） | 桌面端空间有限：用「筛选」按钮打开右侧 `Flyout`/抽屉，或工具条下可折叠 `Expander` 横排 chips；桌面宽屏（>1100px）可做「左筛选 + 中列表」两栏（复用现有 `NekoSideView` 收起/展开机制或简单 `Grid` 列）；记住上次展开状态 | 现有搜索框、离线提示、中国大陆提示条、MofuPager、Ripple 行、40px 图标、下载/关注统计、Details 按钮全部保留 |
| 四态结果区（离线/空/错误+重试/骨架） | 保留现有 `OfflineHint` + 加载遮罩；补「无结果」空态（带清除筛选按钮）与「请求失败」行内告警+重试；加载时保留旧结果并显示细进度条（避免列表闪烁） | 现有离线/重试逻辑、Toast 提示 |
| 卡片多布局（list/compact/grid/gallery） | 资源行默认「列表行」（现状），可选「紧凑/卡片」两种密度（P2）；**不必**做网页四布局；modpack/shader 可优先给「卡片」展示（图标 + 横幅 + 简介）以提升观感，同时保留列表切换 | 现有 `ResourceRowTemplate` 的结构与操作；不同资源类型仍走各自面板 |
| 详情页：页头 + NavTabs（描述/版本/日志/画廊）+ 右侧信息栏 | 详情页改为「页头（图标/标题/作者/统计/分类/环境/安装状态）+ 子 Tab（下载 / 模组信息 / 依赖星图）+ 可选右信息栏」；继续使用 `DownloadDetailPage` 的返回按钮、标题、`NekoCard` 视觉与 `DetailTargetCombo`；`NekoCard` 内套 `NekoTabControl`（Mofumofu 已有 `NekoTabControl`，Java 面板 `JavaVendorTabs` 在用） | 现有目标实例 ComboBox、安装按钮、游戏版本搜索/列表、加载器复选框、版本列表与加载/状态文本；Minecraft 安装面板 `MinecraftInstallPanel` 完全不动；返回逻辑不动 |
| Changelog 时间线（圆点 + 版本号 + 来源日期 + 正文 + Load more） | Tab 2 内用 `Expander` 列表：Header=版本号+频道徽章+日期，Content=Markdown 正文；默认展开最新/当前安装版本，其余折叠；懒渲染 | 详情页现有版本列表仍用于「下载」Tab；同一份 `_detailVersions` 数据同时驱动两处（无需重复请求） |
| Gallery 网格 + 灯箱 | Tab 2 顶部横向缩略图条（16:9，圆角）+ 点击弹层大图（左右/Esc/缩放/字幕）；无图不显示 | 现有图标缓存/图片加载器可复用（`ResourceIconCache` 异步加载的写法） |
| 依赖图（树/图双视图、双向切换、筛选、缩放、拖动、图例、统计） | Tab 3：首版「依赖树 + 依赖列表 + 图例 + 统计」；进阶用 `Canvas` 自绘分层图（节点卡片 228×76 或紧凑 48×48），缩放/拖动/适应视图/搜索/状态筛选；节点点击右侧显示详情与「安装此依赖/打开项目」 | 安装按钮与现有安装任务体系对接；不改变 Tasks Tab |
| 安装页头（已选 N 项、目标实例、进度、返回确认） | 列表页多选后底部浮条「已选 N 项 · 安装到 [实例]」；详情页页头右侧主按钮显示 安装/已安装/切换版本/安装中；离开有已选项时确认（可 P2） | 现有目标实例选择/安装状态文本 |
| 翻译开关（标题/简介/正文/日志/画廊字幕） | P2 可选；Mofumofu 已有中文资源名与分类中文化，若做翻译需独立设置项与并发/失败降级；先不做不影响主链路 | `ChineseResourceName`、`LocalizedModCategory` |

**视觉基调融合建议**：Axolotl 是网页 Tailwind 风格（大面积 surface token、圆角卡片、品牌渐变、贴纸式标签）；Mofumofu 的 NekoUI 已有自己的圆角/渐变/强调色/暗色主题。落地时只借「信息层级与分区」（页头→Tab→左主右辅；工具条→筛选→结果；统计前置、标签可点），配色/圆角/字体全部走 `Neko*` DynamicResource，不引入 Tailwind 视觉语言。

---

## 6. 数据与 API 映射（Mofumofu 实施清单）

| 需求 | Modrinth 接口/字段 | 现有 Mofumofu 模型 | 需新增/改动 |
|---|---|---|---|
| 列表搜索 + 排序 + 分类/环境筛选 | `GET /search?query=&facets=&index=&limit=&offset=`；facets `project_type`、`versions`、`categories`、`license`（环境见下方说明）；`index ∈ {relevance, downloads, follows, newest, updated}` | `ModrinthResourceSearch.SearchPageAsync/BrowseAsync`、`ModrinthProject` | 扩展可选 `categories` 参数与 `index` 白名单；扩展 `ModrinthProject` 读取 `date_modified`/`published`/`updated`、`client_side`/`server_side`、`license`、`author`/`organization`（按实际返回字段；搜索响应字段名实施前用一次真实请求核对）；**环境筛选**若 Modrinth 搜索 facets 不支持直接按 client/server 过滤，则先不做环境 facet，或改由 MofuCore 在结果上本地过滤（会破坏总数/分页，不推荐）；**不要凭本报告写死未核实的 facets** |
| 搜索分类选项 | `GET /tag/category`（按 project_type 分组）或 Modrinth `/tag/search`（Axolotl `tags` 来源） | 无（现仅本地 `LocalizedModCategory` 映射已知分类名） | 新增 tag 拉取 + 缓存（可随启动/首次进面板加载）；失败时降级为固定常用分类或隐藏分类筛选 |
| 详情：正文/画廊/日期/许可证/环境/链接 | `GET /project/{id}`：`body`、`gallery[]{url,raw_url,featured,title,description,ordering}`、`published`、`updated`、`license{id,name,url}`、`client_side`、`server_side`、`source_url`、`issues_url`、`wiki_url`、`discord_url`、`categories`、`loaders`、`game_versions`、`downloads`、`follows`、`status` | 无项目详情 DTO（仅 `ModrinthProject` 搜索摘要 + `GetProjectNameAsync` 取名称） | 新增 `ModrinthProjectDetail` DTO + `GetProjectAsync(projectId)`；详情页异步加载，缓存（按项目 id + 短 TTL），失败不阻塞下载 Tab |
| 版本列表 / 版本 changelog / 依赖 | `GET /project/{id}/version`：`changelog`、`version_type`、`date_published`、`game_versions`、`loaders`、`files[]`、`dependencies[]{project_id,version_id,file_name,dependency_type}` | `ModrinthVersion`、`ModrinthDependency` 已有完整字段，`GetVersionsAsync` 已返回 | 无需新接口；只需 UI 使用 `Changelog`/`Dependencies`/`VersionType`/`DatePublished`；依赖规划器消费 `Dependencies` |
| 单版本详情 | `GET /version/{id}` | `GetVersionAsync` 已有 | 复用 |
| 依赖项目名称/图标 | `GET /project/{id}` 单个；批量可用 `GET /projects?ids=[...]`（若可用，需实测核实） | 无批量项目取名称接口（`GetProjectNameAsync` 单个） | 新增批量 `GetProjectsAsync(ids)` 用于依赖星图节点名称与图标；失败则显示项目 id 占位；或复用搜索 facets 按 project_id 查询 |
| 已安装识别 | 本地实例内容（文件 hash → `/version_file/{hash}` 或本地记录） | `ModrinthUpdateChecker`、`GetVersionFilesByHashesAsync`、实例内容扫描 | 复用现有已安装记录/哈希识别；列表/详情/星图共享同一 `InstalledProjectSet` |
| 版本解析 | 无（本地算法） | `ResolveNewestVersionAsync`、详情过滤 | 新增 `GetLatestMatchingVersion`（频道优先 + 日期降序）与 `PlanDependencies` |
| CurseForge（P2） | `https://api.curseforge.com/v1/mods/search`、`/v1/mods/{id}`、`/v1/mods/{id}/files`、`/v1/categories`、`/v1/mods/{id}/files/{fileId}/download-url`；`x-api-key`；gameId=432；pageSize≤50 | `SettingsView` API Key、`CurseForgeBundleInstall` | 新增 CF 客户端/能力检测/缓存/限流、CF 项目→统一模型映射、手动下载导入链路 |

**关于「Mofumofu 现有 `ModrinthDependency` 已区分 4 种类型」**：这是本次调查的重要发现——`DependencyTypeDisplay` 已把 `required/optional/incompatible/embedded` 映射为「必需/可选/不兼容/内嵌」，说明底层模型已为依赖可视化与预览做好准备，主要工作在前端/视图层与规划器。

---

## 7. 验收标准与测试建议（供实施者/评审）

**列表页**
- [ ] 搜索 200ms 防抖；连续输入只落最后一次响应；切 Tab/关闭面板会取消在途请求；
- [ ] 分类/游戏版本/加载器（/环境如做）任一变化回第 1 页；清除筛选恢复默认；
- [ ] 排序切换生效且各排序顺序与接口一致；默认浏览=下载量、搜索=相关度；
- [ ] 无结果/离线/接口失败/重试四态可见且不崩；旧结果在新请求期间保持显示；
- [ ] 已安装徽章与「隐藏已安装」正确；分页总数/页码正确（Modrinth 精确总数）。

**详情页**
- [ ] 进入详情立即显示摘要与安装能力（下载 Tab 不等待详情接口）；详情接口返回后页头统计/分类/环境/链接/图库/正文补齐；详情接口失败有重试且不影响安装；
- [ ] Tab 切换保持状态（滚动位置/选中版本/展开的 Expander）；返回按钮回到原列表并保留筛选/页码/滚动位置（可选）；
- [ ] 图库：缩略图数量/顺序与 `ordering` 一致；无 `raw_url` 时回退 `url`；无图不显示图库；灯箱可左右切换/Esc 关闭/字幕正确；
- [ ] 更新日志：版本按日期倒序；每版一个 Expander；空 changelog 有占位；默认展开已安装/最新版本；长日志 Markdown 正确渲染且可滚动；
- [ ] 依赖星图：必需/可选/不兼容/内嵌四类边/节点样式区分；已安装节点有标记；环与深度上限不无限递归（用构造数据测试）；未解析依赖（仅 version_id）有占位；节点点击可看详情/跳转/安装；
- [ ] 版本筛选：频道 + 加载器 + 游戏版本组合过滤结果正确，计数实时更新；正式版/测试版/内测版徽章与日期显示正确。

**安装**
- [ ] 选版本安装：加载器/游戏版本不匹配的版本不可装或明确提示；已安装版本显示禁用/切换；
- [ ] 依赖计划：required 必装；optional 默认不装可勾选；incompatible 阻断并说明；embedded 不单独下载；已安装跳过并标原因；环/深度超限有 skipped 原因；
- [ ] 版本解析：release 优先于 beta 优先于 alpha，同频道取最新日期；无前缀指定时用实例 gameVersion/loader；Quilt 实例的 Fabric API 依赖替换（如实现）；
- [ ] 依赖下载失败反馈到 UI 与任务面板，可重试；不出现「界面显示安装成功但缺依赖」；
- [ ] 回归：现有 mod 直装、整合包 `ModrinthBundleInstall`、`MinecraftInstallPanel`、Java/Extension/Tasks 全部不变。

**测试实现建议**：MofuCore 的纯逻辑（排序/筛选参数拼装、版本解析、依赖规划/环检测/跳过原因）放 `MofuCore.Tests` 单测（无需网络，用构造的 `ModrinthVersion` 列表）；`Mofumofu.Launcher.Tests` 可用 Avalonia.Headless 对 DownloadView 做冒烟（进入详情、切 Tab、展开 Expander、空态）；接口层用本地 stub/测试 HTTP 或抽象 `ModrinthApiClient` 注入假响应，避免测试依赖真实网络。

---

## 8. 风险、限制与未验证项

1. **许可证**：Axolotl 为 GPL-3.0-only；本报告只建议借鉴交互与逻辑，不要复制代码/文案原文到 Mofumofu（报告中的中文文案为本次自拟）。
2. **未逐行阅读的模块**（报告中仅按命名/调用/少量 grep 描述，实施前如需可再核对）：`app-lib/src/resources/{plans,execution,catalog,service,installed,refresh}.rs`、`providers/{modrinth,curseforge}.rs`、`curseforge/{catalog,dto,mapping,modpack/*,selection/*,manual/*}.rs`、`content-install*.ts`、`ContentInstallPreviewModal.vue` 全文、`SundialCard.vue`、`use-app-server-browse.ts`、`VersionPage`/`VersionFilterControl`（来自 `@modrinth/ui` 包，未在本次 sparse 范围）、`CurseForge.vue` 专属详情、`Downloads.vue` 模板细节、`SearchSidebarFilter.vue`/`SearchFilterControl.vue`。
3. **Modrinth 搜索 facets 对「环境」「许可证」的支持方式**：Axolotl 由自己的 `providers/modrinth.rs` 翻译筛选字段；本次未读到该文件，因此 Mofumofu 直接调 Modrinth `/search` 时应先实测确认环境/许可证对应的 facets 名称（Modrinth 搜索通常支持 `categories:<loader>`、`versions:<gv>`、`project_type`、`license` 等；环境若不可筛则先不做该 facet）。**不要凭本报告直接写死未核实的 facets。**
4. **Modrinth 项目详情字段名**：`body`、`gallery[].raw_url` 等来自 Axolotl 的用法与 Labrinth 模型；Mofumofu 实现前用一次真实 `GET /project/{id}` 核对 JSON 字段拼写（如 `issues_url`/`wiki_url`/`source_url`/`discord_url`/`published`/`updated`/`license`/`client_side`/`server_side`）。
5. **反向依赖**：Modrinth 无「被谁依赖」接口；Axolotl 用搜索筛选 `required_dependency_project_ids`（其后端支持的表达式/参数）。Mofumofu 直连 Modrinth 时需走搜索 facet（若支持）或本地推导（依据已安装内容），否则星图「被依赖」方向仅对已安装实例有完整数据。
6. **CurseForge 条款与手动下载**：报告中对 CF 下载受限的判断基于 Axolotl 的降级设计（手动下载/浏览器打开）；具体 API 权限以 CurseForge 官方条款为准。
7. **时间盒**：本次为约 20 分钟的研究快照，重点覆盖 Browse / Project 详情 / 安装规划 / CF Key 处理；安装 job 执行细节、备份/回滚、内网镜像下载链路未展开。

---

## 附录 A：本次实际读取/检索的 Axolotl 文件（相对仓库根）

- 前端页面：`apps/app-frontend/src/pages/Browse.vue`、`pages/Downloads.vue`（消息表）、`pages/project/{Index,Description,Versions,Version,Changelog,Gallery}.vue`
- 前端组件：`apps/app-frontend/src/components/browse/`、`components/instance/dependencies/{DependencyGraphModal.vue,dependency-graph.ts}`、`components/ui/{ContentInstallPreviewModal,ResourceReleaseChangelog,ResourceDescription,TranslatedProjectDescription}.vue`、`components/ui/modal/{CurseForgeManualDownloadsModal,ModpackInstallModal,MissingModpackContentModal,ContentToggleDependenciesModal}.vue`
- 前端 helpers：`helpers/{project-gallery,resource-search-filter,resource-search-pages,browse-project-tabs}.ts` 等
- 共享 UI：`packages/ui/src/layouts/shared/browse-tab/{layout,sidebar,header,toolbar,types}.vue/ts`、`.../providers/browse-manager.ts`、`.../composables/{use-browse-search,install-logic}.ts`、`packages/ui/src/components/project/{ProjectCard,ProjectHeader,ProjectPageVersions,ProjectSidebar*}.vue`
- 前端 providers 仅列目录：`apps/app-frontend/src/providers/`（`content-install*.ts`、`content-selection*.ts`）
- Tauri 命令：`apps/app/src/api/{resources,curseforge,install}.rs`
- Rust：`packages/app-lib/src/resources/search.rs`（含合并/排序/排除/中文搜索/来源失败等函数）、`packages/app-lib/src/resources/cache/mod.rs`（常量/TTL）、`packages/app-lib/src/resources/plans.rs`（冲突/兼容检索）、`packages/app-lib/src/api/curseforge/{constants,auth,transport}.rs`、`api/curseforge/{preview,install/plan,install/dependencies}.rs`（检索）、`packages/content-management/src/{install,model}.rs`
- 目录清单（仅 `git ls-tree` 未读内容）：`apps/app-frontend/src/helpers/*`、`components/ui/*`、`packages/content-management/src/resources/*`、`packages/app-lib/src/install/*`、`api/curseforge/*`、`api/pack/*`、`packages/api-client/src/modules/*`

## 附录 B：Mofumofu 侧只读检查点（行号基于当前工作区状态，仅供定位）

- `Mofumofu.Launcher/Views/DownloadView.axaml`：54–116 行 `ResourceRowTemplate`；118–135 行 `ResourcePanelTemplate`；294–314 行 `NekoSideView` 8 个 Tab；497–620 行 `DownloadDetailPage` / `ResourceDetailPanel`；其余 Minecraft/Java/Extension/Tasks 面板。
- `Mofumofu.Launcher/Views/DownloadView.axaml.cs`：142/144 行 `_detailVersions`/`_detailProject`；1450–1520 行 `SearchResourcesAsync/CoreAsync`；1592–1647 行 `LocalizedModCategory`；1711–1794 行安装分发（mod→`DownloadWithDependenciesAsync`，整合包→`InstallModpackAsync`）；1925–1960 行 `OnOpenResourceDetailClick`；2031–2044 行 `LoadDetailVersionsAsync`；2116–2156 行详情游戏版本过滤。
- `MofuCore/Download/Modrinth/ModrinthResourceSearch.cs`：14–55 行 `ModrinthProject`；79–96 行 `ModrinthDependency`；98–140 行 `ModrinthVersion`；507–540 行 `SearchPageAsync`；542 行起 `BrowseAsync`。
- `MofuCore/Download/Modrinth/ModrinthResourceDownload.cs`：48–78 行 `GetVersionsAsync`；151–218 行 `DownloadWithDependenciesAsync`（只处理 `IsRequired`，BFS，`MaximumDependencyDepth`，失败进 `Warnings`）。
- `MofuCore/Download/Curseforge/CurseForgeBundleInstall.cs`（1124 行）、`CurseForgeBundleMake.cs`（226 行）、`Mofumofu.Launcher/Services/DownloadTaskService.cs`（753 行）等为现状对照。

---

*报告结束。临时克隆目录 `C:/Users/22907/AppData/Local/Temp/axolotl-ref` 已在完成研究后删除并验证不存在。*
