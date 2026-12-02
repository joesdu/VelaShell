using VelaShell.Core.Data;

namespace VelaShell.Infrastructure.Persistence;

/// <summary>平台那一步的结果分类。</summary>
internal enum QuickUnlockSecretStatus
{
    /// <summary>做成了。</summary>
    Ok,

    /// <summary>用户在系统的验证框里取消了。</summary>
    Canceled,

    /// <summary>系统里那份密钥不在了(重置了 Windows Hello、清了 TPM、改了指纹、换了电脑)。</summary>
    Missing,

    /// <summary>此刻用不了(没有这项硬件、没设置、缺权限;见 <see cref="QuickUnlockSecretResult.Error" />)。</summary>
    Unavailable
}

/// <summary>平台那一步的结果。</summary>
/// <param name="Status">结果分类。</param>
/// <param name="Value">
/// 登记时:要原样存进 KDF 头、解锁时再交回来的字节(Windows 上是 RSA 密文,macOS 上为空);
/// 取回时:那 32 字节(调用方用完清零)。不成功时为 null。
/// </param>
/// <param name="Error">给日志与提示的英文说明(系统错误码等);成功时为 null。</param>
internal readonly record struct QuickUnlockSecretResult(QuickUnlockSecretStatus Status, byte[]? Value = null, string? Error = null)
{
    public static QuickUnlockSecretResult Canceled => new(QuickUnlockSecretStatus.Canceled);

    public static QuickUnlockSecretResult Missing(string error) => new(QuickUnlockSecretStatus.Missing, Error: error);

    public static QuickUnlockSecretResult Unavailable(string error) => new(QuickUnlockSecretStatus.Unavailable, Error: error);

    public static QuickUnlockSecretResult Ok(byte[] value) => new(QuickUnlockSecretStatus.Ok, value);
}

/// <summary>
/// 一种快速解锁的平台实现:在系统里登记一份只有通过 Windows Hello / Touch ID 验证才交得出来的 32 字节,解锁时取回。
/// </summary>
/// <remarks>
/// <para>
/// 那 32 字节由 <see cref="MasterKeyVault" /> 随机生成、交进来保管;vault 用它经 HKDF 派生出解快速解锁那一条包裹的密钥。
/// 平台只管「保管与验证」,不知道本机加密密钥的存在。
/// </para>
/// <para>
/// 每个方法都可能弹系统的验证框、阻塞到用户作答:只在线程池上调。
/// </para>
/// </remarks>
internal interface IQuickUnlockPlatform
{
    /// <summary>种类。</summary>
    QuickUnlockKind Kind { get; }

    /// <summary>此刻能不能用(不弹框)。</summary>
    QuickUnlockAvailability CheckAvailability();

    /// <summary>以 <paramref name="credentialId" /> 为名登记一份保管 <paramref name="secret" /> 的系统密钥(同名的已有一份时覆盖)。</summary>
    /// <param name="credentialId">编号(32 个小写十六进制字符)。</param>
    /// <param name="secret">要保管的 32 字节。</param>
    /// <param name="ownerWindow">系统验证框的父窗口句柄;没有时为 0。</param>
    /// <param name="prompt">验证框上的说明。</param>
    /// <returns>成功时 <see cref="QuickUnlockSecretResult.Value" /> 是要存进头里的字节。</returns>
    QuickUnlockSecretResult Enroll(string credentialId, ReadOnlySpan<byte> secret, nint ownerWindow, string prompt);

    /// <summary>验证用户并取回那 32 字节。</summary>
    /// <param name="credentialId">编号。</param>
    /// <param name="blob">登记时交回、存在头里的字节。</param>
    /// <param name="ownerWindow">系统验证框的父窗口句柄;没有时为 0。</param>
    /// <param name="prompt">验证框上的说明。</param>
    QuickUnlockSecretResult Retrieve(string credentialId, ReadOnlySpan<byte> blob, nint ownerWindow, string prompt);

    /// <summary>删掉登记的那份系统密钥(不在也算成功;不弹框)。</summary>
    bool Remove(string credentialId);
}

/// <summary>按当前平台挑快速解锁的实现。</summary>
internal static class QuickUnlockPlatforms
{
    /// <summary>Windows → Windows Hello;macOS → Touch ID;别的平台没有(null)。</summary>
    public static IQuickUnlockPlatform? ForCurrentPlatform()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            return new WindowsHelloQuickUnlock();
        }
        if (OperatingSystem.IsMacOS())
        {
            return new TouchIdQuickUnlock();
        }
        return null;
    }
}
