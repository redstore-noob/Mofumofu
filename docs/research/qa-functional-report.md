# QA 功能验证报告（Mofumofu Launcher · 24.12 验收）

- 验证人：qa-verify（独立 QA；未修改任何产品源码/测试/AGENTS.md/README/CONTRIBUTING/Localization，未 git commit）
- 时间：2026-12-26 01:46 – 02:46（Asia/Shanghai）
- 工作区：`C:\Users\22907\Documents\Mofumofu`（HEAD `ba3e7c8` + 队友未提交改动，期间持续变化）
- 证据目录：`artifacts/qa/`（`logs/` 原始日志、`results/` TRX、`screenshots/instances/` 16 张实例页无头截图、`tmp/` 临时数据与备份）；探针工程：`C:\Users\22907\AppData\Local\Temp\mofu-qa-probe`（ProjectReference → `MofuCore/MofuCore.csproj`，含 `launch` / `repair` / `download` 三种模式）
- 紧急缺陷记录：`docs/research/qa-findings.md`（含时间线与修复建议）

## 0. 结论速览

| 验证域 | 结论 | 关键事实 |
|---|---|---|
| 真实启动基线（26.3） | ⚠️ 条件通过（沙箱内首次可启动，复用缓存后必崩） | 清掉 `versions/26.3/.lwjgl` 后第 3 次真实启动成功：窗口 `Minecraft 26.3`、ws≈1.6GB、日志完整；但随后再次启动崩溃于 LWJGL 原生库加载（见 §2）。当前工作区已把残留 `.lwjgl` 移走，下一次 26.3 启动可成功一次。 |
| 启动失败修复（1.21.4-fabric / example.invalid） | ✅ 通过 | `VersionMetadataRepair` 自动重建 `1.21.4-fabric` + `1.21.4`，保留 `.corrupt.bak`；自动下载 88 个依赖库 + 182 个资源文件（270 个，约 67s）；不再报「主机不在允许列表」。 |
| 1.21.4-fabric 真实启动（端到端） | ✅ 通过（修复 2 个阻塞后） | ① `-XX:UseBASE64Intrinsics=false` 非法 JVM 参数 → 已由队友改为 `-XX:-UseBASE64Intrinsics`；② 实例 `mods/` 里 3 个 20 字节占位 jar 导致 Fabric 「Incompatible mods」→ QA 移入 `artifacts/qa/tmp/stale-mods/`。之后真实启动到 `Minecraft* 1.21.4` 窗口（Fabric Loader 0.16.9、LWJGL 3.3.3-snapshot、OpenAL、贴图图集、ws≈1.43GB），`TryStopGame` 可停止且无残留 java。 |
| 真实下载（Modrinth） | ✅ 通过 | fabric-api 2,149,128B/3.6s；sodium 1,306,799B/1.0s；iris 2,682,702B + 自动依赖 sodium 1,306,799B/2.3s；SHA-1 校验通过、0 warnings、0 failures。另官方客户端 jar 1.21.4.jar 28,335,587B SHA-1 `a7e5a602…` 与 Mojang 元数据一致。 |
| 单元测试（MofuCore.Tests） | ✅ 749/749 通过 | 修复 JVM 参数后重跑：0 失败 0 跳过，1m02s；TRX `artifacts/qa/results/qa-core-tests-final.trx`。 |
| 启动器无头 UI / 账号测试（聚焦） | ⚠️ 33/34 通过，剩 1 个新截图测试失败 | 首轮 95/99（4 失败均为测试与实现文案/时序）；队友更新后账号 2 项与详情 2 项已通过；最新 02:45 一轮唯一失败：`DownloadResourceDetailTests.Captures_detail_tabs_at_wide_and_narrow_sizes`（`DownloadDetailTab missing at 1400x900`，新加截图用例，疑在制品/时序问题，需负责队友确认）。 |
| 启动器 GUI 实机 | ⛔ 未验证 | 未打开真实 `Mofumofu.Launcher.exe` GUI 手工点按；仅无头 UI + 探针调用同上 `MofuCore` 启动 API。 |

## 1. 真实启动基线：Minecraft 26.3

**方法**：探针 `launch 26.3 <live .minecraft> <观察秒数> 2048` 调用 `MofuCore.Launch.GameLaunch.Shared.LaunchAsync(MinecraftLaunchOptions{ VersionId="26.3", Account=OfflineAccount.Create("QAProbe"), MinimumMemoryMb=1024, MaximumMemoryMb=2048, WindowWidth=854, WindowHeight=480, LogCallback, GameOutputCallback })`。启动前 `tasklist` 确认无 `Mofumofu.Launcher.exe`/java 进程。观察 `MinecraftLaunchResult.IsRunning/HasExited/Pid/Process.MainWindowHandle`、新窗口枚举、`versions/26.3/logs/latest.log` 与游戏 stdout/stderr；结束时 `GameLaunch.Shared.TryStopGame()` → `WaitForExitAsync(15s)`。

**第一次（01:50:22–01:52:06）— 失败**（`artifacts/qa/logs/baseline-26.3*.log`）：
- `LaunchAsync` 耗时 86,754ms：系统仅有 Java 21，而 26.3 需要 Java 25 → 自动下载 Microsoft OpenJDK `25.0.5.1+2-LTS` 到 `.minecraft/runtime/java-runtime-epsilon`（约 47s，真实可用）。
- Java 进程 PID 36468 启动；约 15s 后退出：`ExitCode=-3`、`ExitKind=ApplicationError`。游戏 stderr：`Failed to extract lwjgl library` → `Failed to find an appropriate directory to extract the native library`；`[LWJGL] Platform/architecture mismatch ... Platform available on classpath: windows/arm64`；最终 `UnsatisfiedLinkError: Failed to locate library: lwjgl.dll`；崩溃报告 `versions/26.3/crash-reports/crash-2026-12-26_01.52.04-client.txt`。

**第三次（02:03:51–02:06:58）— 成功**（`baseline-26.3-run3*.log`；此前把 12-05 遗留的 `versions/26.3/.lwjgl` 移到 `artifacts/qa/tmp/stale-caches/`）：
- `LaunchAsync RETURNED after 37160ms`，`Pid=23336`、`RequiredJava=25`、`NativeDir=...\.minecraft\.mofu-natives\26.3-5d805a7cfe680236`，`IsRunning=True`。
- 心跳：ws 97MB → 461MB → 585MB → 1347MB → 1801MB；`+131460ms` 出现真实窗口 `hwnd=0x180A96 title="Minecraft 26.3"`（java#23336，ws≈1.57GB）。
- `versions/26.3/logs/latest.log` 重写为 6264B；含 `OpenAL initialized on device OpenAL Soft on 扬声器 (Realtek(R) Audio)`、`Sound engine started`、`Created: 2048x2048x4 minecraft:textures/atlas/blocks.png-atlas` 等真实运行日志；stdout 65 行。
- 说明：该轮探针在读取被游戏占用的 `latest.log` 时自身抛 `IOException`，未执行到 `TryStopGame`；随后 `java` 进程已不在（探针退出导致子进程结束）。这是探针缺陷，不是产品失败；后续已修复为共享读（`FileShare.ReadWrite`），但未再复测停止路径（26.3）。

**第四次（02:10:55–02:12:28）— 再次失败**（`baseline-26.3-run4*.log`）：第 3 次在 `versions/26.3/.lwjgl/3.4.3+4/x64` 新解压的 DLL 已存在；`LaunchAsync` 66,974ms，`+84679ms` 早退 `ExitCode=-3`，`gameOutTotal=262`，同样 LWJGL 错误，无窗口。

**根因（详见 `docs/research/qa-findings.md` P0/P1-2）**：26.3 新清单把 `-Dorg.lwjgl.system.SharedLibraryExtractPath=${natives_directory}/lwjgl` 传给游戏；启动器把 10 个 DLL 预解压到 `.mofu-natives/26.3-5d805a7cfe680236/lwjgl/3.4.3+4/x64/`。LWJGL 3.4.3 `SharedLibraryLoader` 对该目录的**已存在** DLL 先查 `Files.isWritable`；本机自动下载的 Java 25 对工作区/沙箱 ACL 下已存在文件返回 false（Java 21 返回 true；`System.load` 本身成功，实测见 `artifacts/qa/tmp/TestLoad.java`）。于是 override 目录永远被跳过；回退到子进程 cwd=`versions/26.3` 下的 `.lwjgl`：不存在 → 新解压并成功（第 3 次）；已存在 → 同样 isWritable=false → 失败（第 1、4 次）。直跑调试日志 `artifacts/qa/logs/lwjgl-debug-direct.log` 明确显示 `The path ...\.mofu-natives\26.3-...\lwjgl\3.4.3+4\x64 is not accessible. Trying other paths.` 后从 cwd `.\.lwjgl` 成功加载。此问题在**正常用户会话**（非本沙箱 token）可能不复现，但在当前机器/当前工作区由代理会话启动时是可复现的。**建议 lead 修复/规避**：启动前清空 `%natives_directory%/lwjgl` 子目录（或每次启动指向全新空目录），不要复用已有 DLL；至少把 `.mofu-natives/26.3-*/lwjgl` 与 `versions/26.3/.lwjgl` 视为一次性缓存。

**当前工作区遗留**：`versions/26.3/.lwjgl`（第 3 次新生成的）与 12-05 旧缓存都已移入 `artifacts/qa/tmp/stale-caches/`；仓库根的 `.lwjgl` 与 `logs`（调试直跑产物）移入 `artifacts/qa/tmp/lwjgl-fresh-debug`、`artifacts/qa/tmp/debug-root-logs`。`.mofu-natives` 未动。**因此现在从本环境启动 26.3 会像第 3 次一样首次成功**；但若再启动第二次，会复现第 4 次失败，直到产品层处理该缓存问题。

## 2. 启动失败修复（VersionMetadataRepair 接入 GameLaunch）

### 2.1 离线隔离副本（直接调用 `VersionMetadataRepair.RepairAsync`）— ✅
- 把真实 `.minecraft/versions/{1.21.4,1.21.4-fabric}/*.json` 原始损坏文件复制到 `artifacts/qa/tmp/repair-probe/versions/`，运行探针 `repair <dir> 1.21.4-fabric`（`artifacts/qa/logs/repair-probe.log`）。
- 结果：`Repaired=True RebuiltVersions=[1.21.4-fabric, 1.21.4]`，耗时 7,747ms（含 Mojang/Fabric 网络请求）。日志依次：`检测到本地版本配置损坏：1.21.4-fabric（downloads.client 指向不可信地址：下载地址主机不在允许列表：https://example.invalid/client.jar），正在从官方元数据重建…` → `已从官方元数据重建版本配置：1.21.4-fabric` → 对 `1.21.4` 同样两行。
- 产物：`1.21.4-fabric.json` 3527B（`id=1.21.4-fabric`、`inheritsFrom=1.21.4`、`mainClass=net.fabricmc.loader.impl.launch.knot.KnotClient`、8 个库含 `net.fabricmc:fabric-loader:0.16.9`；无 `example.invalid`、无全零 SHA-1）；`1.21.4.json` 61448B（官方原版清单，113 库）。
- 备份：`1.21.4-fabric.json.corrupt.bak` 329B、`1.21.4.json.corrupt.bak` 250B，均为原始占位 JSON。

### 2.2 经真实 `GameLaunch.Shared.LaunchAsync("1.21.4-fabric")` 的接入链路 — ✅
运行记录 `artifacts/qa/logs/launch-fabric-1.21.4.log`（02:13:22–02:14:30）：
1. 02:13:24.705 / 02:13:27.229：`LaunchAsync` 内部自动触发 `VersionMetadataRepair`，对 `1.21.4-fabric` 与父版本 `1.21.4` 各打印「检测到…损坏 → 已从官方元数据重建」，02:13:30.271 `已重建 2 个本地版本配置：1.21.4-fabric、1.21.4`。真实 `.minecraft` 已就地修复，备份存在：`versions/1.21.4/1.21.4.json.corrupt.bak`、`versions/1.21.4-fabric/1.21.4-fabric.json.corrupt.bak`。
2. 02:13:31–02:13:55：`正在补全 88 个缺失的依赖文件…` → `已补全 88 个缺失的依赖文件。`（23.6s）。
3. 02:14:20–02:14:30：`正在补全 182 个缺失的资源文件…` → `已补全 182 个缺失的资源文件。`（10s）；02:14:30 `启动前已补全 270 个缺失的依赖文件。`
4. 落盘核对：`versions/1.21.4/1.21.4.jar` 28,335,587B，SHA-1 `a7e5a6024bfd3cd614625aa05629adf760020304` 与官方元数据一致；`libraries/` 157MB，含 `fabric-loader-0.16.9.jar`、`intermediary-1.21.4.jar`；`assets/` 610MB、`assets/objects` 5475 个文件、assetIndex `19`（`6f042af9…19.json`）；总计 1.21.4 客户端 + 88 库 + 182 资源 ≈ 67s 下载完成（网络：Mojang 官方源直连）。
5. 结论：**允许列表失败已消除**；启动推进到 JVM 参数校验阶段（随后被 §3 的 P0-1 挡住）。

## 3. 1.21.4-fabric 端到端真实启动

### 3.1 第一次真实启动（02:13:22–02:14:40，修复前）— ❌ 非法 JVM 参数（P0-1）
- `LaunchAsync RETURNED after 74550ms`，`Pid=43712`、`RequiredJava=21`、`NativeDir=...\.mofu-natives\1.21.4-fabric-1f78cf82cdac5972`；随后 `GAME EXITED EARLY at +75733ms: ExitCode=1 ExitKind=JvmError`，`gameOutTotal=3 (stderr=3)`，无窗口无 `latest.log`。游戏 stderr（`launch-fabric-1.21.4-game-stdio.log`）：
  ```
  ERR Missing +/- setting for VM option 'UseBASE64Intrinsics=false'
  ERR Error: Could not create the Java Virtual Machine.
  ERR Error: A fatal exception has occurred. Program will exit.
  ```
- 根因：`MofuCore/Launch/LaunchJvmTuning.cs:264` 生成 `-XX:UseBASE64Intrinsics=false`（正确写法 `-XX:-UseBASE64Intrinsics`）；Java 21.0.12.1 命中 `ShouldDisableBase64Intrinsics`（< 21.0.13.1），而 26.3 用 Java 25.0.5.1 不命中所以没暴露。实测 Java 21/25 均拒绝 `=false` 形式、接受 `-XX:-UseBASE64Intrinsics`。`qa-findings.md` 02:17 记录后，队友已于约 02:30 将源码改为 `arguments.Add("-XX:-UseBASE64Intrinsics")`（02:30 核对 `LaunchJvmTuning.cs:262-265`）；`MofuCore.Tests` 从 745 增至 749 且全绿（旧测试曾断言错误字符串，故未能拦截）。

### 3.2 第二次真实启动（02:30:37–02:33:05，JVM 参数修复后）— ⚠️ 被实例内占位 mod 挡住
- 探针重编译后 `LaunchAsync RETURNED after 49164ms`，`Pid=32456`；游戏真实启动：`[02:32:23] [main/INFO]: Loading Minecraft 1.21.4 with Fabric Loader 0.16.9`；随后 `[main/ERROR]: Incompatible mods found!` / `ModResolutionException: Mod discovery failed!`，三次 `java.util.zip.ZipException: zip END header not found`，对象为 `versions/1.21.4-fabric/mods/lithium-fabric-0.14.0.jar`、`sodium-fabric-0.6.0.jar`、`iris-fabric-1.8.0.jar`。窗口 `Fabric Loader 0.16.9`（错误界面）。证据：`launch-fabric-1.21.4-retry*.log`。
- 核查：这三个 jar 均为 **20 字节**、内容 `demo mod placeholder`、SHA-1 同为 `69c04f9128e91a7b758e46351889fa89fa048185`、mtime 2026-12-06 10:52（与损坏 JSON 同一批演示占位数据）。**不是启动器 bug**，但意味着现成 demo 实例 `1.21.4-fabric` 在任何启动器下都无法带着这三个文件启动。已移入 `artifacts/qa/tmp/stale-mods/1.21.4-fabric-mods/` 并清理旧 `.fabric` 缓存（`versions/1.21.4-fabric/mods/` 现为空）。若需要「带 mod 的 Fabric 实例」，请放入真实 mod jar（例如用 §4 验证过的 fabric-api/sodium/iris 0.119.4/0.6.13/1.8.8 真实文件替换）。

### 3.3 第三次真实启动（02:34:38–02:38:27，清掉占位 mod 后）— ✅ 成功
证据：`artifacts/qa/logs/launch-fabric-1.21.4-retry2*.log`、`versions/1.21.4-fabric/logs/latest.log`。
- `LaunchAsync RETURNED after 55002ms`，`Pid=40048`、`RequiredJava=21`、`NativeDir=...\.mofu-natives\1.21.4-fabric-1f78cf82cdac5972`，`IsRunning=True`。
- 游戏输出：`[02:36:50] Loading Minecraft 1.21.4 with Fabric Loader 0.16.9` → `[02:37:36] Setting user: QAProbe` → `[02:37:37] Backend library: LWJGL version 3.3.3-snapshot` → `[02:37:46] OpenAL initialized on device OpenAL Soft on 扬声器 (Realtek(R) Audio)` → `Sound engine started` → `blocks.png-atlas`、`armor_trims.png-atlas` 等全部贴图图集创建（stdout 31 行）。
- 真实窗口：`java#3532 hwnd=0xB802A2 title="Minecraft* 1.21.4" ws=1434MB`（`new windows started near launch`）。
- 停止：`GameLaunch.Shared.TryStopGame()` 返回 True → `WaitForExitAsync` 完成；1.5s 后 `java processes: <none>`；`GameLaunch.Current=null`、`IsGameRunning=False`。
- 探针 `BASELINE_VERDICT` 仍为 `pass=False` 的唯一原因：它检查 `result.Process.MainWindowHandle`，而 `Pid=40048` 是 Oracle `javapath\java.exe` 包装进程（ws≈9MB），真正承载窗口的是其子进程 `java#3532`（ws≈1434MB）；`sawWindow=False` 属探针判据问题，不是产品失败。
- **附带观察（建议 lead 评估）**：使用系统 `C:\Program Files\Common Files\Oracle\Java\javapath\java.exe` 时 `MinecraftLaunchResult.Process/Pid` 指向包装 stub，`MainWindowHandle` 恒为 0；若启动器 UI/实例页用 `result.Process` 判定窗口或退出，会拿不到真实游戏窗口。手动停止时记录 `ExitCode=1 ExitKind=ApplicationError StoppedManually=True`（强制结束树导致）；若 UI 把非正常退出提示为崩溃，建议在 `StoppedManually` 时归类为 Normal/手动停止。

## 4. 真实网络下载（Modrinth，经 MofuCore.Download.Modrinth）

命令：探针 `download artifacts/qa/tmp/modrinth-download fabric-api sodium iris`（`gameVersion=1.21.4, loader=fabric`；`GetVersionsForComboAsync` → `DownloadWithDependenciesAsync(includeDependencies:true)`）。日志 `artifacts/qa/logs/modrinth-download.log`，耗时 02:16:31–02:16:41。

| 项目 | 选中版本 | 文件 | 大小（声明=实际） | 实测耗时 | 实测 SHA-1 | 依赖 |
|---|---|---|---|---|---|---|
| fabric-api | `p96k10UR` / 0.119.4+1.21.4 | `fabric-api-0.119.4+1.21.4.jar` | 2,149,128B | 3,613ms | `1c7871b6af04edc8b8f0dbad12606d67f6118a11` | 无 |
| sodium | `c3YkZvne` / mc1.21.4-0.6.13-fabric | `sodium-fabric-0.6.13+mc1.21.4.jar` | 1,306,799B | 1,028ms | `c881d2db971207c396b5629632437f1520c0c478` | 无 |
| iris | `Ca054sTe` / 1.8.8+1.21.4-fabric | `iris-fabric-1.8.8+mc1.21.4.jar` | 2,682,702B | 2,253ms（含依赖） | `54f7ab6450530bdca2ba44887b53458f78a256ef` | 自动下载 `sodium-fabric-0.6.13+mc1.21.4.jar` 1,306,799B（dep=True，同 SHA-1） |

- `DOWNLOAD_VERDICT failures=0`；各项目 `warnings=0`；`DownloadVersionFileAsync` 内部在返回前做 SHA-1 校验（不匹配会删除并抛错），三项目均返回成功；文件落盘 `artifacts/qa/tmp/modrinth-download/<project>/`。
- 额外真实下载证据（来自 §2 的启动补全）：Mojang 官方 `1.21.4.jar` 28,335,587B + 88 库 + 182 资源，全部由 `MinecraftDownload` 下载并校验。

## 5. 自动化测试结果

### 5.1 MofuCore.Tests（全量）— ✅
- 首轮（02:18:13–02:20:20，JVM 修复前）：`失败: 0，通过: 745，已跳过: 0，总计: 745`，1m30s；日志 `artifacts/qa/logs/core-tests.console.log`，TRX `artifacts/qa/results/qa-core-tests.trx`。
- 终轮（02:38:41–02:39:59，含队友 JVM 修复及新增测试）：**`失败: 0，通过: 749，已跳过: 0，总计: 749`，1m02s**；日志 `artifacts/qa/logs/core-tests-final.console.log`，TRX `artifacts/qa/results/qa-core-tests-final.trx`。
- 覆盖含：`VersionMetadataRepairTests`（6 facts）、`LaunchJvmTuningTests`、`LaunchArgumentCompatibilityTests`、`LaunchPipelineRepairTests`、`LaunchLibraryRepairTests`、`ModConflict*`、`DependencyGraphTests`、`ResourceDetailsTests`、`CurseForgeCatalogTests` 等。
- 备注：首轮全绿时 `LaunchJvmTuningTests.cs:197` 与 `LaunchArgumentCompatibilityTests.cs:575` 断言的是非法字符串 `-XX:UseBASE64Intrinsics=false`，因此单测无法发现 P0-1；修复后测试已同步更新。

### 5.2 启动器聚焦无头 UI / 账号 / 实例 / 下载详情测试
命令：`dotnet test tests/Mofumofu.Launcher.Tests/Mofumofu.Launcher.Tests.csproj -c Debug --filter "FullyQualifiedName~DownloadDetailPageTests|~DownloadResourceDetailTests|~InstancesLayoutTests|~LaunchOverlayLayoutTests|~AccountManagementServiceTests|~AccountManagementViewTests|~AccountViewLayoutTests|~InstancesManageTabTests"`。

**首轮（02:23:54–02:27:30）：99 总计 / 95 通过 / 4 失败**（`artifacts/qa/results/qa-launcher-focused.trx`、`artifacts/qa/logs/launcher-focused-tests.log`）：
1. `AccountManagementViewTests.Username_change_success_updates_account_settings_game_state_and_ui` — `状态提示不可见：text=用户名已修改为「MofuNew8c329649」; box=; requests=2`（文案已设置但 `ContentUsernameStatusText.IsVisible=false`）；02:28 单跑仍复现（`…MofuNew7a3fd9a4`）。
2. `AccountManagementViewTests.Upload_official_skin_failure_shows_message_and_keeps_current_preview` — 期望 `"本机自定义皮肤"`，实际 `"当前：本机自定义皮肤（仅启动器预览） · 经典（4 像素手臂）"`；02:28 仍复现。
3. `DownloadResourceDetailTests.Mod_info_tab_shows_icon_fallback_when_gallery_is_empty_or_images_fail` — 期望含 `"暂未提供更新日志"`，实际 `"所选版本没有提供更新日志"`。
4. `DownloadResourceDetailTests.Detail_page_exposes_download_info_and_starmap_tabs_and_switches_without_losing_state` — 第 472 行 `Assert.Contains("2", "共 1 个可用版本")` 失败（期望 2 个可选版本，实际只列出 1 个）。

**队友更新后的复测**：
- 02:28:21–02:30:07：`AccountManagementViewTests|DownloadResourceDetailTests` → 26 总计 / 24 通过 / 2 失败（失败 3、4 已修；剩失败 1、2）。
- 02:42:25–02:45:12（`AccountManagementViewTests|DownloadResourceDetailTests|LaunchOverlayLayoutTests|InstancesLayoutTests`）：**34 总计 / 33 通过 / 1 失败**（`artifacts/qa/results/qa-launcher-rerun3.trx`、`logs/launcher-rerun3.log`）。账号 2 项已随 `AccountView.Content.cs`（02:32）与测试更新而通过；失败 3、4 已通过。
- 当前唯一失败：`DownloadResourceDetailTests.Captures_detail_tabs_at_wide_and_narrow_sizes`（新加的截图导出用例，约 02:27 后加入，失败于 `tests/Mofumofu.Launcher.Tests/DownloadResourceDetailTests.cs:1219`）：`DownloadDetailTab missing at 1400x900: attached=System.Func'1[System.Boolean], tabs=3, panel=True, pageVisible=True`。疑似新用例的「等待标签完成挂载」时序/查找逻辑问题或详情页标签挂载缺陷；**该文件 02:27 后仍在被队友修改，结论以最终版为准**。
- 构建插曲（非产品缺陷）：02:23 首次构建时 `DownloadResourceDetailTests.cs` 引用尚未加入的 `StarMapView.ToScreen`（队友约 02:23:11 补上）导致 CS1061 两处；02:40 一轮遇 MSBuild 文件占用 `MSB3021/MSB3027`（并发构建锁），等待后重试成功。均无需产品修改。

**无头截图**：设置 `MOFU_INSTANCES_SHOTS=<dir>` 运行 `InstancesLayoutTests`，产出 16 张 PNG（8 个标签 × 1400×900 / 1100×720），位于 `artifacts/qa/screenshots/instances/instances-after-{1400,1100}-tab{0..7}-*.png`（overview/launch/java/content/game/manage/replay/packs）。该用例 `EveryTabRendersItsPanelWithoutHorizontalOverflowAtWideAndNarrowSizes` 在 02:24、02:43 两轮均通过（八个标签在宽窄窗口均渲染、无横向溢出、无控件越界）。未逐张人工目检所有截图；如需可用图片查看器复核 `artifacts/qa/screenshots/instances/`。

### 5.3 未运行/未覆盖
- 未跑 `Mofumofu.Launcher.Tests` 全量（只跑上述 8 个类；其余 UI/性能测试未纳入）。
- 未启动真实启动器 GUI（`Mofumofu.Launcher.exe`）做下载页/实例页/账号页/启动遮罩的实机截图与鼠标操作；相关 UI 结论仅来自无头测试与源码布局断言。
- 未验证 `1.21.4`（纯原版）与 `1.20.1-forge`（损坏 JSON 应给可操作报错而非允许列表；单测覆盖 `Corrupt_forge_instance_reports_actionable_error...`）；未进入存档/联机测试；账号/披风仅单测（假 HTTP），未用真实 Microsoft 账号联网验证。

## 6. 关键证据文件索引（相对 `artifacts/qa/`）

- `logs/baseline-26.3.log`、`baseline-26.3-run3*.log`、`baseline-26.3-run4*.log` — 26.3 三次探针启动（失败/成功/再失败）的完整时间线。
- `logs/lwjgl-debug-direct.log` — cwd=仓库根、带 `-Dorg.lwjgl.util.Debug=true -Dorg.lwjgl.util.DebugLoader=true` 直跑的游戏输出，定位 isWritable/回退路径。
- `logs/repair-probe.log` — 隔离副本自愈结果。
- `logs/launch-fabric-1.21.4.log`（修复 JVM 前）、`launch-fabric-1.21.4-retry*.log`（JVM 修复后遇占位 mod；清掉后成功）— Fabric 三次真实启动。
- `logs/modrinth-download.log` — 真实 Modrinth 下载与 SHA-1。
- `logs/core-tests*.console.log`、`logs/launcher-focused-tests.log`、`launcher-rerun*.log` — 测试输出；`results/*.trx` — 机器可读结果。
- `tmp/TestLoad.java` — Java 21/25 `Files.isWritable` 与 `System.load` 对照；`tmp/stale-caches/` — 移走的 `.lwjgl` 旧/新缓存；`tmp/stale-mods/1.21.4-fabric-mods/` — 移走的 3 个 20B 占位 mod；`tmp/repair-probe/` — 隔离自愈目录；`tmp/modrinth-download/` — 下载文件；`tmp/launch-fabric-cmd.txt`、`rerun-26.3-cmd.txt` — 导出的真实启动命令行。
- `screenshots/instances/*.png` — 16 张实例页无头截图。

## 7. 给 lead 的待办/建议（按优先级）

1. **【高】26.3 原生库缓存复用缺陷**（§1）：在本机沙箱/工作区 ACL 下，Java 25 `Files.isWritable` 对已存在 DLL 返回 false，导致 LWJGL 3.4.3 拒绝 `.mofu-natives/26.3-*/lwjgl/3.4.3+4/x64` 与 cwd `.lwjgl`，第二次启动必崩。建议启动前清空 `%natives_directory%/lwjgl`（以及游戏 cwd 下的 `.lwjgl`）或使用每次唯一的空解压目录；若不做产品改动，演示 26.3 前务必删除/移动 `versions/26.3/.lwjgl`（当前已由 QA 移走，能成功一次）并知晓第二次会失败。
2. **【高】清理/替换 `1.21.4-fabric` demo 实例里的 3 个 20 字节占位 mod**（§3.2）：已由 QA 移到 `artifacts/qa/tmp/stale-mods/`；如果验收需要「带 mod 的 Fabric 实例」，请放入真实 mod（fabric-api 0.119.4、sodium 0.6.13、iris 1.8.8 已下载验证）。否则 Fabric 会报 `Incompatible mods found` 并停在 `Fabric Loader 0.16.9` 错误窗口。
3. **【中】新截图测试 `Captures_detail_tabs_at_wide_and_narrow_sizes` 仍失败**（§5.2，`DownloadResourceDetailTests.cs:1219`，`DownloadDetailTab missing at 1400x900`）；在制品由负责队友处理后请重跑该文件确认。
4. **【中】`MinecraftLaunchResult.Process/Pid` 在系统 Oracle javapath 下指向包装 stub**（§3.3）：真实游戏窗口/大内存进程是子进程；`MainWindowHandle` 检测、退出码/退出类型（手动停止记为 `ExitKind=ApplicationError`）可能受影响，请评估是否用 Job 对象/进程树或 `StoppedManually` 修正归类。
5. **【低】每次启动重复下载/解压 Java 25**（`qa-findings.md` 其他观察）：确认 `JavaRuntimeLocator` 对 `.minecraft/runtime/java-runtime-epsilon` 的检测，排除真实启动器每次启动 26.3 都重新获取运行时的性能问题（探针基目录在 Temp，可能仅为探针环境差异）。
6. **【低】`-XX:-UseBASE64Intrinsics` 修复已生效**（§3.1）：请确认 `LaunchJvmTuningTests`/`LaunchArgumentCompatibilityTests` 已改为断言正确形式（当前 749 全绿说明已同步）；建议再加一条真实 JVM 冒烟或参数语法校验，避免同类「布尔开关写法」回归。
