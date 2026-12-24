# 下载管线与高速下载器

> 对应 0.5.3 的下载管线检查与高速下载器接入。本文记录“下载是否真的下全了”这一问题的答案、
> 启动前校验与修复的调用顺序，以及每条文件下载链路接入 `FastDownloader` 的方式。

## 1. 完整性不变量

一次 Minecraft 版本安装或启动前补全，必须满足以下条件才算成功：

- **版本配置完整**：`inheritsFrom` 继承链每一级都有 `versions/<id>/<id>.json`，且继承链无环、层级不超过 8。
  缺失的父版本 JSON 会在 `VersionLoader` 读取之前从官方版本清单补回。
- **文件清单来自合并后的版本配置**：按当前 features 评估规则后，逐项确认提升库、客户端 JAR、
  资源索引、日志配置（`logging.client`）和 `assets/indexes/<id>.json` 中每个资源对象都在计划里。
- **不留静默漏洞**：资源索引缺 `objects` 表、对象缺 `hash` / `size`、日志配置缺 ID / URL、
  原生依赖源 jar 缺失都会明确报错，不再 `continue` / `return null` 静默跳过。
- **每个文件都按大小与 SHA-1 校验**：已有文件“存在且非空”不再算有效。
  同尺寸但哈希不符的损坏文件会被重新下载；校验失败的文件不会被当作完成。
- **安装后自检**：`InstallFromMetadataBytesAsync` 写完版本 JSON 之后，会对本次计划的全部文件再校验一遍，
  失败则抛 `安装完成后文件自检未通过（…）`，不再出现“安装成功但缺文件”的假成功。
- **补全后有界复查**：`MinecraftGameFileVerifier.VerifyAndRepairAsync` 最多 3 轮
  `FindMissingOrInvalidInstallationFilesAsync → RepairMissingLaunchFilesAsync → 再查`，仍不完整才失败。

### 1.1 启动前自检顺序（`MofuCore/Launch/GameLaunch.cs`）

`verifyFilesBeforeLaunch`（默认开启）为 true 时：

1. `EnsureVersionChainJsonAsync`：补回缺失的父版本配置。
2. `VersionLoader.LoadAsync`：读取并合并版本配置。
3. `RepairMissingLaunchFilesAsync`：补依赖库、客户端 JAR、资源索引、日志配置与资源对象。
4. `LibraryResolver.ResolveAsync`：现在只剩“计划内文件都存在”的正常路径，缺项会抛出带文件列表的异常。
5. 解压 natives、解析 Java、启动进程。

这条顺序确保以前“父版本 JSON 缺失 → `LoadAsync` 先失败 → 根本进不了补全”的情况也能自愈。
过滤条件、`java` 目录与 `natives` 的既有行为不变；不重写已有版本 JSON。

## 2. 校验与修复 API

| API | 作用 |
|---|---|
| `MinecraftDownload.FindMissingOrInvalidInstallationFilesAsync` | 只读盘点：返回缺失、尺寸不符或 SHA-1 不符的文件路径列表（含资源对象；资源索引无效时只报索引本身）。 |
| `MinecraftDownload.RepairMissingLaunchFilesAsync` | 只补缺失/无效的文件：先依赖库与客户端、资源索引、日志配置，再按索引补资源对象。失败信息区分「依赖文件」与「资源文件」。 |
| `MinecraftDownload.VerifyAndRepairAsync` / `MinecraftGameFileVerifier` | 补全并复查的公开入口（最多 3 轮）。 |
| `MinecraftDownload.InstallFromMetadataBytesAsync` | 新装完整流程末尾调用 `VerifyInstalledFilesAsync` 做安装后自检。 |

校验函数 `IsExistingLaunchFileValidAsync` 对 `expectedSize > 0` 与 `expectedSha1` 分别比较；
两者都缺的旧式 Maven 依赖仍保留“存在且非空”的兼容路径（不能因为老版本没有清单信息就把每次启动变成全量重下）。

## 3. 高速下载器（`MofuCore/FastDownloader.cs`）

`FastDownloadItem` 描述一个文件：`Url`、`TargetPath`、可选 `Size`、`Sha1`、`FallbackUrls`，
以及扩展的 `Sha256`、`Sha512`、`MaxBytes`、`GuardRedirects`。

- **分段并行**：文件大小 ≥ 8 MiB 且 `segments > 1` 时按 2–8 段 Range 下载，每段一个 `.partN` 文件，
  完成后顺序合并并删除分片；校验 `206`、`Content-Range` 起止和实际长度，服务器不支持 Range 时回退单连接。
- **断点续传**：单连接对已有目标发 `Range: bytes=existing-`，只在返回 `206` 时追加；
  `416` 会视作断点失效并重下。分段按 `.partN` 现有长度续传。
- **重试与换源**：每个 URL 最多 3 次（每次有 `NetworkDefaults.DownloadHttpTimeout` 的兜底超时与退避）；
  `FallbackUrls` 按顺序换源，换源前清除旧镜像的残留文件。
- **哈希与大小**：下载结束统一校验 `Size`、`Sha1`、`Sha256`、`Sha512`；校验失败属于 `DownloadValidationException`，
  会删除目标与分片后重试；网络类失败则保留半成品供下次续传。文件超过 `MaxBytes` 时中止并清理。
- **统一限速与暂停**：单连接与每个分片都使用 `DownloadSpeedLimiter` 的读配额；都经过 `PauseGate` 检查，
  `null` 时使用共享的 `DownloadPauseGate`。取消会回滚本次进度的正负值，保留断点。
- **重定向防护**：`GuardRedirects: true` 时用关闭自动重定向的 HttpClient，逐跳通过
  `ServerNetworkGuard.ValidatePublicHttpUrlAsync`（HTTPS、不允许回环/私网/DNS 解析到私网），最多 5 跳，并复制 Range 头。
- **进度**：`DownloadAllAsync` 聚合 `CompletedFiles / TotalFiles / ReceivedBytes / TotalBytes`；
  `DownloadFileAsync` 的 `onBytes` 回调按净增量汇报，失败/回退会扣回，不虚报 100%。

## 4. 接入范围

所有会出现在 `DownloadTaskService` 中的文件下载任务都经 FastDownloader 或其上层封装：

| 下载内容 | 入口 / 实现 |
|---|---|
| 原版安装、启动前补全 | `MinecraftDownload.DownloadToTemporaryAsync`（`FastDownloadItem` 带 Size/Sha1；外层保留来源回退与临时文件校验） |
| 加载器安装器（Fabric / Quilt / Forge / NeoForge / OptiFine） | `ModLoaderDownload.DownloadInstallerPayloadAsync`（临时文件 → 读入 → 仍做 ZIP 校验） |
| Java 运行时 | `JavaDownload.DownloadFileAsync`、`VendorJavaInstaller.DownloadAsync`（Size / SHA-1 / SHA-256） |
| Modrinth 资源、依赖、更新检查 | `ModrinthApiClient.DownloadToFileAsync`（`MaxBytes` + `GuardRedirects`，唯一临时文件后 Move） |
| Modrinth 整合包内文件 / Modrinth 更新包 | `ModrinthBundleInstall.DownloadToFileAsync`、`ModrinthResourceDownload`、`ModrinthUpdateChecker` |
| CurseForge 整合包文件 | `CurseForgeBundleInstall`（`MaxBytes` + `GuardRedirects`，临时文件后 Move） |
| 实例更新补库 | `InstanceUpdate`（主源 + `FallbackUrls`，Size / SHA-1） |
| Authlib 注入器 | `AuthlibAccountManage`（SHA-1 / SHA-256） |
| 服务端核心、服务端模组/文件 | `ServerDownload`（Size / SHA-1）、`ServerNetworkGuard.DownloadToFileAsync`（Terracotta / 通用服务端下载，`GuardRedirects`） |
| 插件商店资产 | `PluginStore`（仍是临时文件后 Move，外层再验哈希） |
| 启动器自动更新 | `GitHubUpdater.DownloadAsync`（`AssetSize` / SHA-256，失败清理 target 与分段） |

**不在 FastDownloader 范围**：版本清单/Modrinth API/账号资料等小型 JSON 元数据 GET（不是文件下载任务，
由 `DownloadSourceProvider` 各自带超时请求）；`ResourceIconCache`、`CoverCache`、`WallpaperThumbnails`、
`SkinAvatar` 等受限缓存缩略图；音乐播放器 `MusicPlayer.CacheRemoteAsync` 的边下边播缓存（本地流式缓存，
另有音频 MIME / 魔数 / 体积上限）；本地文件复制与压缩包解压不走网络。

## 5. 其他修复

- 实例页原版安装与加载器安装任务 `canPause: true` 却未传 `PauseGate`；现在与下载页一致下传 `installTask.Gate`，
  `ModLoaderInstaller` 一路传递到下载、安装器子进程前与阶段边界。
- `DownloadTaskService.TryCancel` 不再立即删除目录与下载线程抢跑：先延迟清理兜底，下载线程确认结束后立即清理。
- `DownloadTaskService.Persist` 串行化快照与保存，避免并发覆盖 `tasks.json`。
- 安装计划不再静默丢文件（见第 1 节）；`ExtractNativesAsync` 源 jar 缺失会明确失败。
- `DownloadStageAsync` 只留首条错误文本的行为本次未改（仍在全部任务结束后抛出），后续可继续做取消其余任务。

## 6. 测试

- `tests/MofuCore.Tests/FastDownloaderTests.cs`（9）：三种哈希 + 字节进度；8 MiB 分段与 Range 边界；单连接续传与
  Content-Range 起点不一致重下；MaxBytes 超限与清理；SHA-256 失败重试与清理；缺失 PauseGate 回退全局暂停；
  Guarded 重定向复制 Range；私网重定向被拒。
- `tests/MofuCore.Tests/InstallPipelineVerificationTests.cs`（3）：资源索引缺 objects/size、日志配置缺 URL 被拒；
  安装后可找到并补全资源对象。
- `tests/MofuCore.Tests/LaunchPipelineRepairTests.cs`（6）：继承 JSON 补全、环/深度上限、同尺寸错 SHA-1 重下、
  资源索引/日志/资源对象补全、资源索引对象缺 hash 被拒、本地有效依赖库无下载地址时仍通过盘点与校验。
- `tests/MofuCore.Tests/LaunchLibraryRepairTests.cs`（3）：Fabric 元数据、无缺文件 no-op、缺失下载明确报错。

## 7. 已知边界

- `FastDownloader` 默认使用静态 HttpClient；`ServerNetworkGuard` 旧的自定义 HttpClient 参数现在不参与实际传输，
  其公开直链调用方未依赖自定义 header/cookie/proxy。需要认证头的下载目前仍走原 GET。
- 分段下载需要声明大小（≥ 8 MiB）；未声明大小的安装器（loader/OptiFine）走单连接。
- 一个文件的外层重试（如 Modrinth 的 `MaxRetries`）与 FastDownloader 内部每 URL 3 次可能叠加；实际次数是两者之积。
- 分段续传依赖 `.partN`；多数调用使用 GUID 临时文件后 Move，所以重试通常从头下，在成功前不会破坏目标文件。
- 同目标/同实例的下载任务目前没有全局去重；并发触发同一安装仍需用户/调用方避免。
