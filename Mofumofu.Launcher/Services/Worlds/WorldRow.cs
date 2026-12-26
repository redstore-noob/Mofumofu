using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using MofuCore.Worlds;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services.Worlds;

/// <summary>
/// 实例页「最近世界」与「存档」列表共用的一行：名称来自 level.dat 的真实 LevelName（去掉 § 格式码），
/// 副标题显示版本与最后游玩时间（LastPlayed），有 icon.png 时带真实图标；
/// 读取失败的存档仍然出现在列表里，以损坏状态与原因提示暴露出来。
/// </summary>
public sealed class WorldRow
{
    public required string FolderName { get; init; }

    /// <summary>展示名：真实 LevelName（已去掉格式码）；损坏或缺少 LevelName 时退回文件夹名。</summary>
    public required string Name { get; init; }

    /// <summary>列表第二行：版本 · 游戏模式 · 难度（含极限）· 最后修改于 … · 游戏运行中 / 存档损坏或无法读取。</summary>
    public string Version { get; init; } = string.Empty;

    /// <summary>玩家当前游戏模式（生存 / 创造 / 冒险 / 旁观）；没有可识别的单人玩家数据时为 null。</summary>
    public WorldGameMode? GameMode { get; init; }

    /// <summary>世界难度；存档缺少难度字段时为 null。</summary>
    public WorldDifficulty? Difficulty { get; init; }

    /// <summary>是否为极限模式。</summary>
    public bool IsHardcore { get; init; }

    /// <summary>格式化后的最后游玩时间（无法读取时为空串）；模板暂未直接绑定，留给调用方 / 测试。</summary>
    public string LastPlayed { get; init; } = string.Empty;

    /// <summary>与概述页模板的 <c>IconGlyph</c> 绑定保持一致。</summary>
    public string IconGlyph { get; init; } = "IconFluentGlobe";

    public string IconKey => IconGlyph;

    /// <summary>存档目录的绝对路径。</summary>
    public string FilePath { get; init; } = string.Empty;

    /// <summary>存档目录里的 icon.png 绝对路径；不存在时为 null。</summary>
    public string? IconPath { get; init; }

    /// <summary>元数据读取失败时的原因；正常存档为 null。</summary>
    public string? Error { get; init; }

    public bool IsBroken { get; init; }

    /// <summary>扫描时 session.lock 是否被占用（游戏运行中）。</summary>
    public bool IsLocked { get; init; }

    public bool IsValid => !IsBroken;

    public string? VersionName { get; init; }

    public string? LevelName { get; init; }

    public DateTimeOffset? LastPlayedAt { get; init; }

    /// <summary>名称上的 ToolTip：正常存档显示目录，损坏存档显示具体原因。</summary>
    public string ToolTipText { get; init; } = string.Empty;
}

/// <summary>把 <see cref="WorldCatalog"/> 的扫描结果转成界面行（真实元数据 + 损坏 / 占用状态）。</summary>
public static class WorldRowFactory
{
    private const string DefaultGlyph = "IconFluentGlobe";

    public static List<WorldRow> Create(IEnumerable<WorldCatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return entries.Select(entry => Create(entry, DateTime.Now)).ToList();
    }

    public static WorldRow Create(WorldCatalogEntry entry, DateTime fallbackNow)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string directory = entry.DirectoryPath;
        bool locked = WorldManagement.IsLocked(directory);
        WorldMetadata? metadata = entry.Metadata;
        if (metadata is null)
        {
            DateTime modified = ReadModified(directory, fallbackNow);
            string modifiedText = modified.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            return new WorldRow
            {
                FolderName = entry.FolderName,
                Name = entry.FolderName,
                Version = $"{L.T("Instances.Worlds.Broken", "存档损坏或无法读取")} · {L.T("Instances.Worlds.Modified", "最后修改于 {0}", modifiedText)}",
                IconGlyph = DefaultGlyph,
                FilePath = directory,
                IconPath = null,
                Error = entry.Error,
                IsBroken = true,
                IsLocked = locked,
                ToolTipText = string.IsNullOrWhiteSpace(entry.Error) ? directory : entry.Error!,
            };
        }

        DateTimeOffset? lastPlayed = metadata.LastPlayed;
        DateTime modifiedLocal = lastPlayed?.LocalDateTime ?? ReadModified(directory, fallbackNow);
        string modifiedLocalText = modifiedLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        List<string> parts = [];
        if (!string.IsNullOrWhiteSpace(metadata.VersionName)) parts.Add(metadata.VersionName!);
        // 模式 / 难度直接列在第二行，不点开详情也能分辨存档；缺字段时跳过而不是显示占位。
        WorldGameMode? gameMode = metadata.Player?.GameMode;
        WorldDifficulty? difficulty = metadata.Difficulty;
        bool hardcore = metadata.Hardcore == true;
        if (gameMode is { } mode) parts.Add(GameModeLabel(mode));
        if (difficulty is { } level) parts.Add(DifficultyLabel(level));
        if (hardcore) parts.Add(L.T("Instances.Worlds.Details.Hardcore", "极限模式"));
        parts.Add(L.T("Instances.Worlds.Modified", "最后修改于 {0}", modifiedLocalText));
        if (locked) parts.Add(L.T("Instances.Worlds.Locked", "游戏运行中"));

        return new WorldRow
        {
            FolderName = entry.FolderName,
            Name = metadata.DisplayName,
            Version = string.Join(" · ", parts),
            LastPlayed = lastPlayed is null
                ? string.Empty
                : lastPlayed.Value.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            IconGlyph = DefaultGlyph,
            FilePath = directory,
            IconPath = metadata.IconPath,
            Error = null,
            IsBroken = false,
            IsLocked = locked,
            VersionName = metadata.VersionName,
            LevelName = metadata.LevelName,
            GameMode = gameMode,
            Difficulty = difficulty,
            IsHardcore = hardcore,
            LastPlayedAt = lastPlayed,
            ToolTipText = directory,
        };
    }

    /// <summary>列表副标题里的玩家游戏模式标签（复用世界详情弹窗的本地化词条）。</summary>
    private static string GameModeLabel(WorldGameMode mode) => mode switch
    {
        WorldGameMode.Survival => L.T("Instances.Worlds.GameMode.Survival", "生存"),
        WorldGameMode.Creative => L.T("Instances.Worlds.GameMode.Creative", "创造"),
        WorldGameMode.Adventure => L.T("Instances.Worlds.GameMode.Adventure", "冒险"),
        WorldGameMode.Spectator => L.T("Instances.Worlds.GameMode.Spectator", "旁观"),
        _ => mode.ToString(),
    };

    /// <summary>列表副标题里的难度标签（复用世界详情弹窗的本地化词条）。</summary>
    private static string DifficultyLabel(WorldDifficulty difficulty) => difficulty switch
    {
        WorldDifficulty.Peaceful => L.T("Instances.Worlds.Difficulty.Peaceful", "和平"),
        WorldDifficulty.Easy => L.T("Instances.Worlds.Difficulty.Easy", "简单"),
        WorldDifficulty.Normal => L.T("Instances.Worlds.Difficulty.Normal", "普通"),
        WorldDifficulty.Hard => L.T("Instances.Worlds.Difficulty.Hard", "困难"),
        _ => difficulty.ToString(),
    };

    /// <summary>没有 LastPlayed 或存档损坏时的兜底时间：level.dat / special_level.dat 的修改时间，其次目录时间。</summary>
    private static DateTime ReadModified(string directory, DateTime fallback)
    {
        try
        {
            string level = Path.Combine(directory, WorldMetadata.LevelDatFileName);
            if (File.Exists(level)) return File.GetLastWriteTime(level);
            string special = Path.Combine(directory, WorldMetadata.SpecialLevelDatFileName);
            if (File.Exists(special)) return File.GetLastWriteTime(special);
            if (Directory.Exists(directory)) return Directory.GetLastWriteTime(directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return fallback;
    }
}
