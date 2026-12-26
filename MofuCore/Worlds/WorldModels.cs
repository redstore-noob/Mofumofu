namespace MofuCore.Worlds;

/// <summary>原版游戏模式数值（对应玩家数据中的 playerGameType）。</summary>
public enum WorldGameMode
{
    Survival = 0,
    Creative = 1,
    Adventure = 2,
    Spectator = 3,
}

/// <summary>原版难度数值（对应 Data.Difficulty 的 0–3）。</summary>
public enum WorldDifficulty
{
    Peaceful = 0,
    Easy = 1,
    Normal = 2,
    Hard = 3,
}

/// <summary>玩家数据来源；决定编辑后写回哪个文件。</summary>
public enum WorldPlayerSource
{
    /// <summary>未找到玩家数据（例如多人世界、或尚未生成玩家档案）。</summary>
    None = 0,

    /// <summary>旧版单人存档：玩家 Compound 直接内嵌在 level.dat 的 Data.Player 中。</summary>
    LevelDataPlayer = 1,

    /// <summary>1.21.9+ 布局：level.dat 的 Data.singleplayer_uuid 指向 players/data/&lt;uuid&gt;.dat。</summary>
    PlayersData = 2,

    /// <summary>经典单人存档：playerdata/ 下只有一个 &lt;uuid&gt;.dat，用作回退识别。</summary>
    PlayerDataDirectory = 3,
}

/// <summary>存档元数据不可用（目录不存在、缺少 level.dat / Data 等）。</summary>
public sealed class WorldMetadataException : Exception
{
    public WorldMetadataException(string message)
        : base(message)
    {
    }

    public WorldMetadataException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>存档正被游戏或其他进程锁定（session.lock），拒绝写入。</summary>
public sealed class WorldLockedException : IOException
{
    public WorldLockedException(string message)
        : base(message)
    {
    }
}

/// <summary>当前存档的 level.dat 没有该字段对应的标签，或标签类型不符合预期，无法编辑。</summary>
public sealed class WorldEditException : InvalidOperationException
{
    public WorldEditException(string message)
        : base(message)
    {
    }
}

/// <summary>世界出生点坐标。<see cref="Dimension"/> 为规范化的维度 id（如 minecraft:the_nether）。</summary>
public sealed record WorldSpawn(string Dimension, int X, int Y, int Z);

/// <summary>存档记录的游戏版本（Data.Version）。</summary>
public sealed record WorldVersionInfo(string Name, int? Id);

/// <summary>单人存档里玩家档案的只读摘要（来源可能是 level.dat 内嵌的 Player，也可能是独立的玩家 .dat）。</summary>
public sealed class WorldPlayerInfo
{
    public WorldPlayerSource Source { get; init; }

    /// <summary>规范化维度 id；旧版玩家数据用数字维度（0/-1/1）表示，这里会换算成对应 id。</summary>
    public string? Dimension { get; init; }

    public double? X { get; init; }

    public double? Y { get; init; }

    public double? Z { get; init; }

    /// <summary>玩家当前游戏模式（playerGameType）。</summary>
    public WorldGameMode? GameMode { get; init; }

    // 旧版（25w07a 之前）重生点：SpawnX/Y/Z + SpawnDimension。
    public int? RespawnX { get; init; }

    public int? RespawnY { get; init; }

    public int? RespawnZ { get; init; }

    public string? RespawnDimension { get; init; }

    // 新版（25w07a 之后）重生点：respawn { dimension, pos }。
    public int? RespawnBlockX { get; init; }

    public int? RespawnBlockY { get; init; }

    public int? RespawnBlockZ { get; init; }

    public string? RespawnBlockDimension { get; init; }

    // 上次死亡位置（22w14a+）：LastDeathLocation { dimension, pos }。
    public int? LastDeathX { get; init; }

    public int? LastDeathY { get; init; }

    public int? LastDeathZ { get; init; }

    public string? LastDeathDimension { get; init; }

    public double? Health { get; init; }

    public int? FoodLevel { get; init; }

    public float? FoodSaturationLevel { get; init; }

    public int? XpLevel { get; init; }

    public bool HasPosition => X.HasValue && Y.HasValue && Z.HasValue;

    /// <summary>是否存在任一种格式的重生点坐标。</summary>
    public bool HasRespawn => (RespawnBlockX.HasValue && RespawnBlockY.HasValue && RespawnBlockZ.HasValue)
        || (RespawnX.HasValue && RespawnY.HasValue && RespawnZ.HasValue);

    public bool HasLastDeath => LastDeathX.HasValue && LastDeathY.HasValue && LastDeathZ.HasValue;
}

/// <summary>保存世界元数据时的选项。</summary>
public sealed class WorldSaveOptions
{
    public static WorldSaveOptions Default { get; } = new();

    /// <summary>覆盖前把原文件复制为 &lt;文件名&gt;_old（原版对 level.dat 的备份约定）。默认开启。</summary>
    public bool CreateBackup { get; init; } = true;

    /// <summary>跳过 session.lock 占用检测（仅用于明确知道游戏未运行、锁文件残留的场景）。默认关闭。</summary>
    public bool IgnoreLock { get; init; }
}

/// <summary>一次保存实际写入与备份的文件列表。</summary>
public sealed class WorldSaveResult
{
    public static WorldSaveResult Empty { get; } = new();

    /// <summary>本次写入的文件绝对路径（只包含脏文件）。</summary>
    public IReadOnlyList<string> WrittenFiles { get; init; } = [];

    /// <summary>写入前生成的 *_old 备份文件绝对路径。</summary>
    public IReadOnlyList<string> BackupFiles { get; init; } = [];

    public bool Changed => WrittenFiles.Count > 0;
}

/// <summary>存档目录扫描结果；损坏的存档会带着 <see cref="Error"/> 出现而不是让整次扫描失败。</summary>
public sealed class WorldCatalogEntry
{
    public required string FolderName { get; init; }

    public required string DirectoryPath { get; init; }

    public WorldMetadata? Metadata { get; init; }

    public string? Error { get; init; }

    public bool IsValid => Metadata is not null;
}
