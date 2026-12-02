using Microsoft.Extensions.Logging;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Concurrency;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;

namespace VelaShell.ViewModels;

/// <summary>
/// 主窗口与可选主密码的接线:锁着时盖上锁屏(解锁之前什么都做不了),连接的各个构建点之前先过闸口,
/// 自动重连锁着时不弹框、记下来等解锁后重试一次,解锁 / 锁定时重读会话树(锁着时载入的密码是密文,锁定后树上不该还留着明文)。
/// </summary>
/// <remarks>
/// <para>
/// 交互式(用户主动连、手动重连、打开文档):锁着就等锁屏解开(启动时恢复十个标签也只有一个锁屏);
/// 平常锁屏盖着时这些入口根本点不到,只有解不了锁、用户选了先不解锁之后才会走到「取消」这一支:
/// 用户取消了,锁定前留在内存里的明文也不拿去用 —— 剥掉这一份的已存机密,登录框问这一次的密码,
/// 连上之后存回去时仓储照旧不动库里那一份(锁着加不了密)。
/// </para>
/// <para>
/// 非交互式(自动重连、睡眠唤醒后的批量重连、隧道自动重建):不弹框,标签的失败覆盖层说明已锁定,
/// 解锁成功后对这些挂起的标签各重试一次。理由见 velashell-docs《主密码保护设计》§6。
/// </para>
/// <para>
/// 入口的闸口都插在既有构建点的最前面一行,不改构建点本身。重连例外:它先按 Id 从库里重读,闸口看重读之后的那份
/// (<see cref="ResolveUnlockedReconnectProfileAsync" />)。
/// </para>
/// </remarks>
public partial class MainWindowViewModel
{

    /// <summary>锁着时被拦下的自动重连:解锁后各重试一次。</summary>
    private readonly HashSet<TerminalTabViewModel> _reconnectAfterUnlock = [];

    /// <summary>主密码的闸口(状态栏的锁形入口、设置页用);没有时为 null。</summary>
    internal IMasterPasswordGate? MasterPassword { get; }

    private void WireMasterPassword(IMasterPasswordGate? gate)
    {
        if (gate is null)
        {
            return;
        }
        gate.Unlocked += (_, _) => RxSchedulers.MainThreadScheduler.Schedule(OnSecretsUnlocked);
        gate.Locked += (_, _) => RxSchedulers.MainThreadScheduler.Schedule(OnSecretsLocked);
        if (gate is IMasterPasswordService service)
        {
            service.StateChanged += (_, _) => RxSchedulers.MainThreadScheduler.Schedule(() => _ = RefreshMasterPasswordStatusAsync());
        }
    }

    // ───────────── 锁屏 ─────────────
    // 主密码开着、锁着时,锁屏盖住主窗口标题栏以下的全部内容(标题栏只留窗口按钮),别的窗口藏起来,快捷键不登记:
    // 解锁之前什么都做不了、什么都看不到。解锁只有锁屏这一个入口(主密码、恢复码、Windows Hello / Touch ID),
    // 交互式的闸口请求(启动时恢复的会话、插件读机密……)都等它。维护者 2026-12-02 定,取代 2026-10-31 的「可取消的解锁框」。

    private TaskCompletionSource<bool>? _lockScreenDone;
    private Task? _lockScreenLoading;

    /// <summary>锁屏盖着(主密码锁着;启动时还没问清状态也先盖上)。</summary>
    public bool IsLockScreenVisible
    {
        get;
        private set
        {
            if (field == value)
            {
                return;
            }
            this.RaiseAndSetIfChanged(ref field, value);
            LockScreenVisibilityChanged?.Invoke(value);
        }
    }

    /// <summary>锁屏上的解锁表单(主密码 / 恢复码 / 快速解锁 / 忘记);还在问状态时为 null(锁屏只显示忙碌)。</summary>
    public MasterPasswordDialogViewModel? LockScreen
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// 这次锁屏是刚刚锁定(手动、空闲、系统锁屏)盖上的:快速解锁不在锁屏出现的那一刻自动发起,等窗口下一次回到前台
    /// (或用户点按钮)—— 刚点完「锁定」就弹出 Windows Hello 让人验证,锁定就没有意义了。启动时盖上的锁屏照旧马上发起。
    /// </summary>
    internal bool LockScreenDefersQuickUnlock { get; private set; }

    /// <summary>锁屏出现(true)/ 收起(false):主窗口据此藏起、还原别的窗口,清掉、重新登记快捷键。</summary>
    internal event Action<bool>? LockScreenVisibilityChanged;

    /// <summary>
    /// 启动时还没问清主密码状态、但数据目录里有主密码的头:先把锁屏盖上,免得第一帧露出会话树。
    /// 之后 <see cref="ShowLockScreenAtStartupAsync" /> 问清了,没锁就收起。
    /// </summary>
    internal void BeginProvisionalLockScreen()
    {
        if (MasterPassword is IMasterPasswordService)
        {
            IsLockScreenVisible = true;
        }
    }

    /// <summary>启动时:主密码开着、锁着就盖上锁屏(启动时恢复的那几个会话等它解锁);没开或解着就收起临时盖上的那层。</summary>
    internal async Task ShowLockScreenAtStartupAsync()
    {
        if (MasterPassword is null)
        {
            return;
        }
        try
        {
            await RefreshMasterPasswordStatusAsync().ConfigureAwait(true);
            await ShowLockScreenAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SecretsLog.LogWarning("The startup lock screen failed: {Error}", ex.Message);
            CompleteLockScreen(unlocked: false);
        }
    }

    /// <summary>
    /// 等锁屏解开(UI 线程上调):锁着就盖上锁屏并等;本来就解着立即为 true。
    /// 交互式的闸口请求(<see cref="IMasterPasswordPrompt" />)、外部拉起的连接都走这里。
    /// </summary>
    /// <returns>解开了为 true;解不了锁(头丢了、密钥链用不了)而用户选了先不解锁时为 false。</returns>
    internal Task<bool> WaitForLockScreenAsync()
    {
        if (MasterPassword is not IMasterPasswordService)
        {
            return Task.FromResult(MasterPassword is null);
        }
        _lockScreenDone ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> done = _lockScreenDone.Task;
        _ = ShowLockScreenAsync();
        return done;
    }

    /// <summary>盖上锁屏:先盖住(不露内容),再在线程池上问清锁没锁;锁着就摆出解锁表单,其实没锁就收起。</summary>
    internal Task ShowLockScreenAsync()
    {
        if (MasterPassword is not IMasterPasswordService service)
        {
            CompleteLockScreen(unlocked: MasterPassword is null);
            return Task.CompletedTask;
        }
        IsLockScreenVisible = true;
        if (LockScreen is not null)
        {
            return Task.CompletedTask;
        }
        // 只复用还没跑完的那次加载。不能靠加载自己在 finally 里把字段清掉:加载可能在赋值之前就跑完
        // (Task.Run 先完成就同步走完,或没有同步上下文时续体在线程池上抢先),清空在前、赋值在后,
        // 字段里就留下一个跑完的任务,之后每次盖锁屏都拿到它、不再加载,锁屏永远收不起来。
        if (_lockScreenLoading is not { IsCompleted: false })
        {
            _lockScreenLoading = LoadLockScreenAsync(service);
        }
        return _lockScreenLoading;
    }

    private async Task LoadLockScreenAsync(IMasterPasswordService service)
    {
        try
        {
            // 状态可能要等密钥解析(系统密钥链),放到线程池上问;视图模型在 UI 线程上建(它的倒数要在 UI 线程上跳)。
            bool locked = await Task.Run(() =>
            {
                _ = service.GetStatus();
                return service.IsLocked;
            }).ConfigureAwait(true);
            if (!locked)
            {
                CompleteLockScreen(unlocked: true);
                return;
            }
            LockScreen = new MasterPasswordDialogViewModel(service, MasterPasswordDialogMode.Unlock);
            _ = RefreshMasterPasswordStatusAsync();
        }
        catch (Exception ex)
        {
            SecretsLog.LogWarning("Could not show the lock screen: {Error}", ex.Message);
            CompleteLockScreen(unlocked: false);
        }
    }

    /// <summary>
    /// 收起锁屏(解开了、忘了主密码另起了新密钥、或者解不了锁时用户选了先不解锁),放行等着它的请求。
    /// </summary>
    /// <param name="unlocked">解开了。</param>
    /// <param name="notice">收起之后给一句提示(忘了主密码:旧密钥留在哪);没有时为 null。</param>
    internal void CompleteLockScreen(bool unlocked, string? notice = null)
    {
        LockScreen?.Cancel(); // 停掉输错之后的倒数
        LockScreen = null;
        LockScreenDefersQuickUnlock = false;
        IsLockScreenVisible = false;
        TaskCompletionSource<bool>? done = _lockScreenDone;
        _lockScreenDone = null;
        done?.TrySetResult(unlocked);
        if (notice is not null)
        {
            Toasts.Info(notice);
        }
        _ = RefreshMasterPasswordStatusAsync();
    }

    /// <summary>状态栏的锁形入口:开没开、锁没锁(问状态可能要等密钥解析,放到线程池上问)。</summary>
    internal async Task RefreshMasterPasswordStatusAsync()
    {
        if (MasterPassword is not { } gate)
        {
            return;
        }
        (bool enabled, bool locked) = await Task.Run(() => (gate.IsEnabled, gate.IsLocked)).ConfigureAwait(true);
        StatusBar.MasterPasswordCommand ??= ReactiveCommand.CreateFromTask(ToggleMasterPasswordLockAsync);
        StatusBar.IsMasterPasswordEnabled = enabled;
        StatusBar.IsMasterPasswordLocked = locked;
    }

    /// <summary>点锁形入口:锁着(解不了锁时先不解锁的那种)→ 再盖上锁屏;解着 → 立即锁定(锁定会盖上锁屏)。</summary>
    private async Task ToggleMasterPasswordLockAsync()
    {
        if (MasterPassword is not { } gate)
        {
            return;
        }
        if (await gate.IsLockedAsync().ConfigureAwait(true))
        {
            await gate.EnsureUnlockedAsync(interactive: true).ConfigureAwait(true);
        }
        else if (gate is IMasterPasswordService service)
        {
            service.LockNow();
        }
        await RefreshMasterPasswordStatusAsync().ConfigureAwait(true);
    }

    /// <summary>解锁之后:收起锁屏,重读会话树(锁着时载入的是密文),挂起的自动重连各重试一次。</summary>
    internal void OnSecretsUnlocked()
    {
        // 用恢复码解开的:锁屏接着请用户设新的主密码(可以「以后再说」),由锁屏自己收起。
        if (IsLockScreenVisible && MasterPassword is IMasterPasswordService { UnlockedWithRecoveryCode: false })
        {
            CompleteLockScreen(unlocked: true);
        }
        _ = RefreshMasterPasswordStatusAsync();
        _ = RefreshSessionTreeAsync();
        TerminalTabViewModel[] pending = [.. _reconnectAfterUnlock];
        _reconnectAfterUnlock.Clear();
        foreach (TerminalTabViewModel tab in pending)
        {
            if (FindDocument(tab) is not null && tab.ConnectionStatus == SessionStatus.Disconnected && !tab.UserRequestedDisconnect)
            {
                _ = AutoReconnectTabAsync(tab);
            }
        }
        TunnelPanel?.RetryAfterUnlock();
    }

    /// <summary>锁定之后(手动、空闲、系统锁屏):盖上锁屏,重读会话树,树上不再留着锁定前解开的明文(锁着时仓储交回的是密文)。</summary>
    internal void OnSecretsLocked()
    {
        LockScreenDefersQuickUnlock = true;
        _ = ShowLockScreenAsync();
        _ = RefreshMasterPasswordStatusAsync();
        _ = RefreshSessionTreeAsync();
    }

    /// <summary>
    /// 交互式连接入口的闸口:这条连接要用已存的机密、主密码又锁着时先弹解锁框。
    /// </summary>
    /// <returns>
    /// 解开了(或本来就解着):这一份,锁着时载入的密文换成库里现在解得开的明文;
    /// 用户取消了解锁:剥掉已存机密的副本(登录框问这一次的密码)。
    /// </returns>
    private async Task<SessionProfile> UnlockForConnectAsync(SessionProfile profile)
    {
        if (MasterPassword is not { } gate || !MasterPasswordGuard.UsesSavedSecrets(profile))
        {
            return profile;
        }
        if (await gate.EnsureUnlockedAsync(interactive: true).ConfigureAwait(true))
        {
            return await RefreshUnreadableSecretsAsync(profile).ConfigureAwait(true);
        }
        SessionProfile stripped = await StripSavedSecretsAsync(profile).ConfigureAwait(true);
        if (stripped.PluginSecrets is not { Count: > 0 })
        {
            // 插件机密被锁着时这次连不成(连接前的检查会说明「被主密码锁着」),不先说一句「请在登录框里手输」。
            Toasts.Info(Strings.Get("MasterPassword_ConnectWhileLocked"));
        }
        return stripped;
    }

    /// <summary>
    /// 重连(Ctrl+R / 回车 / 「重连」、自动重连)要用的那份配置,过了主密码的闸口:先按 Id 从库里重读
    /// (<see cref="ResolveReconnectProfileAsync" />),再看<b>重读之后</b>的那份用不用得到已存的机密 ——
    /// 标签开着时库里那份可能刚被改成存着密码(编辑框、云同步),只看标签副本就会把它放过去,锁着时拿密文去连
    /// (SSH 误报「解不开」,插件终端则是把密文原样交给插件)。手动重连锁着时弹框;自动重连不弹,标签记下来等解锁后重试。
    /// </summary>
    /// <param name="tab">要重连的标签。</param>
    /// <param name="copy">标签手里那份(不改动)。</param>
    /// <param name="automatic">自动重连(不弹框)。</param>
    /// <returns>
    /// 可以接着重连:要连的那份(这一次刚解开的话按库里重读过一遍,锁着时载入的密文换成了明文);
    /// 锁着没解开为 null(标签已经标成断开并说明原因,标签上那份不动)。
    /// </returns>
    private async Task<SessionProfile?> ResolveUnlockedReconnectProfileAsync(TerminalTabViewModel tab, SessionProfile copy, bool automatic)
    {
        SessionProfile profile = await ResolveReconnectProfileAsync(tab, copy).ConfigureAwait(true);
        if (MasterPassword is not { } gate || !MasterPasswordGuard.UsesSavedSecrets(profile))
        {
            return profile;
        }
        bool wasLocked = await gate.IsLockedAsync().ConfigureAwait(true);
        if (await gate.EnsureUnlockedAsync(interactive: !automatic).ConfigureAwait(true))
        {
            if (wasLocked)
            {
                // 这一次才解开:上面那份是锁着时读的,库里的机密还是密文,ForReconnect 也就让标签上的现敲值顶了上来。
                // 现在库里那份解得开了,以库里为准再读一遍(与没锁时重连拿到的一样)。
                profile = await ResolveReconnectProfileAsync(tab, copy).ConfigureAwait(true);
            }
            return await RefreshUnreadableSecretsAsync(profile).ConfigureAwait(true);
        }
        if (automatic)
        {
            _reconnectAfterUnlock.Add(tab);
        }
        LastConnectionError = Strings.Get(automatic ? "MasterPassword_AutoReconnectLocked" : "MasterPassword_ReconnectLocked");
        tab.MarkDisconnected(LastConnectionError);
        UpdateStatusBarForActiveTab();
        return null;
    }

    /// <summary>
    /// 隧道面板后台连接的闸口:手动启动同 <see cref="UnlockForConnectAsync" />;自动重建锁着时不弹框,
    /// 抛 <see cref="SecretsLockedException" /> 交给面板说明并等解锁。
    /// </summary>
    private async Task<SessionProfile> UnlockForTunnelAsync(SessionProfile profile, bool automaticReconnect)
    {
        if (!automaticReconnect)
        {
            return await UnlockForConnectAsync(profile).ConfigureAwait(true);
        }
        if (MasterPassword is not { } gate || !MasterPasswordGuard.UsesSavedSecrets(profile))
        {
            return profile;
        }
        if (await gate.EnsureUnlockedAsync(interactive: false).ConfigureAwait(true))
        {
            return await RefreshUnreadableSecretsAsync(profile).ConfigureAwait(true);
        }
        throw new SecretsLockedException(Strings.Get("MasterPassword_TunnelLocked"));
    }

    /// <summary>
    /// 锁着时载入的那几项(仍是密文)在解锁之后换成库里现在解得开的明文;就地改(会话树缓存、标签那一份)。
    /// 已经是明文的(本次手输的)不动。不在库里的(临时连接)原样交回。
    /// </summary>
    private async Task<SessionProfile> RefreshUnreadableSecretsAsync(SessionProfile profile)
    {
        bool unreadable = StoredSecret.IsUnreadable(profile.Password) || StoredSecret.IsUnreadable(profile.PrivateKeyPassphrase)
                          || profile.PluginSecrets?.Values.Any(StoredSecret.IsUnreadable) == true;
        if (!unreadable || _sessionRepository is null)
        {
            return profile;
        }
        SessionProfile? stored;
        try
        {
            stored = await _sessionRepository.GetSessionAsync(profile.Id).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SecretsLog.LogWarning("Could not re-read the saved secrets after unlocking: {Error}", ex.Message);
            return profile;
        }
        if (stored is null)
        {
            return profile;
        }
        if (StoredSecret.IsUnreadable(profile.Password))
        {
            profile.Password = stored.Password;
        }
        if (StoredSecret.IsUnreadable(profile.PrivateKeyPassphrase))
        {
            profile.PrivateKeyPassphrase = stored.PrivateKeyPassphrase;
        }
        if (profile.PluginSecrets is { } secrets && stored.PluginSecrets is { } storedSecrets)
        {
            foreach (string name in secrets.Keys.Where(k => StoredSecret.IsUnreadable(secrets[k])).ToArray())
            {
                if (storedSecrets.TryGetValue(name, out string? value))
                {
                    secrets[name] = value;
                }
            }
        }
        return profile;
    }

    /// <summary>
    /// 剥掉已存机密的一份副本(锁着、用户取消了解锁):密码与私钥口令这一次由登录框问。
    /// </summary>
    /// <remarks>
    /// 插件声明的机密字段没有登录框可问,剥成空就等于对插件装作「用户没填」。换成库里那一份里解不开的几项(锁着时就是全部,仍是密文原样):
    /// 连接前的检查(<see cref="UnreadablePluginSecretsAsync" />)据此说明它们被主密码锁着、这次不连,协议服务那一道也绝不把密文交出去。
    /// 只留解不开的:锁定前留在内存里的明文不拿去用,这一份也绝不能把明文带回来。不在库里的(临时配置)只能剥掉。
    /// </remarks>
    private async Task<SessionProfile> StripSavedSecretsAsync(SessionProfile profile)
    {
        SessionProfile copy = profile.Clone();
        copy.Password = null;
        copy.PrivateKeyPassphrase = null;
        copy.PluginSecrets = profile.PluginSecrets is { Count: > 0 }
            ? await LockedPluginSecretsAsync(profile.Id).ConfigureAwait(true)
            : null;
        return copy;
    }

    /// <summary>库里那份配置的插件机密里解不开的几项(锁着时载入的密文原样);没有、不在库里或读不出来时为 null。</summary>
    private async Task<Dictionary<string, string>?> LockedPluginSecretsAsync(Guid profileId)
    {
        if (_sessionRepository is null)
        {
            return null;
        }
        try
        {
            SessionProfile? stored = await _sessionRepository.GetSessionAsync(profileId).ConfigureAwait(true);
            var kept = stored?.PluginSecrets?
                .Where(static entry => StoredSecret.IsUnreadable(entry.Value))
                .ToDictionary(static entry => entry.Key, static entry => entry.Value, StringComparer.Ordinal);
            return kept is { Count: > 0 } ? kept : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            SecretsLog.LogWarning("Could not read the locked plugin secrets of {ProfileId}: {Error}", profileId, ex.Message);
            return null;
        }
    }
}
