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
| `Mofumofu.Extension.MofuPulse` | `net10.0`        | .NET 10 SDK         | 官方插件示例（API 1.0）：沙箱 + 响应式小组件 + 页面                            |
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
