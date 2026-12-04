using Avalonia.Threading;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Services;

namespace VelaShell.ViewModels;

public partial class FileBrowserViewModel
{
    internal async Task<RemoteDragDownload> PrepareDragDownloadAsync(IReadOnlyList<RemoteFileInfoViewModel> entries, CancellationToken ct)
    {
        FileTransferViewModel? sink = TransferSink;
        int concurrency = Math.Clamp(TransferOptions.MaxConcurrentTransfers, 1, 16);
        var download = new RemoteDragDownload(UploadDirectoryService, _sessionId, _lifetime.Token, ct,
            token => sink?.AcquireTransferSlotAsync(concurrency, token) ?? Task.FromResult<IDisposable>(new EmptyDragSlot()),
            TransferOptions.TransferMaxRetries)
        {
            Delay = RetryDelay,
            PreserveTimestamps = TransferOptions.PreserveTimestamps,
            ResumeEnabled = TransferOptions.ResumeEnabled,
        };
        if (sink is not null)
        {
            download.Updated = new DragPresentation(download, sink,
            message => ErrorMessage = message).Update;
        }
        else
        {
            download.Updated = update =>
            {
                if (update.Stage == RemoteDragStage.Failed && update.Error is { } error)
                { Dispatcher.UIThread.Post(() => ErrorMessage = Strings.Format("Sftp_DragFailed", error.Message)); }
            };
        }
        sink?.BeginPreparing();
        try
        {
            await download.PrepareAsync([.. entries.Where(file => !file.IsParentEntry).Select(file => file.Model)],
                count => Dispatcher.UIThread.Post(() => sink?.UpdatePreparingCount(count)));
            return download;
        }
        catch
        {
            download.Dispose();
            throw;
        }
        finally { sink?.EndPreparing(); }
    }

    /// <summary>
    /// 拖到系统文件管理器、目标给出落点目录之后(X11 XdndDirectSave):把这批条目下载进去。
    /// 与「下载到…」同一条路 —— 冲突策略、进度浮窗、限速、重试、记进续传队列,UI 线程不等任何下载。
    /// </summary>
    internal Task<bool> DeliverDroppedEntriesAsync(IReadOnlyList<RemoteFileInfoViewModel> entries, string directory, CancellationToken ct = default) =>
        DownloadEntriesAsync([.. entries.Where(entry => !entry.IsParentEntry).Select(entry => (entry, entry.Name))], directory, persist: true, ct);

    /// <summary>
    /// macOS 文件承诺:Finder 给出的是带文件名的完整路径(可能为避开同名改过名),按它原样落盘。
    /// </summary>
    internal Task<bool> DeliverDroppedEntryAsync(RemoteFileInfoViewModel entry, string path, CancellationToken ct = default) =>
        DownloadEntriesAsync([(entry, Path.GetFileName(path))], Path.GetDirectoryName(path)!, persist: false, ct);

    /// <summary>
    /// Linux 回退:目标不认 XdndDirectSave 时只能交本地路径,先把条目取进 <paramref name="directory" />(暂存,不记续传队列)。
    /// </summary>
    /// <returns>每个条目在暂存目录里的本地路径;没有全部取到时为 null。</returns>
    internal async Task<IReadOnlyList<string>?> StageForExternalDragAsync(
        IReadOnlyList<RemoteFileInfoViewModel> entries, string directory, CancellationToken ct = default)
    {
        var targets = new List<(RemoteFileInfoViewModel Entry, string LocalName)>();
        var paths = new List<string>();
        foreach (RemoteFileInfoViewModel entry in entries.Where(entry => !entry.IsParentEntry))
        {
            if (!LocalPathSafety.TryResolveDestination(directory, entry.Name, out string path))
            {
                return null;
            }
            targets.Add((entry, entry.Name));
            paths.Add(path);
        }
        return await DownloadEntriesAsync(targets, directory, persist: false, ct) ? paths : null;
    }

    private sealed class EmptyDragSlot : IDisposable { public void Dispose() { } }

    // Shell stream callbacks run on a COM consumer thread. UI updates are posted, never synchronously awaited there.
    private sealed class DragPresentation(RemoteDragDownload download, FileTransferViewModel sink, Action<string> error)
    {
        private readonly Dictionary<RemoteDragEntry, TransferItemViewModel> _rows = [];
        private CancellationTokenSource? _batchCancellation;
        private CancellationTokenRegistration _registration;
        private Guid _batch;
        internal void Update(RemoteDragUpdate update) => Dispatcher.UIThread.Post(() => Apply(update));
        private void Apply(RemoteDragUpdate update)
        {
            bool final = update.Stage is RemoteDragStage.Completed or RemoteDragStage.Failed or RemoteDragStage.Cancelled;
            if (!final && download.IsCompleted) { return; }
            if (!_rows.TryGetValue(update.Entry, out TransferItemViewModel? row))
            {
                if (_batchCancellation is null && !download.IsCompleted)
                {
                    _batchCancellation = new();
                    _registration = _batchCancellation.Token.Register(download.Dispose);
                    _batch = sink.BeginBatch(download.Entries.Count(entry => !entry.IsDirectory), _batchCancellation);
                }
                var task = new TransferTask
                {
                    Id = Guid.NewGuid(),
                    Type = TransferType.Download,
                    LocalPath = download.CacheDirectory,
                    RemotePath = update.Entry.RemotePath,
                    Status = TransferStatus.InProgress,
                    Progress = SizeProgress(update.Entry, update.Stage == RemoteDragStage.Completed),
                };
                sink.AddTransfer(task);
                row = sink.FindTransfer(task.Id)!;
                row.CancelItem = download.Dispose;
                _rows.Add(update.Entry, row);
            }
            if (update.Progress is { } progress) { row.UpdateProgress(progress); }
            if (update.Stage is RemoteDragStage.Ready or RemoteDragStage.Completed) { row.UpdateProgress(SizeProgress(update.Entry, true)); }
            row.IsAwaitingExternalDelivery = update.Stage == RemoteDragStage.Ready;
            switch (update.Stage)
            {
                case RemoteDragStage.Retrying: row.MarkRetrying(update.Attempt, update.RetryLimit); break;
                case RemoteDragStage.Downloading or RemoteDragStage.Ready: row.Status = TransferStatus.InProgress; break;
                case RemoteDragStage.Completed: row.Status = TransferStatus.Completed; break;
                case RemoteDragStage.Cancelled: row.Status = TransferStatus.Cancelled; break;
                case RemoteDragStage.Failed: row.Status = TransferStatus.Failed; break;
            }
            if (final)
            {
                if (update.Stage == RemoteDragStage.Failed && update.Error is { } failure)
                {
                    error(Strings.Format("Sftp_DragFailed", failure.Message));
                }
                row.CancelItem = null;
                sink.NotifyTaskSettled();
                if (_batchCancellation is not null)
                {
                    sink.EndBatch(_batch);
                    _registration.Dispose();
                    _batchCancellation.Dispose();
                    _batchCancellation = null;
                }
            }
        }
        private static TransferProgress SizeProgress(RemoteDragEntry entry, bool complete) => new()
        {
            FileName = Path.GetFileName(entry.RemotePath),
            TotalBytes = entry.Size,
            BytesTransferred = complete ? entry.Size : 0,
            Percentage = complete ? 100 : 0,
            SpeedBytesPerSecond = 0,
            EstimatedTimeRemaining = TimeSpan.Zero,
        };
    }
}
