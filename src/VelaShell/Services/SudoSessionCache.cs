using System.Security.Cryptography;
using System.Text;
using VelaShell.Core.Ssh;
using VelaShell.Security;

namespace VelaShell.Services;

/// <summary>一条正在生效的 sudo 限时自动认证票据摘要(不含任何口令材料,供状态栏展示与单条撤销)。</summary>
public sealed record SudoCachedTicketInfo(
    string ConnectionKey,
    string Target,
    DateTimeOffset ExpiresAtUtc,
    TimeSpan Remaining);

/// <summary>
/// 宿主进程专用的单连接限时 sudo 自动认证内存票据库。
/// </summary>
/// <remarks>
/// <list type="number">
///   <item><b>脱离托管堆 + 内核级内存隔离</b>:所有密钥分片与密文均驻留在页对齐的非托管锁定内存(<c>VirtualLock</c> / <c>mlock</c>,Linux 标记 <c>MADV_DONTDUMP</c> 排除核心转储);Windows 上叠加 <c>CryptProtectMemory(SAME_PROCESS)</c> 将根解密密钥隔离在操作系统内核态,离线转储整个进程内存也无法还原口令。</item>
///   <item><b>长度掩蔽与连接绑定</b>:明文按 64 字节块随机填充后做绑定连接上下文 AAD(<c>ConnectionKey + Target</c>)的 AES-256-GCM 认证加密,全程不生成托管 <c>string</c> 或可被 GC 搬移的明文数组。</item>
///   <item><b>先验后存</b>:输入口令时仅暂存,只有收到远端 root 真正启动标记(<see cref="ISudoPrompt.NotifyAuthenticationSucceeded" />)才激活票据。</item>
///   <item><b>失败即焚</b>:若自动填入缓存口令后远端仍二次索密(<c>attempt &gt; 1</c>)或内存密文认证校验失败,当场清零销毁该连接的票据并退回人工输入,防止触发 PAM <c>faillock</c> 锁号。</item>
///   <item><b>断线/系统锁屏/退出即焚</b>:绑定活 SSH 连接的 <c>Disconnected</c> 令牌与进程退出事件,断线重连、关闭标签、主密码锁定或操作系统会话锁屏时立即清零。</item>
/// </list>
/// </remarks>
public sealed class SudoSessionCache : IDisposable
{
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly ProtectedSecretVault _vault = new();
    private readonly Dictionary<string, SealedSecretBlob> _staged = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, Ticket> _tickets = [with(StringComparer.Ordinal)];
    private readonly HashSet<string> _autoApproved = [with(StringComparer.Ordinal)];
    private readonly EventHandler _processExitHandler;
    private bool _disposed;

    /// <summary>使用给定时间源初始化内存级限时提权票据库。</summary>
    public SudoSessionCache(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        var weakSelf = new WeakReference<SudoSessionCache>(this);
        _processExitHandler = (_, _) =>
        {
            if (weakSelf.TryGetTarget(out SudoSessionCache? target))
            {
                target.Dispose();
            }
        };
        AppDomain.CurrentDomain.ProcessExit += _processExitHandler;
    }

    /// <summary>有效票据集合增删或清空时触发(可在任意线程触发)。</summary>
    public event Action? Changed;

    /// <summary>当前是否有至少一条尚未过期的自动认证票据。</summary>
    public bool HasActiveTickets => GetActiveTickets().Count > 0;

    /// <summary>当前平台是否启用了操作系统内核级内存加密封装(Windows <c>CryptProtectMemory</c>)。</summary>
    internal bool IsKernelMemoryProtectionActive
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _vault.IsKernelProtectionActive;
            }
        }
    }

    /// <summary>返回此刻全部有效票据的脱敏快照(顺带清扫已到期条目)。</summary>
    public IReadOnlyList<SudoCachedTicketInfo> GetActiveTickets()
    {
        List<SudoCachedTicketInfo> list = [];
        List<Ticket>? expired;
        lock (_gate)
        {
            if (_disposed)
            {
                return [];
            }
            expired = TakeExpiredUnderLock();
            DateTimeOffset now = _clock.GetUtcNow();
            foreach (Ticket ticket in _tickets.Values.OrderBy(t => t.ExpiresAtUtc))
            {
                TimeSpan remaining = ticket.ExpiresAtUtc - now;
                if (remaining > TimeSpan.Zero)
                {
                    list.Add(new(ticket.ConnectionKey, ticket.Target, ticket.ExpiresAtUtc, remaining));
                }
            }
        }
        DisposeTicketsAndNotify(expired);
        return list;
    }

    /// <summary>若开关已启用且该活连接存在未过期的已验证票据,则自动批准本次 root 命令。</summary>
    public bool TryAutoApprove(SudoExecutionContext context, bool autoAuthEnabled)
    {
        if (string.IsNullOrWhiteSpace(context.ConnectionKey))
        {
            return false;
        }
        List<Ticket>? expired;
        bool hit = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }
            expired = TakeExpiredUnderLock();
            _autoApproved.Remove(context.ConnectionKey);
            if (autoAuthEnabled
                && !context.ConnectionDisconnected.IsCancellationRequested
                && _tickets.ContainsKey(context.ConnectionKey))
            {
                _autoApproved.Add(context.ConnectionKey);
                hit = true;
            }
        }
        DisposeTicketsAndNotify(expired);
        return hit;
    }

    /// <summary>查询该连接最近一次提权确认是否命中了自动批准。</summary>
    public bool WasAutoApproved(SudoExecutionContext context)
    {
        if (string.IsNullOrWhiteSpace(context.ConnectionKey))
        {
            return false;
        }
        lock (_gate)
        {
            return !_disposed && _autoApproved.Contains(context.ConnectionKey);
        }
    }

    /// <summary>
    /// 尝试取出已缓存的口令。若 <paramref name="attempt" /> &gt; 1(说明上一次自动发送的口令被远端拒绝)
    /// 或密文完整性校验失败,立即销毁并清零该连接的缓存、返回 null,交回人工输入。
    /// </summary>
    public SudoPassword? TryTakeCachedPassword(SudoExecutionContext context, int attempt, bool autoAuthEnabled)
    {
        if (string.IsNullOrWhiteSpace(context.ConnectionKey))
        {
            return null;
        }
        if (attempt > 1)
        {
            Revoke(context.ConnectionKey);
            return null;
        }

        List<Ticket>? expired;
        SudoPassword? result = null;
        bool tampered = false;
        byte[] aad = BuildAssociatedData(context.ConnectionKey, context.Target);

        try
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return null;
                }
                expired = TakeExpiredUnderLock();
                if (autoAuthEnabled
                    && !context.ConnectionDisconnected.IsCancellationRequested
                    && _tickets.TryGetValue(context.ConnectionKey, out Ticket? ticket)
                    && ticket.Password is { } blob)
                {
                    try
                    {
                        result = _vault.OpenToSudoPassword(blob, aad);
                    }
                    catch (Exception ex) when (ex is CryptographicException or ArgumentException)
                    {
                        tampered = true;
                    }
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aad);
        }

        DisposeTicketsAndNotify(expired);
        if (tampered)
        {
            Revoke(context.ConnectionKey);
        }
        return result;
    }

    /// <summary>在非托管锁定页中加密暂存刚由用户输入的待验证口令(尚未成为有效票据)。</summary>
    public void StagePassword(SudoExecutionContext context, ReadOnlySpan<byte> utf8Password)
    {
        if (string.IsNullOrWhiteSpace(context.ConnectionKey))
        {
            return;
        }
        byte[] aad = BuildAssociatedData(context.ConnectionKey, context.Target);
        try
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
                if (_staged.Remove(context.ConnectionKey, out SealedSecretBlob? previous))
                {
                    previous.Dispose();
                }
                _staged[context.ConnectionKey] = _vault.Seal(utf8Password, aad);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aad);
        }
    }

    /// <summary>远端 root 命令已确认启动:若开启了自动认证,将暂存口令(或 NOPASSWD 批准记录)升格为固定时长票据。</summary>
    public void CommitAuthenticationSucceeded(SudoExecutionContext context, bool autoAuthEnabled, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(context.ConnectionKey))
        {
            return;
        }
        List<Ticket>? expired;
        bool changed = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            expired = TakeExpiredUnderLock();
            _staged.Remove(context.ConnectionKey, out SealedSecretBlob? stagedBlob);
            if (!autoAuthEnabled || duration <= TimeSpan.Zero || context.ConnectionDisconnected.IsCancellationRequested)
            {
                stagedBlob?.Dispose();
                goto Done;
            }
            if (_tickets.TryGetValue(context.ConnectionKey, out Ticket? existing))
            {
                // 已有生效票据:若之前是 NOPASSWD 而这次补充了密码则换上新密文,有效截止时刻保持首次认证时间不无限顺延。
                if (stagedBlob is not null)
                {
                    existing.Password?.Dispose();
                    existing.Password = stagedBlob;
                }
                goto Done;
            }
            DateTimeOffset expires = _clock.GetUtcNow() + duration;
            string key = context.ConnectionKey;
            CancellationTokenRegistration reg = context.ConnectionDisconnected.CanBeCanceled
                ? context.ConnectionDisconnected.Register(() => Revoke(key))
                : default;
            _tickets[key] = new Ticket(key, context.Target, expires, stagedBlob, reg);
            changed = true;
        }

    Done:
        if (expired is not null)
        {
            foreach (Ticket t in expired)
            {
                t.ReleaseRegistration();
            }
            changed = true;
        }
        if (changed)
        {
            RaiseChanged();
        }
    }

    /// <summary>未到达 Running 即结束:清零丢弃暂存口令。</summary>
    public void AbortPending(SudoExecutionContext context)
    {
        if (string.IsNullOrWhiteSpace(context.ConnectionKey))
        {
            return;
        }
        lock (_gate)
        {
            if (_staged.Remove(context.ConnectionKey, out SealedSecretBlob? staged))
            {
                staged.Dispose();
            }
            _autoApproved.Remove(context.ConnectionKey);
        }
    }

    /// <summary>立即清零并撤销指定连接的自动认证票据。</summary>
    public void Revoke(string connectionKey)
    {
        if (string.IsNullOrWhiteSpace(connectionKey))
        {
            return;
        }
        Ticket? removed = null;
        lock (_gate)
        {
            if (_staged.Remove(connectionKey, out SealedSecretBlob? staged))
            {
                staged.Dispose();
            }
            _autoApproved.Remove(connectionKey);
            if (_tickets.Remove(connectionKey, out removed))
            {
                removed.WipeSecretUnderLock();
            }
        }
        if (removed is not null)
        {
            removed.ReleaseRegistration();
            RaiseChanged();
        }
    }

    /// <summary>立即清零并撤销全部连接的自动认证票据(点击状态栏锁定、关闭开关、系统锁屏或主密码锁屏时调用)。</summary>
    public void RevokeAll()
    {
        Ticket[] all;
        lock (_gate)
        {
            foreach (SealedSecretBlob staged in _staged.Values)
            {
                staged.Dispose();
            }
            _staged.Clear();
            _autoApproved.Clear();
            all = [.. _tickets.Values];
            _tickets.Clear();
            foreach (Ticket ticket in all)
            {
                ticket.WipeSecretUnderLock();
            }
        }
        foreach (Ticket ticket in all)
        {
            ticket.ReleaseRegistration();
        }
        if (all.Length > 0)
        {
            RaiseChanged();
        }
    }

    /// <summary>仅供内存安全单元测试检视密封块的密文长度与物理页锁定属性(不暴露解密接口)。</summary>
    internal bool TryInspectSealedTicketForTest(string connectionKey, out byte[] rawSealedCopy, out bool isPageLocked, out bool isKernelSealed)
    {
        lock (_gate)
        {
            if (!_disposed
                && _tickets.TryGetValue(connectionKey, out Ticket? ticket)
                && ticket.Password is { } blob)
            {
                rawSealedCopy = blob.AsReadOnlySpan().ToArray();
                isPageLocked = blob.IsPageLocked;
                isKernelSealed = blob.IsOsKernelSealed;
                return true;
            }
        }
        rawSealedCopy = [];
        isPageLocked = false;
        isKernelSealed = false;
        return false;
    }

    /// <summary>仅供内存安全单元测试检视两个物理分离的密钥分片页内容。</summary>
    internal (byte[] ShareA, byte[] ShareB) InspectRawKeySharesForTest()
    {
        lock (_gate)
        {
            return _disposed
                ? ([], [])
                : (_vault.PeekRawKeyShareAForTest().ToArray(), _vault.PeekRawKeyShareBForTest().ToArray());
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
        RevokeAll();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _vault.Dispose();
        }
    }

    private List<Ticket>? TakeExpiredUnderLock()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        List<Ticket>? expired = null;
        foreach ((string _, Ticket ticket) in _tickets)
        {
            if (ticket.ExpiresAtUtc <= now)
            {
                expired ??= [];
                expired.Add(ticket);
            }
        }
        if (expired is null)
        {
            return null;
        }
        foreach (Ticket ticket in expired)
        {
            _tickets.Remove(ticket.ConnectionKey);
            _autoApproved.Remove(ticket.ConnectionKey);
            ticket.WipeSecretUnderLock();
        }
        return expired;
    }

    private void DisposeTicketsAndNotify(List<Ticket>? expired)
    {
        if (expired is null || expired.Count == 0)
        {
            return;
        }
        foreach (Ticket ticket in expired)
        {
            ticket.ReleaseRegistration();
        }
        RaiseChanged();
    }

    private static byte[] BuildAssociatedData(string connectionKey, string target)
    {
        int byteCount = Encoding.UTF8.GetByteCount(connectionKey) + 1 + Encoding.UTF8.GetByteCount(target);
        byte[] aad = new byte[byteCount];
        int offset = Encoding.UTF8.GetBytes(connectionKey, aad);
        aad[offset++] = 0;
        Encoding.UTF8.GetBytes(target, aad.AsSpan(offset));
        return aad;
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch { /* UI 订阅异常不回灌给 SSH 执行链。 */ }
    }

    private sealed class Ticket(
        string connectionKey,
        string target,
        DateTimeOffset expiresAtUtc,
        SealedSecretBlob? password,
        CancellationTokenRegistration disconnectRegistration)
    {
        public string ConnectionKey { get; } = connectionKey;
        public string Target { get; } = target;
        public DateTimeOffset ExpiresAtUtc { get; } = expiresAtUtc;
        public SealedSecretBlob? Password { get; set; } = password;

        public void WipeSecretUnderLock()
        {
            Password?.Dispose();
            Password = null;
        }

        public void ReleaseRegistration() => disconnectRegistration.Dispose();
    }
}
