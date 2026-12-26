using MofuCore.Download.Atomic;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 第三轮原子安装事务回归：释放跨进程锁后不得再按路径 unlink 锁文件。
/// 在 Unix 上文件锁不阻止删除，额外删除会把等待者刚创建并持有的新锁文件删掉，导致第三个安装器与等待者并发写入。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class Round3DownloadAtomicTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "round3-download-atomic-" + Guid.NewGuid().ToString("N"));

    public Round3DownloadAtomicTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task Releasing_transaction_lock_does_not_delete_lock_file_created_by_next_waiter()
    {
        string target = Path.Combine(_root, "game");
        string? nextWaiterLockPath = null;
        string? createdContent = null;

        AtomicInstallTransaction transaction = await AtomicInstallTransaction.BeginAsync(target);
        transaction.AfterLockHandleClosedForTests = lockPath =>
        {
            // 模拟等待中的第二个安装器：旧锁关闭后立即用同名路径创建并持有自己的锁文件。
            nextWaiterLockPath = lockPath;
            File.WriteAllText(lockPath, "second-installer");
            createdContent = File.ReadAllText(lockPath);
        };

        transaction.Dispose();

        Assert.NotNull(nextWaiterLockPath);
        Assert.Equal("second-installer", createdContent);
        Assert.True(File.Exists(nextWaiterLockPath), "等待者刚创建的锁文件不应被前一个事务按路径删除");
        Assert.Equal("second-installer", File.ReadAllText(nextWaiterLockPath));
        File.Delete(nextWaiterLockPath);
    }

    [Fact]
    public async Task Disposing_transaction_removes_its_own_lock_file()
    {
        string target = Path.Combine(_root, "game-clean");
        string parent = Path.GetDirectoryName(target)!;

        using (AtomicInstallTransaction transaction = await AtomicInstallTransaction.BeginAsync(target))
        {
            Assert.NotEmpty(Directory.GetFiles(parent, ".mofu-install-*.lock"));
        }

        Assert.Empty(Directory.GetFiles(parent, ".mofu-install-*.lock"));
    }
}
