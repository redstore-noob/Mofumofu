using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MofuCore.Nbt;
using MofuCore.Worlds;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 存档元数据读取 / 编辑 / 安全写回（对齐 HMCL World + WorldInfoPage + WorldManagePage 的核心语义）。
/// 夹具覆盖：1.20.1 经典布局、26.1-snapshot-6 新 difficulty_settings/spawn 布局、外部 world_gen_settings.dat、
/// players/data/&lt;uuid&gt;.dat、旧版内嵌 Data.Player、special_level.dat。
/// </summary>
public sealed class WorldMetadataTests : IDisposable
{
    private readonly string _root;

    public WorldMetadataTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "world-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class LegacyWorld
    {
        public required string Directory { get; init; }
        public required string LevelDat { get; init; }
        public required string PlayerDat { get; init; }
        public required byte[] OriginalLevelBytes { get; init; }
        public required byte[] OriginalPlayerBytes { get; init; }
    }

    private sealed class ModernWorld
    {
        public required string Directory { get; init; }
        public required string LevelDat { get; init; }
        public required string PlayerDat { get; init; }
        public required string WorldGenPath { get; init; }
        public required byte[] OriginalLevelBytes { get; init; }
        public required byte[] OriginalPlayerBytes { get; init; }
        public required byte[] OriginalWorldGenBytes { get; init; }
    }

    private static void WriteNbt(string path, NbtCompound root, bool gzip)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        NbtCodec.WriteFile(path, new NbtFile(root), gzip);
    }

    private LegacyWorld CreateLegacyWorld(string folder = "LegacyWorld", bool withIcon = false)
    {
        string worldDir = Path.Combine(_root, "saves", folder);
        string playerDir = Path.Combine(worldDir, "playerdata");
        Directory.CreateDirectory(playerDir);

        NbtCompound data = new();
        data.SetString("LevelName", "§a我的世界 §l测试");
        data.SetLong("LastPlayed", 1_700_000_000_000L);
        data.SetLong("Time", 24_000L);
        data.SetLong("DayTime", 6_000L);
        data.SetLong("RandomSeed", 1_234_567_890_123L);
        data.SetInt("GameType", 0);
        data.SetByte("hardcore", 0);
        data.SetByte("Difficulty", 2);
        data.SetByte("DifficultyLocked", 0);
        data.SetByte("allowCommands", 1);
        data.SetByte("MapFeatures", 1);
        data.SetInt("SpawnX", 100);
        data.SetInt("SpawnY", 64);
        data.SetInt("SpawnZ", -200);

        NbtCompound version = new();
        version.SetInt("Id", 3465);
        version.SetString("Name", "1.20.1");
        version.SetByte("Snapshot", 0);
        data.SetCompound("Version", version);

        NbtCompound rules = new();
        rules.SetString("doDaylightCycle", "true");
        data.SetCompound("GameRules", rules);

        NbtCompound custom = new();
        custom.SetString("foo", "bar");
        custom.SetInt("answer", 42);
        data.SetCompound("CustomFutureData", custom);

        NbtCompound levelRoot = new();
        levelRoot.SetCompound("Data", data);
        levelRoot.SetString("UnknownRoot", "keep-root");

        string levelDat = Path.Combine(worldDir, "level.dat");
        WriteNbt(levelDat, levelRoot, gzip: true);

        NbtCompound player = new();
        player.SetInt("playerGameType", 1);
        player.SetFloat("Health", 18.5f);
        player.SetInt("foodLevel", 14);
        player.SetFloat("foodSaturationLevel", 2.5f);
        player.SetInt("XpLevel", 7);
        NbtList pos = new();
        pos.Add(new NbtDouble(1.5));
        pos.Add(new NbtDouble(70.0));
        pos.Add(new NbtDouble(-3.25));
        player.SetList("Pos", pos);
        player.SetString("Dimension", "minecraft:overworld");
        player.SetInt("SpawnX", 10);
        player.SetInt("SpawnY", 70);
        player.SetInt("SpawnZ", 20);
        player.SetString("SpawnDimension", "minecraft:the_nether");

        NbtCompound death = new();
        death.SetString("dimension", "minecraft:the_end");
        death.Set("pos", new NbtIntArray([5, 80, -9]));
        player.SetCompound("LastDeathLocation", death);
        player.SetString("CustomPlayerTag", "keep");
        NbtList inventory = new(NbtTagType.Compound);
        NbtCompound item = new();
        item.SetString("id", "minecraft:stone");
        item.SetInt("Count", 12);
        inventory.Add(item);
        player.SetList("Inventory", inventory);

        NbtCompound playerRoot = new();
        playerRoot.SetCompound("Data", player);
        playerRoot.SetInt("CustomTop", 1);

        string playerDat = Path.Combine(playerDir, "11111111-2222-3333-4444-555555555555.dat");
        WriteNbt(playerDat, playerRoot, gzip: true);

        if (withIcon)
        {
            File.WriteAllBytes(Path.Combine(worldDir, "icon.png"), [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
        }

        return new LegacyWorld
        {
            Directory = worldDir,
            LevelDat = levelDat,
            PlayerDat = playerDat,
            OriginalLevelBytes = File.ReadAllBytes(levelDat),
            OriginalPlayerBytes = File.ReadAllBytes(playerDat),
        };
    }

    private const string ModernUuid = "11223344-5566-7788-99aa-bbccddeeff00";

    private ModernWorld CreateModernWorld(
        string folder = "ModernWorld",
        bool rawPlayerRoot = true,
        string generateKey = "generate_features",
        bool externalWorldGen = true)
    {
        string worldDir = Path.Combine(_root, "saves", folder);
        Directory.CreateDirectory(worldDir);

        NbtCompound data = new();
        data.SetString("LevelName", "现代布局");
        data.SetLong("LastPlayed", 1_800_000_000_000L);
        data.SetLong("Time", 48_000L);

        NbtCompound version = new();
        version.SetString("Name", "26.1-snapshot-6");
        version.SetInt("Id", 5000);
        data.SetCompound("Version", version);

        NbtCompound difficulty = new();
        difficulty.SetString("difficulty", "hard");
        difficulty.SetByte("hardcore", 1);
        difficulty.SetByte("locked", 1);
        data.SetCompound("difficulty_settings", difficulty);

        NbtCompound spawn = new();
        spawn.Set("pos", new NbtIntArray([-12, 90, 34]));
        spawn.SetString("dimension", "minecraft:the_nether");
        data.SetCompound("spawn", spawn);

        data.SetByte("allowCommands", 0);
        data.Set("singleplayer_uuid", new NbtIntArray([0x11223344, 0x55667788, unchecked((int)0x99AABBCC), unchecked((int)0xDDEEFF00)]));

        if (!externalWorldGen)
        {
            NbtCompound inline = new();
            inline.SetLong("seed", 99L);
            inline.SetByte("generate_structures", 1);
            data.SetCompound("WorldGenSettings", inline);
        }

        NbtCompound levelRoot = new();
        levelRoot.SetCompound("Data", data);
        string levelDat = Path.Combine(worldDir, "level.dat");
        WriteNbt(levelDat, levelRoot, gzip: true);

        NbtCompound player = new();
        player.SetInt("playerGameType", 3);
        player.SetDouble("Health", 20.0);
        player.SetInt("foodLevel", 20);
        player.SetFloat("foodSaturationLevel", 5.0f);
        player.SetInt("XpLevel", 30);
        player.SetString("Dimension", "minecraft:the_end");
        NbtList pos = new();
        pos.Add(new NbtDouble(1000.5));
        pos.Add(new NbtDouble(64.0));
        pos.Add(new NbtDouble(-2000.25));
        player.SetList("Pos", pos);

        NbtCompound respawn = new();
        respawn.SetString("dimension", "minecraft:the_end");
        respawn.Set("pos", new NbtIntArray([100, 64, 200]));
        player.SetCompound("respawn", respawn);

        NbtCompound death = new();
        death.SetString("dimension", "minecraft:the_end");
        death.Set("pos", new NbtIntArray([101, 63, 201]));
        player.SetCompound("LastDeathLocation", death);
        player.SetString("KeepMe", "yes");

        NbtCompound playerRoot = rawPlayerRoot ? player : new NbtCompound();
        if (!rawPlayerRoot)
        {
            playerRoot.SetCompound("Data", player);
            playerRoot.SetInt("CustomTop", 1);
        }

        string playerDat = Path.Combine(worldDir, "players", "data", ModernUuid + ".dat");
        WriteNbt(playerDat, playerRoot, gzip: true);

        string worldGenPath = Path.Combine(worldDir, "data", "minecraft", "world_gen_settings.dat");
        NbtCompound worldGenRoot = new();
        if (externalWorldGen)
        {
            NbtCompound settings = new();
            settings.SetLong("seed", -42L);
            settings.SetByte(generateKey, 0);
            NbtCompound dimensions = new();
            dimensions.SetString("minecraft:overworld", "keep");
            settings.SetCompound("dimensions", dimensions);
            worldGenRoot.SetCompound("data", settings);
            worldGenRoot.SetInt("format", 1);
            worldGenRoot.SetString("CustomWorldGenTop", "keep");
            WriteNbt(worldGenPath, worldGenRoot, gzip: true);
        }

        return new ModernWorld
        {
            Directory = worldDir,
            LevelDat = levelDat,
            PlayerDat = playerDat,
            WorldGenPath = worldGenPath,
            OriginalLevelBytes = File.ReadAllBytes(levelDat),
            OriginalPlayerBytes = File.ReadAllBytes(playerDat),
            OriginalWorldGenBytes = externalWorldGen ? File.ReadAllBytes(worldGenPath) : [],
        };
    }

    [Fact]
    public void Load_ReadsLegacyWorldMetadataAndPlayerData()
    {
        LegacyWorld world = CreateLegacyWorld("LegacyWorld", withIcon: true);

        WorldMetadata metadata = WorldMetadata.Load(world.Directory);

        Assert.Equal(Path.GetFullPath(world.Directory), metadata.DirectoryPath);
        Assert.Equal("LegacyWorld", metadata.FolderName);
        Assert.Equal(world.LevelDat, metadata.LevelDataPath);
        Assert.Equal("§a我的世界 §l测试", metadata.LevelName);
        Assert.Equal("我的世界 测试", metadata.DisplayName);
        Assert.Equal(Path.Combine(world.Directory, "icon.png"), metadata.IconPath);
        Assert.True(metadata.HasIcon);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000L), metadata.LastPlayed!.Value);
        Assert.Equal(24_000L, metadata.TimeTicks);
        Assert.Equal(6_000L, metadata.DayTime);
        Assert.Equal(TimeSpan.FromMinutes(20), metadata.ElapsedTime);
        Assert.Equal(new WorldVersionInfo("1.20.1", 3465), metadata.Version);
        Assert.Equal("1.20.1", metadata.VersionName);
        Assert.Equal(3465, metadata.VersionId);
        Assert.Equal(1_234_567_890_123L, metadata.Seed);
        Assert.Equal(false, metadata.Hardcore);
        Assert.Equal(WorldDifficulty.Normal, metadata.Difficulty);
        Assert.Equal(false, metadata.DifficultyLocked);
        Assert.Equal(true, metadata.AllowCommands);
        Assert.Equal(true, metadata.GenerateFeatures);
        Assert.Equal(new WorldSpawn(WorldDimensions.Overworld, 100, 64, -200), metadata.Spawn);

        Assert.True(metadata.CanEditLevelName);
        Assert.True(metadata.CanEditAllowCommands);
        Assert.True(metadata.CanEditDifficulty);
        Assert.True(metadata.CanEditDifficultyLocked);
        Assert.True(metadata.CanEditHardcore);
        Assert.True(metadata.CanEditGenerateFeatures);

        Assert.Equal(WorldPlayerSource.PlayerDataDirectory, metadata.PlayerSource);
        Assert.True(metadata.HasPlayerData);
        Assert.Equal(world.PlayerDat, metadata.PlayerDataPath);
        Assert.True(metadata.CanEditPlayerGameMode);
        Assert.True(metadata.CanEditPlayerHealth);
        Assert.True(metadata.CanEditPlayerFoodLevel);
        Assert.True(metadata.CanEditPlayerFoodSaturation);
        Assert.True(metadata.CanEditPlayerXpLevel);

        WorldPlayerInfo player = metadata.Player!;
        Assert.Equal(WorldPlayerSource.PlayerDataDirectory, player.Source);
        Assert.Equal(WorldDimensions.Overworld, player.Dimension);
        Assert.Equal(1.5, player.X!.Value, 6);
        Assert.Equal(70.0, player.Y!.Value, 6);
        Assert.Equal(-3.25, player.Z!.Value, 6);
        Assert.True(player.HasPosition);
        Assert.Equal(WorldGameMode.Creative, player.GameMode);
        Assert.Equal(18.5, player.Health!.Value, 5);
        Assert.Equal(14, player.FoodLevel);
        Assert.Equal(2.5f, player.FoodSaturationLevel!.Value, 5);
        Assert.Equal(7, player.XpLevel);
        // 旧版重生点：SpawnX/Y/Z + SpawnDimension（25w07a 之前）。
        Assert.Equal(10, player.RespawnX);
        Assert.Equal(70, player.RespawnY);
        Assert.Equal(20, player.RespawnZ);
        Assert.Equal(WorldDimensions.Nether, player.RespawnDimension);
        Assert.Null(player.RespawnBlockX);
        Assert.True(player.HasRespawn);
        Assert.Equal(5, player.LastDeathX);
        Assert.Equal(80, player.LastDeathY);
        Assert.Equal(-9, player.LastDeathZ);
        Assert.Equal(WorldDimensions.End, player.LastDeathDimension);
        Assert.True(player.HasLastDeath);
    }

    [Fact]
    public void Load_ReadsModernLayout_ExternalWorldGenSettings_AndPlayersData()
    {
        ModernWorld world = CreateModernWorld();

        WorldMetadata metadata = WorldMetadata.Load(world.Directory);

        Assert.Equal("现代布局", metadata.DisplayName);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000L), metadata.LastPlayed!.Value);
        Assert.Equal(new WorldVersionInfo("26.1-snapshot-6", 5000), metadata.Version);
        Assert.Equal(WorldDifficulty.Hard, metadata.Difficulty);
        Assert.Equal(true, metadata.Hardcore);
        Assert.Equal(true, metadata.DifficultyLocked);
        Assert.Equal(false, metadata.AllowCommands);
        Assert.Equal(new WorldSpawn(WorldDimensions.Nether, -12, 90, 34), metadata.Spawn);
        Assert.Equal(-42L, metadata.Seed);
        Assert.Equal(false, metadata.GenerateFeatures);
        Assert.Null(metadata.IconPath);
        Assert.False(metadata.HasIcon);

        Assert.Equal(WorldPlayerSource.PlayersData, metadata.PlayerSource);
        Assert.Equal(world.PlayerDat, metadata.PlayerDataPath);
        WorldPlayerInfo player = metadata.Player!;
        Assert.Equal(WorldPlayerSource.PlayersData, player.Source);
        Assert.Equal(WorldDimensions.End, player.Dimension);
        Assert.Equal(1000.5, player.X!.Value, 6);
        Assert.Equal(WorldGameMode.Spectator, player.GameMode);
        Assert.Equal(20.0, player.Health!.Value, 6);
        Assert.Equal(30, player.XpLevel);
        // 新版重生点：respawn { dimension, pos }（25w07a+）。
        Assert.Equal(100, player.RespawnBlockX);
        Assert.Equal(64, player.RespawnBlockY);
        Assert.Equal(200, player.RespawnBlockZ);
        Assert.Equal(WorldDimensions.End, player.RespawnBlockDimension);
        Assert.Null(player.RespawnX);
        Assert.True(player.HasRespawn);
        Assert.Equal(101, player.LastDeathX);
        Assert.Equal(201, player.LastDeathZ);
        Assert.Equal(WorldDimensions.End, player.LastDeathDimension);
    }

    [Fact]
    public void Load_AcceptsWrappedPlayersDataFile()
    {
        ModernWorld world = CreateModernWorld("ModernWrapped", rawPlayerRoot: false);

        WorldMetadata metadata = WorldMetadata.Load(world.Directory);

        Assert.Equal(WorldPlayerSource.PlayersData, metadata.PlayerSource);
        Assert.Equal(WorldGameMode.Spectator, metadata.Player!.GameMode);
        Assert.Equal(30, metadata.Player.XpLevel);
    }

    [Fact]
    public void Load_ReadsInlineWorldGenSettings_AndLegacyInlinePlayerWithIntDimension()
    {
        string worldDir = Path.Combine(_root, "saves", "InlineWorld");
        NbtCompound data = new();
        data.SetString("LevelName", "内嵌布局");
        data.SetLong("LastPlayed", 1_600_000_000_000L);
        NbtCompound inlineGen = new();
        inlineGen.SetLong("seed", 99L);
        inlineGen.SetByte("generate_structures", 1);
        data.SetCompound("WorldGenSettings", inlineGen);

        NbtCompound player = new();
        player.SetInt("playerGameType", 0);
        player.SetFloat("Health", 20.0f);
        NbtList pos = new();
        pos.Add(new NbtDouble(-5.5));
        pos.Add(new NbtDouble(64.0));
        pos.Add(new NbtDouble(8.25));
        player.SetList("Pos", pos);
        player.Set("Dimension", new NbtInt(-1));
        player.SetInt("SpawnX", 3);
        player.SetInt("SpawnY", 64);
        player.SetInt("SpawnZ", 4);
        data.SetCompound("Player", player);

        NbtCompound root = new();
        root.SetCompound("Data", data);
        WriteNbt(Path.Combine(worldDir, "level.dat"), root, gzip: true);

        WorldMetadata metadata = WorldMetadata.Load(worldDir);

        Assert.Equal(99L, metadata.Seed);
        Assert.Equal(true, metadata.GenerateFeatures);
        Assert.Equal(WorldPlayerSource.LevelDataPlayer, metadata.PlayerSource);
        Assert.Null(metadata.PlayerDataPath);
        WorldPlayerInfo info = metadata.Player!;
        // 旧版数字维度 -1 → the_nether；没有 SpawnDimension 时重生点默认主世界。
        Assert.Equal(WorldDimensions.Nether, info.Dimension);
        Assert.Equal(WorldDimensions.Overworld, info.RespawnDimension);
        Assert.Equal(3, info.RespawnX);
        Assert.Equal(WorldGameMode.Survival, info.GameMode);
        Assert.True(info.HasPosition);
        // 没有 Generating 字段的 MapFeatures 时不误判。
        Assert.Null(metadata.Difficulty);
        Assert.Null(metadata.Hardcore);
    }

    [Fact]
    public void Load_FallsBackToSpecialLevelDat_AndSaveWritesThatFile()
    {
        string worldDir = Path.Combine(_root, "saves", "SnapshotWorld");
        Directory.CreateDirectory(worldDir);
        NbtCompound data = new();
        data.SetString("LevelName", "快照世界");
        data.SetLong("LastPlayed", 1_500_000_000_000L);
        data.SetByte("allowCommands", 1);
        NbtCompound root = new();
        root.SetCompound("Data", data);
        string special = Path.Combine(worldDir, "special_level.dat");
        WriteNbt(special, root, gzip: true);

        WorldMetadata metadata = WorldMetadata.Load(worldDir);

        Assert.Equal(special, metadata.LevelDataPath);
        Assert.Equal("快照世界", metadata.DisplayName);
        metadata.SetLevelName("快照改名");
        WorldSaveResult result = metadata.Save();

        Assert.Equal(new[] { special }, result.WrittenFiles);
        Assert.Equal(new[] { special + "_old" }, result.BackupFiles);
        Assert.False(File.Exists(Path.Combine(worldDir, "level.dat")));
        Assert.Equal("快照改名", NbtCodec.ReadFile(special).Root.GetCompound("Data")!.GetString("LevelName"));
    }

    [Fact]
    public void Edit_LegacyWorld_WritesOnlyDirtyFiles_BacksUpOriginals_AndPreservesUnknownTags()
    {
        LegacyWorld world = CreateLegacyWorld();
        WorldMetadata metadata = WorldMetadata.Load(world.Directory);

        metadata.SetLevelName("新名字");
        metadata.SetAllowCommands(false);
        metadata.SetDifficulty(WorldDifficulty.Hard);
        metadata.SetDifficultyLocked(true);
        metadata.SetHardcore(true);
        metadata.SetGenerateFeatures(false);

        Assert.True(metadata.HasPendingChanges);
        // 内存中的只读投影立刻反映修改。
        Assert.Equal("新名字", metadata.DisplayName);
        Assert.Equal(false, metadata.AllowCommands);
        Assert.Equal(WorldDifficulty.Hard, metadata.Difficulty);
        Assert.Equal(true, metadata.DifficultyLocked);
        Assert.Equal(true, metadata.Hardcore);
        Assert.Equal(false, metadata.GenerateFeatures);

        WorldSaveResult first = metadata.Save();

        Assert.True(first.Changed);
        Assert.Equal(new[] { world.LevelDat }, first.WrittenFiles);
        Assert.Equal(new[] { world.LevelDat + "_old" }, first.BackupFiles);
        Assert.False(metadata.HasPendingChanges);
        // 只改了 level.dat：playerdata 字节原封不动，也没有为它生成备份。
        Assert.Equal(world.OriginalPlayerBytes, File.ReadAllBytes(world.PlayerDat));
        Assert.False(File.Exists(world.PlayerDat + "_old"));
        // 备份是修改前的原始 level.dat。
        Assert.Equal(world.OriginalLevelBytes, File.ReadAllBytes(world.LevelDat + "_old"));

        // 磁盘上的原始 NBT：修改生效，未知标签和其它字段原样保留。
        NbtCompound data = NbtCodec.ReadFile(world.LevelDat).Root.GetCompound("Data")!;
        Assert.Equal("新名字", data.GetString("LevelName"));
        Assert.Equal(false, data.GetBool("allowCommands"));
        Assert.Equal(WorldDifficulty.Hard, (WorldDifficulty)data.GetByte("Difficulty")!.Value);
        Assert.Equal(true, data.GetBool("DifficultyLocked"));
        Assert.Equal(true, data.GetBool("hardcore"));
        Assert.Equal(false, data.GetBool("MapFeatures"));
        Assert.Equal(1_234_567_890_123L, data.GetLong("RandomSeed"));
        Assert.Equal("1.20.1", data.GetCompound("Version")!.GetString("Name"));
        Assert.Equal(0, data.GetInt("GameType"));
        Assert.Equal("true", data.GetCompound("GameRules")!.GetString("doDaylightCycle"));
        Assert.Equal("bar", data.GetCompound("CustomFutureData")!.GetString("foo"));
        Assert.Equal(42, data.GetCompound("CustomFutureData")!.GetInt("answer"));
        Assert.Equal(100, data.GetInt("SpawnX"));
        Assert.Equal("keep-root", NbtCodec.ReadFile(world.LevelDat).Root.GetString("UnknownRoot"));

        // 没有待写修改时 Save 不碰磁盘。
        WorldSaveResult second = metadata.Save();
        Assert.False(second.Changed);
        Assert.Empty(second.WrittenFiles);
        Assert.Equal(File.ReadAllBytes(world.LevelDat), NbtCodec.Serialize(new NbtFile(NbtCodec.ReadFile(world.LevelDat).Root), gzip: true));

        // 只改玩家数据：只写 playerdata 文件，level.dat 不再被触碰。
        byte[] levelAfterFirstSave = File.ReadAllBytes(world.LevelDat);
        metadata.SetPlayerGameMode(WorldGameMode.Spectator);
        metadata.SetPlayerHealth(7.5);
        metadata.SetPlayerFoodLevel(3);
        metadata.SetPlayerFoodSaturation(0.5f);
        metadata.SetPlayerXpLevel(42);
        WorldSaveResult third = metadata.Save();

        Assert.Equal(new[] { world.PlayerDat }, third.WrittenFiles);
        Assert.Equal(new[] { world.PlayerDat + "_old" }, third.BackupFiles);
        Assert.Equal(levelAfterFirstSave, File.ReadAllBytes(world.LevelDat));
        Assert.Equal(world.OriginalPlayerBytes, File.ReadAllBytes(world.PlayerDat + "_old"));

        NbtCompound playerData = NbtCodec.ReadFile(world.PlayerDat).Root.GetCompound("Data")!;
        Assert.Equal(3, playerData.GetInt("playerGameType"));
        Assert.Equal(7.5f, playerData.GetFloat("Health")!.Value, 5);
        Assert.Equal(3, playerData.GetInt("foodLevel"));
        Assert.Equal(0.5f, playerData.GetFloat("foodSaturationLevel")!.Value, 5);
        Assert.Equal(42, playerData.GetInt("XpLevel"));
        // 玩家档案的未知字段与物品栏保留。
        Assert.Equal("keep", playerData.GetString("CustomPlayerTag"));
        Assert.Equal("minecraft:stone", ((NbtCompound)playerData.GetList("Inventory")![0]).GetString("id"));
        Assert.Equal(1, NbtCodec.ReadFile(world.PlayerDat).Root.GetInt("CustomTop"));
        Assert.Equal(WorldDimensions.Nether, playerData.GetString("SpawnDimension"));

        // 重新加载后所有值来自磁盘。
        WorldMetadata reloaded = WorldMetadata.Load(world.Directory);
        Assert.Equal("新名字", reloaded.DisplayName);
        Assert.Equal(WorldDifficulty.Hard, reloaded.Difficulty);
        Assert.Equal(true, reloaded.Hardcore);
        Assert.Equal(false, reloaded.GenerateFeatures);
        Assert.Equal(1_234_567_890_123L, reloaded.Seed);
        Assert.Equal(new WorldSpawn(WorldDimensions.Overworld, 100, 64, -200), reloaded.Spawn);
        Assert.Equal(WorldGameMode.Spectator, reloaded.Player!.GameMode);
        Assert.Equal(7.5, reloaded.Player.Health!.Value, 5);
        Assert.Equal(42, reloaded.Player.XpLevel);

        // CreateBackup=false 时不写 *_old。
        File.Delete(world.PlayerDat + "_old");
        reloaded.SetPlayerXpLevel(50);
        WorldSaveResult fourth = reloaded.Save(new WorldSaveOptions { CreateBackup = false });
        Assert.Equal(new[] { world.PlayerDat }, fourth.WrittenFiles);
        Assert.Empty(fourth.BackupFiles);
        Assert.False(File.Exists(world.PlayerDat + "_old"));
        Assert.Equal(50, WorldMetadata.Load(world.Directory).Player!.XpLevel);
    }

    [Fact]
    public void Edit_InlinePlayer_WritesLevelDatOnly()
    {
        string worldDir = Path.Combine(_root, "saves", "InlinePlayerEdit");
        NbtCompound data = new();
        data.SetString("LevelName", "内嵌玩家");
        data.SetLong("LastPlayed", 1_600_000_000_000L);
        data.SetByte("hardcore", 0);
        NbtCompound player = new();
        player.SetInt("playerGameType", 0);
        player.SetFloat("Health", 20.0f);
        data.SetCompound("Player", player);
        NbtCompound root = new();
        root.SetCompound("Data", data);
        string levelDat = Path.Combine(worldDir, "level.dat");
        WriteNbt(levelDat, root, gzip: true);

        WorldMetadata metadata = WorldMetadata.Load(worldDir);
        metadata.SetPlayerGameMode(WorldGameMode.Creative);
        metadata.SetHardcore(true);
        metadata.SetPlayerHealth(12.0);
        WorldSaveResult result = metadata.Save();

        Assert.Equal(new[] { levelDat }, result.WrittenFiles);
        NbtCompound savedData = NbtCodec.ReadFile(levelDat).Root.GetCompound("Data")!;
        Assert.Equal(1, savedData.GetCompound("Player")!.GetInt("playerGameType"));
        Assert.Equal(12.0f, savedData.GetCompound("Player")!.GetFloat("Health")!.Value, 5);
        Assert.Equal(true, savedData.GetBool("hardcore"));
        WorldMetadata reloaded = WorldMetadata.Load(worldDir);
        Assert.Equal(WorldGameMode.Creative, reloaded.Player!.GameMode);
        Assert.Equal(true, reloaded.Hardcore);
    }

    [Fact]
    public void Edit_ModernLayout_UsesDifficultySettingsAndWritesExternalWorldGenAndPlayerFiles()
    {
        ModernWorld world = CreateModernWorld();
        WorldMetadata metadata = WorldMetadata.Load(world.Directory);

        metadata.SetLevelName("改名");
        metadata.SetDifficulty(WorldDifficulty.Easy);
        metadata.SetDifficultyLocked(false);
        metadata.SetHardcore(false);
        metadata.SetGenerateFeatures(true);
        metadata.SetPlayerGameMode(WorldGameMode.Adventure);

        WorldSaveResult result = metadata.Save();

        Assert.Equal(new[] { world.LevelDat, world.WorldGenPath, world.PlayerDat }, result.WrittenFiles);
        Assert.Equal(new[] { world.LevelDat + "_old", world.WorldGenPath + "_old", world.PlayerDat + "_old" }, result.BackupFiles);
        Assert.Equal(world.OriginalLevelBytes, File.ReadAllBytes(world.LevelDat + "_old"));
        Assert.Equal(world.OriginalWorldGenBytes, File.ReadAllBytes(world.WorldGenPath + "_old"));
        Assert.Equal(world.OriginalPlayerBytes, File.ReadAllBytes(world.PlayerDat + "_old"));

        // level.dat：difficulty_settings 用字符串难度；没有把 WorldGenSettings 搬进 level.dat。
        NbtCompound data = NbtCodec.ReadFile(world.LevelDat).Root.GetCompound("Data")!;
        NbtCompound difficulty = data.GetCompound("difficulty_settings")!;
        Assert.Equal("改名", data.GetString("LevelName"));
        Assert.Equal("easy", difficulty.GetString("difficulty"));
        Assert.Equal(false, difficulty.GetBool("locked"));
        Assert.Equal(false, difficulty.GetBool("hardcore"));
        Assert.False(data.ContainsKey("Difficulty"));
        Assert.False(data.ContainsKey("WorldGenSettings"));
        Assert.Equal(-12, data.GetCompound("spawn")!.GetIntArray("pos")![0]);
        Assert.Equal("11223344-5566-7788-99aa-bbccddeeff00", ModernUuid);
        Assert.Equal(4, data.GetIntArray("singleplayer_uuid")!.Length);

        // 外部 world_gen_settings.dat：只改 generate_features，种子、维度、未知字段保留。
        NbtCompound worldGenRoot = NbtCodec.ReadFile(world.WorldGenPath).Root;
        NbtCompound settings = worldGenRoot.GetCompound("data")!;
        Assert.Equal(-42L, settings.GetLong("seed"));
        Assert.Equal(true, settings.GetBool("generate_features"));
        Assert.Equal("keep", settings.GetCompound("dimensions")!.GetString("minecraft:overworld"));
        Assert.Equal(1, worldGenRoot.GetInt("format"));
        Assert.Equal("keep", worldGenRoot.GetString("CustomWorldGenTop"));
        Assert.False(settings.ContainsKey("generate_structures"));

        // 玩家文件是裸 Compound（1.21.9+ players/data 布局），修改写回原根。
        NbtCompound playerRoot = NbtCodec.ReadFile(world.PlayerDat).Root;
        Assert.Equal(2, playerRoot.GetInt("playerGameType"));
        Assert.Equal(20.0, playerRoot.GetDouble("Health")!.Value, 6);
        Assert.Equal("yes", playerRoot.GetString("KeepMe"));
        Assert.Equal(100, playerRoot.GetCompound("respawn")!.GetIntArray("pos")![0]);

        // 重新加载后全部一致。
        WorldMetadata reloaded = WorldMetadata.Load(world.Directory);
        Assert.Equal("改名", reloaded.DisplayName);
        Assert.Equal(WorldDifficulty.Easy, reloaded.Difficulty);
        Assert.Equal(false, reloaded.DifficultyLocked);
        Assert.Equal(false, reloaded.Hardcore);
        Assert.Equal(true, reloaded.GenerateFeatures);
        Assert.Equal(-42L, reloaded.Seed);
        Assert.Equal(WorldGameMode.Adventure, reloaded.Player!.GameMode);
        Assert.Equal(WorldPlayerSource.PlayersData, reloaded.PlayerSource);
        Assert.False(reloaded.HasPendingChanges);
    }

    [Fact]
    public void Edit_GenerateStructuresKey_IsUsedWhenThatIsTheModernField()
    {
        ModernWorld world = CreateModernWorld("StructuresWorld", generateKey: "generate_structures");
        WorldMetadata metadata = WorldMetadata.Load(world.Directory);

        Assert.Equal(false, metadata.GenerateFeatures);
        metadata.SetGenerateFeatures(true);
        WorldSaveResult result = metadata.Save();

        Assert.Equal(new[] { world.WorldGenPath }, result.WrittenFiles);
        NbtCompound settings = NbtCodec.ReadFile(world.WorldGenPath).Root.GetCompound("data")!;
        Assert.Equal(true, settings.GetBool("generate_structures"));
        Assert.False(settings.ContainsKey("generate_features"));
        Assert.Equal(-42L, settings.GetLong("seed"));
        Assert.Equal(WorldDifficulty.Hard, WorldDifficultyOf(world));
    }

    private static WorldDifficulty? WorldDifficultyOf(ModernWorld world)
    {
        return WorldMetadata.Load(world.Directory).Difficulty;
    }

    [Fact]
    public void Edit_InlineWorldGenSettings_WritesLevelDatOnly()
    {
        ModernWorld world = CreateModernWorld("InlineGenWorld", externalWorldGen: false);
        WorldMetadata metadata = WorldMetadata.Load(world.Directory);

        Assert.Equal(99L, metadata.Seed);
        Assert.Equal(true, metadata.GenerateFeatures);
        metadata.SetGenerateFeatures(false);
        metadata.SetDifficulty(WorldDifficulty.Peaceful);
        WorldSaveResult result = metadata.Save();

        Assert.Equal(new[] { world.LevelDat }, result.WrittenFiles);
        Assert.Equal(new[] { world.LevelDat + "_old" }, result.BackupFiles);
        NbtCompound data = NbtCodec.ReadFile(world.LevelDat).Root.GetCompound("Data")!;
        NbtCompound inline = data.GetCompound("WorldGenSettings")!;
        Assert.Equal(99L, inline.GetLong("seed"));
        Assert.Equal(false, inline.GetBool("generate_structures"));
        Assert.Equal("peaceful", data.GetCompound("difficulty_settings")!.GetString("difficulty"));
        Assert.False(File.Exists(world.WorldGenPath));
        Assert.False(File.Exists(world.WorldGenPath + "_old"));
        Assert.Equal(false, WorldMetadata.Load(world.Directory).GenerateFeatures);
    }

    [Fact]
    public void Load_MultiplePlayerDataFiles_DoesNotGuessPlayer_ButWorldFieldsRemainEditable()
    {
        string worldDir = Path.Combine(_root, "saves", "LanWorld");
        Directory.CreateDirectory(Path.Combine(worldDir, "playerdata"));
        NbtCompound data = new();
        data.SetString("LevelName", "多人世界");
        data.SetLong("LastPlayed", 1_700_000_000_000L);
        data.SetByte("allowCommands", 0);
        data.SetByte("Difficulty", 1);
        NbtCompound root = new();
        root.SetCompound("Data", data);
        WriteNbt(Path.Combine(worldDir, "level.dat"), root, gzip: true);

        foreach (string uuid in new[] { "aaaaaaaa-0000-0000-0000-000000000001", "bbbbbbbb-0000-0000-0000-000000000002" })
        {
            NbtCompound player = new();
            player.SetInt("playerGameType", 0);
            player.SetFloat("Health", 20.0f);
            NbtCompound playerRoot = new();
            playerRoot.SetCompound("Data", player);
            WriteNbt(Path.Combine(worldDir, "playerdata", uuid + ".dat"), playerRoot, gzip: true);
        }

        WorldMetadata metadata = WorldMetadata.Load(worldDir);

        // 多人世界有多个玩家档案：无法确定「当前玩家」，不猜测也不提供玩家编辑。
        Assert.Equal(WorldPlayerSource.None, metadata.PlayerSource);
        Assert.Null(metadata.Player);
        Assert.Null(metadata.PlayerDataPath);
        Assert.False(metadata.HasPlayerData);
        Assert.Throws<WorldEditException>(() => metadata.SetPlayerGameMode(WorldGameMode.Creative));
        Assert.Throws<WorldEditException>(() => metadata.SetPlayerHealth(10));

        // 世界级字段仍可编辑并只写 level.dat。
        metadata.SetDifficulty(WorldDifficulty.Hard);
        metadata.SetAllowCommands(true);
        metadata.SetLevelName("多人世界改名");
        WorldSaveResult result = metadata.Save();
        Assert.Equal(new[] { Path.Combine(worldDir, "level.dat") }, result.WrittenFiles);
        WorldMetadata reloaded = WorldMetadata.Load(worldDir);
        Assert.Equal("多人世界改名", reloaded.DisplayName);
        Assert.Equal(WorldDifficulty.Hard, reloaded.Difficulty);
        Assert.Equal(true, reloaded.AllowCommands);
        Assert.False(File.Exists(Path.Combine(worldDir, "playerdata", "aaaaaaaa-0000-0000-0000-000000000001.dat_old")));
    }

    [Fact]
    public void Edit_MissingTags_ThrowsWorldEditException_AndDoesNotDirtyState()
    {
        string worldDir = Path.Combine(_root, "saves", "MinimalWorld");
        NbtCompound data = new();
        data.SetString("LevelName", "极简存档");
        data.SetLong("LastPlayed", 0L);
        data.SetInt("hardcore", 1); // 类型错误的 hardcore（应为 Byte）
        NbtCompound root = new();
        root.SetCompound("Data", data);
        WriteNbt(Path.Combine(worldDir, "level.dat"), root, gzip: true);

        WorldMetadata metadata = WorldMetadata.Load(worldDir);

        Assert.Null(metadata.Version);
        Assert.Null(metadata.Seed);
        Assert.Null(metadata.Spawn);
        Assert.Null(metadata.AllowCommands);
        Assert.Null(metadata.Difficulty);
        Assert.Null(metadata.DifficultyLocked);
        Assert.Null(metadata.Hardcore);
        Assert.Null(metadata.GenerateFeatures);
        Assert.Null(metadata.ElapsedTime);
        Assert.Null(metadata.Player);
        Assert.Equal(WorldPlayerSource.None, metadata.PlayerSource);
        Assert.False(metadata.HasPlayerData);
        Assert.False(metadata.CanEditAllowCommands);
        Assert.False(metadata.CanEditDifficulty);
        Assert.False(metadata.CanEditDifficultyLocked);
        Assert.False(metadata.CanEditHardcore);
        Assert.False(metadata.CanEditGenerateFeatures);
        Assert.False(metadata.CanEditPlayerGameMode);
        Assert.False(metadata.CanEditPlayerHealth);
        Assert.False(metadata.CanEditPlayerFoodLevel);
        Assert.False(metadata.CanEditPlayerFoodSaturation);
        Assert.False(metadata.CanEditPlayerXpLevel);

        Assert.Throws<WorldEditException>(() => metadata.SetAllowCommands(true));
        Assert.Throws<WorldEditException>(() => metadata.SetDifficulty(WorldDifficulty.Hard));
        Assert.Throws<WorldEditException>(() => metadata.SetDifficultyLocked(true));
        Assert.Throws<WorldEditException>(() => metadata.SetHardcore(true));
        Assert.Throws<WorldEditException>(() => metadata.SetGenerateFeatures(true));
        Assert.Throws<WorldEditException>(() => metadata.SetPlayerGameMode(WorldGameMode.Creative));
        Assert.Throws<WorldEditException>(() => metadata.SetPlayerHealth(10));
        Assert.Throws<WorldEditException>(() => metadata.SetPlayerFoodLevel(10));
        Assert.Throws<WorldEditException>(() => metadata.SetPlayerFoodSaturation(1));
        Assert.Throws<WorldEditException>(() => metadata.SetPlayerXpLevel(10));
        Assert.False(metadata.HasPendingChanges);

        // 缺少 LevelName 字符串标签时无法改名，但不影响其它可编辑字段。
        NbtCompound noNameRoot = new();
        NbtCompound noNameData = new();
        noNameData.SetLong("LastPlayed", 0L);
        noNameRoot.SetCompound("Data", noNameData);
        string noNameDir = Path.Combine(_root, "saves", "NoNameWorld");
        WriteNbt(Path.Combine(noNameDir, "level.dat"), noNameRoot, gzip: true);
        WorldMetadata noName = WorldMetadata.Load(noNameDir);
        Assert.Null(noName.LevelName);
        Assert.Equal("NoNameWorld", noName.DisplayName);
        Assert.False(noName.CanEditLevelName);
        Assert.Throws<WorldEditException>(() => noName.SetLevelName("新名字"));
        Assert.False(noName.HasPendingChanges);

        WorldSaveResult saved = noName.Save();
        Assert.False(saved.Changed);
        Assert.Empty(saved.WrittenFiles);
    }

    [Fact]
    public void Edit_PlayerWithoutGameModeTag_StillAllowsOtherPlayerFields()
    {
        string worldDir = Path.Combine(_root, "saves", "PlayerNoMode");
        NbtCompound data = new();
        data.SetString("LevelName", "无模式玩家");
        data.SetLong("LastPlayed", 0L);
        NbtCompound player = new();
        player.SetFloat("Health", 20.0f);
        player.SetInt("foodLevel", 20);
        data.SetCompound("Player", player);
        NbtCompound root = new();
        root.SetCompound("Data", data);
        WriteNbt(Path.Combine(worldDir, "level.dat"), root, gzip: true);

        WorldMetadata metadata = WorldMetadata.Load(worldDir);

        Assert.Null(metadata.Player!.GameMode);
        Assert.False(metadata.CanEditPlayerGameMode);
        Assert.True(metadata.CanEditPlayerHealth);
        Assert.Throws<WorldEditException>(() => metadata.SetPlayerGameMode(WorldGameMode.Creative));
        Assert.Throws<WorldEditException>(() => metadata.SetPlayerFoodSaturation(1));
        Assert.Throws<WorldEditException>(() => metadata.SetPlayerXpLevel(1));

        metadata.SetPlayerHealth(19.0);
        Assert.True(metadata.HasPendingChanges);
        Assert.Equal(19.0f, metadata.Player.Health!.Value, 5);
        metadata.Save();
        Assert.Equal(19.0f, WorldMetadata.Load(worldDir).Player!.Health!.Value, 5);
    }

    [Fact]
    public void Edit_ArgumentValidation_RejectsInvalidValuesWithoutDirtyingState()
    {
        LegacyWorld world = CreateLegacyWorld();
        WorldMetadata metadata = WorldMetadata.Load(world.Directory);

        Assert.ThrowsAny<ArgumentException>(() => metadata.SetLevelName(""));
        Assert.ThrowsAny<ArgumentException>(() => metadata.SetLevelName("   "));
        Assert.Throws<ArgumentOutOfRangeException>(() => metadata.SetDifficulty((WorldDifficulty)9));
        Assert.Throws<ArgumentOutOfRangeException>(() => metadata.SetPlayerGameMode((WorldGameMode)9));
        Assert.Throws<ArgumentOutOfRangeException>(() => metadata.SetPlayerHealth(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => metadata.SetPlayerHealth(double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => metadata.SetPlayerHealth(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => metadata.SetPlayerFoodLevel(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => metadata.SetPlayerFoodSaturation(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => metadata.SetPlayerFoodSaturation(-0.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => metadata.SetPlayerXpLevel(-1));
        Assert.False(metadata.HasPendingChanges);

        Assert.ThrowsAny<ArgumentException>(() => WorldMetadata.Load(" "));
        Assert.Throws<WorldMetadataException>(() => WorldMetadata.Load(Path.Combine(_root, "does-not-exist")));
    }

    [Fact]
    public void Save_SerializesAllDirtyFilesBeforeTouchingDisk()
    {
        LegacyWorld world = CreateLegacyWorld();
        WorldMetadata metadata = WorldMetadata.Load(world.Directory);

        // 30000 个中文字符的 MUTF-8 编码约 90KB，超过 NBT 字符串 65535 字节上限，序列化必然失败。
        metadata.SetLevelName(new string('中', 30_000));
        metadata.SetPlayerXpLevel(99);

        Assert.Throws<NbtFormatException>(() => metadata.Save());

        // 序列化阶段就失败：磁盘文件完全没动，也没有生成备份或临时文件。
        Assert.Equal(world.OriginalLevelBytes, File.ReadAllBytes(world.LevelDat));
        Assert.Equal(world.OriginalPlayerBytes, File.ReadAllBytes(world.PlayerDat));
        Assert.False(File.Exists(world.LevelDat + "_old"));
        Assert.False(File.Exists(world.PlayerDat + "_old"));
        Assert.Equal(new[] { world.LevelDat }, Directory.GetFiles(world.Directory));
        Assert.DoesNotContain(Directory.GetFiles(world.Directory, "*", SearchOption.AllDirectories), f => f.Contains(".mofu-tmp-"));
        Assert.True(metadata.HasPendingChanges);

        // 修正后重试可以完整落盘。
        metadata.SetLevelName("恢复");
        WorldSaveResult result = metadata.Save();
        Assert.Equal(new[] { world.LevelDat, world.PlayerDat }, result.WrittenFiles);
        Assert.Equal("恢复", WorldMetadata.Load(world.Directory).DisplayName);
        Assert.Equal(99, WorldMetadata.Load(world.Directory).Player!.XpLevel);
    }

    [Fact]
    public void WorldLock_InProcessSemantics_AndSaveWhileHoldingLock()
    {
        LegacyWorld world = CreateLegacyWorld();
        WorldMetadata metadata = WorldMetadata.Load(world.Directory);

        Assert.False(WorldLock.IsLocked(world.Directory));
        Assert.False(WorldLock.IsHeldByCurrentProcess(world.Directory));
        // 只读探测不应创建 session.lock。
        Assert.False(File.Exists(Path.Combine(world.Directory, "session.lock")));

        using (WorldLock? held = WorldLock.TryAcquire(world.Directory))
        {
            Assert.NotNull(held);
            Assert.True(WorldLock.IsLocked(world.Directory));
            Assert.True(WorldLock.IsHeldByCurrentProcess(world.Directory));
            // 本进程持有时不算「被其他进程锁定」，编辑页可以正常保存。
            Assert.False(WorldLock.IsLockedByOtherProcess(world.Directory));
            Assert.Null(WorldLock.TryAcquire(world.Directory));
            Assert.Equal(Path.Combine(world.Directory, "session.lock"), held!.LockFilePath);
            Assert.True(File.Exists(held.LockFilePath));

            metadata.SetLevelName("持锁保存");
            WorldSaveResult result = metadata.Save();
            Assert.Equal(new[] { world.LevelDat }, result.WrittenFiles);
            Assert.Equal("持锁保存", WorldMetadata.Load(world.Directory).DisplayName);
        }

        Assert.False(WorldLock.IsLocked(world.Directory));
        Assert.False(WorldLock.IsHeldByCurrentProcess(world.Directory));
        using (WorldLock? again = WorldLock.TryAcquire(world.Directory))
        {
            Assert.NotNull(again);
        }

        Assert.Throws<DirectoryNotFoundException>(() => WorldLock.TryAcquire(Path.Combine(_root, "missing-world")));
        Assert.False(WorldLock.IsLocked(Path.Combine(_root, "missing-world")));
    }

    [Fact]
    public void Save_RefusesWhenLockedByAnotherHandle_OnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            // Unix 的 fcntl 记录锁在同一进程内不互斥，无法在单测进程里可靠模拟「另一个持锁进程」。
            return;
        }

        LegacyWorld world = CreateLegacyWorld();
        WorldMetadata metadata = WorldMetadata.Load(world.Directory);
        string lockPath = Path.Combine(world.Directory, "session.lock");
        using (FileStream external = new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            external.Lock(0, 1);
            try
            {
                Assert.True(WorldLock.IsLocked(world.Directory));
                Assert.True(WorldLock.IsLockedByOtherProcess(world.Directory));
                Assert.Null(WorldLock.TryAcquire(world.Directory));

                metadata.SetLevelName("不应写入");
                Assert.Throws<WorldLockedException>(() => metadata.Save());
                Assert.True(metadata.HasPendingChanges);
                Assert.Equal(world.OriginalLevelBytes, File.ReadAllBytes(world.LevelDat));
                Assert.False(File.Exists(world.LevelDat + "_old"));
            }
            finally
            {
                external.Unlock(0, 1);
            }
        }

        // 外部锁释放后，同一份内存修改可以正常保存。
        Assert.False(WorldLock.IsLocked(world.Directory));
        WorldSaveResult result = metadata.Save();
        Assert.Equal(new[] { world.LevelDat }, result.WrittenFiles);
        Assert.Equal("不应写入", WorldMetadata.Load(world.Directory).DisplayName);
    }

    [Fact]
    public void WorldCatalog_Scan_ReportsValidWorldsByLastPlayed_AndIsolatesBrokenOnes()
    {
        string saves = Path.Combine(_root, "saves");
        Directory.CreateDirectory(saves);

        LegacyWorld older = CreateLegacyWorld("Alpha", withIcon: true);
        // 让 Alpha 的 LastPlayed 更早。
        NbtCompound olderRoot = NbtCodec.ReadFile(older.LevelDat).Root;
        olderRoot.GetCompound("Data")!.SetLong("LastPlayed", 1_000L);
        NbtCodec.WriteFile(older.LevelDat, new NbtFile(olderRoot), gzip: true);

        // Beta 由 CreateModernWorld 创建在 _root/saves 下，这里另外建一个 LastPlayed 更晚的存档到 catalog/saves。
        string betaDir = Path.Combine(saves, "Beta");
        NbtCompound betaData = new();
        betaData.SetString("LevelName", "Beta 世界");
        betaData.SetLong("LastPlayed", 2_000L);
        NbtCompound betaRoot = new();
        betaRoot.SetCompound("Data", betaData);
        WriteNbt(Path.Combine(betaDir, "level.dat"), betaRoot, gzip: true);

        // 损坏的 level.dat。
        string brokenDir = Path.Combine(saves, "Broken");
        Directory.CreateDirectory(brokenDir);
        File.WriteAllText(Path.Combine(brokenDir, "level.dat"), "not an nbt file");
        // 缺少 level.dat 的空目录。
        Directory.CreateDirectory(Path.Combine(saves, "EmptyFolder"));
        // level.dat 合法但缺少 Data。
        string noDataDir = Path.Combine(saves, "NoData");
        NbtCompound noDataRoot = new();
        noDataRoot.SetString("Other", "x");
        WriteNbt(Path.Combine(noDataDir, "level.dat"), noDataRoot, gzip: true);
        // saves 根下的普通文件不算存档。
        File.WriteAllText(Path.Combine(saves, "notes.txt"), "ignore me");

        IReadOnlyList<WorldCatalogEntry> entries = WorldCatalog.Scan(saves);

        Assert.Equal(5, entries.Count);
        Assert.Equal(new[] { "Beta", "Alpha" }, entries.Where(e => e.IsValid).Select(e => e.FolderName).ToArray());
        Assert.Equal("Beta 世界", entries[0].Metadata!.DisplayName);
        Assert.Equal("我的世界 测试", entries[1].Metadata!.DisplayName);
        Assert.Equal(betaDir, entries[0].DirectoryPath);

        WorldCatalogEntry[] invalid = entries.Where(e => !e.IsValid).ToArray();
        Assert.Equal(new[] { "Broken", "EmptyFolder", "NoData" }, invalid.Select(e => e.FolderName).ToArray());
        Assert.All(invalid, entry =>
        {
            Assert.Null(entry.Metadata);
            Assert.False(string.IsNullOrWhiteSpace(entry.Error));
        });
        Assert.Contains("Data", invalid.Single(e => e.FolderName == "NoData").Error);

        // 不存在的目录 / 空路径返回空列表。
        Assert.Empty(WorldCatalog.Scan(Path.Combine(_root, "no-such-saves")));
        Assert.Empty(WorldCatalog.Scan(""));
        Assert.Empty(WorldCatalog.ScanAll([null, "", Path.Combine(_root, "missing")]));

        // ScanAll 按传入顺序追加多个 saves 根（实例隔离目录 + 共享目录），不存在的根被忽略；不做去重。
        Assert.Equal(5, WorldCatalog.ScanAll([Path.Combine(_root, "missing"), saves]).Count);
        Assert.Equal(entries.Count * 2, WorldCatalog.ScanAll([saves, saves]).Count);
    }

    [Fact]
    public void TryLoad_AndLoad_ReportBrokenWorldsConsistently()
    {
        string saves = Path.Combine(_root, "tryload");
        string brokenDir = Path.Combine(saves, "Broken");
        Directory.CreateDirectory(brokenDir);
        File.WriteAllText(Path.Combine(brokenDir, "level.dat"), "garbage");
        string emptyDir = Path.Combine(saves, "Empty");
        Directory.CreateDirectory(emptyDir);

        Assert.False(WorldMetadata.TryLoad(brokenDir, out WorldMetadata? brokenMeta, out string? brokenError));
        Assert.Null(brokenMeta);
        Assert.False(string.IsNullOrWhiteSpace(brokenError));
        WorldMetadataException broken = Assert.Throws<WorldMetadataException>(() => WorldMetadata.Load(brokenDir));
        Assert.IsType<NbtFormatException>(broken.InnerException);

        Assert.False(WorldMetadata.TryLoad(emptyDir, out WorldMetadata? emptyMeta, out string? emptyError));
        Assert.Null(emptyMeta);
        Assert.Contains("level.dat", emptyError);
        Assert.Throws<WorldMetadataException>(() => WorldMetadata.Load(emptyDir));

        LegacyWorld valid = CreateLegacyWorld("GoodWorld");
        Assert.True(WorldMetadata.TryLoad(valid.Directory, out WorldMetadata? good, out string? error));
        Assert.Null(error);
        Assert.Equal("GoodWorld", good!.FolderName);
    }
}
