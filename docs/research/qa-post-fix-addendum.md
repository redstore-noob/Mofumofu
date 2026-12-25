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
