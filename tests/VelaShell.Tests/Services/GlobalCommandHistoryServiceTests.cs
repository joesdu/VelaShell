using VelaShell.Core.Data;
using VelaShell.Infrastructure.Persistence;
using VelaShell.Services;

namespace VelaShell.Tests.Services;

/// <summary>
/// 全局命令历史:配对(提交 → C → D)、没装集成时只记命令、ignorespace、封顶、分段落盘与关库重开读回。
/// </summary>
[TestClass]
[TestCategory("CommandHistory")]
public sealed class GlobalCommandHistoryServiceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly CommandOrigin Web = new("ops@web-1", Guid.Parse("11111111-1111-1111-1111-111111111111"), "/srv/app");

    private string _root = null!;

    [TestInitialize]
    public void SetUp() =>
        _root = Path.Combine(Path.GetTempPath(), "velashell-command-log-tests", Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Windows 上被映射的段文件要等进程退出才删得掉;临时目录,留着无妨。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static (GlobalCommandHistoryService History, CommandRunTracker Tracker) Tracked(IAppDataStore? store = null)
    {
        var history = new GlobalCommandHistoryService(store, Timeout.InfiniteTimeSpan);
        return (history, new CommandRunTracker(history, () => Web));
    }

    [TestMethod]
    public void SubmitStartFinish_RecordsExitCodeAndDuration()
    {
        (GlobalCommandHistoryService history, CommandRunTracker tracker) = Tracked();

        tracker.OnSubmitted("make test", T0);
        Assert.HasCount(1, history.Entries, "提交那一刻就记下,窗口里立刻看得到");
        Assert.IsNull(history.Entries[0].ExitCode, "还没跑完:退出码未知");

        tracker.OnStarted(T0.AddMilliseconds(5));
        tracker.OnFinished(2, T0.AddMilliseconds(1505));

        GlobalCommandHistoryEntry entry = history.Entries.Single();
        Assert.AreEqual("make test", entry.Command);
        Assert.AreEqual("ops@web-1", entry.Host);
        Assert.AreEqual(Web.ProfileId, entry.ProfileId);
        Assert.AreEqual("/srv/app", entry.WorkingDirectory);
        Assert.AreEqual(T0, entry.SubmittedAt);
        Assert.AreEqual(2, entry.ExitCode);
        Assert.AreEqual(1500, entry.DurationMs, "耗时从 C 算到 D");
        Assert.IsTrue(entry.IsFailure);
    }

    [TestMethod]
    public void WithoutShellIntegration_OnlyTheCommandIsRecorded_ExitCodeStaysUnknown()
    {
        (GlobalCommandHistoryService history, CommandRunTracker tracker) = Tracked();

        tracker.OnSubmitted("ls", T0);
        tracker.OnSubmitted("pwd", T0.AddSeconds(3));

        Assert.AreSequenceEqual(new[] { "ls", "pwd" }, history.Entries.Select(e => e.Command).ToArray());
        Assert.IsTrue(history.Entries.All(e => e.ExitCode is null && e.DurationMs is null), "没有 C / D:退出码未知,不当成功");
        Assert.IsFalse(history.Entries.Any(e => e.IsFailure));
    }

    [TestMethod]
    public void NextSubmitBeforeD_KeepsThePreviousOneWithUnknownExitCode()
    {
        (GlobalCommandHistoryService history, CommandRunTracker tracker) = Tracked();

        tracker.OnSubmitted("ssh inner", T0);
        tracker.OnStarted(T0.AddMilliseconds(1));
        // 进了一台没装集成的机器:里面敲的命令没有 C。
        tracker.OnSubmitted("uptime", T0.AddSeconds(5));
        // 退出 ssh 之后外层的 D 才到:不能算到 uptime 头上(它没见过 C)。
        tracker.OnFinished(0, T0.AddSeconds(9));

        Assert.AreEqual(2, history.Entries.Count);
        Assert.IsNull(history.Entries[0].ExitCode, "被下一条顶掉的那条照记,退出码未知");
        Assert.IsNull(history.Entries[1].ExitCode, "没见过 C 的那条不认外层的 D");
    }

    [TestMethod]
    public void PromptWithoutD_FinishesWithUnknownExitCode_ButKeepsTheDuration()
    {
        (GlobalCommandHistoryService history, CommandRunTracker tracker) = Tracked();

        tracker.OnSubmitted("ls", T0);
        tracker.OnStarted(T0);
        tracker.OnFinished(null, T0.AddMilliseconds(40)); // A 补发的结束

        Assert.IsNull(history.Entries[0].ExitCode);
        Assert.AreEqual(40, history.Entries[0].DurationMs);
    }

    [TestMethod]
    public void BashWithoutPs0_AcceptsDWithoutC_TimingFromTheSubmit()
    {
        (GlobalCommandHistoryService history, CommandRunTracker tracker) = Tracked();

        // 老 bash 没有 PS0:集成只发 A / D,这个标签从来没见过 C。
        tracker.OnSubmitted("grep foo bar", T0);
        tracker.OnFinished(1, T0.AddMilliseconds(250));

        Assert.AreEqual(1, history.Entries[0].ExitCode);
        Assert.AreEqual(250, history.Entries[0].DurationMs);
    }

    [TestMethod]
    public void EmptyEnterD_WithoutAPendingCommand_IsIgnored()
    {
        (GlobalCommandHistoryService history, CommandRunTracker tracker) = Tracked();

        tracker.OnSubmitted("true", T0);
        tracker.OnStarted(T0);
        tracker.OnFinished(0, T0.AddMilliseconds(3));
        // 空回车:bash 的集成照样发 D(报的是上一条的退出码)。不能改写已经定稿的那条。
        tracker.OnFinished(7, T0.AddSeconds(2));

        Assert.AreEqual(0, history.Entries.Single().ExitCode);
    }

    [TestMethod]
    public void StartAndFinishArrivingBeforeTheDelayedSubmit_AreClaimed()
    {
        (GlobalCommandHistoryService history, CommandRunTracker tracker) = Tracked();

        // 回显校验晚 200ms 才报提交:快的命令这时已经跑完了。
        tracker.OnStarted(T0);
        tracker.OnFinished(0, T0.AddMilliseconds(30));
        tracker.OnSubmitted("echo hi", T0.AddMilliseconds(200));

        Assert.AreEqual(0, history.Entries.Single().ExitCode);
        Assert.AreEqual(30, history.Entries.Single().DurationMs);
    }

    [TestMethod]
    public void StaleOrphans_AreNotClaimed()
    {
        (GlobalCommandHistoryService history, CommandRunTracker tracker) = Tracked();

        tracker.OnStarted(T0);
        tracker.OnFinished(3, T0.AddMilliseconds(30));
        tracker.OnSubmitted("later", T0 + CommandRunTracker.OrphanWindow + TimeSpan.FromSeconds(1));

        Assert.IsNull(history.Entries.Single().ExitCode);
    }

    [TestMethod]
    [DataRow(" export TOKEN=abc")]
    [DataRow("\tsecret")]
    [DataRow("   ")]
    [DataRow("")]
    public void IgnoreSpace_AndBlankLines_AreNotRecorded(string line)
    {
        (GlobalCommandHistoryService history, CommandRunTracker tracker) = Tracked();

        tracker.OnSubmitted(line, T0);

        Assert.IsEmpty(history.Entries);
    }

    [TestMethod]
    public void IgnoredLine_StillOwnsItsOwnStartAndFinish()
    {
        (GlobalCommandHistoryService history, CommandRunTracker tracker) = Tracked();

        tracker.OnSubmitted("ls", T0);
        tracker.OnSubmitted(" curl -H 'Authorization: x' api", T0.AddSeconds(1));
        tracker.OnStarted(T0.AddSeconds(1));
        tracker.OnFinished(6, T0.AddSeconds(2));
        tracker.OnSubmitted("pwd", T0.AddSeconds(2.1));

        Assert.AreSequenceEqual(new[] { "ls", "pwd" }, history.Entries.Select(e => e.Command).ToArray());
        Assert.IsTrue(history.Entries.All(e => e.ExitCode is null), "不记的那一行的 C / D 不能被前后两条认领");
    }

    [TestMethod]
    public void Cap_DropsTheOldest()
    {
        var history = new GlobalCommandHistoryService(null, Timeout.InfiniteTimeSpan);
        for (int i = 0; i < GlobalCommandHistoryService.MaxEntries + 25; i++)
        {
            history.Record($"cmd {i}", "h", null, null, T0.AddSeconds(i));
        }

        Assert.HasCount(GlobalCommandHistoryService.MaxEntries, history.Entries);
        Assert.AreEqual("cmd 25", history.Entries[0].Command, "最旧的 25 条删掉");
        Assert.AreEqual($"cmd {GlobalCommandHistoryService.MaxEntries + 24}", history.Entries[^1].Command);
    }

    [TestMethod]
    public void CompletingAPrunedEntry_DoesNothing()
    {
        var history = new GlobalCommandHistoryService(null, Timeout.InfiniteTimeSpan);
        GlobalCommandHistoryEntry first = history.Record("first", "h", null, null, T0)!;
        for (int i = 0; i < GlobalCommandHistoryService.MaxEntries; i++)
        {
            history.Record($"cmd {i}", "h", null, null, T0);
        }
        int changes = 0;
        history.Changed += () => changes++;

        history.Complete(first, 1, TimeSpan.FromSeconds(1));

        Assert.AreEqual(0, changes);
        Assert.IsFalse(history.Entries.Contains(first));
    }

    [TestMethod]
    public async Task Persistence_RoundTripsAcrossAReopen_InChunks()
    {
        Guid profile = Guid.NewGuid();
        using (var engine = new SonnetDbEngine(_root))
        {
            var history = new GlobalCommandHistoryService(new SonnetDbAppDataStore(engine), Timeout.InfiniteTimeSpan);
            await history.LoadAsync();
            for (int i = 0; i < GlobalCommandHistoryService.ChunkSize + 3; i++)
            {
                history.Record($"cmd {i}", "pi@nano", profile, "/home/pi", T0.AddSeconds(i));
            }
            history.Complete(history.Entries[^1], 127, TimeSpan.FromMilliseconds(12));
            await history.FlushAsync();
        }

        using (var engine = new SonnetDbEngine(_root))
        {
            var store = new SonnetDbAppDataStore(engine);
            List<GlobalCommandHistoryService.ChunkDocument> documents =
                await store.GetAllAsync<GlobalCommandHistoryService.ChunkDocument>(GlobalCommandHistoryService.Collection);
            Assert.HasCount(2, documents, $"{GlobalCommandHistoryService.ChunkSize} 条一段:两段");

            var reloaded = new GlobalCommandHistoryService(store, Timeout.InfiniteTimeSpan);
            await reloaded.LoadAsync();

            Assert.HasCount(GlobalCommandHistoryService.ChunkSize + 3, reloaded.Entries);
            GlobalCommandHistoryEntry last = reloaded.Entries[^1];
            Assert.AreEqual($"cmd {GlobalCommandHistoryService.ChunkSize + 2}", last.Command);
            Assert.AreEqual("pi@nano", last.Host);
            Assert.AreEqual(profile, last.ProfileId);
            Assert.AreEqual("/home/pi", last.WorkingDirectory);
            Assert.AreEqual(T0.AddSeconds(GlobalCommandHistoryService.ChunkSize + 2), last.SubmittedAt);
            Assert.AreEqual(127, last.ExitCode);
            Assert.AreEqual(12, last.DurationMs);

            // 读回之后接着记:序号接在后面,不覆盖已有的段。
            GlobalCommandHistoryEntry next = reloaded.Record("after reopen", "pi@nano", profile, null, T0)!;
            Assert.IsGreaterThan(last.Seq, next.Seq);
        }
    }

    [TestMethod]
    public async Task Flush_RewritesOnlyTheChunksThatChanged()
    {
        var store = new CountingStore();
        var history = new GlobalCommandHistoryService(store, Timeout.InfiniteTimeSpan);
        await history.LoadAsync();
        for (int i = 0; i < GlobalCommandHistoryService.ChunkSize * 3; i++)
        {
            history.Record($"cmd {i}", "h", null, null, T0);
        }
        await history.FlushAsync();
        store.Upserts.Clear();

        history.Record("one more", "h", null, null, T0);
        await history.FlushAsync();

        Assert.AreSequenceEqual(new[] { GlobalCommandHistoryService.DocumentId(3) }, store.Upserts.ToArray(),
            "新命令只落在最后一段,前面几段不重写");
    }

    [TestMethod]
    public async Task Clear_DeletesEveryChunk()
    {
        var store = new CountingStore();
        var history = new GlobalCommandHistoryService(store, Timeout.InfiniteTimeSpan);
        await history.LoadAsync();
        for (int i = 0; i < GlobalCommandHistoryService.ChunkSize + 1; i++)
        {
            history.Record($"cmd {i}", "h", null, null, T0);
        }
        await history.FlushAsync();

        await history.ClearAsync();

        Assert.IsEmpty(history.Entries);
        Assert.IsEmpty(store.Documents, "清空后盘上一段都不剩");
    }

    [TestMethod]
    public async Task UnreadableStore_KeepsWorkingInMemory_AndNeverWrites()
    {
        var store = new CountingStore { FailReads = true };
        var history = new GlobalCommandHistoryService(store, Timeout.InfiniteTimeSpan);
        await history.LoadAsync();

        history.Record("ls", "h", null, null, T0);
        await history.FlushAsync();

        Assert.HasCount(1, history.Entries, "读失败不影响本次运行里记");
        Assert.IsEmpty(store.Upserts, "读不出来就不知道盘上有哪些段,不贸然写");
    }

    [TestMethod]
    public async Task EntriesRecordedBeforeLoad_AreAppendedAfterTheStoredOnes()
    {
        var store = new CountingStore();
        var seed = new GlobalCommandHistoryService(store, Timeout.InfiniteTimeSpan);
        await seed.LoadAsync();
        seed.Record("old", "h", null, null, T0);
        await seed.FlushAsync();

        var history = new GlobalCommandHistoryService(store, Timeout.InfiniteTimeSpan);
        history.Record("early", "h", null, null, T0.AddSeconds(1));
        await history.FlushAsync(); // 读完之前不落盘
        await history.LoadAsync();
        await history.FlushAsync();

        Assert.AreSequenceEqual(new[] { "old", "early" }, history.Entries.Select(e => e.Command).ToArray());
        var reloaded = new GlobalCommandHistoryService(store, Timeout.InfiniteTimeSpan);
        await reloaded.LoadAsync();
        Assert.AreSequenceEqual(new[] { "old", "early" }, reloaded.Entries.Select(e => e.Command).ToArray());
    }

    /// <summary>内存里的文档存储:记下每次写了哪份文档。</summary>
    private sealed class CountingStore : IAppDataStore
    {
        public Dictionary<string, string> Documents { get; } = [];

        public List<string> Upserts { get; } = [];

        public bool FailReads { get; init; }

        public Task<T?> GetAsync<T>(string collection, string id, CancellationToken cancellationToken = default) where T : class =>
            throw new NotSupportedException();

        public Task<List<T>> GetAllAsync<T>(string collection, CancellationToken cancellationToken = default) where T : class
        {
            if (FailReads)
            {
                throw new IOException("disk on fire");
            }
            return Task.FromResult(Documents.Values
                .Select(json => System.Text.Json.JsonSerializer.Deserialize<T>(json, Options)!)
                .ToList());
        }

        public Task UpsertAsync<T>(string collection, string id, T value, CancellationToken cancellationToken = default) where T : class
        {
            Documents[id] = System.Text.Json.JsonSerializer.Serialize(value, Options);
            Upserts.Add(id);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string collection, string id, CancellationToken cancellationToken = default)
        {
            Documents.Remove(id);
            return Task.CompletedTask;
        }

        private static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web);
    }
}
