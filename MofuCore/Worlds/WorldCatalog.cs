namespace MofuCore.Worlds;

/// <summary>
/// 扫描 saves 目录，为每个子目录读取 <see cref="WorldMetadata"/>。
/// 单个存档损坏不会让整次扫描失败：损坏项带着 <see cref="WorldCatalogEntry.Error"/> 返回。
/// </summary>
public static class WorldCatalog
{
    /// <summary>扫描一个 saves 目录（不存在时返回空列表）。</summary>
    public static IReadOnlyList<WorldCatalogEntry> Scan(string savesDirectory)
    {
        if (string.IsNullOrWhiteSpace(savesDirectory) || !Directory.Exists(savesDirectory))
        {
            return [];
        }

        string[] directories;
        try
        {
            directories = Directory.GetDirectories(savesDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        return ScanDirectories(directories);
    }

    /// <summary>依次扫描多个 saves 目录（例如实例隔离目录 + 共享游戏目录），不存在的目录会被忽略。</summary>
    public static IReadOnlyList<WorldCatalogEntry> ScanAll(IEnumerable<string?> savesDirectories)
    {
        ArgumentNullException.ThrowIfNull(savesDirectories);
        List<WorldCatalogEntry> result = [];
        foreach (string? directory in savesDirectories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            result.AddRange(Scan(directory));
        }

        return Sort(result);
    }

    /// <summary>
    /// 在线程池上异步扫描一个 saves 目录（避免在 UI 线程同步读取大量 level.dat / 玩家数据）。
    /// </summary>
    public static Task<IReadOnlyList<WorldCatalogEntry>> ScanAsync(string savesDirectory, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<WorldCatalogEntry>>(cancellationToken);
        }

        return Task.Run(() => Scan(savesDirectory), cancellationToken);
    }

    /// <summary>在线程池上异步依次扫描多个 saves 目录，结果与 <see cref="ScanAll"/> 一致。</summary>
    public static Task<IReadOnlyList<WorldCatalogEntry>> ScanAllAsync(IEnumerable<string?> savesDirectories,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(savesDirectories);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<WorldCatalogEntry>>(cancellationToken);
        }

        string?[] snapshot = savesDirectories.ToArray();
        return Task.Run(() => ScanAll(snapshot), cancellationToken);
    }

    private static IReadOnlyList<WorldCatalogEntry> ScanDirectories(IEnumerable<string> directories)
    {
        List<WorldCatalogEntry> entries = [];
        foreach (string directory in directories)
        {
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string folderName = Path.GetFileName(fullPath);
            if (WorldMetadata.TryLoad(fullPath, out WorldMetadata? metadata, out string? error))
            {
                entries.Add(new WorldCatalogEntry
                {
                    FolderName = folderName,
                    DirectoryPath = fullPath,
                    Metadata = metadata,
                });
            }
            else
            {
                entries.Add(new WorldCatalogEntry
                {
                    FolderName = folderName,
                    DirectoryPath = fullPath,
                    Error = error ?? "无法读取存档元数据",
                });
            }
        }

        return Sort(entries);
    }

    private static IReadOnlyList<WorldCatalogEntry> Sort(List<WorldCatalogEntry> entries)
    {
        // 最近游玩的排前面；没有 LastPlayed 的按文件夹名；损坏的存档排最后。
        return entries
            .OrderBy(entry => entry.IsValid ? 0 : 1)
            .ThenByDescending(entry => entry.Metadata?.LastPlayed ?? DateTimeOffset.MinValue)
            .ThenBy(entry => entry.FolderName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
