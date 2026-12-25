using System.IO.Compression;

namespace MofuCore.Mods;

/// <summary>启动前自检隔离：把无法作为 ZIP 读取的损坏模组重命名为 .disabled，避免 Fabric/Forge 在加载阶段直接崩溃。</summary>
public sealed record CorruptModQuarantineResult(int QuarantinedCount, IReadOnlyList<string> Files)
{
    public static readonly CorruptModQuarantineResult Empty = new(0, []);
}

public static class CorruptModQuarantine
{
    private const long MinimumZipLength = 22; // 空 ZIP 的 EOCD 固定 22 字节，更短不可能是合法归档

    /// <summary>
    /// 扫描实例 mods 目录下的 *.jar：只对「不是合法 ZIP / 没有任何条目」的文件做重命名（foo.jar → foo.jar.disabled），
    /// 文件内容与字节完全保留，用户可随时改回扩展名恢复。有效模组、子目录、已有 .disabled 文件一律不动。
    /// </summary>
    public static CorruptModQuarantineResult Quarantine(string gameDirectory, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory)) return CorruptModQuarantineResult.Empty;
        string modsDirectory = Path.Combine(gameDirectory, "mods");
        if (!Directory.Exists(modsDirectory)) return CorruptModQuarantineResult.Empty;

        string[] candidates;
        try
        {
            candidates = Directory.GetFiles(modsDirectory, "*.jar", SearchOption.TopDirectoryOnly);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke("读取模组目录失败，跳过损坏模组自检：" + e.Message);
            return CorruptModQuarantineResult.Empty;
        }

        Array.Sort(candidates, StringComparer.OrdinalIgnoreCase);
        List<string> moved = [];
        foreach (string path in candidates)
        {
            if (!IsCorruptArchive(path)) continue;
            string fileName = Path.GetFileName(path);
            string target = path + ".disabled";
            if (File.Exists(target))
            {
                target = Path.Combine(modsDirectory, fileName + "." + DateTime.Now.ToString("yyyyMMddHHmmssfff") + ".disabled");
            }
            try
            {
                File.Move(path, target);
                moved.Add(fileName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"损坏的模组文件无法自动禁用：{fileName}（{e.Message}）");
            }
        }

        if (moved.Count > 0)
        {
            log?.Invoke($"启动前自检发现 {moved.Count} 个损坏的模组文件（不是有效 ZIP，加载器会因此崩溃），已重命名为 .disabled 并原样保留在 mods 目录：{string.Join("、", moved)}");
        }
        return moved.Count == 0 ? CorruptModQuarantineResult.Empty : new CorruptModQuarantineResult(moved.Count, moved);
    }

    /// <summary>仅判断归档本身是否损坏；读取失败（句柄占用等）时保守返回 false，避免误隔离正在被其它进程使用的文件。</summary>
    public static bool IsCorruptArchive(string path)
    {
        try
        {
            FileInfo info = new(path);
            if (!info.Exists || info.Length < MinimumZipLength) return true;
            using ZipArchive archive = ZipFile.OpenRead(path);
            return archive.Entries.Count == 0;
        }
        catch (InvalidDataException)
        {
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
