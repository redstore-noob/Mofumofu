using System.Security.Cryptography;

namespace MofuCore.Download.Cache;

/// <summary>
/// 内容寻址文件缓存（CAS）：按内容哈希存放已校验的下载产物，供多个实例 / 多次安装共享去重。
/// 布局：<c>&lt;gameDir&gt;/cache/files/&lt;hash[..2]&gt;/&lt;hash&gt;</c>，sha1（40 位）与 sha256（64 位）都支持。
/// 所有读取都先校验哈希再返回路径（verify-before-use），写入先落临时文件再原子改名，并发写相同内容时先到者胜出。
/// 缓存只是加速层：任何失败都返回 false，调用方必须能回退到正常下载。
/// 该类型只存在于 MofuCore，Modrinth / CurseForge / Java 等安装器可直接复用。
/// </summary>
public sealed class ContentAddressedCache
{
    public const string DefaultRelativeRoot = "cache/files";

    private const int Sha1HexLength = 40;
    private const int Sha256HexLength = 64;
    private const int BufferSize = 128 * 1024;

    public ContentAddressedCache(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("CAS 根目录不能为空。", nameof(root));
        Root = Path.GetFullPath(root.Trim());
    }

    public string Root { get; }

    /// <summary>某个游戏目录对应的默认 CAS 根目录：<c>&lt;gameDir&gt;/cache/files</c>。</summary>
    public static string ResolveRoot(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory)) throw new ArgumentException("游戏目录不能为空。", nameof(gameDirectory));
        return Path.Combine(Path.GetFullPath(gameDirectory.Trim()), "cache", "files");
    }

    public static ContentAddressedCache ForGameDirectory(string gameDirectory) => new(ResolveRoot(gameDirectory));

    /// <summary>是否为受支持的十六进制内容哈希：40 位 sha1 或 64 位 sha256。</summary>
    public static bool IsSupportedHash(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash)) return false;
        if (hash.Length is not (Sha1HexLength or Sha256HexLength)) return false;
        for (int i = 0; i < hash.Length; i++)
        {
            char c = hash[i];
            bool hex = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!hex) return false;
        }
        return true;
    }

    /// <summary>按哈希长度选择算法（40 位 sha1 / 64 位 sha256）。</summary>
    public static string AlgorithmFor(string hash) => hash.Length == Sha256HexLength ? "SHA256" : "SHA1";

    /// <summary>计算文件内容哈希；<paramref name="hash"/> 的长度决定算法。</summary>
    public static string ComputeFileHash(string path, string hash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        return ComputeStreamHash(stream, hash);
    }

    /// <summary>计算字节数组内容哈希；<paramref name="hash"/> 的长度决定算法。</summary>
    public static string ComputeBytesHash(ReadOnlySpan<byte> content, string hash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);
        if (hash.Length == Sha1HexLength) return Convert.ToHexString(SHA1.HashData(content)).ToLowerInvariant();
        if (hash.Length == Sha256HexLength) return Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        throw new ArgumentException("不支持的哈希长度（仅支持 40 位 SHA-1 与 64 位 SHA-256）。", nameof(hash));
    }

    /// <summary>校验文件内容哈希是否与期望一致。</summary>
    public static bool VerifyFile(string path, string expectedHash)
    {
        if (!IsSupportedHash(expectedHash) || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        try
        {
            string actual = ComputeFileHash(path, expectedHash);
            return string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>哈希对应的缓存文件路径（不保证存在）。</summary>
    public string GetPath(string hash)
    {
        if (!IsSupportedHash(hash)) throw new ArgumentException("不是受支持的内容哈希。", nameof(hash));
        string normalized = hash.ToLowerInvariant();
        return Path.Combine(Root, normalized[..2], normalized);
    }

    /// <summary>verify-before-use：缓存命中且内容哈希正确时返回缓存路径，否则返回 null。</summary>
    public string? TryGetPath(string? hash)
    {
        if (!IsSupportedHash(hash)) return null;
        string path = GetPath(hash!);
        if (!VerifyFile(path, hash!)) return null;
        return path;
    }

    /// <summary>
    /// 把缓存中的文件原子复制到目标路径（先写同目录临时文件、再改名覆盖）。
    /// 命中且复制成功返回 true；未命中 / 缓存损坏 / IO 失败返回 false，由调用方回退到网络下载。
    /// </summary>
    public bool TryCopyTo(string? hash, string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath)) return false;
        string? cached = TryGetPath(hash);
        if (cached is null) return false;

        string? directory = Path.GetDirectoryName(destinationPath);
        string temp = destinationPath + ".cas-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.Copy(cached, temp, true);
            File.Move(temp, destinationPath, true);
            return true;
        }
        catch
        {
            TryDelete(temp);
            return false;
        }
    }

    /// <summary>
    /// 把已下载并校验过的临时文件登记进缓存：先校验源文件哈希，再复制到缓存临时文件并原子改名。
    /// 已存在有效条目时直接返回 true（去重）。失败返回 false，不影响调用方继续完成安装。
    /// </summary>
    public bool TryStoreFile(string? sourcePath, string? expectedHash)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !IsSupportedHash(expectedHash)) return false;
        if (!VerifyFile(sourcePath, expectedHash!)) return false;
        if (TryGetPath(expectedHash) is not null) return true;

        string target = GetPath(expectedHash!);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(sourcePath, temp, true);
            try
            {
                File.Move(temp, target, false);
            }
            catch (IOException) when (File.Exists(target))
            {
                // 并发写入同一内容：先到者胜出；只要落盘条目有效即视为成功。
                TryDelete(temp);
                return TryGetPath(expectedHash) is not null;
            }
            return true;
        }
        catch
        {
            TryDelete(temp);
            return false;
        }
    }

    /// <summary>把内存中的内容写入缓存（写入前校验哈希）。</summary>
    public bool TryStoreBytes(ReadOnlySpan<byte> content, string? expectedHash)
    {
        if (!IsSupportedHash(expectedHash)) return false;
        string actual = ComputeBytesHash(content, expectedHash!);
        if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase)) return false;
        if (TryGetPath(expectedHash) is not null) return true;

        string target = GetPath(expectedHash!);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (FileStream stream = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(true);
            }
            try
            {
                File.Move(temp, target, false);
            }
            catch (IOException) when (File.Exists(target))
            {
                TryDelete(temp);
                return TryGetPath(expectedHash) is not null;
            }
            return true;
        }
        catch
        {
            TryDelete(temp);
            return false;
        }
    }

    /// <summary>删除缓存条目（忽略不存在 / 失败）。</summary>
    public void Remove(string? hash)
    {
        if (!IsSupportedHash(hash)) return;
        try
        {
            File.Delete(GetPath(hash!));
        }
        catch
        {
        }
    }

    private static string ComputeStreamHash(Stream stream, string hash)
    {
        if (hash.Length == Sha1HexLength)
        {
            using IncrementalHash incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            byte[] buffer = new byte[BufferSize];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                incremental.AppendData(buffer, 0, read);
            }
            return Convert.ToHexString(incremental.GetHashAndReset()).ToLowerInvariant();
        }
        if (hash.Length == Sha256HexLength)
        {
            using IncrementalHash incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[BufferSize];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                incremental.AppendData(buffer, 0, read);
            }
            return Convert.ToHexString(incremental.GetHashAndReset()).ToLowerInvariant();
        }
        throw new ArgumentException("不支持的哈希长度（仅支持 40 位 SHA-1 与 64 位 SHA-256）。", nameof(hash));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }
}
