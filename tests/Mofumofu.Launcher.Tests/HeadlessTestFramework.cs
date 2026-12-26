using Xunit.Abstractions;
using Xunit.Sdk;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 自定义 xUnit 测试框架入口：在 xUnit 创建任何测试集合之前先把无头 Avalonia UI 线程启动起来，
/// 并在该线程上预热静态 Avalonia 对象缓存。
///
/// 为什么不能等到第一个 UI 测试再启动：启动前跑的逻辑测试（例如插件测试触发
/// <c>PluginSession</c> 在后台线程访问 <c>IconParkGlyphs.ByKey</c>）会把静态 Geometry 的归属线程
/// 固定在测试线程池线程上，之后 UI 线程渲染就会整窗失败。
/// 为什么不用 [ModuleInitializer]：模块初始化器运行期间同一模块里的类型访问会被阻塞，
/// 而 UI 线程启动需要访问本程序集里的 HeadlessTestApp/HeadlessUi，会互相等待。
/// </summary>
public sealed class HeadlessTestFramework : XunitTestFramework
{
    public HeadlessTestFramework(IMessageSink messageSink)
        : base(messageSink)
    {
        HeadlessUi.EnsureStarted();
    }
}
