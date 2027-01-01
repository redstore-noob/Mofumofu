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
  --filter "FullyQualifiedName~InstanceCatalogPerformanceTests" `
  --logger "console;verbosity=detailed"

# MofuCore 回归
dotnet test tests\MofuCore.Tests\MofuCore.Tests.csproj -c Release
```

### 1.1 真实主窗口的无头测量（历史记录）

原 `MainWindowNavigationBenchmarkTests` 曾在无头平台构造真实 `MainWindow` 并计时；由于固定毫秒阈值会随 CI runner 负载波动，已改为不进入自动门禁。以下数据仅作历史参考：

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
- 预算默认 8 页、内存压力时减半（见第 6、7 节）；预算变化或进入游戏会话时立即重新裁剪；
- 语言切换重建页面时会同步清空 LRU 记录并保留 Agent 页。

页面业务状态（当前标签、选中项、滚动位置由各页保存在 `LocalSettings` 或服务里）不受回收影响；
正在进行的下载 / 音乐 / Agent 会话都由静态服务持有，与页面视图无关。

### 5.2 最小化 / 托盘时的动画挂起

`UiAnimations` 新增 `Suspended` 标志（不改 `Enabled` 用户设置），有效开关由用户设置、挂起标志与
性能策略（`PerformancePolicy.AnimationsAllowed`）共同决定：

- `Enabled` 的 getter 为 `_enabled && !_suspended && PerformancePolicy.AnimationsAllowed`，有效值变化时仍走同一个 `EnabledChanged` 事件；
- `NekoSwing` / `NekoPush` / `OreMotion` 的开关与窗口动画开关统一由性能策略联动；
- `MainWindow` 监听 `WindowState` / `IsVisible` 变化：最小化或收进托盘时挂起，恢复时按用户设置继续；
- 已有的持续动画控件（加载圈、语言地球、3D 皮肤预览等）都订阅了 `EnabledChanged`，因此不需要逐个改。

同时壁纸轮播在最小化 / 托盘或性能策略停用动效时暂停计时器（关闭档，或动态档游戏运行中），当前这张保持显示（不会变空白）。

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

`UiAnimations.DecorativeFrameMilliseconds`：主窗口失焦或性能策略停用动效时装饰性动画的帧间隔从 16ms
放宽到 33ms（约 30fps），其余情况保持 16ms。目前只作用于不确定进度的加载圈（`GradientSpinner`）——
它是纯装饰、降帧不可见；语言地球的惯性 / 吸附、页面过渡、按钮涟漪等**交互**动画一律保持满帧，
避免为了省资源牺牲手感（`AGENTS.md` 也明确禁止主动降级实现效果）。

`MainWindow` 的 `Activated` / `Deactivated` 负责同步 `UiAnimations.WindowActive`。

---

## 6. 内存与缓存

| 缓存 | 优化前 | 优化后 |
| --- | --- | --- |
| 页面 / 宿主 | 无上界，访问过就永久持有 | 固定预算 LRU（默认 8 页，内存压力时 4 页），保护当前页与会话页 |
| `ResourceIconCache` | 固定 256 条 | 固定预算 256 条，内存压力时 128 条 |
| `CoverCache` | 固定 128 条 | 固定预算 128 条，内存压力时 64 条 |
| `WallpaperThumbnails` | 超过 96 条**整表清空**（下一次滚动要全部重新解码） | 按预算 LRU（默认 96 条，内存压力时 48 条），只淘汰最久未用 |
| `SkinHeadService` | 按账号名缓存（天然有界） | 不变，仅补充 `CachedCount` 供诊断 |
| `CoverCache` 解码尺寸 | 按原图解码（远程封面常见 1000px 以上） | 统一 `DecodeToWidth(256)`，覆盖 3x 屏下的列表 / 播放器显示尺寸 |
| `InstanceCatalog` | 每次扫描都新建全部对象，图标 `IconCache` 字段实际未使用（死代码） | 摘要 / mod 计数增量缓存，删除未使用的字段 |

**内存压力自适应**：`PerformancePolicy.UnderMemoryPressure` 用 `GC.GetGCMemoryInfo()` 判断系统内存占用，
最多每 30 秒采样一次（只有一次结构体读取，不产生可观测开销）。命中压力时所有缓存预算减半，
缓存下次淘汰时自然收缩；同时 `TrimCaches()` 会在进入游戏会话、最小化 / 收进托盘这两个时机
主动把所有图片缓存压回预算。缓存预算不再随动效策略档位变化。

另外：

- `InstanceActions` 等静态事件在 `MainWindow.OnClosed` 里已完整退订，本轮新增的 `PerformancePolicy.Changed`
  也补上了退订，避免窗口关闭后仍被静态事件持有；
- 常规导航 / 渲染路径里不调用 `GC.Collect()` 或清空工作集。第九轮（§22）的闲置回收只在最后一次交互或导航后静默 2.5 秒、由后台线程执行，不在页面切换计时区间内，也不改变任何画面或交互效果。

---

## 7. 性能策略与游戏会话

`Services/PerformancePolicy.cs` 把「性能策略」精简为三档动效策略：

| 策略 | 动效 | 游戏运行中 |
| --- | --- | --- |
| 精美（默认） | 全部动效（含窗口动画） | 保持开启 |
| 关闭 | 全部动效停用（含窗口动画） | 保持关闭 |
| 动态 | 全部动效（含窗口动画） | 自动停用，游戏结束后恢复 |

- **默认策略是「精美」**，即旧版本的行为与观感完全一致；老配置没有该键时按「精美」处理，不会静默降级。
- 切换立即生效并持久化到 `settings.yaml` 的 `PerformanceProfile`；设置页「性能策略」下拉为
  精美（所有动效） / 关闭 / 动态（游戏运行时关闭），7 种语言全部补齐文案。
- 旧版本的「均衡」迁移为「精美」（保留全部动效），「轻量 / 游戏」迁移为「关闭」，避免升级后无意中恢复满速动效。
- 页面缓存（8 页）、图标（256）、封面（128）、壁纸缩略图（96）改为固定预算，不再随策略档位变化；
  系统内存压力时统一减半，`TrimCaches()` 在进入游戏会话与最小化 / 收进托盘时主动裁剪。
- 游戏会话：`GameState.Start()` → `PerformancePolicy.EnterGameSession()`，
  `GameState.Stop()`（含启动失败 / 取消 / 异常退出，由 `LaunchController.OnCompleted` 统一触发）→ `LeaveGameSession()`。
  用户选择的策略在游戏期间不会被改写（`Profile` 保持不变，只是叠加 `GameSessionActive`）；「动态」在
  `GameSessionActive` 期间关闭全部动效，退出后自动恢复。
- 动效开关统一汇总到 `PerformancePolicy.AnimationsAllowed`：`UiAnimations.Enabled` 的有效值、
  `NekoWindow.GlobalAnimationsEnabled`、壁纸轮播与装饰帧间隔都以它为准；`UiAnimations.Enabled` 与
  `LocalSettings.Current.WindowAnimations` 这类用户原始偏好不会被策略改写。策略变化时在 UI 线程
  同步引擎开关与窗口动画，并触发 `UiAnimations.EnabledChanged` 与 `PerformancePolicy.Changed`。
- 按现有架构，启动器同一时刻只托管一个启动会话（`LaunchController` 是单例串行启动），
  因此「多实例游戏」不涉及本进程的状态计数；玩家自己另开的游戏本就不在跟踪范围内。
- 优先级（`SetPriorityClass` / EcoQoS / QoS / nice）随早先下线的「性能模式」一起保持关闭：
  启动器不再申请高进程优先级，也不再关闭 EcoQoS 节流。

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
| `PerformancePolicyTests` / `PerformancePolicyUiTests` | 策略恰为三档（精美 / 关闭 / 动态）；关闭与动态档停用全部动效、精美档游戏期间仍开启；动态档随游戏会话停用与恢复；窗口动画开关联动与通知；用户原始开关不被策略改写；旧配置值迁移；策略持久化；内存压力下预算减半；`TrimCaches()` 对每个策略安全；页面预算覆盖仅在值变化时通知 |
| `DebugViewPerfTests` | 性能探针报告的四段格式契约（启动阶段 / 页面切换 / 内存 / 缓存）；计时器登记表如实反映启停 |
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
| 13 | RequestAnimationFrame / 降帧 | ✅ 最小化 / 隐藏时停止；装饰性加载圈在失焦 / 策略停用动效时降到 ~30fps，交互动画保持满帧（5.5） |
| 14 | 减少布局重算、纯视觉动画 | ✅ 检查后未发现需要改动的热路径；未新增任何宽度 / 边距动画 |
| 15 | 毛玻璃 / 模糊 / 阴影 / 壁纸 | ✅ 复用已有 Retained 缓存；壁纸缩略图改 LRU，避免整表清空后重复解码 |
| 16 | 大数据量页面虚拟化 | ✅ 调试日志面板改为虚拟化 + 编译绑定；其余列表逐项审计（下载 / 资源包已分页、实例 / 音乐 / 服务器已是 ListBox），结论见 5.3 |
| 17 | `_pageCache` / `_hostCache` 分级 / LRU / 释放 | ✅ 见 5.1，含 WebView2 资源释放 |
| 18 | 业务服务与页面视图解耦 | ✅ 下载 / 音乐 / Agent / 服务器均由静态服务持有，页面回收不影响运行 |
| 19 | 图片缓存预算 / LRU / 去重 | ✅ 四类缓存统一按固定预算 + 内存压力减半；图标与封面本就有请求去重；封面按 256px 解码，壁纸缩略图按 384px 解码 |
| 20 | 事件 / 定时器 / 资源泄漏 | ✅ 新增事件已退订，WebView 显式释放，删除死代码；未使用任何强制 GC |
| 21 | 三档动效策略 + 设置界面 + 本地化 | ✅ 见第 7 节，7 种语言 |
| 22 | 按可见性 / 焦点 / 游戏状态动态调整 | ✅ 最小化、托盘、游戏运行、内存压力四类信号已接入；不覆盖用户配置 |
| 23 | Minecraft 运行自动进入游戏会话 | ✅ 进入 / 退出由 `GameState` 驱动，异常退出同样恢复；动态档自动停用动效，精美档保持 |
| 24 | 运行时与发布配置评估 | ✅ 已评估；R2R / Trim / NativeAOT / Server GC 均未启用，理由见第 8 节 |
| 25 | 调试页低开销可关闭的性能诊断 | ✅ 见第 2 节 |
| 26 | 分阶段执行、不停下来询问 | ✅ 按 基线 → 启动/IO → 渲染 → 内存 → 策略 → 验收 推进 |
| 27 | 直接改源码、保护用户改动 | ✅ 只改启动器源码与测试；未触碰用户已修改的 README / CONTRIBUTING / docs |
| 28 | 每阶段构建与测试、补自动化测试 | ✅ 见第 9 节 |
| 29 | 场景验证 | ⚠️ 无头环境下可验证的已覆盖（页面构造、策略切换、缓存失效）；真实交互场景（向导、托盘、壁纸、游戏启动）需在有桌面的机器上人工验证 |
| 30 | 输出报告 | ✅ 本文 |

---

## 11. 兼容性影响

- **配置兼容**：`settings.yaml` 的 `PerformanceProfile` 现在只使用 `Beautiful` / `Off` / `Dynamic`；老配置缺失时按默认值处理。
  旧值按「均衡 → 精美、轻量 / 游戏 → 关闭」迁移。`PerformanceMode`（系统优先级）键已随功能下线移除，老配置里残留的该键会被忽略。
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
### 14.6 滚动的开销模型与逐页数据

先分清「模糊计算」与「backdrop 采样」各占多少（滚动设置页，同一次运行内对照）：

| 配置 | P50 |
| --- | --- |
| 原始（半径 24） | 22.1 ms |
| 半径改成 1 | 18.7 ms |
| 完全去掉效果 | 7.3 ms |

模糊半径从 24 降到 1 只省 3.4 ms，去掉效果省 15 ms —— 贵的不是模糊计算，
是**每块玻璃面每帧都要把 backdrop 拷进离屏纹理**（滚动时内容在变，无法复用）。

逐页实测（滚动 2700~2900 px，P50）：

| 页面 | 开毛玻璃 | 关毛玻璃 |
| --- | --- | --- |
| 设置 | 21.9 ms | 7.6 ms |
| 创作 | 33.1 ms | 7.5 ms |
| 音乐 | 30.7 ms | 7.5 ms |
| 实例 | **55.4 ms** | 6.6 ms |
| 下载 | 22.1 ms | 7.7 ms |

代价随页面上玻璃面的数量与面积增长：实例页有真实实例卡片，最重（18 fps）。

试过但**不采用**的做法：

- **页面级位图缓存**：几乎无收益（22.3 → 21.3 ms），缓存跟着滚动偏移一起失效。
- **卡片级位图缓存**：能到 16.8 ms，但抓帧能看到旧 backdrop 采样区盖在壁纸上发暗发糊。
- **给壁纸层加位图缓存**：结果不可靠——实例页 51 → 8 ms 的大幅改善，
  设置页却从 22 → 81 ms 反而更差（缓存失效时机不可控），不能作为产品改动。
- **`Visual.BackdropEffectBoundsSource`（Layout / Subtree）**：差异在噪声内。

结论：这是 Avalonia 的 backdrop 特效在「大面积、多玻璃面、持续重绘」场景下的固有代价，
启动器侧现成的开关里没有解。要继续优化只有两条路：
重做玻璃实现（把壁纸按卡片半径预模糊成一张纹理供卡片采样），
或者减少玻璃面数量/面积——后者是视觉降级，不做。

## 15. 页面打开速度与打开动画

### 15.1 先修正测量口径

这一轮发现之前有两处口径问题，都会把结论带偏：

- **滚动场景要限定在当前页面宿主内找 ScrollViewer**。已停用页面仍挂在树上（保留挂载），
  整棵树里挑「内容最高」的滚动容器可能挑到看不见的页面，量到的既不是当前页也不是真实滚动。
- **滚动要由渲染帧驱动，不能用 `Task.Delay(16)`**。Windows 的定时器精度约 15.6 ms，
  等于把每个滚动步限到 64 Hz；120 Hz 屏上量到的是定时器分辨率，不是界面出帧能力。
  改成在 `RequestAnimationFrame` 回调里推进偏移后，同一次滚动的距离在各变体间才严格一致。
- 新增 **CPU/帧** 指标（`Process.TotalProcessorTime` 差分 ÷ 滚动帧数），用来绕开 vsync 量化：
  帧间隔只会在 8.3 / 16.7 / 25 ms 这几档跳，CPU 时间才能看出 1~2 ms 的差异。

### 15.2 切页基线（3 次中位数，200% DPI）

冷打开（进程内第一次打开该页）：

| 页面 | 同步耗时 | 其中挂树 | 首帧延迟 | 转场窗口最长空档 |
| --- | --- | --- | --- | --- |
| 实例 | 101.7 ms | 64.2 ms | 338 ms | 232 ms |
| 主页 | 0.4 ms | 0 | 24 ms | 118 ms |
| 设置 | 52.1 ms | 17.6 ms | 52 ms | 340 ms |
| 创作 | 49.0 ms | 37.9 ms | 50 ms | 241 ms |
| 下载 | 49.6 ms | 20.6 ms | 217 ms | 338 ms |
| 音乐 | 51.2 ms | 12.0 ms | 51 ms | 129 ms |
| 账号 | 41.7 ms | 14.6 ms | 42 ms | 187 ms |

热打开（同一进程内再次打开）：实例/下载/音乐/设置已是 0.4~1.3 ms，
但**创作 57.9 ms、主页 60.4 ms、账号 56.2 ms**——这三页当时没有实现保留停用，
每次打开都要重新挂视觉树（样式、模板、布局全部重跑）。

### 15.3 已落地：主页与创作页改为保留停用

两页都没有跟着视觉树生命周期走的计时器或订阅（创作页工具页构建后一直缓存），
因此可以直接实现 `IRetainedPage`：停用 = 保留挂载 + 透明 + 不接收输入，切回来不再重挂。

热打开实测（3 次中位数）：

| 页面 | 改前 | 改后 |
| --- | --- | --- |
| 创作 | 57.9 ms | **0.4 ms** |
| 主页 | 60.4 ms | **0.6 ms** |

账号页暂时不动：它持有 WebView2 子窗口，停用后原生窗口可能留在页面上，
必须先在真实桌面会话里验证「开着皮肤编辑器切页」，本轮没有条件做这一步。

### 15.4 页面预热

冷打开的同步耗时里，挂树（样式应用 + 模板 + 布局）占大头，这部分只能靠「提前做」消掉：
首帧之后利用空闲时间把最常用的页面**创建 + 挂一次树 + 立刻按停用状态收起来**，
用户真正点开时走的就是保留页路径。

实现要点：

- 顺序 `instances → settings → download → creator`，每页之间留 200 ms 给用户输入和动画让路。
- 不超过 `PerformancePolicy.PageCacheBudget`，避免预热把用户真在用的页面挤掉。
- 音乐页不预热：启用会扫描本地曲库并启动播放位置计时应答，放后台做反而抢 I/O。
- 探针模式与无头测试都不预热（`PerfTrace.ProbeMode` / `FrameProbe.ProbeMode` /
  没有桌面生命周期），否则冷打开的数据会变成「热」的，量不出真实开销；
  诊断时用 `MOFU_PROBE_ALLOW_PREWARM=1` 显式打开对比。

### 15.5 滚动：预模糊底图已验证可行（尚未落地）

「把静态背景预模糊成一张位图、卡片按自身位置采样它」这条路的实测（200% DPI，p50 / CPU 每帧）：

| 方案 | 设置页 | 创作页 |
| --- | --- | --- |
| 现状（每卡各自截背景） | 25.0 ms / 14.6 ms | 25.0 ms / 17.8 ms |
| 完全关掉毛玻璃 | 16.7 ms / 7.5 ms | 16.7 ms / 5.3 ms |
| 共享玻璃层 | 24.9 ms / 12.4 ms | 16.7 ms / 5.7 ms |
| 预模糊底图（每帧改采样矩形） | 16.7 ms / 7.5 ms | 33.5 ms / 16.7 ms |
| 预模糊底图（变换对齐） | 16.9 ms / 7.5 ms | 24.8 ms / 8.8 ms |

设置页：换成预模糊底图后 25.0 → 16.7 ms，CPU/帧与「完全关掉毛玻璃」持平，
并且同一滚动位置的抓帧与原版**逐像素一致**（mean 0.00 / max 0），属于零成本零视觉差异。

创作页：成本从 +12.5 ms 压到 +3.5 ms，但仍差一点翻不过 60 fps 的坎；
像素比对也发现 3.95% 的像素有差异，差异集中在「对应游戏版本」下拉框里
**嵌套在父卡片里的 4 块小玻璃**——它们背后是父卡片，而预模糊底图里只有窗口背景。
要收掉这一段，需要让玻璃层跟着卡片走（每帧只写渲染变换）并单独处理嵌套玻璃，
属于下一轮的工作量。

> 设置页那一条已在第 16 节落地（写进 `NekoCard` 模板本身）；创作页的嵌套玻璃仍未处理。

---

## 16. 第四轮：设置页为什么最卡（预模糊底图落地）

### 16.1 现象

用户反馈「设置页最卡」。真机（120 Hz、200% 缩放、Release）实测滚动：

| 页面 | 视口内玻璃面 | 玻璃总面积（设备像素） | P50 | P95 | CPU / 帧 |
| --- | --- | --- | --- | --- | --- |
| 设置 | 2 | **1,273,280** | 25.1 ms | 33.8 ms | 19.6 ms |
| 下载 | 1 | 755,972 | 16.7 ms | 18.6 ms | 11.3 ms |
| 实例 | 6 | 724,324 | 17.0 ms | 25.6 ms | 9.1 ms |
| 创作 | 6 | 1,146,752 | 25.1 ms | 33.4 ms | 13.6 ms |

设置页只有两块卡，却比六块玻璃的实例页慢一倍。

### 16.2 病根：不是玻璃「面数」，是模糊总面积

同一页内把玻璃面逐块摘掉（`cap0` / `cap1` / `only0` / `only1` 诊断变体，设置页）：

| 变体 | 保留的玻璃 | P50 | CPU / 帧 |
| --- | --- | --- | --- |
| 原样 | 两块（1.27M px） | 25.1 ms | 19.6 ms |
| cap0 | 一块都不留 | 16.8 ms | 10.3 ms |
| cap1 | 只留第一块（0.50M px） | 16.8 ms | 9.1 ms |
| only0 | 只留第一块 | 17.1 ms | 9.5 ms |
| only1 | 只留第二块（0.77M px） | 16.9 ms | 7.6 ms |

**单块 0.77M px 完全免费，两块 1.27M px 立刻掉一个 vsync。** 也就是说这项开销随
「每帧要重新截背景 + 重算模糊的设备像素总量」增长，与卡片数量、层数无关
（把两块合并成一层玻璃也从 25.1 → 25.4 ms，没有收益）。
设置页的卡片又宽又高（692×180、692×314 DIP，2x 屏就是 1.27M px），恰好越过这道坎。

### 16.3 解法：预模糊壁纸 + 按自身位置采样

壁纸在一次运行里是静止的，卡片的 backdrop 其实就是「同一张壁纸 + 同一个模糊」。
于是把窗口背景（壁纸 + 渐变 + 光斑）**先渲染成一张已经模糊好的位图**，
卡片用 `ImageBrush` 按自己在窗口里的位置去采样它：

- 采样坐标写在笔刷的 `DestinationRect` 上，卡片本地坐标里把壁纸原点平移到 `-卡片屏幕坐标`；
- 滚动时每帧只写一次笔刷矩形，**不改布局、不重算模糊**；
- 玻璃层挂在 `NekoCard` 模板里、位于卡片本体之下，所以停用页、转场位图缓存、3D 荡入
  这些既有语义全部照旧继承，不需要额外的挂起 / 恢复逻辑。

代码：`Mofumofu.Launcher/Services/PreBlurGlass.cs`（快照、准入、逐帧采样）、
`NekoUI/Controls/NekoCard.cs`（模板新增 `PART_GlassBackdrop`）。

### 16.4 实测（设置页滚动，3 次取中位数）

| 配置 | P50 | P95 | CPU / 帧 |
| --- | --- | --- | --- |
| 改动前（原生 backdrop） | 25.1 ms | 33.8 ms | 19.6 ms |
| 改动后（预模糊底图） | **16.7 ms** | **18.6 ms** | 13.0 ms |
| 完全关掉毛玻璃（下限参考） | 16.7 ms | 18.6 ms | 9.8 ms |

与「没有毛玻璃」只差 CPU 侧那几 ms（95% 卡片底色 + 玻璃层多一次合成），帧时间已经是满帧。
切页回归：设置页热开 14.1 → 13.0 ms，冷开 75.6 → 53.2 ms，没有回退。

### 16.5 逐像素核对

抓帧改为**按真实缩放（2x）**渲染后再比对，六个分栏逐一对照（`MOFU_PREBLUR=0` 关掉本机制取基准）：

| 分栏 | 差异像素 | 说明 |
| --- | --- | --- |
| 游戏 & Java | 600（一个 62×17 区域） | 「可用内存 x.xx GiB」实时数值不同 |
| 通用 | 0 | 逐像素一致 |
| 界面 / 下载与网络 / AI / 关于 | 0 | 逐像素一致 |

口径说明：

- 1x 抓帧下通用 / 关于两栏会出现文字**灰阶抗锯齿 vs ClearType** 的差异（0.67% 像素）。
  这是 1x 合成层上的渲染差异，产品实际跑在 2x（本机 200% 缩放），2x 抓帧为 0 差异；
- 早期把卡片底色挪进内层 Border 的版本会在 1px 描边上露出壁纸（0.045% 像素、max 114），
  现已改成「玻璃层在整张卡片之下、底色与描边留在卡片本体」，描边合成结果与原版一致。

### 16.6 准入条件与失效路径

只有「快照与原生 backdrop 等价」时才启用，任何一条不满足就保持原生毛玻璃：

- 壁纸在一次运行内不变：图片 / 启动轮换可以；真正的轮播（多张 + 定时器）与视频壁纸不行；
- 卡片在 `PageHost` 的页面里，且从卡片到宿主之间没有半透明 / 不透明底色、特效或嵌套卡片；
- 快照已就绪。构建是同步渲染 + 模糊（实测 83~102 ms），放在**首帧后的空闲**里做
  （`PreBlurGlass.Prewarm`），不在打开页面那一下；
- 壁纸变化、主题变化、窗口尺寸 / DPI 变化都会作废快照并重建；重建完成前窗口用原生毛玻璃顶上，
  两者画面一致，切换看不出跳变。

诊断开关：`MOFU_PREBLUR=0` 强制走原生毛玻璃，用来做同一位置的抓帧对照。

### 16.7 仍然没解决的

- **创作页仍是 25.1 ms**：它的玻璃面里有嵌在父卡片内部的 4 块小玻璃，背后是父卡片而不是壁纸，
  按当前准入条件会整体退回原生毛玻璃。要收掉需要让玻璃层跟着卡片走并单独处理嵌套玻璃。
- 分栏切换本身的同步耗时（构造分栏内容）仍是 15~86 ms，切栏动画期间帧数只有 2~21 帧；
  这是内容构造 + 异步数据回流，与毛玻璃无关，属于下一轮的工作。
- 只覆盖 `NekoCard` 做的卡片；用普通 `Border` + `setting-group` 类做的分组仍是原生 backdrop。

## 17. 侧栏（NekoSideView）统一切页与工具页进入逻辑

### 17.1 起点：五处 NekoSideView，三套切页

| 使用处 | 内容区 | 切页动画 |
| --- | --- | --- |
| 创作中心 `CreatorView` | 控件内置内容区 | `NekoDrift` 竖向漂移 |
| 下载页 `DownloadView` | 手写 `TabHost` + 8 个面板 | `UiAnimations.SwingSwap` 透视荡入 |
| 设置页 `SettingsView` | 手写分栏栈（懒构建 + 跨分栏搜索） | `SwingOut` → `SwingIn` 串行 |
| 音乐页 `MusicView` | 三栏面板直接切 `IsVisible` | 无 |
| 调试页 `DebugView` | 控件内置内容区 | `NekoDrift` |

同一个侧栏控件在不同页面里给出三种手感；下载页还自己维护了一套面板可见性、ZIndex 与交叉过渡。

> 注：第六轮后创作中心已拆分工具页、调试页改为两个独立控件窗口，二者不再使用 `NekoSideView`；工具页入口的最新实现见第 19 节。

### 17.2 统一：推页引擎 `NekoPush`

`NekoUI/Services/NekoPush.cs` 取代 `NekoDrift`（已删除），侧栏切页全项目只此一套：

- **手感**：两层内容沿导航方向同向推进——新页从导航方向推入 28px、缩放由 98.2% 回到 100%，
  旧页被同一方向推走 16px（视差）并淡出；缓动是 MD3 emphasized decelerate（0.05, 0.7, 0.1, 1）。
  与标签页的透视「荡入」（`NekoSwing`）保持两种手感：侧栏是纵向的平面「纸」，标签页是横向带近大远小的「门」。
- **一个帧循环**：一次交叉切换只跑一个 `RequestAnimationFrame` 链、两层共用一条时间线；
  旧的 `NekoDrift.Swap` 每层各起一个循环、每帧各读一次时钟。
- **位图缓存**：被推走的旧页在过渡期间挂 `BitmapCache`（内容不再变化，整页含毛玻璃 backdrop 只栅格化一次），
  收尾 / 被打断 / `Reset` 时一定还原。
- **可打断**：每层记录最近一帧的姿态，中途再次切页从当前姿态接力，不会先闪回起点。
- **看不见就不播**：宿主页面停用（`IsEffectivelyVisible == false`）时直接落位，不跑帧循环。

`UiAnimations` 新增 `PushIn / PushOut / PushSwap` 转发，`SyncEngines()` 同时镜像 `NekoPush.Enabled`。

### 17.3 各使用处收敛到同一套

- **NekoSideView 内置内容区**：改用 `NekoPush`；新增只读 `PaneWidth`（宿主把浮层对齐到内容区时用）。
- **下载页**：面板改为挂到导航项的 `Content` 上，由控件自己的内容区承载——删掉 `TabHost`、
  手写的面板可见性 / ZIndex 循环与 `SwingSwap`；详情浮层（安装面板 / 资源详情）不再隐藏 `TabHost`，
  而是收起内容区（`SideTabs.ShowContent = false`），浮层左边界跟着 `PaneWidth` 走。
  只有选中的那一页会真正挂上视觉树。
- **设置页**：分栏栈结构不动（跨分栏搜索要求所有分栏同时可见），切页动画换成 `PushOut` → `PushIn`。
- **音乐页**：来源切换导致面板形态变化（本地三栏 ↔ 整幅列表）时走 `PushSwap / PushIn / PushOut`。

### 17.4 工具页进入每个界面的逻辑（创作中心，第六轮已拆分）

- **空闲预热**：进入创作中心后以 `DispatcherPriority.Background` 一次一页地把还没建过的**内置**工具页建好
  （每建完一页就把控制权还给渲染与输入）；之后进入任何工具界面都不再在点击那一刻同步建整棵页面树。
  插件注册的工具保持按需构建：页面工厂是插件自己的契约，提前调用可能触发它没预期的副作用。
  预热失败只记日志，真正选中时照常重试。
- **写入延后**：切换工具不再同步 `LocalSettings.Save()`；内存值立刻生效，停手 600 ms 或离开页面时统一落盘。
- **重复选中直接短路**：已经停在目标工具上时不再重设选中项、不再写盘、不再复位滚动。
- **进入即回顶**：进入工具页时把最外层滚动容器复位到顶部（内层列表保留自己的位置）。
- **第六轮拆分后的形态**：侧栏导航已移除，改为「工具列表 + 独立工具页」双视图（`ToolCatalogGrid` 自适应 1~4 列、
  页面带统一返回按钮与页头），工具目录变化时重建列表卡片并清理已移除工具的缓存；当前工具被移除时回列表页。
  完整说明见第 19 节。

### 17.5 验证

- `dotnet build Mofumofu.slnx`：0 错误。
- `dotnet test tests/Mofumofu.Launcher.Tests`：受影响范围 22 项全过（含新增的两条回归）。
- 新增回归：`CreatorViewPrewarmsBuiltinToolPagesSoEntryIsInstant`、`Panels_are_hosted_by_the_side_view_items`。
- 未实测：没有在带显示器的机器上跑 `--perf-frames` 对照，推页动画的帧时间与下载页新版宿主布局的
  实际观感都没有实测数据。

## 18. 第五轮：OreUI 主题热切换与渲染路径

这一轮不是继续压 Neko 毛玻璃，而是让 OreUI 界面风格（深 / 浅）与 NekoUI 之间的热切换本身不产生多余开销，
并把 OreUI 排除在 Neko 专属的毛玻璃构建路径之外。

### 18.1 切换只做必要的工作

- **风格切换判定**：`ThemeManager.Apply` 用 `_appliedOreUiStyle` 记住上一次界面风格。同一风格内只切深浅时
  只改共享画刷的颜色与常量（`SolidColorBrush` 原地改色；`OreTheme.AssignOrUpdate` 遇到值没变的形状令牌 /
  画刷直接跳过），不重挂样式表、不重建页面。
- **隐式主题只刷新一次**：Avalonia 只增删 `Application.Styles` 不会让已挂载控件重新解析隐式 `ControlTheme`。
  `ThemeManager` 缓存 `StyledElement.ReevaluateImplicitTheme` 的委托，只在 NekoUI ↔ OreUI 真的变化时
  遍历已打开窗口（`WindowOpenedEvent / WindowClosedEvent` 弱引用表 + 桌面窗口）求值一次；
  同风格内深浅翻转不触发整树遍历。NekoWindow 外壳与 NekoCard 等换皮立即生效。
- **图标配色单次通知**：OreUI 的强制黑白通过 `IconParkIcon.ForcedPaletteMode` 注入；风格切换时 setter 自己
  通知一次，只有强制模式没变（仅深浅翻转）才补一次 `NotifyPaletteChanged`，不再重复触发全部图标重绘。

### 18.2 OreUI 不进毛玻璃路径

- `GlassEffects.IsActive()` 在 OreUI 恒为 `false`，`PreBlurGlass.Prewarm` 在 OreUI 直接返回：
  启动后空闲时不再预渲染、模糊一张底图。保留的页面走 `GlassEffects.ApplyToPage` 清掉 Neko 时期的模糊。
- `GlassEffects.Refresh` 记录上一次整树应用后的开关状态（`_lastAppliedActive`）：OreUI 下玻璃已经清干净后，
  切深浅 / 调整壁纸模糊与压暗 / 改背景不透明度都不再触发全窗口扫描；首次从 Neko 切进 OreUI 仍会扫一次，
  把保留下来的 Agent / 插件页上的原生 backdrop blur 清掉。
- `PreBlurGlass` 补上失效路径：订阅 `ThemeManager.ThemeChanged`，并在 `MainWindow` 检测到背景不透明度
  变化时调用 `Invalidate()`，避免 Neko 深浅切换或拖背景不透明度后，预模糊卡片仍采样旧主题 / 旧透明度的快照。
  同时它的 `Evaluate` 在 `GlassEffects.BlurActive == false` 时直接退出，不再把卡片记进候选表、也不扫窗口树。

### 18.3 热切换的页面边界

- `MainWindow.RebuildCachedPagesForStyle()` 在 `DispatcherPriority.Background` 执行一次：只释放并重建内置页面
  （Home / Download / Instances / Servers / Settings / Creator 等），保留 `mofuagent`（会话与草稿）和
  `ext:` 插件页；保留下来的页面重跑一次 `GlassEffects.ApplyToPage` 清掉 Neko 特效。
- Agent 页里写死的 AGENT 徽标圆角改为 `UiShapes.BindCorner(..., "ShapeChip")`，Neko 设置分组卡片也使用
  动态形状令牌；启动台只在打开状态下随 `BuildStartMenu` 重排图标，普通开始菜单的工具下拉展开状态在重建后保留。
- 补齐 `OreCustomControls` 对 `NekoImageSideView` 与 `NekoInfoBar` 的覆盖：下载页加载器的图片图标侧栏沿用
  Ore 侧栏外壳，不再回落到 Neko 圆角 / 辉光模板；通知条把本体圆角、描边与内边距暴露为样式属性，
  OreUI 下使用直角与 2px 硬描边，切回 NekoUI 恢复原值。
- 修复 `NekoSideView` 模板重建时的内容父级冲突：OreUI 深浅翻转让模板重新求值时，旧模板的
  `PART_SelectedContentPresenter` 仍持有页面内容，新呈现器接管会抛「已有视觉父级」异常；现在先摘掉旧呈现器
  的 `Content` / `ContentTemplate` 并重置内容就绪标记，避免在模板应用过程中同步重铺内容。

### 18.4 本地化资源刷新幂等化

- 测试全量运行时发现：`Localization.Initialize()` / `SetLanguage()` 每次都会清空并重写应用级资源字典里的全部 `L.*` 键。
  `Application.Resources` 每次写入都会通知所有已挂载窗口刷新整棵可视树；测试里用同一语言反复初始化时，
  数千次通知会把无头 UI 线程拖到单题几十秒，并让排在后面的用例超过等待上限。
- 现在语言表只从嵌入资源装载一次；目标语言与最近一次已应用语言一致、且应用资源仍在时跳过整批删除 / 重写，
  仍保留 `LanguageChanged` 通知与设置保存语义。全量测试耗时从之前的约 10.96 分钟降到约 1.47 分钟。

### 18.5 真实主窗口与工具入口的回归证据

- `StartMenuToolsTests`：在真实 `MainWindow` 上验证两种工具入口。普通开始菜单的「工具」标题行展开为下拉框
  （全部工具 + 「打开工具页」），点具体工具后收起菜单并进入工具页选中对应工具；全屏启动台的顶层入口里工具
  表现为文件夹（顶层没有摊平的工具项），点开文件夹后展示全部工具，点工具直接打开工具页；「打开工具页」入口
  无论当前是否停在某个工具上都回到工具列表页。用例同时写出
  `oreui-startmenu-tools.png` 与 `oreui-launchpad-folder.png`。
- `OreUiShellRenderTests`：在真实 `MainWindow` 上验证 OreUI 深色（`#1E1E1F` 底板）、浅色（`#E7E9EC` 底板）、
  `CreatorView` 工具列表页与独立工具页（`oreui-tools-list.png`、`oreui-tools-page.png`）、壁纸分支（背景透明、壁纸表面加载出图片、隐藏 `BackdropLayer` / `HeroGlowLayer`），
  以及切回 NekoUI 后壁纸继续显示、主题切回 NekoUI（`ThemeManager.IsOreUI == false`）；同时检查 `GlassEffects.BlurActive == false` 与
  `IconParkIcon.ForcedPaletteMode == "mono"`。输出截图：`oreui-shell-dark.png`、`oreui-shell-light.png`、
  `oreui-tools-list.png`、`oreui-tools-page.png`、`oreui-shell-wallpaper.png`、`neko-shell-wallpaper.png`（均在测试输出目录）。
- 测试隔离：`OreUiThemeTests` 中创建 `NekoWindow` 的用例显式设置 `AnimationsEnabled = false`，避免关窗动画
  在后续用例（如侧栏点击）执行时仍在等待关闭而抢走指针输入。

### 18.6 验证

- `dotnet build Mofumofu.slnx`：0 错误。
- `dotnet test tests/Mofumofu.Launcher.Tests --filter "FullyQualifiedName~OreUiThemeTests|FullyQualifiedName~OreUiShellRenderTests|FullyQualifiedName~StartMenuToolsTests|FullyQualifiedName~NekoSideViewCollapseTests|FullyQualifiedName~DownloadViewPerfTests|FullyQualifiedName~Md3RadiusGuardTests"`：
  27 项全过（含新增的真实窗口、渲染截图与开始菜单工具入口用例）。
- `dotnet test tests/Mofumofu.Launcher.Tests`：381 项全过（1.47 分钟）；其中修复了本轮回归暴露的问题：
  `NekoSideView.PaneWidth` 在模板应用前不随 `IsPaneOpen` 更新（下载页详情浮层左边界绑定失效）；
  OreUI 壁纸用例关闭主窗口后遗留 `UiAnimations.Suspended`、污染后续全局动画状态测试；
  OreUI 深浅翻转触发 `NekoSideView` 模板重应用时的内容父级冲突；测试用 `NekoWindow` 关窗动画未落定
  导致后续侧栏点击用例偶发失效；以及同一语言重复初始化触发整批本地化资源通知造成的全量测试队列超时
  （已改为幂等装载 / 跳过重写，详见 18.4）。
- 新增 / 覆盖回归：`StartMenuToolsTests` 的两个工具入口用例、`OreUiShellRenderTests` 的真实主窗口渲染用例、
  `ExistingNekoWindowChromeHotSwapsBetweenStyles`、`OreUiKeepsWallpaperVisibleAcrossStyleSwitch`、
  `OreUiStyleSkinsImageSideViewAndInfoBarAndRestoresThem`、`RetainedAgentPageShapeTokensFollowStyleSwitch`，
  以及原有的样式热切换 / 浅色画刷原地更新 / 图标黑白恢复 / 预模糊测试。
- 未实测：没有在带显示器的机器上对比 OreUI 深 / 浅切换、OreUI 壁纸模式下的 `--perf-frames` 帧时间；
  这里的收益来自路径消除与测试覆盖，不是桌面实测帧数据。


## 19. 第六轮：界面缺陷修复、两套设置页与工具页拆分

这一轮处理界面反馈的缺陷，并把 NekoUI / OreUI 的设置页、圆角与创作中心工具页拆成各自独立的形态。

### 19.1 主题、壁纸与清晰度
- **切换界面风格不再抛 `PART_MovingKnobs`**：OreUI / NekoUI 切换时隐式主题求值与模板应用解耦，`NekoSideView`、`NekoTabControl`、开关与工具页在风格往返切换中不再抛 `KeyNotFoundException`。
  回归：`ThemeSwitchStabilityTests`（侧栏、标签页与创作中心工具页内往返切换）。
- **主页分格恢复**：`HomeView` 与 `LocalSettings` 不再把用户保存的零值网格配置夹到最小值，格子尺寸回到原有比例。
- **原生滚动条重写**：NekoUI 与 OreUI 的 `ScrollBar` 直接改原生模板，去掉移动 / 展开动画，滑块宽度在展开状态间保持恒定；`ScrollBarThemeTests` 覆盖模板无过渡、方向正确与风格切换无残留。
- **壁纸与 NekoUI 毛玻璃**：修复外观设置零值被覆盖导致「总有一套 UI 无法加载壁纸」；NekoUI 恢复毛玻璃与背景黑白遮罩，OreUI 保持硬边纯色；`WallpaperGlassSurfaceTests` 覆盖 NekoUI 背景不透明度为 0 时仍显示壁纸、OreUI 往返恢复 Neko 玻璃、遮罩压暗为 0 时仍保留黑白遮罩以及并发加载取最新图。
- **面板与返回按钮可见性**：`PageHeader` 以及账户页、MofuAgent 自绘顶栏的左上角返回按钮统一挂 `page-back`，补上不透明底色与可见描边，NekoUI / OreUI 深浅四态都有对比度；`NekoCard` 的 `ControlTheme` 圆角改用 `{StaticResource ShapeCard}`，避开 Avalonia 12 在卡片直接作为 `Window.Content` 时 `{DynamicResource ShapeCard}` 触发 `ValueStore` 重复键异常（OreUI 仍由独立 `ControlTheme` 覆盖为 0）。`PageHeaderBackButtonTests` 覆盖账户页与 MofuAgent 顶栏返回按钮在 NekoUI / OreUI 深浅四态下的底色、描边、边框粗细与圆角（8 / 0）。
  回归：`Md3ShapeTests` 验证 `NekoCard` 直接作为 `Window.Content`，断言圆角 Setter 已静态解析为 `CornerRadius(8)` 且显示后圆角为 8；旧写法下会因取到 `DynamicResourceExtension` 而失败。

### 19.2 交互、设置与工具页
- **调试页拆成两个窗口**：调试页不再只展示 NekoUI，改为两个入口分别弹出所有 NekoUI 控件与所有 OreUI 控件展示窗口；`ControlGalleryTests` 覆盖两个窗口的主题隔离与调试页入口。
- **开始菜单收起与失焦关闭**：非全屏开始菜单点击外部激活时收起；全屏启动台在窗口失焦或点击任务栏时关闭。`StartMenuToolsTests` 覆盖两种关闭路径。
- **设置页两套设计**：NekoUI 与 OreUI 的设置页按当前界面风格展示各自布局（同一组命名控件、分栏与搜索一致），不再共用同一套皮肤；`SettingsDesignTests` 覆盖两套设计构建与分栏切换。
- **NekoUI 圆角统一**：`NekoShape` 的 Neko 圆角收敛为 4 / 8 两档（另保留 0 与 9999 胶囊特例），设置分组、主页卡片、控件库统一走 `Shape*` 令牌；OreUI 仍保持直角与 2px 硬边。`Md3RadiusGuardTests`、`Md3ShapeTests` 守门。
- **创作中心工具页完全拆分**：`CreatorView` 移除 `NekoSideView` 侧栏，改为「工具列表 + 独立工具页」双视图。
  列表页用 `ToolCatalogGrid` 按可用宽度自动排列 1~4 列（卡片等宽、同一行等高），每个工具是一张可点击的 `NekoCard`；
  点开后进入该工具独立页面，页头统一提供返回按钮、工具图标、面包屑与标题 / 副标题，`ToolUi.Page` 统一顶部间距。
  进入创作中心默认停在工具列表，离开页面时回到列表；开始菜单与启动台的「打开工具页」回到列表，点具体工具直开对应独立页。
  插件注册的工具保持按需调用页面工厂，不参与空闲预热；工具目录变化会重建列表并清理已移除工具的缓存。
  覆盖：`ViewSmokeTests`、`StartMenuToolsTests`、`OreUiShellRenderTests`、`ThemeSwitchStabilityTests`。

### 19.3 验证
- `dotnet build Mofumofu.slnx -v q`：0 错误。
- `dotnet test tests/Mofumofu.Launcher.Tests --no-build --blame-hang-timeout 180s`：409 项全部通过（约 2 分 20 秒）。
- `dotnet test tests/MofuCore.Tests/MofuCore.Tests.csproj`：91 项全部通过。
- 无头抓帧核对过 NekoUI 工具列表（深 / 浅 / 窄窗）、10 个内置工具独立页、OreUI 工具列表与工具页；未在带显示器的机器上实测真机帧时间与实际观感。


## 20. 第七轮：界面反馈修复（工具返回、实例列表、下载独立页与按钮裁切）

这一轮处理新一轮界面反馈：工具页返回路径、实例页接管内容管理入口、实例列表信息排布、按钮文字裁切、下载内容独立页，以及两套 UI 主页默认网格一致性。

### 20.1 工具与实例页
- **工具页返回主页**：`CreatorView.OnToolBackClick` 改为调用 `Shell.BackToDesktop()`，工具页左上角返回不再经过工具列表；列表仍由侧栏「工具」、开始菜单「打开工具页」与启动台工具文件夹入口进入。`StartMenuToolsTests.ToolBackButtonReturnsDirectlyToHomeInsteadOfToolList` 回归。
- **Replay / 投影文件移入实例页**：`CreatorToolCatalog` 移除 `replay`、`packs` 两个工具，原 `CreatorView.Content/Replay/Packs` 页面逻辑整理为 `Views/Tools/ContentManagerPages.cs`；`InstancesView` 顶栏新增「Replay 管理」「投影文件管理」入口，点击后进入实例页内的独立子页（页头带 `page-back` 返回按钮，返回实例列表），离开实例页时自动收起子页。工具列表精简为 8 项，工具页横幅文案同步移除「录像」字样。
- **实例列表信息优化**：`InstanceItemTemplate` 改为两行布局：名称与上次游玩时间同一行（时间右对齐、更小字号），版本与加载器独占第二行获得完整宽度；`InstanceInfo.HasDistinctVersion` 在实例名等于版本号时隐藏重复的版本号与分隔点。`InstancesContentManagerTests` 覆盖入口、子页返回与模板结构。

### 20.2 按钮文字与下载独立页
- **按钮文字被裁切**：根因是按钮模板的垂直内边距与固定高度不匹配。NekoUI `NekoButtonBase` 与 `AppStyles Button.primary` 垂直内边距由 8 收到 6；OreUI `OreControls` 基础按钮由 14,7 改为 14,3，`OreWindowChrome` 覆盖 `Button.primary 16,3`、`Button.ghost 13,3`、`Button.pill 13,3`，`OreGalleryOverrides` 同步为 14,3。`ButtonTextClippingTests` 在 NekoUI / OreUI 下对插件页与普通固定高度按钮断言 `TextBlock.Bounds.Height >= TextLayout.Height`。
- **下载内容独立页**：`DownloadView` 拆为 `DownloadHome` 与 `DownloadDetailPage` 两层；点击 Minecraft 版本（`MinecraftInstallPanel`）或 Mod / 整合包 / 光影 / 资源包详情（`ResourceDetailPanel`）后隐藏下载首页与侧栏，整页展示原面板布局，页头左上角 `DetailPageBackButton`（`page-back`）返回原下载界面；面板内部旧返回箭头移除，原安装布局（加载器、实例名、开始安装）与详情布局保持。新增 `Download.Minecraft.PageTitle` 七语言文案。`DownloadDetailPageTests` 覆盖安装页与详情页的进入 / 返回。

### 20.3 主页默认网格一致性
- 核对 NekoUI 与 OreUI 的主页小组件数据：两套界面共用 `WidgetRegistry.DefaultLayout` 与 `LocalSettings.DefaultHomeGridColumns/Rows`（20×9），切换风格时保留用户自定义布局且宿主边界一致。
- 新增 `HomeWidgetLayoutTests`：两套界面下默认网格、默认占位与宿主边界字符串完全一致；自定义布局在风格往返切换后不变。

### 20.4 验证
- `dotnet build Mofumofu.slnx -v q`：0 错误。
- `dotnet test tests/Mofumofu.Launcher.Tests --no-build --blame-hang-timeout 180s`：415 项全部通过（约 3 分钟）。
- `dotnet test tests/MofuCore.Tests/MofuCore.Tests.csproj`：91 项全部通过（约 221 毫秒）。
- 无头抓帧核对过：OreUI 插件页顶部按钮文字完整、下载安装独立页（左上角返回与标题）、实例页列表（名称/时间/版本加载器两行排布）与 Replay 子页、工具列表 8 项；未在带显示器的机器上实测真机观感。


## 21. 第八轮：常驻毛玻璃表面的内存回落

这一轮只针对内存：Release 构建在本机跑到稳态（启动预热完成、访问过六个常驻页并停在主页）后，工作集约 740 MB。目标是在不牺牲画面与交互流畅度的前提下压低常驻占用。

### 21.1 先量准：为什么常规探针看不到稳态
- `--perf-report` 默认在切页预热结束后立即写报告退出，`Retained` 背景缓存和渲染线程的纹理还来不及稳定下来；新增的 `--perf-hold <ms>` 让探针用 `DispatcherTimer.RunOnce` 停在消息循环里再写报告退出（`PerfTrace.ProbeHoldMs`，只影响性能探针路径，不改 UI 行为）。
- 进程外采样只有在**不**在目标进程内反复查询时才可信：实测每 150 ms 调一次 `Process` / `VirtualQueryEx` 会让被测进程多出约 120 MB（轮询版 839 MB 对不轮询版 718 MB）。因此 A/B 一律用 `-NoProgress -Once -StartAtMs 9000`：约 9 s 时只采一次，报告里同时有同样时间点的 `[memory]`。
- 对照（同一参数）：关壁纸 663–673 MB、关毛玻璃 562–572 MB；把 `NekoGlass.RetainedCache` 全局换成 `Volatile` 得 657 MB（比基线少约 82 MB）。结论：常驻占用的大头是毛玻璃为每个表面持有的 Retained 背景快照，而不是托管堆（80–90 MB）。

### 21.2 两处白花的显存
- **主页小组件的内层 Border**：`WidgetChrome.Card` 对运行时创建的普通 Border 调 `GlassEffects.ApplyToCardSurface`（挂上 `BlurEffect` + `Retained` 缓存）；`HomeView.BuildInner` 随后把它折进外层 `NekoCard`，只把 `border.Background` 设为透明、去掉边框，没有摘掉 `BackdropEffect`。于是每张小组件卡片里那个被外层盖住的内层小 Border 仍在凭空持有原生模糊快照。诊断时全窗口共 19 个 `BackdropEffect != null` 的 Border，其中 7 个是小组件内层。
- **三块窗口外壳**：`PART_TitleBar`（980×40 DIP）、`StartBar`（980×58 DIP）、`WidgetPageCapsule`（84×48 DIP）也用 Retained。它们背后的壁纸 / 窗口底几乎从不变化，缓存命中率低、面积却不小，改成 `Volatile` 让 Avalonia 每次直接采样即可，不常驻纹理。

### 21.3 改动
- `Mofumofu.Launcher/Views/HomeView.axaml.cs`（`BuildInner`）：透明化内层 Border 时同时 `border.BackdropEffect = null; border.BackdropEffectCache = null;`。外层 `NekoCard` 仍由 `GlassEffects.ApplyToCard` 提供毛玻璃，画面不变。
- `Mofumofu.Launcher/Services/GlassEffects.cs`（`SetBlur`）：新增 `VolatileCache = BackdropEffectCache.Parse("Volatile")!` 与 `IsChromeSurface(Border)`（按 Name 判断 `PART_TitleBar` / `StartBar` / `WidgetPageCapsule`）；这三类用 `VolatileCache`，其余表面（卡片、弹层、面板）仍用 `NekoGlass.RetainedCache`。OreUI 与毛玻璃关闭的路径不受影响。
- `Mofumofu.Launcher/Services/PerfTrace.cs`、`MainWindow.axaml.cs`：`--perf-hold` 探针延时（只影响性能探针，不是 UI 行为）。
- 测试 `tests/Mofumofu.Launcher.Tests/HomeWidgetGlassTests.cs`：外壳用 Volatile 而内容面仍 Retained；`HomeView` 每个小组件内层 Border 不再带 `BackdropEffect`。
- 已试过、**没有保留**的两项：
  - 把停用页（`ParkHost`）上所有原生模糊暂停、激活时重挂：三次 714.11 / 717.21 / 714.63 MB，和只做小组件修复的 707–719 MB 没有差别，重新激活还多一次重挂成本；
  - 所有表面一律改 `Volatile`：630–658 MB，与只改三块外壳的 654–661 MB 基本一致，但会连卡片 / 弹层一起失去 Retained 的命中优势（滚动、悬停时这些表面背后一直在变），所以只保留外壳。

### 21.4 稳态实测
同一台机器、Release 构建（.NET 10.0.15，200% DPI），每次 `-NoProgress -Once -StartAtMs 9000 -HoldMs 5000`：

| 配置 | 次数 | 工作集 MiB | 专用字节 MiB | 托管堆 MiB |
|---|---|---|---|---|
| 改动前基线 | 1 | 739.44 | 596.73 | 88.82 |
| 仅修复小组件内层 | 3 | 706.96 / 711.27 / 719.37 | 566.14 / 569.64 / 575.76 | 82.52–88.01 |
| 再加三块外壳 Volatile | 3 | 653.84 / 656.33 / 660.86 | 510.98 / 511.66 / 515.86 | 82.01–84.62 |
| 最终代码（清理临时开关后） | 2 | 634.53 / 644.43 | 490.66 / 504.69 | 84.70 / 84.54 |

- 基线 → 最终：工作集约 -100 MB（约 -13.5%），专用字节约 -17%，托管堆基本不变（84–89 MB）。
- 清理临时开关后的 634.53 / 644.43 MB 与带开关实验的 654–661 MB 连续，无回弹。

### 21.5 帧时间对照
- `--perf-frames` + `--perf-scenarios "idle,nav-warm,scroll,idle-after"`，120 Hz / 200% DPI，三组「外壳 Volatile 开 / 关」成对运行（实验期的环境变量开关已移除，由 `HomeWidgetGlassTests` 守门）。
- 各场景平均帧时间都在成对噪声内：idle 18.2/17.9、18.8/20.0、19.9/19.2 ms；scroll-download-plain 22.3/21.9、22.0/22.2、26.0/30.3 ms；idle-after 19.5/19.4、17.4/17.8、21.9/20.5 ms（格式：开 / 关）。p95、stalls、over-budget 与 CpuMsPerFrame 没有系统性变差。warm 切页耗时 63.0 / 58.6 / 65.0 ms（开）对 65.5 / 78.1 / 126.5 ms（关，其中一个关值受整机抖动影响偏高）；第三组复测时整机同时变慢，成对差值的符号来回变，未观察到回退。
- 局限：单机单屏；帧探针只覆盖上述场景，没有逐一测每个弹层 / 设置页（本轮只改三块外壳，其余保持 Retained）。

### 21.6 验证
- `dotnet build Mofumofu.slnx -v q`：0 警告 0 错误。
- 新增 `HomeWidgetGlassTests` 2 项单独运行 2/2 通过（与 `PerformanceSettingsUiTests` 一起跑 3/3 通过）。
- 全量 Release：`dotnet test tests/Mofumofu.Launcher.Tests/Mofumofu.Launcher.Tests.csproj -c Release --no-build --logger "console;verbosity=normal"`：530 项全部通过（5.5688 分钟，本地日志 `artifacts/perf/test-launcher-final4.log`）。
- 上一轮收尾时记录在这里的 4 个失败与末尾挂起，在这一轮开工前已随 CI 修复一起解决（与内存改动分开提交）：
  - `Md3RadiusGuardTests.AvaloniaMarkupHasNoOffScaleCornerRadius`：圣诞贺卡的 `CornerRadius` 改用 `ShapeDialog` / `ShapeTopMedium` / `ShapeIconButton`（0 / 4 / 8 / 9999 阶梯）；
  - `OreUiThemeTests.OreUiButtonHasHardTopHighlightAndBottomBevel`（深 / 浅两例）：按 `3aae8c8` 的硬边 OreUI 按钮重写过期断言——`PART_Highlight` 是 `#66FFFFFF` / 2px，`PART_BottomBevel` 是 `#33000000` / 3px，不再要求旧的渐变；
  - `PerformanceSettingsUiTests.Settings_offer_exactly_three_profiles_in_both_designs_and_apply_the_choice`：测试里把 `UiAnimations.Enabled` 设回 true，不受前一个用例污染；
  - `LocalizationFallbackTests.Missing_foreign_key_falls_back_to_english_for_text_and_resources` 的 240 秒无头超时：`Localization.Apply` 原来逐 key 增删资源字典，每次都会沿整棵可视树广播资源变更；改为一次替换合并字典，并新增只产生 1–2 次通知的回归测试，缺失键测试用 `TryGetResource` 查合并字典。
- `dotnet test tests/MofuCore.Tests/MofuCore.Tests.csproj -c Release --no-build`：132 项全部通过。
- 复测：先 `dotnet build Mofumofu.Launcher/Mofumofu.Launcher.csproj -c Release`，再 `powershell -NoProfile -ExecutionPolicy Bypass -File artifacts/perf/vq.ps1 -Tag final -StartAtMs 9000 -HoldMs 5000 -NoProgress -Once`（脚本在未跟踪的本地诊断目录）。

---

## 22. 第九轮：闲置回收与页面退场

第八轮结束时六页探针仍在 634–644 MB（工作集），远高于 200 MB 的目标。`dotnet-dump` 的 `dumpheap -stat -live` 显示 GC 后真正存活的对象只有 403,127 个 / 38.9 MB（GC 堆提交约 80.9 MB）；强收后工作集仍停在 269 MB（软件渲染）或 409 MB 左右（ANGLE），说明还有大量已退场页面、已死对象和可换出的工作集留在进程里。本轮在保持默认 ANGLE 渲染、默认壁纸、毛玻璃与页面缓存预算 8 不变的前提下，改成「用户停手后再回收」。

### 22.1 改动
- 新增 `Mofumofu.Launcher/Services/MemoryReclaimer.cs`：`CollectManagedGarbage()` 在后台线程执行两次 `GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true)` 并 `GC.WaitForPendingFinalizers()`；`TrimWorkingSet()` 在 Windows 上调用 `psapi.dll!EmptyWorkingSet(GetCurrentProcess())`。两个操作分别用 `CollectCount` / `WorkingSetTrimCount` 计数，`--perf-report` 的 `[memory]` 因此多了 `idleReclaimCollects` / `idleReclaimWorkingSetTrims` 两行（`PerfTrace`）。
- `MainWindow.axaml.cs` 新增 `TouchIdleReclaim()`：首帧预热后、每次导航、性能策略变化、键盘 / 鼠标按压 / 滚轮 / 指针移动，以及预热每一步都会把截止时间设为「现在 + 2.5 秒」；窗口最小化或收进托盘时改成 0.4 秒。它只改截止时间，不重复起计时器。无头测试 / 设计器没有 `IClassicDesktopStyleApplicationLifetime`，不启用；`FrameProbe.ProbeMode` 下的帧率探针跳过，避免后台 GC 干扰帧时间。
- 到点后 `OnIdleReclaimTick`：先 `TrimPageCacheTo(1)` 把不在前台的页面宿主真正退掉（当前页、`mofuagent` 页和过渡动画中的宿主仍受保护；`ReleasePage` 照常释放 WebView2 / Dispose），再在后台 GC；GC 完如果这期间没有新输入，才清空工作集。之后若仍无活动，每 8 秒再检查一次（`IdleReclaimRepeatMs = 8_000`）；一旦有输入，就顺延到 2.5 秒后。`TrimPageCache()` 仍按默认预算 8 淘汰，只在闲置回收里把预算临时压到 1。
- 迭代记录：只回收一次时，正常启动 70 秒后的工作集从 110 MB 又爬回 190.7 MB；改成每 20 秒复查后 70 秒内最高 147 MB，但六页探针仍会冲到 267 MB；10 秒周期首个周期 260 MB、后续 199–202 MB；8 秒周期仍能到 248 MB。根因是六页的缓存宿主还在活动。加上闲置退页后，六页首个回收周期最高 198 MB，后续周期 116 / 129 / 156 / 134 / 143 / 138 MB，最终 28.03 MB。
- 测试：新增 `tests/Mofumofu.Launcher.Tests/MemoryReclaimerTests.cs`（收集计数、Windows 下工作集裁剪计数）；`DebugViewPerfTests` 的探针报告测试断言两个新字段存在。

### 22.2 实测
同一台机器、Release（.NET 10.0.15，200% DPI，默认 ANGLE），六页 `instances,music,settings,download,debug,home`，`-NoProgress -Once -StartAtMs 65000 -HoldMs 60000 -MaxWaitMs 72000`（`-MaxWaitMs` 是本地 vq 脚本为长测加的等待上限）：

| 阶段 | 工作集 MiB | 专用字节 MiB | 托管堆 MiB | pageCache | 最近一次报告 uptime / idle 次数 |
|---|---|---|---|---|---|
| 第八轮末（无闲置回收） | 634.53–644.43 | 490.66–504.69 | 84.70–84.54 | 6–8 | — |
| 只回收一次（22.45 s） | 193.52 | 475.72 | 111.84 | 6 | 1 / 1 |
| 每 20 s 复查（58.85 s） | 111.90 | 441.42 | 92.11 | 6 | 3 / 3 |
| 每 10 s 复查（68.28 s） | 113.84 | 425.01 | 91.95 | 6 | 6 / 6 |
| 每 8 s 复查（68.41 s） | 108.95 | 411.05 | 92.40 | 6 | 7 / 7 |
| **每 8 s + 闲置退页（68.61 s）** | **28.03** | 406.56 | 51.74 | 1 | **8 / 8** |

- 最终六页 70 秒探针在首次降到 57 MB 后，最高是 19.78 s 的 **198 MB**，之后一直在 200 MB 以下；报告在 68.6 s 落定 28.03 MB。数据来自 `artifacts/perf/vq-memfinal-6p-evict.log` / `mem-memfinal-6p-evict.txt`（本地诊断目录）。
- 正常启动（不带 `--perf-report`，会走预热的 3 页，8 秒周期 + 闲置退页）也测了 70 秒：首次回收 605.9 → 35.5 MB（11.53 s），之后最高 150.5 MB（27.63 s），最终 70.8 MB。CIM @55 s：`WorkingSet` = 81.78 MiB、`WorkingSetPrivate` = 62.08 MiB、`PrivateBytes` = 325.18 MiB（`artifacts/perf/idlewatch-normal-evict.log`）。退页前的对照是首个回收后最高 167.5 MB、CIM 100.05 / 74.82 / 329.52 MiB。
- 口径：`workingSetMiB` 是 `Environment.WorkingSet`（任务管理器「内存」列的口径）；`privateMiB` 是 `Process.PrivateMemorySize64`（PrivateBytes / commit）。这轮降的是可换出的工作集、页面宿主和托管堆，不是 PrivateBytes（仍约 406 MB）；`EmptyWorkingSet` 后系统会按需把页面换回，首次再打开已退场的页面是冷启动（需要重新挂载）。缓存预算、渲染与画面效果均未降低。
- 对照尝试（未保留）：软件渲染（`Win32RenderingMode.Software`）能让 ANGLE/D3D 的约 160 MB `PAGE_WRITECOMBINE` 显存分配消失，单 home 也只到 269–273 MB 工作集；默认仍是 ANGLE 的 `AngleEgl → Wgl → Software`，没有为了数字把硬件加速去掉。实验用的环境变量开关已移除。

### 22.3 验证
- `dotnet build Mofumofu.Launcher/Mofumofu.Launcher.csproj -c Release`：0 警告 0 错误。
- `dotnet build tests/Mofumofu.Launcher.Tests/Mofumofu.Launcher.Tests.csproj -c Release` 后，过滤 `MemoryReclaimerTests|DebugViewPerfTests`：4 / 4 通过。
- 全量 Release 532 / 532 通过（6.5648 分钟，`artifacts/perf/test-launcher-final6.log`）；新测试已随测试工程重新编译（此前一次 530 / 530 是加测试前的旧程序集）。
- 交互期间的帧时间没有重跑 `--perf-frames`；空闲回收由 `FrameProbe.ProbeMode` 主动跳过，不会污染帧探针。

---

## 23. 第十轮：闲置回收之后的 PrivateBytes 组成与 GC 配置验证（无净改动）

第 22 轮把六页探针的工作集做到 28 MB，但 `privateMiB`（PrivateBytes，即提交量）仍在 394–444 MB，`managedHeapMiB` 约 52–65 MB。本轮目标是继续压 PrivateBytes 与常驻提交量：先用 `VirtualQueryEx` + `dotnet-dump` 拆开「回收之后」还剩下什么，再逐项验证 GC 配置 / GPU 缓存 / LOH 压缩等候选是否有可复现的净收益。**结论：本轮没有找到比第 22 轮闲置回收本身更省、且能复现的配置改动；除 3 个诊断字段外没有保留产品代码改动。**

### 23.1 先统一口径：采样时是否已经做过闲置回收

同一套 `vq.ps1 -NoProgress -Once`（`--perf-pages instances,music,settings,download,debug,home`）：

| 运行 | 采样 | workingSetMiB | privateMiB | managedHeapMiB | gcCommittedMiB | gcHeapSizeMiB | gcFragmentationMiB | idleReclaimCollects |
|---|---|---|---|---|---|---|---|---|
| mem14-base（无开关） | 20 s | 115.05 | 434.48 | 64.86 | 102.48 | 71.79 | 5.26 | 1 |
| mem15-post（无开关） | 24 s | 108 | 397 | — | — | — | — | 已回收 |
| mem16-cm5 | 20 s | 113.18 | 395.55 | 58.11 | 98.55 | 66.96 | 6.30 | 2 |
| mem17-gpu32b | 20 s | 115.84 | 394.23 | 53.79 | 118.29 | 76.29 | 13.81 | 2 |
| mem19-loh | 30 s | 114.48 | 413.98 | 52.62 | 117.27 | 75.98 | 14.04 | 3 |

- `idleReclaimCollects` 会随「最后一次用户活动的时间」在 20–30 s 内出现 1–3 次差异。mem14-base 的采样在 20.06 s，而它第一次闲置回收发生在 22.66 s（工作集 695 → 41 MB），所以 434 MB 是**回收前**的数字；回收后是 ~397 MB。把 434 与 395 对比会误以为配置有收益，其实差别只是采样前有没有回收。
- 表里 4 组配置（ConserveMemory、Skia GPU 缓存、LOH 压缩）都落在「已回收」的 394–414 MB 区间内，与不做任何配置的回收后基线（397 MB）相同，没有可复现的净收益。

### 23.2 回收后还剩下什么（VirtualQueryEx + dotnet-dump）

- 回收后（mem15-post，24.1 s）：`protect=0x404`（PAGE_WRITECOMBINE，ANGLE/D3D 的 staging / 上传缓冲）130.8 MB；`protect=4` 245.4 MB。最大 allocation 113.5 MB（GC 堆），其后是 18.6 / 17.7（0x404）、15.8、15.8、15.5、15.4、15.3、15.3、14.6、12.8、11.5、9.7、8.5、8.2、8.0、6.6、6.4… MB。
- 回收前（mem14-base，20.1 s）：0x404 = 179.4 MB，`protect=4` = 242.3 MB。即闲置回收主要还掉了 ~49 MB 的 ANGLE 缓冲与工作集，`protect=4`（GC 堆等）几乎不变。
- diag1.dmp（18 s，431,615 对象 / 71.28 MB）按类型：`System.Byte[]` 3,359 个 28.57 MB；`DynamicResourceExpression` 37,426 个 5.39 MB；`System.String` 58,193 个 3.98 MB；`StyleInstance` 29,563 个 3.31 MB；`AvaloniaPropertyDictionary<IValueEntry>.Entry[]` 29,754 个 3.17 MB；`StyleClassActivator` 29,491 个 1.42 MB；`IValueEntry[]` 19,467 个 1.39 MB；`WeakReference<AvaloniaObject>` 38,911 个 0.93 MB；Free 6.59 MB。
- 最大的 `Byte[]` 是 15,798,720 字节，gcroot 链是 `GlyfTable → GlyphTypeface → SystemFontCollection → FontManager`：**15 MB 级大块是 LOH 里的字体 glyph 数据（GC 段），不是 Retained 毛玻璃快照**。之前「6 个 15 MB 块 = Retained 快照」的猜想被推翻，因此本轮没有改 `GlassEffects` / `PreBlurGlass`（预模糊快照每窗口只有一张 1960×1292 的位图，日志里每轮只构建 1 次）。
- 托管侧剩余大头是字体（`Byte[]` ~28.6 MB）与 Avalonia 样式对象（合计约 15 MB），都不是可安全释放的缓存。

### 23.3 验证过、但没有保留的配置

| 候选 | 做法 | 结果 | 决定 |
|---|---|---|---|
| `GCCollectionMode.Aggressive` | 第二次 `GC.Collect` 用 Aggressive（env 开关） | 两次都在回收后 ~0.7 s 以退出码 1 提前退出，无 stderr、无 WER 事件、`ProcessExit` 也没记录；原因未定位 | 不用 |
| `DOTNET_GCConserveMemory=5` | 环境变量，20 s 采样 | 395.55 / 58.11 / gcCommitted 98.55，idle 2 —— 与回收后普通基线 397 相同 | 不保留 |
| `Avalonia.SkiaOptions.MaxGpuResourceSizeBytes = 32 MB` | env 开关 + `.With(new SkiaOptions{...})`，20 s 采样 | 394.23 / 53.79 / 118.29，idle 2 —— 无收益 | 不保留（开关已移除） |
| `GCSettings.LargeObjectHeapCompactionMode = CompactOnce` | env 开关，30 s 采样 | 413.98 / 52.62 / 117.27 / gcHeapSize 75.98 / frag 14.04，idle 3 —— 无收益 | 不保留（开关已移除） |

（更早的 `GCHeapHardLimit=256 MB` 是 393.82 MB，同样落在回收后基线的波动范围内，不构成收益。）

### 23.4 保留的改动

- `Mofumofu.Launcher/Services/PerfTrace.cs`：`--perf-report` 的 `[memory]` 段新增 `gcCommittedMiB`（`GCMemoryInfo.TotalCommittedBytes`）、`gcHeapSizeMiB`（`HeapSizeBytes`）、`gcFragmentationMiB`（`FragmentedBytes`）。读取包 `try/catch`，失败不影响报告其它内容。
- `tests/Mofumofu.Launcher.Tests/DebugViewPerfTests.cs`：探针报告格式契约新增这三个字段的断言。
- 本地诊断脚本 `artifacts/perf/vq.ps1`（未跟踪）：结束时打印被测 app 的 `exitcode` 与 `stderr`。以前打印的是 PowerShell 自己的退出码，会把 app 的 exit code 1 显示成 exit 0。

### 23.5 注意事项

- 本轮多次出现「不到 hold 就 exit code 1」的失败运行（没有任何 stderr、WER 事件，App 日志只有 PreBlurGlass 一行或没有）。没定位到原因（不是 `Environment.Exit`，也不是普通异常）；这些运行的数据不能用。复跑通常能成功。
- 后续可能的方向：回收后仍有 ~130 MB 的 `PAGE_WRITECOMBINE`（ANGLE/D3D staging）；软件渲染能去掉它，但工作集更高，默认仍保留 ANGLE。其它方向是把字体 Glyf 的 LOH 与 Avalonia 样式对象瘦身，风险/收益都还不清楚。

---

## 24. 第十一轮：可选「省内存渲染」（Software 渲染后端）开关

第 23 轮定位到闲置回收后 privateMiB 仍有约 400 MB，其中 `protect=0x404`（PAGE_WRITECOMBINE，ANGLE/D3D 的 staging / 上传缓冲）约 130–180 MB。**默认渲染仍保留 ANGLE**（`AngleEgl → Wgl → Software`）不变；本轮在设置页提供显式的 opt-in「省内存渲染」：打开后只用 Avalonia 的 CPU `Software` 后端，重启生效；默认关闭时行为与之前一致。

### 24.1 实现

- `Mofumofu.Launcher/Services/LocalSettings.cs`：新增 `public bool SoftwareRendering { get; set; }`（默认 `false`，旧配置没有这个键时同上）。
- `Mofumofu.Launcher/Program.cs`：`BuildAvaloniaApp()` 的 `Win32PlatformOptions.RenderingMode` 改走 `ResolveRenderingModes(LocalSettings.Current.SoftwareRendering)`：`false` → `[AngleEgl, Wgl, Software]`（与原来一致）；`true` → `[Software]`。
- `SettingsView.axaml`（neko 与 oreui 两套「通用」页的「性能」组内）新增 `SoftwareRenderingToggle` 与说明「需重启生效；CPU 渲染，可能不如 GPU 顺滑」；`SettingsView.axaml.cs` 的 `OnSoftwareRenderingChanged` 只写回 `LocalSettings.Current.SoftwareRendering` 并 `LocalSettings.Save()`（渲染后端在进程启动时选定，切换后需下次启动生效）。
- 7 个语言 `Settings.json` 新增 `L.Settings.General.Window.SoftwareRendering` / `...SoftwareRenderingHint`。
- 测试：新增 `tests/Mofumofu.Launcher.Tests/SoftwareRenderingSettingsTests.cs`（默认 false + YAML round-trip、`ResolveRenderingModes` 两种模式、neko/oreui 两套设置页 toggle 写回 `LocalSettings.Current.SoftwareRendering` 的 Headless UI 测试）；`LocalSettingsPersistenceTests` 的老配置加载 / 保存断言补上 `SoftwareRendering` 键。

### 24.2 同口径 A/B（六页探针）

同一台机器、同一 Release 构建（.NET 10.0.15，200% DPI），用 `artifacts/perf/srab.ps1 -Tag <tag> [-Software]`：先临时改 `bin/Release/net10.0/Mofumofu/config/settings.yaml` 的 `SoftwareRendering`（等价于设置页走 `LocalSettings.Save()` 的结果），再执行 `artifacts/perf/vq.ps1 -Tag <tag> -StartAtMs 20000 -HoldMs 20000 -MaxWaitMs 32000 -NoProgress -Once`（`--perf-pages instances,music,settings,download,debug,home`），结束后还原 `settings.yaml`。两组各重复一次：

| 运行 | 渲染后端 | workingSetMiB | privateMiB | peakWorkingSetMiB | threads | managedHeapMiB | gcCommittedMiB | protect 0x404 | idleReclaimCollects |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| mem25-base | ANGLE（默认） | 104.97 | 402.88 | 721.48 | 67 | 56.87 | 114.71 | 137.9 MB | 2 |
| mem25-sw | Software（开启） | 12.59 | 209.45 | 372.32 | 36 | 54.09 | 114.79 | 0 | 3 |
| mem26-base | ANGLE（默认） | 110.34 | 412.16 | 724.09 | 66 | 61.24 | 115.81 | 146.8 MB | 2 |
| mem26-sw | Software（开启） | 60.50 | 211.20 | 372.84 | 35 | 54.27 | 112.73 | 0 | 2 |

- **私人提交量**：402.88 / 412.16 → 209.45 / 211.20 MB（少 **193–201 MB，约 −48%**）。
- **峰值工作集**：721.48 / 724.09 → 372.32 / 372.84 MB（约 −48%）；线程 67/66 → 36/35。
- **0x404 `PAGE_WRITECOMBINE` 完全消失**（137.9 / 146.8 → 0）；`protect=4` 248.2 → 203.9、248.7 → 202.0 MB。托管 GC 侧（managedHeap、gcCommitted）几乎不变（54–61 / 112–116 MB），说明差值就是 ANGLE/D3D 的原生分配。
- 20 s 采样点的 WS：125 → 63 MB（mem25）、131 → 40 MB（mem26）。报告时刻的 workingSetMiB 会随闲置回收恰好落在哪一刻而波动（mem25-sw 12.59 vs mem26-sw 60.50，idleReclaimCollects 2→3），**所以以 privateMiB / peakWorkingSetMiB / 0x404 三项为准**。
- 启动没被拖慢：mem25 的 `main-window-first-frame` 4069 → 3975 ms；六页 cold 合计 344.8 → 340.8 ms，warm 0.65 → 0.78 ms；`pageCache` 两边都是 1。软件渲染是 CPU 光栅化，本轮没有跑交互帧率探针，所以文案保留「可能不如 GPU 顺滑」，且**默认不启用**。

### 24.3 验证

- `dotnet build Mofumofu.Launcher/Mofumofu.Launcher.csproj -c Release -q`：0 警告 0 错误。
- `dotnet test ... --filter "SoftwareRenderingSettingsTests|LocalSettingsPersistenceTests|PerformanceSettingsUiTests|PerformancePolicyTests|PageCacheLruTests|DebugViewPerfTests|MemoryReclaimerTests"`：**76 / 76 通过**。
- 结束时 `settings.yaml` 已还原（2292 字节，无 `SoftwareRendering` 键）；未写回默认配置。

### 24.4 保留改动与注意

- 改动文件：`Services/LocalSettings.cs`、`Program.cs`、`Views/SettingsView.axaml(.cs)`、7 个 `Localization/*/Settings.json`、`tests/.../SoftwareRenderingSettingsTests.cs`（新）、`tests/.../LocalSettingsPersistenceTests.cs`、本文件 §24。
- 设置页在「通用 → 性能」，打开后需**重启**才生效；默认（关闭）仍走 `AngleEgl → Wgl → Software` 的 ANGLE 路径，与之前相同。
- 只有明确需要降低 GPU 侧内存（或 ANGLE/D3D 不可用）的用户才建议开启：可省 ~190–200 MB private、峰值 WS 减半并去掉 0x404；代价是 CPU 渲染。
- 未改 `MainWindow.axaml(.cs)`、`MemoryReclaimer`、`PerformancePolicy` 或页面缓存预算。

## 25. 第十二轮：开场动画期间预模糊快照抢帧（首帧开销后移）

### 25.1 病根：真机 70.6 ms 的同步构建贴着首帧执行
- 第 16 轮加的预模糊底图在 `PreBlurGlass.Build` 里是**纯 UI 线程同步**工作：`RenderTargetBitmap(窗口设备像素)` 渲染窗口背景 → 离屏 `Border`（`BlurEffect` 半径 50）再渲染 → 得到快照。
- 真机安装版日志 `AppData/Local/Programs/Mofumofu/Mofumofu/log/2026-12-26_17-53-30-409.txt`：`[PreBlurGlass] 预模糊底图 1960x1292，用时 70.6 ms`；headless（980×640）同一构建 3 次为 57.3 / 63.2 / 66.6 ms。
- 旧时序：`MainWindow` 构造时就 `Navigate("home")` 挂上首页卡片；首帧渲染时 `Evaluate` 找不到快照就 `RequestBuild`，而 `Opened` 的 `Background` 任务又立即 `PreBlurGlass.Prewarm` + `StartPagePrewarm`。结果快照构建排在首帧后紧邻的 `Background` 回调里，正好落进 `NekoWindow` 的 210 ms 开场缩放淡入（`OpenMs=210`）。
- 修复前 headless 启动实测（3 次，独立进程）：`main-window-first-frame` → `preblur-snapshot` 为 **121.8 / 192.4 / 187.4 ms（中位 187.4 ms）**，全部 < 210 ms，即开场动画的中后段被 60–100 ms 的同步构建截断；同期 `StartPagePrewarm` 首个页面也在 200 ms 后构造 + 挂树（实例页约 100 ms 级）。

### 25.2 改动
- `Services/PreBlurGlass.cs`：
  - `HoldBuilds()` + `DeferBuildFor(TimeSpan)`：首帧尚未渲染时先扣住所有构建请求（登记到 `DeferredBuildWindows` 弱引用表），首帧后设定到期时间，到点自动为登记窗口 `RequestBuild` 一次；期间卡片保持原生 `BackdropEffect`（第 16 轮已验证与预模糊画面逐像素一致，不会缺玻璃）。
  - `RequestBuild` 加 `IsFresh` 去重：已有当前代次且尺寸/DPI 相符的快照直接返回；`TryGetSnapshot` 复用同一判断。修掉了延后期间的“按需构建 + 延时预热各建一次”双重构建（中间版本日志见过 77.4 ms + 22.7 ms 两条）。
  - 构建完成记 `PerfTrace.Mark("preblur-snapshot")`，启动计时 / `--perf-report` 的 `[startup phases]` 能直接看到快照相对首帧的位置。
- `MainWindow.axaml.cs`：
  - 构造时（非 `--perf-frames` 探针）先 `PreBlurGlass.HoldBuilds()`；首帧 `Background` 任务里 `SchedulePostOpenWarmup()` 以首帧为基准 `DeferBuildFor(动画开启 ? 320 ms : 60 ms)`（210 ms 开场 + 110 ms 余量），并在同一延时后执行 `Prewarm` 与 `StartPagePrewarm`；窗口已关闭 / 隐藏 / 最小化时回调直接跳过。
  - `--perf-frames` 保持原即时预热时序，避免 70–100 ms 构建掉进帧采样窗口；`--perf-report` 只延后快照构建（320 ms 后开始，仍在 900 ms 探针开始前完成），页面预热保持原时序，不改变冷/热切页口径。

### 25.3 实测（同口径：headless MainWindow 980×640，同一测试，3 次独立进程）
| 指标 | 修复前 | 修复后 |
|---|---:|---:|
| 首帧 → 快照完成 | 121.8 / 192.4 / 187.4 ms（中位 **187.4**） | 400.6 / 429.6 / 422.4 ms（中位 **422.4**） |
| 是否在 210 ms 开场动画内 | 3/3 全部在动画内 | 3/3 全部在动画结束后（约 +190–220 ms 才开始构建） |
| 启动期快照构建次数 | 1 | 1（中间版本曾 2，已由 `IsFresh` 去重修掉） |

- 后段 400–430 ms = 320 ms 延时 + 构建 50–110 ms；`preblur-snapshot` 标记在构建完成后写入，所以首帧后 ≥300 ms 即证明构建不再与 210 ms 开场动画重叠。
- 真机 70.6 ms 的构建代价与 headless 一致（同函数），本轮未在真机重跑 `--perf-frames`（lead 会真机验证）；机制上首帧不再被这 70 ms 阻塞，开场动画期间也不再插入同步渲染 + 模糊。

### 25.4 验证
- `dotnet build Mofumofu.Launcher/Mofumofu.Launcher.csproj -c Release -v q`：0 警告 0 错误。
- `dotnet build tests/Mofumofu.Launcher.Tests/Mofumofu.Launcher.Tests.csproj -c Release -v q`：0 错误（仅既有 xunit 分析器警告）。
- 新增 `tests/Mofumofu.Launcher.Tests/StartupWarmupSchedulingTests.cs`：`Preblur_snapshot_is_built_after_first_frame_gate_and_only_once` 独立运行 **3/3 通过**；断言首帧→快照 ≥300 ms、日志中构建恰好 1 次、毛玻璃保持启用。
- 相关回归子集（新测试 + `PreBlurGlassTests` + `HomeWidgetGlassTests` + `RetainedPageNavigationTests` + `WallpaperGlassSurfaceTests` + `DebugViewPerfTests`）：**18/18 通过**（合并运行，验证测试不依赖单测顺序）。

### 25.5 未采用 / 后续
- 停用页小组件计时器实测单次时钟 layout 仅 0.31–0.63 ms/s，Memory 的 `SnapshotAsync` 16.9 ms 每 2 s 在后台线程；收益量级小，本轮未改 HomeView/Widget 时序以避免扩大边界。
- `NekoWindow.PlaySettle` 的果冻抖动每帧 `TransformOperations.Parse` 与 `UiAnimations` 单次动画分配属微优化；`NekoSwing` 3D 切换是否值得加位图缓存需真机帧数据，留待后续。

## 26. 第十三轮：移除未被主题使用的 Inter 字体（降低启动后常驻内存）

### 26.1 定位：随 Avalonia 默认模板带入、却没有任何主题使用的字体
- `Program.cs` 的 `BuildAvaloniaApp()` 一直调用 `.WithInterFont()`，启动器项目也引用了 `Avalonia.Fonts.Inter` 12.2.0；但全仓启动器、NekoUI、OreUI 的产品代码和 axaml 中没有选择 Inter 的字体族。Neko 主题显式使用 Quicksand → Neko Rounded SC → Neko Rounded Fallback → Microsoft YaHei UI；等宽使用 JetBrains Mono；Ore 使用 Segoe UI / Microsoft YaHei UI。
- 对 Release 性能探针进程采 `dotnet-dump collect --type Heap` 后分析 `dumpheap -stat -live` 与 `GlyphTypeface` 实例的 `FamilyName`：登记 Inter 时，托管堆里实际驻留了 **6 个 Inter GlyphTypeface**（Inter、Inter Light、Inter Medium、Inter SemiBold、Inter Thin 以及同一可变字体的常规映射），加上 JetBrains Mono、Neko Rounded Fallback/SC、Quicksand 和系统回退，共 24 个；这是库被显式注册后实际加载的证据，不是仅凭包引用推断。

### 26.2 改动（仅两行删除，不改任何字体族、回退链、渲染后端或回收策略）
- `Mofumofu.Launcher/Program.cs`：删除 `BuildAvaloniaApp()` 里的 `.WithInterFont()`。
- `Mofumofu.Launcher/Mofumofu.Launcher.csproj`：删除 `Avalonia.Fonts.Inter` 的 `PackageReference`。
- 保留全部 NekoUI 自带字体资源、Ore 字体设置、`MemoryReclaimer` 与默认 ANGLE GPU 渲染。

### 26.3 实测 A：同一 Release 探针，同参数交替对照
口径：.NET 10.0.15 / Release，`--perf-pages instances,music,settings,download,debug,home --perf-hold 45000`，以进程退出后报告的 `[memory]` 为准。对照组为带 Inter 的构建，实验组为删除后的构建；最终保留实验组。

| 运行 | 字体 | workingSetMiB | privateMiB | peakWorkingSetMiB | gcCommittedMiB | gcHeapSizeMiB | gcFragmentationMiB |
|---|---|---:|---:|---:|---:|---:|---:|
| r13-profile（原 Inter 基线） | Inter | 84.08 | 400.57 | 735.68 | 111.30 | 79.50 | 14.34 |
| r13-inter-1 | Inter | 69.45 | 401.91 | 722.36 | 108.45 | 74.79 | 9.65 |
| r13-inter-2 | Inter | 88.29 | 405.64 | 733.24 | 105.97 | 74.56 | 9.42 |
| r13-nointer-1 | 无 Inter | 67.11 | 383.07 | 718.27 | 99.95 | 67.31 | 3.27 |
| r13-nointer-2 | 无 Inter | 18.72 | 383.00 | 708.89 | 106.33 | 69.73 | 5.71 |

- **privateMiB**：Inter 三次 400.57 / 401.91 / 405.64（均值 **402.71**）→ 无 Inter 两次 **383.07 / 383.00**（均值 **383.04**），稳定少约 **19–22 MB（≈ −4.8%）**。workingSetMiB 随 `EmptyWorkingSet` 恰好落在报告前后而波动，不作收益主指标。
- **峰值工作集**：均值 730.43 → 713.58 MiB（约 −16.9 MB）；GC 已提交 108.57 → 103.14 MiB（约 −5.4 MB，单次有波动）；GC 堆大小均值 76.28 → 68.52 MiB（约 −7.8 MB）；碎片均值 11.14 → 4.49 MiB。
- `managedHeapMiB` 是 `GC.GetTotalMemory(false)` 的非强制快照，会包含尚未回收的浮动垃圾：Inter 三次 55.96 / 59.13 / 59.48，无 Inter 两次 61.89 / 62.94；它没有下降，不能拿它当存活量。`allocatedMiB` 基本持平（191.38 → 190.08 MiB），说明收益是少加载常驻字体，不是减少切页分配。两组的 `idleReclaimCollects=6`、`idleReclaimWorkingSetTrims=6`、`pageCache=1` 一致。
- **存活对象交叉验证**：22 s 时停止线程采堆，Inter 构建 `dumpheap -stat -live` 为 482,725 对象 / **68,310,014 B**，`Byte[]` 2,882 个 / 28,482,244 B，24 个 `GlyphTypeface`；无 Inter 构建为 482,348 对象 / **67,168,488 B**，`Byte[]` 2,846 个 / 27,353,532 B，18 个 `GlyphTypeface`，`Avalonia.Fonts.Inter.InterFontCollection` 与 Inter 字形对象均已消失。字体编码数组少 36 个、合计 **1,128,712 B**，存活对象总量少 **1.14 MB**。因此不能把 private 约 19 MB 的差值全部说成托管字体数组：dump 能证明少 6 个 Inter 字形，其余是进程提交/GC 保留与原生映射差异，未逐页归因。

### 26.4 实测 B：真机 120 Hz / 200% DPI，ANGLE/D3D 帧探针与画面核对
命令：`--perf-frames artifacts/perf/r13-{inter,nointer}-frames.json --perf-scenarios idle,nav-cold,nav-warm,scroll,idle-after`，单次配对运行（帧时间受桌面调度影响，不把单次小差值当性能提升）。

| 场景 | Inter 平均 / P95 / 最差 ms · 超预算帧 | 无 Inter 平均 / P95 / 最差 ms · 超预算帧 |
|---|---|---|
| idle | 20.31 / 32.27 / 71.78 · 29/121 | 20.18 / 31.43 / 45.31 · 31/123 |
| nav-cold | 18.36 / 54.60 / 95.44 · 30/136 · 8 停顿 | 19.01 / 72.62 / 99.06 · 35/143 · 5 停顿 |
| nav-warm | 16.54 / 45.04 / 80.96 · 32/153 · 6 停顿 | 15.43 / 36.44 / 76.76 · 31/185 · 3 停顿 |
| scroll-settings-plain | 9.38 / 16.55 / 17.53 · 0/239 | 9.83 / 16.61 / 41.37 · 1/239 |
| scroll-creator-plain | 8.35 / 8.96 / 16.67 · 0/239 | 8.69 / 9.00 / 86.19 · 1/239 |
| scroll-instances-plain | 18.89 / 25.13 / 42.37 · 22/239 | 19.68 / 25.27 / 72.07 · 25/239 |
| scroll-download-plain | 17.06 / 17.49 / 91.62 · 2/239 | 17.06 / 17.35 / 91.38 · 2/238 |
| idle-after | 18.74 / 30.61 / 32.54 · 29/138 | 19.99 / 31.55 / 43.45 · 40/129 |

- 两组的滚动距离一致（settings 5679 px、creator 5280 px、instances 5085 px、download 5756/5752 px；music 仍因内容未超出视口而 `skipped`）。整体帧分布接近，没有迹象显示删字体引入卡顿或 GPU 回退；本轮不为帧时间宣称收益，既有转场卡顿仍留待后续。
- 截图（980×606，RGBA）逐像素对比：`scroll-instances-plain-mid.png`、`scroll-download-plain-mid.png` 与最终画面 **0 像素差异**，这些含文字的静态采样页渲染逐像素一致；`scroll-settings-plain-mid.png` 仅 234 像素（0.039%）在一个 33×9 小区域有差异；`opening.png` 775 像素（0.130%，差异包围盒 621×323）、`scroll-creator-plain-mid.png` 4,404 像素（0.742%，包围盒 621×446）有局部差异，单凭配对截图不能把这些瞬时差异逐像素归因为动画或布局；最终静态画面 SHA-256 两边相同（`df25c51b…`）。

### 26.5 验证与清理
- `dotnet build Mofumofu.Launcher/Mofumofu.Launcher.csproj -c Release -v:minimal`：0 警告 0 错误；Release 输出不再含 `Avalonia.Fonts.Inter.dll`；`git grep` 无产品代码/项目引用。
- 相关回归子集（`HomeWidgetGlassTests`、`RetainedPageNavigationTests`、`SoftwareRenderingSettingsTests`、`PerformancePolicyTests`、`PageCacheLruTests`、`StartupWarmupSchedulingTests`、`PreBlurGlassTests`、`MemoryReclaimerTests`、`DebugViewPerfTests`、`ThreadAffineStatics`）：**50 / 50 通过**（18 s，未跳过）。其中较窄的内存/预热/性能 5 类 **9 / 9 通过**（4 s）。完整测试套件两次运行（约 4 分钟与约 10 分钟）均超时未产出结果，未计入通过，也未定位到具体慢测；检查后无残留 testhost/launcher 进程。
- 临时 402–403 MB 堆转储和诊断脚本在取证后删除；保留文本报告与截图供复核。此前未提交的无关文件未纳入本次改动，本轮产品改动仅上述两行。

---

## 27. 第十四轮：普通 Border 玻璃面接入预模糊底图与滚动采样作用域

### 27.1 先量出回退点
第 26 轮之后帧率探针在真机（120 Hz / 200% DPI / ANGLE）复测滚动场景，发现实例页与下载页滚动回到约 30–40 fps：
- `scroll-instances-plain` 平均约 29–33 ms，`scroll-download-plain` 平均约 31 ms；同轮 `dropbackdrop`（临时摘掉全部原生 backdrop）只有约 8–18 ms。
- `CollectGlass` 列出的原生毛玻璃面：实例页 6 块（`DetailPanel` 672×474、4 张 `stat-card`、1 张 `card-soft`，合计约 1.11M 设备像素），下载页 1 块（资源列表外层的 `Border.card` 688×424，约 1.11M 设备像素）。
- 这些面都是普通 `Border`，没有 `NekoCard` 模板里的 `PART_GlassBackdrop` 玻璃层，所以第 16 轮的预模糊底图没有覆盖它们；滚动时每帧仍重算原生 backdrop 模糊。
- 另外 `PreBlurGlass.UpdateOffsets` 每次滚动都会遍历全部已接管的 `NekoCard`（含停用保留在树上的页面），笔刷矩形没变也重复写入，造成每帧对停用页的无谓失效。

### 27.2 改动
- `Services/PreBlurGlass.cs`：
  - 预模糊底图扩展到普通 `Border` 玻璃面：用「预模糊壁纸位图 + 原背景画刷」合成的 `DrawingBrush` 直接替换 `Background`，`SourceRect`（Viewbox）按 Border 在窗口中的位置逐帧平移；`Border` 自己的描边、圆角裁剪、透明度与子内容保持原样。关闭 / 失配时还原原 `Background` 并交回原生 backdrop。
  - 准入条件与 `NekoCard` 相同（在 `PageHost` 页面内、到宿主之间没有非透明祖先底色 / 特效）；嵌套玻璃允许祖先本身是**已接管的预模糊 Border**，把祖先原底色作为额外图层叠加在快照之上，再叠自己的底色（底色都是约 95% 不透明的画刷，二次模糊的量级可忽略）。外层先接管、内层再求值，候选表跨 `Invalidate` 保留，窗口尺寸 / 主题 / 壁纸变化后自动重建。
  - 滚动采样按来源滚动容器定向更新：每块玻璃面订阅祖先链上所有 `ScrollViewer`，某容器滚动时只更新挂在它上面的玻璃面；停用页（保留挂载）不再跟着刷新，采样矩形未变化时跳过写入。
  - 窗口尺寸 / DPI 变化不再走 `ReevaluateAll`（一次 `SizeChanged` 会重复求值全部卡片与 Border 候选）：`InvalidateForSize` 只作废代次、把已接管的玻璃面退回原生 backdrop，并为已知窗口排一次快照重建，重建完成后统一重新求值。
- `Services/GlassEffects.cs`：抽出 `ApplyNativeBlur` 并新增内部 `RestoreNativeBlur(Border)`，让预模糊退回原生毛玻璃时缓存策略与半径与统一套用一致。

### 27.3 实测（同机 Release，新旧二进制交替 A/B）
本机同一时间有 IDE / 音乐等后台负载（约 44% CPU），绝对帧时间整体偏高且波动大，因此用交替成对运行比较：

| 运行 | 场景 | 平均 ms | P50 ms | P95 ms | 原生玻璃面 |
|---|---|---:|---:|---:|---:|
| 旧（ab-base1） | scroll-instances-plain | 32.50 | 33.19 | 42.79 | 6 |
| 新（ab-new1） | scroll-instances-plain | **18.08** | **16.75** | **25.29** | **0** |
| 旧（ab-base2） | scroll-instances-plain | 28.95 | 25.84 | 41.21 | 6 |
| 新（ab-new2） | scroll-instances-plain | **13.87** | **16.19** | **25.04** | **0** |
| 旧（ab-base1） | scroll-download-plain | 31.22 | 33.04 | 40.75 | 1 |
| 新（ab-new1） | scroll-download-plain | **22.59** | **24.27** | **26.85** | **0** |
| 旧（ab-base2） | scroll-download-plain | 31.51 | 33.07 | 50.34 | 1 |
| 新（ab-new2） | scroll-download-plain | **20.52** | **16.89** | **25.58** | **0** |
| 旧（ab-base1） | scroll-settings-plain | 16.74 | 16.70 | 25.71 | 0 |
| 新（ab-new1） | scroll-settings-plain | 22.67 | 24.35 | 33.53 | 0 |
| 旧（ab-base2） | scroll-settings-plain | 19.17 | 18.73 | 26.77 | 0 |
| 新（ab-new2） | scroll-settings-plain | 19.69 | 16.80 | 32.96 | 0 |

- 实例页滚动平均帧时间两组成对下降约 **42%–52%**（P50 从 33.19 / 25.84 回到 16.75 / 16.19 ms，约 60 fps）；下载页平均下降约 **28%–35%**（P50 从 33.04 / 33.07 回到 24.27 / 16.89 ms）；原生玻璃面 6 / 1 → 0。
- 设置页原本就由预模糊卡片覆盖，两轮分别 16.74→22.67 与 19.17→19.69，落在本机负载波动范围内，本轮不为它宣称收益。
- 改后同轮对照：实例页 `plain` 19.58 vs `dropbackdrop` 20.29、下载页 19.27 vs 22.13、设置页 15.98 vs 19.82（均在同轮噪声内），说明三页滚动时已量不到毛玻璃附加成本。

### 27.4 画面核对
- 与 `MOFU_PREBLUR=0`（全部原生 backdrop）在同一滚动位置抓帧逐像素对比（980×606）：
  - 下载页：差异像素 46.6%，最大通道差 **5/255**，差异像素平均约 2；卡片底色区域典型值 `(37,29,24)` → `(38,30,26)`，属于 DrawingBrush 内图像与底色合成与原生分层合成的取整差，无可见变化。
  - 实例页：最大 **6/255**，差异像素平均 1.3；嵌套玻璃的祖先底色链只省略了「对近不透明父底色再模糊一次」，二阶贡献 <1%。
  - 设置页：差异仅来自页面上的动态内存数值（两次运行系统可用内存不同），玻璃区域一致。
- 未改变任何圆角、描边、模糊半径、颜色或布局。

### 27.5 验证
- `tests/Mofumofu.Launcher.Tests/PreBlurGlassTests.cs` 新增 `Border_glass_surfaces_adopt_preblurred_background_and_restore_it_when_glass_is_disabled`：覆盖普通 Border 接入 `DrawingBrush`、嵌套底色图层顺序、关闭毛玻璃还原原背景 / 摘除特效、重新开启恢复预模糊、窗口尺寸变化后重新接管。
- 目视核对：实例页 / 下载页滚动中段截图（`r27-after3.*.mid.png`）与切页转场帧（`r27-trans.*.png`，设置页、账号页转场 45/120/140 ms）圆角、描边、卡片底色无接缝或偏移。
- 受影响回归子集（`PreBlurGlassTests`、`HomeWidgetGlassTests`、`StartupWarmupSchedulingTests`、`RetainedPageNavigationTests`、`WallpaperGlassSurfaceTests`、`DebugViewPerfTests`、`PerformancePolicyTests`、`OreUiThemeTests`、`ThemeSwitchStabilityTests`）：最终连续两轮重跑均 **67 / 67 通过**（各约 47 s，`artifacts/perf/test-ext-final-1.log` / `-2.log`）；该子集此前一次运行在主机高负载下有 1 项失败，随后三轮均全绿、未复现。
- Release 构建 `Mofumofu.Launcher`：0 错误。
- 基线对照用的临时 git worktree 已移除；帧率报告与对照截图保留在 `artifacts/perf/`（未跟踪）。

---

## 28. 第十五轮：游戏会话即时释放（挂起毛玻璃 + 只留当前页）

### 28.1 行为
- **触发时机（游戏窗口就绪后）**：游戏会话本身仍由点击启动进入「正在启动…」时开始（`GameState.Start()` → `PerformancePolicy.EnterGameSession()`，动态动效策略沿用）；省内存清理改由独立信号 `GameState.IsGameWindowReady` 驱动：`LaunchController` 订阅 `LaunchProgress.WindowReady`（检测到游戏渲染线程输出、窗口确实就绪）后调用 `GameState.MarkWindowReady()` 并广播 `GameWindowReadyChanged`。点击启动的准备 / 校验 / 补全阶段与窗口就绪前失败 / 取消都不会清理。`GameState.Stop()`（失败 / 取消 / 游戏退出统一走 `LaunchController.OnCompleted`）清零该状态并在曾就绪时广播恢复。**所有性能策略档位都生效**，不改写用户的 `PanelBlur` / 动效偏好。
- 窗口就绪时（`MainWindow.OnGameWindowReadyChanged`）：
  - `GlassEffects.SetSessionSuspended(true)`：只挂起生效状态（`IsActive()` 直接返回 false，`NekoGlass.Enabled` 同步关闭），设置页 / 主题切换 / 新建页面都不会把模糊重新打开；`StartMenuBackdrop.ResolveCurrent()` 同步退回黑白半透明遮罩。
  - `PreBlurGlass.Suspend()`：把已接管的 `NekoCard` 与普通 `Border` 玻璃面立即退回原背景（等 `Refresh` 清掉剩余原生 backdrop），并释放 1960×1292 的预模糊快照位图；挂起期间 `RequestBuild` 拒绝重建快照。
  - `MainWindow.TrimPageCache()` 在窗口就绪后预算为 1：立刻只保留当前展示页；`IsPageProtected` 仍保护当前页与 `mofuagent` 页（保留进行中的会话与未发送草稿，用户确认选择）。转场中受保护的旧宿主会在转场收尾时按同一预算淘汰。
  - 立刻叫醒闲置回收计时器（`TriggerIdleReclaimNow`）：后台 GC + 空闲时 `EmptyWorkingSet`，不等 2.5 秒停手窗口。
- 游戏结束收尾（`GameState.Stop()` 广播 `GameWindowReadyChanged`）：`PreBlurGlass.DeferBuildFor(320 ms)` 后再 `GlassEffects.SetSessionSuspended(false)` → `Refresh` 按当前 `PanelBlur` / 界面风格恢复原生毛玻璃，预模糊底图延后到 320 ms 后重建（与启动开场动画后的延后窗口一致，期间原生 backdrop 兜底，避免刚切回启动器就同步构建 60–100 ms）；页面缓存预算回到正常值。
- 窗口在游戏窗口就绪后关闭时，`OnClosed` 复位 `SessionSuspended`；若窗口是在窗口就绪后重新创建的，构造时也会按 `GameState.IsGameWindowReady` 挂起毛玻璃，避免同进程后续窗口状态不一致。
- 说明：现有闲置回收在完全无操作 2.5 秒后本来就会把页面缓存压到 1；本轮改动的价值是把清理从「闲置之后」提前到「游戏窗口就绪」这一刻，并同时挂起毛玻璃与释放预模糊快照位图。

### 28.2 验证
- 新增 `tests/Mofumofu.Launcher.Tests/GameSessionGlassTests.cs`：
  - 挂起期间 `BlurActive=false`、`Enabled` 与设置里的 `PanelBlur` 不被改写；会话中切换开关只记录选择，恢复后按最新选择生效；
  - 真实 `MainWindow` + `LaunchProgress` 模拟运行：`BeginSimulatedRun`（点击启动）后页面缓存与毛玻璃保持原样；`SimulateWindowReady()` 后立刻只留下当前页与 `mofuagent`、毛玻璃挂起且用户设置不变；`Cancel()` 后恢复；窗口就绪前取消不清理；「关闭 / 动态」档位下同样挂起并恢复；窗口在就绪状态关闭时复位挂起标志。
- `PreBlurGlassTests` 补充游戏会话挂起断言：Border 玻璃面退回原背景、`SnapshotCount == 0`，恢复后重新接管并重建快照。
- 受影响回归集合（`GameSessionGlassTests`、`PreBlurGlassTests`、`HomeWidgetGlassTests`、`StartupWarmupSchedulingTests`、`RetainedPageNavigationTests`、`WallpaperGlassSurfaceTests`、`DebugViewPerfTests`、`PerformancePolicyTests`、`OreUiThemeTests`、`ThemeSwitchStabilityTests`、`StartMenuBackdropTests`、`PerformanceSettingsUiTests`）+ 启动反馈回归（`LaunchFeedbackTests`）：**89 / 89 通过**（约 63 s，`artifacts/perf/test-window-ready-wide.log`）。
- 未在真实 Minecraft 启动过程中实测内存曲线（需真实游戏进程）；行为与状态切换由无头 UI 用例覆盖。
