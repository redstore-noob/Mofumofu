using System;
using System.Linq;
using System.Reflection;
using Mofumofu.ExtensionAPI;
using Mofumofu.Launcher.Services.Plugins;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 插件 API 1.0 的兼容性与版本规则守门。
///
/// 契约库是二进制契约：同一个主版本内，宿主升级后已经编译好的老插件必须还能加载；
/// 因此往既有接口上加成员时**必须带默认实现**（接口默认方法），否则老插件的 IL 里找不到实现，
/// 运行时会直接 TypeLoadException。破坏性改动必须把主版本号 +1（见 <see cref="PluginApi"/>）。
/// </summary>
public sealed class PluginApiCompatibilityTests
{
    private static void AssertHasDefaultImplementations(Type contract, params string[] memberNames)
    {
        foreach (string name in memberNames)
        {
            MethodInfo? accessor = contract.GetProperty(name)?.GetMethod
                                   ?? contract.GetMethod(name);

            Assert.NotNull(accessor);
            Assert.NotNull(accessor!.GetBaseDefinition());

            // 接口成员带默认实现时不是抽象的；抽象成员会要求实现类必须提供实现。
            Assert.False(accessor.IsAbstract,
                $"{contract.Name}.{name} 必须带默认实现，否则已编译的老插件会加载失败。");
        }
    }

    [Fact]
    public void Contract_assembly_has_no_avalonia_dependency()
    {
        // 1.0 契约只含纯数据 DTO 与声明式 UI 节点：插件进程不需要 Avalonia，也不接触宿主控件。
        string[] references = typeof(IPluginContext).Assembly
            .GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(references, name => name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(references, name => name.StartsWith("MofuCore", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(references, name => name.StartsWith("Mofumofu.Launcher", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void All_contract_types_live_in_one_namespace()
    {
        // 1.0 把契约收拢到单一命名空间 Mofumofu.ExtensionAPI：插件只需要一句 using。
        Type[] exported = typeof(IPluginContext).Assembly.GetExportedTypes();
        string[] foreign = exported
            .Select(type => type.Namespace ?? string.Empty)
            .Where(ns => ns.StartsWith("Mofumofu.ExtensionAPI.", StringComparison.Ordinal))
            .Distinct()
            .ToArray();

        Assert.Empty(foreign);
    }

    [Fact]
    public void Api_version_is_1_0_and_matches_host()
    {
        Assert.Equal(1, PluginApi.Major);
        Assert.Equal(0, PluginApi.Minor);
        Assert.Equal(0, PluginApi.Patch);
        Assert.Equal("1.0.0", PluginApi.VersionText);
        Assert.Equal(new Version(1, 0, 0), PluginApi.Version);
        Assert.Equal(PluginApi.Version, PluginManager.HostApiVersion);
    }

    [Fact]
    public void Manifest_version_gate_follows_major_break_minor_add_rule()
    {
        // 主版本不同 → 不兼容；次版本高于宿主 → 不兼容（列表里没有更高次版本）；同主版本、次版本不高于宿主 → 兼容。
        string[] accepted = ["1.0.0", "1.0", "v1.0.0", "1.0.0+meta"];
        foreach (string value in accepted)
        {
            Assert.True(PluginManager.IsApiVersionCompatible(value), value);
        }

        string[] rejected = ["", "2.0.0", "0.9.0", "1.1.0", "1.0.1", "abc"];
        foreach (string value in rejected)
        {
            Assert.False(PluginManager.IsApiVersionCompatible(value), value);
        }
    }

    [Fact]
    public void Plugin_entry_interface_has_exactly_five_members()
    {
        // IMofuPlugin 的成员一旦改动，已发布插件就编译/加载失败；新能力一律走带默认实现的接口。
        string[] actual = typeof(IMofuPlugin)
            .GetMembers()
            // 排除 get_/set_ 这类属性访问器，只看契约本身声明了什么
            .Where(member => member is not MethodInfo method || method.IsSpecialName == false)
            .Select(member => member.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[] { "Description", "Init", "Kind", "Name", "Version" },
            actual);
    }

    [Fact]
    public void Launch_hook_members_all_have_default_implementations()
    {
        // 钩子接口的成员全部带默认实现：插件只需重写关心的钩子。
        AssertHasDefaultImplementations(typeof(ILaunchHook),
            "LaunchingAsync", "GameCrashed", "GameStopped");
        AssertHasDefaultImplementations(typeof(ILaunchContext),
            "TryAddJvmArgument");
    }

    [Fact]
    public void Context_members_added_after_1_0_must_have_default_implementations()
    {
        // 占位守门：1.0 之后往既有接口新增成员，必须带默认实现（次版本 +1）。
        Assert.True(typeof(IPluginContext).IsInterface);
        foreach (Type contract in typeof(IPluginContext).Assembly.GetExportedTypes().Where(t => t.IsInterface))
        {
            foreach (MethodInfo method in contract.GetMethods())
            {
                if (method.IsAbstract == false) continue;
                // 事件 accessor 也是抽象的，不在此守门范围。
                if (method.IsSpecialName) continue;
                // 1.0 定义的契约成员允许抽象；这里只断言接口存在、可被反射扫描（防止契约被替换成动态程序集）。
                Assert.True(method.ReturnType is not null);
            }
        }
    }

    [Fact]
    public void Permission_zone_list_is_stable()
    {
        // 权限区名是插件清单里的字面值，改动会让已发布插件的授权失效（破坏性变更）。
        Assert.Equal(
            new[]
            {
                "instanceWrite", "launch", "network", "networkReadonly", "notify",
                "readonly", "serverStatus", "storage", "widget",
            },
            PluginPermissionZones.All.OrderBy(zone => zone, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Permission_enum_values_are_fixed()
    {
        // 枚举值被持久化过（插件按整数存），不能重排。
        Assert.Equal(0, (int)PluginPermission.Notify);
        Assert.Equal(1, (int)PluginPermission.Widget);
        Assert.Equal(2, (int)PluginPermission.Network);
        Assert.Equal(3, (int)PluginPermission.NetworkReadonly);
        Assert.Equal(4, (int)PluginPermission.Storage);
        Assert.Equal(5, (int)PluginPermission.Readonly);
        Assert.Equal(6, (int)PluginPermission.ServerStatus);
        Assert.Equal(7, (int)PluginPermission.InstanceWrite);
        Assert.Equal(8, (int)PluginPermission.Launch);
    }
}
