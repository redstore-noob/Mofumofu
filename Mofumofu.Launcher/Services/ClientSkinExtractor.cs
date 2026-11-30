using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform;
using Mofumofu.Launcher.Models;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 客户端内置默认皮肤（Steve / Alex 等）：从已安装的客户端 jar 提取并缓存到磁盘，
/// 找不到任何 jar 时回退到启动器内嵌贴图。
/// </summary>
internal static class ClientSkinExtractor
{
    /// <summary>最多扫描的客户端 jar 数量，避免扫盘过久。</summary>
    private const int MaxSkinTiles = 24;
    private static readonly string DefaultDirectory = Path.Combine(SkinTextureService.RootDirectory, "default");

    // ---------------- 离线内置贴图（客户端 jar） ----------------

    /// <summary>取某件内置皮肤的 PNG 字节：先读磁盘缓存，没有再从客户端 jar 提取。</summary>
    internal static async Task<byte[]?> ResolveDefaultBytesAsync(
        OfflineSkinChoice choice, CancellationToken cancellationToken)
    {
        var cachePath = Path.Combine(DefaultDirectory, choice.Id + ".png");
        if (File.Exists(cachePath))
        {
            try
            {
                var cached = await File.ReadAllBytesAsync(cachePath, cancellationToken);
                if (cached.Length > 0) return cached;
            }
            catch (IOException)
            {
                // 缓存读取失败继续走 jar 提取
            }
        }

        var bytes = await Task.Run(() => ExtractFromClientJars(choice), cancellationToken);
        if (bytes is null) return null;

        try
        {
            Directory.CreateDirectory(DefaultDirectory);
            await File.WriteAllBytesAsync(cachePath, bytes, cancellationToken);
        }
        catch (IOException)
        {
            // 缓存写失败不影响本次使用
        }

        return bytes;
    }

    /// <summary>读取启动器内嵌的 Steve / Alex 贴图（没有任何客户端时的最后兜底）。</summary>
    internal static async Task<byte[]?> ReadEmbeddedDefaultAsync(bool slim, CancellationToken cancellationToken)
    {
        try
        {
            var name = slim ? "alex" : "steve";
            await using var stream = AssetLoader.Open(new Uri(
                $"avares://Mofumofu.Launcher/Assets/Skins/{name}.png"));
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            return buffer.ToArray();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>从已安装的客户端 jar 里提取内置贴图路径（新版 wide/slim 子目录 + 旧版扁平路径）。</summary>
    private static byte[]? ExtractFromClientJars(OfflineSkinChoice choice)
    {
        var preferred = choice.Slim ? "slim" : "wide";
        var other = choice.Slim ? "wide" : "slim";

        foreach (var jarPath in EnumerateClientJars())
        {
            try
            {
                using var archive = ZipFile.OpenRead(jarPath);

                foreach (var model in new[] { preferred, other })
                {
                    foreach (var entryPath in new[]
                             {
                                 $"assets/minecraft/textures/entity/player/{model}/{choice.Id}.png",
                                 $"assets/minecraft/textures/entity/{choice.Id}.png",
                             })
                    {
                        var entry = archive.GetEntry(entryPath);
                        if (entry is null) continue;

                        using var stream = entry.Open();
                        using var buffer = new MemoryStream();
                        stream.CopyTo(buffer);
                        if (buffer.Length > 0) return buffer.ToArray();
                    }
                }
            }
            catch (IOException)
            {
                // 坏 jar / 正在写入的 jar 跳过
            }
            catch (InvalidDataException)
            {
                // 不是 zip 归档，跳过
            }
        }

        return null;
    }

    /// <summary>候选客户端 jar（新到旧，限制数量避免扫盘过久）。</summary>
    private static IEnumerable<string> EnumerateClientJars()
    {
        var jars = new List<(string Path, DateTime Time)>();
        var minecraft = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

        void Collect(string directory, SearchOption option)
        {
            try
            {
                if (!Directory.Exists(directory)) return;

                foreach (var jar in Directory.EnumerateFiles(directory, "*.jar", option))
                {
                    try
                    {
                        jars.Add((jar, File.GetLastWriteTimeUtc(jar)));
                    }
                    catch (IOException)
                    {
                        // 单个文件读取失败忽略
                    }
                }
            }
            catch (IOException)
            {
                // 目录不可枚举忽略
            }
        }

        try
        {
            var versions = Path.Combine(minecraft, "versions");
            if (Directory.Exists(versions))
            {
                foreach (var versionDirectory in Directory.EnumerateDirectories(versions))
                {
                    Collect(versionDirectory, SearchOption.TopDirectoryOnly);
                    Collect(Path.Combine(versionDirectory, ".fabric", "remappedJars"), SearchOption.AllDirectories);
                }
            }

            Collect(Path.Combine(minecraft, ".fabric", "remappedJars"), SearchOption.AllDirectories);
        }
        catch (IOException)
        {
            // .minecraft 不可枚举时直接放弃
        }

        return jars
            .OrderByDescending(jar => jar.Time)
            .Select(jar => jar.Path)
            .Take(MaxSkinTiles)
            .ToList();
    }
}
