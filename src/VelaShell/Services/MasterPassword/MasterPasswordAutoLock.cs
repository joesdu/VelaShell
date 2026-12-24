using Microsoft.Extensions.Logging;
using VelaShell.Core.Data;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;

namespace VelaShell.Services.MasterPassword;

/// <summary>
/// 主密码的自动锁定(设置 → 常规 → 隐私与安全):VelaShell 的窗口空闲 N 分钟后锁定、系统锁屏时锁定。
/// </summary>
/// <remarks>
/// 宿主输入路由在收到指针或键盘事件时调用 <see cref="NotifyUserActivity" />（兼容别名 <see cref="NoteActivity" />），
/// 由周期定时器每 <see cref="CheckInterval" /> 在后台线程检查空闲时长与系统锁屏状态。
/// </remarks>
public sealed class MasterPasswordAutoLock : IDisposable
{
    private static readonly ILogger Log = AppLog.For("Secrets");

    /// <summary>检查间隔。</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    private readonly IMasterPasswordService _masterPassword;
    private readonly Func<AppSettings?> _settings;
    private readonly ISystemSessionLockProbe _probe;
    private readonly TimeProvider _time;
    private IDisposable? _timer;
    private int _checkInFlight;
    private int _disposed;
    private long _lastActivityTicks;

    /// <summary>构造(还没开始;见 <see cref="Start" />)。</summary>
    /// <param name="masterPassword">主密码服务。</param>
    /// <param name="settings">取此刻的设置快照(没有时为 null,当作两项都关)。</param>
    /// <param name="probe">系统锁屏状态的读法。</param>
    /// <param name="time">时钟(测试用)。</param>
    public MasterPasswordAutoLock(
        IMasterPasswordService masterPassword,
        Func<AppSettings?> settings,
        ISystemSessionLockProbe probe,
        TimeProvider? time = null)
    {
        _masterPassword = masterPassword ?? throw new ArgumentNullException(nameof(masterPassword));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _time = time ?? TimeProvider.System;
        NotifyUserActivity();
        _masterPassword.Unlocked += OnUnlocked;
    }

    /// <summary>启动周期自动锁定检测定时器（幂等）。</summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || _timer is not null)
        {
            return;
        }
        _timer = VelaUiDispatcher.StartPeriodic(CheckInterval, OnTick, _time);
    }

    /// <summary>记录一次用户交互（由宿主窗口输入路由在键盘/指针输入时调用）。</summary>
    public void NotifyUserActivity() => Interlocked.Exchange(ref _lastActivityTicks, _time.GetUtcNow().UtcTicks);

    /// <summary><see cref="NotifyUserActivity" /> 的兼容别名。</summary>
    public void NoteActivity() => NotifyUserActivity();

    /// <summary>检查一次:该锁就锁。主密码没开、已经锁着、两项都关时什么都不做。</summary>
    /// <returns>这一次锁上了为 true。</returns>
    public bool CheckOnce()
    {
        if (_settings() is not { } settings)
        {
            return false;
        }
        int idleMinutes = settings.General.MasterPasswordAutoLockMinutes;
        bool onSystemLock = settings.General.MasterPasswordLockOnSystemLock;
        if ((idleMinutes <= 0 && !onSystemLock) || !_masterPassword.IsEnabled || _masterPassword.IsLocked)
        {
            return false;
        }
        string? reason = null;
        if (idleMinutes > 0)
        {
            TimeSpan idle = _time.GetUtcNow() - new DateTimeOffset(Interlocked.Read(ref _lastActivityTicks), TimeSpan.Zero);
            if (idle >= TimeSpan.FromMinutes(idleMinutes))
            {
                reason = $"idle for {idleMinutes} minute(s)";
            }
        }
        if (reason is null && onSystemLock && _probe.TryRead(out bool locked) && locked)
        {
            reason = "the system session is locked";
        }
        if (reason is null || !_masterPassword.LockNow())
        {
            return false;
        }
        if (Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation("Auto-locked: {Reason}", reason);
        }
        return true;
    }

    private void OnTick()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _checkInFlight, 1) != 0)
        {
            return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    CheckOnce();
                }
            }
            catch (Exception ex)
            {
                Log.LogWarning("Auto-lock check failed: {Error}", ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _checkInFlight, 0);
            }
        });
    }

    private void OnUnlocked(object? sender, EventArgs e) => NotifyUserActivity();

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _masterPassword.Unlocked -= OnUnlocked;
        _timer?.Dispose();
        _timer = null;
    }
}
