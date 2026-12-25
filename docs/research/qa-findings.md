# QA 阶段性发现（紧急，供 lead 修复）

> 由 qa-verify 于 2026-12-26 02:17 记录；**02:46 状态更新**：完整报告已写入 `docs/research/qa-functional-report.md`。
> - **P0-1（`-XX:UseBASE64Intrinsics=false`）已由队友修复**：`MofuCore/Launch/LaunchJvmTuning.cs:264` 已改为 `arguments.Add("-XX:-UseBASE64Intrinsics")`（02:30 核对）；`MofuCore.Tests` 重跑 749/749 通过。复测：1.21.4-fabric 真实启动已越过 JVM 参数阶段。
> - **1.21.4-fabric 端到端已实测成功**（02:38，清掉占位 mod 后）：窗口 `Minecraft* 1.21.4`，Fabric Loader 0.16.9 + LWJGL 3.3.3-snapshot + OpenAL + 贴图图集，ws≈1.43GB；`TryStopGame` 后无残留 java。
> - **新增 P1-3（非产品 bug）**：`versions/1.21.4-fabric/mods/` 里原有 3 个 20 字节 `demo mod placeholder`（`iris-fabric-1.8.0.jar`、`lithium-fabric-0.14.0.jar`、`sodium-fabric-0.6.0.jar`）会让 Fabric 报 `Incompatible mods found`；已由 QA 移入 `artifacts/qa/tmp/stale-mods/1.21.4-fabric-mods/`（mods 现为空）。
> - **P0/P1-2（26.3 二次启动 LWJGL 崩溃）仍未在源码层修复**；QA 已把 `versions/26.3/.lwjgl` 移到 `artifacts/qa/tmp/stale-caches/`，当前可首次成功，第二次仍会复现。
> - 最新测试：`MofuCore.Tests` 749/749；启动器聚焦无头测试 33/34，唯一失败为新加截图用例 `DownloadResourceDetailTests.Captures_detail_tabs_at_wide_and_narrow_sizes`（`DownloadDetailTab missing at 1400x900`，`DownloadResourceDetailTests.cs:1219`）。

以下为 02:17 原始记录（保留用于追溯；P0-1 已修复）。

> 完整报告见 `docs/research/qa-functional-report.md`。本文件只列会阻塞验收的缺陷与证据。

## P0-1 · Java 21 实例启动失败：`LaunchJvmTuning` 生成了非法 JVM 参数 `-XX:UseBASE64Intrinsics=false`

- **位置**：`MofuCore/Launch/LaunchJvmTuning.cs:264`（commit 3ba4e3e 引入）
  ```csharp
  if (ShouldDisableBase64Intrinsics(runtime))
  {
      arguments.Add("-XX:UseBASE64Intrinsics=false");   // ← 非法布尔开关：缺 +/-
  }
  ```
- **现象**：真实 `1.21.4-fabric` 实例经 `GameLaunch.Shared.LaunchAsync` 启动，版本 JSON 自愈、缺失依赖下载全部成功后，Java 进程立即退出：
  ```
  ERR Missing +/- setting for VM option 'UseBASE64Intrinsics=false'
  ERR Error: Could not create the Java Virtual Machine.
  ERR Error: A fatal exception has occurred. Program will exit.
  ```
  探针记录：`LaunchAsync RETURNED after 74550ms ... IsRunning=True`，随后 `GAME EXITED EARLY at +75733ms: ExitCode=1 ExitKind=JvmError`，`gameOutTotal=3 (stderr=3)`，无窗口、无 latest.log。日志：`artifacts/qa/logs/launch-fabric-1.21.4.log`、`artifacts/qa/logs/launch-fabric-1.21.4-game-stdio.log`。
- **触发条件**：实际选中的 JVM 为 x64 且版本命中 `ShouldDisableBase64Intrinsics` 矩阵。本机系统 Java 为 `21.0.12.1`（< 21.0.13.1 → 命中），因此所有走系统 Java 21 的实例（1.21.4、1.21.4-fabric 等）都会启动失败；`26.3` 用自动下载的 Java `25.0.5.1`（不小于 25.0.5.1 → 不命中）所以未触发。
- **实测**（同一台机）：
  ```
  java -XX:UseBASE64Intrinsics=false -version   → Missing +/- setting for VM option 'UseBASE64Intrinsics=false' / Error: Could not create the Java Virtual Machine.
  java -XX:-UseBASE64Intrinsics -version        → java version "21.0.12.1" ...（正常）
  自动下载的 java 25.0.5.1 同样拒绝 "=false" 形式，接受 "-XX:-UseBASE64Intrinsics"
  ```
- **修复建议**：改为 `"-XX:-UseBASE64Intrinsics"`（与官方 1.21.4 清单里的写法一致；Fabric 启动命令行里已从清单带入 `-XX:-UseBASE64Intrinsics`，所以本缺陷纯属调优层重复生成错误参数）。同时更新断言了错误字符串的测试：`tests/MofuCore.Tests/LaunchJvmTuningTests.cs:197`、`tests/MofuCore.Tests/LaunchArgumentCompatibilityTests.cs:575`（`LaunchJvmTuningTests.cs:248` 已断言正确形式 `-XX:UseBASE64Intrinsics=false` 不出现，说明测试本身自相矛盾）。

## P0/P1-2 · 26.3 首次可启动、第二次启动崩溃（LWJGL 原生库缓存 + Java 25 `Files.isWritable` 在沙箱 ACL 下为 false）

- **现象（真实 26.3 实例，经 `GameLaunch.Shared.LaunchAsync`）**：
  - 第 1 次探针启动（01:50）：崩溃。——当时 `versions/26.3/.lwjgl`（2026-12-05 遗留）与 `.mofu-natives/26.3-5d805a7cfe680236/lwjgl/3.4.3+4/x64/*.dll`（2026-11-29 遗留）已存在。
  - 把 `versions/26.3/.lwjgl` 移到备份后第 2 次尝试（02:02，观察 22s 太短，游戏仍在加载，不算失败）；第 3 次（02:04，观察 150s）：**启动成功**，窗口 `hwnd=0x180A96 title="Minecraft 26.3"` 在探针开始后 +131.5s 出现，ws≈1.57–1.8GB，OpenAL 初始化、音效引擎启动、全部贴图图集创建，`latest.log` 6264B；游戏真实运行。证据：`artifacts/qa/logs/baseline-26.3-run3*.log`。
  - 第 3 次成功时游戏进程在 `versions/26.3/.lwjgl/3.4.3+4/x64/` 重新解压了一套 DLL。随后第 4 次启动（02:12，观察 135s）：**再次崩溃**，同样 `Failed to extract lwjgl library` → `Platform/architecture mismatch ... Platform available on classpath: windows/arm64` → `UnsatisfiedLinkError: Failed to locate library: lwjgl.dll`（真正原因不是架构，而是下文）。证据：`artifacts/qa/logs/baseline-26.3-run4*.log`、`versions/26.3/crash-reports/crash-2026-12-26_02.12.26-client.txt`（若存在）。
- **根因分析**：
  1. 26.3 是 Mojang 新清单格式，jvm 参数含 `-Dorg.lwjgl.system.SharedLibraryExtractPath=${natives_directory}/lwjgl`（`MofuCore/Launch/GameLaunch.cs:1221` 将 `${natives_directory}` 映射为 `.mofu-natives/26.3-5d805a7cfe680236`），同时启动器 `LibraryResolver.ExtractNativesAsync` 已把 10 个 DLL 预解压到 `.mofu-natives/26.3-<hash>/lwjgl/3.4.3+4/x64/`。
  2. LWJGL 3.4.3 的 `SharedLibraryLoader.getExtractPath()` 先试 override 目录（`.../lwjgl/3.4.3+4/x64`），`canWrite()` 对**已存在**的文件先执行 `Files.isWritable(file)`；为 false 就跳过。
  3. 本机/本工作区中，旧的 `.mofu-natives`、`.minecraft` 目录带有沙箱 ACL（`moss\CodexSandboxUsers`、`Mandatory Label\Low Mandatory Level:(I)(NW)`、`Everyone:(CI)(DENY)(DC)` 等）。实测自动下载的 **Java 25** 对上述已存在 DLL（包括它自己刚解压到 `versions/26.3/.lwjgl` 的新文件）`Files.isWritable` 返回 **false**（`System.load` 本身 OK）；系统 Java 21 则返回 true。LWJGL 3.4.3 用 `Paths.get("")`（子进程 cwd = `versions/26.3`）作回退：`.lwjgl` 不存在 → 新解压 → `System.load` 成功（第 3 次成功）；`.lwjgl` 已存在 → `isWritable=false` → 跳过；临时目录/用户主目录在沙箱 token 下也不可写 → 所有候选失败 → 抛 `Failed to find an appropriate directory to extract the native library`。
  4. 调试复现：直接以 cwd=仓库根运行同一命令行（加 `-Dorg.lwjgl.util.Debug=true -Dorg.lwjgl.util.DebugLoader=true`），LWJGL 日志：`The path ...\.mofu-natives\26.3-...\lwjgl\3.4.3+4\x64 is not accessible. Trying other paths.` → 解压到 `C:\Users\22907\Documents\Mofumofu\.lwjgl\3.4.3+4\x64\lwjgl.dll` → `Loaded from org.lwjgl.librarypath` → 游戏正常加载到 `Setting user: QAProbe`。证据：`artifacts/qa/logs/lwjgl-debug-direct.log`。
  5. 用 Java 25 直接 `System.load` 三个位置（旧 `.mofu-natives`、新 `.lwjgl`、旧 `versions/26.3/.lwjgl`）均成功，但同文件 `Files.isWritable` 在 Java 25 全为 false、Java 21 全为 true（`artifacts/qa/tmp/TestLoad.java`）。`icacls` 显示工作区文件继承 `Low Mandatory Level` + 沙箱 SID。
- **影响判断**：这是“沙箱 ACL + Java 25 isWritable 语义 + LWJGL 3.4.3 复用策略”的叠加。用户正常桌面会话（非本沙箱 token）下 `isWritable` 可能为 true；但在本机当前工作区里由本会话/先前会话解压出的 26.3 原生缓存下，**从本环境启动 26.3 是可复现的失败**（第 1、4 次），仅在新解压的 cwd 下首次成功（第 3 次）。若 lead 要在启动器 GUI 里演示 26.3 启动，必须先清掉 `versions/26.3/.lwjgl`（以及 `.mofu-natives/26.3-*`），或改用真实用户会话运行。
- **产品层加固建议**（供 lead 决策）**：对 26.3 这类新清单，不要依赖“已存在且可写”的预解压目录：启动前删除/重置 `%natives_directory%/lwjgl` 子目录（或把 `-Dorg.lwjgl.system.SharedLibraryExtractPath` 指向每次启动都清空的独立目录），让 LWJGL 每次新鲜解压；或检测到 `lwjgl.dll` 加载失败时清理 `.lwjgl` 后重试。仅删 `.lwjgl` 不删 `.mofu-natives` 在本沙箱有效（第 3 次），因为 override 失败后会回退到 cwd。
- **QA 已做的工作区更改（可逆，均在 `artifacts/qa/tmp/` 留有备份）**：`versions/26.3/.lwjgl`（12-05 旧缓存）→ `artifacts/qa/tmp/stale-caches/versions-26.3-.lwjgl`；第 3 次运行新生成的 `versions/26.3/.lwjgl` → `artifacts/qa/tmp/stale-caches/versions-26.3-.lwjgl-run3-fresh`；仓库根的 `.lwjgl`、`logs`（调试直跑产生）→ `artifacts/qa/tmp/lwjgl-fresh-debug`、`artifacts/qa/tmp/debug-root-logs`。`.mofu-natives` 未动。

## 其他观察（非阻塞）

- **每次启动都重新下载/解压 Java 25**：第 1 次 01:50（Auto 下载并装到 `.minecraft/runtime/java-runtime-epsilon`，约 47s）、第 2 次 02:01（再次下载/解压约 17s）、第 3 次 02:04（再次，约 7s，`.mofu-cache/files` 已缓存）。即使 `.minecraft/runtime/java-runtime-epsilon/windows-x64/bin/java.exe` 已存在，探针启动仍打印「本机只检测到：Java 21…正在自动下载」。需确认是探针进程基目录（`AppContext.BaseDirectory` 在 Temp）导致的检测差异，还是 `JavaRuntimeLocator` 不扫描 `.minecraft/runtime` 的真 bug；若为后者，真实启动器每次启动 26.3 也会重复下载/解压。
- **26.3 启动耗时**：`LaunchAsync` 返回 37–87s（含 Java 获取），Java 进程到窗口出现约 90–95s；本沙箱内 Datafixer 冷启动一次耗时约 67s，明显慢于 12-05 旧日志的 452ms，疑似机器负载/首次冷读，供参考。
- **通过项**：`VersionMetadataRepair` 工作正常（独立副本 7.7s 重建 1.21.4-fabric+1.21.4，备份 `.corrupt.bak` 生成、无 example.invalid/全零 sha1）；真实 `1.21.4-fabric` 启动链路已自动重建两文件并下载 88 个依赖库 + 182 个资源文件（共 270，「启动前已补全 270 个缺失的依赖文件」，约 67s），客户端 jar 28,335,587B、libraries 157MB、assets 610MB 已落盘；此后才被 P0-1 的非法 JVM 参数挡住。
- **Modrinth 真实下载通过**：见报告。
