using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Data;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;

namespace VelaShell.Infrastructure.Persistence;

/// <summary>
/// 可选主密码的闸口与管理入口:锁没锁、解锁(派生在线程池上做)、锁定,交互式解锁框的串行化。
/// </summary>
/// <remarks>
/// <para>
/// 事实来源是 <see cref="AesSecretProtector" /> 里的 <see cref="MasterKeyVault" />(包裹格式本身),这里不另存任何状态,
/// 设置里的 <c>MasterPasswordProtection</c> 改成什么都不影响它。
/// </para>
/// <para>
/// 解锁框只有一个:<see cref="EnsureUnlockedAsync" /> 的并发交互式请求共用同一个框的结果;用户取消后排着的请求一起拿到 false,
/// 不再逐个弹。界面层注册 <see cref="IMasterPasswordPrompt" />(容器里取不到时 —— headless、测试 —— 交互式请求也只能是 false)。
/// </para>
/// <para>
/// 快速解锁(Windows Hello / Touch ID)由 <see cref="IQuickUnlockPlatform" /> 提供(<see cref="QuickUnlockPlatforms.ForCurrentPlatform" />),
/// 这里只负责把它交给 vault、在线程池上跑、记审计。
/// </para>
/// </remarks>
public sealed partial class MasterPasswordService : IMasterPasswordService
{
    private static readonly ILogger Log = AppLog.For("Secrets");

    private readonly AesSecretProtector _protector;
    private readonly Func<IMasterPasswordPrompt?> _prompt;
    private readonly Lock _promptGate = new();
    private Task<bool>? _pendingPrompt;
    private readonly IAuditLogService? _audit;
    private readonly IQuickUnlockPlatform? _quickUnlock;

    /// <summary>构造(快速解锁按当前平台挑)。</summary>
    /// <param name="protector">应用的机密保护器(密钥与主密码那一层在它里面)。</param>
    /// <param name="prompt">取界面层的解锁框;null 或取不到时交互式请求一律为 false。</param>
    /// <param name="audit">审计日志(开启 / 关闭 / 修改 / 忘记各记一条,只记动作);没有时不记。</param>
    public MasterPasswordService(AesSecretProtector protector, Func<IMasterPasswordPrompt?>? prompt = null, IAuditLogService? audit = null)
        : this(protector, prompt, audit, QuickUnlockPlatforms.ForCurrentPlatform()) { }

    /// <summary>同上,另给快速解锁的实现(测试用假平台;null = 这个平台没有)。</summary>
    internal MasterPasswordService(AesSecretProtector protector, Func<IMasterPasswordPrompt?>? prompt, IAuditLogService? audit,
        IQuickUnlockPlatform? quickUnlock)
    {
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _prompt = prompt ?? (static () => null);
        _audit = audit;
        _quickUnlock = quickUnlock;
    }

    private MasterKeyVault Vault => _protector.Vault;

    /// <inheritdoc />
    public event EventHandler? Unlocked;

    /// <inheritdoc />
    public event EventHandler? Locked;

    /// <inheritdoc />
    public event EventHandler? StateChanged;

    /// <inheritdoc />
    public bool IsEnabled => Vault.IsProtected;

    /// <inheritdoc />
    public bool IsLocked => Vault.IsLocked;

    /// <inheritdoc />
    public bool HasRecoveryCode => Vault.HasRecoveryCode;

    /// <inheritdoc />
    public bool UnlockedWithRecoveryCode => Vault.UnlockedWithRecoveryCode;

    /// <inheritdoc />
    public TimeSpan RetryAfter => Vault.RetryAfter;

    /// <inheritdoc />
    public MasterKeyStatus GetStatus() => Vault.Status;

    /// <inheritdoc />
    public async Task<bool> EnsureUnlockedAsync(bool interactive, CancellationToken cancellationToken = default)
    {
        // 密钥已经解析过时就地判断(只是在锁里读一个字段):同一拍发出的几个请求因此都在框弹出之前挂到同一个 _pendingPrompt 上。
        // 还没解析时才到线程池上问(解析可能要等系统密钥链)—— 那样各请求进锁的先后看调度,取消之后才进来的会另弹一次,本来就该如此。
        bool locked = _protector.IsReady ? IsLocked : await this.IsLockedAsync().ConfigureAwait(false);
        if (!locked)
        {
            return true;
        }
        if (!interactive)
        {
            return false;
        }
        Task<bool> prompt;
        lock (_promptGate)
        {
            if (_pendingPrompt is not { IsCompleted: false })
            {
                _pendingPrompt = RunPromptAsync();
            }
            prompt = _pendingPrompt;
        }
        bool unlocked = await prompt.WaitAsync(cancellationToken).ConfigureAwait(false);
        return unlocked && !IsLocked;
    }

    private async Task<bool> RunPromptAsync()
    {
        // 让出一次、落到线程池上(不捕获调用方的上下文,与走 IsLockedAsync 那条路时一样):
        // 调用方先把这个任务挂到 _pendingPrompt 上,别的请求再进来时看得见它。
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (_prompt() is not { } prompt)
        {
            return false;
        }
        try
        {
            return await prompt.PromptUnlockAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.LogWarning("The unlock prompt failed: {Error}", ex.Message);
            return false;
        }
    }

    /// <inheritdoc />
    public Task<MasterPasswordUnlockResult> UnlockAsync(byte[] passwordUtf8, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(passwordUtf8);
        Task<MasterPasswordUnlockResult> work = Task.Run(() =>
        {
            try
            {
                return Finish(Vault.Unlock(passwordUtf8));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(passwordUtf8);
            }
        }, CancellationToken.None);
        return work.WaitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<MasterPasswordUnlockResult> UnlockWithRecoveryCodeAsync(string recoveryCode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recoveryCode);
        return Task.Run(() => Finish(Vault.UnlockWithRecoveryCode(recoveryCode)), CancellationToken.None).WaitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public QuickUnlockKind QuickUnlockKind => _quickUnlock?.Kind ?? QuickUnlockKind.None;

    /// <inheritdoc />
    public bool HasQuickUnlock => Vault.QuickUnlock is not null;

    /// <inheritdoc />
    public Task<QuickUnlockAvailability> GetQuickUnlockAvailabilityAsync(CancellationToken cancellationToken = default) =>
        _quickUnlock is not { } platform
            ? Task.FromResult(new QuickUnlockAvailability(QuickUnlockKind.None, false))
            : Task.Run(platform.CheckAvailability, CancellationToken.None).WaitAsync(cancellationToken);

    /// <inheritdoc />
    public Task<MasterPasswordUnlockResult> UnlockWithQuickUnlockAsync(nint ownerWindow, CancellationToken cancellationToken = default)
    {
        if (_quickUnlock is not { } platform)
        {
            return Task.FromResult(new MasterPasswordUnlockResult(MasterPasswordUnlockStatus.QuickUnlockUnavailable));
        }
        return Task.Run(() => Finish(Vault.UnlockWithQuickUnlock(platform, ownerWindow, PromptText(platform.Kind))), CancellationToken.None)
            .WaitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<MasterPasswordChangeResult> EnableQuickUnlockAsync(byte[] passwordUtf8, nint ownerWindow, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(passwordUtf8);
        if (_quickUnlock is not { } platform)
        {
            CryptographicOperations.ZeroMemory(passwordUtf8);
            return Task.FromResult(new MasterPasswordChangeResult(MasterPasswordChangeStatus.QuickUnlockUnavailable));
        }
        return RunChange(() => Vault.EnableQuickUnlock(passwordUtf8, platform, ownerWindow, PromptText(platform.Kind)),
            AuditActions.MasterPasswordQuickUnlockEnabled, static r => r.Detail ?? string.Empty, passwordUtf8).WaitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<MasterPasswordChangeResult> DisableQuickUnlockAsync(CancellationToken cancellationToken = default)
    {
        if (!HasQuickUnlock)
        {
            return Task.FromResult(new MasterPasswordChangeResult(MasterPasswordChangeStatus.Done));
        }
        return RunChange(() => Vault.DisableQuickUnlock(_quickUnlock), AuditActions.MasterPasswordQuickUnlockDisabled, static _ => string.Empty)
            .WaitAsync(cancellationToken);
    }

    /// <summary>系统验证框上的说明(Touch ID 的接在「VelaShell 正尝试……」后面,所以是半句话)。</summary>
    private static string PromptText(QuickUnlockKind kind) =>
        Strings.Get(kind == QuickUnlockKind.TouchId ? "MasterPassword_QuickUnlockPromptMac" : "MasterPassword_QuickUnlockPromptWindows");

    /// <summary>关闭主密码之后,系统里登记的快速解锁密钥已经没有任何东西可开:顺手删掉(尽力而为)。</summary>
    private void RemoveQuickUnlockKey(QuickUnlockHeader quick)
    {
        if (_quickUnlock is { } platform && platform.Kind == quick.Kind && !platform.Remove(quick.CredentialId))
        {
            Log.LogWarning("Could not remove the quick unlock key from the system after turning the master password off");
        }
    }

    /// <summary>解开了就广播(在线程池上;调用方取消了等待也照样广播 —— 解锁已经生效)。</summary>
    private MasterPasswordUnlockResult Finish(MasterPasswordUnlockResult result)
    {
        if (result.Status == MasterPasswordUnlockStatus.Unlocked)
        {
            RaiseUnlocked();
        }
        return result;
    }

    private void RaiseUnlocked()
    {
        try
        {
            Unlocked?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.LogWarning("An unlock listener failed: {Error}", ex.Message);
        }
    }

    /// <inheritdoc />
    public bool LockNow()
    {
        if (!Vault.Lock())
        {
            return false;
        }
        Log.LogInformation("Locked: the local encryption keys were cleared from memory");
        try
        {
            Locked?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.LogWarning("A lock listener failed: {Error}", ex.Message);
        }
        return true;
    }

    /// <inheritdoc />
    public Task<MasterPasswordChangeResult> EnableAsync(byte[] passwordUtf8, bool createRecoveryCode, CancellationToken cancellationToken = default) =>
        RunChange(() => Vault.Enable(passwordUtf8, createRecoveryCode), AuditActions.MasterPasswordEnabled,
            _ => createRecoveryCode ? "with recovery code" : "without recovery code", passwordUtf8).WaitAsync(cancellationToken);

    /// <inheritdoc />
    public Task<MasterPasswordChangeResult> DisableAsync(byte[] passwordUtf8, CancellationToken cancellationToken = default)
    {
        QuickUnlockHeader? quick = Vault.QuickUnlock;
        return RunChange(() =>
        {
            MasterPasswordChangeResult result = Vault.Disable(passwordUtf8);
            if (result.Status == MasterPasswordChangeStatus.Done && quick is not null)
            {
                RemoveQuickUnlockKey(quick);
            }
            return result;
        }, AuditActions.MasterPasswordDisabled, static _ => string.Empty, passwordUtf8).WaitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<MasterPasswordChangeResult> ChangeAsync(byte[] currentUtf8, byte[] nextUtf8, CancellationToken cancellationToken = default) =>
        RunChange(() => Vault.Change(currentUtf8, nextUtf8), AuditActions.MasterPasswordChanged, static _ => string.Empty, currentUtf8, nextUtf8)
            .WaitAsync(cancellationToken);

    /// <inheritdoc />
    public Task<MasterPasswordChangeResult> SetPasswordAfterRecoveryAsync(byte[] nextUtf8, CancellationToken cancellationToken = default) =>
        RunChange(() => Vault.SetPasswordAfterRecovery(nextUtf8), AuditActions.MasterPasswordChanged,
            static _ => "after recovery code", nextUtf8).WaitAsync(cancellationToken);

    /// <inheritdoc />
    public Task<MasterPasswordChangeResult> ForgetAsync(CancellationToken cancellationToken = default) =>
        RunChange(Vault.Forget, AuditActions.MasterPasswordReset, static r => r.Detail ?? string.Empty).WaitAsync(cancellationToken);

    /// <summary>
    /// 在线程池上做一次开启 / 关闭 / 修改 / 忘记(派生 KEK、写存储都慢),用完清零交进来的口令字节;
    /// 做完了记一条 <c>settings</c> 类审计(只记动作)、广播状态变了。等待被取消也照样做完 —— 写存储一旦开始就不能半途撂下。
    /// </summary>
    private Task<MasterPasswordChangeResult> RunChange(Func<MasterPasswordChangeResult> operation, string auditAction,
        Func<MasterPasswordChangeResult, string> auditDetail, params byte[][] secrets) =>
        Task.Run(async () =>
        {
            MasterPasswordChangeResult result;
            try
            {
                result = operation();
            }
            finally
            {
                foreach (byte[] secret in secrets)
                {
                    CryptographicOperations.ZeroMemory(secret);
                }
            }
            if (result.Status is MasterPasswordChangeStatus.Done or MasterPasswordChangeStatus.StorageFailedPartially)
            {
                await WriteAuditAsync(auditAction, result.Status == MasterPasswordChangeStatus.Done
                    ? auditDetail(result)
                    : $"partially; {result.Detail}").ConfigureAwait(false);
                try
                {
                    StateChanged?.Invoke(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    Log.LogWarning("A master password state listener failed: {Error}", ex.Message);
                }
                if (result.Status == MasterPasswordChangeStatus.Done && !Vault.IsLocked)
                {
                    // 修改 / 关闭 / 忘记之后内存里的密钥串都是现成解着的:让等着解锁的那几处(插件信任库、挂起的重连)接着走。
                    RaiseUnlocked();
                }
            }
            return result;
        }, CancellationToken.None);

    private async Task WriteAuditAsync(string action, string detail)
    {
        if (_audit is null)
        {
            return;
        }
        try
        {
            await _audit.WriteAsync(new AuditEntry
            {
                Category = AuditCategories.Settings,
                Action = action,
                Detail = detail
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 审计写不进去不影响主密码本身(那已经落盘了)。
            Log.LogWarning("Could not write the master password audit entry: {Error}", ex.Message);
        }
    }
}