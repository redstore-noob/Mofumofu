using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MofuCore.Download.ModpackFormats;
using MofuCore.Download.Prism;

namespace MofuCore.Download.Mcbbs;

public sealed class McbbsExportResult
{
    public string OutputPath { get; set; } = string.Empty;

    /// <summary>写入 <c>overrides/</c> 并在 <c>mcbbs.packmeta</c> 的 <c>files</c> 中声明的文件数。</summary>
    public int OverrideFiles { get; set; }

    /// <summary>写包过程中的非致命问题（例如单个文件读取失败被跳过）。</summary>
    public List<string> Warnings { get; } = [];
}

/// <summary>
/// MCBBS 整合包导出：zip 里同时写 <c>mcbbs.packmeta</c>（MCBBS 清单）、<c>manifest.json</c>（CurseForge 兼容清单）
/// 与 <c>overrides/&lt;相对路径&gt;</c>。所有勾选内容原样打进 overrides，并在 <c>files</c> 里以
/// <c>type=addon, force=true, path, hash(SHA-1)</c> 声明，格式对齐 HMCL <c>McbbsModpackExportTask</c>。
/// </summary>
public static class McbbsBundleMake
{
    public const string OverridesRoot = "overrides";
    public const string DefaultAuthor = "Mofumofu";
    public const string DefaultVersion = "1.0.0";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>导出前预览：将写入 <c>mcbbs.packmeta</c> 的清单对象（files 为空，导出时按勾选内容填充）。</summary>
    public static McbbsManifest BuildManifest(Modrinth.ModpackExportOptions options, IReadOnlyList<McbbsFileEntry>? files = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        string name = (options.PackName ?? string.Empty).Trim();
        if (name.Length == 0) throw new InvalidOperationException("整合包名称不能为空。");
        string minecraftVersion = (options.MinecraftVersion ?? string.Empty).Trim();
        if (minecraftVersion.Length == 0) throw new InvalidOperationException("无法确定 Minecraft 版本。");
        string version = (options.PackVersion ?? string.Empty).Trim();
        if (version.Length == 0) version = DefaultVersion;
        string author = (options.Author ?? string.Empty).Trim();
        if (author.Length == 0) author = DefaultAuthor;

        string loaderName = ModpackLoaderInstall.NormalizeName(options.LoaderName);
        string loaderVersion = (options.LoaderVersion ?? string.Empty).Trim();

        var manifest = new McbbsManifest
        {
            ManifestType = McbbsManifest.ExpectedManifestType,
            ManifestVersion = 2,
            Name = name,
            Version = version,
            Author = author,
            Description = (options.Description ?? string.Empty).Trim(),
            FileApi = null,
            Url = (options.UpdateLink ?? string.Empty).Trim(),
            ForceUpdate = false,
            Origins = [],
            Libraries = [],
        };
        manifest.Addons.Add(new McbbsAddon { Id = "game", Version = minecraftVersion });
        string? patchId = ModpackLoaderInstall.PatchId(loaderName);
        if (patchId is not null && patchId != "game" && loaderVersion.Length > 0)
        {
            manifest.Addons.Add(new McbbsAddon { Id = patchId, Version = loaderVersion });
        }
        if (files is not null) manifest.Files.AddRange(files);
        return manifest;
    }

    /// <summary>CurseForge 兼容的 <c>manifest.json</c> 预览（overrides 固定指向 <c>overrides</c>，files 为空）。</summary>
    public static string BuildCurseManifestJson(Modrinth.ModpackExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string name = (options.PackName ?? string.Empty).Trim();
        if (name.Length == 0) throw new InvalidOperationException("整合包名称不能为空。");
        string minecraftVersion = (options.MinecraftVersion ?? string.Empty).Trim();
        if (minecraftVersion.Length == 0) throw new InvalidOperationException("无法确定 Minecraft 版本。");
        string version = (options.PackVersion ?? string.Empty).Trim();
        if (version.Length == 0) version = DefaultVersion;
        string author = (options.Author ?? string.Empty).Trim();
        if (author.Length == 0) author = DefaultAuthor;

        string loaderName = ModpackLoaderInstall.NormalizeName(options.LoaderName);
        string loaderVersion = (options.LoaderVersion ?? string.Empty).Trim();
        var modLoaders = new List<Dictionary<string, object>>();
        string? curseLoaderId = ModpackLoaderInstall.CurseForgeLoaderId(loaderName);
        if (curseLoaderId is not null && loaderVersion.Length > 0)
        {
            modLoaders.Add(new Dictionary<string, object>
            {
                ["id"] = $"{curseLoaderId}-{loaderVersion}",
                ["primary"] = true,
            });
        }

        var manifest = new Dictionary<string, object>
        {
            ["manifestType"] = "minecraftModpack",
            ["manifestVersion"] = 1,
            ["name"] = name,
            ["version"] = version,
            ["author"] = author,
            ["overrides"] = OverridesRoot,
            ["minecraft"] = new Dictionary<string, object>
            {
                ["version"] = minecraftVersion,
                ["modLoaders"] = modLoaders,
            },
            ["files"] = Array.Empty<object>(),
        };
        return JsonSerializer.Serialize(manifest, WriteOptions);
    }

    /// <summary>按勾选内容导出 MCBBS 整合包（.zip）。</summary>
    public static async Task<McbbsExportResult> ExportAsync(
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
        if (string.IsNullOrWhiteSpace(outputPath)) throw new InvalidOperationException("输出路径无效。");
        if (string.IsNullOrWhiteSpace(options.PackName)) throw new InvalidOperationException("整合包名称不能为空。");
        if (string.IsNullOrWhiteSpace(options.MinecraftVersion)) throw new InvalidOperationException("无法确定 Minecraft 版本。");

        string normalizedLoader = ModpackLoaderInstall.NormalizeName(options.LoaderName);
        if (!ModpackLoaderInstall.IsSupported(normalizedLoader))
        {
            throw new InvalidOperationException($"MCBBS 整合包暂不支持加载器：{options.LoaderName}（仅支持原版 / Fabric / Quilt / Forge / NeoForge）。");
        }

        List<(string ArchivePath, string SourcePath)> payload = PrismBundleMake.CollectPayload(contentDirectory, options);
        if (payload.Count == 0) throw new InvalidOperationException("没有勾选任何要打包的内容。");

        string? outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(outputDirectory)) Directory.CreateDirectory(outputDirectory);

        var result = new McbbsExportResult();
        string temporaryPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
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
        McbbsExportResult result,
        IProgress<Modrinth.ModpackExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        List<McbbsFileEntry> files = [];
        List<(string ArchivePath, string SourcePath, string Hash)> accepted = [];
        for (int index = 0; index < payload.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string archivePath, string sourcePath) = payload[index];
            if (!ArchivePathSafety.TryNormalizeRelativePath(archivePath, out string normalized) || normalized.Contains("://"))
            {
                result.Warnings.Add($"跳过不安全的路径：{archivePath}");
                continue;
            }
            try
            {
                string hash = ComputeSha1(sourcePath);
                accepted.Add((normalized, sourcePath, hash));
                files.Add(new McbbsFileEntry
                {
                    Kind = McbbsFileKind.Addon,
                    RawType = "addon",
                    Force = true,
                    Path = normalized,
                    Hash = hash,
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                result.Warnings.Add($"跳过 {archivePath}：{exception.Message}");
            }
        }
        if (accepted.Count == 0) throw new InvalidOperationException("没有可写入整合包的内容。");

        McbbsManifest manifest = BuildManifest(options, files);
        string manifestJson = manifest.ToJson(indented: true);
        string curseManifestJson = BuildCurseManifestJson(options);

        await using FileStream file = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using ZipArchive archive = new(file, ZipArchiveMode.Create);
        await WriteTextAsync(archive, McbbsManifest.PackMetaEntryName, manifestJson, cancellationToken).ConfigureAwait(false);
        await WriteTextAsync(archive, McbbsManifest.CurseManifestEntryName, curseManifestJson, cancellationToken).ConfigureAwait(false);

        for (int index = 0; index < accepted.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new Modrinth.ModpackExportProgress("正在写入 overrides", index, accepted.Count));
            (string archivePath, string sourcePath, _) = accepted[index];
            try
            {
                await CopyFileAsync(archive, OverridesRoot + "/" + archivePath, sourcePath, cancellationToken).ConfigureAwait(false);
                result.OverrideFiles++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                result.Warnings.Add($"跳过 {archivePath}：{exception.Message}");
            }
        }

        await file.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string ComputeSha1(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA1.HashData(stream);
        return Convert.ToHexString(hash);
    }

    private static async Task WriteTextAsync(ZipArchive archive, string entryName, string content, CancellationToken cancellationToken)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using Stream stream = entry.Open();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(content.AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    private static async Task CopyFileAsync(ZipArchive archive, string entryName, string sourcePath, CancellationToken cancellationToken)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using Stream target = entry.Open();
        await using FileStream source = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
    }
}
