using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.ExtensionAPI;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第三轮审计回归（R9）：官方示例插件 MofuPulse 的「跟随主题切换提示」开关。
/// 旧实现每次打开开关都 += Theme.Changed，关闭时从不退订：反复切换会重复弹 Toast、订阅无限累积。
/// 这里用 DispatchProxy 伪造 IPluginContext 在进程内加载示例插件并直接驱动开关回调，不启动工作进程。
/// </summary>
[Trait("Category", "PluginIntegration")]
public sealed class Round3MofuPulseTests
{
    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[], object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            Handler!(targetMethod!, args ?? Array.Empty<object?>());
    }

    private static T Make<T>(Func<MethodInfo, object?[], object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    private static object? Default(Type type)
    {
        if (type == typeof(void)) return null;
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    private static UiNode? FindToggle(UiNode root)
    {
        var stack = new Stack<UiNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            UiNode node = stack.Pop();
            if (node.Type == UiNodeTypes.Toggle && node.OnToggled is not null) return node;
            if (node.Children is null) continue;
            foreach (UiNode child in node.Children)
            {
                if (child is not null) stack.Push(child);
            }
        }
        return null;
    }

    [Fact]
    public void MofuPulse_toggle_subscribes_to_theme_once_and_unsubscribes_when_toggled_off()
    {
        string dll = Path.Combine(AppContext.BaseDirectory, "TestPlugins", "MofuPulse", "Mofumofu.Extension.MofuPulse.dll");
        Assert.True(File.Exists(dll), "缺少示例插件产物：" + dll);
        Assembly pluginAssembly = Assembly.LoadFrom(dll);
        Type pluginType = pluginAssembly.GetType("Mofumofu.Extension.MofuPulse.MofuPulsePlugin", throwOnError: true)!;
        var plugin = Assert.IsAssignableFrom<IMofuPlugin>(Activator.CreateInstance(pluginType));

        int themeAdds = 0;
        int themeRemoves = 0;
        Func<UiNode>? pageFactory = null;
        IDisposable disposable = Make<IDisposable>((_, _) => null);

        ITheme theme = Make<ITheme>((method, _) =>
        {
            switch (method.Name)
            {
                case "get_AccentHex": return "#2F88FF";
                case "get_Mode": return "dark";
                case "get_IsLight": return false;
                case "add_Changed":
                    Interlocked.Increment(ref themeAdds);
                    return null;
                case "remove_Changed":
                    Interlocked.Increment(ref themeRemoves);
                    return null;
                default: return Default(method.ReturnType);
            }
        });

        IPopup popup = Make<IPopup>((method, _) => Default(method.ReturnType));

        IPages pages = Make<IPages>((method, args) =>
        {
            if (method.Name == "Register" && args.Length >= 2 && args[1] is Func<UiNode> factory)
            {
                pageFactory = factory;
            }
            return method.ReturnType == typeof(void) ? null : disposable;
        });

        IWidgets widgets = Make<IWidgets>((method, _) => method.ReturnType == typeof(void) ? null : disposable);
        ITaskbar taskbar = Make<ITaskbar>((method, _) => method.ReturnType == typeof(void) ? null : disposable);
        ITray tray = Make<ITray>((method, _) => method.ReturnType == typeof(void) ? null : disposable);
        IWallpaper wallpaper = Make<IWallpaper>((method, _) => method.ReturnType == typeof(void) ? null : disposable);
        IStyles styles = Make<IStyles>((method, _) => method.ReturnType == typeof(void) ? null : disposable);
        IIcons icons = Make<IIcons>((method, _) => method.Name switch
        {
            "get_All" => Array.Empty<string>(),
            "Create" => null,
            "Exists" => false,
            _ => Default(method.ReturnType),
        });

        IUi ui = Make<IUi>((method, _) => method.Name switch
        {
            "get_Popup" => popup,
            "get_Pages" => pages,
            "get_Widgets" => widgets,
            "get_Taskbar" => taskbar,
            "get_Tray" => tray,
            "get_Wallpaper" => wallpaper,
            "get_Styles" => styles,
            "get_Theme" => theme,
            "get_Icons" => icons,
            _ => Default(method.ReturnType),
        });

        IConfig config = Make<IConfig>((method, _) => method.Name switch
        {
            "Get" => null,
            "Set" => true,
            "Remove" => false,
            _ => Default(method.ReturnType),
        });

        IPluginSandbox sandbox = Make<IPluginSandbox>((method, _) => method.Name switch
        {
            "get_Id" => "mofupulse-test",
            "get_DataDirectory" => Path.GetTempPath(),
            "ResolvePath" => Path.GetTempPath(),
            "Contains" => false,
            "TryGetSecret" => false,
            _ => Default(method.ReturnType),
        });

        IHost host = Make<IHost>((method, _) => method.Name switch
        {
            "get_PluginApiVersion" => "1.0.0",
            "get_LauncherVersion" => "1.0.0",
            "get_InstanceCount" => 2,
            "get_AccountCount" => 1,
            "get_ThemeName" => "dark",
            "get_RemainingMemoryMb" => 1024,
            _ => Default(method.ReturnType),
        });

        IGame game = Make<IGame>((method, _) => Default(method.ReturnType));
        IInstances instances = Make<IInstances>((method, _) => Default(method.ReturnType));
        IDownloads downloads = Make<IDownloads>((method, _) => Default(method.ReturnType));

        IPluginContext context = Make<IPluginContext>((method, _) => method.Name switch
        {
            "get_UI" => ui,
            "get_Game" => game,
            "get_Instances" => instances,
            "get_Downloads" => downloads,
            "get_Config" => config,
            "get_Sandbox" => sandbox,
            "get_Host" => host,
            "Log" => null,
            _ => Default(method.ReturnType),
        });

        Assert.True(plugin.Init(context));
        Assert.NotNull(pageFactory);
        UiNode page = pageFactory!();
        UiNode? toggle = FindToggle(page);
        Assert.NotNull(toggle);
        Action<bool> onToggled = toggle!.OnToggled!;

        onToggled(true);
        Assert.Equal(1, Volatile.Read(ref themeAdds));
        Assert.Equal(0, Volatile.Read(ref themeRemoves));

        onToggled(false);
        Assert.Equal(1, Volatile.Read(ref themeRemoves));

        onToggled(false);
        Assert.Equal(1, Volatile.Read(ref themeRemoves));

        onToggled(true);
        Assert.Equal(2, Volatile.Read(ref themeAdds));
        onToggled(true);
        Assert.Equal(2, Volatile.Read(ref themeAdds));
    }
}
