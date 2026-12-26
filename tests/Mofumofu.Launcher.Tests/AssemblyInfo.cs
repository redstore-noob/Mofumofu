using Xunit;

// 在 xUnit 执行任何测试之前启动无头 UI 线程并预热线程亲和的静态缓存（见 HeadlessTestFramework）。
[assembly: TestFramework("Mofumofu.Launcher.Tests.HeadlessTestFramework", "Mofumofu.Launcher.Tests")]

// 启动器测试大量共享进程级静态状态：YamlRead.DataRoot、LocalSettings.Current、ThemeManager、
// Localization、PluginManager、Avalonia 无头应用等。它们分散在几十个测试类里，很多类并没有加入
// [Collection("AgentSettings")]，默认会按 collection 并行执行，于是出现这类顺序相关抖动：
// 一个 UI 测试正在往自己的临时 DataRoot 写配置，另一个异步逻辑测试把 DataRoot 改回了默认目录；
// 或者一个测试把 LocalSettings.SuppressPersistence 打开，另一个测试刚好在读持久化行为。
// 这类失败和产品逻辑无关，只是测试之间互相踩全局状态，排查成本却很高。
// 这里统一关闭测试集合并行：UI 用例本来就被 HeadlessUi 串行在唯一 UI 线程上，
// 关闭并行只多花一点非 UI 用例的时间，换来确定性的执行顺序。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
