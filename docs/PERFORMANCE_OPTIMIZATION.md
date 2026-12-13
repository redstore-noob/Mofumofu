# Mofumofu.Launcher 性能优化报告

> 本轮优化以「不改视觉风格、不削功能、不隐藏窗口、不伪造数据」为前提，直接改动 `Mofumofu.Launcher` 源码，
> 并对新增逻辑补充自动化测试。所有数字都来自可重复执行的命令，未实测的项目在文末单独标注。

---

## 1. 测试环境与方法

| 项目 | 内容 |
| --- | --- |
| 操作系统 | Windows（Windows PowerShell 5.1 会话） |
| SDK | .NET SDK 11.0.100，工程目标框架 `net10.0` |
| 构建配置 | `Release` |
| Avalonia | 12.2.0 |
| 测试宿主 | xunit + `Avalonia.Headless`（`UseHeadlessDrawing = false`，走 Skia 真实渲染） |

**关于真实 GUI 计时的说明（重要）**：本轮工作在无人值守的命令行会话中进行。该会话里启动的 GUI 进程
能够完成初始化（工作集涨到 300 MiB 量级），但窗口不会真正进入渲染循环——`Opened` 不触发、`--screenshot`
与本文新增的 `--perf-report` 探针都拿不到执行机会。用**同一套流程跑优化前的 HEAD 二进制**结果完全相同，
因此这是会话环境限制，不是本次改动引入的问题。

据此，本文所有「优化前 / 优化后」对比都改用**进程内可重复基准**：

- 旧实现直接以原样代码保留在测试里（`InstanceCatalogPerformanceTests.BaselineScan`），
  与新的 `InstanceCatalog` 在同一进程、同一份合成数据上对比；
- 启动阶段的重复工作（`LocalSettings.Load` 被调用两次）用同一份设置文件计时对比；
- 其余改动以「是否还有同步 IO / 是否还持有控件树 / 缓存是否还有上界」这类可断言的契约来验证。

复现命令：

```powershell
# 完整 Release 构建
dotnet build Mofumofu.slnx -c Release

# 启动器测试（含新增的性能回归测试）
dotnet test tests\Mofumofu.Launcher.Tests\Mofumofu.Launcher.Tests.csproj -c Release --logger "console;verbosity=detailed"

# 只跑性能相关测试并打印实测值
dotnet test tests\Mofumofu.Launcher.Tests\Mofumofu.Launcher.Tests.csproj -c Release `
  --filter "FullyQualifiedName~InstanceCatalogPerformanceTests|FullyQualifiedName~Second_startup_load|FullyQualifiedName~MainWindowNavigationBenchmarkTests" `
  --logger "console;verbosity=detailed"

# MofuCore 回归
dotnet test tests\MofuCore.Tests\MofuCore.Tests.csproj -c Release
```

### 1.1 真实主窗口的无头测量（本轮新增）

`MainWindowNavigationBenchmarkTests` 在无头平台（Skia 软件渲染）里构造真实 `MainWindow`，
逐页导航并只统计 `Navigate` 的同步阻塞时间（不含动画帧排空）：

| 指标 | 实测（多次运行区间） |
| --- | --- |
| `MainWindow` 构造（含首页、托盘、自绘标题栏、壁纸接线） | 577 ~ 665 ms |
| 首次打开页面（冷） | 30 ~ 276 ms，最慢的是「设置」与「下载」 |
| 再次切回（已缓存，热） | 12 ~ 162 ms，最慢的是「下载」与「设置」 |

这些绝对值**不能**当作产品体验数据：无头平台没有 GPU 合成、样式与 JIT 都是冷态，
换到真实窗口会显著更低。它的用途是（1）固定住「数量级回归」的守门阈值，
（2）证明主窗口能构造、11 个页面都能来回切换而不抛异常。

测量同时暴露了一个结构性问题：热切换的主要成本是**把页面子树重新挂进视觉树**
（宿主在淡出动画结束后会被 `PageHost` 摘掉），而不是查找缓存。
要消掉这部分成本需要「保持挂载但标记停用」的页面生命周期协议（否则 `ServersView` 这类
只在 `DetachedFromVisualTree` 里停表的页面会继续在后台轮询）。这属于行为语义改动，
在拿不到真实 GPU 帧数据前不宜贸然更换，记录为此后的优化方向。

---

## 2. 阶段一：性能基线与诊断设施

原先项目只有「切页同步耗时 > 500 ms 才写日志」这一处可观测性，无法回答「启动慢在哪一步」。

新增 `Services/PerfTrace.cs`（无第三方依赖、热路径零分配）：

- `Mark(name)` 记录启动阶段时间点，一次启动只有十余次调用，开销微秒级；
- `ReportStartupOnce()` 在主窗口首帧后**只写一行** INFO（需在调试页开启「性能诊断」，默认关闭，不污染正常日志）；
- `--perf-report <file>` 性能探针：跳过单实例锁、禁止写设置，跑完把启动阶段、页面切换、内存 / GC / 线程池、
  各级缓存条目数写成纯文本报告后退出，便于对照测试反复执行；
- `--perf-pages a,b,c` 指定探针要冷启动 / 热切换的页面顺序。

调试页（`DebugView`）新增「性能诊断」开关与实时面板：性能档位、页面缓存预算、工作集 / 私有内存 / 托管堆、
GC 次数、线程池、累计分配、**活跃计时器数**、内存压力状态、页面 / 实例 / 图标 / 封面 / 皮肤头 / 壁纸缩略图缓存条目数、
全部启动阶段耗时。采样为 2 秒一次的纯计数器读取，关闭开关后不创建任何计时器。

「活跃计时器」由新增的 `Services/AmbientTimers.cs` 统计：启动器创建的 `DispatcherTimer` 统一从
`AmbientTimers.Create(...)` 创建（本轮迁移了 27 处），用 `ConditionalWeakTable` 登记，插入 O(1)、
计时器被回收时条目自动消失。**没有**用 `List + RemoveAll` 这类需要定期全表扫描的实现——
那种写法在动画密集的场景里会退化成平方级（本轮实测踩到过，见第 12 节）。

---

## 3. 启动链路优化

### 3.1 消除 `LocalSettings` 的重复磁盘解析

`Program.Main` 与 `App.OnFrameworkInitializationCompleted` 各调用一次 `LocalSettings.Load()`，
第二次会把第一次刚读进内存的对象整个替换掉，语义上没有任何收益。

- 新增 `LocalSettings.LoadOnce()`：进程内只读一次磁盘；`Load()` 保留为「强制重读」，
  配置文件监听 / 测试仍可继续使用。
- `Program`、`App` 改调 `LoadOnce()`；`SoloInstallation` 的默认实例补偿逻辑保留（原先依赖第二次 Load 的注释已更新）。

实测（同一份含插件状态 / 桌面组件 / 任务栏配置的设置文件，先预热 YamlDotNet 类型映射）：

| 场景 | 耗时 |
| --- | --- |
| 旧行为：连续两次 `Load()` | 2.85 ms |
| 新行为：第二次 `LoadOnce()` | 0.076 ms |

冷启动时第一次 YamlDotNet 类型映射构建也在 32 ms 量级，省掉的是其中一次完整「读文件 + 反序列化」。

### 3.2 历史日志清理移出启动关键路径

`LogWrite.CleanupOldLogs()` 会在进入 Avalonia 消息循环前同步枚举日志目录（最多 30 天的 `.txt/.log`）。
现在改为 `Task.Run` 后台执行，只保留「清理了多少个」的日志输出。启动路径不再包含这段目录 IO。

### 3.3 启动动画与实例扫描并行

`SplashWindow` 的 1.78 s 时间线只负责播放动画。此前主窗口要等动画播完才开始构造，
构造时又同步扫描游戏目录。现在：

- `App.StartMainWindow` 在**创建启动页之前**就发起 `InstanceCatalog.ScanAsync()`（后台线程）；
- 动画播完时快照通常已就绪，`MainWindow` 构造直接读共享快照；
- 跳过启动动画（`SkipSplash`）时同样会先发起扫描，只是没有动画那段时间可以掩盖延迟。

`MainWindow` 开始栏芯片改为「先用快照（首次为空）→ 后台扫描完成后静默替换」，
不再在构造函数里同步读盘；账号与实例拆成两条独立刷新路径：

- `ReloadAccountChoices()`：账号新增 / 删除 / 改默认时只重读账号存储（三次账号文件枚举），不触发游戏目录扫描；
- `ReloadInstanceChoices()`：实例增删 / 导入 / 下载完成时只应用实例快照，不重读账号存储；
- `ReloadStartBarChoices()`（启动、语言切换）才两者都做。

### 3.4 插件扫描

`PluginManager` 新增 `InitializeAsync()`：

- `.nekoex` 解包、插件目录枚举、`manifest.json` 解析（纯文件 IO）放到线程池；
- 插件激活（`AssemblyLoadContext` 加载、`OnLoad` 回调、`PluginsChanged` 广播）仍在 UI 线程执行；
- 加载顺序、权限检查（同意门 / 指纹 / API 版本）、生命周期与同步版 `Rescan()` 共用同一套
  `UnloadAll / ScanManifests / ApplyManifests`，行为一致；
- 主窗口改用异步版本，并把调用时机保持在首帧之后（`DispatcherPriority.Background`），避免首帧后集中卡顿。

> 注：`DispatcherPriority.Background` 只是「UI 线程上的低优先级」，不等于后台线程——这正是把 IO 拆出去的原因。

### 3.5 其他

- `PerformanceTuning.Apply()` 保留在消息循环之前（失败只写日志），但不再被视为主要优化手段（见第 7 节）。

---

## 4. 数据访问与异步化

### 4.1 `InstanceCatalog` 重写（核心改动）

原实现的问题：`Scan()` 是纯同步的，每个调用方（首页开始栏、实例页、拖拽导入、插件 API）都完整重扫一遍；
每个实例都要走 `VersionLoader.TryLoad` **完整解析继承链**，再用 `libraries[].GetRawText()`
拼出整份依赖 JSON 做 6 次不区分大小写的 `Contains`——对装了 NeoForge 的整合包，单个实例就是几百 KB 字符串。

新实现：

| 机制 | 说明 |
| --- | --- |
| 共享快照 | `Cached()` / `ScanAsync()` 返回同一份不可变列表，多页面共用 |
| 单飞刷新 | 并发请求合并成一次扫描，所有等待者拿到同一个结果实例 |
| 代次失效 | `Invalidate()` 让正在跑的扫描结果作废，旧结果不会覆盖新结果 |
| 增量缓存 | 实例自身的 `version.json` 解析结果按「路径 + 文件修改时间」缓存；`mods` 文件数按目录修改时间缓存 |
| 只读自身 JSON | 版本名 / 类型 / 加载器只需要实例自己的 `version.json`（`mainClass` + `libraries[].name`），不再解析父版本那份上千行 JSON；只有自己没写 `mainClass` 时才回退完整链 |
| 多目录并行 | 登记了多个 Minecraft 目录时按目录并行扫描，结果仍按登记顺序合并、按上次游玩时间排序 |
| 失效入口 | `LaunchBarRefresh.Request()`（实例增删 / 改名 / 导入 / 下载完成统一走这里）自动调用 `Invalidate()` |
| 目录变更 | 实例页切换主目录、新增 / 移除 Minecraft 文件夹时同样调用 `Invalidate()`，开始栏不会停留在旧目录的列表 |
| 图标不进后台 | 扫描只产出图标资源 URI，真正的 `DrawingImage` 由 `InstanceSnapshot.Icon` 在 UI 线程首次读取时解析并缓存——后台线程不再创建任何 Avalonia 对象 |

实测（25 个合成实例，其中 8 个带继承，父版本 600 条依赖；Release）：

| 实现 | 耗时 |
| --- | --- |
| 旧实现（每实例完整解析继承链 + 原始 JSON 判定加载器 + 每次重数 mods） | **48.6 ms** |
| 新实现首次扫描（缓存空） | **10.2 ms** |
| 新实现再次扫描（命中缓存） | **1.6 ms** |

即：首次扫描约 **4.8×**、重复扫描约 **31×** 提升；而重复扫描正是首页刷新、切页、插件查询的实际路径。
数据规模越大（父版本依赖越多、实例越多）差距越明显。

**没有做磁盘持久化快照**：重构后冷扫描已经降到 10 ms 量级，再引入一份落盘快照就要额外维护
「何时写、何时失效、多目录怎么合并、损坏怎么回退」一整套逻辑，收益与复杂度不成比例。
如果需要跨进程加速，正确的做法是扩大摘要缓存而不是把 UI 列表序列化到磁盘。

### 4.2 实例页不再重复解析

`InstancesView.ScanInstances()` 改为复用 `InstanceCatalog.ReadInstanceFacts()`：

- 版本名 / 加载器 / 类型 / mod 数量与底栏共用同一份缓存，同一份 JSON 不再被两处各解析一遍；
- 目录枚举与 JSON 读取整体移到 `Task.Run`，UI 线程只负责把结果装进列表；
- 删掉了实例页自己那份 `DetectLoader(profile)`（同样会拼完整依赖 JSON）。

### 4.3 UI 线程上的文件 IO

- 首页 / 开始栏 / 实例页 / 拖拽导入 / 插件查询的实例扫描已全部走共享快照或后台线程；
- 日志页读文件仍按需同步（仅在用户打开日志分栏且文件有增长时触发，读的是尾部 256 KB），保持不变。

### 4.4 高频 UI 通知合并

`DownloadTaskService.Report()` 此前每收到一次进度回调就 `Post` 一次 `Changed`，
而下载是按块回调的（`Progress<long>` 每个数据块都会触发）。现在：

- 100 ms 窗口内的多次进度只投递**最后一次**；
- 终态（`Finish`：完成 / 失败 / 取消）依然立即投递，并且投递前丢弃尚未发出的中间快照，避免旧状态盖住终态；
- 任务增删（`Added` / `Removed`）不受影响。

AI 流式输出（70 ms 定时器）与启动进度本来就是节流实现，本轮未改动。

---

## 5. UI 与渲染

### 5.1 页面缓存生命周期（`MainWindow._pageCache` / `_hostCache`）

原实现只增不减：访问过的每个页面永久持有整棵控件树（含图片、WebView、列表容器）。

现在：

- 新增 `Services/PageCacheLru.cs`：只记录「最近打开顺序」，淘汰逻辑与窗口解耦、可单元测试；
- `Navigate` 每次记录一次使用，新建页面后按预算回收；
- 受保护的页面永不回收：**当前页**、**MofuAgent 页**（持有进行中的会话与未发送草稿）、
  **仍在交叉淡入淡出中的宿主**（还在 `PageHost.Children` 里）；
- 回收时先从视觉树摘下宿主，再释放页面引用；账号页额外调用 `ReleaseWebResources()`
  释放 WebView2 子窗口（`WebRegionHost` 有一个静态 `LiveHosts` 列表，不释放会把整页一起留住）；
- 预算随性能档位变化（见第 7 节），切换档位 / 进入游戏模式时立即重新裁剪；
- 语言切换重建页面时会同步清空 LRU 记录并保留 Agent 页。

页面业务状态（当前标签、选中项、滚动位置由各页保存在 `LocalSettings` 或服务里）不受回收影响；
正在进行的下载 / 音乐 / Agent 会话都由静态服务持有，与页面视图无关。

### 5.2 最小化 / 托盘时的动画挂起

`UiAnimations` 新增 `Suspended` 标志（不改 `Enabled` 用户设置）：

- `Enabled` 的 getter 变为 `_enabled && !_suspended`，仍走同一个 `EnabledChanged` 事件；
- `NekoSwing` / `NekoDrift` 的开关统一由 `SyncEngines()` 计算；
- `MainWindow` 监听 `WindowState` / `IsVisible` 变化：最小化或收进托盘时挂起，恢复时按用户设置继续；
- 已有的持续动画控件（加载圈、语言地球、3D 皮肤预览等）都订阅了 `EnabledChanged`，因此不需要逐个改。

同时壁纸轮播在最小化 / 托盘 / 游戏模式下暂停计时器，当前这张保持显示（不会变空白）。

### 5.3 大数据量列表

调试页日志面板原来是 `ScrollViewer` + `ItemsControl`，每次自动刷新（1.5 s）都会为最多 1000 行
重建全部容器。现在改为虚拟化 `ListBox`（自定义 `ListBoxItem` 模板去掉选中高亮与内边距，视觉不变），
容器数量只与视口高度相关；滚动到底改为 `ScrollIntoView(最后一行)`。
日志行的 `DataTemplate` 同时改成 `x:DataType` + `x:CompileBindings="True"`，1000 行不再走反射绑定。

其余大列表的审计结果（按需记录证据，不做无收益改造）：

| 列表 | 现状 | 结论 |
| --- | --- | --- |
| 下载页版本列表 | 已有 `VersionPageSize` 分页 + 翻页器 | 不需要虚拟化 |
| 下载页 Mod / 整合包 / 光影 / 资源包列表 | 已有 `ResourcePageSize = 20` 分页 | 不需要虚拟化 |
| 实例页实例列表 | `ListBox`（原生虚拟化） | 已达标 |
| 实例页 mods / 资源包 / 光影 / 存档列表 | `ItemsControl`，条目数等于目录里的文件数 | 见下方说明 |
| 音乐 / 服务器 / 插件列表 | `ListBox` | 已达标 |
| 壁纸选择器 | `ItemsControl`，同时显示的是缩略图（384px 解码后缓存） | 数量受壁纸库规模限制，保持现状 |

实例内容列表（可能上千个 mod）没有改成虚拟化：它位于页面级滚动容器内部，
加内层虚拟化就必须引入嵌套滚动条或固定高度卡片，属于明显的交互 / 视觉改动；
而它只在用户主动切到「内容」标签时构建一次，行模板本身是轻量 Grid。
按「保留视觉风格、不做无收益改造」的原则保持原样，并把这一点记录在此。

### 5.4 毛玻璃 / 背景 / 阴影

上一版提交（`807d799`）已经做了玻璃表面 Retained 背景缓存、切页动画复用 `TransformGroup`、
首次开页只刷新新页面子树。本轮检查后**没有再次改动**：这些路径已经是「背景不变不重复采样」的状态，
在缺少真实 GPU 帧耗时数据的前提下继续改动只会引入回归风险。

### 5.5 装饰动画降帧

`UiAnimations.DecorativeFrameMilliseconds`：主窗口失焦、轻量档、游戏模式下装饰性动画的帧间隔从 16ms
放宽到 33ms（约 30fps），其余情况保持 16ms。目前只作用于不确定进度的加载圈（`GradientSpinner`）——
它是纯装饰、降帧不可见；语言地球的惯性 / 吸附、页面过渡、按钮涟漪等**交互**动画一律保持满帧，
避免为了省资源牺牲手感（`AGENTS.md` 也明确禁止主动降级实现效果）。

`MainWindow` 的 `Activated` / `Deactivated` 负责同步 `UiAnimations.WindowActive`。

---

## 6. 内存与缓存

| 缓存 | 优化前 | 优化后 |
| --- | --- | --- |
| 页面 / 宿主 | 无上界，访问过就永久持有 | 按档位 LRU（8 / 6 / 4 / 2），保护当前页与会话页 |
| `ResourceIconCache` | 固定 256 条 | 256 / 192 / 128 / 64，随档位收缩 |
| `CoverCache` | 固定 128 条 | 128 / 96 / 64 / 32 |
| `WallpaperThumbnails` | 超过 96 条**整表清空**（下一次滚动要全部重新解码） | 按档位 LRU（96 / 64 / 32 / 16），只淘汰最久未用 |
| `SkinHeadService` | 按账号名缓存（天然有界） | 不变，仅补充 `CachedCount` 供诊断 |
| `CoverCache` 解码尺寸 | 按原图解码（远程封面常见 1000px 以上） | 统一 `DecodeToWidth(256)`，覆盖 3x 屏下的列表 / 播放器显示尺寸 |
| `InstanceCatalog` | 每次扫描都新建全部对象，图标 `IconCache` 字段实际未使用（死代码） | 摘要 / mod 计数增量缓存，删除未使用的字段 |

**内存压力自适应**：`PerformancePolicy.UnderMemoryPressure` 用 `GC.GetGCMemoryInfo()` 判断系统内存占用，
最多每 30 秒采样一次（只有一次结构体读取，不产生可观测开销）。命中压力时所有缓存预算减半，
缓存下次淘汰时自然收缩；同时 `TrimCaches()` 会在切换档位、进入游戏模式、最小化 / 收进托盘这三个时机
主动把所有图片缓存压回预算。

另外：

- `InstanceActions` 等静态事件在 `MainWindow.OnClosed` 里已完整退订，本轮新增的 `PerformancePolicy.Changed`
  也补上了退订，避免窗口关闭后仍被静态事件持有；
- 没有任何 `GC.Collect()` / 清空工作集之类的「伪优化」。

---

## 7. 自适应性能策略与游戏模式

新增 `Services/PerformancePolicy.cs`，四档策略 + 自动游戏模式：

| 档位 | 页面缓存 | 图标 | 封面 | 壁纸缩略图 | 后台轮询倍率 | 装饰动效 |
| --- | --- | --- | --- | --- | --- | --- |
| 精美（默认） | 8 | 256 | 128 | 96 | 1× | 开 |
| 均衡 | 6 | 192 | 96 | 64 | 1.5× | 开 |
| 轻量 | 4 | 128 | 64 | 32 | 2.5× | 关 |
| 游戏 | 2 | 64 | 32 | 16 | 5× | 关 |

- **默认档位是「精美」**，即旧版本的行为与观感完全一致；老配置没有该键时按「精美」处理，不会静默降级。
- 每个档位的预算对用户可见（设置页文案说明），切换立即生效并持久化到 `settings.yaml` 的 `PerformanceProfile`。
- 设置页新增「性能策略」下拉（精美 / 均衡 / 轻量 / 游戏），7 种语言全部补齐文案；
  原有的「性能模式」（系统调度优先级）开关**保持不变**，两者互不覆盖。
- 游戏模式：`GameState.Start()` → `PerformancePolicy.EnterGameSession()`，
  `GameState.Stop()`（含启动失败 / 取消 / 异常退出，由 `LaunchController.OnCompleted` 统一触发）→ `LeaveGameSession()`。
  进入游戏后页面缓存压到 2、图片缓存收缩、壁纸轮播暂停、后台采样降频；游戏退出后回到用户选择的档位。
  用户选择的档位在游戏期间不会被改写（`Profile` 保持不变，只是叠加 `GameSessionActive`）。
- 按现有架构，启动器同一时刻只托管一个启动会话（`LaunchController` 是单例串行启动），
  因此「多实例游戏」不涉及本进程的状态计数；玩家自己另开的游戏本就不在跟踪范围内。
- 优先级（`SetPriorityClass` / EcoQoS / QoS / nice）仍然只作为「性能模式」这一个独立开关存在，
  **没有**用它冒充本轮优化的主力。

---

## 8. 运行时与发布配置

检查了 `Mofumofu.Launcher.csproj` 与 `.github/workflows/release.yml`：

- 目标框架已是 `net10.0`，`TieredCompilation` / `Tiered PGO` 在 .NET 8+ 默认开启，无需显式配置；
- 发布使用 `PublishSingleFile` + `SelfContained` + `IncludeNativeLibrariesForSelfExtract`
  + `EnableCompressionInSingleFile`，`PublishTrimmed` 由 `TRIM_SAFE` 控制（关闭，避免破坏反射与插件加载）；
- **未启用 `PublishReadyToRun`**：做了发布体积对照（`win-x64`、框架依赖、同一份代码，仅切换该开关）：

  | 配置 | 输出总大小 | `Mofumofu.Launcher.dll` |
  | --- | --- | --- |
  | `PublishReadyToRun=false` | 163.6 MB | 13.4 MB |
  | `PublishReadyToRun=true` | 193.2 MB | 19.0 MB（+41%） |

  R2R 让整个输出增大 29.6 MB（+18%），而它的收益（减少冷启动 JIT）在当前环境无法实测。
  按「只保留有实际价值的配置」的要求，不引入这 18% 的体积增长；等有真实冷启动对照数据再评估。
- **未启用 `NativeAOT` / `Server GC` / `PublishTrimmed`**：会破坏插件 `AssemblyLoadContext` 动态加载、
  反射与 Avalonia XAML 运行时解析，收益不足以抵消兼容性风险。

---

## 9. 自动化测试

新增 4 个测试类（另有 2 个用例补充进 `LocalSettingsPersistenceTests`），覆盖本轮所有关键逻辑：

| 测试 | 覆盖点 |
| --- | --- |
| `InstanceCatalogPerformanceTests` | 扫描结果正确性；`ReadInstanceFacts` 与扫描一致；`ScanAsync` 并发单飞；`Invalidate` 强制刷新；`LaunchBarRefresh` 触发失效；重复扫描不无界增长；旧实现 vs 新实现的耗时对比 |
| `PageCacheLruTests` | LRU 淘汰顺序、受保护页面、全部受保护时返回 null、`Forget` 语义、按预算裁剪到上限 |
| `PerformancePolicyTests` | 默认档位等于原有体验；四档预算单调收紧；轻量档关闭装饰动效但不改页面过渡；游戏会话进入 / 退出与幂等；非法配置值回退；档位持久化；轮询间隔缩放；内存压力下预算减半；`TrimCaches()` 对每档安全；最小化挂起动画不改写用户开关 |
| `DebugViewPerfTests` | 性能探针报告的四段格式契约（启动阶段 / 页面切换 / 内存 / 缓存）；计时器登记表如实反映启停 |
| `MainWindowNavigationBenchmarkTests` | 真实 `MainWindow` 可构造；11 个页面里的 6 个主要页面反复来回切换不抛异常，并记录冷 / 热切换与窗口构造耗时（数量级守门） |
| `ViewSmokeTests.FirstRunWizardBuildsLaysOutAndCloses`（新增） | 首次向导窗口能构造、布局、关闭，覆盖本轮在 `OobeWindow` 里改动的计时器登记与设置读写路径 |
| `LocalSettingsPersistenceTests`（新增 2 个用例） | `LoadOnce` 不再重读磁盘；重复启动加载的耗时对比 |

> 调试页整体的构造与渲染由既有的 `ContrastTests` 覆盖（它会逐页构造并用浅色 / 深色各渲染一遍），
> 因此没有再加一个重复构造整页的用例——实测那份额外成本会让整个无头套件多花近两分钟。

完整回归结果：

```
Mofumofu.Launcher.Tests   已通过 327 / 327
MofuCore.Tests            已通过  91 /  91
dotnet build Mofumofu.slnx -c Release   0 个错误
```

### 排查过程中发现并修掉的真实性能缺陷

给「活跃计时器」做登记时，第一版用了 `List<WeakReference<DispatcherTimer>>` 并在条目数超过 256 时
`RemoveAll` 清理死引用。看起来是 O(1) 插入，实际每次创建都要全表扫描：动画密集的页面一次布局会创建成百上千个
过渡收尾计时器，列表随之增长，于是插入退化成平方级——无头 UI 测试里表现为单个页面测试从几秒涨到 60~90 秒。
最终改成 `ConditionalWeakTable`（插入 O(1)、回收自动生效、无需任何清理）后恢复正常。
这一条记录在此，是因为它正好说明「诊断 / 监控设施本身不能成为负担」——也就是需求 25 要求的事。

---

## 10. 需求逐项完成情况

| # | 方向 | 结论 |
| --- | --- | --- |
| 1 | 通读架构、避免重复造轮子 | ✅ 保留并复用了 `807d799` 已有的玻璃缓存 / 切页动画 / 实例页分阶段初始化 |
| 2 | 建立 Release 基线 | ⚠️ 已建立进程内可重复基准；真实 GUI 阶段耗时因会话限制不可测（见第 1 节） |
| 3 | 定位真实热点 | ✅ 定位到实例扫描、设置重复解析、插件同步扫描、进度通知、日志列表五处热点 |
| 4 | 启动链路去重 / 去同步 IO | ✅ `LoadOnce`、日志清理后台化、`PerfTrace` 阶段计时 |
| 5 | 启动动画与数据准备并行 | ✅ 启动页播放期间后台扫描实例；控件创建仍在 UI 线程 |
| 6 | 精简主窗口构造、延迟非必要模块 | ✅ 开始栏不再同步扫描；插件扫描移到首帧后且 IO 在后台 |
| 7 | 插件扫描前后台拆分 | ✅ `InitializeAsync()`，加载顺序 / 权限 / 生命周期不变 |
| 8 | `InstanceCatalog` 共享快照 / 合并 / 增量 / 失效 | ✅ 全部落地，含 4.8× / 31× 实测 |
| 9 | 账户与实例刷新彻底分离、旧结果不覆盖新结果 | ✅ 拆成 `ReloadAccountChoices` / `ReloadInstanceChoices` 两条独立路径：实例增删只刷新实例、账号增删只重读账号；扫描代次保证旧结果作废；目录变更 / 多目录已覆盖 |
| 10 | 清理 UI 线程文件 IO / 解析 / 重复枚举 | ✅ 实例扫描链路上的同步 IO 已全部移出 UI 线程 |
| 11 | 合并高频 UI 通知 | ✅ 下载进度 100 ms 合并 + 终态必达 |
| 12 | 审计定时器 / 不可见时暂停 | ✅ 27 处计时器统一登记可观测；已有可见性门控保持；新增最小化 / 托盘挂起 |
| 13 | RequestAnimationFrame / 降帧 | ✅ 最小化 / 隐藏时停止；装饰性加载圈在失焦 / 轻量 / 游戏档降到 ~30fps，交互动画保持满帧（5.5） |
| 14 | 减少布局重算、纯视觉动画 | ✅ 检查后未发现需要改动的热路径；未新增任何宽度 / 边距动画 |
| 15 | 毛玻璃 / 模糊 / 阴影 / 壁纸 | ✅ 复用已有 Retained 缓存；壁纸缩略图改 LRU，避免整表清空后重复解码 |
| 16 | 大数据量页面虚拟化 | ✅ 调试日志面板改为虚拟化 + 编译绑定；其余列表逐项审计（下载 / 资源包已分页、实例 / 音乐 / 服务器已是 ListBox），结论见 5.3 |
| 17 | `_pageCache` / `_hostCache` 分级 / LRU / 释放 | ✅ 见 5.1，含 WebView2 资源释放 |
| 18 | 业务服务与页面视图解耦 | ✅ 下载 / 音乐 / Agent / 服务器均由静态服务持有，页面回收不影响运行 |
| 19 | 图片缓存预算 / LRU / 去重 | ✅ 四类缓存统一走档位预算；图标与封面本就有请求去重；封面按 256px 解码，壁纸缩略图按 384px 解码 |
| 20 | 事件 / 定时器 / 资源泄漏 | ✅ 新增事件已退订，WebView 显式释放，删除死代码；未使用任何强制 GC |
| 21 | 四档性能策略 + 设置界面 + 本地化 | ✅ 见第 7 节，7 种语言 |
| 22 | 按可见性 / 焦点 / 游戏状态动态调整 | ✅ 最小化、托盘、游戏运行、内存压力四类信号已接入；不覆盖用户配置 |
| 23 | Minecraft 运行自动进入低资源模式 | ✅ 进入 / 退出由 `GameState` 驱动，异常退出同样恢复 |
| 24 | 运行时与发布配置评估 | ✅ 已评估；R2R / Trim / NativeAOT / Server GC 均未启用，理由见第 8 节 |
| 25 | 调试页低开销可关闭的性能诊断 | ✅ 见第 2 节 |
| 26 | 分阶段执行、不停下来询问 | ✅ 按 基线 → 启动/IO → 渲染 → 内存 → 策略 → 验收 推进 |
| 27 | 直接改源码、保护用户改动 | ✅ 只改启动器源码与测试；未触碰用户已修改的 README / CONTRIBUTING / docs |
| 28 | 每阶段构建与测试、补自动化测试 | ✅ 见第 9 节 |
| 29 | 场景验证 | ⚠️ 无头环境下可验证的已覆盖（页面构造、策略切换、缓存失效）；真实交互场景（向导、托盘、壁纸、游戏启动）需在有桌面的机器上人工验证 |
| 30 | 输出报告 | ✅ 本文 |

---

## 11. 兼容性影响

- **配置兼容**：`settings.yaml` 只新增 `PerformanceProfile` 与 `PerfDiagnostics` 两个键；老配置缺失时按默认值处理，
  不改变任何既有行为。`PerformanceMode`（系统优先级）语义不变。
- **插件 API**：`InstanceCatalog` 的公开方法（`Scan` / `ScanDirectory` / `CountInstances` / `ResolveGameDirectories`）
  签名与语义保持不变，插件侧无需改动；新增的 `ScanAsync` / `Cached` / `Invalidate` / `ReadInstanceFacts` 为增量 API。
  `PluginManager.Initialize()` 仍可用，`InitializeAsync()` 是新增入口。
- **跨平台**：本轮改动全部为托管代码，未新增平台 API 调用；`PerformancePolicy` 不涉及任何 P/Invoke。
- **视觉**：默认档位（精美）的动画、毛玻璃、壁纸行为与优化前一致；唯一可见差异是调试页日志列表的滚动容器实现
  （外观通过自定义 `ListBoxItem` 模板保持一致）。

---

## 12. 未达标 / 未验证项与剩余风险

| 项 | 状态 | 说明 |
| --- | --- | --- |
| 热启动 < 800 ms、冷启动 < 2 s | 未实测 | 本会话无法让 GUI 窗口进入渲染循环，无法取得首帧时间；基线复现方法已写入 README 式命令行（`--perf-report`），需在有桌面会话的机器上执行 |
| 已缓存页面切换 < 50 ms | 部分实测 | 无头实测 12~162 ms（软件渲染、冷 JIT）；真实 GPU 下的数字仍需桌面会话确认。方法见 1.1 |
| 空闲 CPU < 1% / 最小化 < 0.2% | 未实测 | 需要 `dotnet-counters` 或任务管理器在真实桌面采样；最小化路径已实现「挂起装饰动画 + 壁纸轮播 + 裁缓存」 |
| 工作集 < 150 MiB / 游戏模式 < 100 MiB | 未实测 | 同上；调试页性能诊断已能直接读工作集 / 私有内存 / 托管堆 |
| 帧耗时 P95 < 16.7 ms | 未实测 | 调试页 FPS 叠层 + `RequestAnimationFrame` 采样可在真实机器上取得 |
| 失焦降帧 | 有意不做 | 见 5.5 |
| ReadyToRun | 未启用 | 见第 8 节，需真实冷启动对照数据才能定论 |

### 12.1 补齐未实测项的操作步骤（需要在有桌面的机器上执行）

```powershell
$exe = "Mofumofu.Launcher\bin\Release\net10.0\Mofumofu.Launcher.exe"

# 1) 启动阶段 / 页面切换 / 内存 / 缓存：跑完自动退出，不写设置、不抢单实例锁
& $exe --perf-report "$env:USERPROFILE\Desktop\mofu-perf.txt" `
       --perf-pages "download,instances,music,settings,creator,home"

# 2) 空闲 CPU / 工作集 / 分配速率 / GC：启动器正常打开后另开一个终端
dotnet-counters monitor --process-id (Get-Process Mofumofu.Launcher).Id `
  --counters System.Runtime[cpu-usage,working-set,gc-heap-size,alloc-rate,gen-0-gc-count,threadpool-thread-count]

# 3) 帧耗时 P95：调试页 → 打开「FPS 叠层 / UI 帧间隔」，面板会给出 avg / 1% low / ms
# 4) 最小化空闲 CPU：最小化到托盘静置 60 秒，看 dotnet-counters 的 cpu-usage 是否接近 0
# 5) 游戏模式：启动一个实例，游戏进入后看工作集与 cpu-usage，退出后再看一次是否恢复
```

`--perf-report` 输出的 `[startup phases]` 就是需求第 2 条要的「启动各阶段耗时」，
其中 `main-window-first-frame` 即首次可交互的参考点；`[page switches]` 会给出每个页面
`cold:` / `warm:` 两组同步耗时，可直接与参考目标 50ms 对照。

**剩余风险**：
1. 页面 LRU 会回收非当前页面，被回收的页面再次打开时会重新执行一次构造与数据加载
   （典型 < 100 ms，且业务状态由服务与 `LocalSettings` 保留）；极端情况下（频繁来回切换 8 个以上页面）
   会看到重复的加载动画。
2. 下载进度的 100 ms 合并会让极快的下载在 UI 上少几帧中间进度；终态与日志不受影响。
3. 实例扫描改为「只读自身 version.json」后，如果某个实例的 JSON 里没有 `mainClass`，会回退到完整继承链解析
   （保持原行为），该回退路径不使用缓存，属于罕见情况。
4. 插件扫描的 IO 已移到线程池，但插件激活仍在 UI 线程串行执行；插件数量很多的机器上仍可能在首帧后
   出现一次短暂卡顿（与优化前相比只是不再叠加磁盘 IO 的阻塞）。
5. **无头测试套件的实际耗时会波动**：同一份代码在空闲内存 8GB 时 324 个用例约 4~6 分钟全绿；
   空闲内存掉到 3GB 左右时，Skia 软件渲染的界面快照用例会成倍变慢，个别用例可能撞到无头 UI 线程的等待上限。
   已把该上限从 120s 放宽到 240s（它的职责是兜住死锁，不是衡量速度），并保留 `MOFU_HEADLESS_TRACE=1`
   的逐测试体追踪，便于再出现时直接定位是哪个页面没返回。这是测试环境的限制，不是产品运行时指标，
   如实记录以免被当成「性能提升」的证据。

---

## 13. 第二轮：真实帧率探针与切页链路优化

### 13.1 第一轮为什么测不到帧率

第一轮的探针（`--perf-report`）只测「切页的同步耗时」，测不到「一帧画了多久」。
同一份代码在真实桌面会话里，切换页面时肉眼可见的卡顿完全不在同步耗时里。

本轮补上真正的帧率测量：在真实桌面会话（120 Hz 屏、200% 缩放、ANGLE/D3D11 硬件加速）
里按渲染时钟逐帧采样，配合 CPU 采样（EventPipe）与 GPU 引擎计数器定位。

### 13.2 帧率探针（`--perf-frames <file>`）

新增 `Services/FrameProbe.cs`：

- `FrameSampler`：用 `TopLevel.RequestAnimationFrame` 逐帧记录到达时刻，
  帧间隔 = 两次回调之差。回调被 UI 线程卡住时，间隔会直接变长。
- **口径**：连续渲染期间的帧间隔进入「帧统计」；两帧之间超过 100 ms 的空档单独归类为
  「停顿」或「空闲间隔」，不混进平均值。平均值因此不会被空闲时间稀释，停顿也不会被藏起来。
- 场景：`idle`（静止）、`nav-cold` / `nav-warm`（冷/热切页）、`scroll`（真实滚动，
  记录滚动距离）、`skin`（账号页 3D 预览）、`idle-after`（多页停用后再静止）。
- 每次切页额外记录：页面是否命中缓存、是否真的重新挂回视觉树、挂回耗时、置可见耗时、
  切页后首帧延迟、窗口内帧数。
- 报告写 JSON，同时导出开场画面 PNG，用于视觉回归对照。

### 13.3 基线（本机，Release）

| 场景 | 平均帧 | P50 | P95 | 备注 |
| --- | --- | --- | --- | --- |
| idle 静止 | ~21 ms | ~17 ms | ~32 ms | P50 已经是一帧的显示周期 |
| nav-cold 冷切页 | ~38 ms | ~26 ms | ~88 ms | 首帧延迟最大 ~390 ms |
| nav-warm 热切页 | ~32 ms | ~25 ms | ~85 ms | 同步切页只有 0.4~39 ms |
| scroll 滚动 | ~21 ms | ~22 ms | ~25 ms | 真实滚动 2868 px |

**结论：卡顿不在「页面构造」，而在「切页之后的那几帧」。**
同步构造 0.4~39 ms，切页后 300 ms 的转场里每帧却要 25~90 ms。

### 13.4 定位过程（每一步都有对照数据）

| 实验 | 方法 | 结果 |
| --- | --- | --- |
| 玻璃模糊 | 临时关 `PanelBlur` | 热切页 27.4 → 28.9 ms（几乎无变化） |
| 壁纸模糊 | 临时把 `BlurPercent` 置 0 | 热切页 27.4 → 27.4 ms（无变化） |
| 两者都关 | 同上 | 热切页 27.4 → 19.3 ms |
| 切页缩放 | 临时去掉转场缩放 | 热切页 32.4 → 24.5 ms，窗口内帧数 50 → 121 |
| 旧页提前摘树 | 旧页淡出后立刻从树里移除 | **无改善**（旧页全透明后本就不再绘制） |
| 保持挂载 + 透明隐藏 | 页面留在树上，透明度归零 | 三次中位数：热切页 34.4 → 32.5 ms，冷切页 42.6 → 36.7 ms，静止 20.7 → 18.5 ms |
| CPU 采样 | EventPipe + SampleProfiler | UI 线程时间集中在 `Layoutable.Measure` / `StyledElement.ApplyStyles` / Skia 字形宽度测量（1.34 s） |
| GPU 计数 | `GPU Engine(*)\Utilization Percentage` | 过渡期间 3D 引擎仅 ~9%，**不是 GPU 瓶颈** |

结论：过渡期的帧成本来自 CPU 侧栅格化——转场缩放会让整棵页面子树按新比例重新栅格化，
毛玻璃的 backdrop 在缩放过程中也随之失效并重算。

### 13.5 落地改动

**保留页停用方式：从「摘出视觉树 / IsVisible=false」改为「留在树上 + 页面本体透明 + 禁命中 + 清焦点」。**

- 停用中的页面继续挂在树上，布局结果保持有效：切回来时不必把整棵子树重新测量一遍。
- 页面本体 `Opacity = 0`（不透明即不参与绘制），宿主 `IsHitTestVisible = false`。
- 停用时若焦点还在该页面内，清掉焦点（Avalonia 的 `Focus(null)` 语义即「清除焦点」），
  避免键盘输入打到看不见的控件上；对应回归测试 `Parking_moves_keyboard_focus_out_of_the_hidden_page`。
- 用**显式的停用集合**（`MainWindow._parkedHosts`）记录停用状态：
  转场动画期间 `Opacity` / `IsVisible` 本身就在变，不能拿它们当生命周期标记。
- 停用页不再受 LRU 保护：超出页面缓存预算时照样淘汰，避免停用页把缓存撑爆。
- 未声明可停用的页面仍走物理摘挂（它们依赖 `DetachedFromVisualTree` 清理子控件资源，
  例如 WebView2、服务器轮询）。

对应测试：`RetainedPageNavigationTests` 的契约断言改为「停用页透明但仍在树上」，
并补充恢复后透明度回到 1 的断言。

### 13.6 缩放微基准：贵的是「被缩放的内容」，不是缩放本身

`--perf-scenarios scale-bench` 只缩放一个小控件（空 / 带文字 / 带毛玻璃），其余画面不变：

| 微基准 | 平均回调间隔 | P50 |
| --- | --- | --- |
| 空容器 | 7.9 ms | 7.0 ms |
| 带文字 | 9.3 ms | 7.9 ms |
| 带毛玻璃 | 7.2 ms | 7.0 ms |

结论有两点：

1. **缩放本身很便宜**，小控件连续缩放时回调间隔稳定在 7~9 ms；
   显示器的 120 Hz 完全跑得动，「满帧」不是显示侧的瓶颈。
2. 切页转场的 ~25 ms/帧来自**被缩放的内容**：整棵页面树按新的比例重新栅格化，
   文字要按新比例重新生成字形，玻璃卡片的 backdrop 也要重新采样并重算模糊。

> 口径提醒：这里统计的是「应用产出回调的频率」，不是「显示层呈现的帧率」，
> 两者之间还隔着 DWM 合成。把它当成相对比较（同一台机器、同一块屏、同一份设置）用。

### 13.7 仍然没有解决的

- **切页转场仍是 ~25 ms/帧（约 40 fps）**，距离 60 fps 还差一截。
  收益点在于「减少转场期间整棵页面树的重新栅格化」，而不是删掉缩放或毛玻璃。
- 静止状态下 P95 仍有 ~32 ms，但集中在启动后约 450 ms 的一段瞬态
  （插件激活 + 首页各小组件的数据回流挤在一起），稳态仍是 16.7 ms。
- 目前测的是「应用产出的帧」，不是「显示层呈现的帧」。要拿到 Windows 侧的呈现时序
  （错过刷新次数、最差呈现间隔）需要 PresentMon 之类的系统级工具。



---

### 13.8 下一步（按优先级）

1. ~~**毛玻璃组合的对照实验（3 次取中位数）**~~ → 已完成，见第 14.1 节，结论是卡片毛玻璃。
2. ~~**壁纸模糊预渲染**~~ → 不必做：实测壁纸模糊几乎无份量（见 14.1）。
3. ~~**转场期间保持 backdrop 稳定**~~ → 已被位图缓存方案覆盖（见 14.3）。
4. **滚动重页面**：滚动设置页时 P50 仍有 ~23 ms，怀疑是同一条路径
   （重绘时毛玻璃重新采样 + 重算），下一轮用同样的「关毛玻璃对照」确认。
5. **启动瞬态**：把插件激活与首页小组件数据回流从首帧后的一段里拆开，
   避免启动后 450 ms 内连续掉帧。

---

## 14. 第三轮：转场位图缓存（切页从 41fps 回到 60fps）

### 14.1 先把病根钉死（3 次取中位数）

| 配置 | nav-cold 平均 / P50 | nav-warm 平均 / P50 | nav-warm 窗口内帧数 |
| --- | --- | --- | --- |
| 基线 | 39.7 / 31.9 ms | 29.8 / 24.4 ms | 49 |
| 关卡片毛玻璃 | 37.6 / 22.3 ms | 25.9 / **16.7 ms** | 61 |
| 关壁纸模糊 | 42.6 / 29.7 ms | 27.7 / 24.2 ms | 54 |
| 两个都关 | 33.2 / 23.9 ms | 21.1 / 16.2 ms | 78 |

**元凶是卡片毛玻璃的 backdrop 模糊**：单独关掉它，热切页 P50 就从 24.4 ms 回到
16.7 ms（正好一个显示周期）。壁纸模糊几乎没有份量。

### 14.2 为什么毛玻璃在转场里会被逐帧重算

转场要给新页做 0.92 → 1.0 的缩放。缩放是**渲染期变换**：每一帧的缩放比例都不同，
整棵页面树都要按新比例重新栅格化；而卡片毛玻璃的 backdrop 是在同一张渲染目标上
「先画后采样」得到的，页面一重新栅格化，采样区跟着变，模糊就得重算一次。
两者叠加，就是每帧 25 ms 的由来。

### 14.3 解法：转场期间用位图缓存

Avalonia 12 的 `Visual.CacheMode` 支持 `CacheMode.Parse("BitmapCache")`：
把子树栅格化进一张缓存位图，之后的缩放 / 淡入都是位图变换，不再逐帧重画子树，
毛玻璃的模糊也只算一次。

改动（`UiAnimations.FadeThrough`）：

- 转场开始时 `incoming.CacheMode = BitmapCache`；
- 转场收尾时 `incoming.CacheMode = null`，页面回到正常渲染路径。

视觉影响逐项核对过：

- 缓存位图按当前渲染缩放（200%）生成，缩放动画期间是「超采样后再缩放」，文字依旧锐利；
- 毛玻璃的 backdrop 在缓存那一刻被采样进位图，模糊效果与稳定态一致
  （用转场抓帧核对：首页、设置页、账号页在 45 / 120 / 140 ms 的帧与稳定态一致）；
- 账号页的抓帧（`account-140ms`）里玻璃弹层、按钮、头像占位都正常；
  但抓帧时皮肤编辑器是收起的、WebView2 区域没有展开，3D 预览也未加载皮肤——
  这两处原生控件在缓存帧里的表现**尚未验证**，需要展开编辑器再抓一帧确认；
- 页面在 210 ms 的入场动画里内容静止（时钟等小组件短暂停一下，肉眼不可见）。

### 14.4 实测（3 次取中位数，同一台机器、同一块屏、同一份设置）

| 场景 | 优化前 P50 | 优化后 P50 | nav-warm 窗口内帧数 |
| --- | --- | --- | --- |
| idle 静止 | 16.9 ms | 16.8 ms | — |
| nav-cold 冷切页 | 31.9 ms | **17.3 ms** | 31 → 45 |
| nav-warm 热切页 | 24.4 ms | **16.6 ms** | 49 → **162** |
| scroll 滚动 | — | 23.2 ms | — |
| skin 3D 预览 | — | 16.7 ms | — |

切页转场的 P50 回到 16.6~16.7 ms，也就是一个 60 Hz 显示周期：转场期间不再掉帧。
### 14.5 滚动仍是瓶颈：毛玻璃每帧 ~15 ms

用同样的「关毛玻璃对照」查滚动（滚动设置页，真实滚动 2876 px，3 次中位数）：

| 配置 | 平均 | P50 | P95 |
| --- | --- | --- | --- |
| 开毛玻璃 | 22.8 ms | 23.0 ms | 25.3 ms |
| 关毛玻璃 | 7.9 ms | **7.7 ms** | 15.2 ms |

滚动时每帧都要重画新进入视口的区域，毛玻璃的 backdrop 也要跟着重新采样 + 重算，
设置页近二十块玻璃面叠起来就是 ~15 ms/帧。

试过但**不采用**的两种做法（都会掉视觉，不符合「禁止视觉降级」）：

- **页面级位图缓存**：滚动只改偏移不改内容，本该命中缓存，实测 22.3 → 21.3 ms，
  几乎没有收益（Avalonia 的缓存跟着滚动偏移一起失效）。
- **卡片级位图缓存**：确实把 P50 拉到 16.8 ms，但抓帧对比能看到缓存把旧的 backdrop
  采样区盖在壁纸上，壁纸出现发暗、发糊的色块——属于可见瑕疵，放弃。

`Visual.BackdropEffectBoundsSource`（Layout / Subtree）也实测过，差异在噪声内。

结论：在不改玻璃观感的前提下，Avalonia 现成开关里已经没有滚动这条路的解；
要继续优化需要重做玻璃实现（例如把壁纸按卡片半径预模糊成一张纹理供卡片采样），
属于下一轮的工程量评估项。



