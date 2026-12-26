using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace MofuCore.Download.Atomic;

/// <summary>
/// 目录合并式安装的事务：整合包的下载、解压与覆盖全部先写入目标目录同卷的暂存目录，
/// 暂存阶段全部成功后再逐文件提交到目标目录；被覆盖的旧文件先移入同卷备份目录，
/// 提交中途失败或任一步骤出错时恢复旧文件、删除新文件与暂存/备份目录，保证不留下半成品。
/// 适用于"把一组相对路径文件合并进已有目录并允许覆盖同名文件"的安装场景。
/// 目标目录在事务开始时不存在或为空目录时，回滚还会删除该空目录，避免留下空壳目录。
/// </summary>
public sealed class AtomicInstallTransaction : IDisposable
{
    private const string NamePrefix = ".mofu-install-";
    private const string StagingSuffix = ".staging";
    private const string BackupSuffix = ".backup";
    private const string LockSuffix = ".lock";
    private const string InternalLockDirectory = ".mofu-locks";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InProcessLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _targetRoot;
    private readonly string _parentDirectory;
    private readonly string _stagingRoot;
    private readonly string _backupRoot;
    private readonly string _lockPath;
    private readonly bool _targetExisted;
    private readonly bool _parentExisted;
    private readonly bool _targetWasEmptyAtBegin;
    private readonly SemaphoreSlim _inProcessLock;

    private FileStream? _processLock;
    private bool _locksReleased;
    private bool _isCommitted;
    private bool _rolledBack;
    private bool _disposed;

    private readonly List<CommitRecord> _applied = [];
    private readonly List<string> _createdDirectories = [];

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// 测试/失败注入钩子：提交阶段在替换每个文件之前调用，参数为最终目标文件的完整路径。
    /// 回调抛出异常等价于提交中途失败，事务会回滚先前已提交的文件。
    /// </summary>
    internal Action<string>? BeforeCommitFile { get; set; }

    /// <summary>测试钩子：关闭跨进程锁句柄之后、释放锁之前调用（参数为锁文件路径）。</summary>
    internal Action<string>? AfterLockHandleClosedForTests { get; set; }

    /// <summary>最终提交到的目标目录（gameDir）。暂存期间该目录不会被本事务写入。</summary>
    public string TargetDirectory => _targetRoot;

    /// <summary>与目标目录同卷、同级创建的暂存目录，所有安装产物先写到这里。</summary>
    public string StagingDirectory => _stagingRoot;

    public bool IsCommitted => _isCommitted;

    private AtomicInstallTransaction(
        string targetRoot,
        string parentDirectory,
        string stagingRoot,
        string backupRoot,
        string lockPath,
        bool targetExisted,
        bool parentExisted,
        bool targetWasEmptyAtBegin,
        SemaphoreSlim inProcessLock,
        FileStream processLock)
    {
        _targetRoot = targetRoot;
        _parentDirectory = parentDirectory;
        _stagingRoot = stagingRoot;
        _backupRoot = backupRoot;
        _lockPath = lockPath;
        _targetExisted = targetExisted;
        _parentExisted = parentExisted;
        _targetWasEmptyAtBegin = targetWasEmptyAtBegin;
        _inProcessLock = inProcessLock;
        _processLock = processLock;
    }

    /// <summary>同步开始事务；异步场景优先使用 <see cref="BeginAsync"/>。</summary>
    public static AtomicInstallTransaction Begin(string targetDirectory)
        => BeginAsync(targetDirectory, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// 创建暂存目录并占用目标目录的进程内/跨进程安装锁。目标目录本身在 <see cref="Commit"/> 之前不会被创建或修改。
    /// </summary>
    public static async Task<AtomicInstallTransaction> BeginAsync(
        string targetDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            throw new ArgumentException("目标目录不能为空。", nameof(targetDirectory));
        }

        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory.Trim()));
        string? root = Path.GetPathRoot(target);
        if (target.Length == 0 || string.Equals(target, root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("目标目录不能是磁盘根目录：" + targetDirectory, nameof(targetDirectory));
        }

        string? parent = Path.GetDirectoryName(target);
        if (string.IsNullOrEmpty(parent))
        {
            throw new ArgumentException("无法确定目标目录的上级目录：" + targetDirectory, nameof(targetDirectory));
        }

        if (File.Exists(target))
        {
            throw new InvalidOperationException("目标路径是一个文件，无法作为安装目录：" + target);
        }

        bool targetExisted = Directory.Exists(target);
        if (targetExisted && IsReparsePoint(target))
        {
            throw new InvalidOperationException("目标目录是符号链接或联接点，拒绝原子安装：" + target);
        }

        // 调用方通常会在安装前预建空的实例目录；记住它原本为空，回滚时可以安全地把它一起清掉。
        bool targetWasEmptyAtBegin = targetExisted && !Directory.EnumerateFileSystemEntries(target).Any();

        string token = Guid.NewGuid().ToString("N");
        string stagingRoot = Path.Combine(parent, NamePrefix + token + StagingSuffix);
        string backupRoot = Path.Combine(parent, NamePrefix + token + BackupSuffix);
        string lockPath = Path.Combine(parent, NamePrefix + LockToken(target) + LockSuffix);

        // Windows 路径大小写不敏感，进程内锁与跨进程锁令牌都按同一规则归一化。
        string lockKey = OperatingSystem.IsWindows() ? target.ToUpperInvariant() : target;
        SemaphoreSlim inProcessLock = InProcessLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        await inProcessLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        FileStream? processLock = null;
        bool parentExisted = Directory.Exists(parent);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(parent);

            try
            {
                // 跨进程互斥：同目标目录的锁文件同名，FileShare.None 阻止第二个安装器同时写入。
                // 使用 DeleteOnClose，进程异常退出后由系统自动释放/删除锁文件。
                processLock = new FileStream(
                    lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                    FileOptions.DeleteOnClose);
            }
            catch (IOException error)
            {
                throw new InvalidOperationException(
                    "目标实例正在被另一个安装或更新任务占用，请稍后重试：" + target, error);
            }

            Directory.CreateDirectory(stagingRoot);
            return new AtomicInstallTransaction(
                target, parent, stagingRoot, backupRoot, lockPath,
                targetExisted, parentExisted, targetWasEmptyAtBegin, inProcessLock, processLock);
        }
        catch
        {
            processLock?.Dispose();
            inProcessLock.Release();
            TryDeleteDirectory(stagingRoot);
            if (!parentExisted)
            {
                TryDeleteEmptyDirectory(parent);
            }
            throw;
        }
    }

    /// <summary>
    /// 把相对路径解析到暂存目录内；拒绝绝对路径与越出暂存目录的路径。
    /// </summary>
    public string ResolveStagingPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("相对路径不能为空。", nameof(relativePath));
        }

        string normalized = relativePath
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized))
        {
            throw new InvalidOperationException("暂存路径必须是相对路径：" + relativePath);
        }

        string full = Path.GetFullPath(Path.Combine(_stagingRoot, normalized));
        if (!full.StartsWith(_stagingRoot + Path.DirectorySeparatorChar, PathComparison))
        {
            throw new InvalidOperationException("暂存路径越出暂存目录：" + relativePath);
        }

        return full;
    }

    /// <summary>
    /// 提交暂存目录到目标目录。预检全部通过后才开始改动目标目录；任一文件替换失败都会
    /// 恢复所有被覆盖的文件并删除本次新增的文件与目录，然后重新抛出原始异常。
    /// </summary>
    public void Commit()
    {
        ThrowIfDisposed();
        if (_isCommitted)
        {
            throw new InvalidOperationException("安装事务已经提交，不能重复提交。");
        }

        if (_rolledBack)
        {
            throw new InvalidOperationException("安装事务已经回滚，不能提交。");
        }

        try
        {
            List<(string FullPath, string Relative)> stagedFiles = EnumerateStagedFiles();
            List<(string FullPath, string Relative)> stagedDirectories = EnumerateStagedDirectories();

            Preflight(stagedFiles, stagedDirectories);

            if (!_targetExisted)
            {
                Directory.CreateDirectory(_targetRoot);
                _createdDirectories.Add(_targetRoot);
            }
            else if (IsReparsePoint(_targetRoot))
            {
                throw new InvalidOperationException("目标目录在安装期间变成了符号链接或联接点，已中止提交：" + _targetRoot);
            }

            foreach ((string fullPath, string relative) in stagedDirectories)
            {
                string targetDirectory = Path.Combine(_targetRoot, relative);
                if (Directory.Exists(targetDirectory))
                {
                    continue;
                }

                Directory.CreateDirectory(targetDirectory);
                _createdDirectories.Add(targetDirectory);
            }

            foreach ((string stagedFile, string relative) in stagedFiles)
            {
                string targetPath = Path.Combine(_targetRoot, relative);
                BeforeCommitFile?.Invoke(targetPath);

                string? backupPath = null;
                if (File.Exists(targetPath))
                {
                    backupPath = Path.Combine(_backupRoot, relative);
                    string? backupDirectory = Path.GetDirectoryName(backupPath);
                    if (!string.IsNullOrEmpty(backupDirectory))
                    {
                        Directory.CreateDirectory(backupDirectory);
                    }

                    // 先把旧文件原子重命名到同卷备份目录，再让新文件顶替；回滚时原样搬回。
                    File.Move(targetPath, backupPath, overwrite: true);
                }

                _applied.Add(new CommitRecord(targetPath, backupPath));
                File.Move(stagedFile, targetPath, overwrite: true);
            }

            _isCommitted = true;
            CleanupAfterCommit();
        }
        catch (Exception error)
        {
            try
            {
                RollbackCore();
            }
            catch (Exception rollbackError)
            {
                throw new InvalidOperationException(
                    $"提交安装失败，且回滚未完全成功，请手动检查备份目录（{_backupRoot}）：{error.Message}",
                    new AggregateException(error, rollbackError));
            }

            throw;
        }
    }

    /// <summary>
    /// 放弃尚未提交的事务：删除暂存目录与本次创建的空目录，不触碰目标目录中已有的文件。
    /// 已提交或已回滚的事务调用本方法为空操作。
    /// </summary>
    public void Rollback()
    {
        if (_isCommitted)
        {
            throw new InvalidOperationException("安装事务已经提交，不能回滚。");
        }

        if (_rolledBack)
        {
            return;
        }

        RollbackCore();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (!_isCommitted && !_rolledBack)
        {
            try
            {
                RollbackCore();
            }
            catch
            {
                // Dispose 仅做兜底清理；回滚失败时保留备份目录供人工恢复，不掩盖调用方的原始异常。
            }
        }
        else if (!_locksReleased)
        {
            TryDeleteDirectory(_stagingRoot);
            if (_isCommitted)
            {
                TryDeleteDirectory(_backupRoot);
            }

            ReleaseLocks();
        }
    }

    private List<(string FullPath, string Relative)> EnumerateStagedFiles()
    {
        List<(string, string)> files = [];
        foreach (string path in Directory.GetFiles(_stagingRoot, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(_stagingRoot, path);
            if (IsInternalPath(relative))
            {
                continue;
            }

            files.Add((path, relative));
        }

        files.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Item2, right.Item2));
        return files;
    }

    private List<(string FullPath, string Relative)> EnumerateStagedDirectories()
    {
        List<(string, string)> directories = [];
        foreach (string path in Directory.GetDirectories(_stagingRoot, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(_stagingRoot, path);
            if (IsInternalPath(relative))
            {
                continue;
            }

            directories.Add((path, relative));
        }

        // 父目录路径一定更短；先建父目录再建子目录，回滚时逆序删除。
        directories.Sort((left, right) => left.Item2.Length.CompareTo(right.Item2.Length));
        return directories;
    }

    private void Preflight(
        List<(string FullPath, string Relative)> stagedFiles,
        List<(string FullPath, string Relative)> stagedDirectories)
    {
        if (_targetExisted && IsReparsePoint(_targetRoot))
        {
            throw new InvalidOperationException("目标目录是符号链接或联接点，拒绝原子安装：" + _targetRoot);
        }

        foreach ((_, string relative) in stagedDirectories)
        {
            string targetPath = Path.Combine(_targetRoot, relative);
            if (File.Exists(targetPath))
            {
                throw new InvalidOperationException($"无法创建目录 {relative}：目标位置已存在同名文件。");
            }

            EnsureExistingAncestorsAreSafe(targetPath, relative);
        }

        foreach ((_, string relative) in stagedFiles)
        {
            string targetPath = Path.Combine(_targetRoot, relative);
            if (Directory.Exists(targetPath))
            {
                throw new InvalidOperationException($"无法写入文件 {relative}：目标位置已存在同名目录。");
            }

            EnsureExistingAncestorsAreSafe(targetPath, relative);
            if (File.Exists(targetPath) && IsReparsePoint(targetPath))
            {
                throw new InvalidOperationException($"无法覆盖文件 {relative}：目标文件是符号链接或重解析点。");
            }
        }
    }

    private void EnsureExistingAncestorsAreSafe(string targetPath, string relative)
    {
        string? current = Path.GetDirectoryName(targetPath);
        while (!string.IsNullOrEmpty(current)
               && current.Length > _targetRoot.Length
               && current.StartsWith(_targetRoot + Path.DirectorySeparatorChar, PathComparison))
        {
            if (File.Exists(current))
            {
                throw new InvalidOperationException($"目标路径的上级 {Path.GetRelativePath(_targetRoot, current)} 是文件，无法写入 {relative}。");
            }

            if (Directory.Exists(current) && IsReparsePoint(current))
            {
                throw new InvalidOperationException($"目标路径的上级 {Path.GetRelativePath(_targetRoot, current)} 是符号链接或重解析点，拒绝写入 {relative}。");
            }

            current = Path.GetDirectoryName(current);
        }
    }

    private void CleanupAfterCommit()
    {
        TryDeleteDirectory(_stagingRoot);
        TryDeleteDirectory(_backupRoot);
        ReleaseLocks();
    }

    private void RollbackCore()
    {
        if (_rolledBack)
        {
            return;
        }

        _rolledBack = true;
        List<Exception> errors = [];

        // 逆序恢复已提交的文件：删除新文件；若曾备份旧文件则把旧文件原样搬回。
        for (int index = _applied.Count - 1; index >= 0; index--)
        {
            CommitRecord record = _applied[index];
            try
            {
                if (File.Exists(record.TargetPath))
                {
                    File.Delete(record.TargetPath);
                }

                if (record.BackupPath is not null && File.Exists(record.BackupPath))
                {
                    string? directory = Path.GetDirectoryName(record.TargetPath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    File.Move(record.BackupPath, record.TargetPath, overwrite: true);
                }
            }
            catch (Exception error)
            {
                errors.Add(new IOException($"恢复 {record.TargetPath} 失败：{error.Message}", error));
            }
        }

        _applied.Clear();

        // 逆序删除本次创建且仍为空的目录（包括目标根目录本身）。
        for (int index = _createdDirectories.Count - 1; index >= 0; index--)
        {
            string directory = _createdDirectories[index];
            try
            {
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
            catch (Exception error)
            {
                errors.Add(new IOException($"删除新建目录 {directory} 失败：{error.Message}", error));
            }
        }

        _createdDirectories.Clear();

        // 原目标目录若在事务开始时为空（常见于调用方预建的实例目录），回滚后仍为空则把它删除，不留空壳。
        if (_targetWasEmptyAtBegin && Directory.Exists(_targetRoot) && !IsReparsePoint(_targetRoot))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(_targetRoot).Any())
                {
                    Directory.Delete(_targetRoot);
                }
            }
            catch (Exception error)
            {
                errors.Add(new IOException($"删除空目标目录 {_targetRoot} 失败：{error.Message}", error));
            }
        }

        TryDeleteDirectory(_stagingRoot);

        if (errors.Count == 0)
        {
            TryDeleteDirectory(_backupRoot);
        }

        ReleaseLocks();

        if (errors.Count > 0)
        {
            throw new AggregateException("回滚安装时未能完全恢复原有文件，备份目录已保留：" + _backupRoot, errors);
        }
    }

    private void ReleaseLocks()
    {
        if (_locksReleased)
        {
            return;
        }

        _locksReleased = true;

        FileStream? processLock = Interlocked.Exchange(ref _processLock, null);
        if (processLock is not null)
        {
            try
            {
                // DeleteOnClose 在关闭句柄时删除锁文件；其后绝不能再按路径 unlink：
                // Unix 上文件锁不阻止删除，等待者可能已用同一路径创建并锁住新文件，补删会破坏跨进程互斥。
                processLock.Dispose();
            }
            catch
            {
                // 锁文件句柄已不持有；DeleteOnClose 失败不影响安装结果。
            }
        }

        AfterLockHandleClosedForTests?.Invoke(_lockPath);
        _inProcessLock.Release();

        if (!_parentExisted && !_targetExisted)
        {
            TryDeleteEmptyDirectory(_parentDirectory);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(AtomicInstallTransaction));
        }
    }

    private static bool IsInternalPath(string relativePath)
    {
        string normalized = relativePath
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .Replace('\\', '/');
        return normalized.Equals(InternalLockDirectory, StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(InternalLockDirectory + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static string LockToken(string targetPath)
    {
        string key = OperatingSystem.IsWindows() ? targetPath.ToUpperInvariant() : targetPath;
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(digest, 0, 8).ToLowerInvariant();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // 成功提交后的清理为尽力而为，避免因杀毒软件/索引器短暂占用而把成功安装报告为失败。
        }
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch
        {
            // 目录非空或被占用时保留即可。
        }
    }

    private sealed record CommitRecord(string TargetPath, string? BackupPath);
}
