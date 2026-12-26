using System.Collections.Concurrent;
using System.Runtime.InteropServices;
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
    /// 尝试对 session.lock 加 OS 文件锁。返回 false 表示锁已被其他句柄/进程持有或打开失败。
    /// Windows / Linux 使用 <see cref="FileStream.Lock"/>（不支持时退化为仅进程内互斥）；
    /// macOS 的 .NET 不支持 <see cref="FileStream.Lock"/>，改用 libc <c>fcntl(F_SETLK)</c> 字节范围锁，
    /// 与 Minecraft Java 的 <c>FileChannel.tryLock()</c> 互斥；若原生调用不可用仍退化为仅进程内互斥。
    /// </summary>
    private static bool TryLock(FileStream stream)
    {
        if (OperatingSystem.IsMacOS())
        {
            return DarwinTryLock(stream, unlock: false);
        }

        if (OperatingSystem.IsLinux())
        {
            if (TryLinuxOfdLock(stream, unlock: false, out bool conflict))
            {
                return true;
            }

            if (conflict)
            {
                return false;
            }
            // 内核 / 文件系统不支持 OFD 锁：退回传统 fcntl 字节范围锁（跨进程仍然有效）。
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
            DarwinTryLock(stream, unlock: true);
            return;
        }

        if (OperatingSystem.IsLinux() && TryLinuxOfdLock(stream, unlock: true, out _))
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

    // macOS (Darwin) struct flock 布局：off_t l_start; off_t l_len; pid_t l_pid; short l_type; short l_whence;
    [StructLayout(LayoutKind.Sequential)]
    private struct DarwinFlock
    {
        public long Start;
        public long Length;
        public int Pid;
        public short Type;
        public short Whence;
    }

    private const int DarwinFSetlk = 8;
    private const short DarwinFUnlck = 2;
    private const short DarwinFWrlck = 3;
    private const short DarwinSeekSet = 0;
    private const int DarwinEacces = 13;
    private const int DarwinEagain = 35;

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int DarwinFcntl(int fd, int cmd, ref DarwinFlock flock);

    // Linux (x86_64 / arm64) struct flock 布局：short l_type; short l_whence; off_t l_start; off_t l_len; pid_t l_pid;
    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxFlock
    {
        public short Type;
        public short Whence;
        public long Start;
        public long Length;
        public int Pid;
    }

    private const int LinuxFOfdSetlk = 37;
    private const short LinuxFUnlck = 2;
    private const short LinuxFWrlck = 1;
    private const short LinuxFSeekSet = 0;
    private const int LinuxEagain = 11;
    private const int LinuxEacces = 13;

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int LinuxFcntl(int fd, int cmd, ref LinuxFlock flock);

    /// <summary>
    /// Linux 上优先使用 OFD 字节范围锁（F_OFD_SETLK）：锁属于打开的文件描述，而不是整个进程。
    /// 传统 fcntl 锁在同一进程的不同句柄之间互不冲突，导致 Delete 的探针无法发现同进程另一个句柄持有的
    /// 锁；OFD 锁既与本进程其它句柄冲突，也与游戏 / 其它进程的传统 fcntl 锁（F_SETLK）冲突。
    /// 返回 false 且 conflict=true 表示确有冲突；返回 false 且 conflict=false 表示当前内核 / 文件系统
    /// 不支持 OFD 锁，调用方应退回传统 fcntl 锁。
    /// </summary>
    private static bool TryLinuxOfdLock(FileStream stream, bool unlock, out bool conflict)
    {
        conflict = false;
        bool added = false;
        try
        {
            stream.SafeFileHandle.DangerousAddRef(ref added);
            int fd = (int)stream.SafeFileHandle.DangerousGetHandle();
            LinuxFlock flock = new()
            {
                Type = unlock ? LinuxFUnlck : LinuxFWrlck,
                Whence = LinuxFSeekSet,
                Start = 0,
                Length = 1,
                Pid = 0,
            };
            if (LinuxFcntl(fd, LinuxFOfdSetlk, ref flock) == 0)
            {
                return true;
            }

            int errno = Marshal.GetLastPInvokeError();
            if (!unlock && (errno == LinuxEagain || errno == LinuxEacces))
            {
                conflict = true;
            }

            return false;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            return false;
        }
        catch (IOException)
        {
            conflict = !unlock;
            return false;
        }
        finally
        {
            if (added)
            {
                stream.SafeFileHandle.DangerousRelease();
            }
        }
    }

    /// <summary>macOS 上对 session.lock 加 / 解整个字节范围的写锁；失败返回 false（被其他进程持有）。</summary>
    private static bool DarwinTryLock(FileStream stream, bool unlock)
    {
        bool added = false;
        try
        {
            stream.SafeFileHandle.DangerousAddRef(ref added);
            int fd = (int)stream.SafeFileHandle.DangerousGetHandle();
            DarwinFlock flock = new()
            {
                Start = 0,
                Length = 1,
                Pid = 0,
                Type = unlock ? DarwinFUnlck : DarwinFWrlck,
                Whence = DarwinSeekSet,
            };
            if (DarwinFcntl(fd, DarwinFSetlk, ref flock) == 0)
            {
                return true;
            }

            int errno = Marshal.GetLastPInvokeError();
            if (!unlock && (errno == DarwinEagain || errno == DarwinEacces))
            {
                return false;
            }

            // 其它错误（含结构体/系统调用不兼容）按平台不支持降级为仅进程内互斥。
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            return true;
        }
        catch (IOException)
        {
            return unlock;
        }
        finally
        {
            if (added)
            {
                stream.SafeFileHandle.DangerousRelease();
            }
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
