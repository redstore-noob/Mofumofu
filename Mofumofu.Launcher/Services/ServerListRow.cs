using System;
using System.IO;
using Avalonia.Media.Imaging;
using MofuCore.ServerList;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 已保存服务器列表的一行（界面绑定模型）。<see cref="Icon"/> 由条目里的 Base64 PNG 解码而来；
/// 坏 Base64 或非 PNG 字节只会让这一行退回默认图标（<see cref="HasIcon"/> 为 false），不会影响列表其它内容。
/// </summary>
public sealed class ServerListRow : IDisposable
{
    public ServerListRow(
        ServerListEntry entry,
        string fallbackName,
        string fallbackAddress,
        string packPolicyBadge,
        string hiddenBadge,
        bool canEdit)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Index = entry.Index;
        Name = string.IsNullOrWhiteSpace(entry.Name) ? fallbackName : entry.Name;
        Address = string.IsNullOrWhiteSpace(entry.Address) ? fallbackAddress : entry.Address;
        PackPolicyBadge = packPolicyBadge ?? string.Empty;
        HiddenBadge = hiddenBadge ?? string.Empty;
        CanEdit = canEdit;
        Icon = TryDecode(entry.IconPng);
    }

    public int Index { get; }

    public string Name { get; }

    public string Address { get; }

    public string PackPolicyBadge { get; }

    public string HiddenBadge { get; }

    public bool ShowPackPolicyBadge => PackPolicyBadge.Length > 0;

    public bool ShowHiddenBadge => HiddenBadge.Length > 0;

    /// <summary>列表处于可编辑状态（没有未解决的加载/写入错误）时才允许显示行内删除按钮。</summary>
    public bool CanEdit { get; }

    public Bitmap? Icon { get; }

    public bool HasIcon => Icon is not null;

    /// <summary>没有可用图标时显示默认服务器图标（XAML 里直接绑定，避免依赖取反转换器）。</summary>
    public bool ShowDefaultIcon => Icon is null;

    public void Dispose() => Icon?.Dispose();

    private static Bitmap? TryDecode(byte[]? png)
    {
        if (png is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(png, writable: false);
            return new Bitmap(stream);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
