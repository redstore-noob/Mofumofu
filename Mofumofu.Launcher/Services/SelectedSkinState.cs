using System;
using Avalonia.Threading;
using Mofumofu.Launcher.Models;

namespace Mofumofu.Launcher.Services;

/// <summary>账户页最近一次成功呈现的外观，包含仅存在于当前页面会话里的模型 / 离线皮肤选择。</summary>
internal sealed record SkinAppearanceSnapshot(string AccountName, SkinTexture Texture, bool? ModelOverride);

/// <summary>
/// 账户页与主页 3D 皮肤小组件之间的轻量外观同步点。
/// 账户页完成解析或切换模型后发布快照；首页优先消费它，没有快照时再走同一条皮肤解析链路。
/// </summary>
internal static class SelectedSkinState
{
    private static readonly object Sync = new();
    private static SkinAppearanceSnapshot? _current;

    public static SkinAppearanceSnapshot? Current
    {
        get
        {
            lock (Sync) return _current;
        }
    }

    public static event Action? Changed;

    public static void Publish(string accountName, SkinTexture? texture, bool? modelOverride)
    {
        if (string.IsNullOrWhiteSpace(accountName) || texture is null)
        {
            Clear();
            return;
        }

        lock (Sync)
        {
            _current = new SkinAppearanceSnapshot(accountName, texture, modelOverride);
        }

        RaiseChanged();
    }

    public static void Clear()
    {
        lock (Sync)
        {
            _current = null;
        }

        RaiseChanged();
    }

    private static void RaiseChanged()
    {
        var handler = Changed;
        if (handler is null) return;
        if (Dispatcher.UIThread.CheckAccess()) handler();
        else Dispatcher.UIThread.Post(handler);
    }
}
