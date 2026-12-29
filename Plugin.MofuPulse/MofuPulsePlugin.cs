using System.Globalization;
using Mofumofu.ExtensionAPI;

namespace Mofumofu.Extension.MofuPulse;

/// <summary>
/// 官方示例插件：Mofu 面板（API 1.0）。
///
/// 演示 1.0 契约里最常用的几件事：
/// <list type="bullet">
/// <item>整个插件只用 <c>using Mofumofu.ExtensionAPI;</c> 一个命名空间。</item>
/// <item>响应式小组件（<c>UI.Widgets.AddResponsive</c>）：尺寸变了按断点重建，而不是拉伸。</item>
/// <item>注册一个自己的页面（<c>UI.Pages.Register</c>）与创作中心工具（<c>UI.Pages.RegisterTool</c>）。</item>
/// <item>沙箱配置（<c>Config.Get / Set</c>）与密钥保险箱（<c>Sandbox.SetSecret / TryGetSecret</c>）。</item>
/// <item>宿主非敏感概览（<c>Host</c>）与主题跟随（<c>UI.Theme</c>）。</item>
/// </list>
/// </summary>
public sealed class MofuPulsePlugin : IMofuPlugin
{
    private IPluginContext _context = null!;
    private IDisposable? _widget;
    private bool _themeSubscribed;

    public string Name => "Mofu 面板示例";

    public Version Version => new(1, 0, 0);

    public PluginType Kind => PluginType.General;

    public string Description => "展示启动器概览的响应式桌面小组件，同时演示插件沙箱、配置、页面与主题的用法。";

    public bool Init(IPluginContext context)
    {
        _context = context;
        context.Log("Mofu 面板启动，API " + context.Host.PluginApiVersion);

        // 1) 响应式小组件：窄 / 中 / 宽三档布局。
        _widget = context.UI.Widgets.AddResponsive("panel", BuildWidget);

        // 2) 注册一个自己的页面（带内置图标）与一个创作中心工具。
        UiNode? icon = context.UI.Icons.Create("IconFluentPuzzle", 16);
        context.UI.Pages.Register("Mofu 面板", BuildPage, icon);
        context.UI.Pages.RegisterTool("mofupulse.hello", "Mofu 问候", "生成一句带时间的问候", "IconFluentSparkle", BuildToolPage);

        // 3) 往主页顶部注入一条横幅。
        context.UI.Pages.Inject("home", PageSlot.Banner,
            () => Ui.Card(Ui.Row(Ui.Icon("IconFluentSparkle", 16, UiTones.Accent), Ui.Text("来自 Mofu 面板的问候"))), 0);

        // 4) 记住玩家自己的问候语：存在插件自己的沙箱配置里，已有值不覆盖。
        if (string.IsNullOrEmpty(context.Config.Get("greeting")))
        {
            context.Config.Set("greeting", "小肥鱼来报到喵~");
        }

        // 5) 第一次加载时弹个提示，告诉玩家怎么打开面板。
        if (context.Config.Get("welcomed") is null)
        {
            context.Config.Set("welcomed", "1");
            context.UI.Popup.Toast("Mofu 面板已加载，桌面右上角 ＋ 可以把它拖出来");
        }

        return true;
    }

    /// <summary>断点工厂：宿主每次重建都会调一次，必须是纯函数。</summary>
    private UiNode BuildWidget(WidgetLayoutContext layout)
    {
        IHost host = _context.Host;
        var panel = new List<UiNode>();

        panel.Add(Ui.Text(layout.Breakpoint == WidgetBreakpoint.Small ? "Mofu" : "Mofu 面板",
            fontSize: layout.Breakpoint == WidgetBreakpoint.Small ? 13 : 15, bold: true, wrap: true));

        switch (layout.Breakpoint)
        {
            case WidgetBreakpoint.Small:
                panel.Add(Ui.Text(host.InstanceCount.ToString(CultureInfo.InvariantCulture), fontSize: 30, bold: true));
                panel.Add(Ui.Muted("实例"));
                break;

            case WidgetBreakpoint.Large:
                panel.Add(StatRow(host.InstanceCount, "实例"));
                panel.Add(StatRow(host.AccountCount, "账号"));
                panel.Add(Ui.Muted("启动器 " + host.LauncherVersion + " · API " + host.PluginApiVersion));
                panel.Add(Greeting());
                panel.Add(Ui.Row(
                    Ui.Button("打开面板", () => _context.UI.Popup.Dialog(BuildPage(), "Mofu 面板")),
                    Ui.Button("提示一下", () => _context.UI.Popup.Toast(CurrentGreeting()), accent: false)));
                break;

            default:
                panel.Add(StatRow(host.InstanceCount, "实例"));
                panel.Add(StatRow(host.AccountCount, "账号"));
                break;
        }

        return Ui.Stack(panel.ToArray());
    }

    private static UiNode StatRow(int value, string label) =>
        Ui.Row(
            Ui.Text(value.ToString(CultureInfo.InvariantCulture), fontSize: 18, bold: true),
            Ui.Muted(label));

    private string CurrentGreeting()
    {
        string? stored = _context.Config.Get("greeting");
        return string.IsNullOrEmpty(stored) ? "小肥鱼来报到喵~" : stored;
    }

    private UiNode Greeting() =>
        Ui.Card(Ui.Stack(
            Ui.Text(CurrentGreeting(), fontSize: 11.5, wrap: true),
            Ui.Muted("配色跟随宿主主题：" + _context.UI.Theme.AccentHex + " · " + _context.UI.Theme.Mode)));

    private UiNode BuildPage()
    {
        IHost host = _context.Host;
        string sandboxDirectory = _context.Sandbox.DataDirectory;
        return Ui.Scroll(
            Ui.Stack(
                Ui.Title("Mofu 面板"),
                Ui.Muted("API 1.0 官方示例插件 · 界面全部由 UiNode 节点树描述"),
                Ui.Divider(),
                Ui.Card(
                    Ui.Text("宿主概览", bold: true),
                    StatRow(host.InstanceCount, "实例"),
                    StatRow(host.AccountCount, "账号"),
                    Ui.Muted("启动器版本 " + host.LauncherVersion),
                    Ui.Muted("插件 API " + host.PluginApiVersion),
                    Ui.Muted("剩余内存 " + host.RemainingMemoryMb.ToString(CultureInfo.InvariantCulture) + " MB")),
                Ui.Card(
                    Ui.Text("沙箱", bold: true),
                    Ui.Muted("沙箱 id：" + _context.Sandbox.Id),
                    Ui.Muted("数据目录：" + sandboxDirectory),
                    Ui.Muted("密钥保险箱只属于本插件，读不到启动器的全局凭据")),
                Ui.Card(
                    Ui.Text("问候语", bold: true),
                    Ui.Input(CurrentGreeting(), SaveGreeting, "输入新的问候语"),
                    Ui.Row(
                        Ui.Button("保存", () => _context.UI.Popup.Toast("问候语已保存")),
                        Ui.Button("读取", () => _context.UI.Popup.Toast(CurrentGreeting()), accent: false))),
                Ui.Card(
                    Ui.Text("主题", bold: true),
                    Ui.Text("当前主题色 " + _context.UI.Theme.AccentHex, tone: _context.UI.Theme.AccentHex),
                    Ui.Toggle("跟随主题切换提示", true, on =>
                    {
                        // 订阅只保留一份：页面每次重建 / 反复开关都 += 会让主题切换提示重复弹出。
                        if (on)
                        {
                            if (_themeSubscribed) return;
                            _themeSubscribed = true;
                            _context.UI.Theme.Changed += OnThemeChanged;
                        }
                        else if (_themeSubscribed)
                        {
                            _themeSubscribed = false;
                            _context.UI.Theme.Changed -= OnThemeChanged;
                        }
                    })),
                Ui.Progress(100, 240),
                Ui.Muted("图标库共 " + _context.UI.Icons.All.Count.ToString(CultureInfo.InvariantCulture) + " 个内置图标")));
    }

    private UiNode BuildToolPage()
    {
        DateTime now = DateTime.Now;
        return Ui.Stack(
            Ui.Title("Mofu 问候"),
            Ui.Muted("创作中心工具页示例：每次进入都会重新构建"),
            Ui.Card(
                Ui.Text("现在是 " + now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), fontSize: 18, bold: true),
                Ui.Text(CurrentGreeting(), wrap: true)),
            Ui.Button("把问候复制到提示", () => _context.UI.Popup.Toast(CurrentGreeting())));
    }

    private void SaveGreeting(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _context.Config.Set("greeting", text.Trim());
    }

    private void OnThemeChanged()
    {
        try
        {
            _context.UI.Popup.Toast("主题切换为 " + _context.UI.Theme.Mode + "（" + _context.UI.Theme.AccentHex + "）");
        }
        catch
        {
            // 插件停用/卸载过程中可能失败，忽略。
        }
    }
}
