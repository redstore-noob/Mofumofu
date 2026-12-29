# Project Mofumofu

> **为自由而生。**<br>
> [![Stars](https://img.shields.io/github/stars/redstore-noob/Mofumofu?style=flat&logo=github)](https://github.com/redstore-noob/Mofumofu/stargazers)[![Issues](https://img.shields.io/github/issues/redstore-noob/Mofumofu?style=flat&logo=github)](https://github.com/redstore-noob/Mofumofu/issues)[![Forks](https://img.shields.io/github/forks/redstore-noob/Mofumofu?style=flat&logo=github)](https://github.com/redstore-noob/Mofumofu/forks)![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)![C#](https://img.shields.io/badge/C%23-13-239120?logo=csharp&logoColor=white)![Avalonia](https://img.shields.io/badge/Avalonia-UI-9037A8?logo=avaloniaui&logoColor=white)[![License](https://img.shields.io/badge/license-Apache--2.0-blue?logo=apache)](LICENSE)

![关于界面](img/application_screenshot/about.png)

![1](img/application_screenshot/program.png)

![](img/application_screenshot/download.png)

![](img/application_screenshot/agent.png)

![](img/application_screenshot/account.png)

![](img/application_screenshot/hyw.png)
*演示图片截取自v0.5.1-preview1版本，与当前版本前端可能有出入。
### 特色功能

- 开服功能特化：同时支持管理VPS服务器（一个使用go编写，可直接嵌入Windows/MacOS/Linux）的开服工具，并可与启动器本体链接
- 插件功能：可以使用现代C#进行插件的创作，并将其集成在Mofumofu Launcher中
- AI：不是乱蹭，她能真的读懂你的崩溃问题和安装模组，同时启动器支持接入MCP和作为MCP
- NekoSolo：适用于创作者，可以将整合包打包为一个打开就装好启动器+Java+游戏的exe。
### 项目结构

项目目前跨的技术栈十分的多，代码量相对庞大，所以贡献者与参阅者可能会面对同时看到.NET与Java代码的问题。

| 组件                             | 目标框架             | 需要安装                | 说明                                                          |
| ------------------------------ | ---------------- | ------------------- | ----------------------------------------------------------- |
| `Mofumofu.Launcher`            | `net10.0`        | .NET 10 SDK         | 主启动器（Avalonia UI），日常开发入口                                    |
| `MofuCore`                     | `net10.0`        | .NET 10 SDK         | 启动器核心类库，可脱离 UI 单独复用                                         |
| `Mofumofu.ExtensionAPI`        | `net10.0`        | .NET 10 SDK         | 插件 API 1.0（单命名空间 `Mofumofu.ExtensionAPI`），开发插件只需引用它         |
| `Mofumofu.PluginProtocol`      | `net10.0`        | .NET 10 SDK         | 插件宿主 ↔ 工作进程之间的 RPC 协议与 DTO                                  |
| `Mofumofu.PluginHost`          | `net10.0`        | .NET 10 SDK         | 插件工作进程：插件代码只在它的操作系统沙箱里运行                                    |
| `Mofumofu.RemoteProtocol`      | `net10.0`        | .NET 10 SDK         | 启动器与 Agent 的通信协议                                            |
| `Mofumofu.ServerAgent/`        | Go 1.24+         | Go SDK              | VPS 服务端 Agent（单二进制，兼容 Launcher 协议，内置 TUI）                   |
| `NekoUI/`                      | `net10.0`        | .NET 10 SDK         | 内部 UI 控件库与主题（控件、样式、主题资源）                                    |
| `OreUI/`                       | `net10.0`        | .NET 10 SDK         | 内部动效与配色库（动效曲线、主题色板）                                         |
| `Mofumofu.Skin3D/`             | `net10.0`        | .NET 10 SDK         | 3D 皮肤预览与纹理捕获                                                |
| `Mofumofu.SeedMap/`            | `net10.0` + C    | .NET 10 SDK + C 编译器 | 种子地图：cubiomes 原生库与 .NET 封装                                  |
| `Plugin.MofuPulse`             | `net10.0`        | .NET 10 SDK         | 官方插件示例（API 1.0）：沙箱 + 响应式小组件 + 页面                            |
| `Installer/`                   | Rust 1.89 / NSIS | Rust 工具链 + NSIS     | 自解压安装器：CPUI 外壳 + NSIS 内核（`NekoSolo` 整合包格式）                  |
| `Mofumofu.NekoProbe`           | Java 21          | **Java 21+**        | Paper 服务端插件，用仓库自带的 `gradlew` 构建                             |
| `tests/*`                      | `net10.0`        | .NET 10 SDK         | xUnit 测试（`MofuCore.Tests` / `Mofumofu.Launcher.Tests` 两个项目） |


### 项目构建

> 构建前确保电脑中至少有 .NET 10 SDK；按需构建其它组件还需要 Go SDK、Rust 工具链与 NSIS（安装器）、Java 21+（服务端插件）。

```bash
dotnet run --project Mofumofu.Launcher/Mofumofu.Launcher.csproj #just Launcher


cd Mofumofu.NekoProbe #当你需要构建服务器插件时
./gradlew build          # Windows: gradlew.bat build


pwsh Installer/scripts/build_installer.ps1 #当你需要构建 Windows 安装器时
```

## 平台支持与 1.0 发行说明

当前版本为 **1.0.0**。版本规则：tag `v1.0.0` 发布正式版，`v1.0.0-preview.N` 发布预览版；本地与非 tag 分支构建默认版本 `1.0.0`。

| 平台 | 发布产物 | 说明 |
| --- | --- | --- |
| Windows x64 | `Mofumofu-Setup-win-x64.exe`（安装器）、`Mofumofu-win-x64.exe`（便携单文件） | 完整功能（含内置 WebView2 登录窗口与 3D 皮肤编辑器、自动更新覆盖/安装器更新） |
| Linux x64 | `.deb` / `.rpm` / Arch `.pkg.tar.zst`（包名形如 `mofumofu_1.0.0_amd64.deb`） | 自包含 .NET 10 运行时；系统浏览器 OAuth 登录、皮肤站与离线账号、完整启动/下载/Java 自动补齐、插件 bubblewrap 沙箱 |
| macOS x64 / arm64 | `Mofumofu-macOS-x64.dmg` / `Mofumofu-macOS-arm64.dmg` | `.app` 目录（未签名构建，Gatekeeper 放行与签名公证由发布者/使用者自行处理） |
| 远程管服 | `mofumofu-agent-linux-amd64`、`mofumofu-agent-linux-arm64`、`NekoProbe.jar`、`install.sh`（均附 `.sha256`） | VPS Agent 与 Paper 插件 |

> **签名说明**：应用代码签名（Authenticode / Apple Developer 签名与公证）不写入自动发布工作流，由发布者单独处理；未签名产物均可正常在 CI 中构建与校验。

### 发版方式（GitHub Actions）

`.github/workflows/release.yml` 在打 tag（`v*`）时自动触发：先调用 `ci.yml`（`full_ui: true` 全量硬门禁，含 Linux/macOS/Windows 测试、插件沙箱、NuGet 高危漏洞门禁、Go / Rust / NekoProbe 与脚本 lint），全部通过后产出 Windows / macOS / Linux 包、远程管服二进制与 `.sha256` 校验文件，核对齐全后创建 GitHub Release。脚本统一用 `.github/scripts/parse_version.py` 把 tag 解析成各平台原生版本格式（例如 deb 的 `~preview` 与 rpm 的 `0.preview.N`）。

手动或本地打包 Linux 包可运行：
```bash
dotnet publish Mofumofu.Launcher/Mofumofu.Launcher.csproj -c Release -r linux-x64 -p:SelfContained=true -o publish/linux-x64
python3 .github/scripts/parse_version.py --tag v1.0.0 --strict   # 先解析版本字段再传给 build_linux_packages.py
```

### Linux 安装、数据目录与注意事项

- **安装命令**（依赖由包管理器自动安装，包括 GTK3、Ayatana AppIndicator、GBM、OpenSSL、`bubblewrap`、`libsecret`（Debian/Ubuntu 为 `libsecret-tools`）与 `xdg-utils`）：
  ```bash
  sudo apt install ./mofumofu_1.0.0_amd64.deb
  # 或
  sudo dnf install ./mofumofu-1.0.0-1.x86_64.rpm
  # 或
  sudo pacman -U ./mofumofu-1.0.0-1-x86_64.pkg.tar.zst
  ```
- **插件沙箱依赖**：Linux 插件运行强制要求 `bubblewrap`（`bwrap`）可用且非特权 user namespace 未被内核/AppArmor 禁用；若发行版限制非特权 userns（如部分 Ubuntu 默认配置），需按发行版文档放开，否则沙箱按 fail-closed 拒绝加载插件以保护本机文件与账号令牌。
- **数据与配置目录**：安装到 `/usr/lib/mofumofu`（普通用户只读）时自动写入用户数据目录 `$XDG_DATA_HOME/Mofumofu`（默认 `~/.local/share/Mofumofu`），凭据库默认在 `$XDG_CONFIG_HOME/Mofumofu`（默认 `~/.config/Mofumofu`）；从可写目录解压运行（便携）时默认继续使用程序所在目录，也可用 `MOFUMOFU_DATA_ROOT=/你的目录` 显式指定数据根。
- **密钥保护**：安装 `libsecret-tools` 后自动使用 Secret Service 钥匙串并镜像一把 `0600` 本地主密钥文件，钥匙串暂时锁定也能正常读取；两者统一放在 `0700` 权限目录。若钥匙串与本地密钥同时不可用，启动器会明确提示解锁钥匙串而不会覆盖旧凭据。
- **Java 查找与自动下载**：依次参考用户配置、`MOFUMOFU_JAVA`/`MOFUCORE_JAVA`、`JAVA_HOME`/`JDK_HOME`、启动器 `runtime` 目录、`PATH`、`/usr/lib/jvm`、`~/.jdks`、SDKMAN 等；Linux x86_64 可从 Mojang 自动下载官方 JRE，找不到或官方源不可达（含 Linux ARM64）会自动回退带 SHA-256 校验的 Zulu / Temurin JDK。Java 可执行文件需要 Unix 可执行权限（下载安装的会自动补齐）。
- **与 Windows 的功能差异（非 Bug，设计边界）**：
  - 登录使用系统默认浏览器（`xdg-open` 失败会自动尝试 `gio open`、`sensible-browser` 等）配合回环回调地址完成 Microsoft OAuth。
  - 3D 皮肤涂色编辑器基于 Win32 HWND + WebView2，目前仅 Windows 提供；Linux 上仍可使用跨平台的 OpenGL 3D 皮肤预览、「本地皮肤 PNG」与「上传皮肤」。
  - 自动下载替换更新包的自更新仅 Windows 实现；Linux/macOS 会检查新版本并引导到 GitHub Releases 手动下载对应安装包。

## 开源相关

项目是一个**真正的**开源项目，所使用的所有开源许可证全部为OSI协会认证的开源许可证，不存在假开源问题。当前的开源协议为`Apache-2.0`，如果后续某个模块使用了``GPL3.0``的开源协议库可能会局部使用``GPL3.0``。

主要使用到的开源库（这名单可能不全）：

- **Mofumofu Launcher**
  - `Avalonia`前端使用的UI界面库
  - `Silk.NET`3D皮肤渲染所用
  - `QuickSand`使用的英文字体
  - `Jetbrains Mono`使用的英文等宽字体
  - `Material.Avalonia`部分修改后源码在NekoUI中被使用


点链接查看[开源许可](LICENSE)
## 鸣谢名单

项目鸣谢（没有以下项目，Mofumofu不可能实现）：

- [Axolotl Launcher](https://github.com/Axolotl-Launcher/Axolotl)
- [HMCL](https://github.com/HMCL-dev/HMCL)

- XianYu Launcher（该项目已在七月份死亡，但是该启动器内的内置Agent想法间接启发了MofuAgent）

贡献者鸣谢（为项目提交过PR的人）：

- [hacker1232345](https://github.com/hacker1232345)

特殊贡献者（可能没提交过代码，但是对项目早期开发和内部测试做出了巨大贡献）：

- [Eternal Blue](https://github.com/yygit1)
- [IrisDream-Cubic](https://github.com/IrisDream-Cubic)
- [shjdy666](https://github.com/shjdy666/)
## 项目相关链接💥

🟢线路1：[Cloudflare托管](https://project-mofumofu.online/)

🟢线路2：[Github Pages](https://redstore-noob.github.io/)

🟢线路3：[官方QQ群](https://qm.qq.com/q/D3AIX6xZdK)

![点击前往地狱♿️](img/qrcode.png)
