using System.Globalization;
using Mofumofu.ExtensionAPI;
using Mofumofu.ExtensionAPI.Data;
using Mofumofu.ExtensionAPI.Sandbox;
using Mofumofu.ExtensionAPI.UI;

namespace BenignFixture;

/// <summary>正常插件夹具：验证跨进程加载、声明式界面、配置、沙箱与回调链路。</summary>
public sealed class BenignPlugin : IMofuPlugin
{
    private IPluginContext _context = null!;

    public string Name => "Benign Fixture";

    public Version Version => new(1, 2, 3);

    public PluginTypeEnum ExtensionType => PluginTypeEnum.Tool;

    public string Description => "well-behaved test plugin";

    public bool Init(IPluginContext context)
    {
        _context = context;
        context.Log("benign init");

        // 沙箱内写一个标记文件（宿主测试读取它确认插件真的跑在独立进程里）。
        File.WriteAllText(Path.Combine(context.Sandbox.DataDirectory, "hello.txt"), "hello from pid " + Environment.ProcessId);

        if (string.IsNullOrEmpty(context.Config.ConfigGet("counter")))
        {
            context.Config.ConfigAdd("counter", "1");
        }

        context.Widget.WidgetAddResponsive("summary", BuildWidget);

        if (context.CreateIcon("IconFluentPuzzle", 16) is { } icon)
        {
            context.PageRegister.RegisterPage("测试页", BuildPage, icon, false);
        }

        context.Pages.Add("home", PageSlot.Banner, () => Ui.Card(Ui.Text("来自插件的横幅")), 0);
        return true;
    }

    private UiNode BuildWidget(WidgetLayoutContext layout)
    {
        IHostInfo host = _context.Host;
        string counter = _context.Config.ConfigGet("counter");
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
                Ui.Button("点我", () => _context.Popup.Toast("按钮被点击了"))),
            Ui.Progress(42),
            Ui.Divider(),
            Ui.Toggle("开关", true),
            Ui.Input("初始文本", _ => { }, "占位提示"));
    }
}
