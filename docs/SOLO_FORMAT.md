# 整合包（NekoSolo）安装包格式

安装器接受完整的载荷 ZIP，或在自身 EXE 后追加相同 ZIP 的单文件安装包。
安装动作由 `Installer/src-shell/src/solo.rs`（CPUI 壳的整合包模块）实现，
导出动作由 `Mofumofu.Launcher/Services/SoloPackageBuilder.cs`（创作中心）实现。

```text
manifest.json
icon.png
files/Mofumofu.Launcher.exe
files/<启动器程序集及原生依赖>
minecraft/versions/<真实版本目录>/<版本 JSON、JAR、模组、配置、存档>
minecraft/versions/<继承版本>/<版本 JSON、JAR>
minecraft/libraries/...
minecraft/assets/...
jre/bin/java.exe                 # 可选；需包含整个 Java 运行时
jre/...
```

`manifest.json` 使用 UTF-8，字段解析与校验见 `Installer/src-shell/src/solo.rs` 的 `SoloManifest`。
当前导出格式为 `format: 2`。
`versionId` 必须等于实际版本目录名，`hasJava` 只在确实打包完整 Java 时为 `true`。
创作中心在 Windows 上导出完整 ZIP，包含启动器运行文件和选中实例；不会导出启动器账户及全局用户配置。
非自包含启动器的导出包仍要求目标机器安装匹配的 .NET 运行时；发布流水线使用自包含启动器。

`files/` 解压到安装目录；`minecraft/` 解压到安装目录的 `.minecraft/`；`jre/` 解压到
`.minecraft/runtime/jre/`。安装器写入 `solo.json`、`portable.flag` 和 `.nekosolo-installed`，
主启动器启动时读取 `solo.json`（`Mofumofu.Launcher/Services/SoloInstallation.cs`），
绑定游戏目录和随包 Java，并在没有已选实例时选择 `VersionId`。
安装目录整体移动后，这些路径会重新解析。

兼容将启动器放在 `overrides/` 下的旧完整包。缺少主启动器的包、普通启动器 ZIP 和空包会被拒绝，
不会写入新的安装完成标记。内置的 Release 下载只选择资产名包含 `nekosolo` 的 ZIP，
仓库可用环境变量 `NEKOSOLO_RELEASE_REPO` 覆盖（默认 `redstore-noob/Mofumofu`）；
下载强制 HTTPS、限定 GitHub 主机、逐个重定向复核，并要求 SHA256 digest 存在，缺失即拒绝。

单文件格式为 `安装器 EXE + ZIP + 32 字节尾标`。尾标使用小端序：

| 偏移 | 长度 | 内容 |
| --- | --- | --- |
| 0 | 8 | `NKSOLO1` 后跟字节 `0x01` |
| 8 | 8 | ZIP 在文件中的偏移，Int64 |
| 16 | 8 | ZIP 字节数，Int64 |
| 24 | 4 | ZIP 的 CRC32，UInt32 |
| 28 | 4 | 保留，写 0 |

安装器会校验内嵌载荷的 CRC32。外部 ZIP 会检查目录结构，释放时由 ZIP 解压逻辑读取文件。
失败或取消时按 `.nekosolo-installing` 阶段清单回滚本次写出的文件，不留半成品。

回归检查（两侧都要跑，格式是跨语言契约）：

```bash
cargo test --manifest-path Installer/src-shell/Cargo.toml
dotnet test tests/Mofumofu.Launcher.Tests/Mofumofu.Launcher.Tests.csproj -c Release --filter SoloPackageContractTests
```

`solo.rs` 的测试覆盖完整包导出安装、缺少主启动器的拒绝、路径越界、尾标检测与校验、
阶段清单回滚、清单身份字段、条目名校验、仓库名与下载地址白名单、载荷结构字段契约，
以及清单开关（静默探测、无窗口落点、自动启动参数、写进 `solo.json` 的字段名）。
`SoloPackageContractTests` 从导出侧钉住同一份契约：安装器必填字段齐全且非空、
标识符符合 `validate_identifier` 规则、zip 条目布局与落地规则一致、
三个开关字段齐全且默认关闭、启动器只把布尔 true 当成静默标记。

## 清单开关

`silent`、`simpleMode`、`updateLink` 都已经有消费者：

- `silent: true`（即开即玩）：安装器不开界面，直接落地整合包（`cli.rs` 的 `run_solo_headless`），
  装完拉起包内启动器并附 `--solo-autostart`。落点用户可写时不申请提权，免得 UAC 弹窗打断静默安装，
  也避免启动器被以管理员身份拉起。启动器侧（`App.axaml.cs`）只在「是整合包安装 + `solo.json` 的
  `Silent` 为布尔 true + 命令行带 `--solo-autostart`」三者同时成立时跳过首次向导，
  并在主窗口就绪后自动启动一次选中实例；玩家自己双击启动器不会自动进游戏。
- `simpleMode: true`：安装器界面收起可改项（安装目录、包文件选择、三个勾选、软件安装行），
  只告知落点并按推荐设置一键安装（默认创建快捷方式、装完启动），也不顺带安装软件——包是自包含的。
- `updateLink`：安装完成页给一个「检查整合包更新」按钮，用系统默认浏览器打开。
  只接受 `http://` / `https://`，其它写法不显示按钮；创作中心导出时也会拦下非 http(s) 的链接。

创作中心的 NekoSolo 页可以勾选静默安装、简单模式并填写更新链接，预览与导出写的是同一份清单。
提权进程拉起启动器时借「临时快捷方式 + explorer.exe」降权：explorer.exe 不转发命令行参数，
参数只能写在 `.lnk` 的 Arguments 里（`installer.rs` 的 `launch_program`）。
静默安装不显示许可页（仓库许可为 Apache-2.0，不要求点击接受）。
