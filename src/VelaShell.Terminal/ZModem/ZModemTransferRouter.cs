using System.Text;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.ZModem;
using VelaShell.Core.ZModem.Protocol;

namespace VelaShell.Terminal.ZModem;

/// <summary>路由器当前状态。</summary>
public enum ZModemRoutingState
{
    /// <summary>常态:字节正常进终端,启用时同步监听 ZMODEM 引导。</summary>
    Normal,

    /// <summary>传输进行中:入站字节全部转交引擎,不进终端与会话日志/录制。</summary>
    InSession
}

/// <summary>一次入站路由的结果。</summary>
/// <param name="TerminalBytes">应继续送往会话日志/录制与 VT 终端的字节(传输期间为空)。</param>
/// <param name="SessionStarted">本次调用是否刚切入了 ZMODEM 会话。</param>
public readonly record struct ZModemRouteResult(byte[] TerminalBytes, bool SessionStarted);

/// <summary>手动启动 ZMODEM 会话的返回结果。</summary>
public enum ZModemStartFailure
{
    /// <summary>启动成功。</summary>
    None,

    /// <summary>已有会话正在运行。</summary>
    AlreadyInSession,

    /// <summary>当前会话未启用 ZMODEM。</summary>
    Disabled,

    /// <summary>宿主未接线对应方向的选文件/选目录能力。</summary>
    NotWired
}

/// <summary>ZMODEM 会话收尾事件参数。</summary>
/// <param name="Session">完成的会话汇总。</param>
/// <param name="StartedInAlternateScreen">会话启动前终端是否本就处于备用屏(如 tmux/screen),避免收尾误发 DECRST 1049 踢出。</param>
public readonly record struct ZModemSessionEndedEventArgs(
    ZModemSession Session,
    bool StartedInAlternateScreen);

/// <summary>
/// 终端侧 ZMODEM 路由器:位于 <see cref="SshTerminalBridge" /> 读循环的 <c>DataReceived</c> 与终端喂入之前。
/// <list type="bullet">
///   <item>策略关闭时零开销快路径直通,不嗅探一个字节;</item>
///   <item>支持设置保存后免重连热更新策略(不打断进行中的传输,开关翻转即清空跨片缓冲);</item>
///   <item>出站全部经桥的单写者委托发出,杜绝对底层 <c>PipeWriter</c> 的并发写。</item>
/// </list>
/// </summary>
public sealed class ZModemTransferRouter(
    Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> writeOutboundAsync,
    Func<IZModemSink> sinkFactory,
    Func<IZModemSource>? sourceFactory = null,
    ZModemOptions? baseOptions = null,
    IZModemObserver? observer = null,
    ZModemSessionPolicy? initialPolicy = null,
    Func<Encoding>? encodingProvider = null,
    Func<bool>? isAlternateScreenProvider = null)
{
    private static readonly ILogger Log = AppLog.For("ZModem");
    private static readonly TimeSpan CommandArmWindow = TimeSpan.FromSeconds(30);

    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _writeOutboundAsync =
        writeOutboundAsync ?? throw new ArgumentNullException(nameof(writeOutboundAsync));
    private readonly Func<IZModemSink> _sinkFactory =
        sinkFactory ?? throw new ArgumentNullException(nameof(sinkFactory));
    private readonly Func<IZModemSource>? _sourceFactory = sourceFactory;
    private readonly ZModemOptions _baseOptions = baseOptions ?? ZModemOptions.Default;
    private readonly IZModemObserver? _observer = observer;
    private readonly Func<Encoding>? _encodingProvider = encodingProvider;
    private readonly Func<bool>? _isAlternateScreenProvider = isAlternateScreenProvider;
    private readonly ZModemDetector _detector = new();
    private readonly Lock _gate = new();

    private ZModemSessionPolicy _policy = initialPolicy ?? ZModemSessionPolicy.Disabled;
    private DateTime _relaxDetectorUntil = DateTime.MinValue;
    private ZModemRoutingState _state = ZModemRoutingState.Normal;
    private BridgeZModemDuplex? _duplex;
    private CancellationTokenSource? _sessionCts;
    private bool _startedInAlternateScreen;
    private byte[] _recovered = [];

    /// <summary>当前生效的 ZMODEM 策略。</summary>
    public ZModemSessionPolicy Policy
    {
        get
        {
            lock (_gate)
            {
                return _policy;
            }
        }
    }

    /// <summary>当前是否处于 ZMODEM 传输会话中。</summary>
    public bool IsInSession
    {
        get
        {
            lock (_gate)
            {
                return _state == ZModemRoutingState.InSession;
            }
        }
    }

    /// <summary>是否已接线上传能力。</summary>
    public bool CanSend => _sourceFactory is not null;

    /// <summary>会话结束(成功/取消/失败)时触发。</summary>
    public event Action<ZModemSessionEndedEventArgs>? SessionEnded;

    /// <summary>热更新生效策略(免重连生效,不打断进行中的传输;开关切换时清理陈旧跨片缓冲)。</summary>
    public void UpdatePolicy(ZModemSessionPolicy next)
    {
        lock (_gate)
        {
            bool toggled = _policy.Enabled != next.Enabled;
            _policy = next;
            if (toggled && _state != ZModemRoutingState.InSession)
            {
                _detector.Reset();
            }
        }
    }

    /// <summary>零拷贝快路径判定:未在会话中且(策略关闭或检测器确认本块无引导迹象)时返回 <see langword="true" />。</summary>
    public bool CanPassThrough(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (_state == ZModemRoutingState.InSession)
            {
                return false;
            }
            return !_policy.Enabled || _detector.CanPassThrough(data);
        }
    }

    /// <summary>处理来自读循环的一段原始输出字节。</summary>
    public ZModemRouteResult ProcessIncoming(ReadOnlyMemory<byte> data)
    {
        lock (_gate)
        {
            if (_state == ZModemRoutingState.InSession)
            {
                // 必须拷贝:调用方的读缓冲下一轮就会被覆写。
                _duplex?.Push(data.ToArray());
                return new([], false);
            }

            if (!_policy.Enabled)
            {
                return new(data.ToArray(), false);
            }

            _detector.AcceptUnanchoredHeader = DateTime.UtcNow < _relaxDetectorUntil;
            ZModemDetectResult detect = _detector.Process(data.Span);
            if (!detect.Detected)
            {
                return new(detect.TerminalBytes, false);
            }

            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("Detected ZMODEM trigger={Trigger} preBytes={Pre} protoBytes={Proto}",
                    detect.Trigger, detect.TerminalBytes.Length, detect.ProtocolBytes.Length);
            }

            if (detect.Trigger == ZModemTrigger.Send && _sourceFactory is null)
            {
                byte[] passthrough = new byte[detect.TerminalBytes.Length + detect.ProtocolBytes.Length];
                detect.TerminalBytes.CopyTo(passthrough, 0);
                detect.ProtocolBytes.CopyTo(passthrough, detect.TerminalBytes.Length);
                return new(passthrough, false);
            }

            ZModemDirection direction = detect.Trigger == ZModemTrigger.Receive
                ? ZModemDirection.Receive
                : ZModemDirection.Send;
            StartSessionLocked(direction, detect.ProtocolBytes, seededWithTrigger: true);
            return new(detect.TerminalBytes, true);
        }
    }

    /// <summary>手动启动一次 ZMODEM 会话(用于远端已在等待、但自动引导被漏掉或提前发生时的补救)。</summary>
    public ZModemStartFailure StartManualSession(ZModemDirection direction)
    {
        lock (_gate)
        {
            if (_state == ZModemRoutingState.InSession)
            {
                return ZModemStartFailure.AlreadyInSession;
            }
            if (!_policy.Enabled)
            {
                return ZModemStartFailure.Disabled;
            }
            if (direction == ZModemDirection.Send && _sourceFactory is null)
            {
                return ZModemStartFailure.NotWired;
            }
            _detector.Reset();
            StartSessionLocked(direction, [], seededWithTrigger: false);
            return ZModemStartFailure.None;
        }
    }

    /// <summary>通知路由器用户提交了一行命令;若为 <c>rz</c>/<c>sz</c>,短暂放宽尾锚定判据。</summary>
    public void NoteCommandSubmitted(string? commandLine)
    {
        if (ZModemCommandParser.TryParse(commandLine) is null)
        {
            return;
        }
        lock (_gate)
        {
            if (_policy.Enabled)
            {
                _relaxDetectorUntil = DateTime.UtcNow + CommandArmWindow;
            }
        }
    }

    /// <summary>取走上一次会话结束时回收的残余 shell 字节(取一次即清空)。</summary>
    public byte[] TakeRecoveredBytes()
    {
        lock (_gate)
        {
            byte[] result = _recovered;
            _recovered = [];
            return result;
        }
    }

    /// <summary>取消进行中的会话(Ctrl+X / Ctrl+C / 命令面板中止 / 关闭标签)。</summary>
    public void CancelActiveSession()
    {
        lock (_gate)
        {
            _sessionCts?.Cancel();
            _duplex?.CompleteInbound();
        }
    }

    private void StartSessionLocked(ZModemDirection direction, byte[] initialBytes, bool seededWithTrigger)
    {
        _state = ZModemRoutingState.InSession;
        bool startedAlt = false;
        try
        {
            startedAlt = _isAlternateScreenProvider?.Invoke() ?? false;
        }
        catch
        {
            // 查询界面状态失败不阻断会话。
        }
        _startedInAlternateScreen = startedAlt;

        var duplex = new BridgeZModemDuplex(_writeOutboundAsync);
        _duplex = duplex;
        var cts = new CancellationTokenSource();
        _sessionCts = cts;

        if (initialBytes.Length > 0)
        {
            duplex.Push(initialBytes);
        }

        ZModemOptions effectiveOptions = BuildEffectiveOptions(_policy);
        _ = Task.Run(async () =>
        {
            ZModemSession session;
            try
            {
                session = direction == ZModemDirection.Receive
                    ? await new ZModemReceiver(duplex, _sinkFactory(), effectiveOptions, _observer)
                        .ReceiveAsync(seededWithTrigger, cts.Token)
                        .ConfigureAwait(false)
                    : await new ZModemSender(duplex, _sourceFactory!(), effectiveOptions, _observer)
                        .SendAsync(cts.Token)
                        .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "ZMODEM background session threw unexpectedly");
                session = new ZModemSession
                {
                    Direction = direction,
                    Status = ZModemState.Failed
                };
            }
            finally
            {
                await duplex.DisposeAsync().ConfigureAwait(false);
            }

            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("ZMODEM session ended direction={Direction} status={Status} items={Items}",
                    direction, session.Status, session.Items.Count);
            }

            bool wasAlt = EndSessionLocked();
            SessionEnded?.Invoke(new ZModemSessionEndedEventArgs(session, wasAlt));
        });
    }

    private ZModemOptions BuildEffectiveOptions(ZModemSessionPolicy policy)
    {
        Encoding? encoding = null;
        try
        {
            encoding = _encodingProvider?.Invoke();
        }
        catch
        {
            // 编码查询失败退回默认 UTF-8。
        }
        return new ZModemOptions
        {
            PreferCrc32 = _baseOptions.PreferCrc32,
            EscapeAllControl = _baseOptions.EscapeAllControl || policy.EscapeAllControl,
            SubpacketSize = _baseOptions.SubpacketSize,
            StreamInterjectTimeout = _baseOptions.StreamInterjectTimeout,
            FrameTimeout = _baseOptions.FrameTimeout,
            MaxRetries = _baseOptions.MaxRetries,
            HandshakeTimeout = _baseOptions.HandshakeTimeout,
            HandshakeRetries = _baseOptions.HandshakeRetries,
            PostCancelDrainIdle = _baseOptions.PostCancelDrainIdle,
            PostCancelDrainMax = _baseOptions.PostCancelDrainMax,
            FileNameEncoding = encoding ?? _baseOptions.FileNameEncoding
        };
    }

    private bool EndSessionLocked()
    {
        lock (_gate)
        {
            _state = ZModemRoutingState.Normal;
            _recovered = _duplex?.DrainPending() ?? [];
            _duplex = null;
            _sessionCts?.Dispose();
            _sessionCts = null;
            _detector.Reset();
            bool wasAlt = _startedInAlternateScreen;
            _startedInAlternateScreen = false;
            return wasAlt;
        }
    }
}
