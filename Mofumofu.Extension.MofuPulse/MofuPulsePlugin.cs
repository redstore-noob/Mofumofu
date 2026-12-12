using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Mofumofu.ExtensionAPI;
using Mofumofu.ExtensionAPI.Data;
using Mofumofu.ExtensionAPI.Sandbox;
using Mofumofu.ExtensionAPI.UI;

namespace Mofumofu.Extension.MofuPulse;

/// <summary>
/// 官方示例插件：Mofu 面板。
///
/// 演示三件事：
/// <list type="bullet">
/// <item>沙箱：自己的数据目录 + 自己的密钥保险箱（读不到启动器的全局凭据）。</item>
/// <item>宿主概览：只有聚合数字，没有账号名 / 令牌 / 文件路径。</item>
/// <item>响应式小组件：尺寸变了按断点重建，而不是拉伸。</item>
/// </list>
/// </summary>
public sealed class MofuPulsePlugin : IMofuPlugin
{
    /// <summary>
    /// MD3 形状阶梯。插件侧引用不到 NekoUI（NekoUI 不进插件的加载上下文），
    /// 这里按 MD3 规范写死数值：extra small 4 / small 8 / medium 12 / large 16 / full 9999。
    /// </summary>
    private const double ExtraSmall = 4;
    private const double Small = 8;
    private const double Medium = 12;
    private const double Full = 9999;

    private IPluginContext _context = null!;
    private IDisposable? _widgetRegistration;

    public string Name => "Mofu 面板示例";

    public Version Version => new(1, 0, 0);

    public PluginTypeEnum ExtensionType => PluginTypeEnum.General;

    public string Description => "展示启动器概览的响应式桌面小组件，同时演示插件沙箱的用法。";

    public bool Init(IPluginContext context)
    {
        _context = context;

        // 沙箱数据目录：插件自己的地盘，和别的插件、启动器配置都隔开。
        try
        {
            context.Log("沙箱目录：" + context.Sandbox.DataDirectory);
        }
        catch (Exception error)
        {
            context.Log("读取沙箱目录失败：" + error.Message);
        }

        // 宿主概览：只有聚合数字。
        try
        {
            IHostInfo host = context.Host;
            context.Log($"宿主版本 {host.LauncherVersion}，实例 {host.InstanceCount} 个，账号 {host.AccountCount} 个。");
        }
        catch (Exception error)
        {
            context.Log("读取宿主概览失败：" + error.Message);
        }

        // 响应式小组件：窄 / 中 / 宽三档布局。
        _widgetRegistration = context.Widget.WidgetAddResponsive("panel", BuildWidget);

        // 记住玩家自己的问候语 —— 写在插件自己的沙箱配置里，已有值不覆盖。
        try
        {
            if (string.IsNullOrEmpty(context.Config.ConfigGet("greeting")))
            {
                context.Config.ConfigAdd("greeting", "小肥鱼来报到喵~");
            }
        }
        catch (Exception error)
        {
            context.Log("写入沙箱配置失败：" + error.Message);
        }

        return true;
    }

    /// <summary>断点工厂：宿主每次重建都会调一次，必须是纯函数。</summary>
    private Control BuildWidget(WidgetLayoutContext layout)
    {
        var panel = new StackPanel { Spacing = 6 };

        IHostInfo? host = null;
        try
        {
            host = _context.Host;
        }
        catch
        {
            // 宿主没接线就退化成占位内容。
        }

        panel.Children.Add(Headline(layout));

        if (host is null)
        {
            panel.Children.Add(Muted("宿主概览不可用"));
            return panel;
        }

        switch (layout.Breakpoint)
        {
            case WidgetBreakpoint.Small:
                panel.Children.Add(BigValue(host.InstanceCount.ToString(CultureInfo.InvariantCulture)));
                panel.Children.Add(Muted("实例"));
                break;

            case WidgetBreakpoint.Large:
                panel.Children.Add(StatRow(host.InstanceCount, "实例"));
                panel.Children.Add(StatRow(host.AccountCount, "账号"));
                panel.Children.Add(Muted("版本 " + host.LauncherVersion));
                panel.Children.Add(Greeting());
                break;

            default:
                panel.Children.Add(StatRow(host.InstanceCount, "实例"));
                panel.Children.Add(StatRow(host.AccountCount, "账号"));
                break;
        }

        return panel;
    }

    private Control Headline(WidgetLayoutContext layout)
    {
        string text = layout.Breakpoint == WidgetBreakpoint.Small ? "Mofu" : "Mofu 面板";
        return new TextBlock
        {
            Text = text,
            FontSize = layout.Breakpoint == WidgetBreakpoint.Small ? 13 : 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
        };
    }

    private Control BigValue(string value) => new TextBlock
    {
        Text = value,
        FontSize = 30,
        FontWeight = FontWeight.Bold,
        Foreground = Brushes.White,
    };

    private Control StatRow(int value, string label)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new TextBlock
        {
            Text = value.ToString(CultureInfo.InvariantCulture),
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
        });
        row.Children.Add(Muted(label));
        return row;
    }

    private Control Greeting()
    {
        string greeting = "小肥鱼来报到喵~";
        try
        {
            // 插件自己的配置：别的插件读不到，宿主也只会看到脱敏后的插件目录。
            string stored = _context.Config.ConfigGet("greeting");
            if (!string.IsNullOrEmpty(stored)) greeting = stored;
        }
        catch
        {
            // 读不到就用默认问候语。
        }

        return new Border
        {
            CornerRadius = new CornerRadius(Small),
            Background = new SolidColorBrush(Color.FromArgb(0x22, 255, 255, 255)),
            Padding = new Thickness(8, 6),
            Child = new TextBlock
            {
                Text = greeting,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.White,
            },
        };
    }

    private static TextBlock Muted(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 255, 255, 255)),
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
}
