using System.Text;
using System.Threading.Channels;
using VelaShell.Core.Ssh;
using VelaShell.PluginSdk.TerminalView;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;
using VelaShell.ViewModels;

namespace VelaShell.Services.Plugins;

/// <summary>
/// 终端视图能力(<see cref="ITerminalViewApi" />)的进程内实现:
/// 每次 <c>Create</c> 交出一个独立的 <see cref="VelaTerminalControl" />(<see cref="WowUI.Core.WowComponent" />),
/// 外观跟随宿主当前的终端设置。
/// </summary>
internal sealed class PluginTerminalViewApi(Func<MainWindowViewModel?> mainViewModel) : ITerminalViewApi
{
    public bool IsAvailable => true;

    public IPluginTerminalView Create(TerminalViewOptions? options = null)
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            throw new InvalidOperationException("ITerminalViewApi.Create must be called on the UI thread.");
        }
        TerminalViewOptions opts = options ?? new TerminalViewOptions();
        var control = new VelaTerminalControl
        {
            TerminalType = TerminalTypeExtensions.FromTermName(opts.TerminalType),
            UiDispatcher = VelaUiDispatcher.Current,
            Clipboard = VelaUiHost.Clipboard
        };
        if (VelaUiHost.MainContext is { } ctx && VelaUiHost.MainPipeline is { } pipeline)
        {
            control.AttachContext(ctx, pipeline, VelaUiDispatcher.Current, VelaUiHost.Clipboard);
        }
        if (opts.FollowHostAppearance && mainViewModel() is { } viewModel)
        {
            viewModel.ApplyTerminalAppearanceToPluginView(control);
        }
        control.ScrollbackLines = Math.Max(0, opts.ScrollbackLines);
        control.LocalEchoEnabled = opts.LocalEcho;
        control.PeerEchoesInput = !opts.LocalEcho;
        return new PluginTerminalView(control);
    }
}

/// <summary>交给插件的那个终端视图。</summary>
internal sealed class PluginTerminalView(VelaTerminalControl control) : IPluginTerminalView
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _attachCts;
    private bool _disposed;

    public object Control => control;

    public int Columns => control.Columns;

    public int Rows => control.Rows;

    private readonly MemoryStream _pending = new();
    private readonly Lock _pendingGate = new();
    private int _flushScheduled;

    public void Feed(ReadOnlySpan<byte> data)
    {
        if (_disposed || data.IsEmpty)
        {
            return;
        }
        if (VelaUiDispatcher.CheckAccess())
        {
            FlushPending();
            control.Feed(data);
            return;
        }
        lock (_pendingGate)
        {
            _pending.Write(data);
        }
        if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) == 0)
        {
            VelaUiDispatcher.Post(FlushPending);
        }
    }

    private void FlushPending()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        byte[] batch;
        lock (_pendingGate)
        {
            if (_pending.Length == 0)
            {
                return;
            }
            batch = _pending.ToArray();
            _pending.SetLength(0);
            _pending.Position = 0;
        }
        if (!_disposed)
        {
            control.Feed(batch);
        }
    }

    public void Write(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        Feed(control.SessionEncoding.GetBytes(text));
    }

    public void Clear() => OnUi(() => control.Feed("\u001b[H\u001b[2J\u001b[3J"u8.ToArray()));

    public string GetText(int maxLines = 1000)
    {
        if (_disposed)
        {
            return "";
        }
        return VelaUiDispatcher.InvokeAsync(() =>
        {
            int total = control.TotalLines;
            if (total <= 0)
            {
                return "";
            }
            int take = Math.Clamp(maxLines, 1, total);
            var sb = new StringBuilder();
            for (int row = total - take; row < total; row++)
            {
                sb.Append(control.GetBufferLine(row).TrimEnd()).Append('\n');
            }
            return sb.ToString();
        }).GetAwaiter().GetResult();
    }

    public void Resize(int columns, int rows) =>
        OnUi(() => control.Resize(Math.Max(1, columns), Math.Max(1, rows)));

    public event Action<byte[]>? UserInput
    {
        add => control.UserInput += value;
        remove => control.UserInput -= value;
    }

    private Action<int, int>? _resized;

    public event Action<int, int>? Resized
    {
        add
        {
            if (value is null)
            {
                return;
            }
            lock (_gate)
            {
                if (_resized is null)
                {
                    control.PtySizeChanged += OnPtySizeChanged;
                }
                _resized += value;
            }
        }
        remove
        {
            lock (_gate)
            {
                if (_resized is null)
                {
                    return;
                }
                _resized -= value;
                if (_resized is null)
                {
                    control.PtySizeChanged -= OnPtySizeChanged;
                }
            }
        }
    }

    private void OnPtySizeChanged(PtySize size) => _resized?.Invoke(size.Columns, size.Rows);

    public async Task AttachAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _attachCts;
            _attachCts = cts;
        }
        if (previous is not null)
        {
            await previous.CancelAsync().ConfigureAwait(false);
            previous.Dispose();
        }

        CancellationToken token = cts.Token;
        var outbound = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
        void OnUserInput(byte[] bytes) => outbound.Writer.TryWrite(bytes);
        control.UserInput += OnUserInput;
        try
        {
            Task writer = PumpOutboundAsync(stream, outbound, token);
            await PumpInboundAsync(stream, token).ConfigureAwait(false);
            outbound.Writer.TryComplete();
            await writer.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            control.UserInput -= OnUserInput;
            outbound.Writer.TryComplete();
            lock (_gate)
            {
                if (ReferenceEquals(_attachCts, cts))
                {
                    _attachCts = null;
                }
            }
            cts.Dispose();
        }
    }

    private async Task PumpInboundAsync(Stream stream, CancellationToken token)
    {
        byte[] buffer = new byte[16 * 1024];
        while (!token.IsCancellationRequested)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (IOException)
            {
                return;
            }
            if (read <= 0)
            {
                return;
            }
            Feed(buffer.AsSpan(0, read));
        }
    }

    private static async Task PumpOutboundAsync(Stream stream, Channel<byte[]> outbound, CancellationToken token)
    {
        try
        {
            await foreach (byte[] bytes in outbound.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static void OnUi(Action action)
    {
        if (VelaUiDispatcher.CheckAccess())
        {
            action();
            return;
        }
        VelaUiDispatcher.Post(action);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _attachCts;
            _attachCts = null;
        }
        cts?.Cancel();
        cts?.Dispose();
        lock (_pendingGate)
        {
            _pending.SetLength(0);
            _pending.Position = 0;
        }
        OnUi(control.Dispose);
    }
}
