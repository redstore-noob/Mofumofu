using System.Reflection;

namespace MofuCore.Launch;

/// <summary>
/// Forge + OptiFine 在 ModLauncher 上需要 transformer-discovery-service 发现 OptiFine。
/// HMCL 把该 jar 作为内嵌资源，在启动前写到 libraries；这里保持同样的离线可用行为，
/// 不依赖 Mofu 下载器无法识别的额外 Maven 仓库。
/// </summary>
internal static class LaunchTransformerDiscoveryService
{
    internal const string ResourceName = "MofuCore.Resources.Launch.HMCLTransformerDiscoveryService-1.0.jar";

    internal const string Coordinate = "org.jackhuang.hmcl:transformer-discovery-service:1.0";

    internal static string RelativePath => Path.Combine(
        "org", "jackhuang", "hmcl", "transformer-discovery-service", "1.0", "transformer-discovery-service-1.0.jar");

    /// <summary>判断规范化后的库清单是否引用了内嵌的 discovery service。</summary>
    internal static bool IsReferenced(LaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        foreach (System.Text.Json.JsonElement library in profile.Libraries)
        {
            if (library.ValueKind != System.Text.Json.JsonValueKind.Object ||
                VersionLoader.TryGetString(library, "name") is not { } name)
            {
                continue;
            }

            int at = name.IndexOf('@');
            if (at >= 0) name = name[..at];
            if (string.Equals(name.Trim(), Coordinate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 把内嵌 jar 原子写入实例的 libraries 目录；内容已一致时不改写文件。
    /// 返回目标绝对路径；当前档案不需要 discovery service 时返回 null。
    /// </summary>
    internal static async Task<string?> EnsureExtractedAsync(
        LaunchProfile profile, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!IsReferenced(profile)) return null;

        if (string.IsNullOrWhiteSpace(profile.MinecraftDirectory))
        {
            throw new MinecraftLaunchException("无法确定 Minecraft 目录，不能写入 Forge + OptiFine 所需的 transformer-discovery-service。");
        }

        string target = Path.Combine(profile.LibrariesDirectory, RelativePath);
        try
        {
            await using Stream? resource = typeof(LaunchTransformerDiscoveryService).Assembly
                .GetManifestResourceStream(ResourceName);
            if (resource is null)
            {
                throw new MinecraftLaunchException("启动器缺少内嵌资源：" + ResourceName);
            }

            using MemoryStream buffer = new();
            await resource.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            byte[] bytes = buffer.ToArray();
            cancellationToken.ThrowIfCancellationRequested();

            if (File.Exists(target) && await IsSameContentAsync(target, bytes, cancellationToken).ConfigureAwait(false))
            {
                return target;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string staging = target + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(staging, bytes, cancellationToken).ConfigureAwait(false);
                File.Move(staging, target, overwrite: true);
            }
            finally
            {
                TryDeleteStaging(staging);
            }

            log?.Invoke("已准备 Forge + OptiFine 所需的 transformer-discovery-service 1.0。");
            return target;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            throw new MinecraftLaunchException("写入 Forge + OptiFine 所需的 transformer-discovery-service 失败：" + error.Message, error);
        }
    }

    private static async Task<bool> IsSameContentAsync(string path, byte[] expected, CancellationToken cancellationToken)
    {
        FileInfo info = new(path);
        if (info.Length != expected.Length) return false;
        byte[] existing = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return existing.AsSpan().SequenceEqual(expected);
    }

    private static void TryDeleteStaging(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}
