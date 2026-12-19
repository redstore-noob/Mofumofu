using System;
using System.Linq;
using System.Reflection;
using Mofumofu.ExtensionAPI;
using Mofumofu.ExtensionAPI.UI;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 插件 API 的兼容性守门。
///
/// 契约库是二进制契约：宿主升级后，已经编译好的老插件必须还能加载。
/// 因此往既有接口上加成员时，**必须带默认实现**（接口默认方法），
/// 否则老插件的 IL 里找不到实现，运行时会直接 TypeLoadException。
///
/// 这里把「新增成员必须带默认实现」钉死，防止以后有人随手加一个抽象成员就发版。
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
        // v2 契约只含纯数据 DTO 与声明式 UI 节点：插件进程不需要 Avalonia，也不接触宿主控件。
        string[] references = typeof(IPluginContext).Assembly
            .GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(references, name => name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(references, name => name.StartsWith("MofuCore", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(references, name => name.StartsWith("Mofumofu.Launcher", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Widget_members_added_after_v1_are_all_default_implemented()
    {
        AssertHasDefaultImplementations(typeof(IWidgetAdd),
            "WidgetAddResponsive");
    }

    [Fact]
    public void Config_members_added_after_v1_are_all_default_implemented()
    {
        AssertHasDefaultImplementations(typeof(Mofumofu.ExtensionAPI.Tools.IConfig),
            "ConfigGet");
    }

    [Fact]
    public void Plugin_entry_interface_has_not_grown()
    {
        // IMofuPlugin 的成员一旦改动，已发布插件就编译/加载失败。
        // 新能力一律走 IPluginContext 上的带默认实现成员。
        string[] actual = typeof(IMofuPlugin)
            .GetMembers()
            // 排除 get_/set_ 这类属性访问器，只看契约本身声明了什么
            .Where(member => member is not MethodInfo method || method.IsSpecialName == false)
            .Select(member => member.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[] { "Description", "ExtensionType", "Init", "Name", "Version" },
            actual);
    }

    [Fact]
    public void Permission_zone_list_is_stable()
    {
        // 权限区名是插件清单里的字面值，改动会让已发布插件的授权失效。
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
