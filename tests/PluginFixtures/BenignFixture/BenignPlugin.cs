using System.Globalization;
using Mofumofu.ExtensionAPI;

namespace BenignFixture;

/// <summary>正常插件夹具：验证跨进程加载、声明式界面、配置、沙箱、页面与回调链路（API 1.0）。</summary>
public sealed class BenignPlugin : IMofuPlugin
{
    private IPluginContext _context = null!;

    public string Name => "Benign Fixture";

    public Version Version => new(1, 2, 3);

    public PluginType Kind => PluginType.Tool;

    public string Description => "well-behaved test plugin";

    public bool Init(IPluginContext context)
    {
        _context = context;
        context.Log("benign init");

        // 沙箱内写一个标记文件（宿主测试读取它确认插件真的跑在独立进程里）。
        File.WriteAllText(Path.Combine(context.Sandbox.DataDirectory, "hello.txt"), "hello from pid " + Environment.ProcessId);

        if (string.IsNullOrEmpty(context.Config.Get("counter")))
        {
            context.Config.Set("counter", "1");
        }

        context.UI.Widgets.AddResponsive("summary", BuildWidget);

        UiNode? icon = context.UI.Icons.Create("IconFluentPuzzle", 16);
        context.UI.Pages.Register("测试页", BuildPage, icon, false);

        context.UI.Pages.Inject("home", PageSlot.Banner, () => Ui.Card(Ui.Text("来自插件的横幅")), 0);
        return true;
    }

    private UiNode BuildWidget(WidgetLayoutContext layout)
    {
        IHost host = _context.Host;
        string counter = _context.Config.Get("counter") ?? "0";
        return Ui.Stack(
            Ui.Text(layout.Breakpoint == WidgetBreakpoint.Small ? "Fixture" : "Benign Fixture", fontSize: 15, bold: true, wrap: true),
            Ui.Row(
                Ui.Text(host.InstanceCount.ToString(CultureInfo.InvariantCulture), fontSize: 18, bold: true),
                Ui.Muted("实例 · 计数 " + counter)));
    }

    private UiNode BuildPage()
    {
        return Ui.Stack(
            Ui.Title("Fixtures 测试页"),
            Ui.Muted("来自跨进程插件的声明式页面"),
            Ui.Card(
                Ui.Text("这是一个卡片"),
                Ui.Button("点我", () => _context.UI.Popup.Toast("按钮被点击了"))),
            Ui.Progress(42),
            Ui.Divider(),
            Ui.Toggle("开关", true),
            Ui.Input("初始文本", _ => { }, "占位提示"));
    }
}
