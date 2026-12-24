using System.Collections.Concurrent;
using System.Text.Json;
using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Core.Sftp;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>
/// 文件栏的列宽与分栏比例跨重启记忆:全局一份,存文档存储的 windowLayout 集合。
/// 「重启」用一个新的 <see cref="WindowLayoutStore" /> 读同一个存储来模拟。
/// </summary>
[TestClass]
[TestCategory("PaneKeyboardUI")]
public sealed class FilePaneLayoutMemoryTests
{
    [TestMethod]
    public async Task Store_RoundTripsTheColumnWidthsAndTheSplitRatio_AcrossInstances()
    {
        var data = new MemoryStore();
        var first = new WindowLayoutStore(data);
        await first.SaveFilePanesAsync(layout => layout.ColumnWidths = new() { ["name"] = 420, ["size"] = 130 });
        await first.SaveFilePanesAsync(layout => layout.SplitRatio = 0.3);

        var restarted = new WindowLayoutStore(data);
        Assert.IsNull(restarted.FilePanes, "新实例还没读库。");
        FilePaneLayout loaded = await restarted.LoadFilePanesAsync();

        Assert.AreEqual(420, loaded.ColumnWidths!["name"]);
        Assert.AreEqual(130, loaded.ColumnWidths["size"]);
        Assert.AreEqual(0.3, loaded.SplitRatio);
        Assert.AreSame(loaded, restarted.FilePanes, "读过一次之后就用内存里那份。");
    }

    [TestMethod]
    public Task RestoreAndSaveColumns_AppliesRememberedWidthsAndPersistsChanges() => HeadlessUi.RunOnUiAsync(async _session =>
    {
        var data = new MemoryStore();
        data.Seed("filePanes", new FilePaneLayout { ColumnWidths = new() { ["name"] = 360, ["owner"] = 120 } });
        var store = new WindowLayoutStore(data);
        _ = await store.LoadFilePanesAsync();

        await WithStoreAsync(store, async () =>
        {
            FileBrowserViewModel vm = CreatePane();
            FilePaneLayoutMemory.RestoreColumns(() => vm, vm);

            Assert.AreEqual(360d, vm.NameColumnWidth, "打开时套上记下的宽度。");
            Assert.AreEqual(120d, vm.OwnerColumnWidth);

            vm.SetColumnWidth("name", 410d);
            FilePaneLayoutMemory.SaveColumns(vm);
            await data.WaitForWriteAsync("filePanes");

            FilePaneLayout? saved = data.Read("filePanes");
            Assert.IsNotNull(saved);
            Assert.AreEqual(410d, saved.ColumnWidths!["name"]);
            Assert.AreEqual(120d, saved.ColumnWidths["owner"]);
        });
    });

    [TestMethod]
    public Task RestoreAndSaveSplit_ClampsToValidRangeAndPersists() => HeadlessUi.RunOnUiAsync(async _session =>
    {
        var data = new MemoryStore();
        data.Seed("filePanes", new FilePaneLayout { SplitRatio = 0.3 });
        var store = new WindowLayoutStore(data);
        _ = await store.LoadFilePanesAsync();

        await WithStoreAsync(store, async () =>
        {
            float restored = -1f;
            FilePaneLayoutMemory.RestoreSplit(ratio => restored = ratio);
            Assert.AreEqual(0.3f, restored, 0.001f);

            FilePaneLayoutMemory.SaveSplit(0.62);
            await data.WaitForWriteAsync("filePanes");
            FilePaneLayout? saved = data.Read("filePanes");
            Assert.IsNotNull(saved);
            Assert.AreEqual(0.62, saved.SplitRatio!.Value, 0.001);

            // 超出边界时按 MinRatio..MaxRatio 钳制。
            data.ResetWrite("filePanes");
            FilePaneLayoutMemory.SaveSplit(0.01);
            await data.WaitForWriteAsync("filePanes");
            saved = data.Read("filePanes");
            Assert.AreEqual(FilePaneLayoutMemory.MinRatio, saved!.SplitRatio!.Value, 0.001);
        });
    });

    private static FileBrowserViewModel CreatePane()
    {
        ISftpService sftp = Substitute.For<ISftpService>();
        var session = Guid.NewGuid();
        sftp.ListDirectoryAsync(session, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new List<RemoteFileInfo>()));
        return new FileBrowserViewModel(sftp, session) { IsVisible = true, TransferOptions = new() };
    }

    private static async Task WithStoreAsync(WindowLayoutStore store, Func<Task> body)
    {
        Func<WindowLayoutStore?> previous = FilePaneLayoutMemory.StoreResolver;
        FilePaneLayoutMemory.StoreResolver = () => store;
        try
        {
            await body();
        }
        finally
        {
            FilePaneLayoutMemory.StoreResolver = previous;
        }
    }

    private sealed class MemoryStore : IAppDataStore
    {
        private readonly ConcurrentDictionary<string, string> _rows = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _written = new();

        public void Seed<T>(string id, T value) => _rows[$"windowLayout/{id}"] = JsonSerializer.Serialize(value);

        public FilePaneLayout? Read(string id) =>
            _rows.TryGetValue($"windowLayout/{id}", out string? json) ? JsonSerializer.Deserialize<FilePaneLayout>(json) : null;

        public void ResetWrite(string id) =>
            _written[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitForWriteAsync(string id) =>
            _written.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(5));

        public Task<T?> GetAsync<T>(string collection, string id, CancellationToken cancellationToken = default) where T : class =>
            Task.FromResult(_rows.TryGetValue($"{collection}/{id}", out string? json) ? JsonSerializer.Deserialize<T>(json) : null);

        public Task<List<T>> GetAllAsync<T>(string collection, CancellationToken cancellationToken = default) where T : class =>
            Task.FromResult(_rows.Where(r => r.Key.StartsWith(collection + "/", StringComparison.Ordinal))
                                 .Select(r => JsonSerializer.Deserialize<T>(r.Value)!).ToList());

        public Task UpsertAsync<T>(string collection, string id, T value, CancellationToken cancellationToken = default) where T : class
        {
            _rows[$"{collection}/{id}"] = JsonSerializer.Serialize(value);
            _written.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string collection, string id, CancellationToken cancellationToken = default)
        {
            _rows.TryRemove($"{collection}/{id}", out _);
            return Task.CompletedTask;
        }
    }
}
