using VelaShell.Infrastructure.Persistence;

namespace VelaShell.Tests;

/// <summary>
/// <see cref="Program.IsDatabaseLockedFailure" /> 与 <see cref="Program.RunGuardedStartup" /> 的回归测试(#954)。
/// </summary>
[TestClass]
public sealed class ProgramStartupErrorHandlingTests
{
    [TestMethod]
    public void IsDatabaseLockedFailure_RecognizesRealSonnetDbRootLockContention()
    {
        string dbRoot = Path.Combine(Path.GetTempPath(), $"vela-lock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dbRoot);
        try
        {
            // 模拟另一进程已持有 SonnetDB 5.x 的根目录生命周期锁(sonnetdb.lock)。
            using var externalHolder = new FileStream(
                Path.Combine(dbRoot, "sonnetdb.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);

            IOException? caught = null;
            try
            {
                using var _ = new SonnetDbEngine(dbRoot);
                Assert.Fail("sonnetdb.lock 已被占用时打开 SonnetDbEngine 应抛出 IOException。");
            }
            catch (IOException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(caught);
            Assert.IsTrue(Program.IsDatabaseLockedFailure(caught));
        }
        finally
        {
            try
            {
                Directory.Delete(dbRoot, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录清理兜底。
            }
        }
    }

    [TestMethod]
    [DataRow("/home/user/.velashell/sonnetdb/sonnetdb.lock")]
    [DataRow(@"C:\Users\Joe\.velashell\sonnetdb\documents\app_config\keyspace.lock")]
    [DataRow("/home/user/.velashell/sonnetdb/wal/0000000000000001.SDBWAL")]
    [DataRow(@"C:\Users\Joe\.velashell\sonnetdb\kv\000001.SDBKVWAL")]
    public void IsDatabaseLockedFailure_RecognizesDirectAndWrappedLockMarkers(string lockedPath)
    {
        var inner = new IOException($"The process cannot access the file '{lockedPath}' because it is being used by another process.");
        var wrappedByEngine = new IOException("数据库根目录已由另一个进程中的 Tsdb 实例打开，或前一实例仍在完成关闭。", inner);
        var wrappedByDi = new InvalidOperationException("Failed to resolve SonnetDbEngine.", wrappedByEngine);
        var wrappedByAggregate = new AggregateException(new InvalidOperationException("unrelated"), wrappedByDi);

        Assert.IsTrue(Program.IsDatabaseLockedFailure(inner));
        Assert.IsTrue(Program.IsDatabaseLockedFailure(wrappedByEngine));
        Assert.IsTrue(Program.IsDatabaseLockedFailure(wrappedByDi));
        Assert.IsTrue(Program.IsDatabaseLockedFailure(wrappedByAggregate));
    }

    [TestMethod]
    public void IsDatabaseLockedFailure_RejectsDerivedAndNonLockExceptions()
    {
        Assert.IsFalse(Program.IsDatabaseLockedFailure(null));
        Assert.IsFalse(Program.IsDatabaseLockedFailure(
            new DirectoryNotFoundException("Could not find a part of the path '/missing/.velashell/sonnetdb/sonnetdb.lock'.")));
        Assert.IsFalse(Program.IsDatabaseLockedFailure(
            new FileNotFoundException("Could not find file '/missing/000001.SDBWAL'.")));
        Assert.IsFalse(Program.IsDatabaseLockedFailure(
            new PathTooLongException("Path too long: '.../sonnetdb.lock'.")));
        Assert.IsFalse(Program.IsDatabaseLockedFailure(
            new IOException("数据库根目录 '/home/user/.velashell/sonnetdb' 已由当前进程中的另一个 Tsdb 实例打开。")));
        Assert.IsFalse(Program.IsDatabaseLockedFailure(
            new IOException("No space left on device : '/home/user/.velashell/settings.json'")));
    }

    [TestMethod]
    public void RunGuardedStartup_DatabaseLockedFailure_InvokesLockedHandlerWithoutRethrowing()
    {
        int lockedCalls = 0;
        int fatalCalls = 0;
        bool finallyRan = false;

        try
        {
            Program.RunGuardedStartup(
                () => throw new IOException(
                    "数据库根目录已由另一个进程中的 Tsdb 实例打开。",
                    new IOException("The process cannot access the file '/home/user/.velashell/sonnetdb/sonnetdb.lock' because it is being used by another process.")),
                onDatabaseLocked: _ => lockedCalls++,
                onFatalError: _ => fatalCalls++);
        }
        finally
        {
            finallyRan = true;
        }

        Assert.AreEqual(1, lockedCalls);
        Assert.AreEqual(0, fatalCalls);
        Assert.IsTrue(finallyRan);
    }

    [TestMethod]
    public void RunGuardedStartup_FatalException_RecordsOnceWithoutRethrowing()
    {
        int lockedCalls = 0;
        var fatalExceptions = new List<Exception>();
        bool finallyRan = false;
        var expected = new InvalidOperationException("fatal boom");

        try
        {
            Program.RunGuardedStartup(
                () => throw expected,
                onDatabaseLocked: _ => lockedCalls++,
                onFatalError: fatalExceptions.Add);
        }
        finally
        {
            finallyRan = true;
        }

        Assert.AreEqual(0, lockedCalls);
        Assert.HasCount(1, fatalExceptions);
        Assert.AreSame(expected, fatalExceptions[0]);
        Assert.IsTrue(finallyRan);
    }
}
