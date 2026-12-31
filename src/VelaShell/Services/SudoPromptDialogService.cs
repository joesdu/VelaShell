using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Core.Ssh;
using VelaShell.Services.MasterPassword;
using VelaShell.Views;

namespace VelaShell.Services;

/// <summary>sudo 专用可信入口；无桌面、弹窗失败或关闭均不发送秘密，并管理宿主内存级单连接限时免批自动认证票据。</summary>
public sealed class SudoPromptDialogService : ISudoPrompt, IDisposable
{
    private static readonly TimeSpan SessionLockPollInterval = TimeSpan.FromSeconds(3);

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly ISettingsService? _settingsService;
    private readonly IMasterPasswordService? _masterPassword;
    private readonly ISystemSessionLockProbe _sessionLockProbe;
    private readonly TimeProvider _clock;
    private readonly Lock _watchGate = new();
    private CancellationTokenSource? _watchCts;
    private volatile bool _cachedEnabled;
    private volatile int _cachedMinutes = SecurityOptions.DefaultSudoAutoAuthMinutes;

    /// <summary>使用可选的设置服务、主密码状态源、系统锁屏探针与时钟初始化可信提权弹窗服务。</summary>
    public SudoPromptDialogService(
        ISettingsService? settingsService = null,
        IMasterPasswordService? masterPassword = null,
        TimeProvider? clock = null,
        ISystemSessionLockProbe? sessionLockProbe = null)
    {
        _settingsService = settingsService;
        _masterPassword = masterPassword;
        _clock = clock ?? TimeProvider.System;
        _sessionLockProbe = sessionLockProbe ?? SystemSessionLockProbes.ForCurrentPlatform();
        Cache = new SudoSessionCache(_clock);
        Cache.Changed += OnCacheChanged;
        if (_masterPassword is not null)
        {
            _masterPassword.StateChanged += OnMasterPasswordStateChanged;
        }
    }

    /// <summary>宿主内存级单连接限时自动认证票据库。</summary>
    public SudoSessionCache Cache { get; }

    /// <inheritdoc />
    public async Task<bool> ConfirmAsync(SudoExecutionContext context, string command, CancellationToken cancellationToken)
    {
        RevokeIfWorkstationLocked();
        (bool enabled, int minutes) = await ReadAutoAuthPolicyAsync().ConfigureAwait(false);
        if (Cache.TryAutoApprove(context, enabled))
        {
            return true;
        }
        SudoAutoAuthPromptOption? option = _settingsService is not null && !string.IsNullOrWhiteSpace(context.ConnectionKey)
            ? new SudoAutoAuthPromptOption(enabled, minutes)
            : null;
        bool approved = await OnUiAsync(
            owner => SudoPromptDialog.ConfirmAsync(owner, context, command, cancellationToken, option),
            false,
            cancellationToken).ConfigureAwait(false);
        if (approved && option is not null && option.IsEnabled != enabled)
        {
            await PersistAutoAuthToggleAsync(option.IsEnabled).ConfigureAwait(false);
        }
        return approved;
    }

    /// <inheritdoc />
    public async Task<SudoPassword?> RequestPasswordAsync(SudoExecutionContext context, string command, int attempt, CancellationToken cancellationToken)
    {
        RevokeIfWorkstationLocked();
        (bool enabled, int minutes) = await ReadAutoAuthPolicyAsync().ConfigureAwait(false);
        if (Cache.TryTakeCachedPassword(context, attempt, enabled) is { } cached)
        {
            return cached;
        }
        SudoAutoAuthPromptOption? option = _settingsService is not null && !string.IsNullOrWhiteSpace(context.ConnectionKey)
            ? new SudoAutoAuthPromptOption(enabled, minutes)
            : null;
        SudoPassword? password = await OnUiAsync(
            owner => SudoPromptDialog.RequestPasswordAsync(owner, context, command, attempt, cancellationToken, option),
            null,
            cancellationToken).ConfigureAwait(false);
        if (password is not null)
        {
            bool effectiveEnabled = option?.IsEnabled ?? enabled;
            if (option is not null && option.IsEnabled != enabled)
            {
                await PersistAutoAuthToggleAsync(option.IsEnabled).ConfigureAwait(false);
            }
            if (effectiveEnabled)
            {
                Cache.StagePassword(context, password.Utf8.Span);
            }
        }
        return password;
    }

    /// <inheritdoc />
    public void NotifyAuthenticationSucceeded(SudoExecutionContext context) =>
        Cache.CommitAuthenticationSucceeded(context, _cachedEnabled, TimeSpan.FromMinutes(_cachedMinutes));

    /// <inheritdoc />
    public void NotifyAuthenticationAborted(SudoExecutionContext context) =>
        Cache.AbortPending(context);

    /// <inheritdoc />
    public bool WasLastAutoApproved(SudoExecutionContext context) =>
        Cache.WasAutoApproved(context);

    /// <summary>同步设置变更:用户关闭「sudo 限时自动认证」开关时立即清零所有已缓存票据。</summary>
    public void SyncPolicy(SecurityOptions security)
    {
        ArgumentNullException.ThrowIfNull(security);
        _cachedEnabled = security.SudoAutoAuthEnabled;
        _cachedMinutes = Math.Clamp(security.SudoAutoAuthMinutes, 1, SecurityOptions.MaxSudoAutoAuthMinutes);
        if (!security.SudoAutoAuthEnabled)
        {
            Cache.RevokeAll();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        StopSessionLockWatch();
        Cache.Changed -= OnCacheChanged;
        if (_masterPassword is not null)
        {
            _masterPassword.StateChanged -= OnMasterPasswordStateChanged;
        }
        Cache.Dispose();
    }

    /// <summary>检查一次操作系统锁屏状态:即使未启用主密码,只要系统会话锁屏(如 Win+L)也立即焚毁全部临时 root 票据。</summary>
    public bool RevokeIfWorkstationLocked()
    {
        if (_masterPassword is { IsLocked: true }
            || (_sessionLockProbe.IsSupported && _sessionLockProbe.TryRead(out bool osLocked) && osLocked))
        {
            Cache.RevokeAll();
            return true;
        }
        return false;
    }

    private void OnMasterPasswordStateChanged(object? sender, EventArgs e)
    {
        if (_masterPassword is { IsLocked: true })
        {
            Cache.RevokeAll();
        }
    }

    private void OnCacheChanged()
    {
        if (!_sessionLockProbe.IsSupported)
        {
            return;
        }
        if (Cache.HasActiveTickets)
        {
            StartSessionLockWatchIfNeeded();
        }
        else
        {
            StopSessionLockWatch();
        }
    }

    private void StartSessionLockWatchIfNeeded()
    {
        lock (_watchGate)
        {
            if (_watchCts is not null)
            {
                return;
            }
            var cts = new CancellationTokenSource();
            _watchCts = cts;
            _ = WatchWorkstationLockAsync(cts.Token);
        }
    }

    private void StopSessionLockWatch()
    {
        CancellationTokenSource? cts;
        lock (_watchGate)
        {
            cts = _watchCts;
            _watchCts = null;
        }
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    private async Task WatchWorkstationLockAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(SessionLockPollInterval, _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (!Cache.HasActiveTickets)
                {
                    StopSessionLockWatch();
                    return;
                }
                RevokeIfWorkstationLocked();
            }
        }
        catch (OperationCanceledException)
        {
            // 票据清空或服务销毁时正常停止轮询。
        }
    }

    private async Task<(bool Enabled, int Minutes)> ReadAutoAuthPolicyAsync()
    {
        if (_settingsService is null)
        {
            return (_cachedEnabled, _cachedMinutes);
        }
        try
        {
            AppSettings snapshot = await _settingsService.GetSnapshotAsync().ConfigureAwait(false);
            int minutes = Math.Clamp(snapshot.Security.SudoAutoAuthMinutes, 1, SecurityOptions.MaxSudoAutoAuthMinutes);
            _cachedEnabled = snapshot.Security.SudoAutoAuthEnabled;
            _cachedMinutes = minutes;
            return (_cachedEnabled, minutes);
        }
        catch
        {
            return (_cachedEnabled, _cachedMinutes);
        }
    }

    private async Task PersistAutoAuthToggleAsync(bool enabled)
    {
        _cachedEnabled = enabled;
        if (!enabled)
        {
            Cache.RevokeAll();
        }
        if (_settingsService is null)
        {
            return;
        }
        try
        {
            AppSettings settings = await _settingsService.GetSettingsAsync().ConfigureAwait(false);
            if (settings.Security.SudoAutoAuthEnabled == enabled)
            {
                return;
            }
            settings.Security.SudoAutoAuthEnabled = enabled;
            await _settingsService.SaveSettingsAsync(settings).ConfigureAwait(false);
        }
        catch
        {
            // 保存失败不阻断当次已由用户人工批准的命令执行。
        }
    }

    private async Task<T> OnUiAsync<T>(Func<Window, Task<T>> show, T refused, CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            T answer = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (cancellationToken.IsCancellationRequested || Application.Current?.ApplicationLifetime
                    is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner })
                {
                    return refused;
                }
                try { return await show(owner); }
                catch (Exception) when (!cancellationToken.IsCancellationRequested) { return refused; }
            });
            if (cancellationToken.IsCancellationRequested)
            {
                (answer as IDisposable)?.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return answer;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }
}
