using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Mofumofu.Launcher.Models;

public sealed record InstanceInfo(
    string Id,
    string Name,
    string Version,
    string Loader,
    string Icon,
    string LastPlayed,
    string Playtime,
    string JavaPath,
    int MemoryMb,
    int ModCount,
    int WorldCount,
    bool Selected = false)
{
    /// <summary>实例名与版本号相同时第二行只显示加载器，避免重复信息占宽。</summary>
    public bool HasDistinctVersion => !string.Equals(Version, Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>上次游玩的完整时间：实例列表里只显示相对时间（<see cref="LastPlayed"/>），完整时间进 ToolTip。</summary>
    public string LastPlayedExact { get; init; } = string.Empty;
}

public sealed record GameVersion(
    string Id,
    string Type,
    string ReleaseDate,
    bool Installed,
    string Icon,
    string TypeKey = "release")
{
    /// <summary>展示名：战斗测试等显示官方友好名（如 Combat Test 2），普通版本直接用版本号。</summary>
    public string? FriendlyName { get; init; }

    public string Title => string.IsNullOrWhiteSpace(FriendlyName) ? Id : FriendlyName;

    public string Subtitle => !string.Equals(Title, Id, StringComparison.Ordinal)
        ? $"{Id} · {ReleaseDate}"
        : ReleaseDate;

    /// <summary>搜索别名（如“愚人节”“战斗更新测试”“Combat Test”），不影响真实安装版本号 Id。</summary>
    public string SearchKeywords { get; init; } = string.Empty;
}

public sealed record ResourceItem(
    string Name,
    string Author,
    string Description,
    string Downloads,
    string Likes,
    string Category,
    string Icon,
    IReadOnlyList<ResourceBadge>? Badges = null)
{
    public string IconKey => Icon;
}

public sealed record ResourceBadge(string Label, string? Icon = null);

public sealed record ServerConsoleLine(string Time, string Level, string Text);

public sealed record WorldInfo(
    string Name, string Version, string LastPlayed, string IconGlyph, string FilePath = "")
{
    public string IconKey => IconGlyph;
}

public sealed record OnlineProvider(
    string Id,
    string Name,
    string Summary,
    string Homepage,
    bool Ready,
    bool NeedsMod,
    string HostNote,
    string JoinNote);

public sealed record CreatorTool(string Id, string Title, string Description, string IconGlyph, string AccentHex)
{
    public string IconKey => IconGlyph;
}

public sealed record LaunchLogLine(string Time, string Text);

public sealed record WidgetInfo(string Id, string Name, string Description, string IconGlyph)
{
    public string IconKey => IconGlyph;
}

public sealed record SettingsEntry(string Key, string Label, string Value, string Hint);
