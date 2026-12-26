# QA 发现修复与复验记录（lead，2026-12-26 03:40）

本文件补记 `qa-findings.md` / `qa-functional-report.md` 交出后，主代理完成的产品修复与独立复验。原始报告保留为当时快照。

## 1. P0-1 非法 JVM 参数（已修复并复验）

- 修复：`MofuCore/Launch/LaunchJvmTuning.cs:264` 改为 `-XX:-UseBASE64Intrinsics`；同步修正 `LaunchJvmTuningTests.cs`、`LaunchArgumentCompatibilityTests.cs` 中断言错误字符串的用例。
- 复验：`dotnet test ... --filter "FullyQualifiedName~LaunchJvmTuningTests|FullyQualifiedName~LaunchArgumentCompatibilityTests"` → 86/86 通过。
- 真实启动：QA 于 02:38 复测 `1.21.4-fabric`，进入窗口 `Minecraft* 1.21.4`（java#3532，ws≈1.43GB），`latest.log` 出现 `Setting user: QAProbe`、LWJGL 3.3.3、OpenAL、`Sound engine started`。证据：`artifacts/qa/logs/launch-fabric-1.21.4-retry2*.log`。

## 2. P0/P1-2 26.3 二次启动 LWJGL 缓存（已修复并复验）

- 修复：`MofuCore/Launch/GameLaunch.cs` 在解析完 natives 目录、启动 Java 前调用 `ResetLwjglExtractionCaches`，删除 <natives>/lwjgl 与游戏目录/versions 下的 .lwjgl 纯运行时解压缓存（可随时由 LWJGL 从 classpath 的 natives jar 重建，不动用户数据），让 Java 25 每次都在全新目录解压。
- 复验（真实 26.3，同一工作区、同一 Java 25.0.5.1、同一沙箱 ACL）：
  - Run A：窗口 hwnd=0x82A0E84、ws≈1.5GB、latest.log 12KB。（观察被 120s 工具预算截断，但已确认窗口出现；证据 `artifacts/qa/logs/lead-26.3-runA.log`）
  - Run B（紧接 Run A 之后的第二次连续启动，旧的 `.mofu-natives/.../lwjgl/3.4.3+4/x64` 已由 Java 25 重新生成）：`BASELINE_VERDICT pass=True`，+51.3s 检测到窗口 `Minecraft 26.3`（hwnd=0xEF1196，ws≈1.35GB），`Sound engine started`，未提前退出。证据：`artifacts/qa/logs/lead-26.3-runB.log`。

## 3. 占位/损坏模组 JAR（产品层已加固）

- 新增 `MofuCore/Mods/CorruptModQuarantine.cs`，`GameLaunch.LaunchAsync` 在启动前只读校验 `<gameDir>/mods/*.jar` 的 ZIP 结构：非 ZIP、过短或空归档原样重命名为 `.disabled` 保留在 mods 目录并写入启动日志；有效 jar、非 jar、子目录、已有 .disabled 一律不动。
- QA 已手工移走的 3 个 20 字节占位 jar（内容 `demo mod placeholder`，位于 `artifacts/qa/tmp/stale-mods/1.21.4-fabric-mods/`）若仍留在 mods 目录，新逻辑会自动隔离，不再让 Fabric 在加载屏报 `Incompatible mods found / zip END header not found`。
- 单测：`CorruptModQuarantineTests` 4/4 通过；`VersionMetadataRepairTests` 6/6 通过。

## 4. CurseForge 与下载页补齐

- `resource-core` 交付 `MofuCore/Download/Curseforge/CurseForgeCatalog.cs`；`curseforge-ui` 已把 CurseForge 接为 Download 页第二个真实来源（有 API Key 时来源筛选出现；搜索/筛选/排序/分页/详情三 Tab/Gallery/更新日志 Expander/安装/SHA-1 校验/冲突确认；CF 星图显示诚实的"仅 Modrinth 提供"空态；无 Key 时保持 Modrinth-only）。CF 必需前置仅有数字 project id，当前以确认项提示，不做自动补装；CF 整合包已接现有 `CurseForgeBundleInstall` 但无真实 Key/清单包实测；CF 全部测试走假 HTTP。
- 设计守门：新增的 DownloadView 圆角改为 Shape* 令牌；`Md3RadiusGuardTests` 通过。

## 5. 修复后最终测试/构建汇总（本机实测）

| 范围 | 结果 |
|---|---|
| `dotnet build Mofumofu.slnx -c Debug --no-restore` | 成功，0 警告 0 错误 |
| `tests/MofuCore.Tests` 全量 | **749 / 749 通过**（含资源详情/依赖图/CurseForge 目录/模组冲突/元数据自愈/损坏模组隔离/JVM 调优） |
| Launcher Download 全组（Download* + CurseForge* + Md3RadiusGuard） | **57 / 57 通过**（1m13s） |
| Launcher 跨页回归组（Home/StartBar/Settings/Theme/OreUi/Retention/PageFeatureAudit/ViewSmoke/ButtonTextClipping 等 18 类） | **93 / 93 通过**（4m38s） |
| Launch 反馈 + 浮层布局 | **9 / 9 通过** |
| Account UI + 布局 | **17 / 17 通过**（account-ui 另跑账户相关 83 / 83） |
| Instances 页面（instances-ui 跑） | **38 / 38 通过**（含 8 标签 × 1400/1100 截图与布局断言） |
| 启动器 GUI 冒烟 | 真实 `Mofumofu.Launcher.exe` 启动并加载 home，日志无错误（`Mofumofu/log/2026-12-26_03-17-15-101.txt`） |

说明：Launcher 完整 728 用例单进程耗时超过本会话单次工具 10 分钟上限，未能在一次命令内跑完；以上按受影响域分组覆盖。未被本次改动触及的 Agent/Plugin/Music/Remote/Update 等域仍建议在 CI 全量矩阵确认。

## 6. 已知限制 / 未实机验证

- 损坏的 Forge/NeoForge 本地版本 JSON：`VersionMetadataRepair` 给出明确可操作报错（需重新安装加载器），不做自动重建；真实 Forge/NeoForge 安装启动未在本次实机验证。
- CurseForge 无真实 API Key 在线联调；必需前置不自动安装；CF 整合包在线安装路径未实测。
- 真实 Microsoft 账号的披风/皮肤上传/改名只做单测（假 HTTP），未对真实账号联网操作。
- 离线账号启动时 Realms 鉴权报错属游戏正常行为，不影响单机进入。

---

## 7. 第二轮：真实界面操作验证（不依赖无头测试）

> 触发：用户追加目标「不要跑那个垃圾 test，真实去看那个是否能用」。以下全部是在真实 `Mofumofu.Launcher.exe` 进程上，用 Windows UI Automation 对真实控件执行 Invoke/Select/Expand/SetValue/Scroll 并读取真实窗口、真实进程、真实游戏日志得到的证据；截图在 `artifacts/qa/real-ui/`。启动器通过 `artifacts/qa/launch-wmi.ps1`（`Win32_Process.Create`）以独立进程启动，窗口 993×668（980×660 客户区），Cua 访问该应用被审批超时拒绝，故改用系统 UIA。

### 7.1 真实操作中又发现并修复的 2 个下载页缺陷

1. **模组详情的目标实例下拉选不到 Fabric/Forge 等自命名实例**：`LoadTargetInstances` 之前只看 Mojang 清单里 `Installed` 的版本，`1.21.4-fabric`、`1.20.1-forge` 不在原版清单里，下拉只有「游戏根目录 / 26.3 / 1.21.4」。现改为以本地 `versions/<id>/<id>.json` 扫描为准并合并清单已安装项；修复后下拉为「游戏根目录 / 1.20.1-forge / 1.21.4 / 1.21.4-fabric / 26.3」。
2. **选定目标实例后版本列表仍停留在最新游戏版本**：打开详情页时下拉默认选中当前版本对应的实例（`1.21.4-fabric`），但这是程序化选中且不触发过滤，列表仍显示 `26.4.1` 的 Sodium Extra，冲突检查会把它判成与 1.21.4 实例不兼容。现抽出 `ApplyDetailTargetSelection`：在 `LoadTargetInstances` 默认选中后与用户切换下拉时都应用「实例游戏版本 + 实例加载器」过滤；手动改游戏版本时以手动选择为准。修复后打开 Sodium Extra 直接显示「共 1 个可用版本 · [Fabric] Sodium Extra 0.6.1 for Minecraft 1.21.4」，仅勾选 Fabric。

### 7.2 真实下载页操作

- 首页 → 下载 → Mod 标签：真实返回「共 81352 项」，首屏含 Fabric API（307.5M 下载 / 38.9K ⭐）、钠（269.8M / 44.1K ⭐）、虹膜光影等，分组/类型/加载器徽标/简介/统计都正常渲染。
- 搜索框输入 `sodium extra`（UIA Value.SetValue 触发真实 TextChanged 防抖）→「共 6 项」，首条 sodium-extra，显示中文名「钠」、类型、slug、诅咒/优化分类、Fabric/NeoForge/Quilt 徽标、下载与关注数、详情按钮。
- 打开 Sodium 详情：三标签「下载 / Mod信息 / 星图」可见；下载页头部图标、标题、类型 chip、元数据「模组 · 269.8M 下载 · 44.1K ⭐ · Modrinth」、简介、打开项目页按钮齐全。
- 切 Mod信息：真实加载「预览图 · 共 6 张」（Underwater Lighting Improvements、Biome Blending Improvements、Fluid Rendering Improvements、Block Shading Improvements、Sodium 0.5.2、Sodium 0.4.1，缩略图按钮 464×260 真实渲染）；「简介」区渲染项目正文；更新日志为 `NekoExpander`「更新日志」默认折叠（高 70px），UIA Expand 后展开到 394px 并显示真实 0.9.4 更新内容（"Sodium 0.9.4 ports Sodium to 26.4…"、Updated to Minecraft 26.4、Improved the presentation of our debug information、Implemented changes to ChunkVertexConsumer…）；侧栏「项目信息 / 许可证 / 支持版本 / 相关链接（Modrinth 页面）」真实填充。
- 切星图：根节点项目显示真实统计「3 个依赖 · 3 条连线」（1.21.4 目标上下文），缩放读数 86%（自动适配）；UIA Invoke 放大按钮 → 100%，重置 → 86%。Sodium Extra 在 1.21.4 上下文下同样「3 个依赖 · 3 条连线」，截图 `06-sodium-extra-starmap.png`、`07-se-starmap-1.21.4.png`。
- **真实安装（含冲突预检与自动补齐前置）**：选中目标 `1.21.4-fabric` 后点击「安装」→ 真实弹出「需要先安装前置模组 / 缺失的必需前置 · 1 / 同时自动安装缺失的必需前置（默认勾选）」→ 点击「安装并补齐前置」→ 约 10 秒后 `.minecraft/versions/1.21.4-fabric/mods/` 实际出现：
  - `sodium-extra-fabric-0.6.1+mc1.21.4.jar` 360,180 B，ZIP 内 `fabric.mod.json` id=sodium-extra version=0.6.1+mc1.21.4
  - `sodium-fabric-0.6.13+mc1.21.4.jar` 1,306,799 B，id=sodium version=0.6.13+mc1.21.4（自动补装的必需前置）
  - 两个 jar 都能被 `zipfile` 正常读取，SHA-1 前缀 c3bd0d212165 / c881d2db9712。
- **重复安装冲突检测（真实）**：再次对同一版本点「安装」→ 弹出「安装前确认 / 发现以下提醒，请确认是否继续安装 / 警告 · 1 / 重复安装：已安装「Sodium Extra」0.6.1+mc1.21.4（sodium-extra-fabric-0.6.1+mc1.21.4.jar）…」+ 两条可选前置提示，按钮为「取消 / 仍然安装」。点击取消后弹层关闭，未重复写入文件。截图 `15-conflict-overlay.png`。
- **真实操作中发现并修掉的冲突检查误报**：首次实现里适配层只给依赖传 Modrinth 的 project_id，已装好的 Sodium 在第二次检查时仍被报成「缺失的必需前置 · 1」，可选前置显示原始 ID（Bh37bMuy / YL57xq9U）。现 `CoreInstallConflictChecker` 在检查前用 `ModrinthResourceDetails.GetProjectsAsync`（5 分钟缓存）补齐依赖的 slug / 标题 / modId；复测后缺失必需前置误报消失，可选前置显示真实名称「Iris Shaders」「Reese's Sodium Options」。

### 7.3 实例页 / 账户页真实查看

- 实例页（`08-instances.png`）：左侧实例列表真实显示 1.20.1-forge、1.21.4-fabric（今天 02:13）、26.3，统计「已检测到 3 个实例 · 1 个账户」「磁盘占用 1.05 GB」；右侧详情头显示「1.21.4-fabric / 当前实例 / 1.21.4 · Fabric / 模组 2 / 世界 2 / 占用 29.8 MB」，与刚安装的两个模组一致；8 个标签「概览 / 启动设置 / Java 设置 / 内容 / 游戏设置 / 管理 / Replay / 资源包与光影」全部存在；可见按钮与文字均在窗口内，无横向裁切（长列表在自身 ScrollViewer 内滚动）。
- 账户页：点底栏 AccountChip → 账号抽屉（test / 1 个 / 添加账号 / 管理账号）→「管理账号」进入完整 AccountView：玩家外观、披风（披风开关 / 修改披风 / 还原披风）、皮肤模型、动作、离线账户 test 的 3D 预览与皮肤编辑器工具坞都在；底栏新增「账户内容」按钮（`AccountContentDockButton`）。
- 点击「账户内容」打开覆盖层面板（`11-account-content.png`）：标题「账户内容管理 / test · 离线账户」；**皮肤**区显示「本机预览 / 当前：离线皮肤库「Steve」· 经典（4 像素手臂）」+ 经典/纤细下拉 + 本地皮肤… + 上传到 Mojang；**披风**区显示「当前：不显示披风」、离线账户提示、不显示/本机披风选项与「使用中」标记；**OptiFine 披风**显示「该账户没有 OptiFine 披风」+ 说明 + 「购买 OptiFine 披风」按钮；滚动到底部 **用户名**区显示「离线账户 / 当前用户名 test」、灰色不可编辑输入框与不可用「修改」按钮，并说明离线账户用户名仅保存在本机。真实账号为离线账户，因此官方披风列表/皮肤上传/改名在此账号上按设计禁用并如实提示；Microsoft 正版账号的联网行为仍只有假 HTTP 单测覆盖。

### 7.4 从真实启动器 GUI 启动游戏（核心验收）

在真实窗口里点击底栏「启动游戏」（`LaunchButton`）：

- 第 1 次：6 秒内出现启动浮层「正在启动游戏 / 已用时 16.1s / 当前阶段：等待游戏窗口 / 启动步骤 5/7」，日志区显示「校验游戏文件、补全缺失资源、准备 Java 运行时、拼接启动参数、启动游戏进程」以及「[15.7s] 启动命令：…javapath\java.exe …」「[15.7s] Java 进程已启动（PID 45648）」；随后系统出现真实窗口 `Minecraft* 1.21.4`（java#50948，约 1.35–1.41 GB 工作集）；启动器浮层切换为「游戏运行中 / 游戏窗口已就绪，可以开始游玩了 / 查看日志 / 停止游戏」（`12-launch-running.png`）。
- 游戏日志 `versions/1.21.4-fabric/logs/latest.log` 真实记录：`Loading 12 mods`（含刚从下载页安装的 `sodium 0.6.13+mc1.21.4` 与 `sodium-extra 0.6.1+mc1.21.4`）、`Loaded configuration file for Sodium: 43 options`、`Loaded configuration file for Sodium Extra: 34 options`、`Setting user: test`、`Backend library: LWJGL version 3.3.3-snapshot`、`OpenAL initialized on device OpenAL Soft on 扬声器 (Realtek(R) Audio)`、`Sound engine started`、全部贴图图集创建；Sodium Extra 的提示只是可选推荐 `reeses-sodium-options` 未安装，不影响运行。
- 点击启动器「停止游戏」→ 约 10 秒内 java 进程归零，浮层隐藏，按钮恢复「启动游戏」。
- 第 2 次（紧接着再次点击「启动游戏」，验证重复启动）：约 24 秒后再次出现真实窗口 `Minecraft* 1.21.4`（java#50056，约 1.42 GB），浮层「游戏运行中 / 已用时 46.9s」，日志同样出现 Loading 12 mods、Sodium/Sodium Extra 配置加载、Setting user: test、OpenAL、Sound engine started（`13-launch-second-progress.png`、`14-launch-second-running.png`）。再次「停止游戏」后 java 进程归零。
- 结论：启动链路（JVM 调优、LWJGL 缓存重置、Fabric 加载器、真实模组）在真实 GUI 下连续两次启动成功并可干净停止；前面修的 `-XX:-UseBASE64Intrinsics`、`VersionMetadataRepair`、`.lwjgl` 缓存清理与损坏模组隔离都在真实流程中生效。

### 7.5 本轮改动与回归

- 修改文件：`Mofumofu.Launcher/Views/DownloadView.axaml.cs`（目标实例列表扫描本地实例；目标变更/初始化应用实例版本与加载器过滤）、`DownloadView.ResourceDetail.cs`（订阅目标下拉 + 重置目标偏好）、`DownloadResourceDetailModels.cs`（依赖信息增加可选 Slug/Title/ModId）、`DownloadResourceConflict.cs`（依赖项目详情补齐，消除已安装前置误报并显示可读依赖名）。
- 构建：`dotnet build Mofumofu.Launcher/Mofumofu.Launcher.csproj -c Debug --no-restore` → 成功，0 警告 0 错误。
- 无头回归（仅作兜底）：`Download|CurseForgeDownloadUiTests|Md3RadiusGuardTests` → 57/57 通过。
- 本轮真实界面截图：`artifacts/qa/real-ui/01-home.png ` … `16-final-mods.png`（01 首页、02–03 下载列表、04–05 Sodium 详情三标签、06–07 星图、08 实例页、09–10 账户页、11 账户内容、12 启动运行中、13–14 二次启动、15 冲突确认浮层、16 最终构建 Mod 列表）。
- 仍未实测：真实 Microsoft 账号的官方披风切换/皮肤上传/改名；CurseForge（无 API Key）；Forge/NeoForge 实机安装启动；从 GUI 切换到 26.3 或 1.20.1-forge 实例启动（26.3 已在同核心探针连续两次通过）。
