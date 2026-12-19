namespace Mofumofu.ExtensionAPI;

/// <summary>
/// 插件 API 的版本常量与版本规则。
/// </summary>
/// <remarks>
/// 版本规则（写进契约，作者与宿主都遵守）：
/// <list type="bullet">
/// <item><b>破坏性变更</b>（删除或重命名成员、修改既有签名 / 枚举值 / 行为语义）：<b>主版本号 +1</b>，清单需要写新的主版本。</item>
/// <item><b>新增 API</b>（新增接口成员、新类型、新枚举值）：<b>次版本号 +1</b>；新增的接口成员必须带默认实现，已编译的老插件不能因此加载失败。</item>
/// <item>文档修正、缺陷修复、不改变契约的改动：修订号 +1（或不单独发版）。</item>
/// </list>
/// 宿主只会加载主版本一致的插件（清单 <c>apiVersion</c> 的主版本必须等于 <see cref="Major"/>，
/// 次版本不能高于 <see cref="Minor"/>）。
/// </remarks>
public static class PluginApi
{
    /// <summary>当前 API 主版本：破坏性变更时 +1。</summary>
    public const int Major = 1;

    /// <summary>当前 API 次版本：新增 API 时 +1。</summary>
    public const int Minor = 0;

    /// <summary>当前 API 修订号：不改变契约的修正。</summary>
    public const int Patch = 0;

    /// <summary>当前 API 版本（清单 <c>apiVersion</c> 写这个值）。</summary>
    public static readonly Version Version = new(Major, Minor, Patch);

    /// <summary>形如 <c>1.0.0</c> 的版本文本。</summary>
    public static string VersionText => Major + "." + Minor + "." + Patch;
}

/// <summary>插件分类，决定启动器中显示的类型标签。</summary>
/// <remarks>序号显式固定，禁止依赖隐式序号；新增成员只能追加在末尾（次版本 +1）。</remarks>
public enum PluginType
{
    Tool = 0,
    Theme = 1,
    General = 2,
    Optimize = 3,
    Patch = 4,
    Function = 5,
}

/// <summary>插件入口。这里的内容会原样展示给玩家。</summary>
/// <remarks>
/// 5 个成员都必须实现。新增成员会让已发布插件编译 / 加载失败，因此未来扩展只能通过带默认实现的新接口，
/// 或在 <see cref="IPluginContext"/> 上增加带默认实现的属性（次版本 +1）。
/// </remarks>
public interface IMofuPlugin
{
    /// <summary>显示名，玩家可见。</summary>
    string Name { get; }

    /// <summary>插件版本。</summary>
    Version Version { get; }

    /// <summary>分类标签（不叫 Type 是为了不和 System.Type 撞名）。</summary>
    PluginType Kind { get; }

    /// <summary>一句话简介。</summary>
    string Description { get; }

    /// <summary>宿主加载插件时调用一次；返回 false 表示拒绝加载，抛异常则在插件页显示"异常"。</summary>
    bool Init(IPluginContext context);
}
