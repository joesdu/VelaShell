using System.Collections.Concurrent;
using Avalonia.Threading;
using VelaShell.Core.Models;
using VelaShell.Core.ZModem;
using VelaShell.ViewModels;

namespace VelaShell.Services.ZModem;

/// <summary>
/// 将 ZMODEM 传输进度桥接到宿主既有的 <see cref="FileTransferViewModel" />(带 100ms 节流)。
/// </summary>
internal sealed class ZModemTransferObserver(FileTransferViewModel fileTransfer) : IZModemObserver
{
    private const int ProgressMinIntervalMs = 100;

    private readonly FileTransferViewModel _fileTransfer =
        fileTransfer ?? throw new ArgumentNullException(nameof(fileTransfer));
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _startedAt = [];
    private readonly ConcurrentDictionary<Guid, long> _lastProgressTick = [];
    private volatile bool _isUpload;

    /// <inheritdoc />
    public void OnSessionStarted(ZModemSession session) =>
        _isUpload = session.Direction == ZModemDirection.Send;

    /// <inheritdoc />
    public void OnFileStarted(ZModemItem item)
    {
        _startedAt[item.Id] = DateTimeOffset.UtcNow;
        Guid id = item.Id;
        string fileName = item.FileName;
        string? localPath = item.LocalPath;
        long bytes = item.BytesTransferred;
        long? size = item.Size;
        bool isUpload = _isUpload;

        Dispatcher.UIThread.Post(() =>
        {
            var task = new TransferTask
            {
                Id = id,
                Type = isUpload ? TransferType.Upload : TransferType.Download,
                LocalPath = localPath ?? string.Empty,
                RemotePath = fileName,
                Status = TransferStatus.InProgress,
                Progress = BuildProgress(fileName, bytes, size, 0)
            };
            _fileTransfer.AddTransfer(task);
        });
    }

    /// <inheritdoc />
    public void OnFileProgress(ZModemItem item)
    {
        long now = Environment.TickCount64;
        long last = _lastProgressTick.GetOrAdd(item.Id, now - ProgressMinIntervalMs - 1);
        if (now - last < ProgressMinIntervalMs || !_lastProgressTick.TryUpdate(item.Id, now, last))
        {
            return;
        }
        double speed = ComputeSpeed(item);
        Guid id = item.Id;
        long bytes = item.BytesTransferred;
        long? size = item.Size;
        string fileName = item.FileName;

        Dispatcher.UIThread.Post(() =>
        {
            TransferItemViewModel? vm = _fileTransfer.FindTransfer(id);
            if (vm is null)
            {
                return;
            }
            vm.UpdateProgress(BuildProgress(fileName, bytes, size, speed));
            if (vm.Status != TransferStatus.InProgress)
            {
                vm.Status = TransferStatus.InProgress;
            }
        });
    }

    /// <inheritdoc />
    public void OnFileCompleted(ZModemItem item)
    {
        _startedAt.TryRemove(item.Id, out _);
        _lastProgressTick.TryRemove(item.Id, out _);
        Guid id = item.Id;
        long bytes = item.BytesTransferred;
        long? size = item.Size;
        string fileName = item.FileName;

        Dispatcher.UIThread.Post(() =>
        {
            TransferItemViewModel? vm = _fileTransfer.FindTransfer(id);
            if (vm is null)
            {
                return;
            }
            long total = size ?? bytes;
            vm.UpdateProgress(new TransferProgress
            {
                FileName = fileName,
                BytesTransferred = bytes,
                TotalBytes = Math.Max(total, bytes),
                Percentage = 100,
                SpeedBytesPerSecond = 0,
                EstimatedTimeRemaining = TimeSpan.Zero
            });
            vm.Status = TransferStatus.Completed;
            _fileTransfer.NotifyTaskSettled();
        });
    }

    /// <inheritdoc />
    public void OnFileSkipped(ZModemItem item)
    {
        _startedAt.TryRemove(item.Id, out _);
        _lastProgressTick.TryRemove(item.Id, out _);
        Guid id = item.Id;
        Dispatcher.UIThread.Post(() =>
        {
            TransferItemViewModel? vm = _fileTransfer.FindTransfer(id);
            if (vm is not null)
            {
                vm.Status = TransferStatus.Cancelled;
                _fileTransfer.NotifyTaskSettled();
            }
        });
    }

    /// <inheritdoc />
    public void OnSessionCompleted(ZModemSession session) => _ = session;

    /// <inheritdoc />
    public void OnSessionFailed(ZModemSession session, Exception? error)
    {
        _ = error;
        Guid[] ids = [.. session.Items.Select(i => i.Id)];
        TransferStatus terminalStatus = session.Status == ZModemState.Cancelled
            ? TransferStatus.Cancelled
            : TransferStatus.Failed;

        Dispatcher.UIThread.Post(() =>
        {
            foreach (Guid id in ids)
            {
                TransferItemViewModel? vm = _fileTransfer.FindTransfer(id);
                if (vm is { Status: TransferStatus.InProgress or TransferStatus.Queued })
                {
                    vm.Status = terminalStatus;
                }
            }
            _fileTransfer.NotifyTaskSettled();
        });
    }

    private double ComputeSpeed(ZModemItem item)
    {
        if (!_startedAt.TryGetValue(item.Id, out DateTimeOffset started))
        {
            return 0;
        }
        double elapsed = Math.Max((DateTimeOffset.UtcNow - started).TotalSeconds, 0.001);
        return item.BytesTransferred / elapsed;
    }

    private static TransferProgress BuildProgress(string fileName, long bytesTransferred, long? size, double speed)
    {
        bool known = size is > 0;
        long total = known ? size!.Value : Math.Max(bytesTransferred, 1);
        int percentage = known ? (int)Math.Clamp(bytesTransferred * 100L / total, 0, 100) : 0;
        TimeSpan eta = known && speed > 0
            ? TimeSpan.FromSeconds(Math.Max(total - bytesTransferred, 0) / speed)
            : TimeSpan.Zero;
        return new TransferProgress
        {
            FileName = fileName,
            BytesTransferred = bytesTransferred,
            TotalBytes = total,
            Percentage = percentage,
            SpeedBytesPerSecond = speed,
            EstimatedTimeRemaining = eta
        };
    }
}
