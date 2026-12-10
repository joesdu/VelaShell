using ReactiveUI;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;

namespace VelaShell.ViewModels;

/// <summary>单个文件传输任务的视图模型,封装进度、速度、剩余时间及状态展示逻辑。</summary>
public class TransferItemViewModel : ReactiveObject
{
    private readonly TransferTask _task;
    private readonly TimeProvider _clock;

    // 实际耗时的起止(TimeProvider 时间戳)。起点是第一拍进度 —— 字节真的开始流动的那一刻,
    // 排队等名额(FTP 单连接对端上可能等很久)不算进去;一拍进度都没等到就落定的,退回到建行时刻。
    private readonly long _createdAt;
    private long? _startedAt;
    private int _progress;
    private string _speed = string.Empty;
    private TransferStatus _status;
    private string _timeRemaining = string.Empty;
    private long _totalSize;
    private long _transferredBytes;

    /// <summary>基于给定的传输任务初始化视图模型,并从任务的初始进度快照填充展示字段。</summary>
    /// <param name="task">要展示的底层传输任务。</param>
    /// <param name="clock">计算实际耗时用的时钟;null = 系统时钟(测试注入手动时钟)。</param>
    public TransferItemViewModel(TransferTask task, TimeProvider? clock = null)
    {
        _task = task ?? throw new ArgumentNullException(nameof(task));
        _clock = clock ?? TimeProvider.System;
        _createdAt = _clock.GetTimestamp();
        _status = task.Status;
        if (task.Progress == null)
        {
            return;
        }
        _totalSize = task.Progress.TotalBytes;
        _transferredBytes = task.Progress.BytesTransferred;
        _progress = task.Progress.Percentage;
        _speed = FormatSpeed(task.Progress.SpeedBytesPerSecond);
        _timeRemaining = FormatTimeRemaining(EstimateRemaining(task.Progress));
    }

    /// <summary>传输任务的唯一标识。</summary>
    public Guid Id => _task.Id;

    /// <summary>从远程路径中提取的文件名,用于列表展示。</summary>
    public string FileName => Path.GetFileName(_task.RemotePath);

    /// <summary>传输方向(上传/下载/远端复制),供重试与历史持久化使用。</summary>
    public TransferType Type => _task.Type;

    /// <summary>本地路径(远端复制时为远端源路径),供重试与历史持久化使用。</summary>
    public string LocalPath => _task.LocalPath;

    /// <summary>远端路径,供重试与历史持久化使用。</summary>
    public string RemotePath => _task.RemotePath;

    /// <summary>
    /// 失败后的重试动作,由发起传输的浏览器视图模型在创建时挂上(闭包捕获正确的会话与路径,
    /// 重试会重新探测续传起点)。为 null 时不可重试 —— 例如重启后从历史恢复的记录,
    /// 其会话已不存在,只能由用户重新发起同一操作(续传素材仍在,会自动接上)。
    /// </summary>
    public Func<Task>? RetryAsync { get; set; }

    /// <summary>失败且有重试动作时,面板显示"重试"按钮。</summary>
    public bool CanRetry => IsFailed && RetryAsync is not null;

    /// <summary>
    /// 只停这一项的动作(浮窗那一行的 ×),由发起传输的浏览器视图模型在这一项开跑时挂上、落定时摘掉:
    /// 触发的是这一项自己的取消源(链在批次的取消源上),同一批的其余文件照传。
    /// 为 null 时这一行没有 ×—— 已经结束的行,或者不是文件面板发起的传输。
    /// </summary>
    public Action? CancelItem
    {
        get;
        set
        {
            field = value;
            this.RaisePropertyChanged(nameof(CanCancel));
        }
    }

    /// <summary>还在跑(含排队、等待自动重试)且挂着取消动作时,行尾显示 ×。</summary>
    public bool CanCancel => IsActive && CancelItem is not null;

    /// <summary>传输方向指示符:上传为 "↑",下载为 "↓",远端复制为 "⧉",两台远端之间中转为 "⇄"。</summary>
    public string Direction => _task.Type switch
    {
        TransferType.Upload => "↑",
        TransferType.Download => "↓",
        TransferType.Copy => "⧉",
        TransferType.Relay => "⇄",
        _ => "?"
    };

    /// <summary>传输进度百分比(0-100)。</summary>
    public int Progress
    {
        get => _progress;
        private set => this.RaiseAndSetIfChanged(ref _progress, value);
    }

    /// <summary>当前传输速度的格式化文本(如 "4.2 MB/s")。</summary>
    public string Speed
    {
        get => _speed;
        private set => this.RaiseAndSetIfChanged(ref _speed, value);
    }

    /// <summary>预计剩余时间的格式化文本(如 "2m 30s");还估不出来(速度为 0)或已落定时为空。</summary>
    public string TimeRemaining
    {
        get => _timeRemaining;
        private set => this.RaiseAndSetIfChanged(ref _timeRemaining, value);
    }

    /// <summary>实际耗时:从第一拍进度到传完;还没传完时为 null。</summary>
    public TimeSpan? Elapsed { get; private set; }

    /// <summary>传输任务的当前状态,设置时会同步回底层任务并刷新相关派生属性。</summary>
    public TransferStatus Status
    {
        get => _status;
        set
        {
            if (value == TransferStatus.Completed && _status != TransferStatus.Completed)
            {
                // 落定成功的那一刻收表;之后迟到的进度回调不再改它。
                Elapsed = _clock.GetElapsedTime(_startedAt ?? _createdAt);
                _timeRemaining = string.Empty;
                this.RaisePropertyChanged(nameof(TimeRemaining));
                this.RaisePropertyChanged(nameof(Elapsed));
            }
            this.RaiseAndSetIfChanged(ref _status, value);
            _task.Status = value;
            this.RaisePropertyChanged(nameof(IsActive));
            this.RaisePropertyChanged(nameof(IsWaiting));
            this.RaisePropertyChanged(nameof(IsFailed));
            this.RaisePropertyChanged(nameof(IsCompleted));
            this.RaisePropertyChanged(nameof(IsCancelled));
            this.RaisePropertyChanged(nameof(CanRetry));
            this.RaisePropertyChanged(nameof(CanCancel));
            this.RaisePropertyChanged(nameof(ProgressText));
            this.RaisePropertyChanged(nameof(InfoLine));
        }
    }

    /// <summary>中转源尚在下载/确认完成;只展示阶段,不计入目标传输字节。</summary>
    internal bool IsPreparingSource
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ProgressText));
            this.RaisePropertyChanged(nameof(InfoLine));
        }
    }

    /// <summary>自动重试到了第几次(0 = 还没重试过)。</summary>
    public int RetryAttempt { get; private set; }

    /// <summary>自动重试的次数上限(设置 → 文件传输 → 失败自动重试)。</summary>
    public int RetryLimit { get; private set; }

    /// <summary>
    /// 这次尝试失败了、正等着自动重试:行回到「等待」态(它确实没在传),右侧读数换成「重试 n/N」。
    /// 下一次尝试的第一拍进度到达时,照常落回「进行中」。
    /// </summary>
    /// <param name="attempt">第几次重试(从 1 起)。</param>
    /// <param name="limit">次数上限。</param>
    public void MarkRetrying(int attempt, int limit)
    {
        RetryAttempt = attempt;
        RetryLimit = limit;
        Status = TransferStatus.Queued;
    }

    /// <summary>指示任务是否处于活动状态(进行中或排队中或续传中)。</summary>
    public bool IsActive => _status is TransferStatus.InProgress or TransferStatus.Queued or TransferStatus.Resuming;

    /// <summary>
    /// 还没开始传:排在队里等一个传输名额。面板据此把这一行显示成"等待中"而不是 0%。
    /// <para>
    /// 这不是稀有状态:FTP 对端只允许一条连接(或一次只让传一个文件)时,整批传输会被
    /// 连接池排成串行,后面的项要等很久才轮到 —— 那期间它们确实一个字节都没在动。
    /// </para>
    /// </summary>
    public bool IsWaiting => _status == TransferStatus.Queued;

    /// <summary>指示任务是否已失败。</summary>
    public bool IsFailed => _status == TransferStatus.Failed;

    /// <summary>指示任务是否已完成。</summary>
    public bool IsCompleted => _status == TransferStatus.Completed;

    /// <summary>指示任务是否已取消(单条 ×、全部取消,或同名冲突时跳过)。</summary>
    public bool IsCancelled => _status == TransferStatus.Cancelled;

    /// <summary>要传输的文件总字节数。</summary>
    public long TotalSize
    {
        get => _totalSize;
        private set => this.RaiseAndSetIfChanged(ref _totalSize, value);
    }

    /// <summary>已传输的字节数。</summary>
    public long TransferredBytes
    {
        get => _transferredBytes;
        private set => this.RaiseAndSetIfChanged(ref _transferredBytes, value);
    }

    /// <summary>Right-hand status: "等待中" while queued, "67%" while running, "完成" when done, "失败" on error.</summary>
    public string ProgressText => _status switch
    {
        TransferStatus.Completed => Strings.Get("Msg_Done"),
        TransferStatus.Failed => Strings.Get("Msg_Failed"),
        // 连接没了停下:不标红(不是这个文件的错),由浮窗上那一行「已暂停的批次」带着「继续」。
        TransferStatus.Paused => Strings.Get("Transfer_Paused"),
        // 取消了就写「已取消」:停在半截的「37%」看着像还在传,点了 × 也看不出停没停。
        TransferStatus.Cancelled => Strings.Get("Transfer_Cancelled"),
        _ when IsActive && IsPreparingSource => Strings.Get("Transfer_PreparingSource"),
        // 失败了正等着自动重试:说清是第几次,免得看着像又回去排队了。
        TransferStatus.Queued when RetryAttempt > 0 => Strings.Format("Transfer_RetryWaiting", RetryAttempt, RetryLimit),
        // 排队中显示"等待中"而不是 0%:0% 看着像卡住,而它其实还没轮到。
        TransferStatus.Queued => Strings.Get("Msg_Waiting"),
        _ => $"{_progress}%"
    };

    /// <summary>Detail line per design 9Ralg: "142 MB / 212 MB  •  4.2 MB/s  •  ↑ 上传中".</summary>
    public string InfoLine
    {
        get
        {
            if (IsActive && IsPreparingSource)
            {
                return $"{Direction} {Strings.Get("Transfer_PreparingSource")}";
            }
            // 还没轮到的项:只说"等待中"。照常拼"0 B / 0 B • 0 B/s • ↑ 上传中"既不真实
            // (它没在上传),也让人以为传输卡死了。
            if (_status == TransferStatus.Queued)
            {
                return RetryAttempt > 0
                    ? $"{Direction} {Strings.Get("Transfer_RetryWaitingInfo")}"
                    : $"{Direction} {Strings.Get("Msg_Waiting")}";
            }
            string action = _task.Type switch
            {
                TransferType.Upload => $"↑ {Strings.Get("Msg_Uploading")}",
                TransferType.Relay => $"⇄ {Strings.Get("Msg_Relaying")}",
                _ => $"↓ {Strings.Get("Msg_Downloading")}",
            };
            if (_status == TransferStatus.Completed)
            {
                action = _task.Type switch
                {
                    TransferType.Upload => $"↑ {Strings.Get("Msg_Uploaded")}",
                    TransferType.Relay => $"⇄ {Strings.Get("Msg_Relayed")}",
                    _ => $"↓ {Strings.Get("Msg_Downloaded")}",
                };
            }
            else if (_status is TransferStatus.Failed or TransferStatus.Paused or TransferStatus.Cancelled)
            {
                action = _status switch
                {
                    TransferStatus.Paused => Strings.Get("Transfer_Paused"),
                    TransferStatus.Cancelled => Strings.Get("Transfer_Cancelled"),
                    _ => Strings.Get("Msg_Failed"),
                };
            }
            if (_status == TransferStatus.Completed)
            {
                // 传完了:剩余时间没有意义了,换成这一项实际用了多久。
                string elapsed = Strings.Format("Transfer_Elapsed", FormatElapsed(Elapsed ?? TimeSpan.Zero));
                return $"{FormatBytes(_totalSize)}  •  {elapsed}  •  {action}";
            }
            // 在传的行带上预计剩余时间;速度还是 0(刚开始、或卡住了)估不出来时不写,免得冒出一个假的「剩余 0s」。
            return IsActive && _timeRemaining.Length > 0
                       ? $"{FormatBytes(_transferredBytes)} / {FormatBytes(_totalSize)}  •  {_speed}  •  {Strings.Format("Transfer_TimeRemaining", _timeRemaining)}  •  {action}"
                       : $"{FormatBytes(_transferredBytes)} / {FormatBytes(_totalSize)}  •  {_speed}  •  {action}";
        }
    }

    /// <summary>根据最新的进度快照更新进度、已传字节、总大小、速度与剩余时间,并通知界面刷新。</summary>
    /// <param name="progress">最新的传输进度信息。</param>
    public void UpdateProgress(TransferProgress progress)
    {
        // 只有承载值真变了才广播派生属性:节流后的进度流里仍可能出现同值 tick
        // (小文件、暂停的连接),白发一次 InfoLine/ProgressText 就是白做一次字符串拼装与重绑。
        // 实际耗时从第一拍进度算起(见 _startedAt)。已经落定的行收到迟到的回调,不再起表。
        if (_startedAt is null && IsActive)
        {
            _startedAt = _clock.GetTimestamp();
        }
        string speed = FormatSpeed(progress.SpeedBytesPerSecond);
        // 落定之后不再显示剩余时间(迟到的回调不该把它又写回来)。
        string remaining = _status == TransferStatus.Completed ? string.Empty : FormatTimeRemaining(EstimateRemaining(progress));
        bool changed = _progress != progress.Percentage
                       || _transferredBytes != progress.BytesTransferred
                       || _totalSize != progress.TotalBytes
                       || _speed != speed
                       || _timeRemaining != remaining;
        Progress = progress.Percentage;
        TransferredBytes = progress.BytesTransferred;
        TotalSize = progress.TotalBytes;
        Speed = speed;
        TimeRemaining = remaining;
        if (changed)
        {
            this.RaisePropertyChanged(nameof(InfoLine));
            this.RaisePropertyChanged(nameof(ProgressText));
        }
    }

    /// <summary>将字节数格式化为带单位(B/KB/MB/GB/TB)的可读文本。</summary>
    /// <param name="bytes">字节数。</param>
    /// <returns>格式化后的大小文本,如 "142.0 MB"。</returns>
    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int i = Math.Min((int)Math.Floor(Math.Log(bytes, 1024)), units.Length - 1);
        double value = bytes / Math.Pow(1024, i);
        return i == 0 ? $"{bytes} B" : $"{value:F1} {units[i]}";
    }

    /// <summary>将每秒字节速率格式化为带单位的速度文本。</summary>
    /// <param name="bytesPerSecond">每秒传输的字节数。</param>
    /// <returns>格式化后的速度文本,如 "4.2 MB/s"。</returns>
    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
        {
            return "0 B/s";
        }
        string[] units = ["B/s", "KB/s", "MB/s", "GB/s", "TB/s"];
        int i = (int)Math.Floor(Math.Log(bytesPerSecond, 1024));
        i = Math.Clamp(i, 0, units.Length - 1);
        double value = bytesPerSecond / Math.Pow(1024, i);
        return i == 0
                   ? $"{(int)value} {units[0]}"
                   : $"{value:F1} {units[i]}";
    }

    /// <summary>
    /// 这一拍的预计剩余时间:后端报了就用它;没报(有的后端恒报 0)而速度与剩余字节都有,就按「剩余字节 ÷ 当前速度」现算 ——
    /// 这样每一项都有剩余时间,不取决于它走的是哪个后端。
    /// </summary>
    private static TimeSpan EstimateRemaining(TransferProgress progress)
    {
        if (progress.EstimatedTimeRemaining > TimeSpan.Zero)
        {
            return progress.EstimatedTimeRemaining;
        }
        long remainingBytes = progress.TotalBytes - progress.BytesTransferred;
        if (progress.SpeedBytesPerSecond <= 0 || remainingBytes <= 0)
        {
            return TimeSpan.Zero;
        }
        double seconds = remainingBytes / progress.SpeedBytesPerSecond;
        // 速度极低时秒数会大到 TimeSpan 装不下:封顶,显示成很多小时就够了。
        return seconds >= TimeSpan.MaxValue.TotalSeconds / 2 ? TimeSpan.FromDays(365) : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>将实际耗时格式化为紧凑文本:不足 1 秒写 "&lt;1s",其余同 <see cref="FormatTimeRemaining" />。</summary>
    /// <param name="elapsed">实际耗时。</param>
    /// <returns>格式化后的耗时文本,如 "1m 5s" 或 "&lt;1s"。</returns>
    public static string FormatElapsed(TimeSpan elapsed) =>
        elapsed < TimeSpan.FromSeconds(1) ? "<1s" : FormatTimeRemaining(elapsed);

    /// <summary>将剩余时间跨度格式化为紧凑的可读文本(小时/分钟/秒)。</summary>
    /// <param name="remaining">预计剩余时间;小于等于零时返回空字符串。</param>
    /// <returns>格式化后的剩余时间文本,如 "1h 20m"、"2m 30s" 或 "45s"。</returns>
    public static string FormatTimeRemaining(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
        {
            return string.Empty;
        }
        if (remaining.TotalHours >= 1)
        {
            return $"{(int)remaining.TotalHours}h {remaining.Minutes}m";
        }
        if (remaining.TotalMinutes >= 1)
        {
            return $"{(int)remaining.TotalMinutes}m {remaining.Seconds}s";
        }
        return $"{remaining.Seconds}s";
    }
}
