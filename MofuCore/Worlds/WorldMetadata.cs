using MofuCore.Nbt;
using MofuCore.Tools;

namespace MofuCore.Worlds;

/// <summary>存档里出现的维度 id 规范化（对齐 HMCL <c>WorldInfoPage.Dimension.of</c>）。</summary>
public static class WorldDimensions
{
    public const string Overworld = "minecraft:overworld";
    public const string Nether = "minecraft:the_nether";
    public const string End = "minecraft:the_end";

    /// <summary>
    /// 接受 StringTag（"overworld" / "minecraft:overworld" 等）或旧版 IntTag（0 / -1 / 1）；
    /// 未知值原样返回（自定义维度），空值或无法识别返回 null。
    /// </summary>
    public static string? Normalize(NbtTag? tag)
    {
        switch (tag)
        {
            case NbtInt number:
                return number.Value switch
                {
                    0 => Overworld,
                    -1 => Nether,
                    1 => End,
                    _ => null,
                };
            case NbtString text:
                return Normalize(text.Value);
            default:
                return null;
        }
    }

    public static string? Normalize(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        return id switch
        {
            "overworld" or "minecraft:overworld" => Overworld,
            "the_nether" or "nether" or "minecraft:the_nether" => Nether,
            "the_end" or "end" or "minecraft:the_end" => End,
            _ => id,
        };
    }
}

/// <summary>
/// 读取、编辑并安全写回一个 Minecraft Java 版存档的元数据。
/// <para>
/// 读取来源（对齐 HMCL <c>World</c> / <c>WorldInfoPage</c>）：
/// <list type="bullet">
/// <item><c>level.dat</c>（20w14infinite 快照回退到 <c>special_level.dat</c>）——gzip NBT，字段都在 <c>Data</c> 下；</item>
/// <item><c>Data.WorldGenSettings</c>，或 1.21.9+ 的 <c>data/minecraft/world_gen_settings.dat</c>（根下 <c>data</c>）——提供种子与生成开关；</item>
/// <item>玩家档案：旧版 <c>Data.Player</c>；1.21.9+ <c>Data.singleplayer_uuid</c> → <c>players/data/&lt;uuid&gt;.dat</c>；
/// 经典布局回退到 <c>playerdata/&lt;uuid&gt;.dat</c>（目录下只有一个玩家档案时）。</item>
/// </list>
/// </para>
/// <para>
/// 编辑只在内存里改标签，调用 <see cref="Save"/> 才落盘：只写真正被改过的文件，先完整序列化再原子替换；
/// 覆盖前默认把原文件备份成 <c>&lt;文件名&gt;_old</c>；未触碰的字段（含未知标签）原样保留。
/// 写之前检测 <c>session.lock</c>（见 <see cref="WorldLock"/>），被其他进程锁定时抛 <see cref="WorldLockedException"/>。
/// </para>
/// </summary>
public sealed class WorldMetadata
{
    public const string LevelDatFileName = "level.dat";
    public const string SpecialLevelDatFileName = "special_level.dat";
    private const string BackupSuffix = "_old";
    private const string PlayerDataFolderName = "playerdata";

    private readonly string _levelDataPath;
    private readonly NbtFile _levelFile;
    private readonly NbtCompound _data;

    private NbtFile? _worldGenFile;
    private NbtCompound? _worldGenSettings;
    private string? _worldGenSettingsPath;

    private NbtFile? _playerFile;
    private NbtCompound? _player;
    private string? _playerFilePath;
    private WorldPlayerSource _playerSource;

    private bool _levelDirty;
    private bool _worldGenDirty;
    private bool _playerDirty;

    private WorldMetadata(string directoryPath, string levelDataPath, NbtFile levelFile)
    {
        DirectoryPath = directoryPath;
        FolderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(directoryPath));
        _levelDataPath = levelDataPath;
        _levelFile = levelFile;
        _data = levelFile.Root.GetCompound("Data")!;
        LoadWorldGenSettings();
        LoadPlayerData();
    }

    /// <summary>规范化后的存档目录绝对路径。</summary>
    public string DirectoryPath { get; }

    /// <summary>存档目录名（saves 下的文件夹名）。</summary>
    public string FolderName { get; }

    /// <summary>实际读取的 level 数据文件路径（通常是 level.dat，快照世界可能是 special_level.dat）。</summary>
    public string LevelDataPath => _levelDataPath;

    /// <summary>直接暴露底层 level.dat 的根标签（供高级调用方读取本类未覆盖的字段）。</summary>
    public NbtCompound LevelRoot => _levelFile.Root;

    /// <summary>level.dat 的 Data 标签。</summary>
    public NbtCompound LevelData => _data;

    // ---------------------------------------------------------------- 加载

    /// <summary>读取存档元数据。目录不存在、缺少 level.dat/Data 时抛 <see cref="WorldMetadataException"/>。</summary>
    public static WorldMetadata Load(string worldDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worldDirectory);
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worldDirectory));
        if (!Directory.Exists(fullPath))
        {
            throw new WorldMetadataException("存档目录不存在：" + fullPath);
        }

        string levelPath = Path.Combine(fullPath, LevelDatFileName);
        if (!File.Exists(levelPath))
        {
            string specialPath = Path.Combine(fullPath, SpecialLevelDatFileName);
            if (File.Exists(specialPath))
            {
                levelPath = specialPath;
            }
            else
            {
                throw new WorldMetadataException("不是有效的存档目录（缺少 level.dat / special_level.dat）：" + fullPath);
            }
        }

        NbtFile levelFile;
        try
        {
            levelFile = NbtCodec.ReadFile(levelPath);
        }
        catch (NbtFormatException e)
        {
            throw new WorldMetadataException("无法解析 " + Path.GetFileName(levelPath) + "：" + e.Message, e);
        }

        if (levelFile.Root.GetCompound("Data") is null)
        {
            throw new WorldMetadataException(Path.GetFileName(levelPath) + " 缺少 Data 标签：" + fullPath);
        }

        return new WorldMetadata(fullPath, levelPath, levelFile);
    }

    /// <summary>不抛异常的加载：适合列表扫描，单个损坏存档不影响其它存档。</summary>
    public static bool TryLoad(string worldDirectory, out WorldMetadata? metadata, out string? error)
    {
        try
        {
            metadata = Load(worldDirectory);
            error = null;
            return true;
        }
        catch (Exception e) when (e is WorldMetadataException or IOException or UnauthorizedAccessException)
        {
            metadata = null;
            error = e.Message;
            return false;
        }
    }

    private void LoadWorldGenSettings()
    {
        _worldGenSettings = null;
        _worldGenSettingsPath = null;
        _worldGenFile = null;

        if (_data.GetCompound("WorldGenSettings") is { } inline)
        {
            _worldGenSettings = inline;
            return;
        }

        string externalPath = Path.Combine(DirectoryPath, "data", "minecraft", "world_gen_settings.dat");
        if (!File.Exists(externalPath))
        {
            return;
        }

        try
        {
            NbtFile file = NbtCodec.ReadFile(externalPath);
            if (file.Root.GetCompound("data") is { } settings)
            {
                _worldGenFile = file;
                _worldGenSettings = settings;
                _worldGenSettingsPath = externalPath;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 外部世界生成设置损坏时不影响 level.dat 的读取，只是种子/生成开关不可用。
        }
    }

    private void LoadPlayerData()
    {
        _playerFile = null;
        _player = null;
        _playerFilePath = null;
        _playerSource = WorldPlayerSource.None;

        if (_data.GetCompound("Player") is { } legacy)
        {
            _player = legacy;
            _playerSource = WorldPlayerSource.LevelDataPlayer;
            return;
        }

        if (_data.GetIntArray("singleplayer_uuid") is { Length: 4 } uuid)
        {
            string uuidText = FormatUuid(uuid);
            string candidate = Path.Combine(DirectoryPath, "players", "data", uuidText + ".dat");
            if (TryLoadPlayerFile(candidate, WorldPlayerSource.PlayersData))
            {
                return;
            }
        }

        // 1.13–1.21 的单人存档：level.dat 不保存玩家 UUID，playerdata 目录里通常只有一个档案。
        // 多人世界往往有多个档案，此时不猜测，只有唯一档案时才作为玩家信息来源。
        string playerDataDirectory = Path.Combine(DirectoryPath, PlayerDataFolderName);
        if (!Directory.Exists(playerDataDirectory))
        {
            return;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(playerDataDirectory, "*.dat");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (files.Length == 1)
        {
            TryLoadPlayerFile(files[0], WorldPlayerSource.PlayerDataDirectory);
        }
    }

    private bool TryLoadPlayerFile(string path, WorldPlayerSource source)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            NbtFile file = NbtCodec.ReadFile(path);
            NbtCompound player = file.Root.GetCompound("Data") ?? file.Root;
            _playerFile = file;
            _player = player;
            _playerFilePath = path;
            _playerSource = source;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string FormatUuid(int[] uuid)
    {
        byte[] bytes = new byte[16];
        for (int i = 0; i < 4; i++)
        {
            int value = uuid[i];
            bytes[i * 4] = (byte)(value >> 24);
            bytes[i * 4 + 1] = (byte)(value >> 16);
            bytes[i * 4 + 2] = (byte)(value >> 8);
            bytes[i * 4 + 3] = (byte)value;
        }

        return new Guid(bytes, bigEndian: true).ToString("D");
    }

    // ---------------------------------------------------------------- 只读元数据

    /// <summary>level.dat 中记录的世界名称（可含 § 颜色代码）；缺少标签时为 null。</summary>
    public string? LevelName => _data.GetString("LevelName");

    /// <summary>用于展示的世界名：去掉 § 格式代码；没有 LevelName 时退回文件夹名。</summary>
    public string DisplayName
    {
        get
        {
            string? name = LevelName;
            if (string.IsNullOrEmpty(name))
            {
                return FolderName;
            }

            return StripFormattingCodes(name);
        }
    }

    /// <summary>世界图标 icon.png 的绝对路径；不存在时为 null。</summary>
    public string? IconPath
    {
        get
        {
            string path = Path.Combine(DirectoryPath, "icon.png");
            return File.Exists(path) ? path : null;
        }
    }

    public bool HasIcon => IconPath is not null;

    /// <summary>读取 icon.png 原始字节；不存在时返回 null（过大或为符号链接时抛 <see cref="WorldEditException"/>）。</summary>
    public byte[]? ReadIcon() => WorldIcon.Read(DirectoryPath);

    /// <summary>
    /// 校验并原子写入 icon.png（必须是有效 PNG，尺寸 1~1024 像素，≤4 MiB）。
    /// 存档被其他进程通过 session.lock 占用时抛 <see cref="WorldLockedException"/>。
    /// </summary>
    public void SetIcon(byte[] png) => WorldIcon.Write(DirectoryPath, png);

    /// <summary>删除 icon.png；返回是否确实删除了文件。被其他进程占用时抛 <see cref="WorldLockedException"/>。</summary>
    public bool RemoveIcon() => WorldIcon.Remove(DirectoryPath);

    /// <summary>Data.LastPlayed（Unix 毫秒）。</summary>
    public DateTimeOffset? LastPlayed
    {
        get
        {
            long? milliseconds = _data.GetLong("LastPlayed");
            if (milliseconds is null)
            {
                return null;
            }

            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds.Value);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }
    }

    /// <summary>Data.Time：世界已运行的刻数（20 刻 = 1 秒）。</summary>
    public long? TimeTicks => _data.GetLong("Time");

    /// <summary>Data.DayTime：昼夜时间刻数。</summary>
    public long? DayTime => _data.GetLong("DayTime");

    /// <summary>由 Data.Time 换算出的世界游玩时长；缺失或为负时返回 null。</summary>
    public TimeSpan? ElapsedTime
    {
        get
        {
            long? ticks = TimeTicks;
            if (ticks is null || ticks < 0)
            {
                return null;
            }

            double seconds = ticks.Value / 20.0;
            return seconds >= TimeSpan.MaxValue.TotalSeconds ? null : TimeSpan.FromSeconds(seconds);
        }
    }

    public string? VersionName => _data.GetCompound("Version")?.GetString("Name");

    public int? VersionId => _data.GetCompound("Version")?.GetInt("Id");

    public WorldVersionInfo? Version
    {
        get
        {
            string? name = VersionName;
            if (name is null)
            {
                return null;
            }

            return new WorldVersionInfo(name, VersionId);
        }
    }

    /// <summary>世界种子：1.16+ 读 WorldGenSettings.seed（含外部 world_gen_settings.dat），更早读 Data.RandomSeed。</summary>
    public long? Seed
    {
        get
        {
            if (_worldGenSettings?.GetLong("seed") is { } modern)
            {
                return modern;
            }

            return _data.GetLong("RandomSeed");
        }
    }

    // ---------------------------------------------------------------- 可编辑字段

    private NbtByte? FindHardcoreTag()
    {
        return _data.GetTag<NbtByte>("hardcore")
            ?? _data.GetCompound("difficulty_settings")?.GetTag<NbtByte>("hardcore");
    }

    private NbtByte? FindDifficultyLockedTag()
    {
        return _data.GetTag<NbtByte>("DifficultyLocked")
            ?? _data.GetCompound("difficulty_settings")?.GetTag<NbtByte>("locked");
    }

    private NbtTag? FindDifficultyTag()
    {
        // 26.1-snapshot-6 之前：Data.Difficulty 字节；之后：Data.difficulty_settings.difficulty 字符串。
        if (_data.Get("Difficulty") is NbtByte)
        {
            return _data.Get("Difficulty");
        }

        if (_data.GetCompound("difficulty_settings")?.Get("difficulty") is NbtString)
        {
            return _data.GetCompound("difficulty_settings")!.Get("difficulty");
        }

        return null;
    }

    private (NbtCompound Owner, string Key, bool LevelScoped)? FindGenerateFeaturesTarget()
    {
        if (_data.GetTag<NbtByte>("MapFeatures") is not null)
        {
            return (_data, "MapFeatures", true);
        }

        if (_worldGenSettings is { } settings)
        {
            if (settings.GetTag<NbtByte>("generate_features") is not null)
            {
                return (settings, "generate_features", _worldGenSettingsPath is null);
            }

            if (settings.GetTag<NbtByte>("generate_structures") is not null)
            {
                return (settings, "generate_structures", _worldGenSettingsPath is null);
            }
        }

        return null;
    }

    public bool? Hardcore
    {
        get
        {
            NbtByte? tag = FindHardcoreTag();
            return tag is null ? null : tag.Value != 0;
        }
    }

    public bool? DifficultyLocked
    {
        get
        {
            NbtByte? tag = FindDifficultyLockedTag();
            return tag is null ? null : tag.Value != 0;
        }
    }

    public WorldDifficulty? Difficulty
    {
        get
        {
            return FindDifficultyTag() switch
            {
                NbtByte value when value.Value is >= 0 and <= 3 => (WorldDifficulty)value.Value,
                NbtString text => ParseDifficulty(text.Value),
                _ => null,
            };
        }
    }

    public bool? AllowCommands
    {
        get
        {
            NbtByte? tag = _data.GetTag<NbtByte>("allowCommands");
            return tag is null ? null : tag.Value != 0;
        }
    }

    /// <summary>是否生成结构/特性：旧版 Data.MapFeatures，其次 WorldGenSettings.generate_features（26.1-snapshot-6 后为 generate_structures）。</summary>
    public bool? GenerateFeatures
    {
        get
        {
            var target = FindGenerateFeaturesTarget();
            if (target is null)
            {
                return null;
            }

            return target.Value.Owner.GetTag<NbtByte>(target.Value.Key)!.Value != 0;
        }
    }

    /// <summary>世界出生点：新版 Data.spawn { pos, dimension }，旧版 Data.SpawnX/Y/Z（主世界）。</summary>
    public WorldSpawn? Spawn
    {
        get
        {
            if (_data.GetCompound("spawn") is { } spawn && spawn.GetIntArray("pos") is { Length: >= 3 } pos)
            {
                return new WorldSpawn(
                    WorldDimensions.Normalize(spawn.Get("dimension")) ?? WorldDimensions.Overworld,
                    pos[0],
                    pos[1],
                    pos[2]);
            }

            int? x = _data.GetInt("SpawnX");
            int? y = _data.GetInt("SpawnY");
            int? z = _data.GetInt("SpawnZ");
            if (x.HasValue && y.HasValue && z.HasValue)
            {
                return new WorldSpawn(WorldDimensions.Overworld, x.Value, y.Value, z.Value);
            }

            return null;
        }
    }

    // ---------------------------------------------------------------- 可编辑性探测（供 UI 禁用控件）

    public bool CanEditLevelName => _data.GetTag<NbtString>("LevelName") is not null;

    public bool CanEditAllowCommands => _data.GetTag<NbtByte>("allowCommands") is not null;

    public bool CanEditDifficulty => FindDifficultyTag() is not null;

    public bool CanEditDifficultyLocked => FindDifficultyLockedTag() is not null;

    public bool CanEditHardcore => FindHardcoreTag() is not null;

    public bool CanEditGenerateFeatures => FindGenerateFeaturesTarget() is not null;

    // ---------------------------------------------------------------- 玩家

    /// <summary>找到的玩家数据来源；决定编辑后写回 level.dat 还是独立玩家文件。</summary>
    public WorldPlayerSource PlayerSource => _player is null ? WorldPlayerSource.None : _playerSource;

    public bool HasPlayerData => _player is not null;

    /// <summary>独立玩家数据文件的绝对路径（<c>players/data/&lt;uuid&gt;.dat</c> 或 <c>playerdata/&lt;uuid&gt;.dat</c>）；内嵌于 level.dat 或不存在时为 null。</summary>
    public string? PlayerDataPath => _playerFilePath;

    public bool CanEditPlayerGameMode => _player?.GetTag<NbtInt>("playerGameType") is not null;

    public bool CanEditPlayerHealth => _player?.Get("Health") is NbtFloat or NbtDouble;

    public bool CanEditPlayerFoodLevel => _player?.GetTag<NbtInt>("foodLevel") is not null;

    public bool CanEditPlayerFoodSaturation => _player?.GetTag<NbtFloat>("foodSaturationLevel") is not null;

    public bool CanEditPlayerXpLevel => _player?.GetTag<NbtInt>("XpLevel") is not null;

    /// <summary>玩家档案摘要；没有可识别的玩家数据时为 null。</summary>
    public WorldPlayerInfo? Player
    {
        get
        {
            NbtCompound? player = _player;
            if (player is null)
            {
                return null;
            }

            double? x = null;
            double? y = null;
            double? z = null;
            if (player.Get("Pos") is NbtList positions
                && positions.Count >= 3
                && positions.ElementType == NbtTagType.Double
                && positions[0] is NbtDouble px
                && positions[1] is NbtDouble py
                && positions[2] is NbtDouble pz)
            {
                x = px.Value;
                y = py.Value;
                z = pz.Value;
            }

            WorldGameMode? gameMode = player.GetInt("playerGameType") switch
            {
                int value when value is >= 0 and <= 3 => (WorldGameMode)value,
                _ => null,
            };

            double? health = player.GetFloat("Health") is { } healthFloat ? healthFloat : player.GetDouble("Health");

            int? respawnX = null;
            int? respawnY = null;
            int? respawnZ = null;
            string? respawnDimension = null;
            int? respawnBlockX = null;
            int? respawnBlockY = null;
            int? respawnBlockZ = null;
            string? respawnBlockDimension = null;

            if (player.GetCompound("respawn") is { } respawn)
            {
                // 25w07a+：respawn { dimension, pos }。
                if (respawn.GetIntArray("pos") is { Length: >= 3 } respawnPos)
                {
                    respawnBlockX = respawnPos[0];
                    respawnBlockY = respawnPos[1];
                    respawnBlockZ = respawnPos[2];
                    respawnBlockDimension = WorldDimensions.Normalize(respawn.Get("dimension"));
                }
            }
            else
            {
                // 20w12a–25w07a：SpawnX/Y/Z + SpawnDimension；更早没有 SpawnDimension，默认主世界。
                respawnX = player.GetInt("SpawnX");
                respawnY = player.GetInt("SpawnY");
                respawnZ = player.GetInt("SpawnZ");
                if (respawnX.HasValue && respawnY.HasValue && respawnZ.HasValue)
                {
                    respawnDimension = WorldDimensions.Normalize(player.Get("SpawnDimension")) ?? WorldDimensions.Overworld;
                }
            }

            int? lastDeathX = null;
            int? lastDeathY = null;
            int? lastDeathZ = null;
            string? lastDeathDimension = null;
            if (player.GetCompound("LastDeathLocation") is { } lastDeath
                && lastDeath.GetIntArray("pos") is { Length: >= 3 } deathPos)
            {
                lastDeathX = deathPos[0];
                lastDeathY = deathPos[1];
                lastDeathZ = deathPos[2];
                lastDeathDimension = WorldDimensions.Normalize(lastDeath.Get("dimension"));
            }

            return new WorldPlayerInfo
            {
                Source = _playerSource,
                Dimension = WorldDimensions.Normalize(player.Get("Dimension")),
                X = x,
                Y = y,
                Z = z,
                GameMode = gameMode,
                RespawnX = respawnX,
                RespawnY = respawnY,
                RespawnZ = respawnZ,
                RespawnDimension = respawnDimension,
                RespawnBlockX = respawnBlockX,
                RespawnBlockY = respawnBlockY,
                RespawnBlockZ = respawnBlockZ,
                RespawnBlockDimension = respawnBlockDimension,
                LastDeathX = lastDeathX,
                LastDeathY = lastDeathY,
                LastDeathZ = lastDeathZ,
                LastDeathDimension = lastDeathDimension,
                Health = health,
                FoodLevel = player.GetInt("foodLevel"),
                FoodSaturationLevel = player.GetFloat("foodSaturationLevel"),
                XpLevel = player.GetInt("XpLevel"),
            };
        }
    }

    private NbtCompound RequirePlayer()
    {
        return _player ?? throw new WorldEditException("该存档未找到可编辑的玩家数据（可能是多人世界或尚未生成玩家档案）");
    }

    private void MarkPlayerDirty()
    {
        if (_playerSource == WorldPlayerSource.LevelDataPlayer)
        {
            _levelDirty = true;
        }
        else
        {
            _playerDirty = true;
        }
    }

    // ---------------------------------------------------------------- 编辑：世界级字段

    /// <summary>修改世界名称（Data.LevelName）。要求该标签原本就存在且为字符串。</summary>
    public void SetLevelName(string levelName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(levelName);
        NbtString tag = _data.GetTag<NbtString>("LevelName")
            ?? throw new WorldEditException("level.dat 的 Data 缺少 LevelName 字符串标签，无法修改世界名称");
        tag.Value = levelName;
        _levelDirty = true;
    }

    /// <summary>开关作弊（Data.allowCommands）。</summary>
    public void SetAllowCommands(bool allow)
    {
        NbtByte tag = _data.GetTag<NbtByte>("allowCommands")
            ?? throw new WorldEditException("该存档缺少 allowCommands 标签，无法修改作弊开关");
        tag.Value = (sbyte)(allow ? 1 : 0);
        _levelDirty = true;
    }

    /// <summary>修改世界难度，兼容旧版字节字段与 26.1-snapshot-6+ 的 difficulty_settings 字符串字段。</summary>
    public void SetDifficulty(WorldDifficulty difficulty)
    {
        if (!Enum.IsDefined(difficulty))
        {
            throw new ArgumentOutOfRangeException(nameof(difficulty));
        }

        switch (FindDifficultyTag())
        {
            case NbtByte legacy:
                legacy.Value = (sbyte)(int)difficulty;
                _levelDirty = true;
                break;
            case NbtString modern:
                modern.Value = DifficultyToTagString(difficulty);
                _levelDirty = true;
                break;
            default:
                throw new WorldEditException("该存档缺少可编辑的 Difficulty / difficulty_settings.difficulty 标签");
        }
    }

    /// <summary>开关「难度锁定」。</summary>
    public void SetDifficultyLocked(bool locked)
    {
        NbtByte tag = FindDifficultyLockedTag()
            ?? throw new WorldEditException("该存档缺少 DifficultyLocked / difficulty_settings.locked 标签，无法修改难度锁定");
        tag.Value = (sbyte)(locked ? 1 : 0);
        _levelDirty = true;
    }

    /// <summary>开关极限模式标记（Data.hardcore，兼容 difficulty_settings.hardcore）。</summary>
    public void SetHardcore(bool hardcore)
    {
        NbtByte tag = FindHardcoreTag()
            ?? throw new WorldEditException("该存档缺少 hardcore 标签，无法修改极限模式");
        tag.Value = (sbyte)(hardcore ? 1 : 0);
        _levelDirty = true;
    }

    /// <summary>开关「生成结构/特性」；自动写回该字段实际所在的文件（level.dat 或 world_gen_settings.dat）。</summary>
    public void SetGenerateFeatures(bool generate)
    {
        var target = FindGenerateFeaturesTarget()
            ?? throw new WorldEditException("该存档缺少可编辑的 MapFeatures / generate_features / generate_structures 标签");
        NbtByte tag = target.Owner.GetTag<NbtByte>(target.Key)!;
        tag.Value = (sbyte)(generate ? 1 : 0);
        if (target.LevelScoped)
        {
            _levelDirty = true;
        }
        else
        {
            _worldGenDirty = true;
        }
    }

    // ---------------------------------------------------------------- 编辑：玩家字段

    /// <summary>
    /// 修改玩家当前游戏模式（playerGameType）。极限模式是独立标记，需要另调 <see cref="SetHardcore"/>；
    /// 与 HMCL 一致：玩家档案缺失或缺少 playerGameType 时抛 <see cref="WorldEditException"/>。
    /// </summary>
    public void SetPlayerGameMode(WorldGameMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        NbtCompound player = RequirePlayer();
        NbtInt tag = player.GetTag<NbtInt>("playerGameType")
            ?? throw new WorldEditException("玩家数据缺少 playerGameType 标签，无法修改游戏模式");
        tag.Value = (int)mode;
        MarkPlayerDirty();
    }

    /// <summary>修改玩家生命值（Health，支持 Float 或 Double 标签）。</summary>
    public void SetPlayerHealth(double health)
    {
        if (!double.IsFinite(health) || health < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(health), "生命值必须是非负有限数");
        }

        NbtCompound player = RequirePlayer();
        switch (player.Get("Health"))
        {
            case NbtFloat single:
                if (!float.IsFinite((float)health))
                {
                    throw new ArgumentOutOfRangeException(nameof(health), "生命值超出 Float 可表示范围");
                }

                single.Value = (float)health;
                MarkPlayerDirty();
                break;
            case NbtDouble precise:
                precise.Value = health;
                MarkPlayerDirty();
                break;
            default:
                throw new WorldEditException("玩家数据缺少 Health 浮点标签，无法修改生命值");
        }
    }

    /// <summary>修改玩家饥饿值（foodLevel）。</summary>
    public void SetPlayerFoodLevel(int foodLevel)
    {
        if (foodLevel < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(foodLevel), "饥饿值不能为负数");
        }

        NbtCompound player = RequirePlayer();
        NbtInt tag = player.GetTag<NbtInt>("foodLevel")
            ?? throw new WorldEditException("玩家数据缺少 foodLevel 标签，无法修改饥饿值");
        tag.Value = foodLevel;
        MarkPlayerDirty();
    }

    /// <summary>修改玩家饱和度（foodSaturationLevel）。</summary>
    public void SetPlayerFoodSaturation(float saturation)
    {
        if (!float.IsFinite(saturation) || saturation < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(saturation), "饱和度必须是非负有限数");
        }

        NbtCompound player = RequirePlayer();
        NbtFloat tag = player.GetTag<NbtFloat>("foodSaturationLevel")
            ?? throw new WorldEditException("玩家数据缺少 foodSaturationLevel 标签，无法修改饱和度");
        tag.Value = saturation;
        MarkPlayerDirty();
    }

    /// <summary>修改玩家经验等级（XpLevel）。</summary>
    public void SetPlayerXpLevel(int xpLevel)
    {
        if (xpLevel < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(xpLevel), "经验等级不能为负数");
        }

        NbtCompound player = RequirePlayer();
        NbtInt tag = player.GetTag<NbtInt>("XpLevel")
            ?? throw new WorldEditException("玩家数据缺少 XpLevel 标签，无法修改经验等级");
        tag.Value = xpLevel;
        MarkPlayerDirty();
    }

    // ---------------------------------------------------------------- 保存

    /// <summary>是否还有未落盘的修改。</summary>
    public bool HasPendingChanges => _levelDirty || _worldGenDirty || _playerDirty;

    /// <summary>
    /// 把修改写回磁盘。只写脏文件；先完整序列化全部脏文件再开始替换，降低半写风险。
    /// 覆盖前按 <see cref="WorldSaveOptions.CreateBackup"/> 备份为 <c>*_old</c>。
    /// 存档被其他进程通过 session.lock 锁定时抛 <see cref="WorldLockedException"/>。
    /// </summary>
    public WorldSaveResult Save(WorldSaveOptions? options = null)
    {
        options ??= WorldSaveOptions.Default;

        if (!HasPendingChanges)
        {
            return WorldSaveResult.Empty;
        }

        if (!options.IgnoreLock && WorldLock.IsLockedByOtherProcess(DirectoryPath))
        {
            throw new WorldLockedException("存档正被游戏或其他进程占用（session.lock 已锁定），已拒绝写入：" + DirectoryPath);
        }

        // 先把所有脏文件序列化成字节；序列化失败不会留下半套修改。
        byte[]? levelBytes = _levelDirty ? NbtCodec.Serialize(_levelFile, gzip: true) : null;

        byte[]? worldGenBytes = null;
        string? worldGenPath = null;
        if (_worldGenDirty)
        {
            if (_worldGenFile is null || _worldGenSettingsPath is null)
            {
                throw new WorldEditException("内部状态错误：世界生成设置位于 level.dat 内，不应单独标记为待写入文件");
            }

            worldGenBytes = NbtCodec.Serialize(_worldGenFile, gzip: true);
            worldGenPath = _worldGenSettingsPath;
        }

        byte[]? playerBytes = null;
        string? playerPath = null;
        if (_playerDirty)
        {
            if (_playerFile is null || _playerFilePath is null)
            {
                throw new WorldEditException("内部状态错误：玩家数据内嵌于 level.dat，不应单独标记为待写入文件");
            }

            playerBytes = NbtCodec.Serialize(_playerFile, gzip: true);
            playerPath = _playerFilePath;
        }

        List<string> written = [];
        List<string> backups = [];
        try
        {
            if (levelBytes is not null)
            {
                WriteWithBackup(_levelDataPath, levelBytes, options.CreateBackup, written, backups);
            }

            if (worldGenBytes is not null && worldGenPath is not null)
            {
                WriteWithBackup(worldGenPath, worldGenBytes, options.CreateBackup, written, backups);
            }

            if (playerBytes is not null && playerPath is not null)
            {
                WriteWithBackup(playerPath, playerBytes, options.CreateBackup, written, backups);
            }
        }
        catch
        {
            // 只有已经写成功的文件才清除脏标记，失败后仍可重试 Save。
            if (written.Contains(_levelDataPath, StringComparer.OrdinalIgnoreCase))
            {
                _levelDirty = false;
            }

            if (worldGenPath is not null && written.Contains(worldGenPath, StringComparer.OrdinalIgnoreCase))
            {
                _worldGenDirty = false;
            }

            if (playerPath is not null && written.Contains(playerPath, StringComparer.OrdinalIgnoreCase))
            {
                _playerDirty = false;
            }

            throw;
        }

        _levelDirty = false;
        _worldGenDirty = false;
        _playerDirty = false;
        return new WorldSaveResult
        {
            WrittenFiles = written,
            BackupFiles = backups,
        };
    }

    private static void WriteWithBackup(string path, byte[] bytes, bool createBackup, List<string> written, List<string> backups)
    {
        if (createBackup && File.Exists(path))
        {
            string backupPath = path + BackupSuffix;
            File.Copy(path, backupPath, overwrite: true);
            backups.Add(backupPath);
        }

        AtomicFile.WriteAllBytes(path, bytes);
        written.Add(path);
    }

    // ---------------------------------------------------------------- 小工具

    private static string DifficultyToTagString(WorldDifficulty difficulty)
    {
        return difficulty switch
        {
            WorldDifficulty.Peaceful => "peaceful",
            WorldDifficulty.Easy => "easy",
            WorldDifficulty.Normal => "normal",
            WorldDifficulty.Hard => "hard",
            _ => throw new ArgumentOutOfRangeException(nameof(difficulty)),
        };
    }

    private static WorldDifficulty? ParseDifficulty(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return value.ToLowerInvariant() switch
        {
            "peaceful" => WorldDifficulty.Peaceful,
            "easy" => WorldDifficulty.Easy,
            "normal" => WorldDifficulty.Normal,
            "hard" => WorldDifficulty.Hard,
            _ => null,
        };
    }

    private static string StripFormattingCodes(string value)
    {
        if (value.IndexOf('§') < 0)
        {
            return value;
        }

        System.Text.StringBuilder builder = new(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '§')
            {
                i++;
                continue;
            }

            builder.Append(value[i]);
        }

        return builder.ToString();
    }
}
