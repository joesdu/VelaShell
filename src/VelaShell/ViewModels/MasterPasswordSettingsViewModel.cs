using ReactiveUI;
using ReactiveUI.Primitives.Concurrency;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Services.MasterPassword;

namespace VelaShell.ViewModels;

/// <summary>
/// 设置 → 常规 → 隐私与安全里的主密码那几行(设置审计 R-04):开没开、锁没锁、有没有恢复码,开启 / 修改 / 关闭 / 解锁 / 立即锁定,
/// 以及自动锁定的两项(空闲 N 分钟、系统锁屏时;后者只在读得到锁屏状态的平台上显示)。
/// </summary>
/// <remarks>
/// 状态一律现问主密码服务(事实来源是包裹格式),设置里的 <see cref="GeneralOptions.MasterPasswordProtection" /> 只是照实际状态回写的镜像。
/// </remarks>
public sealed class MasterPasswordSettingsViewModel : ReactiveObject
{
    private readonly Func<GeneralOptions?> _general;
    private int _refreshGeneration;

    /// <summary>构造。</summary>
    /// <param name="service">主密码服务;没有时整块不显示。</param>
    /// <param name="general">设置页此刻的常规选项(回写镜像字段用)。</param>
    /// <param name="probe">系统锁屏状态的读法。</param>
    public MasterPasswordSettingsViewModel(IMasterPasswordService? service, Func<GeneralOptions?> general, ISystemSessionLockProbe probe)
    {
        Service = service;
        _general = general ?? throw new ArgumentNullException(nameof(general));
        ArgumentNullException.ThrowIfNull(probe);
        SystemLockSupported = probe.IsSupported;
        if (service is not null)
        {
            void Refresh(object? sender, EventArgs e) => RxSchedulers.MainThreadScheduler.Schedule(() => _ = RefreshAsync());
            service.StateChanged += Refresh;
            service.Locked += Refresh;
            service.Unlocked += Refresh;
        }
    }

    /// <summary>有主密码服务(没有时整块不显示)。</summary>
    public bool IsAvailable => Service is not null;

    /// <summary>主密码服务。</summary>
    internal IMasterPasswordService? Service { get; }

    /// <summary>这台电脑读得到系统锁屏状态(读不到就不显示「系统锁屏时锁定」,免得开了却不起作用)。</summary>
    public bool SystemLockSupported { get; }

    /// <summary>主密码开着。</summary>
    public bool IsEnabled
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>开着且锁着。</summary>
    public bool IsLocked
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>开着且解着(显示「立即锁定」)。</summary>
    public bool IsUnlocked
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>状态一行(未开启 / 已开启 · 已解锁 / 已开启 · 锁着,以及有没有恢复码)。</summary>
    public string StatusText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>这台设备提供的快速解锁(没有时为 <see cref="QuickUnlockKind.None" />)。</summary>
    public QuickUnlockKind QuickUnlockKind => Service?.QuickUnlockKind ?? QuickUnlockKind.None;

    /// <summary>显示快速解锁那一行(主密码开着、这台设备有 Windows Hello / Touch ID)。</summary>
    public bool ShowsQuickUnlock
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>显示「开启…」(没开、此刻用得了)。</summary>
    public bool CanEnableQuickUnlock
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>显示「关闭」(开着)。</summary>
    public bool CanDisableQuickUnlock
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>快速解锁那一行的说明(带上种类的名字)。</summary>
    public string QuickUnlockDescription => Strings.Format("SetGeneral_QuickUnlockDesc", Strings.Get(QuickUnlockKind == QuickUnlockKind.TouchId
        ? "MasterPassword_QuickUnlockNameTouchId"
        : "MasterPassword_QuickUnlockNameWindowsHello"));

    /// <summary>快速解锁的状态(已开启 / 未开启 / 这台电脑用不了及原因)。</summary>
    public string QuickUnlockStatusText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>上一次操作的结果说明;没有时为 null。</summary>
    public string? Notice
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>现问一遍状态(问之前可能要先解析密钥,放到线程池上)。</summary>
    public async Task RefreshAsync()
    {
        if (Service is not { } service)
        {
            return;
        }
        // 服务事件排进来的刷新与操作后的刷新会并发;慢的那次(Touch ID 要现问可用性)读到的是旧状态,
        // 晚到时不许盖掉新的(否则「立即锁定」之后又显示成已解锁)。
        int generation = Interlocked.Increment(ref _refreshGeneration);
        (bool enabled, bool locked, bool recovery, bool quick) = await Task.Run(() =>
                (service.IsEnabled, service.IsLocked, service.HasRecoveryCode, service.HasQuickUnlock))
            .ConfigureAwait(true);
        QuickUnlockRow row = await ReadQuickUnlockAsync(service, enabled, quick).ConfigureAwait(true);
        if (generation != Volatile.Read(ref _refreshGeneration))
        {
            return;
        }
        ShowsQuickUnlock = row.Shows;
        CanEnableQuickUnlock = row.CanEnable;
        CanDisableQuickUnlock = row.CanDisable;
        QuickUnlockStatusText = row.StatusText;
        IsEnabled = enabled;
        IsLocked = enabled && locked;
        IsUnlocked = enabled && !locked;
        StatusText = !enabled
            ? Strings.Get("SetGeneral_MasterPasswordStatusOff")
            : Strings.Get(locked ? "SetGeneral_MasterPasswordStatusLocked" : "SetGeneral_MasterPasswordStatusUnlocked")
              + " · " + Strings.Get(recovery ? "SetGeneral_MasterPasswordRecovery" : "SetGeneral_MasterPasswordNoRecovery");
        if (_general() is { } general)
        {
            // 镜像字段照实际状态回写(随下一次保存设置落盘;它不决定任何事)。
            general.MasterPasswordProtection = enabled;
        }
    }

    private readonly record struct QuickUnlockRow(bool Shows, bool CanEnable, bool CanDisable, string StatusText);

    /// <summary>快速解锁那一行:主密码开着、这台设备有这一项时才显示;没开时现问一遍此刻用不用得了(用不了就说明原因、不给开)。</summary>
    private static async Task<QuickUnlockRow> ReadQuickUnlockAsync(IMasterPasswordService service, bool enabled, bool quick)
    {
        if (!enabled || service.QuickUnlockKind == QuickUnlockKind.None)
        {
            return new(false, false, false, string.Empty);
        }
        if (quick)
        {
            return new(true, false, true, Strings.Get("SetGeneral_QuickUnlockStatusOn"));
        }
        QuickUnlockAvailability availability = await service.GetQuickUnlockAvailabilityAsync().ConfigureAwait(true);
        return new(true, availability.IsAvailable, false, availability.IsAvailable
            ? Strings.Get("SetGeneral_QuickUnlockStatusOff")
            : Strings.Format("SetGeneral_QuickUnlockStatusUnavailable", availability.Reason ?? string.Empty));
    }

    /// <summary>关闭快速解锁(只减少进门的路,不要求主密码)。</summary>
    public async Task DisableQuickUnlockAsync()
    {
        if (Service is not { } service)
        {
            return;
        }
        MasterPasswordChangeResult result = await service.DisableQuickUnlockAsync().ConfigureAwait(true);
        Notice = result.Status == MasterPasswordChangeStatus.Done
            ? Strings.Format("MasterPassword_QuickUnlockDisabled", Strings.Get(QuickUnlockKind == QuickUnlockKind.TouchId
                ? "MasterPassword_QuickUnlockNameTouchId"
                : "MasterPassword_QuickUnlockNameWindowsHello"))
            : Strings.Format("MasterPassword_StorageFailed", result.Detail ?? string.Empty);
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>给某一种操作准备对话框的视图模型。</summary>
    public MasterPasswordDialogViewModel? CreateDialog(MasterPasswordDialogMode mode) =>
        Service is { } service ? new MasterPasswordDialogViewModel(service, mode) : null;

    /// <summary>对话框关了之后:记下结果说明、刷新状态。</summary>
    public async Task AfterDialogAsync(MasterPasswordDialogViewModel dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        if (dialog.CompletionNotice is { } notice)
        {
            Notice = notice;
        }
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>解锁(弹解锁框)。</summary>
    public async Task UnlockAsync()
    {
        if (Service is { } service)
        {
            await service.EnsureUnlockedAsync(interactive: true).ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);
        }
    }

    /// <summary>立即锁定。</summary>
    public async Task LockNowAsync()
    {
        if (Service?.LockNow() == true)
        {
            Notice = Strings.Get("MasterPassword_LockedNow");
        }
        await RefreshAsync().ConfigureAwait(true);
    }
}
