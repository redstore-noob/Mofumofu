using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 已经下载并通过校验的更新包。记录落盘，重启后仍然可以直接安装，不用重新检查、重新下载。
/// </summary>
public sealed record UpdatePackage(string Tag, string Path, string Digest, string AssetName, long Size);

/// <summary>已下载更新包的落盘记录（更新目录里的 update.json）。</summary>
public static class UpdatePackageStore
{
    public const string FileName = "update.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static string ResolvePath(string? directory = null) =>
        Path.Combine(directory ?? GitHubUpdater.UpdateDirectory(), FileName);

    public static void Save(UpdatePackage package, string? directory = null)
    {
        string path = ResolvePath(directory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(package, Options));
    }

    public static UpdatePackage? Load(string? directory = null)
    {
        try
        {
            string path = ResolvePath(directory);
            if (!File.Exists(path)) return null;

            UpdatePackage? package = JsonSerializer.Deserialize<UpdatePackage>(File.ReadAllText(path), Options);
            if (package is null || string.IsNullOrWhiteSpace(package.Tag) || string.IsNullOrWhiteSpace(package.Path))
            {
                return null;
            }

            return package;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>清掉记录以及它指向的更新包文件：记录和包必须同生共死，否则会装上一个不存在的包。</summary>
    public static void Clear(string? directory = null)
    {
        UpdatePackage? package = Load(directory);
        if (package is not null && IsInsideDirectory(package.Path, directory)) TryDelete(package.Path);
        TryDelete(ResolvePath(directory));
    }

    /// <summary>记录文件在用户可写目录里：只信任指向更新目录内部的路径，别被改过的记录带去删别处的文件。</summary>
    private static bool IsInsideDirectory(string path, string? directory)
    {
        try
        {
            string root = Path.GetFullPath(directory ?? GitHubUpdater.UpdateDirectory())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>安装前再校验一次：包在用户可写目录里，落盘到安装之间可能被改过。</summary>
    public static async Task<bool> VerifyAsync(UpdatePackage package, CancellationToken cancellationToken = default)
    {
        try
        {
            var info = new FileInfo(package.Path);
            if (!info.Exists) return false;
            if (package.Size > 0 && info.Length != package.Size) return false;

            string? expected = GitHubUpdater.NormalizeSha256(package.Digest);
            if (expected is null) return false;

            await using var stream = new FileStream(package.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return string.Equals(Convert.ToHexString(hash), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 还被占用就留着：下次启动恢复时会因为校验不过而清理。
        }
    }
}
