using System;
using System.Collections.Generic;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace NekoUI.Services;

/// <summary>
/// Avalonia 12 的隐式 ControlTheme 只在挂载 / 主题变体变化时求值：只往 Application.Styles 里
/// 增删样式，已经在屏幕上的控件不会重新查找主题（表现为切了 OreUI 后旧控件仍是旧外观）。
/// 这里封装内部方法 <c>StyledElement.ReevaluateImplicitTheme</c>，让现有控件同步换皮；
/// Avalonia 升级后方法改名则安静跳过，页面重建仍可兜底。
/// </summary>
public static class ImplicitThemeRefresh
{
    private static readonly MethodInfo? ReevaluateImplicitThemeMethod = typeof(StyledElement).GetMethod(
        "ReevaluateImplicitTheme", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly Action<StyledElement>? Reevaluate = CreateDelegate();

    /// <summary>当前 Avalonia 版本是否还能调用隐式主题重求值。</summary>
    public static bool IsAvailable => Reevaluate is not null;

    /// <summary>让单个控件重新解析隐式 ControlTheme；显式设置了 Theme 的控件会自行跳过。</summary>
    public static void Refresh(StyledElement element)
    {
        if (Reevaluate is null) return;
        try
        {
            Reevaluate(element);
        }
        catch
        {
            // 单个控件重新求值失败不能影响整次主题切换。
        }
    }

    /// <summary>
    /// 对一棵视觉树（可选包含根）做一次隐式主题重求值。先拍快照再从叶子往根处理：
    /// 父级（窗口外壳、NekoSideView 等）换主题时模板可能立刻重建，把内容呈现器里的子控件
    /// 从逻辑树上摘下来；若先给父级求值，轮到子控件时它已脱离应用样式树，隐式主题只能回落
    /// 到基类兜底模板（例如 ToggleSwitch 拿到只剩 PART_ContentPresenter 的 ContentControl 模板，
    /// 量测时找不到 PART_MovingKnobs 直接崩溃）。先让子控件在树还完整时解析好新主题，再让
    /// 父级重建模板就不会丢主题。
    /// </summary>
    public static void RefreshTree(Visual root, bool includeRoot = true, bool requireTopLevel = true)
    {
        if (Reevaluate is null) return;
        try
        {
            var elements = new List<StyledElement>();
            if (includeRoot && root is StyledElement rootElement) elements.Add(rootElement);
            foreach (Visual visual in root.GetVisualDescendants())
            {
                if (visual is StyledElement element) elements.Add(element);
            }

            for (int i = elements.Count - 1; i >= 0; i--)
            {
                StyledElement element = elements[i];
                if (requireTopLevel && (element is not Visual visualElement || TopLevel.GetTopLevel(visualElement) is null))
                {
                    continue;
                }

                Refresh(element);
            }
        }
        catch
        {
            // 遍历期间视觉树变化时跳过；新挂载的控件自己会解析新主题。
        }
    }

    private static Action<StyledElement>? CreateDelegate()
    {
        if (ReevaluateImplicitThemeMethod is null) return null;

        try
        {
            return ReevaluateImplicitThemeMethod.CreateDelegate<Action<StyledElement>>();
        }
        catch
        {
            return element =>
            {
                try
                {
                    ReevaluateImplicitThemeMethod.Invoke(element, null);
                }
                catch
                {
                    // 单个控件重新求值失败不能影响整次主题切换。
                }
            };
        }
    }
}
