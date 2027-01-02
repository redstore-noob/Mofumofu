using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.ExtensionAPI;
using Mofumofu.Launcher.Services.Plugins;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 对 official-plugins/ 下候选收录插件做「真实编译产物 + 假 IPluginContext」的行为测试：
/// 通过 DispatchProxy 模拟宿主各能力域，直接点击 UiNode 回调验证交互与沙箱配置持久化。
/// </summary>
[Trait("Category", "PluginIntegration")]
public sealed class OfficialPluginsTests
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

    private static object? Default(Type type) =>
        type == typeof(void) ? null : type.IsValueType ? Activator.CreateInstance(type) : null;

    private static readonly string[] ExpectedPlugins =
    {
        "MofuNotes", "ModQuickToggle",
    };

    private sealed class FakeEnv
    {
        public Dictionary<string, string> Config { get; } = new();
        public List<string> Toasts { get; } = new();
        public UiNode? LastWidget;
        public Func<UiNode>? PageFactory;
        public InstanceInfo? SelectedInstance;
        public List<InstanceInfo> Instances = new();
        public List<ModFileInfo> Mods = new();
        public List<(string File, bool Enabled)> SetModCalls = new();

        public IPluginContext Context { get; }

        public FakeEnv()
        {
            IDisposable disposable = Make<IDisposable>((_, _) => null);

            var icons = Make<IIcons>((method, args) => method.Name switch
            {
                "Exists" => true,
                "Create" => Ui.Icon((string)args[0]!, 16),
                _ => Default(method.ReturnType),
            });
            var popup = Make<IPopup>((method, args) =>
            {
                if (method.Name == "Toast") Toasts.Add((string)args[0]!);
                return null;
            });
            var widgets = Make<IWidgets>((method, args) =>
            {
                switch (method.Name)
                {
                    case "Add":
                        LastWidget = (UiNode)args[1]!;
                        return disposable;
                    case "Edit":
                        LastWidget = (UiNode)args[1]!;
                        return null;
                    default:
                        return Default(method.ReturnType);
                }
            });
            var pages = Make<IPages>((method, args) =>
            {
                if (method.Name == "Register" && args[1] is Func<UiNode> factory) PageFactory = factory;
                return disposable;
            });
            var ui = Make<IUi>((method, _) => method.Name switch
            {
                "get_Icons" => icons,
                "get_Popup" => popup,
                "get_Widgets" => widgets,
                "get_Pages" => pages,
                _ => Default(method.ReturnType),
            });
            var game = Make<IGame>((method, _) => method.Name switch
            {
                "GetInstancesAsync" => Task.FromResult((IReadOnlyList<InstanceInfo>)Instances),
                "GetSelectedInstanceAsync" => Task.FromResult(SelectedInstance),
                _ => Default(method.ReturnType),
            });
            var instances = Make<IInstances>((method, args) =>
            {
                switch (method.Name)
                {
                    case "GetModsAsync": return Task.FromResult((IReadOnlyList<ModFileInfo>)Mods.ToList());
                    case "SetModEnabledAsync":
                        SetModCalls.Add(((string)args[1]!, (bool)args[2]!));
                        return Task.FromResult(true);
                    default:
                        return Default(method.ReturnType);
                }
            });
            var config = Make<IConfig>((method, args) => method.Name switch
            {
                "Get" => Config.TryGetValue((string)args[0]!, out string? v) ? v : null,
                "Set" => SetConfig((string)args[0]!, (string)args[1]!),
                "Remove" => Config.Remove((string)args[0]!),
                _ => Default(method.ReturnType),
            });
            Context = Make<IPluginContext>((method, _) => method.Name switch
            {
                "get_UI" => ui,
                "get_Game" => game,
                "get_Instances" => instances,
                "get_Config" => config,
                "Log" => null,
                _ => Default(method.ReturnType),
            });
        }

        private bool SetConfig(string key, string value)
        {
            Config[key] = value;
            return true;
        }
    }

    private static IMofuPlugin LoadPlugin(string folder, string typeFullName)
    {
        string dll = Path.Combine(AppContext.BaseDirectory, "TestPlugins", "Official", folder, folder + ".dll");
        Assert.True(File.Exists(dll), "候选插件未编译或未复制到测试目录：" + dll);
        var assembly = Assembly.LoadFrom(dll);
        Type type = assembly.GetType(typeFullName, throwOnError: true)!;
        return Assert.IsAssignableFrom<IMofuPlugin>(Activator.CreateInstance(type));
    }

    private static IEnumerable<UiNode> Walk(UiNode? root)
    {
        if (root is null) yield break;
        yield return root;
        if (root.Children is null) yield break;
        foreach (UiNode child in root.Children)
            foreach (UiNode item in Walk(child))
                yield return item;
    }

    private static List<UiNode> Buttons(UiNode root) =>
        Walk(root).Where(n => n.Type == UiNodeTypes.Button && n.OnClick is not null).ToList();

    private static UiNode RequireButton(UiNode root, Func<string, bool> match) =>
        Buttons(root).First(b => b.Text is not null && match(b.Text));

    private static UiNode RequireInput(UiNode root) =>
        Walk(root).First(n => n.Type == UiNodeTypes.Input && n.OnTextChanged is not null);

    private static UiNode RequireToggle(UiNode root, string label) =>
        Walk(root).First(n => n.Type == UiNodeTypes.Toggle && n.Text == label && n.OnToggled is not null);

    private static string AllText(UiNode root) =>
        string.Join(" | ", Walk(root).Where(n => !string.IsNullOrEmpty(n.Text)).Select(n => n.Text));

    private static async Task InvokeAsyncTask(IMofuPlugin plugin, string methodName, params object[] args)
    {
        MethodInfo method = plugin.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.NotNull(method);
        if (method.Invoke(plugin, args) is Task task) await task;
    }

    [Fact]
    public void Candidate_manifests_declare_valid_permissions_and_png_icons()
    {
        foreach (string folder in ExpectedPlugins)
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "TestPlugins", "Official", folder);
            Dictionary<string, string> yaml = PluginManifest.ParseYamlLines(Path.Combine(dir, "plugin.yaml"));
            Assert.Equal(folder, yaml["id"]);
            Assert.Equal("1.0.0", yaml["apiVersion"]);
            foreach (string permission in yaml["permissions"].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                Assert.True(PluginPermissionZones.IsKnown(permission), $"{folder} 声明了未知权限 {permission}");

            byte[] icon = File.ReadAllBytes(Path.Combine(dir, "icon.png"));
            Assert.True(icon.Length > 100 && icon[0] == 0x89 && icon[1] == 0x50, $"{folder} icon.png 不是有效 PNG");
            Assert.True(File.ReadAllText(Path.Combine(dir, "description.md")).Length > 30);
        }
    }

    [Fact]
    public void MofuNotes_add_toggle_and_clear_persist_to_sandbox_config()
    {
        IMofuPlugin plugin = LoadPlugin("MofuNotes", "MofuNotes.MofuNotesPlugin");
        var env = new FakeEnv();
        Assert.True(plugin.Init(env.Context));

        RequireInput(env.LastWidget!).OnTextChanged!("写一份联机计划");
        RequireButton(env.LastWidget!, t => t == "添加").OnClick!();
        Assert.Contains("写一份联机计划", env.Config["todos"]);

        RequireButton(env.LastWidget!, t => t.StartsWith("○ ")).OnClick!();
        Assert.Contains("\"Done\":true", env.Config["todos"]);

        RequireButton(env.LastWidget!, t => t == "清已完成").OnClick!();
        Assert.Equal("[]", env.Config["todos"]);
        Assert.True(env.Toasts.Count > 0);
    }

    [Fact]
    public async Task ModQuickToggle_filters_and_enables_mods_via_host_api()
    {
        IMofuPlugin plugin = LoadPlugin("ModQuickToggle", "ModQuickToggle.ModQuickTogglePlugin");
        var env = new FakeEnv
        {
            SelectedInstance = new InstanceInfo("inst1", "主世界生存", "1.21", "Fabric", null, TimeSpan.Zero, 3, 1, 4096),
            Mods =
            {
                new ModFileInfo("sodium.jar", true, 1024),
                new ModFileInfo("optifine.jar", false, 2048),
                new ModFileInfo("fabric-api.jar", true, 4096),
            },
        };
        Assert.True(plugin.Init(env.Context));
        await InvokeAsyncTask(plugin, "LoadSelectedInstanceAsync");
        Assert.Equal(3, Walk(env.LastWidget!).Count(n => n.Type == UiNodeTypes.Toggle));

        RequireToggle(env.LastWidget!, "optifine.jar").OnToggled!(true);
        for (int i = 0; i < 50 && env.SetModCalls.Count == 0; i++) await Task.Delay(20);
        Assert.Contains(env.SetModCalls, call => call.File == "optifine.jar" && call.Enabled);

        RequireInput(env.LastWidget!).OnTextChanged!("sodium");
        RequireButton(env.LastWidget!, t => t == "筛选").OnClick!();
        var toggles = Walk(env.LastWidget!).Where(n => n.Type == UiNodeTypes.Toggle).ToList();
        Assert.Single(toggles);
        Assert.Equal("sodium.jar", toggles[0].Text);
    }
}
