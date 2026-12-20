using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Config;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Views.Widgets;

internal static class WidgetBackend
{
    internal sealed record InstanceInfo(
        string Id,
        string DisplayVersion,
        string Loader,
        string Icon,
        DateTime LastWrite,
        string Directory);

    internal sealed record WorldInfo(string Name, DateTime LastWrite, long SizeBytes, string Directory, string? ThumbnailPath);

    internal sealed record ScreenshotInfo(
        string Path,
        string FileName,
        DateTime Taken,
        long SizeBytes,
        int Width,
        int Height,
        string? InstanceId)
    {
        public string Directory => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;

        public double AspectRatio => Width > 0 && Height > 0 ? Width / (double)Height : 16 / 9d;
    }

    internal sealed record InstanceWorldInfo(WorldInfo World, string? InstanceId, string? InstanceVersion);

    /// <summary>存档预览图的常见文件名，按优先级排列。</summary>
    private static readonly string[] PreferredThumbnailNames =
    [
        "icon.png",
        "icon.jpg",
        "icon.jpeg",
        "preview.png",
        "thumbnail.png",
        "screenshot.png",
    ];

    internal static string GameDirectory
    {
        get
        {
            try
            {
                var configured = (YamlRead.GameDirectory ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(configured)) return configured;
            }
            catch
            {
            }

            try
            {
                return Path.GetFullPath(".minecraft");
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    internal static Task<IReadOnlyList<InstanceInfo>> LoadInstancesAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<InstanceInfo>>(() =>
        {
            var result = new List<InstanceInfo>();
            try
            {
                var versionsRoot = Path.Combine(GameDirectory, "versions");
                if (!Directory.Exists(versionsRoot)) return result;

                var hiddenBaseIds = InstanceCatalog.GetHiddenBaseVersionIds(GameDirectory);
                foreach (var directory in Directory.GetDirectories(versionsRoot))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var id = Path.GetFileName(directory);
                    if (hiddenBaseIds.Contains(id)) continue;
                    var jsonPath = Path.Combine(directory, id + ".json");
                    if (!File.Exists(jsonPath)) continue;

                    try
                    {
                        using var document = JsonDocument.Parse(File.ReadAllText(jsonPath));
                        var root = document.RootElement;

                        var version = root.TryGetProperty("id", out var idElement)
                            ? idElement.GetString() ?? id
                            : id;
                        var inherits = root.TryGetProperty("inheritsFrom", out var parentElement)
                            ? parentElement.GetString()
                            : null;
                        var clientVersion = root.TryGetProperty("clientVersion", out var clientVersionElement)
                            ? clientVersionElement.GetString()
                            : null;
                        var mainClass = root.TryGetProperty("mainClass", out var mainClassElement)
                            ? mainClassElement.GetString()
                            : null;
                        var type = root.TryGetProperty("type", out var typeElement)
                            ? typeElement.GetString() ?? "release"
                            : "release";

                        var loader = DetectLoader(inherits, id, mainClass);
                        var displayVersion = !string.IsNullOrWhiteSpace(inherits)
                            ? inherits!
                            : !string.IsNullOrWhiteSpace(clientVersion) ? clientVersion! : version;
                        var icon = InstanceIconFor(loader, displayVersion, type);
                        var lastWrite = File.GetLastWriteTime(jsonPath);

                        result.Add(new InstanceInfo(id, displayVersion, loader, icon, lastWrite, directory));
                    }
                    catch
                    {
                    }
                }

                result.Sort((left, right) => right.LastWrite.CompareTo(left.LastWrite));
            }
            catch
            {
            }

            Log($"instances={result.Count} gameDir={GameDirectory}");
            return result;
        }, cancellationToken);

    internal static Task<IReadOnlyList<WorldInfo>> LoadWorldsAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<WorldInfo>>(() =>
        {
            var result = new List<WorldInfo>();
            try
            {
                var savesRoot = Path.Combine(GameDirectory, "saves");
                if (!Directory.Exists(savesRoot))
                {
                    Log($"worlds=0 savesExists=false savesRoot={savesRoot}");
                    return result;
                }

                foreach (var directory in Directory.GetDirectories(savesRoot))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        var levelDat = Path.Combine(directory, "level.dat");
                        var lastWrite = File.Exists(levelDat)
                            ? File.GetLastWriteTime(levelDat)
                            : Directory.GetLastWriteTime(directory);

                        result.Add(new WorldInfo(
                            Path.GetFileName(directory),
                            lastWrite,
                            DirectorySize(directory),
                            directory,
                            FindWorldThumbnail(directory)));
                    }
                    catch
                    {
                    }
                }

                result.Sort((left, right) => right.LastWrite.CompareTo(left.LastWrite));
            }
            catch
            {
            }

            Log($"worlds={result.Count} savesExists=true savesRoot={Path.Combine(GameDirectory, "saves")}");
            return result;
        }, cancellationToken);

    internal static async Task<IReadOnlyList<InstanceWorldInfo>> LoadAllWorldsAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<InstanceWorldInfo>();

        var shared = await LoadWorldsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var world in shared)
        {
            result.Add(new InstanceWorldInfo(world, null, null));
        }

        try
        {
            var instances = await LoadInstancesAsync(cancellationToken).ConfigureAwait(false);
            foreach (var instance in instances)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var savesRoot = Path.Combine(instance.Directory, "saves");
                    if (!Directory.Exists(savesRoot)) continue;

                    foreach (var directory in Directory.GetDirectories(savesRoot))
                    {
                        try
                        {
                            var levelDat = Path.Combine(directory, "level.dat");
                            var lastWrite = File.Exists(levelDat)
                                ? File.GetLastWriteTime(levelDat)
                                : Directory.GetLastWriteTime(directory);

                            result.Add(new InstanceWorldInfo(
                                new WorldInfo(
                                    Path.GetFileName(directory),
                                    lastWrite,
                                    DirectorySize(directory),
                                    directory,
                                    FindWorldThumbnail(directory)),
                                instance.Id,
                                instance.DisplayVersion));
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
        }
        catch
        {
        }

        result.Sort((left, right) => right.World.LastWrite.CompareTo(left.World.LastWrite));

        var byDirectory = new Dictionary<string, InstanceWorldInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in result)
        {
            if (byDirectory.TryGetValue(item.World.Directory, out var existing)
                && !(existing.InstanceId is null && item.InstanceId is not null))
            {
                continue;
            }

            byDirectory[item.World.Directory] = item;
        }

        return [.. byDirectory.Values.OrderByDescending(item => item.World.LastWrite)];
    }

    internal static async Task<IReadOnlyList<ScreenshotInfo>> LoadAllScreenshotsAsync(CancellationToken cancellationToken = default)
    {
        var roots = new List<(string Directory, string? InstanceId)>();

        try
        {
            var shared = Path.Combine(GameDirectory, "screenshots");
            if (Directory.Exists(shared)) roots.Add((shared, null));
        }
        catch
        {
        }

        try
        {
            var instances = await LoadInstancesAsync(cancellationToken).ConfigureAwait(false);
            foreach (var instance in instances)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var isolated = Path.Combine(instance.Directory, "screenshots");
                    if (Directory.Exists(isolated)) roots.Add((isolated, instance.Id));
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return await Task.Run<IReadOnlyList<ScreenshotInfo>>(() =>
        {
            var collected = new List<ScreenshotInfo>();

            foreach (var (directory, instanceId) in roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(directory, "*.png", SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            var fileInfo = new FileInfo(file);
                            if (!fileInfo.Exists || fileInfo.Length <= 0) continue;

                            var (width, height) = ReadImageSize(file);
                            collected.Add(new ScreenshotInfo(
                                file,
                                fileInfo.Name,
                                ScreenshotTime(file, fileInfo),
                                fileInfo.Length,
                                width,
                                height,
                                instanceId));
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

            var byPath = new Dictionary<string, ScreenshotInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var shot in collected)
            {
                if (byPath.TryGetValue(shot.Path, out var existing)
                    && !(existing.InstanceId is null && shot.InstanceId is not null))
                {
                    continue;
                }

                byPath[shot.Path] = shot;
            }

            var result = byPath.Values.OrderByDescending(shot => shot.Taken).ToList();
            Log($"screenshots={result.Count} roots={roots.Count}");
            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static DateTime ScreenshotTime(string path, FileInfo info)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (DateTime.TryParseExact(
                name,
                "yyyy-MM-dd_HH.mm.ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            return parsed;
        }

        return info.LastWriteTime;
    }

    private static (int Width, int Height) ReadImageSize(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[32];
            int read = stream.Read(header);
            if (read < 24) return (0, 0);

            if (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
            {
                int width = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
                int height = BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
                return width > 0 && height > 0 ? (width, height) : (0, 0);
            }

            if (header[0] == 0xFF && header[1] == 0xD8)
            {
                stream.Position = 2;

                Span<byte> lengthBytes = stackalloc byte[2];
                Span<byte> sof = stackalloc byte[5];

                while (stream.Position < stream.Length - 9)
                {
                    int marker = stream.ReadByte();
                    if (marker != 0xFF) continue;

                    int code = stream.ReadByte();
                    while (code == 0xFF) code = stream.ReadByte();
                    if (code < 0) break;

                    if (code is 0xD8 or 0x01 || code is >= 0xD0 and <= 0xD7) continue;

                    if (stream.Read(lengthBytes) < 2) break;
                    int length = BinaryPrimitives.ReadUInt16BigEndian(lengthBytes);
                    if (length < 2) break;

                    bool isStartOfFrame = code is >= 0xC0 and <= 0xCF && code is not (0xC4 or 0xC8 or 0xCC);
                    if (isStartOfFrame)
                    {
                        if (stream.Read(sof) < 5) break;
                        int height = BinaryPrimitives.ReadUInt16BigEndian(sof[1..3]);
                        int width = BinaryPrimitives.ReadUInt16BigEndian(sof[3..5]);
                        return width > 0 && height > 0 ? (width, height) : (0, 0);
                    }

                    stream.Seek(length - 2, SeekOrigin.Current);
                }
            }
        }
        catch
        {
        }

        return (0, 0);
    }

    internal static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):0.0} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):0.0} MB";
        if (bytes >= 1024) return $"{bytes / 1024d:0} KB";
        return $"{bytes} B";
    }

    /// <summary>
    /// 找存档的预览图：优先用 Minecraft 自己写的 icon.png，
    /// 其次找世界目录根下的其它常见图名，最后兜底取根目录里任意一张 png / jpg。
    /// 都没有就返回 null，由界面画占位色块。
    /// </summary>
    internal static string? FindWorldThumbnail(string worldDirectory)
    {
        try
        {
            if (!Directory.Exists(worldDirectory)) return null;

            foreach (string name in PreferredThumbnailNames)
            {
                string candidate = Path.Combine(worldDirectory, name);
                if (File.Exists(candidate)) return candidate;
            }

            foreach (string file in Directory.EnumerateFiles(worldDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                string extension = Path.GetExtension(file).ToLowerInvariant();
                if (extension is not (".png" or ".jpg" or ".jpeg")) continue;
                return file;
            }
        }
        catch
        {
        }

        return null;
    }

    /// <summary>递归求目录体积；读不到的文件按 0 计。</summary>
    private static long DirectorySize(string directory)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return total;
    }

    private static string DetectLoader(string? inheritsFrom, string id, string? mainClass = null)
    {
        var probe = (inheritsFrom ?? string.Empty) + " " + id + " " + (mainClass ?? string.Empty);
        if (probe.Contains("fabric", StringComparison.OrdinalIgnoreCase)) return "Fabric";
        if (probe.Contains("quilt", StringComparison.OrdinalIgnoreCase)) return "Quilt";
        if (probe.Contains("neoforge", StringComparison.OrdinalIgnoreCase)) return "NeoForge";
        if (probe.Contains("forge", StringComparison.OrdinalIgnoreCase)) return "Forge";
        if (probe.Contains("liteloader", StringComparison.OrdinalIgnoreCase)) return "LiteLoader";
        return "Vanilla";
    }

    private static string InstanceIconFor(string loader, string version, string type) =>
        InstanceIcons.ForLoader(loader, version, type);

    private static void Log(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "mofu-widget-backend.log"),
                $"{DateTime.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
