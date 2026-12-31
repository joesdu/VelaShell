using Avalonia.Headless;
using ReactiveUI.Primitives;
using VelaShell.Core.Models;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;

namespace VelaShell.Tests.Views;

[TestClass]
public sealed class UploadPickerSelectionTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(UploadPickerSelectionTests).Assembly);

    [TestMethod]
    public Task ExactMapping_RestoresItsDirectoryAndChecks_AcrossStoreInstances() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var disk = new UploadMemoryStore();
        var context = new UploadPickerContext(Guid.NewGuid(), "/app/./out/..", "server");
        var store = new UploadPickerStateStore(disk);
        await store.SaveAsync(context, tree.A, [tree.FileA, Path.Combine(tree.A, "missing")], true);
        await store.SaveAsync(null, tree.B, [tree.FileB], false);

        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, new(disk), context with { RemotePath = "/app/" });
        await picker.InitializeAsync();
        await picker.FlushAsync();

        Assert.AreEqual(tree.A, browser.CurrentPath);
        Assert.AreSequenceEqual([tree.FileA], [.. picker.CheckedEntries.Select(entry => entry.FullPath)]);
        Assert.IsTrue(picker.Mappings.Single().IsCurrent);
        Assert.IsEmpty(browser.SelectedEntries, "恢复勾选不改变列表高亮。");
        UploadPickerState restored = await new UploadPickerStateStore(disk).LoadAsync();
        Assert.AreSequenceEqual([tree.FileA], restored.Mappings.Single().CheckedPaths);
    });

    [TestMethod]
    public Task DifferentConnectionAndChildDirectory_DoNotInheritMappings() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var profile = Guid.NewGuid();
        await store.SaveAsync(new(profile, "/app", "one"), tree.A, [tree.FileA], true);
        await store.SaveAsync(null, tree.B, [tree.FileB], false);
        foreach (UploadPickerContext context in new[]
        {
            new UploadPickerContext(profile, "/app/child", "one"),
            new UploadPickerContext(Guid.NewGuid(), "/app", "two"),
        })
        {
            using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
            using var picker = new UploadPickerSelection(browser, store, context);
            await picker.InitializeAsync();
            await picker.FlushAsync();
            Assert.AreEqual(tree.B, browser.CurrentPath);
            Assert.IsEmpty(picker.CheckedEntries, "首次自动建立的映射没有勾选。");
        }
    });

    [TestMethod]
    public Task ManualNavigation_ClearsChecks_RefreshPreservesExistingAndNewFilesStayUnchecked() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        await browser.NavigateToAsync(tree.A);
        using var picker = new UploadPickerSelection(browser, new(null), new(null, "/app", "one"));
        picker.SetAll(true);
        Assert.IsTrue(picker.AllChecked);
        Assert.IsFalse(picker.IsChecked(browser.Entries.Single(entry => entry.IsParentEntry)));
        browser.SelectedEntries.Add(browser.Entries.Single(entry => entry.FullPath == tree.FileA));
        await File.WriteAllTextAsync(Path.Combine(tree.A, "new.txt"), "new");
        await browser.RefreshAsync();
        Assert.IsNull(picker.AllChecked, "刷新新出现的文件不自动勾选。");
        Assert.AreSequenceEqual([tree.FileA], [.. picker.CheckedEntries.Where(entry => !entry.IsDirectory).Select(entry => entry.FullPath)]);
        await browser.NavigateToAsync(tree.A + Path.DirectorySeparatorChar);
        Assert.IsNotEmpty(picker.CheckedEntries, "同一目录的尾分隔符不应清空勾选。");
        File.Delete(tree.FileA);
        await browser.RefreshAsync();
        Assert.DoesNotContain(entry => entry.FullPath == tree.FileA, picker.CheckedEntries);
        await browser.NavigateToAsync(tree.B);
        Assert.IsEmpty(picker.CheckedEntries);
        await browser.NavigateToAsync(tree.A);
        Assert.IsEmpty(picker.CheckedEntries, "手动返回旧目录也从未勾选开始。");
        await picker.FlushAsync();
    });

    [TestMethod]
    public Task OpeningAnotherMapping_RestoresChecksAndChangesTarget_WithoutChangingSource() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var disk = new UploadMemoryStore();
        var store = new UploadPickerStateStore(disk);
        var profile = Guid.NewGuid();
        var target = new UploadPickerContext(profile, "/app", "one");
        await store.SaveAsync(target, tree.A, [tree.FileA], true);
        await store.SaveAsync(target with { RemotePath = "/web" }, tree.B, [tree.FileB], true);
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, target);
        await picker.InitializeAsync();
        await picker.FlushAsync();
        await picker.ApplyMappingAsync(picker.Mappings.Single(item => item.RemotePath == "/web"));
        await picker.FlushAsync();
        Assert.AreEqual(tree.B, browser.CurrentPath);
        Assert.AreSequenceEqual([tree.FileB], [.. picker.CheckedEntries.Select(entry => entry.FullPath)]);
        UploadPickerState state = await new UploadPickerStateStore(disk).LoadAsync();
        Assert.AreEqual(tree.A, state.Mappings.Single(item => item.RemotePath == "/app").LocalPath);
        Assert.AreSequenceEqual([tree.FileA], state.Mappings.Single(item => item.RemotePath == "/app").CheckedPaths);
        Assert.AreEqual("/web", picker.TargetRemotePath);
        Assert.AreSequenceEqual(["/app", "/web"], [.. picker.Mappings.Select(item => item.RemotePath)]);
        Assert.IsTrue(picker.Mappings[1].IsCurrent);
    });

    [TestMethod]
    public Task UnavailableMapping_FallsBackWithoutEverRewritingTheBinding() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var context = new UploadPickerContext(Guid.NewGuid(), "/app", "one");
        string missing = Path.Combine(tree.A, "gone");
        await store.SaveAsync(context, missing, [], true);
        await store.SaveAsync(null, tree.B, [], false);
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, context);
        await picker.InitializeAsync();
        await picker.FlushAsync();
        Assert.AreEqual(tree.B, browser.CurrentPath);
        Assert.IsNotNull(picker.ErrorMessage);
        Assert.AreEqual(missing, (await store.LoadAsync()).Mappings.Single().LocalPath);
        await browser.RefreshAsync();
        await picker.FlushAsync();
        Assert.AreEqual(missing, (await store.LoadAsync()).Mappings.Single().LocalPath);
        picker.SetChecked(browser.Entries.Single(entry => entry.FullPath == tree.FileB), true);
        await picker.FlushAsync();
        UploadPickerState state = await store.LoadAsync();
        Assert.AreEqual(missing, state.Mappings.Single().LocalPath, "回退目录里的勾选不改写映射绑定。");
        Assert.IsEmpty(state.Mappings.Single().CheckedPaths);
        Assert.AreEqual(tree.B, state.LocalPath, "全局最近目录照常记住。");
        Assert.AreSequenceEqual([tree.FileB], state.CheckedPaths);
        Assert.IsNull(picker.ErrorMessage);
        Assert.AreEqual("/app", picker.Submit()!.RemotePath);
        await picker.FlushAsync();
    });

    [TestMethod]
    public Task BrowsingAnotherDirectory_KeepsTheMappingBinding_AndItsOwnChecks() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var disk = new UploadMemoryStore();
        var store = new UploadPickerStateStore(disk);
        var context = new UploadPickerContext(Guid.NewGuid(), "/app", "one");
        await store.AddMappingAsync(context, tree.A, [tree.FileA]);
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, context);
        await picker.InitializeAsync();
        await picker.FlushAsync();
        string sub = Path.Combine(tree.A, "folder");
        await File.WriteAllTextAsync(Path.Combine(sub, "s.txt"), "s");
        await browser.NavigateToAsync(sub);
        picker.SetAll(true);
        await picker.FlushAsync();
        UploadDirectoryMapping mapping = (await new UploadPickerStateStore(disk).LoadAsync()).Mappings.Single();
        Assert.AreEqual(tree.A, mapping.LocalPath, "进入子目录不改写映射的本地目录。");
        Assert.AreSequenceEqual([tree.FileA], mapping.CheckedPaths, "别的目录里的勾选不覆盖映射自己的勾选。");

        await browser.NavigateToAsync(tree.A);
        picker.SetAll(false);
        picker.SetChecked(browser.Entries.Single(entry => entry.FullPath == tree.FileA), true);
        picker.SetChecked(browser.Entries.Single(entry => entry.Name == "folder"), true);
        await picker.FlushAsync();
        mapping = (await new UploadPickerStateStore(disk).LoadAsync()).Mappings.Single();
        Assert.HasCount(2, mapping.CheckedPaths, "回到映射目录后的勾选仍记到映射上。");
    });

    [TestMethod]
    public async Task TransientReadFailure_DoesNotOverwriteStoredMappings()
    {
        var disk = new UploadMemoryStore();
        var context = new UploadPickerContext(Guid.NewGuid(), "/app", "one");
        await new UploadPickerStateStore(disk).AddMappingAsync(context, Path.GetTempPath());
        var store = new UploadPickerStateStore(new FailFirstReadStore(disk));
        (_, bool savedWhileUnreadable) = await store.SaveSelectionAsync(null, null, Path.GetTempPath(), [], false);
        Assert.IsFalse(savedWhileUnreadable, "读失败期间如实报告未保存。");
        Assert.HasCount(1, (await new UploadPickerStateStore(disk).LoadAsync()).Mappings, "读失败后不能用空状态覆盖磁盘。");

        UploadPickerState recovered = await store.LoadAsync();
        Assert.HasCount(1, recovered.Mappings, "下一次操作重新读取磁盘。");
        (_, bool savedAfterRecovery) = await store.SaveSelectionAsync(null, null, Path.GetTempPath(), [], false);
        Assert.IsTrue(savedAfterRecovery);
        Assert.HasCount(1, (await new UploadPickerStateStore(disk).LoadAsync()).Mappings);
    }

    private sealed class FailFirstReadStore(UploadMemoryStore inner) : Core.Data.IAppDataStore
    {
        private bool _failed;

        public Task<T?> GetAsync<T>(string collection, string id, CancellationToken cancellationToken = default) where T : class
        {
            if (!_failed)
            {
                _failed = true;
                throw new IOException("locked");
            }
            return inner.GetAsync<T>(collection, id, cancellationToken);
        }

        public Task<List<T>> GetAllAsync<T>(string collection, CancellationToken cancellationToken = default) where T : class =>
            inner.GetAllAsync<T>(collection, cancellationToken);

        public Task UpsertAsync<T>(string collection, string id, T value, CancellationToken cancellationToken = default) where T : class =>
            inner.UpsertAsync(collection, id, value, cancellationToken);

        public Task DeleteAsync(string collection, string id, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(collection, id, cancellationToken);
    }

    [TestMethod]
    public Task FailedNavigation_PreservesDirectoryAndChecks_AndTemporaryContextCreatesNoMapping() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        await browser.NavigateToAsync(tree.A);
        using var picker = new UploadPickerSelection(browser, store, new(null, "/app", "temporary"));
        picker.SetAll(true);
        string[] before = [.. picker.CheckedEntries.Select(entry => entry.FullPath)];
        await browser.NavigateToAsync(Path.Combine(tree.A, "missing"));
        Assert.AreEqual(tree.A, browser.CurrentPath);
        Assert.AreSequenceEqual(before, [.. picker.CheckedEntries.Select(entry => entry.FullPath)]);
        picker.SetChecked(browser.Entries.Single(entry => entry.FullPath == tree.FileA), false);
        await picker.FlushAsync();
        UploadPickerState state = await store.LoadAsync();
        Assert.IsEmpty(state.Mappings);
        Assert.IsFalse(state.CheckedPaths.Contains(tree.FileA), "导航失败后修改勾选仍须持久化。");
    });

    [TestMethod]
    public Task NewPicker_UsesConfiguredDirectory_WhenThereIsNoHistory() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        using var browser = new LocalFilePaneViewModel(new TransferOptions { LocalDownloadDirectory = tree.A }, new UnwatchedLocalFileSystem());
        using var picker = new UploadPickerSelection(browser, new(null), new(Guid.NewGuid(), "/new", "server"));
        await picker.InitializeAsync();
        await picker.FlushAsync();
        Assert.AreEqual(tree.A, browser.CurrentPath);
        Assert.IsEmpty(picker.CheckedEntries);
        Assert.IsEmpty(picker.Mappings, "只打开选择器不建映射,第一次真正上传时才记。");
        Assert.IsNull(picker.ActiveMappingId);
    });

    [TestMethod]
    public Task LateMappingNavigation_CannotReplaceTheNewerDirectoryOrItsChecks() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var delayed = new TaskCompletionSource<IReadOnlyList<LocalFileSystemEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fs = new ControlledFileSystem(path => path == tree.A ? delayed.Task
            : Task.FromResult<IReadOnlyList<LocalFileSystemEntry>>([new("b.txt", tree.FileB, false, 1, DateTime.UtcNow)]));
        using var browser = new LocalFilePaneViewModel(new(), fs);
        await browser.NavigateToAsync(tree.B);
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var profile = Guid.NewGuid();
        await store.SaveAsync(new(profile, "/old", "server"), tree.A, [tree.FileA], true);
        await store.SaveAsync(new(profile, "/new", "server"), tree.B, [tree.FileB], true);
        using var picker = new UploadPickerSelection(browser, store, new(profile, "/new", "server"));
        await picker.InitializeAsync();
        Task old = picker.ApplyMappingAsync(picker.Mappings.Single(item => item.RemotePath == "/old"));
        // 等旧的列表请求开始,再发起新导航。
        await Task.Yield();
        await picker.ApplyMappingAsync(picker.Mappings.Single(item => item.RemotePath == "/new"));
        delayed.SetResult([new("a.txt", tree.FileA, false, 1, DateTime.UtcNow)]);
        await old;
        await picker.FlushAsync();
        Assert.AreEqual(tree.B, browser.CurrentPath);
        Assert.AreSequenceEqual([tree.FileB], [.. picker.CheckedEntries.Select(entry => entry.FullPath)]);
        Assert.AreEqual(tree.B, (await store.LoadAsync()).Mappings.Single(item => item.RemotePath == "/new").LocalPath);
        Assert.IsNull(picker.ErrorMessage);
    });

    [TestMethod]
    public async Task SlowWrites_AreOrderedAndMergeOtherTargets_AndFailureDoesNotBreakTheQueue()
    {
        var disk = new UploadMemoryStore();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        disk.BeforeWrite = async () =>
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                started.SetResult();
                await release.Task;
                throw new IOException("first write failed");
            }
        };
        var store = new UploadPickerStateStore(disk);
        var profile = Guid.NewGuid();
        Task first = store.AddMappingAsync(new(profile, "/one", "server"), "first");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task second = store.AddMappingAsync(new(profile, "/two", "server"), "second", ["checked"]);
        Task<UploadPickerState> reading = store.LoadAsync();
        Assert.IsFalse(second.IsCompleted);
        Assert.IsFalse(reading.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, second);
        UploadPickerState state = await reading;
        Assert.AreSequenceEqual(["checked"], state.Mappings.Single(item => item.RemotePath == "/two").CheckedPaths);
        Assert.HasCount(2, state.Mappings);
        Assert.HasCount(2, (await new UploadPickerStateStore(disk).LoadAsync()).Mappings);
    }

    [TestMethod]
    public Task MultipleMappingsForOneRemote_DuplicateBindingPreservesExistingChecks() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var context = new UploadPickerContext(Guid.NewGuid(), "/app", "one");
        (_, _, Guid firstId) = await store.AddMappingAsync(context, tree.A, [tree.FileA]);
        (_, _, Guid secondId) = await store.AddMappingAsync(context, tree.B, [tree.FileB]);
        Assert.AreNotEqual(firstId, secondId);
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, context);
        await picker.InitializeAsync();
        Assert.AreEqual(secondId, picker.ActiveMappingId, "无提交历史时选当前目录最近保存的记录。");
        await picker.AddMappingAsync("/app/./", tree.A);
        await picker.FlushAsync();
        Assert.AreEqual(firstId, picker.ActiveMappingId);
        Assert.AreSequenceEqual([tree.FileA], [.. picker.CheckedEntries.Select(item => item.FullPath)]);
        Assert.HasCount(2, (await store.LoadAsync()).Mappings);
    });

    [TestMethod]
    public Task LastSubmittedMapping_OnlyChoosesAmongTheEntryRemoteBindings_AndBrowsingDoesNotReplaceIt() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var disk = new UploadMemoryStore();
        var store = new UploadPickerStateStore(disk);
        var context = new UploadPickerContext(Guid.NewGuid(), "/app", "one");
        Guid appA = (await store.AddMappingAsync(context, tree.A, [tree.FileA])).Id;
        Guid appB = (await store.AddMappingAsync(context, tree.B, [tree.FileB])).Id;
        Guid web = (await store.AddMappingAsync(context with { RemotePath = "/web" }, tree.B, [tree.FileB])).Id;

        async Task<UploadPickerSelection> OpenAsync(UploadPickerContext entry)
        {
            var picker = new UploadPickerSelection(UnwatchedLocalFileSystem.NewPane(), new(disk), entry);
            await picker.InitializeAsync();
            return picker;
        }

        using (UploadPickerSelection picker = await OpenAsync(context))
        {
            await picker.ApplyMappingAsync(picker.Mappings.Single(item => item.Mapping.Id == appA));
            UploadSelectionResult result = picker.Submit()!;
            Assert.AreEqual("/app", result.RemotePath);
            Assert.AreEqual(appA, result.MappingId);
            await picker.FlushAsync();
            await picker.ApplyMappingAsync(picker.Mappings.Single(item => item.Mapping.Id == appB));
            picker.SetAll(false); // 相当于浏览后取消,不重新提交。
            await picker.FlushAsync();
        }
        using (UploadPickerSelection restored = await OpenAsync(context))
        {
            Assert.AreEqual(appA, restored.ActiveMappingId, "同一远端目录的多条绑定里,恢复最近一次提交的那条。");
            Assert.AreSequenceEqual([tree.FileA], [.. restored.CheckedEntries.Select(item => item.FullPath)]);
            await restored.ApplyMappingAsync(restored.Mappings.Single(item => item.Mapping.Id == web));
            Assert.AreEqual("/web", restored.Submit()!.RemotePath);
            await restored.FlushAsync();
        }
        using (UploadPickerSelection fromApp = await OpenAsync(context))
        {
            Assert.AreEqual("/app", fromApp.TargetRemotePath, "最近上传指向别的远端目录时不能接管入口目录的目标。");
            Assert.AreNotEqual(web, fromApp.ActiveMappingId);
            await fromApp.FlushAsync();
        }
        using UploadPickerSelection fromWeb = await OpenAsync(context with { RemotePath = "/web" });
        Assert.AreEqual(web, fromWeb.ActiveMappingId);
        Assert.AreEqual("/web", fromWeb.TargetRemotePath);
        await fromWeb.FlushAsync();
    });

    [TestMethod]
    public Task UnmappedEntry_IsRecordedOnFirstUpload_EvenWhenAnotherRemoteWasLastSubmitted() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var context = new UploadPickerContext(Guid.NewGuid(), "/web", "one");
        Guid web = (await store.AddMappingAsync(context, tree.A, [tree.FileA])).Id;
        await store.MarkUploadedAsync(context.ProfileId!.Value, web);
        await store.SaveSelectionAsync(null, null, tree.B, [tree.FileB], false);
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, context with { RemotePath = "/new" });
        await picker.InitializeAsync();
        await picker.FlushAsync();
        Assert.AreEqual("/new", picker.TargetRemotePath);
        Assert.AreEqual(tree.B, browser.CurrentPath);
        Assert.IsEmpty(picker.CheckedEntries);
        Assert.IsNull(picker.ActiveMappingId);
        UploadPickerState opened = await store.LoadAsync();
        Assert.HasCount(1, opened.Mappings, "打开选择器本身不新增映射。");
        Assert.AreEqual(web, opened.LastUploadedMappings[context.ProfileId.Value]);

        picker.SetAll(true);
        UploadSelectionResult? result = picker.Submit();
        Assert.IsNotNull(result);
        Assert.AreEqual("/new", result.RemotePath);
        await picker.FlushAsync();
        UploadPickerState uploaded = await store.LoadAsync();
        Assert.HasCount(2, uploaded.Mappings);
        UploadDirectoryMapping recorded = uploaded.Mappings.Single(item => item.RemotePath == "/new");
        Assert.AreEqual(tree.B, recorded.LocalPath);
        Assert.AreSequenceEqual([tree.FileB], recorded.CheckedPaths);
        Assert.AreEqual(recorded.Id, uploaded.LastUploadedMappings[context.ProfileId.Value]);
    });

    /// <summary>
    /// 手动进子目录再回到映射的本地目录:恢复映射记住的勾选,不能让紧接着的列表刷新把空勾选写回映射。
    /// </summary>
    [TestMethod]
    public Task LeavingAndReturningToTheMappingDirectory_KeepsItsRememberedChecks() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var context = new UploadPickerContext(Guid.NewGuid(), "/app", "one");
        await store.AddMappingAsync(context, tree.A, [tree.FileA]);
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, context);
        await picker.InitializeAsync();
        Assert.AreSequenceEqual([tree.FileA], [.. picker.CheckedEntries.Select(entry => entry.FullPath)]);

        await browser.NavigateToAsync(Path.Combine(tree.A, "folder"));
        await picker.FlushAsync();
        Assert.IsEmpty(picker.CheckedEntries);
        await browser.NavigateToAsync(tree.A);
        await picker.FlushAsync();

        Assert.AreSequenceEqual([tree.FileA], [.. picker.CheckedEntries.Select(entry => entry.FullPath)]);
        UploadPickerState state = await store.LoadAsync();
        Assert.AreSequenceEqual([tree.FileA], state.Mappings.Single().CheckedPaths);
    });

    /// <summary>临时连接不套用全局的上次勾选(那是别的连接写的),只回到上次的本地目录。</summary>
    [TestMethod]
    public Task TemporaryConnection_DoesNotPreCheckAnotherConnectionsFiles() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        await store.SaveSelectionAsync(new(Guid.NewGuid(), "/srv", "saved"), null, tree.A, [tree.FileA], false);
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, new(null, "/tmp", "adhoc"));
        await picker.InitializeAsync();
        await picker.FlushAsync();
        Assert.AreEqual(tree.A, browser.CurrentPath);
        Assert.IsEmpty(picker.CheckedEntries);
    });

    [TestMethod]
    public Task DeleteActiveMapping_KeepsUploadingToTheShownTarget_AndStaleWritesCannotRecreateIt() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var context = new UploadPickerContext(Guid.NewGuid(), "/app", "one");
        Guid id = (await store.AddMappingAsync(context, tree.A, [tree.FileA])).Id;
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, context);
        await picker.InitializeAsync();
        Assert.IsNotNull(picker.Submit());
        await picker.FlushAsync();
        await picker.DeleteMappingAsync(picker.Mappings.Single());
        Assert.AreEqual(tree.A, browser.CurrentPath);
        Assert.IsNull(picker.ActiveMappingId);
        Assert.IsEmpty(picker.CheckedEntries);
        picker.SetAll(true);
        UploadSelectionResult? afterDelete = picker.Submit();
        Assert.IsNotNull(afterDelete, "删除当前映射后仍可勾选并上传。");
        Assert.AreEqual("/app", afterDelete.RemotePath);
        Assert.IsNull(afterDelete.MappingId);
        await picker.FlushAsync();
        await browser.RefreshAsync();
        await store.SaveSelectionAsync(context, id, tree.B, [tree.FileB], true);
        await picker.FlushAsync();
        UploadPickerState state = await store.LoadAsync();
        // 删除后的这次上传重新记了一条新映射;删掉的那条不会被旧写入复活。
        UploadDirectoryMapping recorded = state.Mappings.Single();
        Assert.AreNotEqual(id, recorded.Id);
        Assert.AreEqual("/app", recorded.RemotePath);
        Assert.AreEqual(recorded.Id, state.LastUploadedMappings[context.ProfileId!.Value]);
        await picker.AddMappingAsync("/web", tree.B);
        Assert.IsNotNull(picker.ActiveMappingId);
        Assert.AreEqual("/web", picker.TargetRemotePath);
        Assert.IsEmpty(picker.CheckedEntries);
        await picker.FlushAsync();
    });

    [TestMethod]
    public async Task LegacyMappings_AreMigratedToStableIdsWithoutLosingChecks()
    {
        using var tree = new Tree();
        var disk = new UploadMemoryStore();
        var profile = Guid.NewGuid();
        await disk.UpsertAsync("uploadPickerState", "state", new UploadPickerState
        {
            LocalPath = tree.B,
            CheckedPaths = [tree.FileB],
            Mappings = [new() { ProfileId = profile, RemotePath = "/app", LocalPath = tree.A, CheckedPaths = [tree.FileA] }],
        });
        UploadPickerState first = await new UploadPickerStateStore(disk).LoadAsync();
        UploadPickerState second = await new UploadPickerStateStore(disk).LoadAsync();
        Assert.AreNotEqual(Guid.Empty, first.Mappings.Single().Id);
        Assert.AreEqual(first.Mappings.Single().Id, second.Mappings.Single().Id);
        Assert.AreSequenceEqual([tree.FileA], second.Mappings.Single().CheckedPaths);
        Assert.AreEqual(tree.B, second.LocalPath);
        Assert.IsEmpty(second.LastUploadedMappings);
    }

    [TestMethod]
    public Task DeletingAMappingDuringItsLoad_InvalidatesTheLocalDirectoryRequest() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new TaskCompletionSource<IReadOnlyList<LocalFileSystemEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fs = new ControlledFileSystem(path =>
        {
            if (path == tree.A) { started.TrySetResult(); return slow.Task; }
            return Task.FromResult<IReadOnlyList<LocalFileSystemEntry>>([new("b.txt", tree.FileB, false, 1, DateTime.UtcNow)]);
        });
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var context = new UploadPickerContext(Guid.NewGuid(), "/current", "one");
        await store.AddMappingAsync(context, tree.B, [tree.FileB]);
        await store.AddMappingAsync(context with { RemotePath = "/slow" }, tree.A, [tree.FileA]);
        using var browser = new LocalFilePaneViewModel(new(), fs);
        using var picker = new UploadPickerSelection(browser, store, context);
        await picker.InitializeAsync();
        UploadMappingItem item = picker.Mappings.Single(row => row.RemotePath == "/slow");
        Task opening = picker.ApplyMappingAsync(item);
        await started.Task;
        await picker.DeleteMappingAsync(item);
        slow.SetResult([new("a.txt", tree.FileA, false, 1, DateTime.UtcNow)]);
        await opening;
        await picker.FlushAsync();
        Assert.AreEqual(tree.B, browser.CurrentPath);
        Assert.AreEqual("/current", picker.TargetRemotePath);
        Assert.AreSequenceEqual([tree.FileB], [.. picker.CheckedEntries.Select(row => row.FullPath)]);
        Assert.HasCount(1, (await store.LoadAsync()).Mappings);
    });

    [TestMethod]
    public async Task InvalidAdd_DoesNotPoisonLaterPersistenceOperations()
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var context = new UploadPickerContext(Guid.NewGuid(), " ", "one");
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => { await store.AddMappingAsync(context, tree.A); });
        await store.AddMappingAsync(context with { RemotePath = "/valid" }, tree.A);
        Assert.HasCount(1, (await store.LoadAsync()).Mappings);
    }

    [TestMethod]
    public Task MappingOrderAndItemIdentity_SurviveSelectionSavingAndReopening() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var disk = new UploadMemoryStore();
        var store = new UploadPickerStateStore(disk);
        var context = new UploadPickerContext(Guid.NewGuid(), "/z", "one");
        await store.AddMappingAsync(context, tree.A, [tree.FileA]);
        await store.AddMappingAsync(context with { RemotePath = "/a" }, tree.B, [tree.FileB]);
        await store.AddMappingAsync(context, tree.B, [tree.FileB]);
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, context);
        await picker.InitializeAsync();
        await picker.FlushAsync();
        UploadMappingItem[] rows = [.. picker.Mappings];
        Guid[] ids = [.. rows.Select(item => item.Mapping.Id)];
        int collectionChanges = 0;
        picker.Mappings.CollectionChanged += (_, _) => collectionChanges++;
        await picker.ApplyMappingAsync(rows[1]);
        picker.SetAll(false);
        await browser.RefreshAsync();
        await picker.FlushAsync();
        Assert.AreEqual(0, collectionChanges, "切换、勾选和刷新不能重建或移动映射项。");
        for (int i = 0; i < rows.Length; i++) { Assert.AreSame(rows[i], picker.Mappings[i]); }
        Assert.AreSequenceEqual(ids, [.. picker.Mappings.Select(item => item.Mapping.Id)]);
        Assert.IsTrue(rows[1].IsCurrent);
        Assert.IsFalse(rows[0].IsCurrent);
        Assert.IsFalse(rows[2].IsCurrent);

        await picker.AddMappingAsync("/0", tree.A);
        Assert.AreEqual("/0", picker.Mappings[^1].RemotePath, "新增项追加末尾,不能按路径排序。");
        await picker.DeleteMappingAsync(rows[1]);
        await picker.FlushAsync();
        Guid[] remaining = [.. picker.Mappings.Select(item => item.Mapping.Id)];
        Assert.AreSequenceEqual([ids[0], ids[2]], remaining[..2]);
        using LocalFilePaneViewModel otherBrowser = UnwatchedLocalFileSystem.NewPane();
        using var reopened = new UploadPickerSelection(otherBrowser, new(disk), context);
        await reopened.InitializeAsync();
        await reopened.FlushAsync();
        Assert.AreSequenceEqual(remaining, [.. reopened.Mappings.Select(item => item.Mapping.Id)]);
    });

    [TestMethod]
    public Task RemoteFailure_DiscardsPreparedLocalContentsAndKeepsPreviousMapping() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var context = new UploadPickerContext(Guid.NewGuid(), "/old", "one");
        await store.AddMappingAsync(context, tree.A, [tree.FileA]);
        await store.AddMappingAsync(context with { RemotePath = "/denied" }, tree.B, [tree.FileB]);
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, context);
        await picker.InitializeAsync();
        await picker.FlushAsync();
        Guid? old = picker.ActiveMappingId;
        LocalFileEntry[] entries = [.. browser.Entries];
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task switching = picker.ApplyMappingAsync(picker.Mappings[1], (path, _) =>
        {
            Assert.AreEqual("/denied", path);
            started.SetResult();
            return release.Task;
        });
        await started.Task;
        Assert.AreEqual(tree.A, browser.CurrentPath, "远端成功以前不显示暂存的本地目录。");
        Assert.AreEqual(old, picker.ActiveMappingId);
        release.SetResult(false);
        await switching;
        await picker.FlushAsync();
        Assert.AreEqual(tree.A, browser.CurrentPath);
        Assert.AreEqual(old, picker.ActiveMappingId);
        Assert.AreEqual("/old", picker.TargetRemotePath);
        Assert.AreSequenceEqual([tree.FileA], [.. picker.CheckedEntries.Select(item => item.FullPath)]);
        Assert.IsTrue(entries.SequenceEqual(browser.Entries), "失败时保留原列表项。");
        Assert.IsNotNull(picker.ErrorMessage);
        Assert.IsTrue(picker.Mappings[0].IsCurrent);
        Assert.IsFalse(picker.Mappings[1].IsCurrent);
        Assert.IsEmpty((await store.LoadAsync()).LastUploadedMappings);
    });

    [TestMethod]
    public Task MissingLocalDirectory_DoesNotInvokeRemoteNavigation() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var context = new UploadPickerContext(Guid.NewGuid(), "/old", "one");
        await store.AddMappingAsync(context, tree.A, [tree.FileA]);
        await store.AddMappingAsync(context with { RemotePath = "/missing" }, Path.Combine(tree.B, "missing"));
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, context);
        await picker.InitializeAsync();
        int calls = 0;
        await picker.ApplyMappingAsync(picker.Mappings[1], (_, _) => { calls++; return Task.FromResult(true); });
        Assert.AreEqual(0, calls);
        Assert.AreEqual(tree.A, browser.CurrentPath);
        Assert.AreEqual("/old", picker.TargetRemotePath);
        Assert.IsNotNull(picker.ErrorMessage);
        await picker.FlushAsync();
    });

    [TestMethod]
    public Task NewerMapping_CancelsDelayedRemoteAndKeepsItsOwnChecks() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var context = new UploadPickerContext(Guid.NewGuid(), "/old", "one");
        await store.AddMappingAsync(context, tree.A, [tree.FileA]);
        await store.AddMappingAsync(context with { RemotePath = "/slow" }, tree.B, [tree.FileB]);
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, context);
        await picker.InitializeAsync();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task slow = picker.ApplyMappingAsync(picker.Mappings[1], (_, ct) => { started.SetResult(ct); return release.Task; });
        CancellationToken oldToken = await started.Task;
        await picker.ApplyMappingAsync(picker.Mappings[0], (_, _) => Task.FromResult(true));
        Assert.IsTrue(oldToken.IsCancellationRequested);
        release.SetResult(true); // 模拟忽略取消的服务晚到成功。
        await slow;
        await picker.FlushAsync();
        Assert.AreEqual("/old", picker.TargetRemotePath);
        Assert.AreEqual(tree.A, browser.CurrentPath);
        Assert.AreSequenceEqual([tree.FileA], [.. picker.CheckedEntries.Select(item => item.FullPath)]);
        Assert.IsNull(picker.ErrorMessage);
    });

    [TestMethod]
    public Task Closing_CancelsNavigationWithoutWaitingForAnIgnoringBackend() => _session.RunOnUiAsync(async () =>
    {
        using var tree = new Tree();
        var disk = new UploadMemoryStore();
        var store = new UploadPickerStateStore(disk);
        var context = new UploadPickerContext(Guid.NewGuid(), "/old", "one");
        await store.AddMappingAsync(context, tree.A, [tree.FileA]);
        await store.AddMappingAsync(context with { RemotePath = "/slow" }, tree.B);
        using LocalFilePaneViewModel browser = UnwatchedLocalFileSystem.NewPane();
        using var picker = new UploadPickerSelection(browser, store, context);
        await picker.InitializeAsync();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task slow = picker.ApplyMappingAsync(picker.Mappings[1], (_, ct) => { started.SetResult(ct); return release.Task; });
        CancellationToken token = await started.Task;
        await picker.PrepareCloseAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsTrue(token.IsCancellationRequested);
        Assert.IsFalse(slow.IsCompleted);
        picker.Dispose();
        release.SetResult(true);
        await slow;
        Assert.AreEqual(tree.A, browser.CurrentPath);
        Assert.AreEqual("/old", picker.TargetRemotePath);
        UploadPickerState persisted = await new UploadPickerStateStore(disk).LoadAsync();
        Assert.AreSequenceEqual([tree.FileA], persisted.CheckedPaths);
    });

    [TestMethod]
    public Task CheckedEntries_FollowCurrentDisplaySortOrder_RegardlessOfRawFilesystemEnumerationOrder() => _session.RunOnUiAsync(async () =>
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "vela-unsorted-fs-" + Guid.NewGuid().ToString("N")));
        DateTime timestamp = new(2026, 12, 31, 8, 0, 0, DateTimeKind.Utc);
        // 模拟 Linux ext4 HTree / macOS APFS 底层 readdir 非字典序返回目录项。
        var fs = new ControlledFileSystem(path => Task.FromResult<IReadOnlyList<LocalFileSystemEntry>>(
        [
            new("a002.txt", Path.Combine(path, "a002.txt"), false, 1, timestamp),
            new(".secret", Path.Combine(path, ".secret"), false, 1, timestamp, IsHiddenOrSystem: true),
            new("a000.txt", Path.Combine(path, "a000.txt"), false, 1, timestamp),
            new("sub", Path.Combine(path, "sub"), true, 0, timestamp),
            new("a001.txt", Path.Combine(path, "a001.txt"), false, 1, timestamp),
        ]));
        using var browser = new LocalFilePaneViewModel(new TransferOptions(), fs);
        browser.ShowHiddenFiles = false;
        await browser.NavigateToAsync(root);
        using var picker = new UploadPickerSelection(browser, new(null), new(null, "/app", "server"));

        LocalFileEntry a0 = browser.Entries.Single(entry => entry.Name == "a000.txt");
        LocalFileEntry a1 = browser.Entries.Single(entry => entry.Name == "a001.txt");
        LocalFileEntry a2 = browser.Entries.Single(entry => entry.Name == "a002.txt");
        picker.SetCheckedRange([a2, a0, a1], true);

        Assert.AreSequenceEqual(
            ["a000.txt", "a001.txt", "a002.txt"],
            [.. picker.CheckedEntries.Select(entry => entry.Name)],
            "CheckedEntries 应按当前列表排序顺序返回,不能泄漏底层文件系统的原始枚举顺序。");

        browser.FilterText = "001";
        Assert.AreSequenceEqual(
            ["a000.txt", "a001.txt", "a002.txt"],
            [.. picker.CheckedEntries.Select(entry => entry.Name)],
            "过滤态下未匹配过滤词的已勾选项仍须按当前排序顺序保留。");

        browser.FilterText = string.Empty;
        browser.SortCommand.Execute("name").Subscribe();
        Assert.IsTrue(browser.SortDescending);
        Assert.AreSequenceEqual(
            ["a002.txt", "a001.txt", "a000.txt"],
            [.. picker.CheckedEntries.Select(entry => entry.Name)]);

        UploadSelectionResult? submitted = picker.Submit();
        Assert.IsNotNull(submitted);
        Assert.AreSequenceEqual(
            [a2.FullPath, a1.FullPath, a0.FullPath],
            submitted.LocalPaths);
        await picker.FlushAsync();
    });

    private sealed class ControlledFileSystem(Func<string, Task<IReadOnlyList<LocalFileSystemEntry>>> enumerate) : ILocalFileSystem
    {
        public Task<IReadOnlyList<LocalFileSystemEntry>> EnumerateAsync(string path, CancellationToken cancellationToken) => enumerate(path);
        public IDisposable? Watch(string directory, Action onChanged) => null;
        public Task DeleteFileAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string destPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<long> GetFileSizeAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenWriteAsync(string path, FileMode mode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>每个连接的映射有上限:超出时淘汰最久没用过的,最近上传的那条保留。</summary>
    [TestMethod]
    public async Task AddingMappingsBeyondTheCap_EvictsTheOldest_ButKeepsTheLastUploaded()
    {
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        var profile = Guid.NewGuid();
        Guid first = (await store.AddMappingAsync(new(profile, "/r0", "s"), Path.GetTempPath())).Id;
        await store.MarkUploadedAsync(profile, first);
        Guid second = (await store.AddMappingAsync(new(profile, "/r1", "s"), Path.GetTempPath())).Id;
        for (int i = 2; i <= UploadPickerStateStore.MaxMappingsPerProfile; i++)
        {
            await store.AddMappingAsync(new(profile, "/r" + i, "s"), Path.GetTempPath());
        }
        Guid other = (await store.AddMappingAsync(new(Guid.NewGuid(), "/x", "s"), Path.GetTempPath())).Id;

        UploadPickerState state = await store.LoadAsync();
        Assert.HasCount(UploadPickerStateStore.MaxMappingsPerProfile, state.Mappings.Where(item => item.ProfileId == profile).ToArray());
        Assert.IsTrue(state.Mappings.Any(item => item.Id == first), "最近上传的映射不淘汰。");
        Assert.IsFalse(state.Mappings.Any(item => item.Id == second), "淘汰最久没用过的一条。");
        Assert.IsTrue(state.Mappings.Any(item => item.Id == other), "别的连接的映射不受影响。");
    }

    [TestMethod]
    public async Task PruneProfiles_RemovesMappingsOfDeletedConnections()
    {
        var store = new UploadPickerStateStore(new UploadMemoryStore());
        Guid kept = Guid.NewGuid();
        Guid deleted = Guid.NewGuid();
        Guid keptId = (await store.AddMappingAsync(new(kept, "/a", "s"), Path.GetTempPath())).Id;
        Guid deletedId = (await store.AddMappingAsync(new(deleted, "/b", "s"), Path.GetTempPath())).Id;
        await store.MarkUploadedAsync(deleted, deletedId);

        Assert.IsTrue(await store.PruneProfilesAsync(new HashSet<Guid> { kept }));

        UploadPickerState state = await store.LoadAsync();
        Assert.AreEqual(keptId, state.Mappings.Single().Id);
        Assert.IsFalse(state.LastUploadedMappings.ContainsKey(deleted));
    }

    /// <summary>文档损坏(反序列化失败)时从空状态重来,之后的保存能写进去,不会永远「保存失败」。</summary>
    [TestMethod]
    public async Task CorruptState_IsResetSoLaterSavesSucceed()
    {
        var disk = new UploadMemoryStore { ReadFailure = () => new System.Text.Json.JsonException("bad") };
        var store = new UploadPickerStateStore(disk);
        UploadPickerState loaded = await store.LoadAsync();
        Assert.IsEmpty(loaded.Mappings);
        disk.ReadFailure = null;
        (_, bool saved) = await store.SaveSelectionAsync(null, null, Path.GetTempPath(), [], false);
        Assert.IsTrue(saved);
        Assert.IsTrue(disk.Contains("uploadPickerState", "state"));
    }

    private sealed class Tree : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "vela-upload-state-" + Guid.NewGuid().ToString("N"));
        public string A => Path.Combine(_root, "a");
        public string B => Path.Combine(_root, "b");
        public string FileA => Path.Combine(A, "a.txt");
        public string FileB => Path.Combine(B, "b.txt");

        public Tree()
        {
            Directory.CreateDirectory(Path.Combine(A, "folder"));
            Directory.CreateDirectory(B);
            File.WriteAllText(FileA, "a");
            File.WriteAllText(FileB, "b");
        }

        public void Dispose() => Directory.Delete(_root, true);
    }
}
