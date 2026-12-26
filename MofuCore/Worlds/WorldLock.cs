using System.Collections.Concurrent;
using System.Text;

namespace MofuCore.Worlds;

/// <summary>
/// 存档目录的写锁（对齐 HMCL <c>World.lock()</c> / <c>World.isLocked()</c>）：
/// 持有 <c>session.lock</c> 上的文件锁，防止启动器与正在运行的游戏同时改存档。
/// 用法：进入存档编辑页时 <see cref="TryAcquire"/>；返回 null 表示存档正被游戏占用（只读）。
/// 持有锁期间调用 <see cref="WorldMetadata.Save"/> 是被允许的；其他进程持锁时 Save 会抛
/// <see cref="WorldLockedException"/>。
/// </summary>
public sealed class WorldLock : IDisposable
{
    public const string SessionLockFileName = "session.lock";

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    /// <summary>本进程当前持有的存档锁（规范化目录 → 占位）。也用于在 Unix 上补足同进程 fcntl 锁不互斥的语义。</summary>
    private static readonly ConcurrentDictionary<string, byte> HeldLocks = new(PathComparer);

    private readonly FileStream _stream;
    private bool _disposed;

    private WorldLock(string worldDirectory, FileStream stream)
    {
        WorldDirectory = worldDirectory;
        _stream = stream;
    }

    public string WorldDirectory { get; }

    public string LockFilePath => Path.Combine(WorldDirectory, SessionLockFileName);

    /// <summary>
    /// 尝试独占指定存档目录。成功返回锁句柄（Dispose 释放）；存档被其他进程或本进程另一处持有锁时返回 null。
    /// 目录不存在时抛 <see cref="DirectoryNotFoundException"/>；文件系统拒绝访问时视为被占用并返回 null。
    /// </summary>
    public static WorldLock? TryAcquire(string worldDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worldDirectory);
        string directory = Normalize(worldDirectory);
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException("存档目录不存在：" + directory);
        }

        if (!HeldLocks.TryAdd(directory, 0))
        {
            return null;
        }

        FileStream? stream = null;
        try
        {
            string lockPath = Path.Combine(directory, SessionLockFileName);
            stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            if (!TryLock(stream))
            {
                stream.Dispose();
                HeldLocks.TryRemove(directory, out _);
                return null;
            }

            // 与原版 / HMCL 一致写入雪人标记；仅作兼容标记，失败不影响锁语义。
            try
            {
                byte[] marker = Encoding.UTF8.GetBytes("\u2603");
                stream.Position = 0;
                stream.Write(marker, 0, marker.Length);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception e) when (e is IOException or NotSupportedException)
            {
            }

            return new WorldLock(directory, stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            stream?.Dispose();
            HeldLocks.TryRemove(directory, out _);
            return null;
        }
    }

    /// <summary>存档是否被锁定（本进程持有或其他进程持有）。</summary>
    public static bool IsLocked(string worldDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worldDirectory);
        string directory = Normalize(worldDirectory);
        return HeldLocks.ContainsKey(directory) || ProbeOsLock(directory);
    }

    /// <summary>
    /// 存档是否被其他进程锁定。本进程已通过 <see cref="TryAcquire"/> 持有时返回 false，
    /// 这样编辑页可以在持锁状态下保存。
    /// </summary>
    public static bool IsLockedByOtherProcess(string worldDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worldDirectory);
        string directory = Normalize(worldDirectory);
        if (HeldLocks.ContainsKey(directory))
        {
            return false;
        }

        return ProbeOsLock(directory);
    }

    public static bool IsHeldByCurrentProcess(string worldDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worldDirectory);
        return HeldLocks.ContainsKey(Normalize(worldDirectory));
    }

    private static bool ProbeOsLock(string directory)
    {
        string lockPath = Path.Combine(directory, SessionLockFileName);
        if (!File.Exists(lockPath))
        {
            return false;
        }

        try
        {
            using FileStream stream = new(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            if (TryLock(stream))
            {
                Unlock(stream);
                return false;
            }

            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// 尝试对 session.lock 加 OS 文件锁。返回 false 表示锁已被其他句柄/进程持有或打开失败；
    /// macOS 不支持 FileStream.Lock，退化为仅进程内互斥（返回 true）。
    /// </summary>
    private static bool TryLock(FileStream stream)
    {
        if (OperatingSystem.IsMacOS())
        {
            return true;
        }

        try
        {
            stream.Lock(0, 1);
            return true;
        }
        catch (PlatformNotSupportedException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void Unlock(FileStream stream)
    {
        if (OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            stream.Unlock(0, 1);
        }
        catch (Exception e) when (e is IOException or PlatformNotSupportedException)
        {
        }
    }

    private static string Normalize(string worldDirectory)
    {
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(worldDirectory));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            Unlock(_stream);
        }
        finally
        {
            _stream.Dispose();
            HeldLocks.TryRemove(WorldDirectory, out _);
        }
    }
}
