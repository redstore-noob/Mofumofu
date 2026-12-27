# Mofumofu 多插件镜像源仓库模板

把本目录的内容原样复制到一个新的 GitHub 仓库（或在启动器「下载 → 插件 → 插件镜像源」点「导出仓库模板」直接导出到本地），即可拥有一个**既能放多个插件、又能自动 CI 构建发布**的插件源仓库。

## 目录结构

```text
├── .github/workflows/build-source.yml   # GitHub Actions：自动构建 + 打包 + 生成索引 + 发 Release
├── scripts/build_source.py              # 一站式脚手架 + 构建工具（仅依赖 Python 标准库 + git + dotnet）
├── Directory.Build.props                # 插件工程共享的 ExtensionApiPath 解析（自动找 .extapi/）
├── .gitignore                           # 忽略 bin/obj/dist/.extapi
├── icon.png                             # 可选：根目录图标会被写入索引的源 icon
└── plugins/                             # 每个子目录放一个插件
    └── hello-clock/
        ├── plugin.yaml
        ├── description.md
        ├── icon.png
        ├── HelloClock.csproj            # 引用 $(ExtensionApiPath)，不复制契约 DLL
        └── HelloClockPlugin.cs
```

## 三种最简单的搭建方式

### 方式 A：启动器里一键导出（推荐）

打开 **下载 → 插件 → 插件镜像源 → 导出仓库模板**，选一个空文件夹即可得到完整可推送的仓库骨架。

### 方式 B：命令行 `init` 一键初始化

只要拿到 `scripts/build_source.py` 这一个文件就能初始化完整仓库：

```bash
python3 build_source.py init my-mirror-repo
```

### 方式 C：在已有镜像源仓库里新增插件

```bash
# 在仓库根目录执行：自动生成 .csproj / plugin.yaml / description.md / 渐变 icon.png / 可运行示例代码
python3 scripts/build_source.py new my-clock --id MyClock --name "我的时钟" --author "you"
```

## 本地一键构建打包

```bash
python3 scripts/build_source.py build --repo <owner>/<repo> --release-tag plugins-latest
```

- **契约库自动准备**：第一次运行时脚本会自动通过 `git sparse-checkout` 只拉取 Mofumofu 仓库里的 `Mofumofu.ExtensionAPI` 源码并编译到 `.extapi/Mofumofu.ExtensionAPI.dll`（有缓存，后续离线也能构建）。
- 离线 / 局域网环境也可手动指定契约 DLL：`--extension-api D:\path\Mofumofu.ExtensionAPI.dll`（或环境变量 `EXTENSION_API_PATH`）。
- 只想单独构建某几个插件：`--only MofuNotes,MyClock`（按插件 id 或目录名过滤）。
- 未指定 `--release-tag` 时索引写入相对路径，方便直接配合静态托管。

## 推上 GitHub 让 CI 自动发布

1. 确认仓库 **Settings → Actions → General → Workflow permissions** 允许 `Read and write permissions`。
2. Push 到 `main` / `master` 分支（或手动运行 `Build Plugin Source`）：
   - CI 会自动编译所有插件、准备契约库，并把 `.nekoex` 与索引上传到固定 tag `plugins-latest` 的 Release（不刷屏；推 `v*` tag 则发到对应 tag 的 Release）；
   - 同时把 `mofumofu-plugins.json` 提交回仓库根目录（带 `[skip ci]`，不会死循环）。
3. 玩家在启动器 **下载 → 插件** 粘贴仓库地址即可搜索并安装本仓库的全部插件。
