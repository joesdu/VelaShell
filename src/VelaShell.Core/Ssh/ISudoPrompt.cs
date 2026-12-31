using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace VelaShell.Core.Ssh;

/// <summary>宿主可信来源、真实连接目标及活连接生命周期标识；不由插件或远端提供。</summary>
public sealed record SudoExecutionContext(
    string SourcePluginId,
    string Target,
    string ConnectionKey = "",
    CancellationToken ConnectionDisconnected = default);

/// <summary>受控 sudo 执行的无秘密状态。</summary>
public enum SudoExecutionState
{
    /// <summary>等待宿主可信审批。</summary>
    AwaitingApproval,
    /// <summary>等待宿主认证输入。</summary>
    AwaitingAuthentication,
    /// <summary>远端 root 命令已启动。</summary>
    Running
}

/// <summary>受控 sudo 执行的结果，不把不确定结果伪装为进程退出。</summary>
public enum SudoExecutionOutcome
{
    /// <summary>执行结果不确定，禁止自动重跑。</summary>
    Unknown,
    /// <summary>收到真实退出码。</summary>
    Exited,
    /// <summary>审批或密码输入取消。</summary>
    AuthenticationCancelled,
    /// <summary>认证失败或认证期限到期。</summary>
    AuthenticationFailed,
    /// <summary>PTY、终端模式、认证方法或可信 UI 不受支持。</summary>
    NotSupported
}

/// <summary>PTY stdout/stderr 合并的原始 UTF-8 片段；认证阶段内容永不交付。</summary>
public sealed record SudoExecutionEvent(SudoExecutionState? State = null, string? Text = null);

/// <summary>受控 sudo 执行的结果。</summary>
public sealed record SudoExecutionResult(SudoExecutionOutcome Outcome, int? ExitCode = null, long OutputChunks = 0);

/// <summary>只由宿主 UI 实现的 sudo 审批及密码入口；不属于插件能力。</summary>
public interface ISudoPrompt
{
    /// <summary>每次完整命令以 root 执行之前确认，包括 NOPASSWD。</summary>
    Task<bool> ConfirmAsync(SudoExecutionContext context, string command, CancellationToken cancellationToken);

    /// <summary>取得本次认证的可清零 UTF-8 密码；null 表示拒绝/无 UI。</summary>
    Task<SudoPassword?> RequestPasswordAsync(SudoExecutionContext context, string command, int attempt, CancellationToken cancellationToken);

    /// <summary>远端 root 命令已确认启动(认证通过)时回调,供宿主可信层激活限时缓存。</summary>
    void NotifyAuthenticationSucceeded(SudoExecutionContext context) { }

    /// <summary>本次执行在到达 Running 前取消或失败时回调,供宿主销毁暂存待验口令。</summary>
    void NotifyAuthenticationAborted(SudoExecutionContext context) { }

    /// <summary>查询本次连接上的提权是否命中了宿主限时免批自动认证。</summary>
    bool WasLastAutoApproved(SudoExecutionContext context) => false;
}

/// <summary>
/// 短命的可清零 UTF-8 密码。固定在 Pinned Object Heap(POH)上分配,杜绝 GC 压缩搬移在托管堆留下无法抹除的明文残影。
/// 禁止换行、NUL、终端控制字符及不合法 UTF-8 / UTF-16。
/// </summary>
public sealed class SudoPassword : IDisposable
{
    private const int MaxCharacterCount = 4096;
    private byte[]? _bytes;

    /// <summary>复制并编码输入；此类型不保存字符串且不提供可泄漏密码的 ToString。</summary>
    public SudoPassword(ReadOnlySpan<char> password)
    {
        if (password.Length > MaxCharacterCount)
        {
            throw new ArgumentException("Password exceeds the input limit.", nameof(password));
        }
        foreach (char character in password)
        {
            if (char.IsControl(character) || character is '\u2028' or '\u2029')
            {
                throw new ArgumentException("Password contains unsupported control characters.", nameof(password));
            }
        }
        UTF8Encoding encoding = new(false, true);
        int byteCount = encoding.GetByteCount(password);
        byte[] pinned = GC.AllocateArray<byte>(byteCount, pinned: true);
        try
        {
            encoding.GetBytes(password, pinned);
            _bytes = pinned;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(pinned);
            throw;
        }
    }

    private SudoPassword(byte[] pinnedValidatedUtf8)
    {
        _bytes = pinnedValidatedUtf8;
    }

    /// <summary>兜底析构：即使异常路径遗漏显式释放，也在回收前将固定内存清零。</summary>
    ~SudoPassword() => ZeroCore();

    /// <summary>
    /// 直接从已解密的 UTF-8 字节构造固定内存密码，全程不经过 <see cref="string" /> 或可搬移 <c>char[]</c>。
    /// </summary>
    public static SudoPassword FromUtf8(ReadOnlySpan<byte> utf8Password)
    {
        int utf16Chars = 0;
        ReadOnlySpan<byte> cursor = utf8Password;
        while (!cursor.IsEmpty)
        {
            OperationStatus status = Rune.DecodeFromUtf8(cursor, out Rune rune, out int consumed);
            if (status != OperationStatus.Done || consumed <= 0)
            {
                throw new ArgumentException("Password contains invalid UTF-8 sequences.", nameof(utf8Password));
            }
            if (Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029)
            {
                throw new ArgumentException("Password contains unsupported control characters.", nameof(utf8Password));
            }
            utf16Chars += rune.Utf16SequenceLength;
            if (utf16Chars > MaxCharacterCount)
            {
                throw new ArgumentException("Password exceeds the input limit.", nameof(utf8Password));
            }
            cursor = cursor[consumed..];
        }

        byte[] pinned = GC.AllocateArray<byte>(utf8Password.Length, pinned: true);
        utf8Password.CopyTo(pinned);
        return new SudoPassword(pinned);
    }

    /// <summary>认证发送期间借用；不允许写入日志、文件或其它通道。</summary>
    public ReadOnlyMemory<byte> Utf8 => _bytes ?? throw new ObjectDisposedException(nameof(SudoPassword));

    /// <summary>清零固定缓冲；重复释放安全。</summary>
    public void Dispose()
    {
        ZeroCore();
        GC.SuppressFinalize(this);
    }

    private void ZeroCore()
    {
        if (Interlocked.Exchange(ref _bytes, null) is { } bytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
