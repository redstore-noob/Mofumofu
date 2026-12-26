using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using NekoUI.Services;
using OreUI.Motion;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 在无头 UI 线程上预热带静态 Avalonia 对象缓存的类型。
///
/// 根因（Avalonia 12）：<c>AvaloniaObject.Dispatcher { get; } = Dispatcher.CurrentDispatcher;</c>，
/// 每个 AvaloniaObject 在构造时把归属线程固定为当时的 <c>Dispatcher.CurrentDispatcher</c>，
/// 之后在别的线程访问（例如 UI 线程渲染时序列化 Geometry）就会抛
/// InvalidOperationException: The calling thread cannot access this object because a different thread owns it.
/// 本项目有不少类型用 <c>static readonly</c> 字段缓存 Geometry / Brush / Pen（见下方列表），
/// 其中 <see cref="IconParkGlyphs"/> 会被插件宿主在后台线程处理 icon.has / icon.kinds 时首次访问：
/// 静态构造落在哪条线程，几何对象就归哪条线程，随后无头 UI 线程渲染图标时整窗渲染失败。
/// 测试进程里所有逻辑测试和 UI 测试共享同一个 AppDomain，因此必须在任何测试开始之前，
/// 在唯一的无头 UI 线程上把这些类型的静态构造跑完（由 <see cref="HeadlessTestFramework"/> 触发）。
/// 这不是给产品缺陷打补丁的替代品：产品侧应改为按 UI 线程惰性创建/缓存（见交付报告）。
/// </summary>
internal static class ThreadAffineStatics
{
    private static readonly Type[] Types =
    [
        // NekoUI：IconParkGlyphs 的 302 个 Geometry、CaptionIcon 的 4 个 Geometry 都在静态字段里构造。
        typeof(IconParkGlyphs),
        typeof(CaptionIcon),
        typeof(IconParkIcon),
        typeof(NekoSideView),
        typeof(NekoColorPicker),
        typeof(NekoPush),
        typeof(NekoSwing),
        typeof(OreMotion),

        // Mofumofu.Launcher：静态缓存的 Brush / Pen / TransformOperations / FontFamily。
        typeof(MofuDialogHost),
        typeof(NukeHoldButton),
        typeof(NukeOverlay),
        typeof(SnowGlobeIcon),
        typeof(StarMapView),
        typeof(AccountRow),
        typeof(FrameProbe),
        typeof(UiAnimations),
        typeof(ThemeTokens),
        typeof(GlassEffects),
        typeof(CrashDialogContent),
        typeof(WallpaperPicker),
    ];

    private static bool _warmed;

    /// <summary>被预热的类型清单；回归测试 <see cref="ThreadAffineStaticsTests"/> 用它检查静态字段归属线程。</summary>
    internal static IReadOnlyList<Type> WarmedTypes => Types;

    internal static void WarmUp()
    {
        if (_warmed) return;
        _warmed = true;

        foreach (Type type in Types)
        {
            RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        }
    }
}
