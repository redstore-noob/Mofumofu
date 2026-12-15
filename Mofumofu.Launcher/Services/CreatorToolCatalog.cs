using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Mofumofu.Launcher.Models;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 创作中心工具注册表：内置工具与插件注册的工具都走这里。
/// 内置工具只登记元数据，页面由 <c>CreatorView</c> 自己按 id 构建；
/// 插件工具自带页面工厂，CreatorView 直接用它建页——插件因此能把自建页面挂进工具侧栏。
/// </summary>
public static class CreatorToolCatalog
{
    private sealed class Entry
    {
        public required CreatorTool Tool { get; init; }

        /// <summary>插件工具的页面工厂；内置工具为 null。</summary>
        public Func<Control>? Factory { get; init; }
    }

    private static readonly object Sync = new();
    private static readonly List<Entry> Entries = [];

    /// <summary>工具集合变化（插件注册 / 撤销）时触发，CreatorView 据此重建侧栏。</summary>
    public static event Action? Changed;

    public static IReadOnlyList<CreatorTool> Tools
    {
        get
        {
            lock (Sync) return Entries.Select(entry => entry.Tool).ToList();
        }
    }

    /// <summary>注册内置工具（页面由 CreatorView 按 id 构建）。</summary>
    public static IDisposable Register(CreatorTool tool) => RegisterCore(new Entry { Tool = tool });

    /// <summary>注册自带页面工厂的工具（插件入口）。</summary>
    public static IDisposable Register(CreatorTool tool, Func<Control> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return RegisterCore(new Entry { Tool = tool, Factory = factory });
    }

    private static IDisposable RegisterCore(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry.Tool);
        lock (Sync) Entries.Add(entry);
        Changed?.Invoke();
        return new Registration(entry);
    }

    public static CreatorTool? Find(string toolId)
    {
        lock (Sync)
        {
            return Entries.FirstOrDefault(entry =>
                string.Equals(entry.Tool.Id, toolId, StringComparison.Ordinal))?.Tool;
        }
    }

    /// <summary>按 id 取插件工具的页面工厂；内置工具或未注册返回 null。</summary>
    public static Func<Control>? FindFactory(string toolId)
    {
        lock (Sync)
        {
            return Entries.FirstOrDefault(entry =>
                string.Equals(entry.Tool.Id, toolId, StringComparison.Ordinal))?.Factory;
        }
    }

    private sealed class Registration(Entry entry) : IDisposable
    {
        private Entry? _entry = entry;

        public void Dispose()
        {
            if (_entry is null) return;

            lock (Sync) Entries.Remove(_entry);
            _entry = null;
            Changed?.Invoke();
        }
    }

    static CreatorToolCatalog()
    {
        Register(new CreatorTool("resourcepack", "资源包编辑器", "新建/编辑资源包，管理贴图与 pack.mcmeta。", "IconFluentImage", "#3FC6C1"));
        Register(new CreatorTool("command", "命令生成器", "17 种常用命令实时生成：give / summon / effect… 支持选择器、物品组件与 NBT。", "IconFluentCode", "#8B7CF6"));
        Register(new CreatorTool("gradient", "渐变文字", "生成 Minecraft 渐变文字与彩色文本。", "IconFluentFont", "#F2AE49"));
        Register(new CreatorTool("modversion", "模组版本修改", "改写模组 jar 里声明的 Minecraft 版本范围，仅作字符串修改。", "IconFluentBox", "#F2994A"));
        Register(new CreatorTool("modpack", "整合包导出", "把当前实例导出为 Modrinth 整合包。", "IconFluentBox", "#5A9CF8"));
        Register(new CreatorTool("solo", "NekoSolo 制作", "导出整合包载荷 zip，用 Mofumofu 安装器装上即开即玩。", "IconFluentDocument", "#3FC6C1"));
        Register(new CreatorTool("plugin", "插件清单生成", "生成 plugin.yaml 清单与权限声明。", "IconFluentPuzzle", "#A855F7"));
        Register(new CreatorTool("replay", "Replay 管理", "浏览各实例与共享目录下的游戏录像，可复制或删除。", "IconFluentPlay", "#5A9CF8"));
        Register(new CreatorTool("packs", "投影文件管理", "管理本机已有的资源包与光影文件。", "IconFluentPaint", "#3FC6C1"));
        Register(new CreatorTool("seedmap", "种子地图", "Chunkbase 风格：输入种子查看生物群系、结构与史莱姆区块。", "IconFluentGlobe", "#3FC6C1"));
    }
}
