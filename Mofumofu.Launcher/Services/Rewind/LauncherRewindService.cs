using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MofuCore.Config;

namespace Mofumofu.Launcher.Services.Rewind;

/// <summary>一次启动器状态快照。</summary>
public sealed record LauncherRewindSnapshot(
    string Id,
    DateTime CreatedAt,
    string Reason,
    int FileCount,
    long TotalBytes);

/// <summary>
/// 启动器本体的回滚（Rewind）。
///
/// 游戏实例的回滚（<see cref="MofuCore.Tools.RewindSystem"/>）管的是存档与实例文件；
/// 这里管的是「启动器自己」：设置、插件状态、已安装的插件包与插件自己的沙箱数据。
///
/// 典型场景：装了个插件把启动器配置改乱了 → 回滚到装之前的状态。
/// 因此插件安装 / 启用前会自动打一个快照，用户随时能退回去。
/// </summary>
public static class LauncherRewindService
{
    /// <summary>快照根目录名（放在启动器数据目录下）。</summary>
    public const string RootDirectoryName = "rewind-launcher";

    /// <summary>默认保留的快照数量。</summary>
    public const int DefaultMaximumSnapshots = 10;

    /// <summary>单个文件超过这个大小就不进快照（避免把巨大的日志 / 缓存拖进来）。</summary>
    private const long MaximumFileBytes = 16L * 1024 * 1024;

    private static readonly string[] TrackedRoots = ["config", "plugins"];

    /// <summary>快照里不跟的目录（相对数据根）：日志与临时产物没有回滚价值。</summary>
    private static readonly string[] IgnoredDirectories =
    [
        "config/logs",
        "config/downloads/cache",
        "config/rewind",
    ];

    private static readonly object Gate = new();

    /// <summary>启动器数据根（Mofumofu 目录的上一级）。</summary>
    private static string LauncherRoot => Path.Combine(YamlRead.DataRoot, YamlRead.DataDirectoryName);

    public static string RootDirectory => Path.Combine(LauncherRoot, RootDirectoryName);

    /// <summary>列出快照，最新的在前。</summary>
    public static IReadOnlyList<LauncherRewindSnapshot> ListSnapshots()
    {
        try
        {
            if (!Directory.Exists(RootDirectory)) return [];

            List<LauncherRewindSnapshot> result = [];
            foreach (string directory in Directory.EnumerateDirectories(RootDirectory))
            {
                // 以真实目录名为准并校验：manifest 里的 id 可被手改，不能拿它当删除 / 回滚的路径。
                string id = Path.GetFileName(directory);
                if (!IsValidSnapshotId(id)) continue;
                LauncherRewindSnapshot? snapshot = ReadManifest(directory);
                if (snapshot is not null) result.Add(snapshot with { Id = id });
            }

            result.Sort((left, right) => right.CreatedAt.CompareTo(left.CreatedAt));
            return result;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>打一个快照；失败时返回 null（不抛异常，别因为打快照把插件安装搞挂）。</summary>
    /// <param name="preserveId">清理旧快照时必须保留的快照 id（回滚目标不能在本轮清理中被删掉）。</param>
    public static LauncherRewindSnapshot? CreateSnapshot(string reason, string? preserveId = null)
    {
        lock (Gate)
        {
            try
            {
                string id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
                string snapshotDirectory = Path.Combine(RootDirectory, id);
                string payload = Path.Combine(snapshotDirectory, "payload");
                Directory.CreateDirectory(payload);

                int fileCount = 0;
                long totalBytes = 0;
                foreach (string relative in EnumerateTrackedFiles())
                {
                    string source = Path.Combine(LauncherRoot, relative);
                    string destination = Path.Combine(payload, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(source, destination, true);
                    fileCount++;
                    totalBytes += new FileInfo(destination).Length;
                }

                var snapshot = new LauncherRewindSnapshot(
                    id, DateTime.Now, string.IsNullOrWhiteSpace(reason) ? "manual" : reason.Trim(), fileCount, totalBytes);

                WriteManifest(snapshotDirectory, snapshot);
                Prune(preserveId);
                return snapshot;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 回滚到指定快照：先把当前状态存成安全快照，再把快照里的文件写回。
    /// 快照里没有、但现在多出来的文件会被删掉（装上去的插件就是这样被撤掉的）。
    /// </summary>
    public static bool Rollback(string snapshotId, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(snapshotId))
        {
            error = "快照 id 不能为空。";
            return false;
        }

        if (!IsValidSnapshotId(snapshotId))
        {
            error = "快照不存在或已被清理。";
            return false;
        }

        lock (Gate)
        {
            string snapshotDirectory = Path.Combine(RootDirectory, snapshotId);
            string payload = Path.Combine(snapshotDirectory, "payload");
            if (!Directory.Exists(payload))
            {
                error = "快照不存在或已被清理。";
                return false;
            }

            // 安全网：回滚前先把现在这份存下来，随时可以反悔。
            // 清理旧快照时必须保留本次要回滚的目标：它可能正好是最旧的一份，被清掉后回滚会直接失败且目标丢失。
            CreateSnapshot("before-rollback", preserveId: snapshotId);

            try
            {
                HashSet<string> restored = new(StringComparer.OrdinalIgnoreCase);

                foreach (string relative in EnumeratePayloadFiles(payload))
                {
                    string source = Path.Combine(payload, relative);
                    string destination = Path.Combine(LauncherRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

                    // 先写临时文件再替换，避免写一半把配置搞坏。
                    string temporary = destination + ".mofu-restore-" + Guid.NewGuid().ToString("N") + ".tmp";
                    File.Copy(source, temporary, true);
                    File.Move(temporary, destination, true);
                    restored.Add(relative);
                }

                // 快照里没有的多余文件删掉（回滚后多出来的插件 / 配置）。
                foreach (string relative in EnumerateTrackedFiles())
                {
                    if (restored.Contains(relative)) continue;
                    string live = Path.Combine(LauncherRoot, relative);
                    try
                    {
                        if (File.Exists(live)) File.Delete(live);
                    }
                    catch
                    {
                        // 被占用就留着，不影响其它文件的回滚。
                    }
                }

                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
        }
    }

    /// <summary>删除一个快照。</summary>
    public static bool DeleteSnapshot(string snapshotId)
    {
        if (!IsValidSnapshotId(snapshotId)) return false;

        lock (Gate)
        {
            try
            {
                string directory = Path.Combine(RootDirectory, snapshotId);
                if (!Directory.Exists(directory)) return false;
                Directory.Delete(directory, recursive: true);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>只保留最近的 N 个快照；<paramref name="preserveId"/> 指定的快照本轮不删。</summary>
    private static void Prune(string? preserveId = null)
    {
        try
        {
            // ListSnapshots 按创建时间倒序（最新的在前）。保留策略是「保留最新的 N 个」，
            // 所以要从最旧的一端开始删：正序遍历会把刚打的安全快照 / 最新快照先删掉。
            IReadOnlyList<LauncherRewindSnapshot> snapshots = ListSnapshots();
            int remaining = snapshots.Count;
            for (int index = snapshots.Count - 1; index >= 0 && remaining > DefaultMaximumSnapshots; index--)
            {
                LauncherRewindSnapshot snapshot = snapshots[index];
                if (preserveId is not null && string.Equals(snapshot.Id, preserveId, StringComparison.Ordinal))
                    continue;

                string directory = Path.Combine(RootDirectory, snapshot.Id);
                try
                {
                    if (!Directory.Exists(directory)) continue;
                    Directory.Delete(directory, recursive: true);
                    remaining--;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 快照 id 只能是单层目录名：拒绝路径分隔符、<c>..</c>、盘符等，
    /// 防止回滚 / 删除 / 清理越出快照根目录去读写或删除启动器数据目录里的其它文件。
    /// </summary>
    private static bool IsValidSnapshotId(string? snapshotId)
    {
        if (string.IsNullOrWhiteSpace(snapshotId) || snapshotId is "." or "..") return false;
        if (snapshotId.Contains("..", StringComparison.Ordinal)) return false;

        foreach (char c in snapshotId)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) return false;
        }

        return true;
    }

    /// <summary>列出要跟踪的文件（相对启动器数据根，用 '/' 分隔）。</summary>
    private static IEnumerable<string> EnumerateTrackedFiles()
    {
        foreach (string root in TrackedRoots)
        {
            string rootPath = Path.Combine(LauncherRoot, root);
            if (!Directory.Exists(rootPath)) continue;

            foreach (string file in Directory.EnumerateFiles(rootPath, "*", SearchOption.AllDirectories))
            {
                string relative = file.Substring(LauncherRoot.Length).TrimStart(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string normalized = relative.Replace('\\', '/');

                if (IsIgnored(normalized)) continue;

                try
                {
                    if (new FileInfo(file).Length > MaximumFileBytes) continue;
                }
                catch
                {
                    continue;
                }

                yield return normalized;
            }
        }
    }

    private static IEnumerable<string> EnumeratePayloadFiles(string payload)
    {
        foreach (string file in Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories))
        {
            // 统一成正斜杠：回滚时用这份相对路径与 EnumerateTrackedFiles 的「/」形式比对，
            // 否则 Windows 上反斜杠路径永远匹配不上，刚还原的文件会在随后的「多余文件清理」里被删掉。
            yield return file.Substring(payload.Length)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Replace('\\', '/');
        }
    }

    private static bool IsIgnored(string normalizedRelative)
    {
        foreach (string ignored in IgnoredDirectories)
        {
            if (normalizedRelative.StartsWith(ignored + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void WriteManifest(string snapshotDirectory, LauncherRewindSnapshot snapshot)
    {
        var manifest = new Dictionary<string, object?>
        {
            ["id"] = snapshot.Id,
            ["createdAt"] = snapshot.CreatedAt.ToString("O"),
            ["reason"] = snapshot.Reason,
            ["fileCount"] = snapshot.FileCount,
            ["totalBytes"] = snapshot.TotalBytes,
        };

        File.WriteAllText(
            Path.Combine(snapshotDirectory, "manifest.json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static LauncherRewindSnapshot? ReadManifest(string snapshotDirectory)
    {
        try
        {
            string path = Path.Combine(snapshotDirectory, "manifest.json");
            if (!File.Exists(path)) return null;

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = document.RootElement;

            string id = root.TryGetProperty("id", out JsonElement idElement)
                ? idElement.GetString() ?? string.Empty
                : string.Empty;
            if (id.Length == 0) return null;

            DateTime createdAt = root.TryGetProperty("createdAt", out JsonElement created)
                                 && DateTime.TryParse(created.GetString(), out DateTime parsed)
                ? parsed
                : Directory.GetCreationTimeUtc(snapshotDirectory);

            string reason = root.TryGetProperty("reason", out JsonElement reasonElement)
                ? reasonElement.GetString() ?? string.Empty
                : string.Empty;

            int fileCount = root.TryGetProperty("fileCount", out JsonElement count)
                && count.TryGetInt32(out int files)
                ? files
                : 0;

            long totalBytes = root.TryGetProperty("totalBytes", out JsonElement bytes)
                              && bytes.TryGetInt64(out long size)
                ? size
                : 0;

            return new LauncherRewindSnapshot(id, createdAt, reason, fileCount, totalBytes);
        }
        catch
        {
            return null;
        }
    }
}
