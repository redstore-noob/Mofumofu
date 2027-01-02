# Project Mofumofu 贡献指南

> 本文件提交代码时，若未明确标注，即视为接受本文件的条款，每条条例修改日期作为该条条例生效日期

## 1.关于贡献代码

- 贡献代码的著作权永远属于你自己，项目不会占为其有，不会抹除编写者的痕迹，不会恶意修改

- 为便于项目未来整体调整开源许可证，你额外授予仓库所有者一项非独占的、永久的、免费的、全球范围的许可，允许将你已合并的贡献**随项目整体**以其他经 OSI 认可的开源许可证发布。该授权不覆盖在项目之外单独使用你的贡献，也不影响你的署名权
- 当使用Vibe Coding类工具的时候，注意对代码的审查或对功能的测试

- 欢迎所有人对本项目作出贡献

## 2.提交代码原则

本项目鼓励对这些方面提交代码：

- Issue中明确存在的问题

- 急需的新功能

下列内容可能会被直接驳回：

- 过于低技术力的代码

- 恶意代码（这是啥啊，难道是利用注册表信息获取Minecraft登录令牌？）

- 商业化内容

## 3.项目治理原则

项目属于个人所有（可能只是暂时？）+社区共创的模式，社区所有人都可以通过提交PR（~~正常的~~）与开个Issue参与讨论

但，在参与讨论时，请注意做到以下几点：

- 注意文明用词，请不要只输出情绪而不输出价值，不要对任何人（包括其他开发者，包括其他Issue提出者，也包括我🥺）进行人身攻击、谩骂
- 不要拉踩，每个发射器都有其的优缺点，没有完全无用的启动器
- 项目内有任何决议你不赞同/不同意的话，可以进行合理讨论，但如果你是抱着恶意的态度等，只能说你很对

同时，对于项目决议：

- 对于投票类决议，任何人都有投票权，投票结果通常都会根据投票所得结果进行决定
- 项目不接受任何以`老资历`或`大贡献`为理由的干涉决定，无论项目的未来仍然是个人管理为主/交权于社区/部分交权于社区，这类干政的理由都将是不被允许的
- 与项目方向不符或未经所有者认可的改动，可能被拒绝合并且无需说明详细理由（但是，一般不会？）

## 4.其他

这些条例是禁止的：

- 使用Anthropic PBC及Claude下属工具/模型向项目提交贡献。

## 5.回归测试

优先覆盖启动、安装、读写用户数据、插件隔离、跨语言协议和关键交互。将回归定位在负责该行为的最小入口。测试使用临时目录、可控的 HTTP 替身或回环服务，避免访问公网和依赖固定等待。配色、圆角、像素和文案调整交给界面评审。关键操作是否仍可完成，可以用少量无头交互验证。

| 范围 | 本地命令 |
| --- | --- |
| .NET 核心 | `dotnet test tests/MofuCore.Tests -c Release` |
| Launcher 逻辑与原生库 | `dotnet test tests/Mofumofu.Launcher.Tests -c Release -p:BuildPluginTestFixtures=false --filter "Category!=UI&Category!=PluginIntegration"` |
| Launcher 关键交互与原生库（Windows） | `dotnet test tests/Mofumofu.Launcher.Tests -c Release -p:BuildPluginTestFixtures=false --filter "((Category=UI&Gate=Smoke)\|Category=Native)&Category!=PluginIntegration"` |
| Launcher 插件集成 | `dotnet test tests/Mofumofu.Launcher.Tests -c Release --filter "Category=PluginIntegration"` |
| Server Agent | 在 `Mofumofu.ServerAgent` 运行 `go test ./...`，Linux CI 启用 `-race` |
| NekoProbe | 在 `Mofumofu.NekoProbe` 使用 Java 21 运行 `./gradlew test`（Windows 用 `gradlew.bat test`） |
| 安装器 | 在 `Installer/src-shell` 运行 `cargo test --locked` |

日常 CI 跑上表的回归。其余保留的 Launcher UI 用例、Linux 安装包、Linux 插件沙箱和 macOS 随发版验证，也可以手动运行 CI 时勾选 `full_validation`。macOS 另有每日验证。失败时看 CI 附件里的测试结果和控制台日志。


一个项目，真正健康的不是评判它是否多人协作、是否长线维护、是否设计优秀、是否……而是项目的相关人员，是否能收起那份傲慢，不去教用户做事，能够俯下腰。
