using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MofuCore.Download.ModpackFormats;

namespace MofuCore.Download.Prism;

/// <summary>
/// MultiMC / Prism 实例包导出：zip 里是 <c>mmc-pack.json</c> + <c>instance.cfg</c> + <c>.minecraft/</c>。
/// 与 Modrinth 整合包不同，这里不做直链声明，所有勾选内容原样打进 <c>.minecraft/</c>。
/// </summary>
public static class PrismBundleMake
{
    private const string PackEntryName = "mmc-pack.json";
    private const string InstanceEntryName = "instance.cfg";
    private const string ContentRoot = ".minecraft";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>按勾选内容导出 MultiMC / Prism 实例包。</summary>
    public static async Task<PrismExportResult> ExportAsync(
        Modrinth.ModpackExportOptions options,
        string contentDirectory,
        string outputPath,
        IProgress<Modrinth.ModpackExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(contentDirectory) || !Directory.Exists(contentDirectory))
        {
            throw new InvalidOperationException($"实例内容目录不存在：{contentDirectory}");
        }

        if (string.IsNullOrWhiteSpace(options.PackName)) throw new InvalidOperationException("整合包名称不能为空。");
        if (string.IsNullOrWhiteSpace(options.MinecraftVersion)) throw new InvalidOperationException("无法确定 Minecraft 版本。");
        if (string.IsNullOrWhiteSpace(outputPath)) throw new InvalidOperationException("输出路径无效。");

        List<(string ArchivePath, string SourcePath)> payload = CollectPayload(contentDirectory, options);
        if (payload.Count == 0) throw new InvalidOperationException("没有勾选任何要打包的内容。");

        string? outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(outputDirectory)) Directory.CreateDirectory(outputDirectory);

        var result = new PrismExportResult();
        string temporaryPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // 写盘单独收口：流必须先关掉才能 Move，否则 Windows 上会撞文件锁
            await WriteArchiveAsync(temporaryPath, options, payload, result, progress, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, outputPath, true);
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch (IOException) { }
        }

        progress?.Report(new Modrinth.ModpackExportProgress("完成", payload.Count, payload.Count));
        result.OutputPath = outputPath;
        return result;
    }

    private static async Task WriteArchiveAsync(
        string path,
        Modrinth.ModpackExportOptions options,
        List<(string ArchivePath, string SourcePath)> payload,
        PrismExportResult result,
        IProgress<Modrinth.ModpackExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        await using FileStream file = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using ZipArchive archive = new(file, ZipArchiveMode.Create);

        await WriteTextAsync(archive, PackEntryName, BuildPackJson(options), cancellationToken).ConfigureAwait(false);
        await WriteTextAsync(archive, InstanceEntryName, BuildInstanceCfg(options), cancellationToken).ConfigureAwait(false);

        for (int index = 0; index < payload.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new Modrinth.ModpackExportProgress("正在写入实例文件", index, payload.Count));

            (string archivePath, string sourcePath) = payload[index];
            try
            {
                await CopyFileAsync(archive, ContentRoot + "/" + archivePath, sourcePath, cancellationToken).ConfigureAwait(false);
                result.OverrideFiles++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                result.Warnings.Add($"跳过 {archivePath}：{e.Message}");
            }
        }

        await file.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>导出前预览：与实际写入的 mmc-pack.json 完全一致。</summary>
    public static string BuildPreviewJson(Modrinth.ModpackExportOptions options) =>
        BuildPackJson(options);

    /// <summary>
    /// 收集勾选内容展开后的文件列表（<c>ArchivePath</c> 为相对实例内容目录的 <c>/</c> 分隔路径）。
    /// 供 MultiMC 与 MCBBS 导出共用，保证两种格式打包相同的文件集合。
    /// </summary>
    internal static List<(string ArchivePath, string SourcePath)> CollectPayload(
        string contentDirectory,
        Modrinth.ModpackExportOptions options)
    {
        HashSet<string> included = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in options.IncludedPaths) included.Add(path.Replace('\\', '/'));

        List<(string ArchivePath, string SourcePath)> payload = [];
        foreach (Modrinth.ModpackContentItem item in Modrinth.ModrinthBundleMake.CollectContent(contentDirectory))
        {
            if (!included.Contains(item.RelativePath)) continue;

            string source = Path.Combine(contentDirectory, item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!item.IsDirectory)
            {
                payload.Add((item.RelativePath, source));
                continue;
            }

            foreach (string file in EnumerateFiles(source))
            {
                payload.Add((Path.GetRelativePath(contentDirectory, file).Replace('\\', '/'), file));
            }
        }
        return payload;
    }

    private static string BuildPackJson(Modrinth.ModpackExportOptions options)
    {
        List<object> components =
        [
            new Dictionary<string, string>
            {
                ["uid"] = "net.minecraft",
                ["version"] = options.MinecraftVersion,
            },
        ];

        string? loaderUid = MapLoaderUid(options.LoaderName);
        if (loaderUid is not null && !string.IsNullOrWhiteSpace(options.LoaderVersion))
        {
            components.Add(new Dictionary<string, string>
            {
                ["uid"] = loaderUid,
                ["version"] = options.LoaderVersion,
            });
        }

        var pack = new Dictionary<string, object>
        {
            ["formatVersion"] = 1,
            ["components"] = components,
        };
        if (!string.IsNullOrWhiteSpace(options.Description)) pack["notes"] = options.Description;

        return JsonSerializer.Serialize(pack, WriteOptions);
    }

    private static string BuildInstanceCfg(Modrinth.ModpackExportOptions options)
    {
        var builder = new StringBuilder();
        builder.Append("InstanceType=OneSix\n");
        builder.Append("name=").Append(options.PackName).Append('\n');
        builder.Append("iconKey=default\n");
        return builder.ToString();
    }

    private static string? MapLoaderUid(string loaderName) => ModpackLoaderInstall.NormalizeName(loaderName) switch
    {
        ModpackLoaderInstall.Fabric => "net.fabricmc.fabric-loader",
        ModpackLoaderInstall.Quilt => "org.quiltmc.quilt-loader",
        ModpackLoaderInstall.Forge => "net.minecraftforge",
        ModpackLoaderInstall.NeoForge => "net.neoforged",
        _ => null,
    };

    private static List<string> EnumerateFiles(string directory)
    {
        List<string> result = [];
        Walk(directory, result);
        return result;

        static void Walk(string directory, List<string> result)
        {
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(directory); }
            catch (Exception) { return; }

            foreach (string path in entries)
            {
                if (Directory.Exists(path)) Walk(path, result);
                else result.Add(path);
            }
        }
    }

    private static async Task WriteTextAsync(ZipArchive archive, string entryName, string content, CancellationToken cancellationToken)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using Stream stream = entry.Open();
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CopyFileAsync(ZipArchive archive, string entryName, string sourcePath, CancellationToken cancellationToken)
    {
        await using FileStream source = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using Stream destination = entry.Open();
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }
}

public sealed class PrismExportResult
{
    public string OutputPath { get; set; } = string.Empty;

    public int OverrideFiles { get; set; }

    public List<string> Warnings { get; } = [];
}
