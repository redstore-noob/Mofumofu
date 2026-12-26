using System;
using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Threading;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 回归守卫：静态缓存的 AvaloniaObject 必须归属无头 UI 线程。
///
/// Avalonia 12 的 AvaloniaObject 在构造时捕获 Dispatcher.CurrentDispatcher，归属线程由「第一次访问静态字段的线程」决定。
/// 逻辑测试与插件会话会在 xUnit 线程 / 线程池线程上访问这些静态缓存；若没有 HeadlessTestFramework 在测试开始前
/// 于 UI 线程上预热（ThreadAffineStatics），它们就会归到别的线程，之后 UI 线程渲染整窗抛
/// InvalidOperationException: The calling thread cannot access this object because a different thread owns it.
/// 本类刻意不包 HeadlessUi.Run：只有用例跑在非 UI 线程上，归属断言才有意义。
/// </summary>
public class ThreadAffineStaticsTests
{
    private static void AssertUiOwned(AvaloniaObject value, string label)
    {
        Assert.True(
            ReferenceEquals(value.Dispatcher, Dispatcher.UIThread),
            label + " 的 Dispatcher 不是无头 UI 线程：静态 Avalonia 对象在 UI 线程之外被首次初始化了，" +
            "UI 线程之后渲染它会抛 The calling thread cannot access this object because a different thread owns it.");
    }

    private static void AssertValueUiOwned(object? value, string label)
    {
        if (value is null || value is string) return;
        if (value is AvaloniaObject avaloniaObject)
        {
            AssertUiOwned(avaloniaObject, label);
            return;
        }
        if (value is IEnumerable enumerable)
        {
            int index = 0;
            foreach (object? item in enumerable)
            {
                if (item is AvaloniaObject itemObject) AssertUiOwned(itemObject, label + "[" + index + "]");
                index++;
            }
        }
    }

    [Fact]
    public void IconParkGeometriesAreOwnedByHeadlessUiThread()
    {
        // 本用例跑在 xUnit 线程上：若预热没在测试前完成，访问 ByKey 本身就会在 xUnit 线程触发静态构造，
        // 这里的归属断言随即失败；插件测试随后读到的是同一批被污染的 Geometry。
        Assert.False(Dispatcher.UIThread.CheckAccess(), "用例应运行在非 UI 线程上");
        Assert.NotEmpty(IconParkGlyphs.ByKey);
        foreach (var (key, shapes) in IconParkGlyphs.ByKey)
        {
            Assert.NotEmpty(shapes);
            foreach (var shape in shapes)
            {
                AssertUiOwned(shape.Geometry, "IconParkGlyphs[" + key + "].Geometry");
            }
        }
    }

    [Fact]
    public void StaticAvaloniaCachesAreOwnedByHeadlessUiThread()
    {
        foreach (Type type in ThreadAffineStatics.WarmedTypes)
        {
            foreach (FieldInfo field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                AssertValueUiOwned(field.GetValue(null), type.Name + "." + field.Name);
            }
        }
    }
}
