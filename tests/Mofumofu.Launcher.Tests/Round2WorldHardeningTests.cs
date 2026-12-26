using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using MofuCore.Worlds;
using Mofumofu.Launcher.Services.Worlds;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第二轮存档加固回归（2026-12）：ZIP 炸弹上限（条目数 / 声明解压体积 / 单条目与整体压缩比 / 实际流式预算）、
/// 不安全文件名与大小写冲突、多顶层存档歧义、联接点不跟随（备份 / 导出 / 删除）、导出目标位于存档目录内、
/// 备份目标名被同名文件占用。每个用例都验证拒绝后暂存目录被清理、saves 里已有的存档原封不动。
/// </summary>
public sealed class Round2WorldHardeningTests : IDisposable
{
    // 与 WorldManagement 里的 L.T 回退文案保持一致；本地化 JSON 补上这些键后 L.T 会返回对应语言的译文，断言仍然成立。
    private const string TooManyEntriesFallback = "ZIP 条目数量过多（{0} 个，上限 {1} 个），已拒绝导入（疑似压缩炸弹）";
    private const string EntryTooLargeFallback = "ZIP 条目「{0}」解压后过大（{1} 字节，上限 {2} 字节），已拒绝导入（疑似压缩炸弹）";
    private const string TooLargeFallback = "ZIP 解压后的总大小过大（{0} 字节，上限 {1} 字节），已拒绝导入（疑似压缩炸弹）";
    private const string SuspiciousCompressionFallback = "ZIP 压缩比异常（{0}：解压后 {1} 字节 / 压缩后 {2} 字节，上限 {3}:1），已拒绝导入（疑似压缩炸弹）";
    private const string UnsafeNameFallback = "ZIP 包含不安全的文件名（以点或空格结尾，或为系统保留设备名）：「{0}」";
    private const string ConflictFallback = "ZIP 内存在重复或冲突的条目（大小写不同，或同名文件与文件夹冲突）：「{0}」";
    private const string AmbiguousFallback = "ZIP 内包含多个顶层存档文件夹（{0}），无法确定要导入哪一个";

    private readonly string _root;

    public Round2WorldHardeningTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "world-round2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ────────────────────────────── 夹具 ──────────────────────────────

    private static void AddEntry(ZipArchive archive, string name, byte[] content, CompressionLevel level = CompressionLevel.Optimal)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, level);
        using Stream stream = entry.Open();
        stream.Write(content, 0, content.Length);
    }

    private static void AddEntryFromFile(ZipArchive archive, string name, string sourcePath)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using Stream input = File.OpenRead(sourcePath);
        using Stream output = entry.Open();
        input.CopyTo(output);
    }

    /// <summary>在独立场景目录里创建 saves 与一个已有存档 KeepMe（含 region/keep.mca 标记文件），返回快照。</summary>
    private string CreateSavesWithExistingWorld(
        string scenario,
        out string existingWorld,
        out string markerPath,
        out byte[] levelBefore,
        out byte[] markerBefore)
    {
        string saves = Path.Combine(_root, scenario, "saves");
        Directory.CreateDirectory(saves);
        existingWorld = WorldTestData.WriteWorld(saves, "KeepMe", "Keep Me", lastPlayedMs: WorldTestData.UnixMs(2026, 12, 1, 10, 0));
        markerPath = Path.Combine(existingWorld, "region", "keep.mca");
        Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
        markerBefore = [9, 8, 7, 6];
        File.WriteAllBytes(markerPath, markerBefore);
        levelBefore = File.ReadAllBytes(Path.Combine(existingWorld, "level.dat"));
        return saves;
    }

    /// <summary>断言：saves 里仍然只有 KeepMe 且内容未变；saves 的父目录没有残留 .mofumofu-world-import-* 暂存目录。</summary>
    private static void AssertOnlyExistingSaveUntouched(
        string saves,
        string existingWorld,
        string markerPath,
        byte[] levelBefore,
        byte[] markerBefore)
    {
        Assert.Equal(new[] { "KeepMe" }, Directory.GetDirectories(saves).Select(Path.GetFileName).ToArray());
        Assert.Equal(levelBefore, File.ReadAllBytes(Path.Combine(existingWorld, "level.dat")));
        Assert.Equal(markerBefore, File.ReadAllBytes(markerPath));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(saves)!, ".mofumofu-world-import-*"));
    }

    private static string AssertRejected(string zipPath, string saves, string expectedMessage)
    {
        WorldImportException ex = Assert.Throws<WorldImportException>(() => WorldManagement.ImportZip(zipPath, saves));
        Assert.Equal(expectedMessage, ex.Message);
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(saves)!, ".mofumofu-world-import-*"));
        return ex.Message;
    }

    private static string AssertRejectedWithLimits(string zipPath, string saves, WorldImportLimits limits, string expectedMessage)
    {
        WorldImportException ex = Assert.Throws<WorldImportException>(() => WorldManagement.ImportZip(zipPath, saves, limits));
        Assert.Equal(expectedMessage, ex.Message);
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(saves)!, ".mofumofu-world-import-*"));
        return ex.Message;
    }

    /// <summary>
    /// 篡改 ZIP 里每个条目的“声明的解压后大小”（本地文件头 +22、中央目录 +24），用来构造“声明巨大 / 声明缩水”的归档；
    /// 可选同时改写“声明的压缩后大小”（本地文件头 +18、中央目录 +20），让单条目压缩比预检通过、专门验证后续的总量上限。
    /// 只用于 payload 里不含 PK 签名的 stored 条目，避免误改数据区。
    /// </summary>
    private static void ForgeDeclaredUncompressedSize(string zipPath, uint declaredSize, uint? declaredCompressedSize = null)
    {
        byte[] bytes = File.ReadAllBytes(zipPath);
        int patched = 0;
        for (int i = 0; i + 4 <= bytes.Length; i++)
        {
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4b && bytes[i + 2] == 0x03 && bytes[i + 3] == 0x04)
            {
                if (declaredCompressedSize is { } localCompressed) BitConverter.GetBytes(localCompressed).CopyTo(bytes, i + 18);
                BitConverter.GetBytes(declaredSize).CopyTo(bytes, i + 22);
                patched++;
            }
            else if (bytes[i] == 0x50 && bytes[i + 1] == 0x4b && bytes[i + 2] == 0x01 && bytes[i + 3] == 0x02)
            {
                if (declaredCompressedSize is { } centralCompressed) BitConverter.GetBytes(centralCompressed).CopyTo(bytes, i + 20);
                BitConverter.GetBytes(declaredSize).CopyTo(bytes, i + 24);
                patched++;
            }
        }

        Assert.True(patched >= 2, "应至少改写一个条目的本地文件头与中央目录声明大小");
        File.WriteAllBytes(zipPath, bytes);
    }

    /// <summary>创建目录联接点（Windows 用 mklink /J，无需管理员权限；其它平台用符号链接）。宿主不允许时返回 null。</summary>
    private static string? TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using Process process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                })!;
                process.StandardOutput.ReadToEnd();
                process.StandardError.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode != 0 || !Directory.Exists(linkPath)) return null;
                return linkPath;
            }

            Directory.CreateSymbolicLink(linkPath, targetPath);
            return Directory.Exists(linkPath) ? linkPath : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static void TryRemoveLink(string? linkPath)
    {
        if (string.IsNullOrEmpty(linkPath) || !Directory.Exists(linkPath)) return;
        try
        {
            Directory.Delete(linkPath, recursive: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ────────────────────────────── 1. 上限常量 ──────────────────────────────

    [Fact]
    public void DefaultZipImportLimitsAreConstantAndConsistentWithLargeModdedWorlds()
    {
        Assert.Equal(100_000, WorldManagement.MaxZipEntryCount);
        Assert.Equal(64L * 1024 * 1024 * 1024, WorldManagement.MaxZipTotalUncompressedBytes);
        Assert.Equal(32L * 1024 * 1024 * 1024, WorldManagement.MaxZipEntryUncompressedBytes);
        Assert.Equal(200, WorldManagement.MaxZipCompressionRatio);
        Assert.Equal(50, WorldManagement.MaxZipTotalCompressionRatio);
        Assert.Equal(16L * 1024, WorldManagement.ZipCompressionRatioMinEntryBytes);
        Assert.Equal(256L * 1024 * 1024, WorldManagement.ZipCompressionRatioMinTotalBytes);

        // 合法的“数 GB 级”大型整合包存档必须远低于总上限；阈值关系自洽。
        Assert.True(WorldManagement.MaxZipTotalUncompressedBytes >= 8L * 1024 * 1024 * 1024);
        Assert.True(WorldManagement.MaxZipEntryUncompressedBytes < WorldManagement.MaxZipTotalUncompressedBytes);
        Assert.True(WorldManagement.ZipCompressionRatioMinEntryBytes < WorldManagement.ZipCompressionRatioMinTotalBytes);
        Assert.True(WorldManagement.ZipCompressionRatioMinTotalBytes < WorldManagement.MaxZipTotalUncompressedBytes);
        Assert.True(WorldManagement.MaxZipTotalCompressionRatio < WorldManagement.MaxZipCompressionRatio);
    }

    // ────────────────────────────── 2. 默认上限：单条目压缩比（8 MiB 零填充炸弹） ──────────────────────────────

    [Fact]
    public void ImportZipRejectsHighlyCompressibleLargeEntryByDefaultAndCleansUp()
    {
        string saves = CreateSavesWithExistingWorld("ratio", out string existingWorld, out string markerPath, out byte[] levelBefore, out byte[] markerBefore);
        string sourceWorld = WorldTestData.WriteWorld(Path.Combine(_root, "ratio", "src"), "Bomb", "Bomb");
        byte[] levelBytes = File.ReadAllBytes(Path.Combine(sourceWorld, "level.dat"));
        string zipPath = Path.Combine(_root, "ratio", "eight-megabyte-bomb.zip");
        byte[] zeros = new byte[8 * 1024 * 1024];
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddEntry(archive, "level.dat", levelBytes);
            AddEntry(archive, "region/r.0.0.mca", zeros, CompressionLevel.Optimal);
        }

        Assert.True(new FileInfo(zipPath).Length < 128 * 1024, "8 MiB 零填充应被压成极小的 ZIP（典型炸弹特征）");
        long compressed;
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            ZipArchiveEntry bomb = archive.Entries.Single(entry => entry.FullName == "region/r.0.0.mca");
            Assert.Equal(zeros.Length, bomb.Length);
            compressed = bomb.CompressedLength;
            Assert.True((decimal)bomb.Length > (decimal)compressed * WorldManagement.MaxZipCompressionRatio, "样本压缩比应高于默认上限");
        }

        string expected = L.T("Instances.Worlds.Import.SuspiciousCompression", SuspiciousCompressionFallback,
            "region/r.0.0.mca", (long)zeros.Length, compressed, WorldManagement.MaxZipCompressionRatio);
        AssertRejected(zipPath, saves, expected);
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);
        Assert.False(File.Exists(Path.Combine(saves, "eight-megabyte-bomb", "region", "r.0.0.mca")));
    }

    // ────────────────────────────── 3. 默认上限：条目数（100,001 个条目） ──────────────────────────────

    [Fact]
    public void ImportZipRejectsTooManyEntriesByDefaultAndCleansUp()
    {
        string saves = CreateSavesWithExistingWorld("entries", out string existingWorld, out string markerPath, out byte[] levelBefore, out byte[] markerBefore);
        string sourceWorld = WorldTestData.WriteWorld(Path.Combine(_root, "entries", "src"), "Pad", "Pad");
        byte[] levelBytes = File.ReadAllBytes(Path.Combine(sourceWorld, "level.dat"));
        string zipPath = Path.Combine(_root, "entries", "many-entries.zip");
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddEntry(archive, "level.dat", levelBytes);
            // level.dat + MaxZipEntryCount 个空条目 = MaxZipEntryCount + 1 个条目，刚好越过上限。
            for (int i = 0; i < WorldManagement.MaxZipEntryCount; i++)
            {
                archive.CreateEntry($"data/p{i:D6}.bin");
            }
        }

        int totalEntries = WorldManagement.MaxZipEntryCount + 1;
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            Assert.Equal(totalEntries, archive.Entries.Count);
        }

        string expected = L.T("Instances.Worlds.Import.TooManyEntries", TooManyEntriesFallback,
            totalEntries, WorldManagement.MaxZipEntryCount);
        AssertRejected(zipPath, saves, expected);
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);
    }

    // ────────────────────────────── 4. 默认上限：伪造声明总大小 68 GiB（不与 4 GiB 以上真实数据） ──────────────────────────────

    [Fact]
    public void ImportZipRejectsDeclaredTotalSizeOverDefaultLimitBeforeExtractingAnything()
    {
        string saves = CreateSavesWithExistingWorld("forged-total", out string existingWorld, out string markerPath, out byte[] levelBefore, out byte[] markerBefore);
        string zipPath = Path.Combine(_root, "forged-total", "forged-68gib.zip");
        byte[] tiny = [11, 22, 33, 44, 55, 66, 77, 88];
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            for (int i = 0; i < 17; i++)
            {
                AddEntry(archive, $"big{i}.bin", tiny, CompressionLevel.NoCompression);
            }
        }

        // 每个条目只声明 4 GiB - 256（低于单条目 32 GiB 上限），17 个合计约 68 GiB > 64 GiB 总上限；
        // 同时把声明的压缩后大小改成 1 GiB，使单条目压缩比 ≈ 4:1 通过 200:1 预检，专门验证总量上限先于解压生效。
        ForgeDeclaredUncompressedSize(zipPath, 0xFFFFFF00u, 0x40000000u);
        long declaredTotal;
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            declaredTotal = archive.Entries.Sum(entry => entry.Length);
            Assert.All(archive.Entries, entry =>
            {
                Assert.True(entry.Length < WorldManagement.MaxZipEntryUncompressedBytes);
                Assert.True((decimal)entry.Length <= (decimal)entry.CompressedLength * WorldManagement.MaxZipCompressionRatio);
            });
        }

        Assert.True(declaredTotal > WorldManagement.MaxZipTotalUncompressedBytes);
        Assert.True(new FileInfo(zipPath).Length < 16 * 1024, "伪造声明的 ZIP 本体应只有几 KB");

        string expected = L.T("Instances.Worlds.Import.TooLarge", TooLargeFallback,
            declaredTotal, WorldManagement.MaxZipTotalUncompressedBytes);
        AssertRejected(zipPath, saves, expected);
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);
    }

    // ────────────────────────────── 5. 注入上限：单条目 / 总量（提前拒绝，不落盘） ──────────────────────────────

    [Fact]
    public void ImportZipEnforcesInjectedEntryAndTotalLimitsForHonestAndForgedArchives()
    {
        string saves = CreateSavesWithExistingWorld("injected", out string existingWorld, out string markerPath, out byte[] levelBefore, out byte[] markerBefore);

        // 1) 单条目上限（注入 1 GiB）：伪造声明 2 GiB 的单个条目，预检阶段即拒绝。
        string entryZip = Path.Combine(_root, "injected", "entry-over.zip");
        using (ZipArchive archive = ZipFile.Open(entryZip, ZipArchiveMode.Create))
        {
            AddEntry(archive, "big.bin", [1, 2, 3, 4, 5, 6, 7, 8], CompressionLevel.NoCompression);
        }

        ForgeDeclaredUncompressedSize(entryZip, 2u * 1024 * 1024 * 1024);
        long declaredEntry;
        using (ZipArchive archive = ZipFile.OpenRead(entryZip)) declaredEntry = archive.Entries.Single().Length;
        WorldImportLimits entryLimits = new()
        {
            MaxEntryUncompressedBytes = 1L * 1024 * 1024 * 1024,
            MaxTotalUncompressedBytes = 8L * 1024 * 1024 * 1024,
        };
        string expectedEntry = L.T("Instances.Worlds.Import.EntryTooLarge", EntryTooLargeFallback,
            "big.bin", declaredEntry, entryLimits.MaxEntryUncompressedBytes);
        AssertRejectedWithLimits(entryZip, saves, entryLimits, expectedEntry);
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);

        // 2) 总大小上限（注入 1 MiB）：3 个 600 KiB 的 stored 条目（单条未超 1 MiB、压缩比 ≈ 1:1）合计约 1.8 MB 被拒。
        string totalZip = Path.Combine(_root, "injected", "total-over.zip");
        byte[] chunk = new byte[600 * 1024];
        for (int i = 0; i < chunk.Length; i++) chunk[i] = (byte)(i * 131 + 17);
        using (ZipArchive archive = ZipFile.Open(totalZip, ZipArchiveMode.Create))
        {
            for (int i = 0; i < 3; i++) AddEntry(archive, $"region/r.{i}.0.mca", chunk, CompressionLevel.NoCompression);
        }

        WorldImportLimits totalLimits = new()
        {
            MaxEntryUncompressedBytes = 1L * 1024 * 1024,
            MaxTotalUncompressedBytes = 1L * 1024 * 1024,
        };
        string expectedTotal = L.T("Instances.Worlds.Import.TooLarge", TooLargeFallback,
            3L * chunk.Length, totalLimits.MaxTotalUncompressedBytes);
        AssertRejectedWithLimits(totalZip, saves, totalLimits, expectedTotal);
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);
    }

    // ────────────────────────────── 6. 实际解压字节预算：流式读出超过单条目 / 总量上限时立即中止并清理 ──────────────────────────────

    [Fact]
    public void StreamingBudgetEnforcesPerEntryAndTotalLimitsOnActualBytes()
    {
        byte[] payload = new byte[4096];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 31 + 7);

        // 单条目预算：流实际给出 4096 字节、上限 4000 → 在写入本次超限块前抛 EntryTooLarge（已写字节不超过上限）。
        WorldImportLimits entryLimits = new()
        {
            MaxEntryUncompressedBytes = 4000,
            MaxTotalUncompressedBytes = 8L * 1024 * 1024,
        };
        using (MemoryStream input = new(payload))
        using (MemoryStream output = new())
        {
            WorldImportException ex = Assert.Throws<WorldImportException>(() =>
                WorldManagement.CopyEntryWithBudget(input, output, "payload.bin", entryLimits, writtenBefore: 0));
            Assert.Equal(L.T("Instances.Worlds.Import.EntryTooLarge", EntryTooLargeFallback,
                "payload.bin", (long)payload.Length, entryLimits.MaxEntryUncompressedBytes), ex.Message);
            Assert.True(output.Length <= entryLimits.MaxEntryUncompressedBytes, "超限块不应写入输出");
        }

        // 总量预算：已有 999,001 字节，再读 1000 字节即越过 1,000,000 上限 → 在写入该块前按累计实际字节抛 TooLarge。
        byte[] tail = new byte[1000];
        WorldImportLimits totalLimits = new()
        {
            MaxEntryUncompressedBytes = 8L * 1024 * 1024,
            MaxTotalUncompressedBytes = 1_000_000,
        };
        using (MemoryStream input = new(tail))
        using (MemoryStream output = new())
        {
            WorldImportException ex = Assert.Throws<WorldImportException>(() =>
                WorldManagement.CopyEntryWithBudget(input, output, "tail.bin", totalLimits, writtenBefore: 999_001));
            Assert.Equal(L.T("Instances.Worlds.Import.TooLarge", TooLargeFallback,
                1_000_001L, totalLimits.MaxTotalUncompressedBytes), ex.Message);
            Assert.Equal(0L, output.Length);
        }

        // 未超限的同一流应完整写入并返回实际字节数。
        using (MemoryStream input = new(payload))
        using (MemoryStream output = new())
        {
            long written = WorldManagement.CopyEntryWithBudget(input, output, "payload.bin", totalLimits, writtenBefore: 0);
            Assert.Equal(payload.Length, written);
            Assert.Equal(payload, output.ToArray());
        }
    }

    // Windows/.NET 对缩水声明的 stored 条目会读出超过声明值的实际字节，必须由第二遍实际字节记账拦截。
    // Linux 实现按声明长度截断，无法在本地复现该读取行为；跨平台的字节记账语义由上面的流式 helper 测试直接覆盖。
    [Fact]
    public void ImportZipStreamingBudgetCatchesStoredEntryWithUnderstatedDeclaredSize()
    {
        if (!OperatingSystem.IsWindows()) return;
        string saves = CreateSavesWithExistingWorld("streaming", out string existingWorld, out string markerPath, out byte[] levelBefore, out byte[] markerBefore);
        string zipPath = Path.Combine(_root, "streaming", "understated.zip");
        byte[] payload = new byte[1024 * 1024];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 31 + 7);
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddEntry(archive, "payload.bin", payload, CompressionLevel.NoCompression); // stored：ZIP 内嵌 1 MiB 原始数据
        }

        // 把“声明的解压后大小”改成 100 字节：条目数 / 单条目 / 总量 / 压缩比预检全部通过，
        // 但 .NET 读取 stored 条目时仍按实际数据读出 1 MiB —— 只有第二遍按实际读出字节记账才能拦住。
        ForgeDeclaredUncompressedSize(zipPath, 100);
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            Assert.Equal(100, archive.Entries.Single().Length);
        }

        WorldImportLimits limits = new()
        {
            MaxEntryUncompressedBytes = payload.Length - 1,
            MaxTotalUncompressedBytes = 8L * 1024 * 1024,
            // 抬高阈值让预检不因“声明 100 字节 / 压缩后 1 MiB”的比值失配而提前命中，专门验证实际读出字节的限额。
            CompressionRatioMinEntryBytes = 4L * 1024 * 1024,
        };
        string expected = L.T("Instances.Worlds.Import.EntryTooLarge", EntryTooLargeFallback,
            "payload.bin", (long)payload.Length, limits.MaxEntryUncompressedBytes);
        AssertRejectedWithLimits(zipPath, saves, limits, expected);
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);
        Assert.False(File.Exists(Path.Combine(saves, "understated", "payload.bin")));
    }

    // ────────────────────────────── 7. 默认上限：拆分小条目的整体压缩比（17,500 × 15 KiB 零填充，均低于 16 KiB 单条目阈值） ──────────────────────────────

    [Fact]
    public void ImportZipRejectsSuspiciousArchiveWideCompressionRatioFromManySmallEntries()
    {
        string saves = CreateSavesWithExistingWorld("total-ratio", out string existingWorld, out string markerPath, out byte[] levelBefore, out byte[] markerBefore);
        string zipPath = Path.Combine(_root, "total-ratio", "many-small-zeros.zip");
        byte[] smallZeros = new byte[15 * 1024];
        const int count = 17_500;
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            for (int i = 0; i < count; i++)
            {
                AddEntry(archive, $"data/z{i:D5}.bin", smallZeros, CompressionLevel.Optimal);
            }
        }

        long declaredTotal = (long)count * smallZeros.Length;
        long zipLength = new FileInfo(zipPath).Length;
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            Assert.Equal(count, archive.Entries.Count);
            // 每个条目都低于单条目压缩比检查阈值，单条目规则不会命中；只能靠整体压缩比兜底。
            Assert.All(archive.Entries, entry =>
            {
                Assert.True(entry.Length < WorldManagement.ZipCompressionRatioMinEntryBytes);
                Assert.Equal(smallZeros.Length, entry.Length);
            });
        }

        Assert.True(declaredTotal >= WorldManagement.ZipCompressionRatioMinTotalBytes, "构造的归档声明总量应达到整体压缩比检查阈值");
        Assert.True((decimal)declaredTotal > (decimal)zipLength * WorldManagement.MaxZipTotalCompressionRatio, "样本整体压缩比应高于默认上限");
        Assert.True(zipLength < 16 * 1024 * 1024, "17,500 个零填充小条目应被压成很小的 ZIP");

        string expected = L.T("Instances.Worlds.Import.SuspiciousCompression", SuspiciousCompressionFallback,
            Path.GetFileName(zipPath), declaredTotal, zipLength, WorldManagement.MaxZipTotalCompressionRatio);
        AssertRejected(zipPath, saves, expected);
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);
    }

    // ────────────────────────────── 8. 不安全文件名：结尾点 / 空格 / 保留设备名 / 空段 ──────────────────────────────

    [Fact]
    public void ImportZipRejectsEntryNamesWithTrailingDotsSpacesOrReservedDeviceNames()
    {
        string saves = CreateSavesWithExistingWorld("names", out string existingWorld, out string markerPath, out byte[] levelBefore, out byte[] markerBefore);
        string sourceWorld = WorldTestData.WriteWorld(Path.Combine(_root, "names", "src"), "Names", "Names");
        byte[] levelBytes = File.ReadAllBytes(Path.Combine(sourceWorld, "level.dat"));

        (string EntryName, string ZipFile)[] cases =
        [
            // Windows 会去掉结尾空格 / 点："region/r.0.0.mca " 实际写到 region/r.0.0.mca，可用来覆盖已解压文件。
            ("region/r.0.0.mca ", "trailing-space.zip"),
            ("region/r.0.0.mca.", "trailing-dot.zip"),
            // 系统保留设备名：即使 .NET 用扩展路径把它当普通文件写出来，游戏 / 资源管理器也无法正常访问。
            ("data/NUL", "reserved-nul.zip"),
            ("data/COM1.txt", "reserved-com1.zip"),
            // 空路径段（a//b）会被折叠成 a/b，绕过按字符串做的重复条目检测。
            ("data//nested.bin", "empty-segment.zip"),
            // Windows 非法文件名字符：.NET 的扩展路径可能真的把 '*' 写进文件名，但游戏 / 资源管理器无法访问。
            ("data/bad*name.txt", "invalid-char.zip"),
        ];
        foreach ((string entryName, string zipFile) in cases)
        {
            string zipPath = Path.Combine(_root, "names", zipFile);
            using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                AddEntry(archive, "level.dat", levelBytes);
                AddEntry(archive, entryName, [1, 2, 3, 4]);
            }

            string expected = L.T("Instances.Worlds.Import.UnsafeName", UnsafeNameFallback, entryName);
            AssertRejected(zipPath, saves, expected);
            AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);
        }
    }

    // ────────────────────────────── 9. 大小写重复条目 / 同名文件与文件夹冲突 ──────────────────────────────

    [Fact]
    public void ImportZipRejectsCaseInsensitiveDuplicatesAndFileDirectoryConflicts()
    {
        string saves = CreateSavesWithExistingWorld("conflict", out string existingWorld, out string markerPath, out byte[] levelBefore, out byte[] markerBefore);
        string sourceWorld = WorldTestData.WriteWorld(Path.Combine(_root, "conflict", "src"), "Conflict", "Conflict");
        byte[] levelBytes = File.ReadAllBytes(Path.Combine(sourceWorld, "level.dat"));
        byte[] regionBytes = [1, 2, 3, 4, 5, 6, 7, 8];

        // 1) 仅大小写不同的重复文件：旧实现按条目顺序后写覆盖先写（Windows），结果依赖压缩包打包顺序。
        string dupZip = Path.Combine(_root, "conflict", "case-duplicate.zip");
        using (ZipArchive archive = ZipFile.Open(dupZip, ZipArchiveMode.Create))
        {
            AddEntry(archive, "level.dat", levelBytes);
            AddEntry(archive, "data/Notes.txt", "first"u8.ToArray());
            AddEntry(archive, "DATA/NOTES.TXT", "second"u8.ToArray());
        }

        AssertRejected(dupZip, saves, L.T("Instances.Worlds.Import.Conflict", ConflictFallback, "DATA/NOTES.TXT"));
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);

        // 2) 关键文件被大小写变体覆盖：level.dat 合法、Level.dat 是垃圾。
        //    旧实现 Windows 上后者覆盖前者，最终误报“level.dat 损坏”；现在直接报重复条目。
        string levelDupZip = Path.Combine(_root, "conflict", "level-duplicate.zip");
        using (ZipArchive archive = ZipFile.Open(levelDupZip, ZipArchiveMode.Create))
        {
            AddEntry(archive, "level.dat", levelBytes);
            AddEntry(archive, "Level.dat", "garbage"u8.ToArray());
        }

        AssertRejected(levelDupZip, saves, L.T("Instances.Worlds.Import.Conflict", ConflictFallback, "Level.dat"));
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);

        // 3) 同名文件与文件夹冲突（文件在前）：旧实现 Directory.CreateDirectory 抛原始 IOException，不是 WorldImportException。
        string fileDirZip = Path.Combine(_root, "conflict", "file-then-dir.zip");
        using (ZipArchive archive = ZipFile.Open(fileDirZip, ZipArchiveMode.Create))
        {
            AddEntry(archive, "level.dat", levelBytes);
            AddEntry(archive, "region", [9, 9]);
            AddEntry(archive, "region/r.0.0.mca", regionBytes);
        }

        AssertRejected(fileDirZip, saves, L.T("Instances.Worlds.Import.Conflict", ConflictFallback, "region/r.0.0.mca"));
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);

        // 3b) 文件在前、显式目录条目在后（region 是文件，随后出现目录条目 region/sub/）：旧实现同样抛原始 IOException。
        string nestedDirZip = Path.Combine(_root, "conflict", "file-then-nested-dir.zip");
        using (ZipArchive archive = ZipFile.Open(nestedDirZip, ZipArchiveMode.Create))
        {
            AddEntry(archive, "level.dat", levelBytes);
            AddEntry(archive, "region", [9, 9]);
            archive.CreateEntry("region/sub/");
        }

        AssertRejected(nestedDirZip, saves, L.T("Instances.Worlds.Import.Conflict", ConflictFallback, "region/sub/"));
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);

        // 4) 同名文件与文件夹冲突（文件夹在先、文件在后）：同样应是清楚的重复 / 冲突错误。
        string dirFileZip = Path.Combine(_root, "conflict", "dir-then-file.zip");
        using (ZipArchive archive = ZipFile.Open(dirFileZip, ZipArchiveMode.Create))
        {
            AddEntry(archive, "level.dat", levelBytes);
            AddEntry(archive, "region/r.0.0.mca", regionBytes);
            AddEntry(archive, "region", [9, 9]);
        }

        AssertRejected(dirFileZip, saves, L.T("Instances.Worlds.Import.Conflict", ConflictFallback, "region"));
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);
    }

    // ────────────────────────────── 10. 多个顶层存档文件夹：不再按字母序悄悄挑第一个 ──────────────────────────────

    [Fact]
    public void ImportZipRejectsMultipleTopLevelWorldFoldersButStillImportsSingleWorldWithSiblingNoise()
    {
        string saves = CreateSavesWithExistingWorld("layout", out string existingWorld, out string markerPath, out byte[] levelBefore, out byte[] markerBefore);
        string alpha = WorldTestData.WriteWorld(Path.Combine(_root, "layout", "alpha-src"), "AlphaFolder", "Alpha Display");
        string beta = WorldTestData.WriteWorld(Path.Combine(_root, "layout", "beta-src"), "BetaFolder", "Beta Display");
        WorldTestData.WriteRegion(alpha);
        WorldTestData.WriteRegion(beta);

        string ambiguousZip = Path.Combine(_root, "layout", "two-worlds.zip");
        using (ZipArchive archive = ZipFile.Open(ambiguousZip, ZipArchiveMode.Create))
        {
            AddEntryFromFile(archive, "Alpha/level.dat", Path.Combine(alpha, "level.dat"));
            AddEntryFromFile(archive, "Alpha/region/r.0.0.mca", Path.Combine(alpha, "region", "r.0.0.mca"));
            AddEntryFromFile(archive, "Beta/level.dat", Path.Combine(beta, "level.dat"));
            AddEntryFromFile(archive, "Beta/region/r.0.0.mca", Path.Combine(beta, "region", "r.0.0.mca"));
        }

        // 旧实现按目录名字母序取第一个，会悄悄把 Alpha 导入并丢掉 Beta。
        string expected = L.T("Instances.Worlds.Import.Ambiguous", AmbiguousFallback, "Alpha, Beta");
        AssertRejected(ambiguousZip, saves, expected);
        AssertOnlyExistingSaveUntouched(saves, existingWorld, markerPath, levelBefore, markerBefore);

        // 只有一个顶层世界文件夹 + 无关兄弟目录（如 macOS 的 __MACOSX）与顶层说明文件：仍应正常导入。
        string noisyZip = Path.Combine(_root, "layout", "single-world-with-noise.zip");
        using (ZipArchive archive = ZipFile.Open(noisyZip, ZipArchiveMode.Create))
        {
            AddEntryFromFile(archive, "OnlyWorld/level.dat", Path.Combine(alpha, "level.dat"));
            AddEntryFromFile(archive, "OnlyWorld/region/r.0.0.mca", Path.Combine(alpha, "region", "r.0.0.mca"));
            AddEntry(archive, "__MACOSX/._OnlyWorld", [0, 1, 2, 3]);
            AddEntry(archive, "readme.txt", "not a world"u8.ToArray());
        }

        string imported = WorldManagement.ImportZip(noisyZip, saves);
        Assert.Equal("OnlyWorld", imported);
        Assert.Equal("Alpha Display", WorldMetadata.Load(Path.Combine(saves, imported)).DisplayName);
        Assert.True(File.Exists(Path.Combine(saves, imported, "region", "r.0.0.mca")));
        Assert.False(Directory.Exists(Path.Combine(saves, imported, "__MACOSX")));
        Assert.False(File.Exists(Path.Combine(saves, imported, "readme.txt")));
    }

    // ────────────────────────────── 11. 备份 / 导出不跟随联接点读取存档外的文件 ──────────────────────────────

    [Fact]
    public void BackupAndExportZipDoNotFollowDirectoryJunctionsOutsideTheWorld()
    {
        string saves = Path.Combine(_root, "junction-backup", "saves");
        Directory.CreateDirectory(saves);
        string world = WorldTestData.WriteWorld(saves, "LinkedWorld", "Linked World");
        WorldTestData.WriteRegion(world);
        string outside = Path.Combine(_root, "junction-backup", "outside");
        Directory.CreateDirectory(outside);
        string secretPath = Path.Combine(outside, "secret.txt");
        File.WriteAllText(secretPath, "top-secret-outside-world");
        File.WriteAllText(Path.Combine(outside, "other.bin"), "outside");
        string? link = TryCreateDirectoryLink(Path.Combine(world, "linked"), outside);
        if (link is null) return;
        try
        {
            string backup = WorldManagement.Backup(world);
            Assert.True(Directory.Exists(backup));
            Assert.True(File.Exists(Path.Combine(backup, "level.dat")));
            Assert.True(File.Exists(Path.Combine(backup, "region", "r.0.0.mca")));
            Assert.False(Directory.Exists(Path.Combine(backup, "linked")), "备份不应跟随联接点");
            Assert.Empty(Directory.GetFiles(backup, "secret.txt", SearchOption.AllDirectories));
            Assert.DoesNotContain(
                Directory.GetFileSystemEntries(backup, "*", SearchOption.AllDirectories),
                entry => entry.Contains("secret", StringComparison.OrdinalIgnoreCase) || entry.Contains("other.bin", StringComparison.OrdinalIgnoreCase));

            string zipPath = Path.Combine(_root, "junction-backup", "export.zip");
            WorldManagement.ExportZip(world, zipPath);
            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                string[] names = archive.Entries.Select(entry => entry.FullName).ToArray();
                Assert.Contains("level.dat", names);
                Assert.Contains("region/r.0.0.mca", names);
                Assert.DoesNotContain(names, name => name.Contains("linked", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(names, name => name.Contains("secret", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(names, name => name.Contains("other.bin", StringComparison.OrdinalIgnoreCase));
            }

            // 存档外的目标目录与文件必须原封不动。
            Assert.Equal("top-secret-outside-world", File.ReadAllText(secretPath));
            Assert.True(File.Exists(Path.Combine(outside, "other.bin")));
            Assert.Equal("outside", File.ReadAllText(Path.Combine(outside, "other.bin")));
        }
        finally
        {
            TryRemoveLink(link);
        }
    }

    // ────────────────────────────── 12. 导出到存档目录内的目标：第二次导出不把第一次的旧归档打进去 ──────────────────────────────

    [Fact]
    public void ExportZipToPathInsideWorldDoesNotEmbedPreviousArchive()
    {
        string saves = Path.Combine(_root, "export-inner", "saves");
        Directory.CreateDirectory(saves);
        string world = WorldTestData.WriteWorld(saves, "InnerExport", "Inner Export");
        WorldTestData.WriteRegion(world);
        string zipPath = Path.Combine(world, "backup.zip");

        WorldManagement.ExportZip(world, zipPath);
        WorldManagement.ExportZip(world, zipPath);

        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            string[] names = archive.Entries.Select(entry => entry.FullName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "level.dat", "region/r.0.0.mca" }, names);
            Assert.DoesNotContain(names, name => name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(names, name => name.Contains(".tmp-", StringComparison.Ordinal));
        }

        // 导出物仍是可正常导入的有效存档。
        string reimportRoot = Path.Combine(_root, "export-inner", "reimport");
        string imported = WorldManagement.ImportZip(zipPath, reimportRoot);
        Assert.Equal("backup", imported);
        Assert.Equal("Inner Export", WorldMetadata.Load(Path.Combine(reimportRoot, imported)).DisplayName);
    }

    // ────────────────────────────── 13. 正常大存档：6 MiB 可压缩文本（压缩比远低于 200:1）仍可导入 ──────────────────────────────

    [Fact]
    public void ImportZipStillImportsLargeCompressibleWorldFilesBelowTheRatioGuard()
    {
        string saves = Path.Combine(_root, "normal-large", "saves");
        Directory.CreateDirectory(saves);
        string world = WorldTestData.WriteWorld(Path.Combine(_root, "normal-large", "src"), "Big Modded World", "Big Modded World");
        WorldTestData.WriteRegion(world);
        StringBuilder builder = new(6 * 1024 * 1024 + 64);
        uint state = 0x12345678u;
        for (int line = 0; builder.Length < 6 * 1024 * 1024; line++)
        {
            state = state * 1664525u + 1013904223u;
            builder.Append("{\"tick\":").Append(line).Append(",\"value\":").Append(state % 1000003u).Append(",\"kind\":\"").Append((state >> 8) % 97u).Append("\"}\n");
        }

        byte[] stats = Encoding.UTF8.GetBytes(builder.ToString());
        string statsDirectory = Path.Combine(world, "data");
        Directory.CreateDirectory(statsDirectory);
        File.WriteAllBytes(Path.Combine(statsDirectory, "stats.json"), stats);

        string zipPath = Path.Combine(_root, "normal-large", "big-world.zip");
        ZipFile.CreateFromDirectory(world, zipPath, CompressionLevel.Optimal, includeBaseDirectory: true);
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            ZipArchiveEntry entry = archive.Entries.Single(e => e.FullName.EndsWith("data/stats.json", StringComparison.Ordinal));
            Assert.Equal(stats.Length, entry.Length);
            Assert.True(entry.Length >= WorldManagement.ZipCompressionRatioMinEntryBytes);
            Assert.True((decimal)entry.Length <= (decimal)entry.CompressedLength * WorldManagement.MaxZipCompressionRatio, "测试样本应低于单条目压缩比上限");
        }

        string imported = WorldManagement.ImportZip(zipPath, saves);
        Assert.Equal("Big Modded World", imported);
        string importedDirectory = Path.Combine(saves, imported);
        Assert.Equal("Big Modded World", WorldMetadata.Load(importedDirectory).DisplayName);
        Assert.Equal(stats, File.ReadAllBytes(Path.Combine(importedDirectory, "data", "stats.json")));
        Assert.True(File.Exists(Path.Combine(importedDirectory, "region", "r.0.0.mca")));
        Assert.False(File.Exists(Path.Combine(importedDirectory, "session.lock")));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(saves)!, ".mofumofu-world-import-*"));
    }

    // ────────────────────────────── 14. 删除：存档内部的联接点先摘链接、不跟随目标，然后完整删除 ──────────────────────────────

    [Fact]
    public void WorldDeletionRemovesNestedJunctionLinksWithoutTouchingTargetsAndDeletesWorld()
    {
        string saves = Path.Combine(_root, "delete-links", "saves");
        Directory.CreateDirectory(saves);
        string world = WorldTestData.WriteWorld(saves, "LinkedWorld", "Linked World");
        WorldTestData.WriteRegion(world);
        string outside = Path.Combine(_root, "delete-links", "outside");
        string outsideNested = Path.Combine(_root, "delete-links", "outside-nested");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(outsideNested);
        string secret = Path.Combine(outside, "secret.txt");
        string nestedSecret = Path.Combine(outsideNested, "nested-secret.txt");
        File.WriteAllText(secret, "keep me");
        File.WriteAllText(nestedSecret, "keep me too");
        string? topLink = TryCreateDirectoryLink(Path.Combine(world, "linked"), outside);
        if (topLink is null) return;
        string deepParent = Path.Combine(world, "data", "deep");
        Directory.CreateDirectory(deepParent);
        string? deepLink = TryCreateDirectoryLink(Path.Combine(deepParent, "nested-link"), outsideNested);
        try
        {
            WorldDeleteResult result = WorldDeletion.Delete(saves, "LinkedWorld", confirmed: true);
            Assert.True(result.Success, $"删除应完整成功，实际 {result.Status}：{result.Error}");
            Assert.Equal(WorldDeleteStatus.Deleted, result.Status);
            Assert.False(Directory.Exists(world), "存档目录应被完整删除");
            Assert.True(Directory.Exists(outside), "顶层联接点的目标目录不应被删除");
            Assert.True(Directory.Exists(outsideNested), "嵌套联接点的目标目录不应被删除");
            Assert.Equal("keep me", File.ReadAllText(secret));
            Assert.Equal("keep me too", File.ReadAllText(nestedSecret));
        }
        finally
        {
            TryRemoveLink(topLink);
            TryRemoveLink(deepLink);
        }
    }

    // ────────────────────────────── 15. 备份目标名被同名普通文件占用时追加序号 ──────────────────────────────

    [Fact]
    public void BackupAppendsSuffixWhenTargetNameIsAlreadyTakenByAFile()
    {
        string saves = Path.Combine(_root, "backup-file", "saves");
        Directory.CreateDirectory(saves);
        string world = WorldTestData.WriteWorld(saves, "MyWorld", "My World");
        string stamp = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string occupied = Path.Combine(saves, $"MyWorld copy {stamp}");
        File.WriteAllText(occupied, "not a directory");

        string backup = WorldManagement.Backup(world);
        Assert.NotEqual(occupied, backup);
        Assert.True(Directory.Exists(backup));
        Assert.Equal($"MyWorld copy {stamp} (2)", Path.GetFileName(backup));
        Assert.True(File.Exists(Path.Combine(backup, "level.dat")));
        Assert.Equal("not a directory", File.ReadAllText(occupied));
    }
}
