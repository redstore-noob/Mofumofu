# Mofumofu 候选实用插件集（待迁入收录仓库）

本目录存放为「官方收录仓库 / 镜像源」准备的第一批实用插件。每个插件都是独立的 API 1.0 工程，只引用 `Mofumofu.ExtensionAPI`（`<Private>false</Private>`），界面全部用声明式 `UiNode` 构建。目录与 `.csproj` 统一以 `Plugin.` 前缀标记插件工程，`AssemblyName` 与插件 `id` 不带前缀。

## 收录的插件

| 目录 | 插件 id | 名称 | 作用 | 权限区 |
| --- | --- | --- | --- | --- |
| `plugins/Plugin.MofuNotes` | `MofuNotes` | 随手便签与待办 | 桌面待办清单 + 多行备忘录页面，沙箱持久化 | `widget, storage, notify` |
| `plugins/Plugin.ModQuickToggle` | `ModQuickToggle` | Mod 快速开关面板 | 桌面小组件直接启停实例 Mod，支持文件名筛选与实例切换 | `widget, storage, readonly, instanceWrite, notify` |

## 本地构建

`Directory.Build.props` 会自动寻找 `.extapi/Mofumofu.ExtensionAPI.dll` 或主仓库里已编译好的 `Mofumofu.ExtensionAPI.dll`（也可命令行传 `-p:ExtensionApiPath=...` 覆盖）：

```bash
dotnet build plugins/Plugin.MofuNotes/Plugin.MofuNotes.csproj -c Release
```

## 迁移到收录仓库 / 任意镜像源

这 2 个文件夹本身就按 `plugins/<文件夹>/` 布局，每个目录包含 `plugin.yaml`、`description.md`、`icon.png` 与 `.csproj`：

1. 直接把 `plugins/` 下的 2 个子目录复制进收录仓库（或任何用 `templates/plugin-source` 搭的镜像源仓库）的 `plugins/` 目录；
2. 收录仓库若已有根级 `Directory.Build.props`，无需保留本目录的 `Directory.Build.props`；
3. 跑 `python3 scripts/build_source.py build --repo <owner>/<repo> --release-tag plugins-latest` 即可一次性构建 `.nekoex` 并生成索引。
