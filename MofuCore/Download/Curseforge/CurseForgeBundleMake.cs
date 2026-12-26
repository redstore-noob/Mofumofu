using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MofuCore.Download.ModpackFormats;
using MofuCore.Download.Modrinth;

namespace MofuCore.Download.CurseForge;

/// <summary>
/// CurseForge 整合包（zip）：manifest.json 声明格式与加载器，勾选内容原样打进 overrides/。
/// 不查询 CurseForge API，也不生成 projectID/fileID 文件清单（files 为空），
/// 所有内容随包携带，无需 API Key。
/// </summary>
public static class CurseForgeBundleMake
{
    private const string ManifestEntryName = "manifest.json";
    private const string OverridesRoot = "overrides";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<CurseForgeExportResult> ExportAsync(
        ModpackExportOptions options,
        string contentDirectory,
        string outputPath,
        IProgress<ModpackExportProgress>? progress = null,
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

        HashSet<string> included = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in options.IncludedPaths) included.Add(path.Replace('\\', '/'));

        List<(string ArchivePath, string SourcePath)> payload = [];
        foreach (ModpackContentItem item in ModrinthBundleMake.CollectContent(contentDirectory))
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

        if (payload.Count == 0) throw new InvalidOperationException("没有勾选任何要打包的内容。");

        string? outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(outputDirectory)) Directory.CreateDirectory(outputDirectory);

        CurseForgeExportResult result = new();
        string temporaryPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".zip-tmp";
        try
        {
            await WriteArchiveAsync(temporaryPath, options, payload, result, progress, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, outputPath, true);
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch (IOException) { }
        }

        progress?.Report(new ModpackExportProgress("完成", payload.Count, payload.Count));
        result.OutputPath = outputPath;
        return result;
    }

    /// <summary>与实际写入包内的 manifest.json 完全一致。</summary>
    public static string BuildManifestJson(ModpackExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string packVersion = string.IsNullOrWhiteSpace(options.PackVersion) ? "1.0.0" : options.PackVersion;

        List<CurseForgeModLoader> loaders = [];
        string loaderKey = MapLoaderKey(options.LoaderName);
        if (loaderKey.Length > 0 && !string.IsNullOrWhiteSpace(options.LoaderVersion))
        {
            loaders.Add(new CurseForgeModLoader
            {
                Id = loaderKey + "-" + options.LoaderVersion.Trim(),
                Primary = true,
            });
        }

        CurseForgeManifest manifest = new()
        {
            ManifestType = "minecraftModpack",
            ManifestVersion = 1,
            Name = options.PackName,
            Version = packVersion,
            Author = options.Author ?? string.Empty,
            Minecraft = new CurseForgeMinecraft
            {
                Version = options.MinecraftVersion,
                ModLoaders = loaders,
            },
            Files = [],
            Overrides = OverridesRoot,
        };
        return JsonSerializer.Serialize(manifest, WriteOptions);
    }

    private static async Task WriteArchiveAsync(
        string path,
        ModpackExportOptions options,
        List<(string ArchivePath, string SourcePath)> payload,
        CurseForgeExportResult result,
        IProgress<ModpackExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        await using FileStream file = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using ZipArchive archive = new(file, ZipArchiveMode.Create);

        await WriteTextAsync(archive, ManifestEntryName, BuildManifestJson(options), cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(options.IconPngPath) && File.Exists(options.IconPngPath))
        {
            try
            {
                await CopyFileAsync(archive, OverridesRoot + "/icon.png", options.IconPngPath, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                result.Warnings.Add($"跳过 icon.png：{e.Message}");
            }
        }

        for (int index = 0; index < payload.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ModpackExportProgress("正在写入实例文件", index, payload.Count));

            (string archivePath, string sourcePath) = payload[index];
            try
            {
                await CopyFileAsync(archive, OverridesRoot + "/" + archivePath, sourcePath, cancellationToken).ConfigureAwait(false);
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

    private static string MapLoaderKey(string loaderName) => ModpackLoaderInstall.NormalizeName(loaderName) switch
    {
        ModpackLoaderInstall.Fabric => "fabric",
        ModpackLoaderInstall.Quilt => "quilt",
        ModpackLoaderInstall.Forge => "forge",
        ModpackLoaderInstall.NeoForge => "neoforge",
        _ => string.Empty,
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

public sealed class CurseForgeExportResult
{
    public string OutputPath { get; set; } = string.Empty;
    public int OverrideFiles { get; set; }
    public List<string> Warnings { get; } = [];
}
